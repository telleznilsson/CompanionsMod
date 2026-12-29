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
        float temporalStormNoticeRetry;
        float temporalStormHomeStandRetry;
        Vec3d temporalStormHomeStand;

        /// <summary>
        /// Suspende el trabajo durante la aproximación/actividad de una tormenta temporal,
        /// vuelve junto al dueño y permanece en su entorno. El motor de combate actúa como
        /// subacción de esta protección; se inhiben la huida y la retirada médica.
        /// Usa el hogar asignado como alternativa si el dueño no está conectado o está en otra dimensión.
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
                            CancelStoneCharge();
                            bowFiringStand = null;
                            bowFiringTargetEntityId = 0;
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
                    combatNavigationLocalContextKnown = false;
                    combatNavigationLocalCenter = null;
                    combatNavigationLocalRadius = 0d;
                    combatSleepHoldTimer = 0f;
                    CancelBowDraw();
                    CancelStoneCharge();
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
                // La aproximación de tormenta tiene prioridad aunque no aparezca
                // ningún enemigo ese tick: despertar aquí evita dormir durante StormSafety.
                if (sleeping || bedTrip)
                    CancelSleepState("aproximación de tormenta temporal", wakeCommittedSleep: true);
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

            // StormSafety es la tarea propietaria durante toda la tormenta. Combat se
            // ejecuta como subacción del motor normal, sin reclamar/preemptar al padre.
            // Así el coordinador no alterna StormSafety ↔ Combat cada vez que cambia
            // la validación de un objetivo o entra un daño reciente.
            bool claimedStormSafety = coordinatedTaskOwner == AutonomyIntent.StormSafety
                || TaskCoordinatorTryClaim(AutonomyIntent.StormSafety,
                    stormActive ? "protegerse durante una tormenta temporal" : "volver con el dueño antes de la tormenta");
            if (justEntered)
            {
                if (fleeing)
                {
                    CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                        DecisionLearningOutcome.Interrupted);
                    fleeing = false;
                    fleeTimer = 0f;
                    fleeThreatEntityId = 0L;
                }
                if (retreating)
                {
                    CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalHealthRetreat,
                        DecisionLearningOutcome.Interrupted);
                    retreating = false;
                    healthRetreatFor = null;
                    healthRetreatStand = null;
                    healthRetreatRetry = 0f;
                    healthAwaitingMedicine = false;
                }
                // El estado de cama ya fue cerrado por CancelSleepState arriba.
                damageResponseFleeActive = false;
                Entity recentStormAttacker = FindNearestRecentDamageThreatForDefense();
                if (recentStormAttacker != null && HasUsableCombatKit())
                {
                    damageResponseCombatActive = true;
                    BeginDamageResponseLearning(recentStormAttacker);
                }
                StopNav();
                Log("durante la tormenta no huiré ni iniciaré retirada médica; defenderé junto al dueño con mi equipo disponible");
            }

            if (!claimedStormSafety && coordinatedTaskOwner != AutonomyIntent.StormSafety)
            {
                // Una emergencia de prioridad superior (por ejemplo WaterEscape) no
                // puede ser desplazada por la protección temporal ni por su subacción Combat.
                temporalStormCombatActive = false;
                return true;
            }

            // El daño recibido durante la tormenta se convierte siempre en respuesta
            // de combate si existe equipo; nunca permite que DamageResponse reactive Flee.
            Entity stormDamageThreat = FindNearestRecentDamageThreatForDefense();
            if (stormDamageThreat != null || damageResponseFleeActive)
            {
                damageResponseFleeActive = false;
                if (HasUsableCombatKit())
                {
                    damageResponseCombatActive = true;
                    BeginDamageResponseLearning(stormDamageThreat);
                }
            }

            // La defensa se habilita para todos los roles, incluso Guardia en Follow/Pause.
            // TryFight conserva el motor normal: arco a distancia y melee al entrar en rango.
            bool combatActionActive = TryFight(stormDefense: true,
                damageResponse: damageResponseCombatActive, preferredThreat: stormDamageThreat);
            temporalStormCombatActive = combatActionActive && (fighting || bowDrawing || stoneCharging);

            // HiredCritical retorna inmediatamente cuando StormSafety está activo, por
            // lo que la fase MedicalCare normal nunca llega a ejecutarse. Invocarla aquí
            // después de resolver el tick de combate permite curación/comida en ventanas
            // seguras sin reclamar MedicalCare ni quitarle el control a Combat.
            TickSurvivalMedicalCare();

            if (combatActionActive)
            {
                // El motor Combat está actuando, pero StormSafety conserva la propiedad
                // de la sesión y será quien reanude la profesión al terminar la tormenta.
                RecordAutonomyIntent(AutonomyIntent.StormSafety);
                return true;
            }
            temporalStormCombatActive = false;

            // Si Combat terminó o no hay amenaza alcanzable, se retoma la permanencia junto
            // al dueño. Reintentar la reclamación es barato tras resolver cualquier amenaza.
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

        /// <summary>
        /// Recupera la saciedad hasta el umbral general del 70 % durante StormSafety,
        /// sin llamar al flujo normal de Eating, que reinicia Job. Conserva la ventana
        /// segura de consumo incluso cuando Combat sigue siendo el propietario.
        /// </summary>
        void TickTemporalStormFoodMaintenance(double nearestHostileDistance = double.MaxValue)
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

            // StormSafety conserva la ventana segura de consumo, pero usa el mismo
            // disparador general: comenzar por debajo del 70 % y detenerse al recuperarlo.
            float threshold = EntityBehaviorCompanion.MaxSaturation * SurvivalNeedsStartFraction;
            if (satLocal >= threshold || !hasFood) eating = false;
            else eating = true;

            // Arco y piedra tienen enfriamientos separados; ambos abren una ventana
            // fisiológica segura. Solo el arco bloquea la mano secundaria.
            // En melee se reutiliza el hueco de recuperación entre golpes.
            bool attackWindowOpen = !fighting || (!bowDrawing && !stoneCharging
                && (actionCd > 0.05f || bowReloadTimer > 0.05f || stoneThrowTimer > 0.05f));
            bool hostileTooClose = !fighting && nearestHostileDistance <= 2.5d;
            if (!eating || satLocal < 0f || satLocal >= threshold || !hasFood
                || fleeing || !attackWindowOpen || hostileTooClose || eatCd > 0f)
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
