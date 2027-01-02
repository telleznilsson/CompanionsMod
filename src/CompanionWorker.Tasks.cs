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
        // Coordinador único de tareas. Las tareas especializadas siguen ejecutándose
        // en sus módulos actuales; este componente decide quién obtiene el turno,
        // conserva tareas suspendidas y deja una traza explicable de cada decisión.
        enum CoordinatedTaskState : byte
        {
            None,
            Active,
            Suspended,
            Blocked
        }

        AutonomyIntent coordinatedTaskOwner = AutonomyIntent.None;
        CoordinatedTaskState coordinatedTaskState = CoordinatedTaskState.None;
        readonly List<AutonomyIntent> coordinatedSuspendedTasks = new List<AutonomyIntent>();
        readonly List<string> coordinatedTaskHistory = new List<string>();
        float coordinatedTaskDiagnosticTimer;
        float coordinatedTaskErrorCooldown;
        int coordinatedTaskSuppressedExceptions;
        long coordinatedTaskOwnerSinceMs;
        string coordinatedTaskLastReason = "inicio";
        string coordinatedTaskLastBlockReason = "-";
        int coordinatedTaskDecisionSequence;
        // A task that throws is suspended without deleting its valid target/progress.
        // The retry window grows only for that intent; emergencies are never quarantined.
        readonly Dictionary<AutonomyIntent, long> coordinatedTaskRetryAfterMs =
            new Dictionary<AutonomyIntent, long>();
        readonly Dictionary<AutonomyIntent, int> coordinatedTaskFailureCounts =
            new Dictionary<AutonomyIntent, int>();
        readonly Dictionary<AutonomyIntent, long> coordinatedTaskLastFailureAtMs =
            new Dictionary<AutonomyIntent, long>();
        const long TaskExceptionEscalationWindowMs = 60000L;
        float taskErrorNoticeCooldown;
        bool skinSuspendedForStorage;
        bool deliveringToOwner;
        // Permanencia de la respuesta a daño mientras queden hostiles en la zona local.
        // Son estados del motor actual Combat/Flee, no un segundo coordinador.
        bool damageResponseCombatActive;
        bool damageResponseFleeActive;

        string TaskCoordinatorProfileName()
        {
            if (comp == null) return "sin-compañero";
            if (!comp.IsHired) return "sin-contrato";
            if (comp.Role == CompanionRole.Guardian)
                return comp.GuardianMode == CompanionGuardianMode.Escort
                    ? "Guardian/Escort/" + comp.Order : "Guardian/Guard/" + comp.Order;
            if (comp.Role == CompanionRole.Harvester) return "Corte de hierba/" + comp.Order;
            if (comp.Role == CompanionRole.Lumberjack) return "Lumberjack/" + comp.Order;
            return comp.Role + "/" + comp.Order;
        }

        string TaskCoordinatorProfileTasks()
        {
            if (comp == null || !comp.IsHired) return "sin-tareas-profesionales";
            string shared = "seguridad/supervivencia coordinada; curación puntual; mantenimiento fisiológico continuo; descanso nocturno si la armadura es insuficiente o la salud baja (hasta amanecer);";
            if (comp.Order == CompanionOrder.Pause) return shared + " pausa";
            if (IsEscortCombatProfile()) return shared + " escolta, defensa, desollado cercano";
            if (IsFollowOwnerProfile()) return "seguimiento cercano (separación mínima 2 bloques); defensa reactiva del dueño y propia; curación; sin trabajos, desollado, rescate, huida general ni patrulla";
            if (comp.Role == CompanionRole.Guardian)
            {
                if (comp.Order == CompanionOrder.Work)
                    return shared + " combate, desollado, depósito, retorno, patrulla, visita, exploración";
            }
            if (CompanionRoleRules.SupportsCloseWorkDefense(comp.Role)
                && comp.Order == CompanionOrder.Work)
            {
                string workTasks = comp.Role == CompanionRole.Harvester
                    ? " corte de hierba, desollado, depósito (incluye entrega al propietario)"
                    : " tala, desollado, depósito";
                return shared + workTasks
                    + (comp.RecollectionCloseDefense ? ", defensa cercana" : string.Empty);
            }
            return shared + comp.Order;
        }

        void TaskCoordinatorResetForSession(string reason)
        {
            // Todo reinicio de sesión (orden/rol, KO, montura o ciclo de vida) debe
            // cerrar primero la interacción física del cofre. Centralizarlo aquí evita
            // que un llamador limpie depPhase antes de que CloseLid pueda observarla;
            // el botín y la marca persistente de overflow nunca se eliminan.
            TaskCoordinatorCancelDepositTransientState(
                "reinicio del coordinador: " + (reason ?? "nueva sesión"));
            if (coordinatedTaskOwner != AutonomyIntent.None || coordinatedSuspendedTasks.Count > 0)
                TaskCoordinatorTrace("RESET-SESSION; motivo=" + (reason ?? "nueva sesión")
                    + "; propietario=" + AutonomyIntentName(coordinatedTaskOwner)
                    + "; suspendidas=" + string.Join(",", coordinatedSuspendedTasks.ConvertAll(AutonomyIntentName).ToArray()));
            coordinatedTaskOwner = AutonomyIntent.None;
            coordinatedTaskState = CoordinatedTaskState.None;
            coordinatedSuspendedTasks.Clear();
            coordinatedTaskOwnerSinceMs = 0L;
            coordinatedTaskRetryAfterMs.Clear();
            coordinatedTaskFailureCounts.Clear();
            coordinatedTaskLastFailureAtMs.Clear();
            coordinatedTaskLastReason = reason ?? "nueva sesión";
            coordinatedTaskLastBlockReason = "-";
            // Un cambio de orden/rol, KO o reinicio completo no puede heredar un
            // objetivo pospuesto ni resultados A* de la sesión anterior.
            string combatResetReason = "reinicio de sesión: " + (reason ?? "nueva sesión");
            TraceCombatTargetLost(combatResetReason);
            ClearDeferredCombatTarget(combatResetReason);
            combatTargetValidationPending = false;
            combatPositionSearch = null;
            combatPathScanCd = 0f;
            combatPathCache.Clear();
            combatNavigationGuardContextKnown = false;
            combatNavigationGuardCenter = null;
            combatNavigationLocalContextKnown = false;
            combatNavigationLocalCenter = null;
            combatNavigationLocalRadius = 0d;
            guardThreatRetreatUnavailableEntityId = 0L;
            guardThreatRetreatUnavailableUntilMs = 0L;
            guardThreatRetreating = false;
            guardThreatEntityId = 0L;
            skinSuspendedForStorage = false;
            skinAccessNeedsRevalidation = false;
            skinResumeAccessRetryTimer = 0f;
            skinResumeAccessFailures = 0;
            skinEmptyScanFailures = 0;
            damageResponseCombatActive = false;
            damageResponseFleeActive = false;
            CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalDamageResponse,
                DecisionLearningOutcome.Interrupted);
            guardCombatThreatPresent = false;
            cachedEscortThreatCount = 0;
            cachedEscortHasSuperiorThreat = false;
            cachedEscortHostilePresence = false;
            escortThreatCountCooldown = 0f;
            depositing = false;
            deliveringToOwner = false;
            ownerDeliveryRetryTimer = 0f;
            ownerDeliveryRouteWait = 0f;
        }

        void TaskCoordinatorCancelDepositTransientState(string reason)
        {
            if (depPhase != DepPhase.Approach || lidPos != null || lidInv != null)
                AbortDeposit();
            depositing = false;
            deliveringToOwner = false;
            deliverTimer = 0f;
            ownerDeliveryRetryTimer = 0f;
            ownerDeliveryRouteWait = 0f;
            depPhase = DepPhase.Approach;
            depTimer = 0f;
            depositFor = null;
            depositStand = null;
            depositApproachPath = null;
            depositApproachOrigin = null;
            depSkipped.Clear();
            TaskCoordinatorTrace("CANCEL sesión transitoria Deposit; motivo="
                + (reason ?? "perfil no habilitado") + "; se conserva la carga/overflow pendiente");
        }

        /// <summary>
        /// Autoriza el autoembarque del propietario solo cuando no hay una emergencia
        /// que deba conservar el control del trabajador. EntityBehaviorCompanion llama
        /// esto antes de TryMount, ya que el modo pasajero reinicia la sesión del
        /// coordinador y suspende por completo Tick().
        ///
        /// Política: WaterEscape, HealthRetreat, StormSafety, navegación de rescate,
        /// combate/huida, rescate y recuperación crítica de hambre tienen prioridad.
        /// El autoembarque se reintenta después de que la emergencia finalice; nunca
        /// se borra una tarea prioritaria como efecto colateral de subir a una montura.
        /// FollowOwner y EscortOwner sí pueden ceder voluntariamente al pasajero.
        /// </summary>
        public bool CanAutoBoardOwnerMount(out string blockReason)
        {
            blockReason = null;

            if (comp?.IsHired != true)
            {
                blockReason = "sin contrato activo";
                return false;
            }
            if (entity == null || !entity.Alive || knockoutPaused)
            {
                blockReason = "entidad inactiva o en recuperación KO";
                return false;
            }

            // StormSafety mantiene el protocolo completo, incluidos fallback y defensa.
            // No se convierte una orden de montura en un bypass externo del coordinador.
            if (temporalStormSafetyActive || coordinatedTaskOwner == AutonomyIntent.StormSafety)
            {
                blockReason = "StormSafety conserva el control hasta que finalice la tormenta";
                return false;
            }

            // Si ya está nadando, no abandonar el A* de salida para intentar subir a un
            // vehículo que puede alejarse. Cuando llegue a una superficie segura, el
            // reintento automático volverá a buscar asiento en la montura del propietario.
            if (entity.Swimming || waterEscapeActive
                || coordinatedTaskOwner == AutonomyIntent.WaterEscape)
            {
                blockReason = "WaterEscape debe alcanzar primero una superficie segura";
                return false;
            }

            // Comprobar tanto el propietario registrado como los estados vivos evita
            // que un Tick de autoembarque, ejecutado antes de worker.Tick(), pase por
            // delante de una emergencia que aún no ha sido liberada por BeginTick.
            if (coordinatedTaskOwner != AutonomyIntent.None
                && IsTaskEmergency(coordinatedTaskOwner))
            {
                blockReason = AutonomyIntentName(coordinatedTaskOwner) + " conserva la prioridad";
                return false;
            }

            EntityBehaviorHealth ownHealth = entity.GetBehavior<EntityBehaviorHealth>();
            if (ownHealth != null && ownHealth.MaxHealth > 0f
                && ownHealth.Health / ownHealth.MaxHealth <= HealthRetreatStart)
            {
                blockReason = "salud por debajo del umbral de retirada médica";
                return false;
            }

            if (retreating || healthAwaitingMedicine
                || coordinatedTaskOwner == AutonomyIntent.HealthRetreat)
            {
                blockReason = "retirada médica o aplicación de medicina en curso";
                return false;
            }
            if (preservationTrapped || coordinatedTaskOwner == AutonomyIntent.NavigationRecovery)
            {
                blockReason = "recuperación ambiental/navegación en curso";
                return false;
            }
            if (fighting || bowDrawing || stoneCharging || damageResponseCombatActive
                || fleeing || damageResponseFleeActive || guardThreatRetreating)
            {
                blockReason = "respuesta defensiva o evasiva en curso";
                return false;
            }
            if (rescueTargetEntityId != 0L || coordinatedTaskOwner == AutonomyIntent.Rescue)
            {
                blockReason = "reserva de rescate activa";
                return false;
            }
            if (hungerBlocked || coordinatedTaskOwner == AutonomyIntent.HungerRecovery)
            {
                blockReason = "recuperación crítica de hambre en curso";
                return false;
            }

            return true;
        }

        bool TaskCoordinatorRequireOwner(AutonomyIntent task, string source)
        {
            if (comp == null || !comp.IsHired) return true;
            if (coordinatedTaskOwner == task) return true;
            if (TaskCoordinatorTryClaim(task, "protección de entrada: " + (source ?? "método de trabajo")))
            {
                TaskCoordinatorTrace("GUARD-AUTOCLAIM " + AutonomyIntentName(task) + "; entrada=" + (source ?? "desconocida"));
                return true;
            }
            LogCd("task-entry-deny-" + task + "-" + source, 10f,
                "TASK-DIAG ENTRY-BLOCK " + AutonomyIntentName(task) + "; método=" + source
                + "; propietario=" + AutonomyIntentName(coordinatedTaskOwner));
            return false;
        }

        bool IsTaskEmergency(AutonomyIntent task)
        {
            return task == AutonomyIntent.Dead
                || task == AutonomyIntent.WaterEscape
                || task == AutonomyIntent.HealthRetreat
                || task == AutonomyIntent.NavigationRecovery
                || task == AutonomyIntent.StormSafety
                || task == AutonomyIntent.Rescue
                || task == AutonomyIntent.Combat
                || task == AutonomyIntent.Flee
                || task == AutonomyIntent.HungerRecovery;
        }

        bool IsTaskCommandOverride(AutonomyIntent task)
        {
            return task == AutonomyIntent.ManualPause
                || task == AutonomyIntent.FollowOwner
                || task == AutonomyIntent.EscortOwner;
        }

        bool IsTaskResumable(AutonomyIntent task)
        {
            switch (task)
            {
                case AutonomyIntent.CorpseSalvage:
                case AutonomyIntent.Deposit:
                case AutonomyIntent.HealthRetreat:
                case AutonomyIntent.NavigationRecovery:
                case AutonomyIntent.StormSafety:
                case AutonomyIntent.HungerRecovery:
                case AutonomyIntent.FollowOwner:
                case AutonomyIntent.GuardReturn:
                case AutonomyIntent.GuardVisit:
                case AutonomyIntent.GuardPatrol:
                case AutonomyIntent.LumberjackWork:
                case AutonomyIntent.HarvesterWork:
                    return true;
                default:
                    return false;
            }
        }

        bool TaskCoordinatorIsExceptionQuarantined(AutonomyIntent task, long nowMs)
        {
            if (!coordinatedTaskRetryAfterMs.TryGetValue(task, out long retryAtMs)) return false;
            if (retryAtMs > nowMs) return true;

            coordinatedTaskRetryAfterMs.Remove(task);
            return false;
        }

        bool TaskCoordinatorCanQuarantineException(AutonomyIntent task)
        {
            // These are ordinary/resumable work intents. Never quarantine survival,
            // combat, navigation recovery, explicit owner orders, or rescue ownership.
            return task == AutonomyIntent.CorpseSalvage
                || task == AutonomyIntent.Deposit
                || task == AutonomyIntent.GuardReturn
                || task == AutonomyIntent.GuardVisit
                || task == AutonomyIntent.GuardPatrol
                || task == AutonomyIntent.LumberjackWork
                || task == AutonomyIntent.HarvesterWork;
        }

        void TaskCoordinatorQuarantineFailedTask(AutonomyIntent task, string source)
        {
            if (!TaskCoordinatorCanQuarantineException(task)) return;

            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (coordinatedTaskLastFailureAtMs.TryGetValue(task, out long lastFailureAtMs)
                && (nowMs < lastFailureAtMs || nowMs - lastFailureAtMs > TaskExceptionEscalationWindowMs))
            {
                coordinatedTaskFailureCounts.Remove(task);
            }
            coordinatedTaskFailureCounts.TryGetValue(task, out int previousFailures);
            int failures = Math.Min(8, previousFailures + 1);
            coordinatedTaskLastFailureAtMs[task] = nowMs;
            coordinatedTaskFailureCounts[task] = failures;
            int exponent = Math.Min(4, failures - 1);
            long retryDelayMs = Math.Min(30000L, 2000L << exponent);
            coordinatedTaskRetryAfterMs[task] = nowMs + retryDelayMs;

            if (IsTaskResumable(task)) TaskCoordinatorPushSuspended(task);

            // Deposit may have opened a lid or started a transfer before the exception.
            // Close/abort only its physical transaction; retain loot and overflow markers.
            if (task == AutonomyIntent.Deposit)
            {
                try
                {
                    TaskCoordinatorCancelDepositTransientState(
                        "excepción en " + (source ?? "tarea") + "; reintento aplazado");
                }
                catch (Exception cleanupException)
                {
                    Log("TASK-DIAG DEPOSIT-CLEANUP-FAIL: " + cleanupException);
                }
            }
            else if (task == AutonomyIntent.CorpseSalvage && job == Job.Skin)
            {
                // Do not discard the corpse or skin progress. On resume, revalidate access.
                skinPriorityTaskResumed = false;
                skinAccessNeedsRevalidation = IsGuardWorkProfile();
            }

            if (coordinatedTaskOwner == task)
            {
                coordinatedTaskOwner = AutonomyIntent.None;
                coordinatedTaskState = CoordinatedTaskState.None;
                coordinatedTaskOwnerSinceMs = 0L;
            }

            coordinatedTaskLastBlockReason = "excepción en " + AutonomyIntentName(task)
                + "; reintento en " + (retryDelayMs / 1000L) + " s";
            TaskCoordinatorTrace("FAULT-SKIP " + AutonomyIntentName(task)
                + "; origen=" + (source ?? "desconocido")
                + "; fallosConsecutivos=" + failures
                + "; reintentoMs=" + retryDelayMs
                + "; objetivo/progreso conservados; se evaluarán otras tareas");
        }

        bool IsTaskEnabledForProfile(AutonomyIntent task)
        {
            if (comp == null) return false;
            CompanionRole role = comp.Role;
            CompanionOrder order = comp.Order;
            bool guardMode = role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Guard;
            bool escortMode = role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Escort;

            switch (task)
            {
                case AutonomyIntent.CorpseSalvage:
                    // Follow normal no ejecuta tareas de recolección: solo seguimiento,
                    // defensa reactiva y supervivencia. Guardian/Escort conserva su
                    // excepción previa de desollado cercano.
                    return comp.IsHired && order != CompanionOrder.Pause
                        && !IsFollowOwnerProfile();
                case AutonomyIntent.Deposit:
                    return comp.IsHired && order == CompanionOrder.Work && !escortMode;
                case AutonomyIntent.LumberjackWork:
                    return role == CompanionRole.Lumberjack && order == CompanionOrder.Work;
                case AutonomyIntent.HarvesterWork:
                    return role == CompanionRole.Harvester && order == CompanionOrder.Work;
                case AutonomyIntent.GuardVisit:
                case AutonomyIntent.GuardPatrol:
                case AutonomyIntent.GuardReturn:
                    return guardMode && order == CompanionOrder.Work;
                case AutonomyIntent.EscortOwner:
                    return escortMode && order != CompanionOrder.Pause;
                case AutonomyIntent.Combat:
                    // Follow puede reclamar Combat exclusivamente como respuesta reactiva
                    // a daño real propio o del dueño. El escaneo proactivo sigue desactivado.
                    return IsFollowOwnerProfile()
                        || (role == CompanionRole.Guardian && (escortMode || order != CompanionOrder.Follow))
                        || (CompanionRoleRules.SupportsCloseWorkDefense(role)
                            && order == CompanionOrder.Work && comp.RecollectionCloseDefense);
                case AutonomyIntent.Flee:
                    return role != CompanionRole.Guardian && order != CompanionOrder.Follow;
                case AutonomyIntent.Rescue:
                    return comp.IsHired && !IsFollowOwnerProfile();
                case AutonomyIntent.Sleep:
                    return sleeping || ShouldPrioritizeNightSleep(order, escortMode);
                case AutonomyIntent.FollowOwner:
                    return IsFollowOwnerProfile();
                case AutonomyIntent.ManualPause:
                    return order == CompanionOrder.Pause;
                case AutonomyIntent.HungerRecovery:
                case AutonomyIntent.Eating:
                case AutonomyIntent.HealthRetreat:
                case AutonomyIntent.NavigationRecovery:
                case AutonomyIntent.MedicalCare:
                case AutonomyIntent.WaterEscape:
                case AutonomyIntent.StormSafety:
                case AutonomyIntent.Dead:
                    return comp.IsHired;
                default:
                    return comp.IsHired;
            }
        }

        bool IsCoordinatedTaskRuntimeValid(AutonomyIntent task)
        {
            switch (task)
            {
                case AutonomyIntent.CorpseSalvage:
                    // La pila solo reanuda un cadáver que sigue vivo como objetivo de
                    // cosecha y permitido por el perfil. El estado temporal puede estar
                    // más lejos por una huida/retirada, pero la autorización de suspensión
                    // o reanudación conserva el mismo cadáver hasta poder regresar.
                    return job == Job.Skin && skinTarget != null
                        && IsLootableCorpse(skinTarget)
                        && CanSkinInCurrentMode(skinTarget);
                case AutonomyIntent.Deposit:
                {
                    // Deposit solo puede conservar propiedad en los perfiles que la
                    // habilitan. Si se cambia a Follow/Pause/Escort, cualquier bandera
                    // logística antigua deja de mantener el turno aunque la marca de
                    // overflow persista para reanudarla al volver a Work.
                    bool depositProfileActive = comp?.IsHired == true
                        && comp.Order == CompanionOrder.Work
                        && !(comp.Role == CompanionRole.Guardian
                            && comp.GuardianMode == CompanionGuardianMode.Escort);
                    bool overflowStillHasLoot = HasStorageOverflowPending();
                    // Una transferencia ya iniciada conserva su turno hasta que su
                    // propia rutina cierre la tapa o termine la entrega, incluso si el
                    // jugador vacía manualmente la mochila a mitad de la interacción.
                    return depositProfileActive
                        && (depositing || deliveringToOwner || overflowStillHasLoot
                            || (plantWorkCompletionDepositPending
                                && comp.GearInventory != null && HasLoot()));
                }
                case AutonomyIntent.Dead:
                    return entity != null && !entity.Alive;
                case AutonomyIntent.Sleep:
                    return sleeping || bedTrip;
                case AutonomyIntent.GuardReturn:
                    // El retorno por anclas de exploración usa su propio estado; mantenerlo
                    // como propietario activo evita liberar/reclamar GuardReturn en cada Tick.
                    return guardReturning || guardReturnRetry > 0f
                        || (guardExploreActive && guardExploreReturning
                            && (guardWaypoint != null || guardExploreReturnRetry > 0f));
                case AutonomyIntent.GuardVisit:
                    return guardVisitActive;
                case AutonomyIntent.GuardPatrol:
                    return comp != null && comp.Role == CompanionRole.Guardian
                        && comp.GuardianMode == CompanionGuardianMode.Guard
                        && comp.Order == CompanionOrder.Work;
                case AutonomyIntent.LumberjackWork:
                    return comp != null && comp.Role == CompanionRole.Lumberjack
                        && comp.Order == CompanionOrder.Work;
                case AutonomyIntent.HarvesterWork:
                    return comp != null && comp.Role == CompanionRole.Harvester
                        && comp.Order == CompanionOrder.Work;
                case AutonomyIntent.HealthRetreat:
                    return retreating;
                case AutonomyIntent.NavigationRecovery:
                    return comp?.IsHired == true && preservationTrapped;
                case AutonomyIntent.Rescue:
                    return rescueTargetEntityId != 0L;
                case AutonomyIntent.StormSafety:
                    return temporalStormSafetyActive;
                case AutonomyIntent.WaterEscape:
                    // Mantener la propiedad durante la pequeña histéresis de salida:
                    // los flags vanilla pueden fluctuar un tick al tocar la orilla.
                    return waterEscapeActive;
                case AutonomyIntent.Combat:
                    // Combat solo permanece dueño mientras exista una acción de combate
                    // real, una respuesta a daño clasificada como combate o una retirada
                    // táctica activa del Guardia. La presencia bruta del radar es una señal
                    // aparte: no mantiene Combat ni sustituye las puertas locales de tareas.
                    // damageResponseFleeActive pertenece exclusivamente a Flee.
                    return fighting || bowDrawing || stoneCharging || damageResponseCombatActive
                        || (IsGuardWorkProfile() && guardThreatRetreating);
                case AutonomyIntent.Flee:
                    return fleeing || damageResponseFleeActive;
                case AutonomyIntent.Eating:
                    return eating && HasFood();
                case AutonomyIntent.HungerRecovery:
                    return hungerBlocked;
                case AutonomyIntent.ManualPause:
                    return comp != null && comp.Order == CompanionOrder.Pause;
                case AutonomyIntent.FollowOwner:
                    return IsFollowOwnerProfile();
                case AutonomyIntent.EscortOwner:
                    return comp != null && comp.Role == CompanionRole.Guardian
                        && comp.GuardianMode == CompanionGuardianMode.Escort
                        && comp.Order != CompanionOrder.Pause;
                default:
                    return false;
            }
        }

        void TaskCoordinatorBeginTick()
        {
            coordinatedTaskErrorCooldown = Math.Max(0f, coordinatedTaskErrorCooldown - dtNow);
            taskErrorNoticeCooldown = Math.Max(0f, taskErrorNoticeCooldown - dtNow);
            if (skinResumeAccessRetryTimer > 0f)
                skinResumeAccessRetryTimer = Math.Max(0f, skinResumeAccessRetryTimer - dtNow);
            // El cooldown de búsqueda se consume en el ciclo común, no dentro de
            // TrySkin(): el coordinador puede omitir TrySkin mientras el tiempo sea
            // positivo, y en ese caso un decremento interno nunca llegaría a ejecutarse.
            if (job != Job.Skin && skinScan > 0f)
                skinScan = Math.Max(0f, skinScan - dtNow);

            // Una orden/perfil puede cambiar mientras Deposit tiene una tapa abierta
            // o espera un cofre. No mantener esa propiedad fuera de Work: cerrar la
            // interacción, limpiar solo su estado transitorio y dejar intactos el botín
            // y la marca persistente para que el perfil Work la retome más tarde.
            if (coordinatedTaskOwner == AutonomyIntent.Deposit
                && !IsTaskEnabledForProfile(AutonomyIntent.Deposit))
            {
                TaskCoordinatorCancelDepositTransientState("el perfil/orden ya no habilita descarga");
            }

            if (comp == null || (!comp.IsHired && coordinatedTaskOwner == AutonomyIntent.None)) return;
            coordinatedTaskDiagnosticTimer -= dtNow;

            if (coordinatedTaskOwner != AutonomyIntent.None
                && !IsCoordinatedTaskRuntimeValid(coordinatedTaskOwner))
            {
                AutonomyIntent completed = coordinatedTaskOwner;
                coordinatedTaskOwner = AutonomyIntent.None;
                coordinatedTaskState = CoordinatedTaskState.None;
                TaskCoordinatorTrace("RELEASE " + AutonomyIntentName(completed) + "; el estado de ejecución ya no está activo");
                if (completed == AutonomyIntent.Combat || completed == AutonomyIntent.Flee)
                    CompleteDamageResponseLearningIfClear();
                TaskCoordinatorResumeSuspended();
            }
            else if (coordinatedTaskOwner == AutonomyIntent.None && coordinatedSuspendedTasks.Count > 0)
            {
                // A faulted task may still be cooling down. Resume another valid task
                // now; the failed one is reconsidered after its own retry deadline.
                TaskCoordinatorResumeSuspended();
            }

            if (coordinatedTaskDiagnosticTimer <= 0f)
            {
                coordinatedTaskDiagnosticTimer = 15f;
                TaskCoordinatorLogSnapshot("muestreo periódico");
            }
        }

        bool TaskCoordinatorCanInterrupt(AutonomyIntent current, AutonomyIntent requested, bool capacityRequired)
        {
            if (current == AutonomyIntent.None || current == requested) return true;

            // Un descanso ya iniciado es un compromiso hasta el amanecer. Solo las
            // emergencias ambientales absolutas y las órdenes explícitas pueden
            // desplazarlo; enemigos detectados, rescates, hambre o navegación no lo
            // despiertan. WaterEscape y StormSafety cancelan la persistencia antes
            // de reclamar su tarea.
            if (current == AutonomyIntent.Sleep && sleeping)
            {
                return requested == AutonomyIntent.Dead
                    || requested == AutonomyIntent.WaterEscape
                    || requested == AutonomyIntent.StormSafety
                    || IsTaskCommandOverride(requested);
            }

            // Las emergencias también respetan su jerarquía. Antes cualquier emergencia
            // podía expulsar a otra sin comparar prioridad, dejando que el orden de Tick
            // decidiera accidentalmente entre agua, retirada médica y combate.
            if (requested == AutonomyIntent.Dead) return true;
            if (current == AutonomyIntent.Dead) return false;
            if (current == AutonomyIntent.ManualPause && requested == AutonomyIntent.NavigationRecovery)
                return false;
            if (current == AutonomyIntent.NavigationRecovery && requested == AutonomyIntent.ManualPause)
                return true;

            // Durante una tormenta StormSafety conserva la propiedad de la sesión.
            // Combat usa el mismo motor de ataque como subacción y no puede preemptar
            // al padre; Flee/HealthRetreat tampoco pueden expulsar la protección.
            // Al entrar, StormSafety sí puede preemptar un Combat/Flee/retirada previos.
            if (temporalStormSafetyActive && !temporalStormFallbackDefenseActive)
            {
                // Durante la reunión y la defensa junto al dueño/refugio, StormSafety
                // conserva el turno: ningún mob puede desviar al compañero ni activar
                // huida/retirada médica como tarea independiente.
                if (requested == AutonomyIntent.Flee || requested == AutonomyIntent.HealthRetreat)
                    return false;
                if (requested == AutonomyIntent.StormSafety
                    && (current == AutonomyIntent.Flee || current == AutonomyIntent.HealthRetreat
                        || current == AutonomyIntent.Combat))
                    return true;
                if (requested == AutonomyIntent.Combat && current == AutonomyIntent.StormSafety)
                    return false;
            }
            if (temporalStormSafetyActive && temporalStormFallbackDefenseActive
                && current == AutonomyIntent.StormSafety
                && (requested == AutonomyIntent.Flee || requested == AutonomyIntent.Combat))
            {
                // Sin jugador/hogar/cama alcanzables, permitir defensa normal. La
                // prioridad médica (10) ya puede preemptar StormSafety (18) por la
                // jerarquía ordinaria, sin una excepción adicional.
                return true;
            }

            // Un depósito abierto debe cerrar la tapa antes de ceder ante una emergencia.
            if (current == AutonomyIntent.Deposit && IsTaskEmergency(requested))
            {
                if (depPhase != DepPhase.Approach) AbortDeposit();
                return true;
            }

            // Excepción conservada del adaptador del Guardia: una amenaza alcanzable
            // puede devolver el control al combate de la zona protegida.
            if (IsTaskEmergency(requested))
                return GetAutonomyPriority(requested) < GetAutonomyPriority(current);
            if (IsTaskEmergency(current)) return false;

            // FollowOwner solo cede ante emergencias reales y órdenes explícitas; nunca
            // ante desollado, depósito, rescate o trabajos profesionales. Guardian/Escort
            // mantiene su excepción independiente para desollado cercano.
            // Guardia puede convertir patrulla en visita cuando encontró destino accesible.
            if (current == AutonomyIntent.GuardPatrol && requested == AutonomyIntent.GuardVisit)
                return true;

            // Solo Guardian/Escort conserva la excepción histórica de atender un cadáver
            // cercano antes de retomar la protección del propietario. Follow normal no
            // puede iniciar ni reanudar desollado.
            if (current == AutonomyIntent.EscortOwner
                && requested == AutonomyIntent.CorpseSalvage) return true;

            // Un depósito seleccionado conserva continuidad frente a tareas de
            // producción/desollado para impedir el bucle Desollar ↔ Depositar.
            // No obstante, una prioridad superior ya existente en Tick (supervivencia,
            // sueño, retorno al puesto u orden explícita) sí puede interrumpirlo.
            // CorpseSalvage es la excepción deliberada: debe esperar a que termine
            // el depósito o a que exista capacidad para reanudarlo.
            if (current == AutonomyIntent.Deposit)
            {
                if (requested == AutonomyIntent.CorpseSalvage) return false;
                bool explicitOverride = IsTaskCommandOverride(requested);
                // No se interrumpe una transferencia con la tapa abierta. Solo una
                // emergencia o una orden explícita puede detenerla; antes de ceder,
                // se cierra limpiamente el contenedor y se conserva el depósito.
                if (depPhase != DepPhase.Approach && !explicitOverride) return false;
                if (depPhase != DepPhase.Approach && explicitOverride) AbortDeposit();
                return explicitOverride || GetAutonomyPriority(requested) < GetAutonomyPriority(current);
            }

            // El desollado conserva prioridad sobre un depósito opcional. El depósito
            // solo puede suspenderlo cuando falta espacio para completar la cosecha.
            if (current == AutonomyIntent.CorpseSalvage
                && requested == AutonomyIntent.Deposit)
                return capacityRequired && (skinSuspendedForStorage || HasStorageOverflowPending());

            int currentPriority = GetAutonomyPriority(current);
            int requestedPriority = GetAutonomyPriority(requested);
            return requestedPriority < currentPriority;
        }

        bool TaskCoordinatorTryClaim(AutonomyIntent requested, string reason, bool force = false, bool capacityRequired = false)
        {
            if (requested == AutonomyIntent.None) return false;

            long requestNowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (!IsTaskEmergency(requested)
                && TaskCoordinatorIsExceptionQuarantined(requested, requestNowMs))
            {
                long retryAtMs = coordinatedTaskRetryAfterMs[requested];
                coordinatedTaskLastBlockReason = "reintento en espera por excepción anterior";
                LogCd("task-exception-quarantine-" + requested, 8f,
                    "task-coordinator: SKIP temporal " + AutonomyIntentName(requested)
                    + "; reintento en " + Math.Max(0L, retryAtMs - requestNowMs) + " ms");
                return false;
            }

            // Las tareas de emergencia normalmente pueden saltarse el filtro de perfil.
            // Follow es una excepción deliberada: no se desvía para rescatar terceros ni
            // huye de forma general. La excepción de Flee queda reservada al último
            // fallback de StormSafety, que sí debe recuperar el combate/huida normales.
            if (IsFollowOwnerProfile()
                && (requested == AutonomyIntent.Rescue
                    || (requested == AutonomyIntent.Flee
                        && !(temporalStormSafetyActive && temporalStormFallbackDefenseActive))))
            {
                coordinatedTaskLastBlockReason = "Follow no habilita rescate ni huida general";
                LogCd("task-follow-deny-" + requested, 10f,
                    "task-coordinator: DENY " + AutonomyIntentName(requested)
                    + "; Follow solo permite seguimiento, defensa reactiva y supervivencia médica/ambiental");
                return false;
            }

            if (!IsTaskEnabledForProfile(requested) && !IsTaskEmergency(requested))
            {
                coordinatedTaskLastBlockReason = "tarea no habilitada para rol/orden";
                LogCd("task-profile-deny-" + requested, 20f,
                    "task-coordinator: DENY " + AutonomyIntentName(requested) + "; perfil "
                    + comp?.Role + "/" + comp?.Order + " no la habilita");
                return false;
            }

            if (coordinatedTaskOwner == requested)
            {
                coordinatedTaskState = CoordinatedTaskState.Active;
                coordinatedTaskLastReason = reason ?? "continuidad";
                if (requested == AutonomyIntent.CorpseSalvage && job == Job.Skin
                    && (skinAccessNeedsRevalidation || skinSuspendedByPriority || skinSuspendedForStorage))
                    skinPriorityTaskResumed = true;
                return true;
            }

            LogCd("task-request-" + requested + "-from-" + coordinatedTaskOwner, 8f,
                "task-coordinator: REQUEST " + AutonomyIntentName(requested)
                + "; actual=" + AutonomyIntentName(coordinatedTaskOwner)
                + "; motivo=" + (reason ?? "sin motivo"));

            if (coordinatedTaskOwner != AutonomyIntent.None)
            {
                AutonomyIntent current = coordinatedTaskOwner;
                if (!IsCoordinatedTaskRuntimeValid(current))
                {
                    coordinatedTaskOwner = AutonomyIntent.None;
                    coordinatedTaskState = CoordinatedTaskState.None;
                    TaskCoordinatorTrace("RELEASE " + AutonomyIntentName(current) + "; propietario anterior caducado");
                    TaskCoordinatorResumeSuspended();
                    current = coordinatedTaskOwner;
                }

                // Si la limpieza del propietario caducado reanudó precisamente la
                // tarea solicitada, conservarla sin volver a insertarla en la pila.
                if (current == requested)
                {
                    coordinatedTaskState = CoordinatedTaskState.Active;
                    coordinatedTaskLastReason = reason ?? "continuidad tras reanudación";
                    if (requested == AutonomyIntent.CorpseSalvage && job == Job.Skin
                        && (skinAccessNeedsRevalidation || skinSuspendedByPriority || skinSuspendedForStorage))
                        skinPriorityTaskResumed = true;
                    return true;
                }

                if (current != AutonomyIntent.None && !force
                    && !TaskCoordinatorCanInterrupt(current, requested, capacityRequired))
                {
                    // La tarea propietaria sigue activa; lo bloqueado es la solicitud
                    // nueva, no el trabajo que ya está ejecutándose.
                    coordinatedTaskState = CoordinatedTaskState.Active;
                    coordinatedTaskLastBlockReason = AutonomyIntentName(current)
                        + " conserva el control frente a " + AutonomyIntentName(requested);
                    LogCd("task-owner-deny-" + current + "-" + requested, 10f,
                        "task-coordinator: DENY " + AutonomyIntentName(requested) + "; " + coordinatedTaskLastBlockReason);
                    return false;
                }

                if (current != AutonomyIntent.None)
                {
                    if (current == AutonomyIntent.Deposit && IsTaskCommandOverride(requested))
                    {
                        // Seguir/Pausa/Escolta interrumpe la descarga sin dejar un
                        // deliveringToOwner/depositing antiguo ni la tapa abierta.
                        // El marcador persistente permite retomarla en Work.
                        TaskCoordinatorCancelDepositTransientState(
                            "la orden explícita " + AutonomyIntentName(requested) + " interrumpió el depósito");
                    }
                    if (current == AutonomyIntent.CorpseSalvage && job == Job.Skin)
                    {
                        skinAccessNeedsRevalidation = IsGuardWorkProfile();
                        skinPriorityTaskResumed = false;
                        skinSuspendedByPriority = true;
                        if (IsGuardWorkProfile()) guardSkinExcursion = true;
                    }
                    bool discardHealthRetreatForStorm = temporalStormSafetyActive
                        && requested == AutonomyIntent.StormSafety
                        && current == AutonomyIntent.HealthRetreat;
                    if (IsTaskResumable(current) && !discardHealthRetreatForStorm)
                        TaskCoordinatorPushSuspended(current);
                    else if (discardHealthRetreatForStorm)
                        coordinatedSuspendedTasks.Remove(AutonomyIntent.HealthRetreat);
                    TaskCoordinatorTrace("PREEMPT " + AutonomyIntentName(current) + " → "
                        + AutonomyIntentName(requested) + "; motivo=" + (reason ?? "prioridad superior"));
                }
            }

            coordinatedTaskOwner = requested;
            coordinatedTaskState = CoordinatedTaskState.Active;
            coordinatedTaskOwnerSinceMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            coordinatedTaskLastReason = reason ?? "solicitud";
            coordinatedTaskLastBlockReason = "-";
            if (requested == AutonomyIntent.CorpseSalvage && job == Job.Skin
                && (skinAccessNeedsRevalidation || skinSuspendedByPriority || skinSuspendedForStorage))
                skinPriorityTaskResumed = true;
            TaskCoordinatorTrace("GRANT " + AutonomyIntentName(requested)
                + "; prioridad=" + GetAutonomyPriority(requested)
                + "; motivo=" + coordinatedTaskLastReason
                + "; rol=" + comp?.Role + "; orden=" + comp?.Order);
            return true;
        }

        bool TaskCoordinatorTransferCombatToFlee(string reason)
        {
            if (coordinatedTaskOwner != AutonomyIntent.Combat) return false;
            coordinatedTaskOwner = AutonomyIntent.Flee;
            coordinatedTaskState = CoordinatedTaskState.Active;
            coordinatedTaskOwnerSinceMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            coordinatedTaskLastReason = reason ?? "respuesta defensiva: retirada";
            coordinatedTaskLastBlockReason = "-";
            TaskCoordinatorTrace("TRANSFER Combat → Flee; " + coordinatedTaskLastReason
                + "; se conserva la pila de tareas suspendidas");
            return true;
        }

        bool TaskCoordinatorTransferFleeToCombat(string reason)
        {
            if (coordinatedTaskOwner != AutonomyIntent.Flee) return false;
            coordinatedTaskOwner = AutonomyIntent.Combat;
            coordinatedTaskState = CoordinatedTaskState.Active;
            coordinatedTaskOwnerSinceMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            coordinatedTaskLastReason = reason ?? "respuesta defensiva: combatir sin ruta de retirada";
            coordinatedTaskLastBlockReason = "-";
            TaskCoordinatorTrace("TRANSFER Flee → Combat; " + coordinatedTaskLastReason
                + "; se conserva la pila de tareas suspendidas");
            return true;
        }

        void TaskCoordinatorPushSuspended(AutonomyIntent task)
        {
            if (task == AutonomyIntent.None || !IsTaskResumable(task)) return;
            if (!coordinatedSuspendedTasks.Contains(task)) coordinatedSuspendedTasks.Add(task);
            TaskCoordinatorTrace("SUSPEND " + AutonomyIntentName(task) + "; estado de trabajo conservado");
        }

        void TaskCoordinatorSuspendCurrent(string reason)
        {
            if (coordinatedTaskOwner != AutonomyIntent.CorpseSalvage) return;
            if (job == Job.Skin) skinAccessNeedsRevalidation = IsGuardWorkProfile();
            TaskCoordinatorPushSuspended(coordinatedTaskOwner);
            coordinatedTaskOwner = AutonomyIntent.None;
            coordinatedTaskState = CoordinatedTaskState.Suspended;
            coordinatedTaskLastReason = reason ?? "suspendida por logística";
            TaskCoordinatorTrace("SUSPEND desollado; motivo=" + coordinatedTaskLastReason
                + "; cadáver=" + (skinTarget?.EntityId.ToString() ?? "-")
                + "; progreso=" + skinElapsed.ToString("0.0") + "/" + skinDuration.ToString("0.0") + " s");
        }

        void TaskCoordinatorResumeSuspended()
        {
            for (int i = coordinatedSuspendedTasks.Count - 1; i >= 0; i--)
            {
                AutonomyIntent candidate = coordinatedSuspendedTasks[i];
                if (TaskCoordinatorIsExceptionQuarantined(candidate,
                    sapi?.World?.ElapsedMilliseconds ?? 0L)) continue;
                if (!IsTaskEnabledForProfile(candidate) || !IsCoordinatedTaskRuntimeValid(candidate))
                {
                    coordinatedSuspendedTasks.RemoveAt(i);
                    TaskCoordinatorTrace("DROP-SUSPENDED " + AutonomyIntentName(candidate)
                        + "; el objetivo ya no es válido para el perfil actual");
                    continue;
                }

                coordinatedSuspendedTasks.RemoveAt(i);
                coordinatedTaskOwner = candidate;
                coordinatedTaskState = CoordinatedTaskState.Active;
                if (candidate == AutonomyIntent.CorpseSalvage
                    && job == Job.Skin && skinTarget != null && IsLootableCorpse(skinTarget))
                {
                    skinPriorityTaskResumed = true;
                    skinAccessNeedsRevalidation = IsGuardWorkProfile();
                }
                coordinatedTaskOwnerSinceMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
                coordinatedTaskLastReason = "reanudar tarea suspendida";
                TaskCoordinatorTrace("RESUME " + AutonomyIntentName(candidate)
                    + "; se conserva objetivo/estado original");
                return;
            }
        }

        void TaskCoordinatorObserveIntent(AutonomyIntent intent)
        {
            if (intent == AutonomyIntent.None || comp == null || !comp.IsHired) return;
            // Estos registros son informativos, no tareas que deban poseer movimiento.
            if (intent == AutonomyIntent.NoTaskAI || intent == AutonomyIntent.Greeting
                || intent == AutonomyIntent.UnhiredRoam || intent == AutonomyIntent.Idle) return;
            if (coordinatedTaskOwner == intent)
            {
                coordinatedTaskState = CoordinatedTaskState.Active;
                return;
            }

            // Importante: observar no concede propiedad. Si una rama llegó aquí sin
            // haber reclamado antes, queda diagnosticada como bypass y el propietario
            // legítimo no se sustituye después de que la acción ya ocurrió.
            LogCd("task-bypass-" + coordinatedTaskOwner + "-" + intent, 10f,
                "task-coordinator: BYPASS-CHECK " + AutonomyIntentName(intent)
                + " se ejecutó/registró sin concesión previa; propietario="
                + AutonomyIntentName(coordinatedTaskOwner) + "; revisar punto de entrada");
        }

        bool TaskCoordinatorCanAttemptSkin()
        {
            if (HasStorageOverflowPending())
            {
                LogCd("skin-blocked-by-storage-overflow", 15f,
                    "pospongo cualquier nuevo desollado mientras haya botín desbordado pendiente de descarga");
                return false;
            }
            if (job == Job.Skin && skinAccessNeedsRevalidation && skinResumeAccessRetryTimer > 0f)
                return false;
            if (coordinatedTaskOwner == AutonomyIntent.Deposit && depositing
                && depPhase != DepPhase.Approach) return false;
            if (IsTaskEmergency(coordinatedTaskOwner)
                && IsCoordinatedTaskRuntimeValid(coordinatedTaskOwner)) return false;
            // La presencia bruta del radar no equivale a un combate ejecutable.
            // guardCombatThreatPresent también es true para hostiles cuyo A* agotó
            // las posiciones de ataque y están en backoff; bloquear el desollado por
            // esa señal dejaba al Guardia parado indefinidamente ante enemigos
            // inaccesibles (por ejemplo, en otra planta o tras geometría cerrada).
            // Combat/Flee/retirada y respuesta real a daño conservan su prioridad por
            // el propietario de emergencia y estos estados activos.
            bool guardCombatActionActive = IsGuardWorkProfile()
                && (fighting || bowDrawing || stoneCharging || fleeing || guardThreatRetreating
                    || damageResponseCombatActive || damageResponseFleeActive
                    || (coordinatedTaskOwner == AutonomyIntent.Combat
                        && IsCoordinatedTaskRuntimeValid(AutonomyIntent.Combat))
                    || (coordinatedTaskOwner == AutonomyIntent.Flee
                        && IsCoordinatedTaskRuntimeValid(AutonomyIntent.Flee)));
            if (guardCombatActionActive)
            {
                LogCd("skin-blocked-by-active-combat", 15f,
                    "pospongo desollado: el Guardia mantiene una acción de combate, retirada o respuesta defensiva activa");
                return false;
            }
            if (IsGuardWorkProfile() && guardCombatThreatPresent)
            {
                LogCd("skin-allowed-unreachable-threat", 15f,
                    "permito continuar el desollado: hay hostiles detectados, pero ninguno mantiene Combat/Flee ni una respuesta defensiva activa; la presencia sin ruta confirmada no bloquea la tarea");
            }
            if (IsEscortCombatProfile() && cachedEscortHostilePresence)
            {
                LogCd("skin-blocked-by-escort-hostiles", 8f,
                    "pospongo desollado: todavía hay hostiles vivos en las zonas de protección del Escolta");
                return false;
            }
            // Si el desollado fue suspendido por falta de capacidad, no se puede
            // reclamar otra vez en este mismo ciclo: primero debe ejecutarse la
            // solicitud logística que libera los espacios.
            if (skinSuspendedForStorage && FreeStorageSlots() < 2) return false;
            return job == Job.None || job == Job.Skin;
        }

        bool TaskCoordinatorCanPreflightSkin()
        {
            if (!TaskCoordinatorCanAttemptSkin()) return false;
            // No ejecutar la búsqueda (que en los perfiles defensivos puede incluir A*)
            // si el propietario actual no puede ser interrumpido por Desollar.
            switch (coordinatedTaskOwner)
            {
                case AutonomyIntent.None:
                case AutonomyIntent.CorpseSalvage:
                case AutonomyIntent.EscortOwner:
                case AutonomyIntent.GuardPatrol:
                case AutonomyIntent.GuardVisit:
                case AutonomyIntent.LumberjackWork:
                case AutonomyIntent.HarvesterWork:
                    return true;
                default:
                    return false;
            }
        }

        void TaskCoordinatorYieldCorpseSalvageForRetry(string reason)
        {
            if (coordinatedTaskOwner == AutonomyIntent.CorpseSalvage)
            {
                coordinatedTaskOwner = AutonomyIntent.None;
                coordinatedTaskState = CoordinatedTaskState.None;
                coordinatedTaskOwnerSinceMs = 0L;
                coordinatedTaskLastReason = reason ?? "desollado cede el turno para revalidar el acceso";
                coordinatedTaskLastBlockReason = "acceso al cadáver en espera de reintento";
                coordinatedSuspendedTasks.Remove(AutonomyIntent.CorpseSalvage);
                TaskCoordinatorTrace("YIELD desollar cadáver; " + coordinatedTaskLastReason
                    + "; se conservan objetivo/progreso=" + (skinTarget?.EntityId.ToString() ?? "-")
                    + "; progreso=" + skinElapsed.ToString("0.0") + "/" + skinDuration.ToString("0.0") + " s");
                TaskCoordinatorResumeSuspended();
                return;
            }

            // Defensa ante una llamada desde un estado ya liberado: quitar cualquier
            // duplicado pendiente, pero no modificar al propietario de otra tarea.
            coordinatedSuspendedTasks.Remove(AutonomyIntent.CorpseSalvage);
        }

        void TaskCoordinatorComplete(AutonomyIntent task, string reason)
        {
            if (coordinatedTaskOwner == task)
            {
                coordinatedTaskOwner = AutonomyIntent.None;
                coordinatedTaskState = CoordinatedTaskState.None;
                TaskCoordinatorTrace("COMPLETE " + AutonomyIntentName(task) + "; motivo=" + (reason ?? "finalizada"));
                if (task == AutonomyIntent.Combat || task == AutonomyIntent.Flee)
                    CompleteDamageResponseLearningIfClear();
                TaskCoordinatorResumeSuspended();
            }
            coordinatedSuspendedTasks.Remove(task);
            coordinatedTaskRetryAfterMs.Remove(task);
            coordinatedTaskFailureCounts.Remove(task);
            coordinatedTaskLastFailureAtMs.Remove(task);
        }

        void TaskCoordinatorLogRequest(AutonomyIntent task, string reason)
        {
            TaskCoordinatorTrace("REQUEST " + AutonomyIntentName(task) + "; motivo=" + reason);
        }

        void TaskCoordinatorLogResume(AutonomyIntent task, string reason)
        {
            TaskCoordinatorTrace("RESUME-READY " + AutonomyIntentName(task) + "; " + reason);
        }

        void TaskCoordinatorTrace(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            string entry = now.ToString() + " ms | " + message;
            coordinatedTaskHistory.Add(entry);
            if (coordinatedTaskHistory.Count > 18) coordinatedTaskHistory.RemoveAt(0);
            coordinatedTaskDecisionSequence++;
            Log("task-coordinator: " + message);
        }

        void TaskCoordinatorSetBlocked(AutonomyIntent task, string reason)
        {
            string blockReason = reason ?? "sin detalle";
            if (coordinatedTaskOwner != task)
            {
                // Una tarea secundaria puede quedar pendiente sin cambiar el estado ni el
                // último bloqueo del propietario actual. Antes un BLOCK de Deposit podía
                // marcar como bloqueada la corte de hierba ya reanudada.
                LogCd("task-block-deferred-" + task + "-owner-" + coordinatedTaskOwner, 20f,
                    "task-coordinator: BLOCK-DEFERRED " + AutonomyIntentName(task)
                    + "; propietario actual=" + AutonomyIntentName(coordinatedTaskOwner)
                    + "; motivo=" + blockReason);
                return;
            }

            coordinatedTaskLastBlockReason = blockReason;
            coordinatedTaskState = CoordinatedTaskState.Blocked;
            LogCd("task-block-" + task, 20f,
                "task-coordinator: BLOCK " + AutonomyIntentName(task) + "; motivo=" + coordinatedTaskLastBlockReason);
        }

        void TaskCoordinatorLogSnapshot(string reason)
        {
            string target = skinTarget == null ? "-" : skinTarget.Code + "#" + skinTarget.EntityId;
            string hp = "-";
            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            if (health != null && health.MaxHealth > 0)
                hp = (100f * health.Health / health.MaxHealth).ToString("0") + "%";
            string storage = comp?.StoragePos == null ? "-" : comp.StoragePos.ToString();
            string nav = navigating ? (navTarget?.ToString() ?? "sin objetivo") : "inactiva";
            string guardianMode = comp != null && comp.Role == CompanionRole.Guardian
                ? comp.GuardianMode.ToString() : "no-aplica";
            string owner = coordinatedTaskOwner == AutonomyIntent.None
                ? "ninguna" : AutonomyIntentName(coordinatedTaskOwner);
            Log("task-coordinator diagnóstico: razón=" + reason
                + "; dueño=" + owner
                + "; estado=" + coordinatedTaskState
                + "; suspendidas=" + string.Join(",", coordinatedSuspendedTasks.ConvertAll(AutonomyIntentName).ToArray())
                + "; perfil=" + TaskCoordinatorProfileName()
                + "; tareasPerfil=" + TaskCoordinatorProfileTasks()
                + "; rol/orden=" + comp?.Role + "/" + comp?.Order
                + "; modo=" + guardianMode
                + "; secuencia=" + coordinatedTaskDecisionSequence
                + "; edadPropietarioMs=" + (coordinatedTaskOwner == AutonomyIntent.None ? 0L
                    : Math.Max(0L, (sapi?.World?.ElapsedMilliseconds ?? 0L) - coordinatedTaskOwnerSinceMs))
                + "; job=" + job
                + "; cadáver=" + target
                + "; skin=" + skinElapsed.ToString("0.0") + "/" + skinDuration.ToString("0.0") + "s"
                + "; skinSuspendidoPorMochila=" + skinSuspendedForStorage
                + "; espaciosLibres=" + FreeStorageSlots()
                + "; overflowPendiente=" + HasStorageOverflowPending()
                + "; loot=" + CountLoot()
                + "; entrega=" + deliveringToOwner
                + "; entregaReintento=" + ownerDeliveryRetryTimer.ToString("0.0") + "s"
                + "; depósito=" + depositing + "/" + depPhase
                + "; cofre=" + storage
                + "; depósitoBloqueado=" + depositBlockedUntil.ToString("0.0") + "s"
                + "; navegación=" + nav
                + "; hp=" + hp
                + "; saciedad=" + satLocal.ToString("0")
                + "; combate=" + fighting
                + "; huida=" + fleeing
                + "; respuestaDaño=" + (damageResponseCombatActive ? "combate"
                    : damageResponseFleeActive ? "huida" : "inactiva")
                + "; retirada=" + retreating
                + "; exploración=" + guardExploreActive + "/retorno=" + guardExploreReturning
                + "/waypoint=" + (guardWaypoint?.ToString() ?? "-")
                + "/anclas=" + guardExploreReturnStack.Count
                + "; posición=" + entity.Pos.XYZ
                + "; depósitoIntentos=" + depositFails
                + "; depósitoDestino=" + (depositFor?.ToString() ?? "-")
                + "; depósitoParada=" + (depositStand?.ToString() ?? "-")
                + "; skinScan=" + skinScan.ToString("0.0")
                + "; últimoMotivo=" + coordinatedTaskLastReason
                + "; últimoBloqueo=" + coordinatedTaskLastBlockReason);
        }

        void TaskCoordinatorHandleException(string source, Exception ex)
        {
            AutonomyIntent failedTask = coordinatedTaskOwner;
            coordinatedTaskState = CoordinatedTaskState.Blocked;
            coordinatedTaskLastBlockReason = "excepción en " + (source ?? "origen desconocido");

            // Only a fault thrown inside the coordinated work dispatcher is attributed
            // to its current work intent. A global Tick fault may come from navigation,
            // world awareness or survival while a work owner is merely being retained;
            // do not quarantine that unrelated task. Emergency ownership is never skipped.
            bool coordinatedWorkFault = string.Equals(source, "TickCoordinatedWork", StringComparison.Ordinal);
            bool harvesterReturnFault = string.Equals(source, "GrassWorkReturn", StringComparison.Ordinal)
                && failedTask == AutonomyIntent.HarvesterWork;
            bool skippedTask = (coordinatedWorkFault || harvesterReturnFault)
                && TaskCoordinatorCanQuarantineException(failedTask);
            if (skippedTask) TaskCoordinatorQuarantineFailedTask(failedTask, source);

            try { NotifyTaskRecoveryError(skippedTask); }
            catch (Exception noticeException)
            {
                Log("TASK-DIAG CHAT-NOTICE-FAIL: no pude avisar al propietario: " + noticeException.Message);
            }

            if (coordinatedTaskErrorCooldown > 0f)
            {
                coordinatedTaskSuppressedExceptions++;
                return;
            }
            coordinatedTaskErrorCooldown = 5f;
            string active = failedTask == AutonomyIntent.None
                ? "ninguna" : AutonomyIntentName(failedTask);
            double freeSlots = comp == null || comp.GearInventory == null ? -1d : FreeStorageSlots();
            string position = entity == null ? "-" : entity.Pos.XYZ.ToString();
            Log("TASK-DIAG EXCEPTION: origen=" + source + "; tarea=" + active
                + "; perfil=" + TaskCoordinatorProfileName()
                + "; rol/orden=" + comp?.Role + "/" + comp?.Order
                + "; job=" + job + "; cadáver=" + (skinTarget?.EntityId.ToString() ?? "-")
                + "; espaciosLibres=" + freeSlots
                + "; depósito=" + depositing + "/" + depPhase
                + "; cofre=" + (comp?.StoragePos?.ToString() ?? "-")
                + "; navegación=" + navigating + "/" + (navTarget?.ToString() ?? "-")
                + "; posición=" + position
                + "; erroresSuprimidosEnVentana=" + coordinatedTaskSuppressedExceptions
                + "; excepción=" + ex);
            coordinatedTaskSuppressedExceptions = 0;
            for (int i = Math.Max(0, coordinatedTaskHistory.Count - 8); i < coordinatedTaskHistory.Count; i++)
                Log("TASK-DIAG HISTORY: " + coordinatedTaskHistory[i]);
        }

        bool TryRunCoordinatedSkin(string reason, bool allowOwnerOrder)
        {
            if (!allowOwnerOrder || !TaskCoordinatorCanPreflightSkin()) return false;
            bool hadActiveSkin = job == Job.Skin;
            if (!hadActiveSkin && skinScan > 0f) return false;

            Entity preparedCorpse = null;
            Vec3d preparedStand = null;
            List<PathStep> preparedPath = null;
            if (!hadActiveSkin)
            {
                if (FindToolSlot(EnumTool.Knife) == null || FreeStorageSlots() < 2) return false;
                if (!TryFindNewSkinCandidate(out preparedCorpse, out preparedStand, out preparedPath))
                {
                    ScheduleSkinNoCandidateRetry("no hay cadáver utilizable en el alcance actual");
                    return false;
                }
            }

            // La percepción y validación del cadáver sucede antes de reclamar la tarea.
            // El punto validado se entrega a TrySkin para no repetir el A* después del claim.
            if (!TaskCoordinatorTryClaim(AutonomyIntent.CorpseSalvage,
                hadActiveSkin ? "continuar desollado durante " + reason : "cadáver utilizable confirmado durante " + reason))
                return false;

            // También puede reanudarse desde una liberación normal del coordinador
            // sin pasar por TaskCoordinatorResumeSuspended. Una vez concedido el claim,
            // los fallos A* posteriores sí pertenecen al acceso al cadáver.
            if (hadActiveSkin && (skinAccessNeedsRevalidation || skinSuspendedByPriority || skinSuspendedForStorage))
                skinPriorityTaskResumed = true;

            bool didWork = hadActiveSkin ? TrySkin() : TrySkin(preparedCorpse, preparedStand, preparedPath);
            if (!didWork)
            {
                if (job != Job.Skin && coordinatedTaskOwner == AutonomyIntent.CorpseSalvage)
                    TaskCoordinatorComplete(AutonomyIntent.CorpseSalvage, "el cadáver dejó de ser válido después de la prevalidación");
                return false;
            }
            RecordAutonomyIntent(AutonomyIntent.CorpseSalvage);
            return true;
        }

        // La entrega al propietario es un destino logístico permitido para el
        // Cosechador; no es una búsqueda de contenedor alternativo. Se comparte entre
        // el cierre del barrido y la pausa por mochila llena para que el coordinador
        // no retenga Deposit esperando un cofre cuando el dueño puede recibir la carga.
        bool TaskCoordinatorTryDeliverLootToNearbyOwner(string reason)
        {
            if (comp == null || comp.Role != CompanionRole.Harvester
                || comp.Order != CompanionOrder.Work || !HasLoot()
                || ownerDeliveryRetryTimer > 0f) return false;

            if (!PlayerNearSurface(out IServerPlayer nearbyOwner))
            {
                // Si el propietario se aleja durante una entrega ya iniciada, salir
                // siempre de esa modalidad. Con un cofre asignado se continúa allí;
                // sin asignación se conserva la carga y se espera intervención. No
                // dejar Deposit en un estado mixto (deliveringToOwner + depositing).
                if (deliveringToOwner)
                    SwitchOwnerDeliveryToChest("el propietario dejó de estar al alcance durante la entrega");
                return false;
            }

            if (!TaskCoordinatorTryClaim(AutonomyIntent.Deposit,
                reason ?? "cosechador lleno; entrega al propietario", false, true)) return false;

            deliveringToOwner = true;
            DoDeliver(nearbyOwner);
            RecordAutonomyIntent(AutonomyIntent.Deposit);
            return true;
        }

        void TickCoordinatedWork(CompanionRole role, CompanionOrder order)
        {
            storageSearchTimer = Math.Max(0f, storageSearchTimer - dtNow);
            BlockPos storageNow = comp.StoragePos;
            if ((lastStorageFor == null) != (storageNow == null)
                || (lastStorageFor != null && storageNow != null && !lastStorageFor.Equals(storageNow)))
            {
                lastStorageFor = storageNow?.Copy();
                if (plantWorkCompletionDepositPending && storageNow != null)
                    plantWorkCompletionNeedsDifferentChest = false;
                depositBlockedUntil = 0f;
                depositFails = 0;
                depositFor = null;
                depositStand = null;
                depositApproachPath = null;
                depositApproachOrigin = null;
                depPhase = DepPhase.Approach;
                // La posición puede venir guardada de una sesión anterior. Detectarla
                // por primera vez (o cambiar el cofre asignado) solo invalida la ruta:
                // no es una orden de vaciar la mochila ni una necesidad de capacidad.
                // El depósito se inicia únicamente si se alcanza un umbral real.
                TaskCoordinatorTrace("STORAGE-CHANGED cofre=" + (storageNow?.ToString() ?? "-")
                    + "; se invalidan solo los datos de ruta; la asignación no fuerza depósito");
            }

            // La señal representa una pila real que no cupo, no una estimación genérica.
            // Se recalcula en cada tick para limpiar automáticamente una mochila vaciada.
            bool storageOverflowPending = order == CompanionOrder.Work && HasStorageOverflowPending();

            // El cierre de una orden de corte de hierba tiene que vaciar la mochila aunque
            // aún queden muchos espacios libres. Este flujo conserva el botín si no hay
            // cofre asignado o el asignado no admite la carga; nunca busca sustitutos.
            if (order == CompanionOrder.Work && plantWorkCompletionDepositPending
                && !(job == Job.Skin && coordinatedTaskOwner == AutonomyIntent.CorpseSalvage))
            {
                if (!HasLoot())
                {
                    CompletePlantWorkCompletionAfterDeposit();
                    LogWorkDiagnostic(role, order);
                    return;
                }

                if (comp.StoragePos == null)
                {
                    // No sustituir la asignación ausente por otro contenedor. Pero si
                    // el dueño está junto al Cosechador, usar la entrega al inventario
                    // del jugador ya existente permite finalizar sin bloquear el perfil.
                    if (!depositing && TaskCoordinatorTryDeliverLootToNearbyOwner(
                        "cierre de corte de hierba sin cofre asignado; dueño cercano"))
                    {
                        LogWorkDiagnostic(role, order);
                        return;
                    }
                    plantWorkCompletionNeedsDifferentChest = false;
                    depositing = false;
                    Say("msg-storage-assign-required", 120);
                }
                else if (plantWorkCompletionNeedsDifferentChest)
                {
                    // El cofre asignado no admitió toda la carga: no sustituirlo por uno
                    // cercano. El sobrante permanece en la mochila hasta que se vacíe o
                    // el jugador asigne explícitamente otro contenedor.
                    plantWorkCompletionNeedsDifferentChest = false;
                    depositing = false;
                    Say("msg-storage-full", 120);
                }

                if (!plantWorkCompletionNeedsDifferentChest
                    && !depositing && HasLoot() && depositBlockedUntil <= 0f && CanDeposit())
                {
                    depositing = true;
                    TaskCoordinatorLogRequest(AutonomyIntent.Deposit,
                        "fin de corte de hierba: descargar el botín completo antes de avisar al dueño");
                }

                if (depositing && TaskCoordinatorTryClaim(AutonomyIntent.Deposit,
                    "descarga obligatoria al terminar la corte de hierba", false, true))
                {
                    RecordAutonomyIntent(AutonomyIntent.Deposit);
                    DoDeposit();
                    LogWorkDiagnostic(role, order);
                    return;
                }

                string depositBlockReason = comp.StoragePos == null
                    ? "corte de hierba terminado; esperando un cofre accesible para conservar el botín"
                    : "corte de hierba terminado; depósito pendiente por bloqueo o acceso al cofre";

                // La descarga obligatoria debe ser propietaria aunque todavía no exista
                // una ruta al contenedor. Así Work queda suspendido, no marcado como
                // bloqueado en nombre de Deposit; otras tareas pueden suspenderlo y reanudarlo.
                if (coordinatedTaskOwner != AutonomyIntent.Deposit)
                    TaskCoordinatorTryClaim(AutonomyIntent.Deposit,
                        "mantener la descarga obligatoria pendiente", false, true);

                TaskCoordinatorSetBlocked(AutonomyIntent.Deposit, depositBlockReason);
                if (coordinatedTaskOwner == AutonomyIntent.Deposit
                    || coordinatedTaskOwner == AutonomyIntent.HarvesterWork
                    || coordinatedTaskOwner == AutonomyIntent.LumberjackWork
                    || coordinatedTaskOwner == AutonomyIntent.None)
                {
                    StopNav();
                    SetHeld(null);
                    HoldPosition();
                }
                LogWorkDiagnostic(role, order);
                return;
            }

            // Se puede empezar a preparar el depósito mientras otra tarea continúa,
            // pero no se le quita el movimiento hasta que la tarea activa ceda el control.
            if (order == CompanionOrder.Work && HasLoot())
            {
                if (comp.StoragePos == null && FreeStorageSlots() <= 2 && HasLoot())
                {
                    Say("msg-storage-assign-required", 120);
                }
            }
            else if (!HasLoot())
            {
                autoDepositTimer = AutoDepositInterval;
            }

            if (job == Job.Skin && (FreeStorageSlots() < 2 || storageOverflowPending) && !skinSuspendedForStorage)
            {
                skinSuspendedForStorage = true;
                SetHeld(null);
                StopNav();
                TaskCoordinatorSuspendCurrent(storageOverflowPending
                    ? "una pila no cupo; suspendo el desollado y conservaré el mismo cadáver hasta descargar"
                    : "capacidad insuficiente; depósito puede interrumpir el desollado y luego retomarlo");
            }
            else if (skinSuspendedForStorage && FreeStorageSlots() >= 2 && !storageOverflowPending)
            {
                skinSuspendedForStorage = false;
                skinAccessNeedsRevalidation = IsGuardWorkProfile();
                TaskCoordinatorLogResume(AutonomyIntent.CorpseSalvage,
                    "se liberaron espacios; reanudaré el mismo cadáver con el tiempo acumulado");
            }

            // Un depósito que ya abrió el contenedor/está transfiriendo tiene continuidad.
            // No permitimos que un nuevo objetivo de desollado cambie su navegación a mitad
            // de transferencia. En fase Approach sí puede ceder antes de abrir la tapa.
            bool depositTransferLocked = depositing && depPhase != DepPhase.Approach;

            // El desollado es una tarea reutilizable por todas las profesiones habilitadas.
            // Si se queda sin espacio, TrySkin conserva el EntityId y el tiempo; no llama ResetJob.
            if (!depositing && !depositTransferLocked && TaskCoordinatorCanPreflightSkin())
            {
                bool skinWasActive = job == Job.Skin;
                if (skinWasActive || skinScan <= 0f)
                {
                    Entity preparedCorpse = null;
                    Vec3d preparedStand = null;
                    List<PathStep> preparedPath = null;
                    bool corpseCandidateAvailable = skinWasActive;

                    if (!skinWasActive)
                    {
                        if (FindToolSlot(EnumTool.Knife) == null)
                        {
                            LogCd("skin-work-no-knife", 30f,
                                "no inicio el escaneo de cadáveres: el Guardia no lleva un cuchillo utilizable");
                            ScheduleSkinNoCandidateRetry("falta un cuchillo utilizable");
                        }
                        else if (FreeStorageSlots() < 2)
                        {
                            LogCd("skin-work-no-capacity", 30f,
                                "no inicio el escaneo de cadáveres: hacen falta dos espacios libres para recoger el botín");
                            ScheduleSkinNoCandidateRetry("faltan dos espacios libres en el inventario");
                        }
                        else
                        {
                            corpseCandidateAvailable = TryFindNewSkinCandidate(out preparedCorpse, out preparedStand, out preparedPath);
                            if (!corpseCandidateAvailable)
                                ScheduleSkinNoCandidateRetry("escaneo de trabajo sin cadáver accesible");
                        }
                    }

                    if (corpseCandidateAvailable && TaskCoordinatorTryClaim(AutonomyIntent.CorpseSalvage,
                        skinWasActive ? "continuar cadáver activo" : "cadáver utilizable confirmado", false, false))
                    {
                        // El claim ocurre después de validar cuerpo y punto de acceso.
                        // TrySkin recibe la selección y no repite la búsqueda A*.
                        bool didSkinWork = skinWasActive
                            ? TrySkin()
                            : TrySkin(preparedCorpse, preparedStand, preparedPath);
                        if (didSkinWork)
                        {
                            RecordAutonomyIntent(AutonomyIntent.CorpseSalvage);
                            LogWorkDiagnostic(role, order);
                            return;
                        }
                        if (job != Job.Skin && coordinatedTaskOwner == AutonomyIntent.CorpseSalvage)
                            TaskCoordinatorComplete(AutonomyIntent.CorpseSalvage, "el cadáver dejó de ser válido tras la prevalidación");
                        if (job == Job.Skin)
                        {
                            LogWorkDiagnostic(role, order);
                            return;
                        }
                    }
                }
            }

            // Si el inventario impide terminar el cadáver, solo logística necesaria
            // puede tomar el control. Si no existe cofre, conserva el objetivo y espera.
            if (skinSuspendedForStorage && (FreeStorageSlots() < 2 || storageOverflowPending))
            {
                // Si existe un cofre asignado y la pila concreta desbordó, ese destino
                // explícito tiene prioridad sobre la entrega oportunista al propietario.
                // Sin cofre, el Cosechador conserva su modalidad de entrega al dueño.
                if (!depositing && (comp.StoragePos == null || !storageOverflowPending)
                    && TaskCoordinatorTryDeliverLootToNearbyOwner(
                        "desollado suspendido por capacidad/desbordamiento; entregar al dueño cercano"))
                {
                    LogWorkDiagnostic(role, order);
                    return;
                }

                if (order == CompanionOrder.Work && HasLoot() && comp.StoragePos == null
                    && storageSearchTimer <= 0f)
                {
                    storageSearchTimer = 30f;
                    Say("msg-storage-assign-required", 120);
                }

                if (!depositing && depositBlockedUntil <= 0f && HasLoot() && CanDeposit())
                {
                    depositing = true;
                    TaskCoordinatorLogRequest(AutonomyIntent.Deposit,
                        "desollado suspendido: hacen falta dos espacios libres para completar la cosecha");
                }

                if (depositing)
                {
                    if (TaskCoordinatorTryClaim(AutonomyIntent.Deposit,
                        "liberar capacidad para reanudar desollado", false, true))
                    {
                        RecordAutonomyIntent(AutonomyIntent.Deposit);
                        DoDeposit();
                    }
                    LogWorkDiagnostic(role, order);
                    return;
                }

                if (storageOverflowPending)
                {
                    // No hay cofre asignado o el único destino está en cooldown. Deposit
                    // conserva la espera mediante la marca persistente, sin dejar un
                    // propietario CorpseSalvage bloqueado ni apagar otras emergencias.
                    if (coordinatedTaskOwner != AutonomyIntent.Deposit)
                        TaskCoordinatorTryClaim(AutonomyIntent.Deposit,
                            "esperar destino para descargar desbordamiento durante desollado", false, true);
                    if (coordinatedTaskOwner == AutonomyIntent.Deposit)
                    {
                        TaskCoordinatorSetBlocked(AutonomyIntent.Deposit,
                            comp.StoragePos == null
                                ? "desollado suspendido; esperando asignación de cofre para el botín desbordado"
                                : "desollado suspendido; esperando reintento del único cofre asignado");
                        StopNav();
                        SetHeld(null);
                        HoldPosition();
                    }
                }
                else
                {
                    TaskCoordinatorSetBlocked(AutonomyIntent.CorpseSalvage,
                        comp.StoragePos == null
                            ? "cadáver conservado, pero falta un cofre accesible o espacio libre"
                            : "cadáver conservado; depósito no disponible hasta que termine el bloqueo del cofre");
                    StopNav();
                    SetHeld(null);
                    HoldPosition();
                }
                LogWorkDiagnostic(role, order);
                return;
            }

            // Desbordamiento real fuera del desollado: detener cualquier producción y
            // entregar la carga por el coordinador común, sin depender de FreeStorageSlots().
            if (order == CompanionOrder.Work && storageOverflowPending && HasLoot())
            {
                if (!depositing && comp.StoragePos == null && role == CompanionRole.Harvester
                    && TaskCoordinatorTryDeliverLootToNearbyOwner(
                        "desbordamiento real sin cofre asignado; entrega al propietario cercano"))
                {
                    LogWorkDiagnostic(role, order);
                    return;
                }

                if (CanDeposit())
                {
                    if (!depositing)
                    {
                        depositing = true;
                        TaskCoordinatorLogRequest(AutonomyIntent.Deposit,
                            "desbordamiento real detectado; iniciar descarga aunque queden ranuras equivalentes");
                    }
                    if (TaskCoordinatorTryClaim(AutonomyIntent.Deposit,
                        "descargar pila desbordada antes de continuar cualquier trabajo", false, true))
                    {
                        RecordAutonomyIntent(AutonomyIntent.Deposit);
                        DoDeposit();
                        LogWorkDiagnostic(role, order);
                        return;
                    }
                }

                // Sin cofre o durante cooldown, Deposit queda bloqueado pero sigue siendo
                // runtime-válido por la marca persistente. Una asignación nueva/reintento
                // lo despierta; las emergencias y las órdenes explícitas lo pueden preemptar.
                if (comp.StoragePos == null && storageSearchTimer <= 0f)
                {
                    storageSearchTimer = 30f;
                    Say("msg-storage-assign-required", 120);
                }
                if (coordinatedTaskOwner != AutonomyIntent.Deposit)
                    TaskCoordinatorTryClaim(AutonomyIntent.Deposit,
                        "esperar destino/reintento del desbordamiento de inventario", false, true);
                if (coordinatedTaskOwner == AutonomyIntent.Deposit)
                {
                    string waitReason = comp.StoragePos == null
                        ? "desbordamiento pendiente; esperando que el jugador asigne un cofre"
                        : "desbordamiento pendiente; esperando el reintento del único cofre asignado";
                    TaskCoordinatorSetBlocked(AutonomyIntent.Deposit, waitReason);
                    StopNav();
                    SetHeld(null);
                    HoldPosition();
                }
                LogWorkDiagnostic(role, order);
                return;
            }

            // La entrega al propietario es una modalidad logística de Deposit,
            // no una tarea independiente: el perfil Corte de hierba solo habilita
            // cosecha, desollado y depósito (cofre o entrega al dueño).
            if (order == CompanionOrder.Work && role == CompanionRole.Harvester
                && !depositing && ownerDeliveryRetryTimer <= 0f
                && HasLoot() && FreeStorageSlots() <= 2
                && (!storageOverflowPending || comp.StoragePos == null)
                && PlayerNearSurface(out IServerPlayer nearbyOwner))
            {
                if (TaskCoordinatorTryClaim(AutonomyIntent.Deposit,
                    "cosechador lleno y propietario cercano; modalidad entrega", false, true))
                {
                    deliveringToOwner = true;
                    DoDeliver(nearbyOwner);
                    RecordAutonomyIntent(AutonomyIntent.Deposit);
                    LogWorkDiagnostic(role, order);
                    return;
                }
            }
            else if (deliveringToOwner)
            {
                // El dueño dejó de cumplir distancia/superficie. Pasar a cofre en vez
                // de cancelar la modalidad y dejar la carga sin destino logístico.
                SwitchOwnerDeliveryToChest("el propietario dejó de estar al alcance o en superficie");
            }

            if (order == CompanionOrder.Work && HasLoot() && comp.StoragePos != null && CanDeposit())
            {
                autoDepositTimer = Math.Max(0f, autoDepositTimer - dtNow);
                bool storageThreshold = IsStorageAt75Percent();
                bool inventoryNearlyFull = FreeStorageSlots() <= 2;
                // El desbordamiento de una pila concreta prevalece sobre la estimación
                // genérica de ranuras libres y fuerza la descarga compartida.
                bool depositDue = storageThreshold || inventoryNearlyFull || storageOverflowPending;
                if (depositDue && !depositing)
                {
                    depositing = true;
                    Log(inventoryNearlyFull
                        ? "inventario casi lleno; iniciando depósito compartido"
                        : "inventario de botín al 75% o más; iniciando depósito");
                }
            }

            if (depositing)
            {
                if (TaskCoordinatorTryClaim(AutonomyIntent.Deposit,
                    skinSuspendedForStorage ? "logística necesaria para reanudar desollado" : "depósito solicitado por capacidad/umbral",
                    false, FreeStorageSlots() <= 2 || skinSuspendedForStorage))
                {
                    RecordAutonomyIntent(AutonomyIntent.Deposit);
                    DoDeposit();
                    LogWorkDiagnostic(role, order);
                    return;
                }
            }

            LogWorkDiagnostic(role, order);

            if (role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Guard
                && order == CompanionOrder.Work
                && guardPostCombatPause <= 0f && guardVisitPause <= 0f && !guardVisitActive
                && guardExploreActive && guardWaypoint != null)
            {
                bool returningThroughExploration = guardExploreReturning;
                AutonomyIntent explorationTask = returningThroughExploration
                    ? AutonomyIntent.GuardReturn : AutonomyIntent.GuardPatrol;
                if (TaskCoordinatorTryClaim(explorationTask,
                    returningThroughExploration ? "regresar al ancla segura" : "continuar curiosidad del guardia"))
                {
                    if (TickGuardExplorationWaypoint(3.0f, 6.0f))
                    {
                        RecordAutonomyIntent(explorationTask);
                        return;
                    }
                }
            }

            // El coordinador solo bloquea el inicio de un trabajo nuevo cuando la
            // memoria verificada cubre el sector cercano y tampoco contiene objetivos
            // válidos en el mapa de trabajo. Nunca interrumpe un Job ya activo ni una
            // ruta hacia un objetivo que WorldAwareness ya conoce más lejos.
            if (order == CompanionOrder.Work && job == Job.None && !depositing
                && !plantWorkCompletionDepositPending && !plantWorkSearchInitialized
                && (role == CompanionRole.Harvester || role == CompanionRole.Lumberjack)
                && CoordinatorTerrainShouldBlockWork(role))
            {
                if (role == CompanionRole.Harvester)
                    TaskCoordinatorComplete(AutonomyIntent.HarvesterWork,
                        "el mapa verificado no muestra objetivos de hierba en el sector actual");
                else
                    TaskCoordinatorComplete(AutonomyIntent.LumberjackWork,
                        "el mapa verificado no muestra troncos utilizables en el sector actual");
                StopNav();
                Hold();
                LogCd("coordinator-terrain-no-work-" + role, 20f,
                    "coordinador: no inicio " + role + " porque el área observada no contiene objetivos de trabajo y no hay otros objetivos verificados en el mapa");
                return;
            }

            switch (role)
            {
                case CompanionRole.Lumberjack:
                    if (!TaskCoordinatorTryClaim(AutonomyIntent.LumberjackWork,
                        "perfil Leñador: evaluar trabajo disponible")) return;
                    RecordAutonomyIntent(AutonomyIntent.LumberjackWork);
                    if (FindToolSlot(EnumTool.Axe) == null)
                    {
                        if (job != Job.None) ResetJob();
                        Say("msg-need-axe", 90);
                        Hold();
                    }
                    else DoChop();
                    break;

                case CompanionRole.Harvester:
                    if (!TaskCoordinatorTryClaim(AutonomyIntent.HarvesterWork,
                        "perfil Corte de hierba: evaluar trabajo disponible")) return;
                    RecordAutonomyIntent(AutonomyIntent.HarvesterWork);
                    if (FindGrassToolSlot() == null)
                    {
                        Say("msg-need-grass-tool", 90);
                        if (job != Job.None) ResetJob();
                        Hold();
                    }
                    else DoHarvestGrass();
                    break;

                case CompanionRole.Guardian:
                    AutonomyIntent guardTask = guardVisitActive ? AutonomyIntent.GuardVisit : AutonomyIntent.GuardPatrol;
                    if (!TaskCoordinatorTryClaim(guardTask, guardVisitActive
                        ? "perfil Guardia: visita activa" : "perfil Guardia: patrulla/escaneo de conexiones")) return;
                    RecordAutonomyIntent(guardTask);
                    DoIdle(comp.GuardianRadius, 3.0f, 6.0f);
                    break;

                default:
                    Hold();
                    break;
            }
        }
    }
}
