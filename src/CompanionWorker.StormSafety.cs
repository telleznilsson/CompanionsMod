using System;
using Vintagestory.API.Common;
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
        // El protocolo de tormenta permite reunirse con el dueño hasta 60 bloques.
        // Más allá de ese límite, el destino persistente es HomePos y después BedPos.
        const double TemporalStormOwnerSeekRadius = 60d;
        const float TemporalStormOwnerStopDistance = 2.15f;
        const int TemporalStormOwnerMaxPathFailures = 3;
        const long TemporalStormOwnerSeekTimeoutMs = 45000L;

        bool temporalStormSafetyActive;
        bool temporalStormWasActive;
        bool temporalStormCombatActive;
        bool temporalStormWarningNoticeSent;
        bool temporalStormStartNoticeSent;
        bool temporalStormOwnerDefenseJoined;
        bool temporalStormHomeDefenseActive;
        // Solo se activa cuando el dueño queda fuera/no es alcanzable y tampoco hay
        // una ruta utilizable a HomePos o BedPos. Es el único estado que habilita
        // combate, huida y retirada médica normales durante una tormenta.
        bool temporalStormFallbackDefenseActive;
        bool temporalStormFallbackNoticeSent;
        bool temporalStormEntryCleanupPending;
        bool temporalStormOwnerAbandonedForStorm;
        float temporalStormNoticeRetry;
        float temporalStormHomeStandRetry;
        Vec3d temporalStormHomeStand;
        Vec3d temporalStormBedStand;
        bool temporalStormUsingBedStand;
        BlockPos temporalStormSavedHomePosition;
        BlockPos temporalStormSavedBedPosition;
        Vec3d temporalStormDefenseAnchor;
        Vec3d temporalStormOwnerFailureTarget;
        Vec3d temporalStormOwnerGroundSample;
        Vec3d temporalStormOwnerGroundTarget;
        long temporalStormOwnerGroundTargetSampleMs;
        int temporalStormOwnerPathFailureCount;
        int temporalStormLastOwnerStartFailCount;
        long temporalStormLastOwnerNoPathUntilMs;
        long temporalStormOwnerSeekStartedMs;

        /// <summary>
        /// Suspende el trabajo durante la aproximación/actividad de una tormenta temporal.
        /// Si el dueño está dentro del radio habitual de vínculo, se busca su superficie
        /// transitable; si está lejos, se regresa al hogar/cama asignados. La defensa se
        /// activa una vez alcanzada esa posición segura y nunca bloquea el desplazamiento
        /// de reunión por conservar un combate antiguo.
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
            bool hasStormSchedule = stormData != null
                && (stormActive || stormData.rareSpawnCount != null);
            double daysUntilStorm = !hasStormSchedule
                ? double.MaxValue
                : stormData.nextStormTotalDays - totalDays;
            bool stormApproaching = stormsEnabled && hasStormSchedule && !stormActive
                && daysUntilStorm < TemporalStormReturnLeadDays
                && daysUntilStorm >= -0.02d;
            bool shouldProtect = stormActive || stormApproaching;

            if (!shouldProtect && entity?.Attributes?.GetBool(StormMemoryPendingAttribute, false) == true)
                CompleteTemporalStormPersonalMemory(totalDays);

            if (!shouldProtect)
            {
                if (temporalStormSafetyActive)
                {
                    bool stormReallyStarted = temporalStormWasActive;
                    temporalStormSafetyActive = false;
                    temporalStormWasActive = false;
                    if (fleeing || coordinatedTaskOwner == AutonomyIntent.Flee)
                    {
                        if (fleeing)
                        {
                            CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                                DecisionLearningOutcome.Interrupted);
                            fleeing = false;
                        }
                        fleeTimer = 0f;
                        fleeThreatEntityId = 0L;
                        damageResponseFleeActive = false;
                        if (coordinatedTaskOwner == AutonomyIntent.Flee)
                            TaskCoordinatorComplete(AutonomyIntent.Flee, "la tormenta terminó durante la huida");
                    }
                    if (temporalStormCombatActive || coordinatedTaskOwner == AutonomyIntent.Combat)
                    {
                        temporalStormCombatActive = false;
                        if (fighting || bowDrawing || stoneCharging)
                        {
                            fighting = false;
                            CancelBowDraw();
                            CancelStoneCharge();
                            bowFiringStand = null;
                            bowFiringTargetEntityId = 0L;
                            bowFiringUsesStone = false;
                            SetHeld(null);
                            StopNav();
                            TraceCombatTargetLost("terminó la tormenta; se libera el combate temporal");
                        }
                        if (coordinatedTaskOwner == AutonomyIntent.Combat)
                            TaskCoordinatorComplete(AutonomyIntent.Combat,
                                "terminó la tormenta; se libera el combate temporal");
                    }
                    temporalStormWarningNoticeSent = false;
                    temporalStormStartNoticeSent = false;
                    temporalStormFallbackNoticeSent = false;
                    temporalStormEntryCleanupPending = false;
                    temporalStormNoticeRetry = 0f;
                    ResetTemporalStormMovementState();
                    combatNavigationLocalContextKnown = false;
                    combatNavigationLocalCenter = null;
                    combatNavigationLocalRadius = 0d;
                    combatSleepHoldTimer = 0f;
                    CancelBowDraw();
                    CancelStoneCharge();
                    StopNav();

                    // También elimina StormSafety si estaba suspendida debajo de una
                    // retirada médica/combate/huida del fallback. Si HealthRetreat sigue
                    // activo, conserva su prioridad normal; al terminar ya no reanudará
                    // una sesión de tormenta que dejó de existir.
                    TaskCoordinatorComplete(AutonomyIntent.StormSafety,
                        stormReallyStarted ? "la tormenta temporal terminó" : "se canceló la aproximación de la tormenta");

                    if (stormReallyStarted)
                    {
                        CompleteTemporalStormPersonalMemory(totalDays);
                        TrySayCritical("msg-storm-ended", 120f);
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
                if (sleeping || bedTrip)
                    CancelSleepState("aproximación de tormenta temporal", wakeCommittedSleep: true);
                ResetTemporalStormMovementState();
                temporalStormEntryCleanupPending = true;
                temporalStormFallbackNoticeSent = false;
                temporalStormNoticeRetry = 0f;
                Log("tormenta temporal detectada con antelación; suspendo mi profesión y buscaré una posición segura: primero al dueño si está cerca, si no al hogar asignado");
            }

            if (stormActive && !temporalStormWasActive)
            {
                temporalStormWasActive = true;
                MarkTemporalStormMemoryPending(totalDays);
                temporalStormNoticeRetry = 0f;
                Log("la tormenta temporal ya está activa; mantendré la protección en la posición segura asignada");
            }

            // En el último fallback, las emergencias normales deben seguir ejecutándose
            // antes de que StormSafety intente recuperar su turno. De lo contrario, la
            // prioridad 18 del protocolo expulsaría a Flee/Combat (20) en cada Tick y
            // también impediría que HealthRetreat (10) continuara su ruta médica.
            if (temporalStormFallbackDefenseActive)
            {
                // Reevaluar salud antes de continuar Flee o Combat; una lesión nueva
                // debe poder quitarles el turno por la prioridad médica existente.
                if (TickHealthRetreat()) return true;
                if (coordinatedTaskOwner == AutonomyIntent.Flee
                    && TryFlee(dt, null, preserveWorkState: true)) return true;
                if (coordinatedTaskOwner == AutonomyIntent.Combat && TryFight())
                {
                    temporalStormCombatActive = fighting || bowDrawing || stoneCharging;
                    return true;
                }
            }

            bool claimedStormSafety = coordinatedTaskOwner == AutonomyIntent.StormSafety
                || TaskCoordinatorTryClaim(AutonomyIntent.StormSafety,
                    stormActive ? "protegerse durante una tormenta temporal" : "buscar una posición segura antes de la tormenta");


            if (!claimedStormSafety && coordinatedTaskOwner != AutonomyIntent.StormSafety)
            {
                temporalStormCombatActive = false;
                return true;
            }

            // Una emergencia de agua conserva prioridad absoluta. El protocolo de
            // tormenta permanece activo y reanudará el destino seguro al terminarla.
            if (coordinatedTaskOwner == AutonomyIntent.WaterEscape)
            {
                // No cancelar la navegación de escape ni borrar sus estados. La limpieza
                // de entrada queda pendiente y se ejecuta cuando WaterEscape termine.
                temporalStormCombatActive = false;
                return true;
            }

            if (temporalStormEntryCleanupPending)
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
                damageResponseFleeActive = false;
                damageResponseCombatActive = false;
                combatTargetValidationPending = false;
                SuspendStormCombatForTravel("la tormenta requiere reunirnos con el dueño o alcanzar un refugio antes de combatir");
                CancelBowDraw();
                CancelStoneCharge();
                bowFiringStand = null;
                bowFiringTargetEntityId = 0L;
                bowFiringUsesStone = false;
                combatPositionSearch = null;
                combatTargetValidationPending = false;
                coordinatedSuspendedTasks.Remove(AutonomyIntent.HealthRetreat);
                StopNav();
                temporalStormEntryCleanupPending = false;
                Log("StormSafety obtuvo el coordinador; limpio acciones previas solo después de que WaterEscape haya cedido el control");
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

            // HomePos y BedPos ya viven en WatchedAttributes, con XYZ y dimensión.
            // Mantener también una copia de trabajo independiente durante la tormenta
            // permite probar ambos destinos y detectar cambios de asignación sin perder
            // la referencia del otro.
            RefreshTemporalStormSavedPositions();

            IServerPlayer ownerPlayer = sapi?.World?.PlayerByUid(comp.OwnerUid) as IServerPlayer;
            Entity ownerEntity = ownerPlayer?.Entity;
            bool ownerSameDimension = ownerEntity != null
                && ownerEntity.Pos.Dimension == entity.Pos.Dimension;
            double ownerDistance = ownerSameDimension
                ? entity.Pos.XYZ.DistanceTo(ownerEntity.Pos.XYZ) : double.MaxValue;
            bool ownerWithinSeekRadius = ownerSameDimension
                && ownerDistance <= TemporalStormOwnerSeekRadius
                && !temporalStormOwnerAbandonedForStorm;

            // Aviso al detectar la tormenta, no al llegar: solo prometemos volver junto
            // al jugador cuando está dentro del radio real de reunión de 60 bloques.
            if (ownerWithinSeekRadius && stormActive && !temporalStormStartNoticeSent
                && temporalStormNoticeRetry <= 0f)
            {
                temporalStormStartNoticeSent = TrySayCritical("msg-storm-started", 180f);
                temporalStormNoticeRetry = 20f;
            }
            else if (ownerWithinSeekRadius && !stormActive && !temporalStormWarningNoticeSent
                && temporalStormNoticeRetry <= 0f)
            {
                temporalStormWarningNoticeSent = TrySayCritical("msg-storm-warning", 180f);
                temporalStormNoticeRetry = 20f;
            }
            else if (!ownerWithinSeekRadius && !temporalStormFallbackNoticeSent
                && temporalStormNoticeRetry <= 0f)
            {
                temporalStormFallbackNoticeSent = TrySayCritical("msg-storm-refuge", 180f);
                temporalStormNoticeRetry = 20f;
            }

            // Si el dueño está cerca, resolver su suelo con el mismo nodo de apoyo del
            // seguimiento normal. Nunca mandar A* a la coordenada vertical exacta del
            // jugador (que puede estar sobre una escalera, plataforma, caballo o aire).
            if (ownerWithinSeekRadius)
            {
                Vec3d ownerGroundTarget = ResolveTemporalStormOwnerGroundTarget(ownerEntity);
                if (ownerGroundTarget == null)
                {
                    temporalStormOwnerAbandonedForStorm = true;
                    temporalStormOwnerDefenseJoined = false;
                    LogCd("storm-owner-no-ground", 20f,
                        "el dueño está cerca, pero no encuentro una superficie de apoyo válida bajo su posición; regreso al hogar para protegerme allí");
                }
                else
                {
                    temporalStormHomeDefenseActive = false;
                    temporalStormFallbackDefenseActive = false;
                    temporalStormDefenseAnchor = null;
                    double groundDistance = entity.Pos.XYZ.DistanceTo(ownerGroundTarget);
                    if (groundDistance <= TemporalStormOwnerStopDistance)
                    {
                        StopNav();
                        temporalStormOwnerDefenseJoined = true;
                        temporalStormFallbackDefenseActive = false;
                        temporalStormOwnerSeekStartedMs = 0L;
                        temporalStormDefenseAnchor = ownerGroundTarget.Clone();
                        temporalStormHomeStand = null;
                        temporalStormOwnerPathFailureCount = 0;
                        temporalStormOwnerFailureTarget = null;
                        temporalStormLastOwnerNoPathUntilMs = 0L;
                        temporalStormLastOwnerStartFailCount = 0;
                        if (!temporalStormWarningNoticeSent && !stormActive && temporalStormNoticeRetry <= 0f)
                        {
                            // Esta clave promete explícitamente que volverá junto al jugador:
                            // solo se envía tras confirmar la llegada física a su entorno.
                            temporalStormWarningNoticeSent = TrySayCritical("msg-storm-warning", 180f);
                            temporalStormNoticeRetry = 20f;
                        }
                        if (!temporalStormStartNoticeSent && stormActive && temporalStormNoticeRetry <= 0f)
                        {
                            // La clave también promete permanecer cerca del dueño. No se usa
                            // cuando el protocolo eligió el hogar como refugio alternativo.
                            temporalStormStartNoticeSent = TrySayCritical("msg-storm-started", 180f);
                            temporalStormNoticeRetry = 20f;
                        }
                        LogCd("storm-owner-arrived", 30f,
                            "ya alcancé una superficie transitable junto al dueño; permaneceré en su entorno y defenderé esta posición durante la tormenta");
                    }
                    else
                    {
                        temporalStormOwnerDefenseJoined = false;
                        long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
                        if (temporalStormOwnerSeekStartedMs <= 0L)
                            temporalStormOwnerSeekStartedMs = nowMs;

                        SuspendStormCombatForTravel("priorizo reunirme con el dueño antes de iniciar otra persecución");
                        float speed = ownerDistance > 12d ? RunSpeed : FollowSpeed;
                        GoTo(ownerGroundTarget, speed, TemporalStormOwnerStopDistance,
                            ownerDistance > 12d ? 2.5 : 1.5);
                        ObserveTemporalStormOwnerRoute(ownerGroundTarget);

                        bool ownerSeekTimedOut = temporalStormOwnerSeekStartedMs > 0L
                            && nowMs - temporalStormOwnerSeekStartedMs >= TemporalStormOwnerSeekTimeoutMs;
                        if (temporalStormOwnerPathFailureCount < TemporalStormOwnerMaxPathFailures
                            && !ownerSeekTimedOut)
                        {
                            TickSurvivalMedicalCare();
                            RecordAutonomyIntent(AutonomyIntent.StormSafety);
                            return true;
                        }

                        temporalStormOwnerAbandonedForStorm = true;
                        temporalStormOwnerDefenseJoined = false;
                        StopNav();
                        string fallbackReason = ownerSeekTimedOut
                            ? "agoté el tiempo de reunión sin alcanzar una ruta estable"
                            : "A* agotó tres intentos de ruta hacia el dueño";
                        Log("no pude reunirme con el dueño a tiempo (" + fallbackReason
                            + "); cambio al hogar asignado para mantener una defensa estable");
                    }
                }
            }
            else
            {
                temporalStormOwnerDefenseJoined = false;
                temporalStormOwnerSeekStartedMs = 0L;
                if (ownerSameDimension && ownerDistance > TemporalStormOwnerSeekRadius)
                    LogCd("storm-owner-out-of-range", 30f,
                        "el dueño está a " + ownerDistance.ToString("0.0")
                        + " bloques, fuera del radio de reunión de " + TemporalStormOwnerSeekRadius
                        + "; regreso al hogar asignado y defenderé esa zona");
            }

            if ((!ownerWithinSeekRadius || temporalStormOwnerAbandonedForStorm)
                && !temporalStormFallbackNoticeSent && temporalStormNoticeRetry <= 0f)
            {
                temporalStormFallbackNoticeSent = TrySayCritical("msg-storm-refuge", 180f);
                temporalStormNoticeRetry = 20f;
            }

            // Dueño desconectado, en otra dimensión, a más de 60 bloques o con una
            // ruta de reunión agotada: probar por separado HomePos y BedPos. Ambos
            // stands se resuelven antes de viajar para poder usar la cama de inmediato
            // si A* confirma que el hogar dejó de ser accesible.
            if (!temporalStormOwnerDefenseJoined)
            {
                bool homeInDimension = temporalStormSavedHomePosition != null
                    && temporalStormSavedHomePosition.dimension == entity.Pos.Dimension;
                bool bedInDimension = temporalStormSavedBedPosition != null
                    && temporalStormSavedBedPosition.dimension == entity.Pos.Dimension;
                if (temporalStormHomeStand == null && temporalStormBedStand == null
                    && temporalStormHomeStandRetry <= 0f)
                {
                    int homeVerticalRange = Math.Min(60,
                        Math.Max(12, (int)Math.Ceiling(comp?.GuardianRadius ?? 40f)));
                    // Resolver primero el hogar. La cama ya permanece guardada en una
                    // variable independiente, pero solo ejecutar su A* si el hogar no
                    // tiene stand o si su ruta acaba de fallar; no duplicar búsquedas caras.
                    temporalStormHomeStand = homeInDimension
                        ? FindGuardAnchorStand(temporalStormSavedHomePosition, 3, homeVerticalRange)
                        : null;
                    temporalStormUsingBedStand = false;
                    bool distinctBedPosition = bedInDimension
                        && !SameTemporalStormSavedPosition(temporalStormSavedBedPosition,
                            temporalStormSavedHomePosition);
                    if (temporalStormHomeStand == null && distinctBedPosition)
                    {
                        temporalStormBedStand = FindGuardAnchorStand(
                            temporalStormSavedBedPosition, 3, homeVerticalRange);
                        temporalStormUsingBedStand = temporalStormBedStand != null;
                    }

                    if (temporalStormHomeStand == null && temporalStormBedStand == null)
                    {
                        temporalStormHomeStandRetry = 8f;
                        temporalStormHomeDefenseActive = true;
                        temporalStormFallbackDefenseActive = true;
                        temporalStormDefenseAnchor = entity.Pos.XYZ.Clone();
                        StopNav();
                        LogCd("storm-home-no-access", 30f,
                            "no encuentro una ruta comprobable ni al hogar ni a la cama asignados; me mantendré aquí en defensa local y volveré a comprobar ambos destinos");
                    }
                }

                Vec3d selectedHomeStand = temporalStormUsingBedStand
                    ? temporalStormBedStand : temporalStormHomeStand;
                if (selectedHomeStand != null)
                {
                    SuspendStormCombatForTravel("abandono cualquier combate para alcanzar el hogar o la cama asignados");
                    bool reachedAnchor;
                    bool routeStarted = TryTemporalStormTravelToAnchor(selectedHomeStand,
                        temporalStormUsingBedStand ? "la cama asignada" : "el hogar asignado",
                        out reachedAnchor);

                    // Si A* rechaza el hogar, probar inmediatamente la cama guardada.
                    // No esperar al siguiente ciclo de reintento ni perder su coordenada.
                    if (!routeStarted && !temporalStormUsingBedStand)
                    {
                        if (temporalStormBedStand == null && bedInDimension
                            && !SameTemporalStormSavedPosition(temporalStormSavedBedPosition,
                                temporalStormSavedHomePosition))
                        {
                            int bedVerticalRange = Math.Min(60,
                                Math.Max(12, (int)Math.Ceiling(comp?.GuardianRadius ?? 40f)));
                            temporalStormBedStand = FindGuardAnchorStand(
                                temporalStormSavedBedPosition, 3, bedVerticalRange);
                        }
                        if (temporalStormBedStand != null)
                        {
                            StopNav();
                            temporalStormUsingBedStand = true;
                            routeStarted = TryTemporalStormTravelToAnchor(temporalStormBedStand,
                                "la cama asignada", out reachedAnchor);
                        }
                    }

                    if (!routeStarted)
                    {
                        temporalStormHomeStand = null;
                        temporalStormBedStand = null;
                        temporalStormUsingBedStand = false;
                        temporalStormHomeStandRetry = 8f;
                        temporalStormHomeDefenseActive = true;
                        temporalStormFallbackDefenseActive = true;
                        temporalStormDefenseAnchor = entity.Pos.XYZ.Clone();
                        StopNav();
                        LogCd("storm-home-route-failed", 30f,
                            "A* no confirmó una ruta ni al hogar ni a la cama; mantengo esta posición como ancla defensiva y volveré a buscar ambos puntos");
                    }
                    else if (!reachedAnchor)
                    {
                        temporalStormFallbackDefenseActive = false;
                        TickSurvivalMedicalCare();
                        RecordAutonomyIntent(AutonomyIntent.StormSafety);
                        return true;
                    }
                }
                else if (temporalStormHomeDefenseActive)
                {
                    // No existe hogar/cama accesible: defender el punto actual y
                    // reintentar por separado ambos destinos cuando venza el intervalo.
                    temporalStormFallbackDefenseActive = true;
                    temporalStormDefenseAnchor ??= entity.Pos.XYZ.Clone();
                }
            }

            // El motor de combate solo puede detener el desplazamiento después de haber
            // alcanzado al dueño o una posición segura en casa. Así una persecución vieja
            // ya no congela el regreso; en el destino, el motor Combat normal actúa como
            // subacción mientras StormSafety conserva la propiedad de la sesión.
            bool atStormDefenseAnchor = temporalStormOwnerDefenseJoined || temporalStormHomeDefenseActive;
            if (!atStormDefenseAnchor)
            {
                SuspendStormCombatForTravel("todavía estoy alcanzando la posición segura; no iniciaré combate lejos de ella");
                TickSurvivalMedicalCare();
                RecordAutonomyIntent(AutonomyIntent.StormSafety);
                return true;
            }

            if (temporalStormFallbackDefenseActive)
                return TickTemporalStormFallbackDefense(dt);

            Entity stormDamageThreat = FindNearestRecentDamageThreatForDefense();
            if (stormDamageThreat != null)
            {
                damageResponseFleeActive = false;
                // Cualquier arma utilizable del kit normal habilita defensa local;
                // el selector común conserva la preferencia arco/piedras/melee.
                if (HasUsableCombatKit())
                {
                    damageResponseCombatActive = true;
                    BeginDamageResponseLearning(stormDamageThreat);
                }
            }

            bool combatActionActive = TryFight(stormDefense: true,
                damageResponse: damageResponseCombatActive, preferredThreat: stormDamageThreat);
            temporalStormCombatActive = combatActionActive && (fighting || bowDrawing || stoneCharging);

            TickSurvivalMedicalCare();
            if (combatActionActive)
            {
                RecordAutonomyIntent(AutonomyIntent.StormSafety);
                return true;
            }

            temporalStormCombatActive = false;
            if (sleeping) WakeUp();
            if (navigating) StopNav();
            CancelBowDraw();
            CancelStoneCharge();
            SetHeld(null);
            RecordAutonomyIntent(AutonomyIntent.StormSafety);
            return true;
        }


        bool TickTemporalStormFallbackDefense(float dt)
        {
            // Solo se entra aquí si el dueño no pudo reunirse y no hay ruta accesible
            // a HomePos ni BedPos. En esta situación sí recuperamos la supervivencia
            // normal: retirada médica primero, después huida ante amenaza superior o
            // falta de equipo, y combate normal para las amenazas que sí puede asumir.
            if (TickHealthRetreat())
            {
                temporalStormCombatActive = false;
                return true;
            }

            Entity nearbyThreat = sapi?.World?.GetNearestEntity(entity.Pos.XYZ, 14f, 6f,
                candidate => IsHostile(candidate) && !ShouldIgnoreUndergroundHostileForWork(candidate));
            bool alreadyFleeing = fleeing || coordinatedTaskOwner == AutonomyIntent.Flee
                || damageResponseFleeActive;
            bool shouldFlee = alreadyFleeing;
            if (!shouldFlee && nearbyThreat != null)
            {
                int localHostiles = CountHostilesWithin(entity.Pos.XYZ, 14d, 6f);
                shouldFlee = !HasUsableCombatKit()
                    || ShouldRetreatFromHostile(nearbyThreat, out _)
                    || ShouldRetreatFromHostileGroup(nearbyThreat, localHostiles, out _);
            }

            if (shouldFlee && TryFlee(dt, nearbyThreat, preserveWorkState: true))
            {
                temporalStormCombatActive = false;
                return true;
            }

            Entity recentDamageThreat = FindNearestRecentDamageThreatForDefense();
            if (recentDamageThreat != null)
            {
                damageResponseCombatActive = true;
                damageResponseFleeActive = false;
                BeginDamageResponseLearning(recentDamageThreat);
            }
            bool combatActionActive = TryFight(damageResponse: damageResponseCombatActive,
                preferredThreat: recentDamageThreat ?? nearbyThreat);
            temporalStormCombatActive = combatActionActive && (fighting || bowDrawing || stoneCharging);
            TickSurvivalMedicalCare();
            if (combatActionActive) return true;

            temporalStormCombatActive = false;
            if (sleeping) WakeUp();
            if (navigating && !fleeing && !retreating) StopNav();
            RecordAutonomyIntent(AutonomyIntent.StormSafety);
            return true;
        }

        void ResetTemporalStormMovementState()
        {
            temporalStormHomeStand = null;
            temporalStormBedStand = null;
            temporalStormUsingBedStand = false;
            temporalStormSavedHomePosition = null;
            temporalStormSavedBedPosition = null;
            temporalStormHomeStandRetry = 0f;
            temporalStormDefenseAnchor = null;
            temporalStormOwnerDefenseJoined = false;
            temporalStormHomeDefenseActive = false;
            temporalStormFallbackDefenseActive = false;
            temporalStormOwnerAbandonedForStorm = false;
            temporalStormOwnerPathFailureCount = 0;
            temporalStormLastOwnerStartFailCount = 0;
            temporalStormLastOwnerNoPathUntilMs = 0L;
            temporalStormOwnerFailureTarget = null;
            temporalStormOwnerGroundSample = null;
            temporalStormOwnerGroundTarget = null;
            temporalStormOwnerGroundTargetSampleMs = 0L;
            temporalStormOwnerSeekStartedMs = 0L;
        }

        static bool SameTemporalStormSavedPosition(BlockPos first, BlockPos second)
        {
            if (first == null || second == null) return first == second;
            return first.X == second.X && first.Y == second.Y && first.Z == second.Z
                && first.dimension == second.dimension;
        }

        void RefreshTemporalStormSavedPositions()
        {
            BlockPos currentHome = comp?.HomePos;
            BlockPos currentBed = comp?.BedPos;
            bool homeChanged = !SameTemporalStormSavedPosition(
                currentHome, temporalStormSavedHomePosition);
            bool bedChanged = !SameTemporalStormSavedPosition(
                currentBed, temporalStormSavedBedPosition);
            if (!homeChanged && !bedChanged) return;

            temporalStormSavedHomePosition = currentHome?.Copy();
            temporalStormSavedBedPosition = currentBed?.Copy();
            temporalStormHomeStand = null;
            temporalStormBedStand = null;
            temporalStormUsingBedStand = false;
            temporalStormHomeStandRetry = 0f;
            if (!temporalStormOwnerDefenseJoined)
            {
                StopNav(); // invalidar cualquier ruta hacia la asignación anterior
                temporalStormHomeDefenseActive = false;
                temporalStormFallbackDefenseActive = false;
                temporalStormDefenseAnchor = null;
            }
            LogCd("storm-saved-anchors-refreshed", 20f,
                "actualicé por separado las coordenadas persistentes de hogar y cama para la protección temporal");
        }

        bool TryTemporalStormTravelToAnchor(Vec3d anchor, string anchorName, out bool reached)
        {
            reached = false;
            if (anchor == null) return false;

            if (entity.Pos.XYZ.DistanceTo(anchor) <= 2.0d)
            {
                StopNav();
                temporalStormHomeDefenseActive = true;
                temporalStormFallbackDefenseActive = false;
                temporalStormDefenseAnchor = anchor.Clone();
                reached = true;
                LogCd("storm-home-arrived", 45f,
                    "llegué a " + anchorName + "; permaneceré aquí y defenderé esta posición hasta que termine la tormenta");
                return true;
            }

            temporalStormHomeDefenseActive = false;
            temporalStormDefenseAnchor = null;
            GoTo(anchor, RunSpeed, 1.5f, 1.5);
            if (IsTemporalStormPathUnavailable(anchor))
            {
                StopNav();
                return false;
            }
            return true;
        }

        Vec3d ResolveTemporalStormOwnerGroundTarget(Entity owner)
        {
            if (owner?.Pos == null || entity?.Pos == null
                || owner.Pos.Dimension != entity.Pos.Dimension) return null;
            Vec3d ownerPos = owner.Pos.XYZ.Clone();
            if (owner is EntityAgent ownerAgent && (ownerAgent.Swimming || ownerAgent.FeetInLiquid))
                return ownerPos;

            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            bool ownerMoved = temporalStormOwnerGroundSample == null
                || HorizontalDistanceSquared(ownerPos, temporalStormOwnerGroundSample) >= 1.0
                || Math.Abs(ownerPos.Y - temporalStormOwnerGroundSample.Y) >= 0.75;
            bool refresh = temporalStormOwnerGroundTargetSampleMs <= 0L || ownerMoved
                || now - temporalStormOwnerGroundTargetSampleMs >= 300L;
            if (!refresh) return temporalStormOwnerGroundTarget?.Clone();

            PrepNav();
            NodeRec support = StartNode(ownerPos);
            temporalStormOwnerGroundTarget = support != null
                ? new Vec3d(support.X + 0.5d, support.Surface, support.Z + 0.5d)
                : null;
            temporalStormOwnerGroundSample = ownerPos;
            temporalStormOwnerGroundTargetSampleMs = now;
            return temporalStormOwnerGroundTarget?.Clone();
        }

        void ObserveTemporalStormOwnerRoute(Vec3d target)
        {
            if (target == null || sapi?.World == null) return;
            if (temporalStormOwnerFailureTarget == null
                || temporalStormOwnerFailureTarget.DistanceTo(target) > 8d)
            {
                temporalStormOwnerFailureTarget = target.Clone();
                temporalStormOwnerPathFailureCount = 0;
                temporalStormLastOwnerNoPathUntilMs = 0L;
                temporalStormLastOwnerStartFailCount = 0;
            }

            bool failedAttempt = false;
            long now = sapi.World.ElapsedMilliseconds;
            if (noPathTarget != null && noPathTarget.DistanceTo(target) <= 3.5d
                && noPathUntilMs > now && noPathUntilMs != temporalStormLastOwnerNoPathUntilMs)
            {
                temporalStormLastOwnerNoPathUntilMs = noPathUntilMs;
                failedAttempt = true;
            }
            if (navStartFailedTarget != null && navStartFailedTarget.DistanceTo(target) <= 3.5d
                && navStartFailCount > temporalStormLastOwnerStartFailCount)
            {
                temporalStormLastOwnerStartFailCount = navStartFailCount;
                failedAttempt = true;
            }

            if (failedAttempt)
            {
                temporalStormOwnerPathFailureCount++;
                LogCd("storm-owner-route-failure", 5f,
                    "la ruta hacia el dueño no quedó confirmada (" + temporalStormOwnerPathFailureCount
                    + "/" + TemporalStormOwnerMaxPathFailures + "); reintentaré sin abandonar su radio de búsqueda");
            }
            else if (navigating && navTarget != null && navTarget.DistanceTo(target) <= 2.5d && !stuck)
            {
                temporalStormOwnerPathFailureCount = 0;
            }
        }

        bool IsTemporalStormPathUnavailable(Vec3d target)
        {
            if (target == null || sapi?.World == null) return false;
            long now = sapi.World.ElapsedMilliseconds;
            // Un destino solo se considera fallido si actualmente no hay una ruta
            // activa hacia él. El cooldown de un intento anterior no puede cancelar
            // una ruta que ya se confirmó o que está avanzando.
            if (navigating && !stuck) return false;
            bool sameNavigationTarget = navTarget != null && navTarget.DistanceTo(target) <= 3.5d;
            return (sameNavigationTarget && stuck)
                || (sameNavigationTarget && noPathTarget != null
                    && noPathTarget.DistanceTo(target) <= 3.5d && noPathUntilMs > now)
                || (sameNavigationTarget && navStartFailedTarget != null
                    && navStartFailedTarget.DistanceTo(target) <= 3.5d && navStartRetryTimer > 0f);
        }

        void SuspendStormCombatForTravel(string reason)
        {
            bool hadCombat = fighting || bowDrawing || stoneCharging || temporalStormCombatActive
                || combatDiagnosticTargetEntityId != 0L || combatPositionSearch != null;
            if (!hadCombat) return;

            if (combatDiagnosticTargetEntityId != 0L)
                TraceCombatTargetLost(reason);
            fighting = false;
            combatTargetValidationPending = false;
            CancelBowDraw();
            CancelStoneCharge();
            bowFiringStand = null;
            bowFiringTargetEntityId = 0L;
            SetHeld(null);
            // StopNav también cancela búsquedas incrementales de posiciones Bow/melee
            // aunque el traverser ya no figure como navegando.
            StopNav();
            temporalStormCombatActive = false;
            if (coordinatedTaskOwner == AutonomyIntent.Combat)
                TaskCoordinatorComplete(AutonomyIntent.Combat, "StormSafety prioriza el regreso a la posición segura");
            LogCd("storm-combat-suspended-for-travel", 5f,
                "suspendo la persecución de combate para continuar la ruta de reunión/refugio; reanudaré la defensa al llegar");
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
                Log("emergencia por hambre finalizada durante la protección temporal; puedo mantener el ancla segura asignada");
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
