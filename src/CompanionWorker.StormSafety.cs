using System;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // El umbral coincide con el inicio del aviso vanilla «temporal storm approaching».
        const double TemporalStormReturnLeadDays = 0.35;
        const float TemporalStormOwnerStopDistance = 1.5f;

        bool temporalStormSafetyActive;
        bool temporalStormWasActive;
        bool temporalStormCombatActive;
        bool temporalStormWarningNoticeSent;
        bool temporalStormStartNoticeSent;
        bool temporalStormSafetyFleeRequested;
        Entity temporalStormFleeThreat;
        float temporalStormNoticeRetry;
        float temporalStormHomeStandRetry;
        Vec3d temporalStormHomeStand;

        /// <summary>
        /// Suspende el trabajo durante la aproximación/actividad de una tormenta temporal,
        /// vuelve junto al dueño y permanece en su entorno. No declara invulnerable al NPC:
        /// permite combate y huida, y usa el hogar asignado como alternativa si el dueño
        /// no está conectado o está en otra dimensión.
        /// </summary>
        bool TickTemporalStormSafety(float dt)
        {
            temporalStormNoticeRetry = Math.Max(0f, temporalStormNoticeRetry - dt);
            temporalStormHomeStandRetry = Math.Max(0f, temporalStormHomeStandRetry - dt);

            SystemTemporalStability stormSystem = sapi?.ModLoader?.GetModSystem<SystemTemporalStability>();
            var stormData = stormSystem?.StormData;
            double totalDays = sapi?.World?.Calendar?.TotalDays ?? 0d;
            string stormSetting = sapi?.World?.Config?.GetString("temporalStorms");
            bool stormsEnabled = !string.Equals(stormSetting, "off", StringComparison.OrdinalIgnoreCase)
                && (sapi?.World?.Config?.GetBool("temporalStability", true) ?? true);
            bool stormActive = stormsEnabled && stormSystem != null
                && (stormSystem.StormStrength > 0f || (stormData != null && stormData.nowStormActive));
            // StormData se crea con valores por defecto incluso en mundos donde el
            // sistema no llegó a programar tormentas. rareSpawnCount se inicializa
            // al preparar una tormenta real; evita activar falsamente el protocolo
            // por nextStormTotalDays=5 en mundos/ajustes sin calendario de tormentas.
            bool hasStormSchedule = stormData != null
                && (stormActive || stormData.rareSpawnCount != null);
            double daysUntilStorm = !hasStormSchedule
                ? double.MaxValue
                : stormData.nextStormTotalDays - totalDays;
            // Vanilla anuncia "approaching" entre 0.35 y 0.03 días. Empezamos
            // en el mismo límite superior y cubrimos también la fase inminente.
            // El margen negativo de 0.02 evita un hueco de un tick al arrancar.
            bool stormApproaching = stormsEnabled && hasStormSchedule && !stormActive
                && daysUntilStorm < TemporalStormReturnLeadDays
                && daysUntilStorm >= -0.02d;
            bool shouldProtect = stormActive || stormApproaching;

            // Si el mundo terminó la tormenta mientras el compañero no estaba activo,
            // el marcador persistente permite cerrar el recuerdo sin inventar una tormenta
            // a partir de una simple aproximación cancelada.
            if (!shouldProtect && entity?.Attributes?.GetBool(StormMemoryPendingAttribute, false) == true)
                CompleteTemporalStormPersonalMemory(totalDays);

            if (!shouldProtect)
            {
                if (temporalStormSafetyActive)
                {
                    bool stormReallyStarted = temporalStormWasActive;
                    temporalStormSafetyActive = false;
                    temporalStormWasActive = false;
                    temporalStormSafetyFleeRequested = false;
                    temporalStormFleeThreat = null;
                    if (fleeing)
                    {
                        // La tormenta terminó antes de confirmar la resolución de la amenaza:
                        // no etiquetar esa huida como éxito ni dejar una muestra pendiente.
                        CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                            DecisionLearningOutcome.Interrupted);
                        fleeing = false;
                        fleeTimer = 0f;
                        if (coordinatedTaskOwner == AutonomyIntent.Flee)
                            TaskCoordinatorComplete(AutonomyIntent.Flee, "la tormenta terminó durante la huida");
                    }
                    if (temporalStormCombatActive)
                    {
                        temporalStormCombatActive = false;
                        if (fighting)
                        {
                            fighting = false;
                            CancelBowDraw();
                            bowFiringStand = null;
                            bowFiringTargetEntityId = 0;
                            bowMeleeFallbackTargetEntityId = 0;
                            SetHeld(null);
                            StopNav();
                            TraceCombatTargetLost("terminó la tormenta; se libera el combate exclusivo de protección temporal");
                        }
                        if (coordinatedTaskOwner == AutonomyIntent.Combat)
                            TaskCoordinatorComplete(AutonomyIntent.Combat, "terminó la tormenta; se libera el combate exclusivo de protección temporal");
                    }
                    temporalStormWarningNoticeSent = false;
                    temporalStormStartNoticeSent = false;
                    temporalStormNoticeRetry = 0f;
                    temporalStormHomeStand = null;
                    temporalStormHomeStandRetry = 0f;
                    CancelBowDraw();
                    StopNav();

                    if (coordinatedTaskOwner == AutonomyIntent.StormSafety)
                        TaskCoordinatorComplete(AutonomyIntent.StormSafety,
                            stormReallyStarted ? "la tormenta temporal terminó" : "se canceló la aproximación de la tormenta");

                    if (stormReallyStarted)
                    {
                        CompleteTemporalStormPersonalMemory(totalDays);
                        TrySay("msg-storm-ended", 120f);
                        Log("la tormenta temporal terminó; libero la protección y puedo reanudar mi profesión");
                    }
                    else
                    {
                        Log("la aproximación de la tormenta terminó sin que llegara a comenzar; restauro mi orden anterior");
                    }
                }
                return false;
            }

            bool justEntered = !temporalStormSafetyActive;
            temporalStormSafetyActive = true;
            if (justEntered)
            {
                temporalStormSafetyFleeRequested = false;
                temporalStormHomeStand = null;
                temporalStormHomeStandRetry = 0f;
                temporalStormNoticeRetry = 0f;
                Log("tormenta temporal detectada con antelación; suspendo mi profesión y regreso junto al dueño");
            }

            if (!stormActive && !temporalStormWarningNoticeSent && temporalStormNoticeRetry <= 0f)
            {
                temporalStormWarningNoticeSent = TrySay("msg-storm-warning", 180f);
                temporalStormNoticeRetry = 20f;
            }

            if (stormActive && !temporalStormWasActive)
            {
                temporalStormWasActive = true;
                MarkTemporalStormMemoryPending(totalDays);
                temporalStormNoticeRetry = 0f;
                Log("la tormenta temporal ya está activa; mantendré la protección cerca del dueño");
            }
            if (stormActive && !temporalStormStartNoticeSent && temporalStormNoticeRetry <= 0f)
            {
                temporalStormStartNoticeSent = TrySay("msg-storm-started", 180f);
                temporalStormNoticeRetry = 20f;
            }

            // La prioridad de salida del agua y retirada médica se resuelve antes de llegar
            // aquí. Combat/Flee pueden interrumpir StormSafety y volverán a él al terminar.
            bool claimedStormSafety = TaskCoordinatorTryClaim(AutonomyIntent.StormSafety,
                stormActive ? "protegerse durante una tormenta temporal" : "volver con el dueño antes de la tormenta");

            if (fleeing)
            {
                if (TryFlee(dt, temporalStormFleeThreat))
                {
                    RecordAutonomyIntent(AutonomyIntent.Flee);
                    return true;
                }
            }

            // La defensa se habilita durante la tormenta para todos los roles, incluso
            // Guardia en Follow/Pause. Su burbuja es local al dueño y al propio NPC.
            if (TryFight(stormDefense: true))
            {
                temporalStormCombatActive = fighting || bowDrawing
                    || coordinatedTaskOwner == AutonomyIntent.Combat;
                RecordAutonomyIntent(AutonomyIntent.Combat);
                return true;
            }
            temporalStormCombatActive = false;

            if (temporalStormSafetyFleeRequested)
            {
                temporalStormSafetyFleeRequested = false;
                Entity fleeThreat = temporalStormFleeThreat;
                if (TryFlee(dt, fleeThreat))
                {
                    RecordAutonomyIntent(AutonomyIntent.Flee);
                    return true;
                }
            }

            // Si un combate/huida ya poseía el turno cuando terminó el escaneo, su
            // coordinador habrá reanudado StormSafety. Reintentar la reclamación es barato.
            if (!claimedStormSafety && coordinatedTaskOwner != AutonomyIntent.StormSafety)
                claimedStormSafety = TaskCoordinatorTryClaim(AutonomyIntent.StormSafety,
                    "reanudar protección temporal tras resolver una amenaza");
            if (!claimedStormSafety && coordinatedTaskOwner != AutonomyIntent.StormSafety)
            {
                // No desplazar una emergencia de prioridad superior. Mantener la sesión
                // de tormenta activa para retomarla cuando la emergencia termine.
                return true;
            }

            if (sleeping) WakeUp();
            if (bedTrip)
            {
                bedTrip = false;
                bedFor = null;
                bedStand = null;
                bedPreparedPath = null;
                bedRetryTimer = 0f;
            }
            TickTemporalStormFoodMaintenance();
            CancelBowDraw();
            SetHeld(null);

            IServerPlayer ownerPlayer = sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer;
            Entity ownerEntity = ownerPlayer?.Entity;
            if (ownerEntity != null && ownerEntity.Pos.Dimension == entity.Pos.Dimension)
            {
                temporalStormHomeStand = null;
                double distance = entity.Pos.XYZ.DistanceTo(ownerEntity.Pos.XYZ);
                if (distance > TemporalStormOwnerStopDistance)
                {
                    float speed = distance > 12d ? RunSpeed : FollowSpeed;
                    GoTo(ownerEntity.Pos.XYZ, speed, TemporalStormOwnerStopDistance, 0.65);
                    LogCd("storm-return-owner", 20f,
                        "regreso junto al dueño para permanecer con él durante la tormenta temporal");
                }
                else
                {
                    StopNav();
                    LogCd("storm-stay-owner", 45f,
                        "estoy junto al dueño; permaneceré cerca y defenderé esta posición durante la tormenta");
                }
            }
            else
            {
                // Alternativa cuando el dueño está desconectado/en otra dimensión:
                // intentar volver al punto de hogar o cama asignados. No se presenta
                // como refugio garantizado; solo es el mejor destino persistente disponible.
                BlockPos fallback = comp.HomePos ?? comp.BedPos;
                if (fallback == null)
                {
                    StopNav();
                    LogCd("storm-no-owner-home", 30f,
                        "no encuentro al dueño ni tengo hogar/cama asignados; permanezco aquí y me defenderé de las amenazas cercanas");
                }
                else
                {
                    if (temporalStormHomeStand == null && temporalStormHomeStandRetry <= 0f)
                    {
                        temporalStormHomeStand = FindStandNear(fallback, 4, true);
                        if (temporalStormHomeStand == null)
                        {
                            temporalStormHomeStandRetry = 5f;
                            LogCd("storm-home-no-access", 30f,
                                "no encuentro todavía una posición transitable junto al hogar asignado; volveré a intentarlo");
                        }
                    }

                    if (temporalStormHomeStand != null)
                    {
                        if (entity.Pos.XYZ.DistanceTo(temporalStormHomeStand) > 2d)
                            GoTo(temporalStormHomeStand, RunSpeed, 1.5f, 0.75);
                        else
                        {
                            StopNav();
                            LogCd("storm-home-arrived", 45f,
                                "llegué al punto de hogar asignado; esperaré allí hasta que termine la tormenta");
                        }
                    }
                    else
                    {
                        StopNav();
                    }
                }
            }

            RecordAutonomyIntent(AutonomyIntent.StormSafety);
            return true;
        }

        void YieldStormDefenseToFlee(Entity threat, string reason)
        {
            temporalStormSafetyFleeRequested = true;
            temporalStormFleeThreat = threat;

            // Combat y Flee comparten prioridad. Si Combat ya era propietario de la
            // sesión, debe liberar expresamente el turno para que la huida pueda
            // reclamarlo en este mismo tick (también en Guardia/Escolta).
            temporalStormCombatActive = false;
            if (fighting)
            {
                fighting = false;
                CancelBowDraw();
                bowFiringStand = null;
                bowFiringTargetEntityId = 0;
                bowMeleeFallbackTargetEntityId = 0;
                SetHeld(null);
                StopNav();
                TraceCombatTargetLost(reason ?? "defensa temporal cedida a huida");
            }

            if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.Combat)
                TaskCoordinatorComplete(AutonomyIntent.Combat, "defensa temporal cedida a huida");

            LogCd("storm-defense-yield", 5f,
                (reason ?? "amenaza peligrosa") + "; cedo la defensa y priorizo escapar durante la tormenta");
        }

        /// <summary>
        /// Permite comer durante la protección sin llamar TickEatingIfNeeded(), que
        /// reinicia el Job activo. Así se conserva el objetivo suspendido para retomarlo
        /// al terminar la tormenta. No consume comida durante combate o huida.
        /// </summary>
        void TickTemporalStormFoodMaintenance()
        {
            bool hasFood = HasFood();
            if (hungerBlocked && hasFood && satLocal < HungerEmergencyResume)
                eating = true;

            if (hungerBlocked && satLocal >= HungerEmergencyResume)
            {
                hungerBlocked = false;
                Log("emergencia por hambre finalizada durante la protección temporal; puedo mantenerme cerca del dueño");
                Say("msg-food-recovered", 120f);
            }

            float threshold = EntityBehaviorCompanion.MaxSaturation * 0.80f;
            if (satLocal >= threshold || !hasFood) eating = false;
            else eating = true;

            if (!eating || satLocal < 0f || satLocal >= threshold || !hasFood
                || fighting || fleeing || eatCd > 0f)
                return;

            if (TryEat(ref satLocal))
            {
                eatCd = 2f;
                comp.SetSaturation(satLocal);
                satSynced = satLocal;
                satSyncTimer = 0f;
            }
            else
            {
                eating = false;
                eatCd = 8f;
            }
        }
    }
}
