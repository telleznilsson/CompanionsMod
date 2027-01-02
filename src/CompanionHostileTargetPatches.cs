using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Permite que las tareas vanilla de búsqueda de objetivos hostiles incluyan al
    /// acompañante (código helper) además de los jugadores. No cambia la IA del NPC:
    /// solo amplía el filtro de objetivos de las criaturas hostiles existentes.
    /// </summary>
    internal static class CompanionHostileTargetPatches
    {
        sealed class NearbyCompanionCacheEntry
        {
            public IWorldAccessor World;
            public Vec3d Origin;
            public int Dimension;
            public long ExpiresAtMs;
            public Entity[] Candidates;
        }

        // Harmony can ask the same creature task to validate helper codes several
        // times in one server tick. Reuse only the spatial candidate list briefly;
        // each companion's current hired/retaliatory state is still checked per call.
        static readonly Dictionary<(long entityId, int horizontal, int vertical, bool aliveOnly), NearbyCompanionCacheEntry>
            nearbyCompanionCache = new Dictionary<(long entityId, int horizontal, int vertical, bool aliveOnly), NearbyCompanionCacheEntry>();
        const long NearbyCompanionCacheLifetimeMs = 50L;
        static long nextNearbyCompanionCacheSweepAtMs;

        static Entity[] GetNearbyCompanionCandidates(EntityAgent owner, int horizontalRadius,
            int verticalRadius, bool helpersOnly)
        {
            if (owner?.World == null || owner.Pos == null) return Array.Empty<Entity>();

            long nowMs = owner.World.ElapsedMilliseconds;
            var key = (owner.EntityId, horizontalRadius, verticalRadius, helpersOnly);
            if (nearbyCompanionCache.TryGetValue(key, out NearbyCompanionCacheEntry cached)
                && ReferenceEquals(cached.World, owner.World)
                && cached.Dimension == owner.Pos.Dimension
                && cached.ExpiresAtMs >= nowMs
                && cached.Origin != null
                && cached.Origin.DistanceTo(owner.Pos.XYZ) <= 0.5d)
            {
                return cached.Candidates ?? Array.Empty<Entity>();
            }

            Entity[] candidates = owner.World.GetEntitiesAround(owner.Pos.XYZ,
                horizontalRadius, verticalRadius, candidate => helpersOnly
                    ? candidate != null && candidate.Alive && IsCompanionCode(candidate.Code?.Path)
                    : candidate is EntityPlayerBot) ?? Array.Empty<Entity>();

            nearbyCompanionCache[key] = new NearbyCompanionCacheEntry
            {
                World = owner.World,
                Origin = owner.Pos.XYZ.Clone(),
                Dimension = owner.Pos.Dimension,
                ExpiresAtMs = nowMs + NearbyCompanionCacheLifetimeMs,
                Candidates = candidates
            };

            if (nowMs >= nextNearbyCompanionCacheSweepAtMs)
            {
                nextNearbyCompanionCacheSweepAtMs = nowMs + 3000L;
                List<(long entityId, int horizontal, int vertical, bool aliveOnly)> expired = null;
                foreach (KeyValuePair<(long entityId, int horizontal, int vertical, bool aliveOnly), NearbyCompanionCacheEntry> entry
                    in nearbyCompanionCache)
                {
                    if (entry.Value != null && entry.Value.ExpiresAtMs >= nowMs
                        && ReferenceEquals(entry.Value.World, owner.World)) continue;
                    expired ??= new List<(long entityId, int horizontal, int vertical, bool aliveOnly)>();
                    expired.Add(entry.Key);
                }
                if (expired != null)
                    foreach (var expiredKey in expired) nearbyCompanionCache.Remove(expiredKey);
            }

            return candidates;
        }

        internal static EntityAgent GetTargetableTaskOwner(object task)
        {
            if (task == null) return null;
            Type type = task.GetType();
            while (type != null)
            {
                FieldInfo field = type.GetField("entity", BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null) return field.GetValue(task) as EntityAgent;
                type = type.BaseType;
            }
            return null;
        }

        internal static bool IsRetaliatoryTaskOwner(object task)
        {
            EntityAgent owner = GetTargetableTaskOwner(task);
            if (owner?.World == null) return false;
            if (!CompanionHostiles.IsRetaliatoryCode(owner.Code)
                && !CompanionHostiles.IsFlaggedRetaliator(owner.EntityId, owner.World.ElapsedMilliseconds)) return false;
            Entity[] nearby = GetNearbyCompanionCandidates(owner, 18, 12, false);
            if (nearby == null) return false;
            foreach (Entity candidate in nearby)
            {
                EntityBehaviorCompanion companion = candidate?.GetBehavior<EntityBehaviorCompanion>();
                if (companion != null && companion.IsRetaliatoryHostile(owner)) return true;
            }
            return false;
        }

        internal static bool IsAllowedRetaliatoryCandidate(object task, Entity candidate)
        {
            if (!IsCompanionCode(candidate?.Code?.Path)) return true;
            if (IsProtectedKnockoutCompanion(candidate)) return false;
            EntityAgent owner = GetTargetableTaskOwner(task);
            if (owner == null) return false;
            if (CompanionHostiles.IsHostileCode(owner.Code)) return true;
            if (!CompanionHostiles.IsRetaliatoryCode(owner.Code)
                && !CompanionHostiles.IsFlaggedRetaliator(owner.EntityId, owner.World.ElapsedMilliseconds)) return false;
            EntityBehaviorCompanion companion = candidate.GetBehavior<EntityBehaviorCompanion>();
            return companion != null && companion.IsRetaliatoryHostile(owner);
        }

        internal static bool IsHostileTaskOwner(object task)
        {
            EntityAgent owner = GetTargetableTaskOwner(task);
            // Lista permanente: reglas JSON + respaldo vanilla. Los neutrales
            // retaliatorios solo quedan habilitados cuando el companion candidato
            // registró al mismo atacante.
            return CompanionHostiles.IsHostileCode(owner?.Code) || IsRetaliatoryTaskOwner(task);
        }

        /// <summary>
        /// Un companion contratado deja de ser un objetivo válido para las tareas
        /// hostiles exclusivamente mientras está en KO (MortallyWounded). En cuanto
        /// el juego lo pasa a Recovering tras recibir curación, vuelve a ser seleccionable.
        /// Se consulta el estado vanilla actual para cubrir también objetivos retenidos.
        /// Los helpers no contratados conservan el comportamiento normal.
        /// </summary>
        internal static bool IsProtectedKnockoutCompanion(Entity candidate)
        {
            if (!IsCompanionCode(candidate?.Code?.Path)) return false;

            EntityBehaviorCompanion companion = candidate.GetBehavior<EntityBehaviorCompanion>();
            if (companion?.IsHired != true) return false;

            EntityBehaviorMortallyWoundable woundable =
                candidate.GetBehavior<EntityBehaviorMortallyWoundable>();
            return woundable?.HealthState == EnumEntityHealthState.MortallyWounded;
        }

        internal static bool IsPlayerFleeTaskOwner(object task)
        {
            return GetPlayerFleeTaskAnimal(task) != null;
        }

        static EntityAgent GetPlayerFleeTaskAnimal(object task)
        {
            if (task == null) return null;

            // Solo ampliamos tareas vanilla de huida cuyo filtro original incluye
            // jugadores. No alteramos criaturas configuradas para huir de otros tipos.
            Type taskType = task.GetType();
            bool isFleeTask = false;
            for (Type t = taskType; t != null; t = t.BaseType)
            {
                string name = t.Name;
                if (name.IndexOf("FleeEntity", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("FleeFromEntity", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    isFleeTask = true;
                    break;
                }
            }
            if (!isFleeTask || !TaskEntityCodesContainPlayer(task, "entityCodes")
                || TaskEntityCodesContainHelper(task, "skipEntityCodes")) return null;

            for (Type t = taskType; t != null; t = t.BaseType)
            {
                FieldInfo field = t.GetField("entity", BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field == null) continue;
                EntityAgent animal = field.GetValue(task) as EntityAgent;
                if (animal?.Code == null || animal is EntityPlayer || !animal.IsCreature) return null;
                return animal;
            }
            return null;
        }

        internal static bool HasNearbyFleeCandidate(object task)
        {
            // Si no pudimos encontrar un hook que filtre el Entity candidato individual,
            // no añadimos helper al filtro por código: hacerlo volvería a afectar a todos
            // los compañeros por compartir el mismo Code.Path.
            if (CompanionTargetCandidateValidationPatch.MethodCount <= 0) return false;
            EntityAgent animal = GetPlayerFleeTaskAnimal(task);
            if (animal?.World == null) return false;

            Entity[] nearby = GetNearbyCompanionCandidates(animal, 50, 50, true);
            if (nearby == null) return false;
            foreach (Entity candidate in nearby)
            {
                // A cached spatial snapshot may outlive a despawn/death by one server
                // tick; preserve the original alive-only condition at evaluation time.
                if (candidate?.Alive != true) continue;
                EntityBehaviorCompanion behavior = candidate.GetBehavior<EntityBehaviorCompanion>();
                if (behavior != null && behavior.ShouldAnimalFleeFromCompanion()) return true;
            }
            return false;
        }

        internal static bool IsAllowedFleeCandidate(object task, Entity candidate)
        {
            if (!IsCompanionCode(candidate?.Code?.Path)) return true;
            EntityAgent animal = GetPlayerFleeTaskAnimal(task);
            if (animal == null) return false;
            EntityBehaviorCompanion behavior = candidate.GetBehavior<EntityBehaviorCompanion>();
            return behavior != null && behavior.ShouldAnimalFleeFromCompanion();
        }


        static bool TaskEntityCodesContainPlayer(object task, string memberName)
        {
            object value = ReadTaskMember(task, memberName);
            if (value is string single) return IsPlayerCode(single);
            if (value is IEnumerable values)
            {
                foreach (object entry in values)
                    if (IsPlayerCode(entry?.ToString())) return true;
            }
            return false;
        }

        static bool TaskEntityCodesContainHelper(object task, string memberName)
        {
            object value = ReadTaskMember(task, memberName);
            if (value is string single) return IsHelperCode(single) || single.Trim() == "*";
            if (value is IEnumerable values)
            {
                foreach (object entry in values)
                {
                    string code = entry?.ToString();
                    if (IsHelperCode(code) || (code != null && code.Trim() == "*")) return true;
                }
            }
            return false;
        }

        static object ReadTaskMember(object task, string memberName)
        {
            if (task == null) return null;
            for (Type t = task.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo field = t.GetField(memberName, BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.IgnoreCase | BindingFlags.DeclaredOnly);
                if (field != null) return field.GetValue(task);
                PropertyInfo property = t.GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.IgnoreCase | BindingFlags.DeclaredOnly);
                if (property != null && property.GetIndexParameters().Length == 0)
                {
                    try { return property.GetValue(task, null); }
                    catch { return null; }
                }
            }
            return null;
        }

        static bool IsPlayerCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;
            string normalized = code.Trim().ToLowerInvariant();
            return normalized == "player" || normalized == "game:player";
        }

        static bool IsHelperCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;
            string normalized = code.Trim().ToLowerInvariant();
            return normalized == "helper" || normalized == "companionsmod:helper";
        }

        internal static bool IsCompanionCode(string path)
        {
            return string.Equals(path, "helper", StringComparison.OrdinalIgnoreCase);
        }
    }

    // Sistema clásico de búsqueda de objetivos (AITasks legacy).
    [HarmonyPatch(typeof(AiTaskBaseTargetable), "IsTargetEntity")]
    internal static class CompanionLegacyHostileTargetPatch
    {
        static void Postfix(object __instance, string testPath, ref bool __result)
        {
            if (__result || !CompanionHostileTargetPatches.IsCompanionCode(testPath)) return;
            if (CompanionHostileTargetPatches.IsPlayerFleeTaskOwner(__instance))
            {
                // Una tarea de huida hacia jugadores se maneja aparte de los filtros
                // ofensivos; cualquier rol contratado puede provocar esa reacción.
                if (CompanionHostileTargetPatches.HasNearbyFleeCandidate(__instance)) __result = true;
                return;
            }
            if (CompanionHostileTargetPatches.IsHostileTaskOwner(__instance)) __result = true;
        }
    }

    // Sistema refactorizado de tareas (AITasks R) utilizado también en 1.22.x.
    [HarmonyPatch(typeof(AiTaskBaseTargetableR), "CheckTargetCodes")]
    internal static class CompanionRefactoredHostileTargetPatch
    {
        static void Postfix(object __instance, string testPath, ref bool __result)
        {
            if (__result || !CompanionHostileTargetPatches.IsCompanionCode(testPath)) return;
            if (CompanionHostileTargetPatches.IsPlayerFleeTaskOwner(__instance))
            {
                // Una tarea de huida hacia jugadores se maneja aparte de los filtros
                // ofensivos; cualquier rol contratado puede provocar esa reacción.
                if (CompanionHostileTargetPatches.HasNearbyFleeCandidate(__instance)) __result = true;
                return;
            }
            if (CompanionHostileTargetPatches.IsHostileTaskOwner(__instance)) __result = true;
        }
    }

    // Filtra el Entity candidato real después de que el filtro por código haya
    // incluido helper. Además de la validación individual de huida, descarta el
    // estado MortallyWounded (KO) de objetivos hostiles para soltar ataques retenidos.
    [HarmonyPatch]
    internal static class CompanionTargetCandidateValidationPatch
    {
        internal static int MethodCount { get; private set; }

        static IEnumerable<MethodBase> TargetMethods()
        {
            MethodCount = 0;
            var seen = new HashSet<MethodBase>();
            Type[] roots = { typeof(AiTaskBaseTargetable), typeof(AiTaskBaseTargetableR) };
            BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            foreach (Type root in roots)
            {
                for (Type type = root; type != null; type = type.BaseType)
                {
                    MethodInfo[] methods = type.GetMethods(flags);
                    foreach (MethodInfo method in methods)
                    {
                        if (method.IsStatic || method.ReturnType != typeof(bool)) continue;
                        string methodName = method.Name ?? string.Empty;
                        bool targetValidation =
                            (methodName.IndexOf("Valid", StringComparison.OrdinalIgnoreCase) >= 0
                                && methodName.IndexOf("Target", StringComparison.OrdinalIgnoreCase) >= 0)
                            || methodName.IndexOf("Targetable", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!targetValidation) continue;

                        bool hasEntityArgument = false;
                        foreach (ParameterInfo parameter in method.GetParameters())
                        {
                            Type parameterType = parameter.ParameterType;
                            if (parameterType.IsByRef) parameterType = parameterType.GetElementType();
                            if (parameterType != null && typeof(Entity).IsAssignableFrom(parameterType))
                            {
                                hasEntityArgument = true;
                                break;
                            }
                        }
                        if (!hasEntityArgument || !seen.Add(method)) continue;
                        MethodCount++;
                        yield return method;
                    }
                }
            }
        }

        static bool Prefix(object __instance, object[] __args, ref bool __result)
        {
            bool fleeTask = CompanionHostileTargetPatches.IsPlayerFleeTaskOwner(__instance);
            EntityAgent taskOwner = CompanionHostileTargetPatches.GetTargetableTaskOwner(__instance);
            bool permanentlyHostileTask = !fleeTask
                && CompanionHostiles.IsHostileCode(taskOwner?.Code);
            bool retaliatoryTask = !fleeTask && !permanentlyHostileTask
                && CompanionHostileTargetPatches.IsRetaliatoryTaskOwner(__instance);
            bool hostileTask = permanentlyHostileTask || retaliatoryTask;
            if (!fleeTask && !hostileTask) return true;
            if (__args == null) return true;

            Entity candidate = null;
            foreach (object argument in __args)
            {
                // Algunos validadores reciben primero la entidad dueña de la tarea y
                // después el candidato. Elegir el primer Entity podía dejar pasar el
                // helper KO al inspeccionar el argumento equivocado.
                if (argument is Entity entityArgument
                    && CompanionHostileTargetPatches.IsCompanionCode(entityArgument.Code?.Path))
                {
                    candidate = entityArgument;
                    break;
                }
            }
            if (candidate == null) return true;

            // Este filtro se ejecuta sobre el candidato real, no sobre el code path
            // compartido por todos los helpers. También se llama al validar objetivos
            // ya adquiridos, por lo que un hostil debe soltar al compañero al entrar KO.
            if (hostileTask
                && CompanionHostileTargetPatches.IsProtectedKnockoutCompanion(candidate))
            {
                __result = false;
                return false;
            }

            if (fleeTask
                && !CompanionHostileTargetPatches.IsAllowedFleeCandidate(__instance, candidate))
            {
                __result = false;
                return false;
            }

            if (retaliatoryTask
                && !CompanionHostileTargetPatches.IsAllowedRetaliatoryCandidate(__instance, candidate))
            {
                __result = false;
                return false;
            }

            // Para hostiles permanentes se conserva toda la validación vanilla (rango,
            // visibilidad y condiciones adicionales); solo se rechaza el estado KO.
            return true;
        }
    }


    // Algunos AI tasks conservan un objetivo después de adquirirlo. Filtrar solo la
    // búsqueda inicial no es suficiente: al leer TargetEntity, los tasks hostiles deben
    // dejar de exponer al companion mientras permanece en KO (MortallyWounded).
    [HarmonyPatch]
    internal static class CompanionKnockoutActiveTargetGetterPatch
    {
        internal static int MethodCount { get; private set; }

        static IEnumerable<MethodBase> TargetMethods()
        {
            MethodCount = 0;
            var seen = new HashSet<MethodBase>();
            Type[] roots = { typeof(AiTaskBaseTargetable), typeof(AiTaskBaseTargetableR) };
            // Incluye tareas vanilla y tareas de terceros que hereden de cualquiera
            // de las dos bases compartidas; no depende de que residan en el mismo DLL.
            System.Reflection.Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();

            BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (System.Reflection.Assembly assembly in assemblies)
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch { continue; }
                if (types == null) continue;

                foreach (Type type in types)
                {
                    if (type == null) continue;
                    bool targetable = false;
                    foreach (Type root in roots)
                    {
                        if (root.IsAssignableFrom(type)) { targetable = true; break; }
                    }
                    if (!targetable) continue;

                    PropertyInfo[] properties;
                    try { properties = type.GetProperties(flags); }
                    catch { continue; }
                    foreach (PropertyInfo property in properties)
                    {
                        if (!string.Equals(property.Name, "TargetEntity", StringComparison.Ordinal)
                            || property.PropertyType != typeof(Entity)) continue;
                        MethodInfo getter = property.GetGetMethod(true);
                        if (getter == null || getter.IsStatic || !seen.Add(getter)) continue;
                        MethodCount++;
                        yield return getter;
                    }
                }
            }
        }

        static void Postfix(object __instance, ref Entity __result)
        {
            if (!CompanionHostileTargetPatches.IsProtectedKnockoutCompanion(__result)) return;

            EntityAgent taskOwner = CompanionHostileTargetPatches.GetTargetableTaskOwner(__instance);
            if (taskOwner?.World == null) return;
            if (CompanionHostiles.IsHostileCode(taskOwner.Code))
            {
                __result = null;
                return;
            }

            long nowMs = taskOwner.World.ElapsedMilliseconds;
            bool configuredRetaliator = CompanionHostiles.IsRetaliatoryCode(taskOwner.Code);
            bool sharedRetaliator = CompanionHostiles.IsFlaggedRetaliator(taskOwner.EntityId, nowMs);
            if ((configuredRetaliator || sharedRetaliator)
                && CompanionHostileTargetPatches.IsRetaliatoryTaskOwner(__instance))
            {
                __result = null;
            }
        }
    }
}
