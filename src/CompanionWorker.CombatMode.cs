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

        void ClearCombatNavigationOwnership()
        {
            combatNavigationTargetEntityId = 0L;
            combatNavigationTargetPosition = null;
            combatNavigationStand = null;
            combatNavigationTargetInWater = false;
            combatNavigationAllowsWaterTraversal = false;
            combatNavigationContainsWaterSteps = false;
        }

        void MarkCombatNavigationOwnership(long targetEntityId, bool allowWaterTraversal)
        {
            if (targetEntityId == 0L || !allowWaterTraversal || !navigating
                || path == null || pathIdx < 0 || pathIdx >= path.Count || navTarget == null
                || waterEscapeRouteActive || waterExitSearchActive
                || coordinatedTaskOwner == AutonomyIntent.WaterEscape) return;

            Entity target = sapi?.World?.GetEntityById(targetEntityId);
            if (target == null || !target.Alive || !IsHostile(target)
                || target.Pos.Dimension != entity.Pos.Dimension) return;

            bool containsWater = false;
            for (int i = Math.Max(0, pathIdx); i < path.Count; i++)
            {
                PathStep step = path[i];
                if (step.Water || step.WaterTransition)
                {
                    containsWater = true;
                    break;
                }
            }

            combatNavigationTargetEntityId = targetEntityId;
            combatNavigationTargetPosition = target.Pos.XYZ.Clone();
            combatNavigationStand = navTarget.Clone();
            combatNavigationTargetInWater = IsEntityInSwimmableWater(target);
            combatNavigationAllowsWaterTraversal = navAllowWaterTraversal;
            combatNavigationContainsWaterSteps = containsWater;
        }

        bool TryPreserveActiveCombatNavigationDuringValidation(string reason, long requiredTargetEntityId = 0L)
        {
            // Solo conserva una ruta que el A* compartido ya entregó al seguidor para
            // un objetivo concreto. No confunde una ruta de trabajo, huida o WaterEscape
            // con una aproximación de combate.
            if (!fighting || !navigating || path == null || pathIdx < 0 || pathIdx >= path.Count
                || navTarget == null || combatNavigationTargetEntityId == 0L
                || !combatNavigationAllowsWaterTraversal || !navAllowWaterTraversal
                || waterEscapeRouteActive || waterExitSearchActive
                || coordinatedTaskOwner == AutonomyIntent.WaterEscape
                || guardThreatRetreating || fleeing || retreating) return false;

            long targetId = combatNavigationTargetEntityId;
            if (requiredTargetEntityId != 0L && targetId != requiredTargetEntityId) return false;

            Entity target = sapi?.World?.GetEntityById(targetId);
            if (target == null || !target.Alive || !IsHostile(target)
                || target.Pos.Dimension != entity.Pos.Dimension
                || combatNavigationTargetPosition == null || combatNavigationStand == null
                || navTarget.DistanceTo(combatNavigationStand) > 0.45d
                || combatNavigationTargetPosition.DistanceTo(target.Pos.XYZ)
                    > CombatActiveMeleeRouteTargetDriftDistance
                || combatNavigationTargetInWater != IsEntityInSwimmableWater(target))
            {
                LogCd("combat-nav-owner-invalid", 4f,
                    "la ruta A* retenida ya no corresponde a un objetivo/estado acuático válido; permitiré revalidar desde la posición actual");
                return false;
            }

            BlockPos guardCenter = IsGuardWorkProfile() && !IsGuardSkinExcursionActive()
                ? PatrolCenter() : null;
            if (guardCenter != null && !InsideGuardRadius(target.Pos.XYZ, guardCenter)) return false;

            ResetCombatZoneNoPathGrace();
            RecordAutonomyIntent(AutonomyIntent.Combat);
            LogCd("combat-nav-owner-preserved-" + targetId, 4f,
                "conservo la ruta A* ya validada hacia el mismo objetivo durante la revalidación; grafo mixto tierra/agua habilitado="
                + combatNavigationAllowsWaterTraversal + "; pasos acuáticos=" + combatNavigationContainsWaterSteps
                + "; motivo=" + (reason ?? "validación incremental"));
            return true;
        }

        // Guardia en retirada: su ruta compartida pertenece a la evasión táctica, no a
        // una aproximación de ataque sin ruta. No la cancela la pérdida momentánea del mob
        // en el escaneo local mientras el seguidor aún está avanzando.
        bool PreserveActiveGuardThreatRetreatRoute(string reason)
        {
            if (comp?.Role != CompanionRole.Guardian || !guardThreatRetreating || !navigating)
                return false;
            if (comp.IsHired && coordinatedTaskOwner != AutonomyIntent.Combat) return false;

            RecordAutonomyIntent(AutonomyIntent.Combat);
            LogCd("guard-threat-retreat-route-preserved", 4f,
                "conservo la ruta de retirada táctica ya activa; no la confundo con una búsqueda de ataque sin ruta: "
                + (reason ?? "retirada vigente"));
            return true;
        }

        // La presencia de un hostil no equivale a una ruta de ataque. La ventana solo
        // retiene Combat brevemente; al agotarse cede el turno y permite reintentar A*.
        bool HoldCombatForUnreachableThreat(string reason, string logKey, bool wakeOnClaim = false,
            bool stopNavigation = true, bool clearHeld = true, bool preserveWorkState = false,
            long threatEntityId = 0L)
        {
            // WaterEscape usa el mismo ejecutor, pero conserva la prioridad de salida.
            if (waterEscapeRouteActive || waterExitSearchActive
                || coordinatedTaskOwner == AutonomyIntent.WaterEscape) return false;

            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (combatZoneNoPathThreatEntityId != threatEntityId
                && (combatZoneNoPathGraceActive || nowMs < combatZoneRetryAtMs))
                ResetCombatZoneNoPathGrace();
            combatZoneNoPathThreatEntityId = threatEntityId;
            if (nowMs < combatZoneRetryAtMs) return false;

            if (sleeping && !wakeOnClaim)
            {
                LogCd(logKey + "-sleep", 20f,
                    "sigo dormido: hay una amenaza sin ruta de ataque confirmada; no despertaré para perseguirla a ciegas");
                return false;
            }

            bool firstNoPathTick = !combatZoneNoPathGraceActive;
            if (firstNoPathTick)
            {
                combatZoneNoPathGraceActive = true;
                combatZoneNoPathSinceMs = nowMs;
            }

            long elapsed = nowMs - combatZoneNoPathSinceMs;
            if (elapsed >= 0L && elapsed < 2500L && comp?.IsHired == true
                && TaskCoordinatorTryClaim(AutonomyIntent.Combat, reason))
            {
                bool navigationAlreadyStopped = false;
                if (!fighting)
                {
                    fighting = true;
                    if (sleeping && wakeOnClaim) WakeUp();
                    if (!preserveWorkState && job == Job.Skin && skinTarget != null)
                    {
                        SetHeld(null);
                        StopNav();
                        navigationAlreadyStopped = true;
                        LogCd(logKey + "-suspend-skin", 5f,
                            "pauso el desollado durante la revalidación defensiva; conservaré cadáver y progreso");
                    }
                    else if (!preserveWorkState && job != Job.None)
                    {
                        ResetJob();
                        navigationAlreadyStopped = true;
                    }
                    if (wakeOnClaim) MaintainOffhandItem();
                }

                CancelBowDraw();
                if (clearHeld) SetHeld(null);
                if (stopNavigation && firstNoPathTick && !navigationAlreadyStopped) StopNav();
                RecordAutonomyIntent(AutonomyIntent.Combat);
                LogCd(logKey, 1f,
                    "hay hostiles presentes, pero todavía no hay una ruta A* de ataque validada; revalido durante una ventana limitada");
                return true;
            }

            combatZoneRetryAtMs = nowMs + 8000L;
            combatZoneNoPathGraceActive = false;
            combatZoneNoPathSinceMs = 0L;
            LogCd("combat-no-route-release", 2f,
                "libero temporalmente Combat: no hay una ruta de ataque validada; volveré a comprobar los hostiles tras el enfriamiento");
            return false;
        }

        void ResetCombatZoneNoPathGrace()
        {
            combatZoneNoPathGraceActive = false;
            combatZoneNoPathSinceMs = 0L;
            combatZoneRetryAtMs = 0L;
            combatZoneNoPathThreatEntityId = 0L;
        }

        void CacheTemporarilyUnengageableCombatTarget(Entity target, long retryMs)
        {
            if (target == null) return;
            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            BlockPos guardCenter = comp != null && comp.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Guard && comp.Order == CompanionOrder.Work
                && !IsGuardSkinExcursionActive() ? PatrolCenter() : null;
            combatPathCache.TryGetValue(target.EntityId, out CombatPathCacheEntry previous);
            combatPathCache[target.EntityId] = new CombatPathCacheEntry
            {
                Safe = false,
                TargetPosition = target.Pos.XYZ.Clone(),
                TargetInWater = IsEntityInSwimmableWater(target),
                RadiusConstrained = guardCenter != null,
                RadiusCenterX = guardCenter?.X ?? 0,
                RadiusCenterY = guardCenter?.Y ?? 0,
                RadiusCenterZ = guardCenter?.Z ?? 0,
                GuardRadius = guardCenter != null ? comp.GuardianRadius : 0f,
                FailureCount = Math.Max(1, previous.FailureCount),
                RetryAtMs = nowMs + retryMs
            };
        }
    }
}
