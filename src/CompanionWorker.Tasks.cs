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
            if (comp.Order == CompanionOrder.Follow) return shared + " seguir, desollado cercano";
            if (comp.Role == CompanionRole.Guardian)
            {
                if (comp.GuardianMode == CompanionGuardianMode.Escort)
                    return shared + " escolta, defensa, desollado cercano";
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
            if (coordinatedTaskOwner != AutonomyIntent.None || coordinatedSuspendedTasks.Count > 0)
                TaskCoordinatorTrace("RESET-SESSION; motivo=" + (reason ?? "nueva sesión")
                    + "; propietario=" + AutonomyIntentName(coordinatedTaskOwner)
                    + "; suspendidas=" + string.Join(",", coordinatedSuspendedTasks.ConvertAll(AutonomyIntentName).ToArray()));
            coordinatedTaskOwner = AutonomyIntent.None;
            coordinatedTaskState = CoordinatedTaskState.None;
            coordinatedSuspendedTasks.Clear();
            coordinatedTaskOwnerSinceMs = 0L;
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
            deliveringToOwner = false;
            ownerDeliveryRetryTimer = 0f;
            ownerDeliveryRouteWait = 0f;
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
                    return comp.IsHired && order != CompanionOrder.Pause;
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
                    return (role == CompanionRole.Guardian && (escortMode || order != CompanionOrder.Follow))
                        || (CompanionRoleRules.SupportsCloseWorkDefense(role)
                            && order == CompanionOrder.Work && comp.RecollectionCloseDefense);
                case AutonomyIntent.Flee:
                    return role != CompanionRole.Guardian && order != CompanionOrder.Follow;
                case AutonomyIntent.Sleep:
                    return sleeping || ShouldPrioritizeNightSleep(order, escortMode);
                case AutonomyIntent.FollowOwner:
                    return order == CompanionOrder.Follow;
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
                    // La descarga obligatoria sigue siendo una tarea viva mientras se busca
                    // una cara accesible. No liberar el depósito solo porque aún no se abrió el inventario.
                    return depositing || deliveringToOwner
                        || (plantWorkCompletionDepositPending && comp?.GearInventory != null && HasLoot());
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
                        || (comp?.Role == CompanionRole.Guardian && guardThreatRetreating);
                case AutonomyIntent.Flee:
                    return fleeing || damageResponseFleeActive;
                case AutonomyIntent.Eating:
                    return eating && HasFood();
                case AutonomyIntent.HungerRecovery:
                    return hungerBlocked;
                case AutonomyIntent.ManualPause:
                    return comp != null && comp.Order == CompanionOrder.Pause;
                case AutonomyIntent.FollowOwner:
                    return comp != null && comp.Order == CompanionOrder.Follow;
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
            if (skinResumeAccessRetryTimer > 0f)
                skinResumeAccessRetryTimer = Math.Max(0f, skinResumeAccessRetryTimer - dtNow);
            // El cooldown de búsqueda se consume en el ciclo común, no dentro de
            // TrySkin(): el coordinador puede omitir TrySkin mientras el tiempo sea
            // positivo, y en ese caso un decremento interno nunca llegaría a ejecutarse.
            if (job != Job.Skin && skinScan > 0f)
                skinScan = Math.Max(0f, skinScan - dtNow);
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
            if (temporalStormSafetyActive)
            {
                if (requested == AutonomyIntent.Flee || requested == AutonomyIntent.HealthRetreat)
                    return false;
                if (requested == AutonomyIntent.StormSafety
                    && (current == AutonomyIntent.Flee || current == AutonomyIntent.HealthRetreat
                        || current == AutonomyIntent.Combat))
                    return true;
                if (requested == AutonomyIntent.Combat && current == AutonomyIntent.StormSafety)
                    return false;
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

            // Guardia puede convertir su tarea general de patrulla en una visita concreta
            // cuando ya encontró un destino accesible. La transición es interna al perfil.
            if (current == AutonomyIntent.GuardPatrol && requested == AutonomyIntent.GuardVisit)
                return true;

            // La orden Seguir/Escolta conserva la excepción histórica: puede atender
            // un cadáver cercano antes de retomar el seguimiento del propietario.
            if ((current == AutonomyIntent.FollowOwner || current == AutonomyIntent.EscortOwner)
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
                return capacityRequired && skinSuspendedForStorage;

            int currentPriority = GetAutonomyPriority(current);
            int requestedPriority = GetAutonomyPriority(requested);
            return requestedPriority < currentPriority;
        }

        bool TaskCoordinatorTryClaim(AutonomyIntent requested, string reason, bool force = false, bool capacityRequired = false)
        {
            if (requested == AutonomyIntent.None) return false;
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
                    if (current == AutonomyIntent.CorpseSalvage && job == Job.Skin)
                    {
                        skinAccessNeedsRevalidation = IsGuardWorkProfile();
                        skinPriorityTaskResumed = false;
                        skinSuspendedByPriority = true;
                        if (IsGuardWorkProfile()) guardSkinExcursion = true;
                    }
                    if (IsTaskResumable(current)) TaskCoordinatorPushSuspended(current);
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
                case AutonomyIntent.FollowOwner:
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
            coordinatedTaskState = CoordinatedTaskState.Blocked;
            coordinatedTaskLastBlockReason = "excepción en " + (source ?? "origen desconocido");
            if (coordinatedTaskErrorCooldown > 0f)
            {
                coordinatedTaskSuppressedExceptions++;
                return;
            }
            coordinatedTaskErrorCooldown = 5f;
            string active = coordinatedTaskOwner == AutonomyIntent.None
                ? "ninguna" : AutonomyIntentName(coordinatedTaskOwner);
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

            if (job == Job.Skin && FreeStorageSlots() < 2 && !skinSuspendedForStorage)
            {
                skinSuspendedForStorage = true;
                SetHeld(null);
                StopNav();
                TaskCoordinatorSuspendCurrent("capacidad insuficiente; depósito puede interrumpir el desollado y luego retomarlo");
            }
            else if (skinSuspendedForStorage && FreeStorageSlots() >= 2)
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
            if (skinSuspendedForStorage && FreeStorageSlots() < 2)
            {
                // La suspensión por capacidad no debe ocultar la entrega al dueño que
                // ya existe para el Cosechador. Si está cerca, vaciamos parte de la carga
                // por el mismo coordinador y luego reanudamos el cadáver conservado.
                if (!depositing && TaskCoordinatorTryDeliverLootToNearbyOwner(
                    "desollado suspendido por capacidad; entregar al dueño cercano"))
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

                TaskCoordinatorSetBlocked(AutonomyIntent.CorpseSalvage,
                    comp.StoragePos == null
                        ? "cadáver conservado, pero falta un cofre accesible o espacio libre"
                        : "cadáver conservado; depósito no disponible hasta que termine el bloqueo del cofre");
                StopNav();
                SetHeld(null);
                HoldPosition();
                LogWorkDiagnostic(role, order);
                return;
            }

            // La entrega al propietario es una modalidad logística de Deposit,
            // no una tarea independiente: el perfil Corte de hierba solo habilita
            // cosecha, desollado y depósito (cofre o entrega al dueño).
            if (order == CompanionOrder.Work && role == CompanionRole.Harvester
                && !depositing && ownerDeliveryRetryTimer <= 0f
                && HasLoot() && FreeStorageSlots() <= 2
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
                // El temporizador heredado no autoriza depósitos por sí solo:
                // nunca enviamos al guardia a un cofre remoto mientras tenga espacio.
                bool depositDue = storageThreshold || inventoryNearlyFull;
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
