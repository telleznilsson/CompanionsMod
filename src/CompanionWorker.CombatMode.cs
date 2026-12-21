using System;
using System.Collections.Generic;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        long flyingMeleeTargetEntityId;
        readonly Dictionary<string, bool> combatFlightCodeCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        static bool HasFlightBehaviorMarker(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string marker = value.ToLowerInvariant();
            // No usar "float" como indicador general de vuelo. Vanilla y varios
            // mobs modded usan behaviors como floatupwhenstuck para salir de bloqueos;
            // no significa que la entidad vuele. Ese falso positivo enviaba Drifters y
            // criaturas terrestres al modo arco y podía dejarlos sin una posición de tiro.
            return marker.Contains("fly") || marker.Contains("flight") || marker.Contains("hover")
                || marker.Contains("airborne") || marker.Contains("winged") || marker.Contains("levitat")
                || marker.Contains("takeoff") || marker.Contains("landing") || marker.Contains("glide");
        }

        static bool HasFlightEntityCode(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string marker = value.ToLowerInvariant();
            if (marker.Contains("flying") || marker.Contains("flyer") || marker.Contains("airborne")
                || marker.Contains("hover") || marker.Contains("levitat") || marker.Contains("winged")
                || marker.Contains("glide")
                // Eldritch Monsters: Unstables se desplazan en vuelo hacia el objetivo;
                // los Wraiths usan un desplazamiento de planeo/fase.
                || marker.Contains("monsterunstable") || marker.Contains("wraith")
                || marker.Contains("willowisp")) return true;

            string[] tokens = marker.Split(new[] { ':', '/', '\\', '-', '_', '.', ' ' },
                StringSplitOptions.RemoveEmptyEntries);
            foreach (string token in tokens)
            {
                switch (token)
                {
                    case "fly": case "bat": case "bird": case "dragon": case "drake":
                    case "wyvern": case "harpy": case "griffin": case "gryphon": case "gargoyle":
                    case "pterodactyl": case "eagle": case "hawk": case "raven":
                    case "owl": case "vulture": case "wisp": case "wraith": case "moth": case "butterfly":
                    case "bee": case "wasp": case "mosquito":
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Clasificación genérica para combate aéreo. Se apoya en flags explícitos,
        /// nombres de entidad con tokens inequívocos y comportamientos/tareas de vuelo.
        /// No deduce vuelo solo por la diferencia de altura: una criatura en escalera,
        /// plataforma o pendiente no debe activar el modo de arco por error.
        /// </summary>
        bool IsFlyingCombatTarget(Entity target)
        {
            if (target == null || !target.Alive) return false;

            string detectionSource = null;
            try
            {
                string[] flags = { "flying", "isFlying", "canFly", "fly", "isAirborne" };
                foreach (string flag in flags)
                {
                    if (target.Attributes?.GetBool(flag, false) == true)
                    {
                        detectionSource = "Attributes." + flag;
                        break;
                    }
                    if (target.WatchedAttributes?.GetBool(flag, false) == true)
                    {
                        detectionSource = "WatchedAttributes." + flag;
                        break;
                    }
                }
            }
            catch { }
            if (detectionSource != null)
            {
                LogCd("combat-flight-source-" + target.EntityId, 30f,
                    "objetivo clasificado como volador por indicador explícito " + detectionSource
                    + "; code=" + target.Code + "; posY=" + target.Pos.Y.ToString("0.00"));
                return true;
            }

            string codeKey = target.Code?.Path ?? target.GetType().FullName ?? target.GetType().Name;
            if (combatFlightCodeCache.TryGetValue(codeKey, out bool cachedFlight)) return cachedFlight;

            bool detected = HasFlightEntityCode(codeKey) || HasFlightEntityCode(target.GetType().Name);
            if (detected) detectionSource = "entity-code/type:" + codeKey + "/" + target.GetType().Name;
            if (!detected)
            {
                try
                {
                    JsonObject[] behaviors = target.Properties?.Server?.BehaviorsAsJsonObj;
                    if (behaviors != null)
                    {
                        foreach (JsonObject behavior in behaviors)
                        {
                            string behaviorCode = behavior?["code"].AsString("") ?? "";
                            if (HasFlightBehaviorMarker(behaviorCode))
                            {
                                detected = true;
                                detectionSource = "behavior:" + behaviorCode;
                                break;
                            }

                            if (!string.Equals(behaviorCode, "taskai", StringComparison.OrdinalIgnoreCase)) continue;
                            JsonObject[] tasks = behavior["aitasks"].AsArray();
                            if (tasks == null) continue;
                            foreach (JsonObject task in tasks)
                            {
                                string taskCode = task?["code"].AsString("") ?? "";
                                if (HasFlightBehaviorMarker(taskCode))
                                {
                                    detected = true;
                                    detectionSource = "taskai:" + taskCode;
                                    break;
                                }
                            }
                            if (detected) break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogCd("combat-flight-detect-" + target.EntityId, 30f,
                        "no pude inspeccionar la definición aérea de " + target.Code + ": " + ex.Message);
                }
            }

            if (detected)
                LogCd("combat-flight-source-" + target.EntityId, 30f,
                    "objetivo clasificado como volador por " + (detectionSource ?? "regla de vuelo")
                    + "; code=" + target.Code + "; posY=" + target.Pos.Y.ToString("0.00"));

            // Las definiciones de entidad son estáticas por code; cachearlas evita
            // recorrer BehaviorsAsJsonObj en cada tick y en cada candidato cercano.
            if (combatFlightCodeCache.Count >= 256) combatFlightCodeCache.Clear();
            combatFlightCodeCache[codeKey] = detected;
            return detected;
        }

        /// <summary>
        /// Selección melee con histéresis: entra solo dentro de 2.4 bloques y conserva
        /// melee hasta 2.9. También usa un margen vertical algo mayor al conservar el
        /// modo, evitando alternar arco/espada al oscilar una criatura en vuelo.
        /// </summary>
        double CombatTargetBodyVerticalDelta(Entity target)
        {
            if (target == null) return double.MaxValue;
            double targetBodyY = target.Pos.Y
                + (target.SelectionBox.Y1 + target.SelectionBox.Y2) * 0.5;
            double companionBodyY = entity.Pos.Y + Math.Max(0.35, entity.LocalEyePos.Y * 0.65);
            return Math.Abs(targetBodyY - companionBodyY);
        }

        double CombatMeleeBodyDistanceFrom(Vec3d attackerFeet, Entity target, double fallbackDistance)
        {
            if (attackerFeet == null || target == null) return fallbackDistance;
            Cuboidf box = target.SelectionBox;
            bool moddedTarget = !string.Equals(target.Code?.Domain, "game", StringComparison.OrdinalIgnoreCase);
            bool nonStandardBody = moddedTarget || IsFlyingCombatTarget(target)
                || box.X2 - box.X1 > 0.95f || box.Z2 - box.Z1 > 0.95f
                || box.Y2 - box.Y1 > 2.2f;
            // Las entidades vanilla de tamaño habitual conservan exactamente el alcance
            // basado en su origen. Las hitboxes modded/grandes/aéreas usan su volumen real.
            if (!nonStandardBody) return fallbackDistance;

            // Medir desde el centro corporal del atacante hasta el volumen seleccionable
            // del enemigo. Limita el error de usar siempre el origen de la entidad, sobre
            // todo en criaturas grandes o alargadas de otros mods.
            double sourceX = attackerFeet.X - target.Pos.X;
            double sourceY = attackerFeet.Y + Math.Max(0.25, entity.LocalEyePos.Y * 0.55) - target.Pos.Y;
            double sourceZ = attackerFeet.Z - target.Pos.Z;
            double dx = sourceX < box.X1 ? box.X1 - sourceX : sourceX > box.X2 ? sourceX - box.X2 : 0d;
            double dy = sourceY < box.Y1 ? box.Y1 - sourceY : sourceY > box.Y2 ? sourceY - box.Y2 : 0d;
            double dz = sourceZ < box.Z1 ? box.Z1 - sourceZ : sourceZ > box.Z2 ? sourceZ - box.Z2 : 0d;
            double bodyDistance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            return Math.Min(fallbackDistance, bodyDistance);
        }

        double CombatMeleeBodyDistance(Entity target, double centerDistance)
        {
            return CombatMeleeBodyDistanceFrom(entity?.Pos?.XYZ, target, centerDistance);
        }

        bool IsMeleeReachableCombatTarget(Entity target, double distance3D)
        {
            if (target == null || !target.Alive) return false;
            double bodyDistance = CombatMeleeBodyDistance(target, distance3D);
            if (!IsFlyingCombatTarget(target)) return bodyDistance <= 2.4d;

            bool alreadyMelee = flyingMeleeTargetEntityId == target.EntityId;
            double maxDistance = alreadyMelee ? 2.9d : 2.4d;
            double maxVerticalDelta = alreadyMelee ? 1.50d : 1.15d;
            // La línea de golpe se comprueba en el propio motor melee, que puede
            // buscar una aproximación lateral. Aquí solo decidimos si el volumen real
            // está dentro del rango vertical/horizontal efectivo para intentar melee.
            return bodyDistance <= maxDistance
                && CombatTargetBodyVerticalDelta(target) <= maxVerticalDelta;
        }

        bool IsFlyingMeleeApproachable(Entity target, double distance3D)
        {
            if (target == null || !target.Alive || !IsFlyingCombatTarget(target)) return false;
            // Sin arco, todavía puede acercarse a una criatura que está descendiendo o
            // se encuentra a la misma altura. No perseguir voladores que siguen fuera
            // del alcance vertical ni abandonar la zona para alcanzarlos.
            return CombatMeleeBodyDistance(target, distance3D) <= 4.5d
                && CombatTargetBodyVerticalDelta(target) <= 1.65d;
        }

        bool HasCombatBowAndAmmo()
        {
            return FindBowSlot()?.Itemstack != null && FindArrowSlot()?.Itemstack != null;
        }

        BlockPos GetCombatPathGuardCenter(bool stormDefense, bool damageResponse, bool escort)
        {
            // Debe coincidir con el contexto que usa TryFight al seleccionar el objetivo:
            // daño recibido, Escolta, tormenta y excursión de desollado son burbujas locales,
            // no rutas restringidas al centro de patrulla del Guardia.
            if (stormDefense || damageResponse || escort
                || !IsGuardWorkProfile() || IsGuardSkinExcursionActive()) return null;
            return PatrolCenter();
        }

        void CacheTemporarilyUnengageableCombatTarget(Entity target, long retryMs,
            BlockPos guardCenter)
        {
            if (target == null) return;
            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            bool hasPreviousEntry = combatPathCache.TryGetValue(target.EntityId,
                out CombatPathCacheEntry previous);
            bool hasPrevious = hasPreviousEntry && CombatPathContextMatches(previous, guardCenter);
            combatPathCache[target.EntityId] = new CombatPathCacheEntry
            {
                Safe = false,
                TargetPosition = target.Pos.XYZ.Clone(),
                RadiusConstrained = guardCenter != null,
                RadiusCenterX = guardCenter?.X ?? 0,
                RadiusCenterY = guardCenter?.Y ?? 0,
                RadiusCenterZ = guardCenter?.Z ?? 0,
                GuardRadius = guardCenter != null ? comp.GuardianRadius : 0f,
                FailureCount = hasPrevious ? Math.Max(1, previous.FailureCount) : 1,
                RetryAtMs = nowMs + retryMs,
                // La validación A* depende del contexto de patrulla; el aplazamiento
                // de arco pertenece al EntityId y se conserva aun si cambió ese contexto.
                BowFallbackRetryAtMs = hasPreviousEntry ? previous.BowFallbackRetryAtMs : 0L,
                BowFallbackTargetPosition = hasPreviousEntry ? previous.BowFallbackTargetPosition : null,
                BowFallbackHoldWhenLineOfSight = hasPreviousEntry && previous.BowFallbackHoldWhenLineOfSight
            };
        }

        // Una trayectoria balística imposible sigue permitiendo melee solo en el
        // margen corto. En cambio, no encontrar una posición de tiro por paredes,
        // techo o desnivel permite solicitar una ruta A* terrestre moderada.
        const double CombatBowMeleeFallbackMaxDistance = 7.0d;
        const double CombatBowMeleeFallbackMaxRouteLength = 15.0d;
        const double CombatBowNoStandApproachMaxDistance = 18.0d;
        const double CombatBowNoStandApproachMaxRouteLength = 28.0d;

        void CacheBowMeleeFallback(Entity target, long retryMs, BlockPos guardCenter = null,
            bool holdWhenLineOfSight = false)
        {
            if (target == null || !target.Alive || target.Pos == null) return;
            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            combatPathCache.TryGetValue(target.EntityId, out CombatPathCacheEntry cached);
            if (!CombatPathContextMatches(cached, guardCenter)) cached = default;
            cached.RadiusConstrained = guardCenter != null;
            cached.RadiusCenterX = guardCenter?.X ?? 0;
            cached.RadiusCenterY = guardCenter?.Y ?? 0;
            cached.RadiusCenterZ = guardCenter?.Z ?? 0;
            cached.GuardRadius = guardCenter != null ? comp.GuardianRadius : 0f;
            cached.BowFallbackRetryAtMs = nowMs + Math.Max(1000L, retryMs);
            cached.BowFallbackTargetPosition = target.Pos.XYZ.Clone();
            cached.BowFallbackHoldWhenLineOfSight = holdWhenLineOfSight;
            combatPathCache[target.EntityId] = cached;
        }

        void CacheUnusableBowShot(Entity target, BlockPos guardCenter, string failureReason)
        {
            if (target == null || !target.Alive || target.Pos == null || entity?.Pos == null) return;
            double bodyDistance = CombatMeleeBodyDistance(target,
                entity.Pos.XYZ.DistanceTo(target.Pos.XYZ));
            bool flyingTarget = IsFlyingCombatTarget(target);
            bool flyingMeleeReachable = !flyingTarget
                || IsMeleeReachableCombatTarget(target, entity.Pos.XYZ.DistanceTo(target.Pos.XYZ));
            if (flyingTarget && !flyingMeleeReachable)
            {
                bowMeleeFallbackTargetEntityId = 0L;
                CacheTemporarilyUnengageableCombatTarget(target, 6500L, guardCenter);
                CacheBowMeleeFallback(target, 6500L, guardCenter, holdWhenLineOfSight: true);
                if (IsCurrentCombatTarget(target))
                    TraceCombatTargetLost(failureReason + "; volador fuera del alcance melee; aplazo el objetivo");
                LogCd("combat-bow-shot-unusable-flying-" + target.EntityId, 8f,
                    failureReason + "; el volador no es alcanzable por melee; no repetiré el disparo hasta revalidar");
                return;
            }
            CacheBowMeleeFallback(target, 6500L, guardCenter, holdWhenLineOfSight: true);
            if (bodyDistance > CombatBowMeleeFallbackMaxDistance)
            {
                // Una flecha que el motor no puede resolver no debe transformar una
                // amenaza lejana en una persecución melee. Solo se reintenta el arco.
                bowMeleeFallbackTargetEntityId = 0L;
                if (IsCurrentCombatTarget(target))
                    TraceCombatTargetLost(failureReason + "; fuera del alcance melee razonable; aplazo el objetivo");
                LogCd("combat-bow-shot-unusable-deferred-" + target.EntityId, 8f,
                    failureReason + "; distancia corporal=" + bodyDistance.ToString("0.0")
                    + "; no perseguiré con melee ni repetiré el tensado hasta reintentar");
            }
            else
            {
                // A corta distancia se permite pasar a melee, pero la selección debe
                // volver a validar una aproximación A* antes de equipar/atacar.
                bowMeleeFallbackTargetEntityId = target.EntityId;
                LogCd("combat-bow-shot-unusable-melee-" + target.EntityId, 8f,
                    failureReason + "; el objetivo está cerca; usaré melee solo tras validar A*");
            }
        }

        void ClearBowMeleeFallback(Entity target)
        {
            if (target == null || !combatPathCache.TryGetValue(target.EntityId,
                out CombatPathCacheEntry cached)) return;
            if (cached.BowFallbackRetryAtMs == 0L && cached.BowFallbackTargetPosition == null
                && !cached.BowFallbackHoldWhenLineOfSight) return;
            cached.BowFallbackRetryAtMs = 0L;
            cached.BowFallbackTargetPosition = null;
            cached.BowFallbackHoldWhenLineOfSight = false;
            combatPathCache[target.EntityId] = cached;
        }

        bool IsDistantBowMeleeFallbackDeferred(Entity target, BlockPos guardCenter = null)
        {
            if (target == null || target.Pos == null
                || !combatPathCache.TryGetValue(target.EntityId, out CombatPathCacheEntry cached)
                || !CombatPathContextMatches(cached, guardCenter))
                return false;
            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (cached.BowFallbackRetryAtMs <= nowMs || cached.BowFallbackTargetPosition == null)
                return false;
            if (cached.BowFallbackTargetPosition.DistanceTo(target.Pos.XYZ) > 3.0d)
                return false;
            double bodyDistance = CombatMeleeBodyDistance(target,
                entity?.Pos?.XYZ?.DistanceTo(target.Pos.XYZ) ?? double.MaxValue);
            double maxDistance = cached.BowFallbackHoldWhenLineOfSight
                ? CombatBowMeleeFallbackMaxDistance
                : CombatBowNoStandApproachMaxDistance;
            return bodyDistance > maxDistance;
        }

        bool IsBowMeleeFallbackHoldActive(Entity target, BlockPos guardCenter)
        {
            if (target == null || target.Pos == null
                || !combatPathCache.TryGetValue(target.EntityId, out CombatPathCacheEntry cached))
                return false;
            if (!CombatPathContextMatches(cached, guardCenter)
                || !cached.BowFallbackHoldWhenLineOfSight
                || cached.BowFallbackRetryAtMs <= (sapi?.World?.ElapsedMilliseconds ?? 0L)
                || cached.BowFallbackTargetPosition == null)
                return false;
            // La solución balística imposible pertenece a esta posición aproximada del
            // objetivo. Un desplazamiento mayor permite volver a evaluar el proyectil.
            return cached.BowFallbackTargetPosition.DistanceTo(target.Pos.XYZ) <= 3.0d;
        }

        double GetCombatRouteLength(Vec3d origin, List<PathStep> route)
        {
            if (origin == null || route == null) return double.MaxValue;
            if (route.Count == 0) return 0d;
            Vec3d previous = origin;
            double length = 0d;
            foreach (PathStep step in route)
            {
                if (step.Target == null) continue;
                if (step.Kind == StepKind.Leap && step.LeapFrom != null)
                {
                    length += previous.DistanceTo(step.LeapFrom);
                    length += step.LeapFrom.DistanceTo(step.Target);
                }
                else
                {
                    length += previous.DistanceTo(step.Target);
                }
                previous = step.Target;
            }
            return length;
        }
    }
}
