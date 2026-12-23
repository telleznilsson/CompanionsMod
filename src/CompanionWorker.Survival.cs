using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        enum SurvivalMotorPhase : byte
        {
            Water,
            Unhired,
            MedicalCare,
            HiredCritical
        }

        sealed class SurvivalLearningObservation
        {
            public float[] Features;
            public long StartedAtMs;
            public long TargetEntityId;
        }

        readonly Dictionary<DecisionLearningAction, SurvivalLearningObservation> survivalLearningObservations =
            new Dictionary<DecisionLearningAction, SurvivalLearningObservation>();

        const string PreservationTrappedAttribute = "companion:preservationTrapped";
        const string PreservationExitHeightAttribute = "companion:preservationExitHeight";
        const string PreservationDimensionAttribute = "companion:preservationDimension";
        const string PreservationHelpSentAttribute = "companion:preservationHelpSent";

        bool preservationStateLoaded;
        bool preservationTrapped;
        bool preservationHelpNoticeSent;
        bool preservationFallTracking;
        bool preservationRecoveryProbePending;
        bool preservationRouteActive;
        bool preservationControlPrepared;
        int preservationTrackerDimension = int.MinValue;
        int preservationStoredDimension;
        double preservationFallStartY;
        double preservationExitHeight;
        Vec3d preservationLastGroundedPosition;
        Vec3d preservationLastObservedPosition;
        Vec3d preservationFallStartPosition;
        Vec3d preservationExitTarget;
        long preservationProbeStartedAtMs;
        long preservationNextProbeAtMs;
        long preservationNextHelpNoticeAtMs;

        bool ShouldContinueAquaticMeleeCombat()
        {
            if (comp?.IsHired != true || entity?.Pos == null || sapi?.World == null
                || !fighting || retreating || fleeing || damageResponseFleeActive
                || combatDiagnosticTargetEntityId == 0L || HasCombatBowAndAmmo()) return false;

            Entity target = sapi.World.GetEntityById(combatDiagnosticTargetEntityId);
            if (target == null || !target.Alive || !IsHostile(target)
                || target.Pos.Dimension != entity.Pos.Dimension
                || !IsEntityInSwimmableWater(target))
            {
                aquaticCombatOpportunityTargetEntityId = 0L;
                aquaticCombatOpportunityUntilMs = 0L;
                return false;
            }

            // No permitir que una amenaza acuática meramente visible convierta una
            // emergencia sin ruta de ataque en una inmersión indefinida. Se concede
            // una ventana breve para que el selector inicial valide A*; después solo
            // una ruta positiva o una navegación de combate ya activa puede mantener
            // suspendida la salida de emergencia.
            if (FindWeaponSlot()?.Itemstack == null)
            {
                aquaticCombatOpportunityTargetEntityId = 0L;
                aquaticCombatOpportunityUntilMs = 0L;
                return false;
            }
            if (combatPathCache.TryGetValue(target.EntityId, out CombatPathCacheEntry cached))
            {
                if (!cached.TargetInWater)
                {
                    combatPathCache.Remove(target.EntityId);
                    ClearCombatTargetPathFailure(target);
                }
                else
                {
                    aquaticCombatOpportunityTargetEntityId = 0L;
                    aquaticCombatOpportunityUntilMs = 0L;
                    if (!cached.Safe || cached.Stand == null || cached.TargetPosition == null
                        || cached.TargetPosition.DistanceTo(target.Pos.XYZ) > CombatActiveMeleeRouteTargetDriftDistance)
                        return false;
                    BlockPos guardCenter = IsGuardWorkProfile() ? PatrolCenter() : null;
                    return CombatPathContextMatches(cached, guardCenter);
                }
            }
            if (navigating && navAllowWaterTraversal && path != null && pathIdx < path.Count
                && combatDiagnosticTargetEntityId == target.EntityId)
            {
                aquaticCombatOpportunityTargetEntityId = 0L;
                aquaticCombatOpportunityUntilMs = 0L;
                return true;
            }

            long nowMs = sapi.World.ElapsedMilliseconds;
            if (aquaticCombatOpportunityTargetEntityId != target.EntityId)
            {
                aquaticCombatOpportunityTargetEntityId = target.EntityId;
                aquaticCombatOpportunityUntilMs = nowMs + 3500L;
            }
            return nowMs <= aquaticCombatOpportunityUntilMs;
        }

        /// <summary>
        /// Punto único de decisión para las acciones de supervivencia. Los métodos
        /// especializados conservan sus reglas y ejecuciones; este motor define el
        /// orden, las interrupciones y el aprendizaje común.
        /// </summary>
        bool TickSurvivalMotor(float dt, SurvivalMotorPhase phase, CompanionRole role,
            CompanionOrder order, bool escortMode, bool recollectionCloseDefense)
        {
            switch (phase)
            {
                case SurvivalMotorPhase.Water:
                {
                    EnsurePreservationStateLoaded();
                    bool shallowWading = IsShallowWadingContact(dt);
                    bool shallowCombatRoute = shallowWading && HasActiveShallowWadingRoute();
                    bool hasWaterContact = entity.Swimming || entity.FeetInLiquid;
                    // Swimming puede persistir brevemente en una lámina de un bloque;
                    // la profundidad validada por A* distingue Wade de natación real.
                    bool deepWaterContact = !shallowWading && (entity.Swimming
                        || (entity.FeetInLiquid && waterContactDepthSampleValid && waterContactDepthSample > 1));
                    bool waterEscapePathInProgress = waterEscapeActive && waterEscapeRouteActive && navigating;
                    bool shouldRunWaterEscape = deepWaterContact
                        || (waterEscapeActive && hasWaterContact && (!shallowWading || waterEscapePathInProgress))
                        || (hasWaterContact && !shallowWading && !shallowCombatRoute);
                    if (shallowWading) SyncWaterAnimationWithPhysics();
                    if (shouldRunWaterEscape)
                    {
                        waterDryTimer = 0f;
                        waterDrySamples = 0;
                        if (ShouldContinueAquaticMeleeCombat())
                        {
                            if (waterEscapeActive || coordinatedTaskOwner == AutonomyIntent.WaterEscape)
                            {
                                CancelNavigationForWaterEscape();
                                waterEscapeActive = false;
                                waterEscapeRetryTimer = 0f;
                                CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalWaterEscape,
                                    DecisionLearningOutcome.Interrupted);
                                if (comp.IsHired && coordinatedTaskOwner == AutonomyIntent.WaterEscape)
                                    TaskCoordinatorComplete(AutonomyIntent.WaterEscape,
                                        "el objetivo melee válido está en agua; cedo la emergencia al combate acuático");
                                LogCd("water-escape-yield-aquatic-combat", 4f,
                                    "no fuerzo la salida del agua: conservo el combate melee contra el objetivo acuático confirmado");
                            }
                            SyncWaterAnimationWithPhysics();
                            return false;
                        }
                        if (comp.IsHired && !TaskCoordinatorTryClaim(AutonomyIntent.WaterEscape,
                            "salir del agua antes de cualquier otra decisión")) return true;
                        if (comp.IsHired) RecordAutonomyIntent(AutonomyIntent.WaterEscape);
                        if (!waterEscapeActive)
                        {
                            waterEscapeActive = true;
                            CancelNavigationForWaterEscape();
                            ResetWaterExitRetryState();
                            waterEscapeRetryTimer = 0f;
                        }
                        BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalWaterEscape);
                        TickSurvivalLearningMaintenance();
                        TickWaterEscapeNavigation(dt);
                        return true;
                    }
                    if (shallowWading && !waterEscapeActive)
                    {
                        // Una ruta de evacuación anterior puede haber terminado justo
                        // cuando el cuerpo aún toca una lámina de un bloque. Esa superficie
                        // ya es transitable: liberar el propietario residual, no volver a
                        // reclamar WaterEscape cada tick.
                        if (comp.IsHired && coordinatedTaskOwner == AutonomyIntent.WaterEscape)
                        {
                            CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalWaterEscape,
                                DecisionLearningOutcome.Interrupted);
                            TaskCoordinatorComplete(AutonomyIntent.WaterEscape,
                                "el contacto actual es vadeo de profundidad 1, no una emergencia acuática");
                        }
                        SyncWaterAnimationWithPhysics();
                        LogCd("astar-shallow-wade-no-escape", 5f,
                            shallowCombatRoute
                                ? "estoy vadeando agua de profundidad 1; conservo la ruta A* de combate validada y camino sin animación de nado"
                                : "estoy vadeando agua de profundidad 1; camino como en terreno somero y no vuelvo a activar la salida de emergencia");
                    }
                    if (waterEscapeActive || swimming)
                    {
                        // Swimming/FeetInLiquid puede fluctuar un tick al rozar una orilla,
                        // entre bloques de agua o durante un salto. No liberar WaterEscape
                        // por una única muestra seca: exigimos tiempo y varias observaciones
                        // consecutivas antes de declarar que el acompañante salió realmente.
                        waterDrySamples++;
                        waterDryTimer += Math.Min(0.25f, Math.Max(0f, dt));
                        if (waterDrySamples < 3 || waterDryTimer < 0.75f)
                        {
                            SetJump(false);
                            return true;
                        }
                        EndSwim();
                        waterEscapeActive = false;
                        if (comp.IsHired && coordinatedTaskOwner == AutonomyIntent.WaterEscape)
                            TaskCoordinatorComplete(AutonomyIntent.WaterEscape, "ya estoy fuera del agua");
                        CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalWaterEscape,
                            DecisionLearningOutcome.Success);
                    }
                    TickPreservationFallTracker();
                    TickPreservationFallAssessment();
                    if (preservationTrapped) TryNotifyPreservationHelp();
                    TickSurvivalLearningMaintenance();
                    return false;
                }

                case SurvivalMotorPhase.Unhired:
                    if (TryFlee(dt))
                    {
                        RecordAutonomyIntent(AutonomyIntent.Flee);
                        return true;
                    }
                    return false;

                case SurvivalMotorPhase.MedicalCare:
                    TickSurvivalMedicalCare();
                    return false;

                case SurvivalMotorPhase.HiredCritical:
                    Entity recentDamageThreat = FindNearestRecentDamageThreatForDefense();
                    bool damageResponsePending = recentDamageThreat != null
                        || damageResponseCombatActive || damageResponseFleeActive;
                    if (damageResponsePending)
                        BeginDamageResponseLearning(recentDamageThreat);

                    if (TickHealthRetreat())
                    {
                        RecordAutonomyIntent(AutonomyIntent.HealthRetreat);
                        return true;
                    }
                    EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
                    if (!retreating && health != null && health.MaxHealth > 0f
                        && health.Health / health.MaxHealth >= HealthRetreatResume)
                        CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalHealthRetreat,
                            DecisionLearningOutcome.Success);

                    // Daño real de un atacante hostil interrumpe cualquier profesión y
                    // cualquier orden (incluidos Seguir/Pausa). El rol elige la respuesta:
                    // Guardian/defensa cercana combate; los perfiles productivos se retiran.
                    // El estado de trabajo se conserva para reanudarse al despejar la zona.
                    if (damageResponsePending)
                    {
                        bool useCombatResponse = !damageResponseFleeActive
                            && (role == CompanionRole.Guardian || recollectionCloseDefense);
                        if (useCombatResponse)
                        {
                            if (TryFight(damageResponse: true, preferredThreat: recentDamageThreat))
                            {
                                RecordAutonomyIntent(AutonomyIntent.Combat);
                                return true;
                            }
                        }
                        else if (TryFlee(dt, recentDamageThreat, preserveWorkState: true))
                        {
                            RecordAutonomyIntent(AutonomyIntent.Flee);
                            return true;
                        }
                    }

                    if (TickTemporalStormSafety(dt))
                    {
                        if (temporalStormSafetyActive)
                            BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalStormSafety);
                        return true;
                    }
                    if (!temporalStormSafetyActive)
                        CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalStormSafety,
                            DecisionLearningOutcome.Success);

                    if ((role == CompanionRole.Guardian && (escortMode || order != CompanionOrder.Follow))
                        || recollectionCloseDefense)
                    {
                        if (TryFight())
                        {
                            RecordAutonomyIntent(AutonomyIntent.Combat);
                            return true;
                        }
                    }
                    if (role != CompanionRole.Guardian && order != CompanionOrder.Follow && TryFlee(dt))
                    {
                        RecordAutonomyIntent(AutonomyIntent.Flee);
                        return true;
                    }

                    if (TickRescueCompanion(dt))
                    {
                        RecordAutonomyIntent(AutonomyIntent.Rescue);
                        return true;
                    }
                    if (TickPreservationRecovery(dt, order)) return true;
                    return false;
            }
            return false;
        }

        void TickSurvivalMedicalCare()
        {
            // No gastar consumibles en mitad de una amenaza inmediata. La fase crítica
            // posterior reclama retirada/combate/huida y la curación se reintentará cuando
            // la zona vuelva a estar despejada.
            if (comp?.IsHired == true && !retreating
                && (damageResponseCombatActive || damageResponseFleeActive))
            {
                LogCd("medical-care-blocked-combat-response", 6f,
                    "aplazo la medicina mientras la respuesta defensiva mantiene el combate; volveré a intentarlo al iniciar la retirada segura");
                return;
            }

            if (comp?.IsHired == true && sapi?.World != null
                && sapi.World.GetNearestEntity(entity.Pos.XYZ, 8f, 5f, e => IsHostile(e)) != null)
            {
                LogCd("medical-care-blocked-near-threat", 6f,
                    "no consumo medicina: todavía hay un hostil a menos de 8 bloques; primero debo alejarme y encontrar un punto seguro");
                return;
            }

            float[] features = null;
            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            if (health != null && health.MaxHealth > 0f && health.MaxHealth - health.Health >= 0.5f
                && comp?.IsHired == true && HasHealingItem())
            {
                features = BuildSurvivalLearningFeatures(DecisionLearningAction.SurvivalMedicalCare);
            }

            TryHeal();
            if (healedItemThisTick && features != null)
                RecordDecisionOutcome(features, DecisionLearningOutcome.Success, 0f);
        }

        float[] BuildSurvivalLearningFeatures(DecisionLearningAction action, Entity target = null,
            Vec3d routeTarget = null, bool pathConfirmed = false, double actionQuality = 0.5d)
        {
            Vec3d currentPosition = entity != null && entity.Pos != null ? entity.Pos.XYZ : null;
            GetDecisionWorldContext(currentPosition, out int hostiles, out double nearestHostile,
                out double nearestAlly, out double terrainRisk, out double supportConfidence,
                out float awarenessCoverage, out float hazardDensity, out float liquidDensity);

            EntityBehaviorHealth ownHealth = entity?.GetBehavior<EntityBehaviorHealth>();
            double ownHealthFraction = ownHealth != null && ownHealth.MaxHealth > 0f
                ? ownHealth.Health / ownHealth.MaxHealth : 1d;
            double targetDistance = nearestHostile;
            double targetHealthFraction = 0.5d;
            double verticalDelta = 0d;
            double heightGain = 0d;
            double targetKind = 0d;
            if (target != null && entity?.Pos != null && target.Pos != null)
            {
                targetDistance = entity.Pos.XYZ.DistanceTo(target.Pos.XYZ);
                verticalDelta = target.Pos.Y - entity.Pos.Y;
                EntityBehaviorHealth targetHealth = target.GetBehavior<EntityBehaviorHealth>();
                if (targetHealth != null && targetHealth.MaxHealth > 0f)
                    targetHealthFraction = targetHealth.Health / targetHealth.MaxHealth;
                // Rasgo estable entre procesos: nunca usar GetHashCode() de cadena,
                // cuyo resultado puede variar entre sesiones de .NET.
                targetKind = targetHealth != null ? 1d : 0.25d;
            }
            if (routeTarget != null && entity?.Pos != null)
            {
                targetDistance = entity.Pos.XYZ.DistanceTo(routeTarget);
                verticalDelta = routeTarget.Y - entity.Pos.Y;
                heightGain = Math.Max(0d, verticalDelta);
            }

            return BuildDecisionFeatures(DecisionLearningDomain.Survival, action,
                targetDistance, verticalDelta, terrainRisk, 0d, hostiles, nearestHostile,
                target != null || routeTarget != null, nearestAlly, heightGain, pathConfirmed, supportConfidence,
                0, targetKind, awarenessCoverage: awarenessCoverage,
                hazardDensity: hazardDensity, liquidDensity: liquidDensity,
                ownHealth: ownHealthFraction, targetHealth: targetHealthFraction,
                actionQuality: actionQuality);
        }

        internal void RegisterDamageResponsePending(Entity attacker)
        {
            if (comp?.IsHired != true || entity?.Pos == null || attacker == null || attacker.Pos == null
                || !attacker.Alive || attacker.Pos.Dimension != entity.Pos.Dimension
                || !IsHostile(attacker)) return;

            bool useCombatResponse = comp.Role == CompanionRole.Guardian
                || (comp.Role == CompanionRole.Harvester && comp.Order == CompanionOrder.Work
                    && comp.RecollectionCloseDefense);
            if (useCombatResponse)
            {
                damageResponseCombatActive = true;
                damageResponseFleeActive = false;
            }
            else
            {
                damageResponseFleeActive = true;
                damageResponseCombatActive = false;
            }
            LogCd("damage-response-pending", 2f,
                "daño hostil recibido; marco respuesta defensiva antes de evaluar el siguiente trabajo");
        }

        void BeginDamageResponseLearning(Entity attacker)
        {
            bool alreadyObserving = survivalLearningObservations.ContainsKey(
                DecisionLearningAction.SurvivalDamageResponse);
            BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalDamageResponse,
                attacker, pathConfirmed: false, actionQuality: 0.5d);
            if (!alreadyObserving)
            {
                GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Survival);
                Log("aprendizaje: interrumpí el trabajo por daño hostil; registraré contexto y resultado de la defensa sin etiquetar el trabajo suspendido como fallo");
            }
        }

        void CompleteDamageResponseLearningIfClear()
        {
            if (damageResponseCombatActive || damageResponseFleeActive) return;
            if (FindNearestHostileForDamageDefense() != null) return;
            CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalDamageResponse,
                DecisionLearningOutcome.Success);
        }

        void BeginSurvivalLearningObservation(DecisionLearningAction action, Entity target = null,
            Vec3d routeTarget = null, bool pathConfirmed = false, double actionQuality = 0.5d)
        {
            if (survivalLearningObservations.ContainsKey(action)) return;
            survivalLearningObservations[action] = new SurvivalLearningObservation
            {
                Features = BuildSurvivalLearningFeatures(action, target, routeTarget, pathConfirmed, actionQuality),
                StartedAtMs = sapi?.World?.ElapsedMilliseconds ?? 0L,
                TargetEntityId = target?.EntityId ?? 0L
            };
        }

        void CompleteSurvivalLearningObservation(DecisionLearningAction action,
            DecisionLearningOutcome outcome, float severity = 0.55f)
        {
            if (!survivalLearningObservations.TryGetValue(action, out SurvivalLearningObservation observation)) return;
            survivalLearningObservations.Remove(action);
            RecordDecisionOutcome(observation.Features, outcome, severity);
        }

        bool TryGetSurvivalRisk(DecisionLearningAction action, Entity target,
            Vec3d routeTarget, bool pathConfirmed, out float risk, out float confidence)
        {
            risk = 0.5f;
            confidence = 0f;
            float[] features = BuildSurvivalLearningFeatures(action, target, routeTarget, pathConfirmed);
            CompanionDecisionLearning learning = GetDecisionLearning();
            if (learning == null || !learning.TryPredictFailure(features,
                out float failureProbability, out float severity, out confidence)) return false;
            risk = NormalizeLearning(failureProbability * (0.20d + 0.80d * severity));
            learning.NotePrediction(features, risk);
            return confidence >= 0.10f;
        }

        bool ShouldStartLearnedEarlyHealthRetreat(float healthFraction)
        {
            // El modelo solo puede adelantar la retirada dentro de una franja pequeña;
            // nunca puede retrasar el umbral obligatorio del 45 %.
            if (healthFraction <= HealthRetreatStart || healthFraction > 0.52f || sapi?.World == null)
                return false;
            Entity threat = sapi.World.GetNearestEntity(entity.Pos.XYZ, 8f, 5f, e => IsHostile(e));
            if (threat == null) return false;
            if (!TryGetSurvivalRisk(DecisionLearningAction.SurvivalHealthRetreat,
                threat, null, false, out float risk, out float confidence)) return false;
            if (confidence < 0.25f || risk > 0.32f) return false;
            LogCd("survival-neural-early-retreat", 12f,
                "aprendizaje de supervivencia recomienda retirarme antes del umbral crítico; riesgo previsto="
                + risk.ToString("0.00") + "; confianza=" + confidence.ToString("0.00"));
            return true;
        }

        void TickSurvivalLearningMaintenance()
        {
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (survivalLearningObservations.TryGetValue(DecisionLearningAction.SurvivalWaterEscape,
                out SurvivalLearningObservation water)
                && now - water.StartedAtMs >= 30000L && (entity.Swimming || entity.FeetInLiquid))
                CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalWaterEscape,
                    DecisionLearningOutcome.Unresolved);

            if (survivalLearningObservations.TryGetValue(DecisionLearningAction.SurvivalDamageResponse,
                out SurvivalLearningObservation damageResponse)
                && now - damageResponse.StartedAtMs >= 60000L)
            {
                if (!damageResponseCombatActive && !damageResponseFleeActive
                    && FindNearestHostileForDamageDefense() == null)
                    CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalDamageResponse,
                        DecisionLearningOutcome.Success);
                else
                    CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalDamageResponse,
                        DecisionLearningOutcome.Unresolved);
            }

            if (survivalLearningObservations.TryGetValue(DecisionLearningAction.Flee,
                out SurvivalLearningObservation flee)
                && now - flee.StartedAtMs >= 45000L && fleeing
                && !entity.Swimming && !entity.FeetInLiquid)
            {
                bool nearbyThreat = CountHostilesWithin(entity.Pos.XYZ, 10d, 6f) > 0;
                if (nearbyThreat && !navigating)
                    CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                        DecisionLearningOutcome.ExecutionFailure, 0.65f);
                else
                    CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                        DecisionLearningOutcome.Unresolved);
            }
        }

        void EnsurePreservationStateLoaded()
        {
            if (preservationStateLoaded || entity?.WatchedAttributes == null) return;
            preservationStateLoaded = true;
            preservationTrapped = entity.WatchedAttributes.GetBool(PreservationTrappedAttribute, false);
            preservationExitHeight = entity.WatchedAttributes.GetDouble(PreservationExitHeightAttribute, 0d);
            preservationStoredDimension = entity.WatchedAttributes.GetInt(PreservationDimensionAttribute,
                entity.Pos?.Dimension ?? 0);
            preservationHelpNoticeSent = entity.WatchedAttributes.GetBool(PreservationHelpSentAttribute, false);

            if (preservationTrapped && preservationStoredDimension != (entity.Pos?.Dimension ?? 0))
                ClearPreservationState("cambio de dimensión o traslado externo");
        }

        void SavePreservationState()
        {
            if (entity?.WatchedAttributes == null) return;
            entity.WatchedAttributes.SetBool(PreservationTrappedAttribute, preservationTrapped);
            entity.WatchedAttributes.SetDouble(PreservationExitHeightAttribute, preservationExitHeight);
            entity.WatchedAttributes.SetInt(PreservationDimensionAttribute, entity.Pos?.Dimension ?? 0);
            entity.WatchedAttributes.SetBool(PreservationHelpSentAttribute, preservationHelpNoticeSent);
            entity.WatchedAttributes.MarkPathDirty(PreservationTrappedAttribute);
            entity.WatchedAttributes.MarkPathDirty(PreservationExitHeightAttribute);
            entity.WatchedAttributes.MarkPathDirty(PreservationDimensionAttribute);
            entity.WatchedAttributes.MarkPathDirty(PreservationHelpSentAttribute);
        }

        void TickPreservationFallTracker()
        {
            if (comp?.IsHired != true || entity?.Pos == null || entity.FeetInLiquid || entity.Swimming)
            {
                preservationFallTracking = false;
                preservationLastObservedPosition = null;
                if (!preservationTrapped) preservationLastGroundedPosition = null;
                return;
            }

            int dimension = entity.Pos.Dimension;
            Vec3d currentPosition = entity.Pos.XYZ;
            if (preservationTrackerDimension != dimension)
            {
                preservationTrackerDimension = dimension;
                preservationFallTracking = false;
                preservationRecoveryProbePending = false;
                preservationFallStartPosition = null;
                preservationLastGroundedPosition = entity.OnGround ? currentPosition.Clone() : null;
                preservationLastObservedPosition = currentPosition.Clone();
                return;
            }

            // Los teletransportes y desplazamientos instantáneos no son caídas.
            // La física normal no recorre varios bloques en un solo tick; si ocurre,
            // se desarma el detector y se toma una nueva referencia segura.
            if (preservationLastObservedPosition != null)
            {
                double dx = currentPosition.X - preservationLastObservedPosition.X;
                double dy = currentPosition.Y - preservationLastObservedPosition.Y;
                double dz = currentPosition.Z - preservationLastObservedPosition.Z;
                if (dx * dx + dz * dz > 64d || Math.Abs(dy) > 6d)
                {
                    preservationFallTracking = false;
                    preservationRecoveryProbePending = false;
                    preservationFallStartPosition = null;
                    preservationLastGroundedPosition = entity.OnGround ? currentPosition.Clone() : null;
                    preservationLastObservedPosition = currentPosition.Clone();
                    LogCd("preservation-fall-reset-teleport", 10f,
                        "detecté un traslado brusco; reinicio la referencia de caída para no confundirlo con un agujero");
                    return;
                }
            }
            preservationLastObservedPosition = currentPosition.Clone();

            if (preservationTrapped) return;
            if (entity.OnGround)
            {
                if (preservationFallTracking)
                {
                    double fallDrop = preservationFallStartY - entity.Pos.Y;
                    preservationFallTracking = false;
                    if (fallDrop >= 2.5d)
                    {
                        preservationRecoveryProbePending = true;
                        // Exigir recuperar prácticamente la cota de partida. La pequeña
                        // tolerancia admite losas/rampas, pero no una repisa intermedia
                        // que todavía deje al compañero dentro del pozo.
                        preservationExitHeight = preservationFallStartY - 0.35d;
                        preservationProbeStartedAtMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
                        preservationNextProbeAtMs = 0L;
                    }
                }
                if (!preservationRecoveryProbePending)
                    preservationLastGroundedPosition = entity.Pos.XYZ.Clone();
            }
            else if (preservationLastGroundedPosition != null
                && entity.Pos.Y < preservationLastGroundedPosition.Y - 0.35d)
            {
                if (!preservationFallTracking)
                {
                    preservationFallTracking = true;
                    preservationFallStartPosition = preservationLastGroundedPosition.Clone();
                    preservationFallStartY = preservationLastGroundedPosition.Y;
                }
            }
        }

        bool TryAssessFallForTrap(out bool anyLoaded, out bool anyStandable, out bool pathFound)
        {
            anyLoaded = false;
            anyStandable = false;
            pathFound = false;
            if (preservationFallStartPosition == null || entity?.Pos == null) return false;

            PrepNav();
            int centerX = (int)Math.Floor(preservationFallStartPosition.X);
            int centerZ = (int)Math.Floor(preservationFallStartPosition.Z);
            int baseY = (int)Math.Floor(preservationExitHeight);
            var candidates = new List<(Vec3d target, double distance)>();

            for (int radius = 0; radius <= 3; radius++)
            for (int dx = -radius; dx <= radius; dx++)
            for (int dz = -radius; dz <= radius; dz++)
            {
                if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != radius) continue;
                int x = centerX + dx;
                int z = centerZ + dz;
                for (int y = baseY - 1; y <= baseY + 2; y++)
                {
                    if (!IsCellLoaded(x, y, z)) continue;
                    anyLoaded = true;
                    if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)) continue;
                    if (door != null || ladder || surface < preservationExitHeight - 0.05d
                        || surface > preservationExitHeight + 1.5d) continue;
                    anyStandable = true;
                    Vec3d target = new Vec3d(x + 0.5d, surface, z + 0.5d);
                    double distance = target.DistanceTo(preservationFallStartPosition);
                    bool duplicate = false;
                    foreach (var prior in candidates)
                    {
                        if (prior.target.DistanceTo(target) < 0.3d) { duplicate = true; break; }
                    }
                    if (!duplicate) candidates.Add((target, distance));
                }
            }

            candidates.Sort((a, b) => a.distance.CompareTo(b.distance));
            int tested = 0;
            foreach (var candidate in candidates)
            {
                if (tested++ >= 6) break;
                List<PathStep> route = FindPath(entity.Pos.XYZ, candidate.target, 0.65d, 1000,
                    null, requireDifferentStartNodeAsGoal: true);
                if (route != null && route.Count > 0)
                {
                    pathFound = true;
                    return true;
                }
            }
            return true;
        }

        void MarkPreservationTrapped()
        {
            preservationRecoveryProbePending = false;
            preservationTrapped = true;
            preservationStoredDimension = entity.Pos.Dimension;
            preservationRouteActive = false;
            preservationExitTarget = null;
            preservationNextProbeAtMs = 0L;
            preservationNextHelpNoticeAtMs = 0L;
            preservationControlPrepared = false;
            SavePreservationState();
            // La detección no cancela combate, huida, atención médica ni rescate.
            // La limpieza del trabajo ocurre solo cuando Recovery obtiene permiso.
            Log("recuperación asistida detectada: he caído más de 2,5 bloques y A* no encuentra una ruta hacia el nivel de entrada; pediré ayuda y esperaré escaleras o un camino de bloques");
        }

        void PreparePreservationRecovery()
        {
            if (preservationControlPrepared) return;
            if (depositing)
            {
                if (depPhase != DepPhase.Approach) AbortDeposit();
                depositing = false;
                depSkipped.Clear();
            }
            if (deliveringToOwner) deliveringToOwner = false;
            // Conservar el estado del trabajo actual (objetivo, progreso y memoria).
            // La recuperación solo suspende su ruta; al liberar NavigationRecovery,
            // la tarea podrá recalcular el camino y validar si el objetivo sigue vigente.
            // No usar ResetJob aquí: borraría el objetivo de tala/hierba/desollado.
            StopNav();
            SetHeld(null);
            preservationControlPrepared = true;
        }

        void TickPreservationFallAssessment()
        {
            if (!preservationRecoveryProbePending || preservationTrapped) return;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (now < preservationNextProbeAtMs) return;

            bool complete = TryAssessFallForTrap(out bool anyLoaded, out bool anyStandable, out bool pathFound);
            if (complete && pathFound)
            {
                preservationRecoveryProbePending = false;
                preservationFallStartPosition = null;
                preservationLastGroundedPosition = entity.Pos.XYZ.Clone();
                return;
            }

            bool timedOut = now - preservationProbeStartedAtMs >= 10000L;
            if (complete && timedOut && anyLoaded)
            {
                // La primera prueba es deliberadamente local y barata. Antes de pedir
                // ayuda, hacer una búsqueda amplia por si existe una rampa/escalera natural
                // o una ruta construida algo más lejos del punto de caída.
                if (TryFindPreservationExit(out _, out _))
                {
                    preservationRecoveryProbePending = false;
                    preservationFallStartPosition = null;
                    preservationLastGroundedPosition = entity.Pos.XYZ.Clone();
                    return;
                }
                MarkPreservationTrapped();
                TryNotifyPreservationHelp();
            }
            else preservationNextProbeAtMs = now + 4500L;
        }

        void ClearPreservationState(string reason)
        {
            preservationTrapped = false;
            preservationHelpNoticeSent = false;
            preservationFallTracking = false;
            preservationRecoveryProbePending = false;
            preservationRouteActive = false;
            preservationControlPrepared = false;
            preservationExitTarget = null;
            preservationFallStartPosition = null;
            preservationLastGroundedPosition = entity != null && entity.Pos != null
                ? entity.Pos.XYZ.Clone() : null;
            preservationExitHeight = 0d;
            preservationNextProbeAtMs = 0L;
            preservationNextHelpNoticeAtMs = 0L;
            SavePreservationState();
            CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalRecovery,
                DecisionLearningOutcome.Success);
            if (coordinatedTaskOwner == AutonomyIntent.NavigationRecovery)
                TaskCoordinatorComplete(AutonomyIntent.NavigationRecovery, reason ?? "recuperación completada");
            Log("recuperación asistida completada: " + (reason ?? "salida confirmada"));
        }

        void TryNotifyPreservationHelp()
        {
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (preservationHelpNoticeSent || now < preservationNextHelpNoticeAtMs) return;
            if (TrySay("msg-trapped", 300f))
            {
                preservationHelpNoticeSent = true;
                SavePreservationState();
                Log("solicité ayuda al propietario; no modificaré el terreno ni consumiré bloques del inventario");
            }
            else preservationNextHelpNoticeAtMs = now + 30000L;
        }

        bool TryFindPreservationExit(out Vec3d bestTarget, out List<PathStep> bestRoute)
        {
            bestTarget = null;
            bestRoute = null;
            PrepNav();
            int centerX = (int)Math.Floor(entity.Pos.X);
            int centerZ = (int)Math.Floor(entity.Pos.Z);
            int baseY = (int)Math.Floor(preservationExitHeight);
            int maxRadius = Math.Min(16, Math.Max(12,
                (int)Math.Ceiling(Math.Max(0d, preservationExitHeight - entity.Pos.Y)) + 4));
            var candidates = new List<(Vec3d target, double geometric)>();

            for (int radius = 0; radius <= maxRadius; radius++)
            for (int dx = -radius; dx <= radius; dx++)
            for (int dz = -radius; dz <= radius; dz++)
            {
                if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != radius) continue;
                int x = centerX + dx;
                int z = centerZ + dz;
                for (int y = baseY - 1; y <= baseY + 3; y++)
                {
                    if (!IsCellLoaded(x, y, z)) continue;
                    if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)) continue;
                    if (door != null || ladder || surface < preservationExitHeight - 0.05d
                        || surface > preservationExitHeight + 2.5d
                        || surface < entity.Pos.Y + 1.2d) continue;
                    Vec3d target = new Vec3d(x + 0.5d, surface, z + 0.5d);
                    double geometric = target.DistanceTo(entity.Pos.XYZ)
                        + Math.Abs(surface - preservationExitHeight) * 0.5d;
                    bool duplicate = false;
                    foreach (var prior in candidates)
                    {
                        if (prior.target.DistanceTo(target) < 0.3d) { duplicate = true; break; }
                    }
                    if (!duplicate) candidates.Add((target, geometric));
                }
            }

            candidates.Sort((a, b) => a.geometric.CompareTo(b.geometric));
            int tested = 0;
            double bestScore = double.MaxValue;
            foreach (var candidate in candidates)
            {
                if (tested++ >= 10) break;
                List<PathStep> route = FindPath(entity.Pos.XYZ, candidate.target, 0.65d, 1800,
                    null, requireDifferentStartNodeAsGoal: true);
                if (route == null || route.Count == 0) continue;

                float[] features = BuildSurvivalLearningFeatures(
                    DecisionLearningAction.SurvivalRecovery, routeTarget: candidate.target,
                    pathConfirmed: true, actionQuality: 0.9d);
                double learnedPenalty = GetLearnedRiskPenalty(features, 1.25d);
                double score = route.Count + candidate.geometric * 0.12d + learnedPenalty * 3d;
                if (score >= bestScore) continue;
                bestScore = score;
                bestTarget = candidate.target;
                bestRoute = route;
            }
            return bestTarget != null && bestRoute != null && bestRoute.Count > 0;
        }

        bool IsStandingOnPreservationExit()
        {
            if (!entity.OnGround || entity.Pos == null) return false;
            int x = (int)Math.Floor(entity.Pos.X);
            int y = (int)Math.Floor(entity.Pos.Y + 0.01d);
            int z = (int)Math.Floor(entity.Pos.Z);
            if (!IsCellLoaded(x, y, z)) return false;
            return TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)
                && door == null && !ladder
                && Math.Abs(surface - entity.Pos.Y) <= 0.75d
                && surface >= preservationExitHeight - 0.05d;
        }

        bool TickPreservationRecovery(float dt, CompanionOrder order)
        {
            if (comp?.IsHired != true || entity?.Pos == null) return false;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;

            if (!preservationTrapped) return false;
            if (order == CompanionOrder.Pause)
            {
                if (preservationRouteActive)
                {
                    StopNav();
                    preservationRouteActive = false;
                    preservationExitTarget = null;
                    CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalRecovery,
                        DecisionLearningOutcome.Interrupted);
                    preservationNextProbeAtMs = now + 2500L;
                }
                if (coordinatedTaskOwner == AutonomyIntent.NavigationRecovery)
                    TaskCoordinatorComplete(AutonomyIntent.NavigationRecovery,
                        "orden explícita de pausa del propietario");
                TryNotifyPreservationHelp();
                return false;
            }

            if (!TaskCoordinatorTryClaim(AutonomyIntent.NavigationRecovery,
                "estoy atrapado; suspender trabajo y esperar una ruta A* construida por el jugador"))
            {
                // La denegación puede significar que otra emergencia conserva el turno.
                // No cancelar su navegación ni mutar el estado del trabajo desde aquí.
                TryNotifyPreservationHelp();
                return true;
            }
            RecordAutonomyIntent(AutonomyIntent.NavigationRecovery);
            PreparePreservationRecovery();
            if (!preservationRouteActive && IsStandingOnPreservationExit())
            {
                ClearPreservationState("el compañero ya estaba sobre una superficie con apoyo y espacio corporal confirmados, por encima del nivel de caída");
                return true;
            }
            if (preservationRouteActive)
            {
                if (IsStandingOnPreservationExit() && Reached(preservationExitTarget, 0.75d, 1.25d))
                {
                    ClearPreservationState("A* llegó a terreno con apoyo y espacio corporal confirmados, por encima del nivel de caída");
                    return true;
                }
                if (navigating && navTarget != null
                    && navTarget.DistanceTo(preservationExitTarget) <= 0.65d)
                    return true;

                // Si la navegación terminó sin confirmar la salida, se trata como
                // interrupción, no como fallo de A*: HandleStuck etiqueta los fallos
                // reales del trayecto y evita castigar una ruta cortada por otra emergencia.
                preservationRouteActive = false;
                preservationExitTarget = null;
                CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalRecovery,
                    DecisionLearningOutcome.Interrupted);
                preservationNextProbeAtMs = now + 1500L;
                LogCd("preservation-route-interrupted", 8f,
                    "la navegación de recuperación se interrumpió antes de confirmar la salida; volveré a comprobar la ruta");
                return true;
            }

            if (now < preservationNextProbeAtMs)
            {
                StopNav();
                SetHeld(null);
                TryNotifyPreservationHelp();
                return true;
            }

            if (TryFindPreservationExit(out Vec3d exitTarget, out List<PathStep> route))
            {
                preservationExitTarget = exitTarget;
                GoToWithPreparedPath(exitTarget, WalkSpeed, 0.45f, route);
                preservationRouteActive = navigating && navTarget != null
                    && navTarget.DistanceTo(exitTarget) <= 0.65d;
                if (preservationRouteActive)
                {
                    BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalRecovery,
                        routeTarget: exitTarget, pathConfirmed: true, actionQuality: 0.9d);
                    Log("recuperación asistida: A* confirmó una ruta transitable construida o habilitada por el jugador; destino="
                        + exitTarget + "; pasos=" + route.Count);
                    return true;
                }
                preservationNextProbeAtMs = now + 1500L;
            }

            StopNav();
            SetHeld(null);
            TryNotifyPreservationHelp();
            preservationNextProbeAtMs = now + 5000L;
            LogCd("preservation-waiting-for-player", 20f,
                "no existe una ruta A* válida hasta terreno exterior; permanezco en espera sin excavar ni colocar bloques");
            return true;
        }
    }
}
