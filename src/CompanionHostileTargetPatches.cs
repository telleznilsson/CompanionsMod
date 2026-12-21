using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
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
            Entity[] nearby = owner.World.GetEntitiesAround(owner.Pos.XYZ, 18f, 12f,
                candidate => candidate is EntityPlayerBot);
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
            // Lista permanente: reglas JSON + respaldo vanilla. Los poachers quedan
            // habilitados solo cuando el NPC candidato ya recibio dano de ese mismo mob.
            return CompanionHostiles.IsHostileCode(owner?.Code) || IsRetaliatoryTaskOwner(task);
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
            if (CompanionFleeCandidateFilterPatch.MethodCount <= 0) return false;
            EntityAgent animal = GetPlayerFleeTaskAnimal(task);
            if (animal?.World == null) return false;

            Entity[] nearby = animal.World.GetEntitiesAround(animal.Pos.XYZ, 50f, 50f,
                candidate => candidate != null && candidate.Alive && IsCompanionCode(candidate.Code?.Path));
            if (nearby == null) return false;
            foreach (Entity candidate in nearby)
            {
                EntityBehaviorCompanion behavior = candidate?.GetBehavior<EntityBehaviorCompanion>();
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

    // Filtra el Entity candidato real de FleeEntity. El filtro adicional garantiza
    // que solo se incluya al helper que realmente está contratado, sin cambiar el
    // comportamiento de NPCs libres que comparten el mismo código de entidad.
    [HarmonyPatch]
    internal static class CompanionFleeCandidateFilterPatch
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
            bool retaliatoryTask = !fleeTask
                && CompanionHostileTargetPatches.IsRetaliatoryTaskOwner(__instance);
            if (!fleeTask && !retaliatoryTask) return true;
            if (__args == null) return true;

            Entity candidate = null;
            foreach (object argument in __args)
            {
                if (argument is Entity entityArgument)
                {
                    candidate = entityArgument;
                    break;
                }
            }
            if (!CompanionHostileTargetPatches.IsCompanionCode(candidate?.Code?.Path)) return true;

            bool allowed = fleeTask
                ? CompanionHostileTargetPatches.IsAllowedFleeCandidate(__instance, candidate)
                : CompanionHostileTargetPatches.IsAllowedRetaliatoryCandidate(__instance, candidate);
            if (!allowed)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }
}
