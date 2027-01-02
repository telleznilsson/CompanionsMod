using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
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

        const float NightSleepArmorTierThreshold = 2.5f;
        const float NightSleepImmediateThreatRadius = 4.0f;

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
                    EnsurePreservationStateLoaded();
                    // FeetInLiquid por sí solo representa vadeo/rozamiento con la lámina,
                    // no una emergencia. Se conserva esa señal para proteger una ruta
                    // mixta planificada, pero WaterEscape solo se activa al nadar de verdad.
                    bool physicallyTouchingLiquid = entity.Swimming || entity.FeetInLiquid;
                    bool swimmingEmergency = entity.Swimming;
                    // Solo el propietario real Combat puede aplazar la emergencia por un
                    // foco válido. StormSafety puede ejecutar TryFight como subacción, pero
                    // conserva la propiedad del coordinador: en ese caso WaterEscape debe
                    // poder preemptar al padre si no existe una ruta acuática planificada.
                    bool combatOwnsWaterMovement = swimmingEmergency && !waterEscapeActive
                        && coordinatedTaskOwner == AutonomyIntent.Combat
                        && HasActiveCombatTargetForWaterTraversal();
                    bool plannedWaterRoute = physicallyTouchingLiquid
                        && !waterEscapeActive
                        && (HasPlannedWaterTraversal() || combatOwnsWaterMovement);
                    if (plannedWaterRoute)
                    {
                        // Una ruta mixta ya preparada, o un combate con foco válido,
                        // conserva el desplazamiento. No reclamar WaterEscape aquí:
                        // Combat seguirá usando el mismo A* para buscar su aproximación.
                        // La protección de caídas y su aprendizaje siguen activos.
                        if (combatOwnsWaterMovement)
                            LogCd("water-escape-deferred-combat", 4f,
                                "mantengo Combat: el foco sigue vivo y validado; la aproximación usa el A* mixto sin preemptar el coordinador");
                        waterDryTimer = 0f;
                        waterDrySamples = 0;
                        TickPreservationFallTracker();
                        TickPreservationFallAssessment();
                        if (preservationTrapped) TryNotifyPreservationHelp();
                        TickSurvivalLearningMaintenance();
                        return false;
                    }
                    if (swimmingEmergency)
                    {
                        if (sleeping || bedTrip)
                            CancelSleepState("salida de emergencia del agua", wakeCommittedSleep: true);
                        waterDryTimer = 0f;
                        waterDrySamples = 0;
                        if (comp.IsHired && !TaskCoordinatorTryClaim(AutonomyIntent.WaterEscape,
                            "salir del agua antes de cualquier otra decisión")) return true;
                        if (comp.IsHired) RecordAutonomyIntent(AutonomyIntent.WaterEscape);
                        if (!waterEscapeActive)
                        {
                            waterEscapeActive = true;
                            waterEscapeStartedAtMs = sapi?.World?.ElapsedMilliseconds ?? -1L;
                            CancelNavigationForWaterEscape();
                            ResetWaterExitRetryState();
                            waterEscapeRetryTimer = 0f;
                        }
                        // WaterEscape conserva la navegación y la propiedad de emergencia,
                        // pero una herida crítica no debe esperar a tocar tierra para usar
                        // medicina. TryHeal trata esta curación como subacción del dueño
                        // WaterEscape y solo la permite bajo el umbral médico crítico.
                        TryHealSafely("WaterEscape");
                        BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalWaterEscape);
                        TickSurvivalLearningMaintenance();
                        TickWaterEscapeNavigation(dt);
                        return true;
                    }
                    if (waterEscapeActive && physicallyTouchingLiquid)
                    {
                        // Dejar de nadar no equivale a estar fuera del agua: los pies
                        // todavía pueden estar sumergidos en un vado poco profundo.
                        // Mantener WaterEscape hasta que Swimming Y FeetInLiquid sean
                        // falsos de forma sostenida; así no se libera sobre una orilla
                        // que aún exige avanzar un tramo adicional.
                        waterDrySamples = 0;
                        waterDryTimer = 0f;
                        TickWaterEscapeNavigation(dt);
                        return true;
                    }
                    if (waterEscapeActive)
                    {
                        // No liberar WaterEscape por una única muestra seca: exigimos
                        // tiempo y varias observaciones consecutivas antes de declarar
                        // que el cuerpo completo salió realmente del agua.
                        bool supportedDryShore = IsWaterEscapeOnSafeShore();
                        if (!supportedDryShore)
                        {
                            // Swimming/FeetInLiquid pueden apagarse antes de confirmar
                            // suelo firme (por ejemplo, durante una caída o en el borde).
                            // No liberar el propietario hasta que el cuerpo esté seco y
                            // apoyado en una superficie transitable.
                            waterDrySamples = 0;
                            waterDryTimer = 0f;
                            SetJump(false);
                            return true;
                        }
                        waterDrySamples++;
                        waterDryTimer += Math.Min(0.25f, Math.Max(0f, dt));
                        if (waterDrySamples < 3 || waterDryTimer < 0.75f)
                        {
                            SetJump(false);
                            return true;
                        }
                        long waterEscapeEndedAtMs = sapi?.World?.ElapsedMilliseconds ?? -1L;
                        bool meaningfulWaterEscape = waterEscapeRouteActive
                            || (waterEscapeStartedAtMs >= 0L
                                && waterEscapeEndedAtMs >= waterEscapeStartedAtMs
                                && waterEscapeEndedAtMs - waterEscapeStartedAtMs >= 2500L);
                        EndSwim();
                        waterEscapeActive = false;
                        if (comp.IsHired && coordinatedTaskOwner == AutonomyIntent.WaterEscape)
                            TaskCoordinatorComplete(AutonomyIntent.WaterEscape, "ya estoy fuera del agua");
                        CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalWaterEscape,
                            DecisionLearningOutcome.Success);
                        if (comp?.IsHired == true && meaningfulWaterEscape)
                            RecordPersonalMemory(CompanionPersonalMemoryType.WaterEscapeCompleted, 0d);
                    }
                    if (!physicallyTouchingLiquid && !waterEscapeActive && swimming)
                    {
                        // Una ruta mixta puede terminar de salir del agua sin haber
                        // reclamado WaterEscape. Limpiar locomoción visual no cancela A*.
                        swimming = false;
                        if (swimAnimOn) { swimAnimOn = false; StopAnim("swim"); }
                        waterAscendPulseCooldown = 0f;
                    }
                    TickPreservationFallTracker();
                    TickPreservationFallAssessment();
                    if (preservationTrapped) TryNotifyPreservationHelp();
                    TickSurvivalLearningMaintenance();
                    return false;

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
                    // StormSafety se evalúa antes de cualquier compromiso de sueño. Si la
                    // tormenta comienza, despierta y conserva la defensa junto al propietario.
                    if (TickTemporalStormSafety(dt))
                    {
                        if (temporalStormSafetyActive)
                            BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalStormSafety);
                        return true;
                    }
                    if (!temporalStormSafetyActive)
                        CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalStormSafety,
                            DecisionLearningOutcome.Success);

                    // Una vez dormido, Sleep es un compromiso hasta las 06:00. Solo lo
                    // cancelan el amanecer, una orden explícita, Escolta, tormenta, agua o KO.
                    // Las detecciones normales, el combate proactivo, la huida y el rescate
                    // no pueden levantarlo ni hacer que oscile entre dormir y combatir.
                    if (sleeping)
                    {
                        bool sleepCommitmentStillValid = IsNight()
                            && order != CompanionOrder.Follow
                            && order != CompanionOrder.Pause
                            && !escortMode;
                        if (sleepCommitmentStillValid)
                        {
                            if (coordinatedTaskOwner != AutonomyIntent.Sleep)
                                TaskCoordinatorTryClaim(AutonomyIntent.Sleep,
                                    "mantener el descanso nocturno comprometido");
                            if (entity.AnimManager != null
                                && !entity.AnimManager.IsAnimationActive("sleep"))
                                entity.AnimManager.StartAnimation("sleep");
                            RecordAutonomyIntent(AutonomyIntent.Sleep);
                            return true;
                        }

                        bool naturalMorningWake = !IsNight();
                        WakeUp(naturalMorningWake);
                        if (coordinatedTaskOwner == AutonomyIntent.Sleep)
                            TaskCoordinatorComplete(AutonomyIntent.Sleep, naturalMorningWake
                                ? "amaneció; finaliza el descanso comprometido"
                                : "una orden explícita o el modo Escolta requiere despertar");
                    }

                    // Un viaje pendiente a la cama sí es interrumpible. Si ya no se
                    // cumplen las condiciones del descanso, liberar su ruta y su turno.
                    if (bedTrip && !ShouldPrioritizeNightSleep(order, escortMode))
                        CancelSleepState("el viaje a la cama dejó de ser aplicable", wakeCommittedSleep: false);

                    bool followOrderMode = IsFollowOwnerProfile();
                    bool followHasCombatKit = !followOrderMode || HasUsableCombatKit();
                    double followDefenseRadius = followOrderMode
                        ? FollowDefenseRadius : CombatDamageResponseRadius;
                    Entity recentDamageThreat = followHasCombatKit
                        ? FindNearestRecentDamageThreatForDefense(followDefenseRadius) : null;
                    Entity ownerDefenseOwner = followOrderMode
                        ? (sapi?.World?.PlayerByUid(comp.OwnerUid) as IServerPlayer)?.Entity
                        : null;
                    Entity ownerDefenseThreat = followOrderMode
                        ? comp?.GetOwnerDefenseThreat(ownerDefenseOwner, FollowDefenseRadius)
                        : comp?.GetOwnerDefenseThreat();
                    Entity damageResponseThreat = ownerDefenseThreat ?? recentDamageThreat;
                    bool ownerDefenseResponse = ownerDefenseThreat != null && followHasCombatKit;

                    // La prioridad médica se resuelve antes de limpiar una huida antigua
                    // o solicitar combate. Así la nueva orden Follow no retrasa curación.
                    if (TickHealthRetreat())
                    {
                        RecordAutonomyIntent(AutonomyIntent.HealthRetreat);
                        return true;
                    }
                    if (ownerDefenseResponse && (sleeping || bedTrip))
                        CancelSleepState("el dueño recibió un ataque; despierto para defenderlo",
                            wakeCommittedSleep: true);

                    if (followOrderMode && (fleeing || damageResponseFleeActive
                        || coordinatedTaskOwner == AutonomyIntent.Flee
                        || (comp.Role == CompanionRole.Guardian && guardThreatRetreating)))
                    {
                        // Follow nunca conserva una sesión Flee ni una retirada táctica
                        // heredada de Guardia/Escolta: limpia rutas/banderas antiguas y
                        // vuelve a la proximidad del propietario.
                        fleeing = false;
                        fleeTimer = 0f;
                        fleeThreatEntityId = 0L;
                        damageResponseFleeActive = false;
                        guardThreatRetreating = false;
                        guardThreatEntityId = 0L;
                        guardThreatRetreatSearch = null;
                        guardThreatRetreatUnavailableEntityId = 0L;
                        guardThreatRetreatUnavailableUntilMs = 0L;
                        recollectionDefenseFleeRequested = false;
                        recollectionDefenseFleeHoldTimer = 0f;
                        CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                            DecisionLearningOutcome.Interrupted);
                        SetHeld(null);
                        StopNav();
                        if (coordinatedTaskOwner == AutonomyIntent.Flee)
                            TaskCoordinatorComplete(AutonomyIntent.Flee,
                                "la orden Follow no utiliza huida general; retomo el seguimiento cercano");
                    }

                    if (followOrderMode && !followHasCombatKit)
                    {
                        // Follow sin arma no huye ni conserva una respuesta Combat/Flee zombi.
                        // Si una pelea anterior quedó abierta al romperse/perderse el arma,
                        // TryFight reutiliza su cierre normal y libera Combat para FollowOwner.
                        damageResponseCombatActive = false;
                        damageResponseFleeActive = false;
                        if (fighting || bowDrawing || stoneCharging || combatTargetValidationPending
                            || coordinatedTaskOwner == AutonomyIntent.Combat)
                        {
                            CancelBowDraw();
                            CancelStoneCharge();
                            combatTargetValidationPending = false;
                            combatPositionSearch = null;
                            combatTargetScanMissTargetId = 0L;
                            combatTargetScanMissSinceMs = 0L;
                            TryFight(damageResponse: true, preferredThreat: damageResponseThreat);
                        }
                    }

                    bool damageResponsePending = followHasCombatKit && (damageResponseThreat != null
                        || damageResponseCombatActive || damageResponseFleeActive);
                    if (damageResponsePending)
                        BeginDamageResponseLearning(damageResponseThreat);
                    EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
                    if (!retreating && health != null && health.MaxHealth > 0f
                        && health.Health / health.MaxHealth >= HealthRetreatResume)
                        CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalHealthRetreat,
                            DecisionLearningOutcome.Success);

                    // Daño recibido por el compañero conserva la respuesta por perfil:
                    // Guardia/defensa cercana combaten y los demás perfiles se retiran.
                    // En cambio, un mob o jugador que daña al dueño fuerza defensa activa
                    // para cualquier rol/orden. La retirada médica por salud sigue primero.
                    if (damageResponsePending)
                    {
                        bool hasCombatKit = HasUsableCombatKit();
                        bool useCombatResponse = ownerDefenseResponse
                            ? hasCombatKit
                            : (!damageResponseFleeActive && hasCombatKit
                                && (role == CompanionRole.Guardian || followOrderMode || IsWorkCloseDefenseProfile()));
                        if (ownerDefenseResponse && !hasCombatKit)
                            LogCd("owner-defense-no-combat-kit", 8f,
                                "el agresor del dueño está registrado como hostil, pero no tengo arma ni ataque a distancia utilizable; mantengo Follow junto al dueño sin iniciar una persecución");
                        if (useCombatResponse)
                        {
                            if (TryFight(damageResponse: true, preferredThreat: damageResponseThreat))
                            {
                                RecordAutonomyIntent(AutonomyIntent.Combat);
                                return true;
                            }
                        }
                        else if (!followOrderMode
                            && TryFlee(dt, damageResponseThreat, preserveWorkState: true))
                        {
                            RecordAutonomyIntent(AutonomyIntent.Flee);
                            return true;
                        }
                    }

                    // El descanso nocturno se decide antes del escaneo proactivo de
                    // hostiles: un NPC con protección insuficiente no sale a perseguir
                    // amenazas lejanas. Se conserva defensa/huida ante presión inmediata
                    // y se atienden primero rescate y recuperación ambiental.
                    bool nightRestPrecheckedCriticalTasks = false;
                    if (!damageResponsePending
                        && CanAttemptNightSleep(order, escortMode))
                    {
                        nightRestPrecheckedCriticalTasks = true;
                        if (TickRescueCompanion(dt))
                        {
                            RecordAutonomyIntent(AutonomyIntent.Rescue);
                            return true;
                        }
                        if (TickPreservationRecovery(dt, order)) return true;
                        if (TryStartNightSleep(role, order, escortMode)) return true;
                    }

                    if ((role == CompanionRole.Guardian && (escortMode || order != CompanionOrder.Follow))
                        || IsWorkCloseDefenseProfile())
                    {
                        if (TryFight())
                        {
                            RecordAutonomyIntent(AutonomyIntent.Combat);
                            return true;
                        }
                        if (role == CompanionRole.Guardian && !HasUsableCombatKit() && TryFlee(dt, preserveWorkState: true))
                        {
                            RecordAutonomyIntent(AutonomyIntent.Flee);
                            return true;
                        }
                    }
                    if (role != CompanionRole.Guardian && order != CompanionOrder.Follow
                        && TryFlee(dt, preserveWorkState: !HasUsableCombatKit()))
                    {
                        RecordAutonomyIntent(AutonomyIntent.Flee);
                        return true;
                    }

                    if (!nightRestPrecheckedCriticalTasks)
                    {
                        // Follow no se desvía para rescatar a terceros: su cometido es
                        // permanecer junto al dueño. Se conserva recuperación ambiental
                        // (caída/atrapamiento) como protección de supervivencia.
                        if (!followOrderMode && TickRescueCompanion(dt))
                        {
                            RecordAutonomyIntent(AutonomyIntent.Rescue);
                            return true;
                        }
                        if (TickPreservationRecovery(dt, order)) return true;
                    }
                    return false;
            }
            return false;
        }

        bool ShouldPrioritizeNightSleep(CompanionOrder order, bool escortMode)
        {
            if (comp?.IsHired != true || !IsNight() || temporalStormSafetyActive
                || comp.BedPos == null || escortMode
                || order == CompanionOrder.Follow || order == CompanionOrder.Pause)
                return false;

            float averageArmorTier = comp.GetAverageArmorTier();
            EntityBehaviorHealth health = entity?.GetBehavior<EntityBehaviorHealth>();
            float healthFraction = health != null && health.MaxHealth > 0f
                ? health.Health / health.MaxHealth : 1f;

            // El promedio ponderado casco/pecho/piernas ya existente se reutiliza para
            // clasificar la protección. Un equipo medio inferior a 2.5 prioriza cama;
            // incluso con buena armadura, una salud inferior al 70 % también favorece
            // el descanso si no hay una amenaza inmediata.
            return averageArmorTier < NightSleepArmorTierThreshold
                || healthFraction < SurvivalNeedsStartFraction;
        }

        bool HasImmediateNightSleepThreat()
        {
            if (sapi?.World == null || entity?.Pos == null) return false;
            Entity threat = sapi.World.GetNearestEntity(entity.Pos.XYZ,
                NightSleepImmediateThreatRadius, NightSleepImmediateThreatRadius,
                candidate => candidate != null
                    && candidate.EntityId != entity.EntityId
                    && candidate.Pos.Dimension == entity.Pos.Dimension
                    && IsHostile(candidate)
                    && !ShouldIgnoreUndergroundHostileForWork(candidate));
            return threat != null;
        }

        bool CanAttemptNightSleep(CompanionOrder order, bool escortMode)
        {
            if (!ShouldPrioritizeNightSleep(order, escortMode)) return false;
            if (hungerBlocked || (eating && HasFood())
                || fighting || bowDrawing || stoneCharging || fleeing || retreating || guardThreatRetreating
                || damageResponseCombatActive || damageResponseFleeActive
                || combatTargetValidationPending || combatSleepHoldTimer > 0f
                || temporalStormSafetyActive) return false;
            if (bedRetryTimer > 0f && !bedTrip) return false;
            return !HasImmediateNightSleepThreat();
        }

        bool TryStartNightSleep(CompanionRole role, CompanionOrder order, bool escortMode)
        {
            if (!CanAttemptNightSleep(order, escortMode)) return false;
            if (!TaskCoordinatorTryClaim(AutonomyIntent.Sleep,
                "protección insuficiente o salud baja durante la noche; priorizar descanso"))
                return false;

            if (role == CompanionRole.Guardian && guardVisitActive)
                CancelGuardVisit(true);

            if (DoSleep())
            {
                RecordAutonomyIntent(AutonomyIntent.Sleep);
                return true;
            }

            TaskCoordinatorComplete(AutonomyIntent.Sleep,
                "no hay acceso confirmado a la cama; se conserva la actividad normal");
            return false;
        }

        void TickSurvivalMedicalCare()
        {
            // La curación normal no consume objetos mientras el compañero cumple su
            // descanso comprometido. StormSafety despierta antes y usa su ventana médica.
            if (sleeping && !temporalStormSafetyActive) return;

            if (temporalStormSafetyActive)
            {
                // Durante la tormenta la medicina no reclama MedicalCare ni altera
                // StormSafety/Combat. Solo se activa por debajo del 70 % y conserva la
                // ventana segura entre acciones; la herida crítica mantiene su excepción.
                EntityBehaviorHealth stormHealth = entity?.GetBehavior<EntityBehaviorHealth>();
                float stormHealthFraction = stormHealth != null && stormHealth.MaxHealth > 0f
                    ? stormHealth.Health / stormHealth.MaxHealth : 1f;
                bool needsStormHealing = stormHealth != null && stormHealth.MaxHealth > 0f
                    && stormHealth.Health / stormHealth.MaxHealth < SurvivalNeedsStartFraction
                    && HasHealingItem();

                Entity nearestStormHostile = comp?.IsHired == true && sapi?.World != null
                    ? sapi.World.GetNearestEntity(entity.Pos.XYZ, 8f, 5f, e => IsHostile(e)) : null;
                double nearestStormDistance = nearestStormHostile?.Pos?.XYZ != null
                    ? entity.Pos.XYZ.DistanceTo(nearestStormHostile.Pos.XYZ) : double.MaxValue;
                bool criticalWound = stormHealthFraction <= 0.30f;
                bool immediatePressure = nearestStormDistance <= 2.5d;

                // Aprovechar huecos entre ataques: no usar medicina mientras tensa
                // el arco o cuando el siguiente golpe melee ya está listo. Por debajo
                // del 30% la curación es emergencia y no espera a esa ventana.
                // En melee actionCd abre el hueco entre golpes; con arco, el hueco
                // arco y piedra usan enfriamientos separados; ambos abren una ventana
                // de recuperación, pero solo el arco ocupa la mano secundaria.
                // No esperar a que fighting sea false: el combate puede seguir activo.
                bool combatRecoveryWindow = !bowDrawing && !stoneCharging
                    && (actionCd > 0.05f || bowReloadTimer > 0.05f || stoneThrowTimer > 0.05f);
                bool medicalWindowOpen = criticalWound || (fighting
                    ? combatRecoveryWindow
                    : !immediatePressure);
                bool healedNow = false;
                if (needsStormHealing && medicalWindowOpen)
                {
                    float[] stormFeatures = BuildSurvivalLearningFeatures(
                        DecisionLearningAction.SurvivalMedicalCare);
                    TryHealSafely("StormSafety");
                    healedNow = healedItemThisTick;
                    if (healedNow && stormFeatures != null)
                        RecordDecisionOutcome(stormFeatures, DecisionLearningOutcome.Success, 0f);
                }

                // La comida también puede recuperarse durante Combat, pero nunca
                // interrumpe un disparo/golpe ni se consume con un hostil pegado al cuerpo.
                // Solo se activa por debajo del 70 % y se detiene al recuperar ese umbral.
                if (!healedNow)
                    TickTemporalStormFoodMaintenance(nearestStormDistance);
                return;
            }

            // Fuera de la tormenta no gastar consumibles mientras el combate o la
            // respuesta de daño conservan el control. HealthRetreat es la excepción
            // deliberada: ya preemptó Combat y está huyendo para poder curarse. En ese
            // estado no se debe obedecer el flag damageResponseCombatActive antiguo,
            // que puede seguir activo desde el golpe que inició la retirada.
            bool healthRetreatOwnsCare = comp?.IsHired == true && retreating
                && coordinatedTaskOwner == AutonomyIntent.HealthRetreat;
            if (comp?.IsHired == true && !healthRetreatOwnsCare
                && (damageResponseCombatActive || damageResponseFleeActive))
                return;

            // En la actividad normal no se usan consumibles bajo presión inmediata.
            // HealthRetreat es diferente: la retirada ya es propietaria del coordinador
            // y debe poder curarse mientras RunAwayFrom mantiene la navegación activa.
            // TryHeal no detiene la ruta ni reclama MedicalCare en este estado.
            if (!healthRetreatOwnsCare && comp?.IsHired == true && sapi?.World != null
                && sapi.World.GetNearestEntity(entity.Pos.XYZ, 8f, 5f, e => IsHostile(e)) != null)
                return;

            float[] features = null;
            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            if (health != null && ShouldUseHealingAtCurrentHealth(health)
                && comp?.IsHired == true && HasHealingItem())
            {
                features = BuildSurvivalLearningFeatures(DecisionLearningAction.SurvivalMedicalCare);
            }

            TryHealSafely("MedicalCare");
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
                actionQuality: actionQuality, worldContextPosition: routeTarget ?? currentPosition);
        }

        internal void RegisterDamageResponsePending(Entity attacker)
        {
            if (comp?.IsHired != true || entity?.Pos == null || attacker == null || attacker.Pos == null
                || !attacker.Alive || attacker.Pos.Dimension != entity.Pos.Dimension
                || !IsHostile(attacker)) return;

            bool followOrderMode = IsFollowOwnerProfile();
            if (followOrderMode && !HasUsableCombatKit())
            {
                // Follow sin equipo ofensivo no se convierte en Flee ni golpea con los
                // puños; mantiene la proximidad al propietario y prioriza la curación.
                damageResponseCombatActive = false;
                damageResponseFleeActive = false;
                LogCd("damage-response-follow-unarmed", 4f,
                    "recibí daño durante Follow, pero no tengo arma utilizable; permanezco junto al dueño sin iniciar huida");
                return;
            }

            bool useCombatResponse = comp.Role == CompanionRole.Guardian
                || followOrderMode
                || (CompanionRoleRules.SupportsCloseWorkDefense(comp.Role)
                    && comp.Order == CompanionOrder.Work && comp.RecollectionCloseDefense);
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

        internal void RegisterOwnerDefenseThreatPending(Entity attacker)
        {
            if (comp?.IsHired != true || entity?.Pos == null || attacker == null
                || !attacker.Alive || attacker.Pos.Dimension != entity.Pos.Dimension
                || comp.IsRetaliatoryHostile(attacker) != true) return;

            // La agresión contra el dueño no es una amenaza de la que el NPC deba
            // huir según su rol de trabajo: activa defensa para cualquier rol/orden.
            // Follow sin arma conserva la proximidad y no abre una sesión Combat vacía;
            // la memoria del agresor queda registrada para cuando haya equipo utilizable.
            // La retirada por salud sigue teniendo prioridad en el coordinador.
            if (IsFollowOwnerProfile() && !HasUsableCombatKit())
            {
                damageResponseCombatActive = false;
                damageResponseFleeActive = false;
                return;
            }
            damageResponseCombatActive = true;
            damageResponseFleeActive = false;
            LogCd("owner-defense-response-pending", 2f,
                "el atacante dañó al propietario; activo defensa inmediata sin limitarla al rol Guardian");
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
            if (!SuspendSkinForPriorityInterruption("recuperación de navegación"))
            {
                StopNav();
                SetHeld(null);
            }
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
            if (TrySayCritical("msg-trapped", 300f))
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
