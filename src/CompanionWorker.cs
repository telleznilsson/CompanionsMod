using System;
using System.Collections.Generic;
using Vintagestory.API;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// IA de trabajo (solo servidor): Corte de hierba, leñador, guardián, desollar, dormir, comer, almacenar,
    /// seguir al dueño, pausar y huir de mobs hostiles (todos menos el guardián).
    /// Elige sola el arma/herramienta adecuada entre todo lo que lleva encima.
    /// </summary>
    public partial class CompanionWorker
    {
        const string StorageOverflowPendingAttribute = "companion:storageOverflowPending";
        const int MaxTreeBlocks = 150;
        const int TreeSearchColumnsPerTick = 28;
        const int TreeSearchCandidateChecksPerTick = 256;
        const float BowDrawDuration = 1.0f;       // Duración de tensado solicitada: 1 segundo.
        const float BowReleaseCooldown = 0.55f;  // Deja terminar bowhit antes del siguiente tensado.
        internal const float HealthRetreatStart = 0.45f;
        const float HealthRetreatResume = 0.80f;
        // La comida y la medicina ordinarias solo se activan por debajo del 70 %.
        // HealthRetreat conserva su propia ventana de recuperación hasta el 80 %.
        const float SurvivalNeedsStartFraction = 0.70f;
        const int MaxHostilesWithCombatSupport = 3;
        const float OwnerDeliveryRetryDelay = 20f;
        const float CombatSleepGraceSeconds = 12f;
        const double GuardSkinExcursionMaxDistance = 60.0d;

        const float WalkSpeed = 0.03f;
        // El trabajo de Corte de hierba necesita desplazarse un poco más deprisa entre objetivos;
        // no cambia la velocidad global de guardia, escolta ni tala.
        const float GrassWorkSpeed = 0.035f;
        const float FollowSpeed = 0.035f;
        const float RunSpeed = 0.05f;
        const float FleeSpeed = 0.055f;
        const float FightSpeed = 0.045f;

        // Hambre (saciedad como la del jugador: máx 1500)
        const float SatietyPerGameHour = 12f;    // consumo base
        const float RegenPerSecond = 0.012f;     // curación pasiva (HP/s) a saciedad >= 75 %
        const float SatietyPerHp = 25f;          // saciedad que cuesta cada HP regenerado

        readonly Entity entity;
        readonly EntityBehaviorCompanion comp;
        readonly Random rand = new Random();
        ICoreServerAPI sapi;
        EntityBehaviorTaskAI tai;

        // ---- navegación ----
        bool navigating, stuck, failRequested, directMode;
        Vec3d navTarget, progPos;
        float navSpeed, navStop, navAge, progTimer, noProgress;
        bool navCombatPrecision;

        // ---- trabajo ----
        enum Job { None, Chop, HarvestGrass, Skin }
        enum GuardVisitDestination : byte { None, Home, Bed }
        Job job = Job.None;
        List<BlockPos> logs = new List<BlockPos>();
        // Distingue un radio despejado de árboles existentes sin acceso.
        bool treeSearchHadNoCandidates;
        bool treeSearchActive, treeSearchScanComplete, treeSearchSawBlockedTreeAccess;
        int treeSearchCursor, treeSearchSpan, treeSearchRadius, treeSearchCandidateIndex, treeSearchTestedTrees;
        BlockPos treeSearchCenter;
        Vec3d treeSearchOrigin;
        readonly List<(BlockPos pos, double dist)> treeSearchCandidates = new List<(BlockPos pos, double dist)>();
        readonly HashSet<BlockPos> treeSearchProcessedTreeBlocks = new HashSet<BlockPos>();
        BlockPos recollectionPos;
        bool grassCutPending, grassCutScythe;
        // Herramienta elegida al iniciar el corte; se reutiliza mientras dura.
        ItemSlot grassCutToolSlot;
        float grassCutRemaining;
        string grassCutAnimation;
        EnumTool? grassCutToolType;
        Vec3d jobStand;
        bool depositing, sleeping, bedTrip, fleeing, fighting, retreating;
        bool sleepRestoreChecked;
        bool knockoutPaused;
        // Señal bruta de percepción del Guardia. Puede seguir activa durante el backoff
        // de A*; informa de presencia, pero nunca mantiene por sí sola Combat/Flee ni
        // bloquea tareas locales que ya han validado su propia zona de seguridad.
        bool guardCombatThreatPresent;
        float combatSleepHoldTimer;
        Vec3d sleepReturn;
        float sleepReturnYaw;
        Vec3d bedStand;
        List<PathStep> bedPreparedPath;
        BlockPos bedFor;
        float bedRetryTimer;
        Vec3d healthRetreatStand;
        BlockPos healthRetreatFor;
        float healthRetreatRetry;
        long healthThreatRetreatUnavailableEntityId;
        long healthThreatRetreatRetryUntilMs;
        Vec3d healthThreatRetreatUnavailablePosition;

        // Patrulla del guardián: el centro/radio son independientes del modo escolta.
        float guardPostCombatPause, guardWaypointPause, guardInterestScan, guardReturnRetry;
        bool guardThreatRetreating;
        long guardThreatEntityId;
        // Si A* no logra ejecutar la retirada táctica, no insistir indefinidamente
        // contra el mismo enemigo. Durante una ventana breve el Guardia mantiene la
        // defensa con su equipo actual y vuelve a evaluar la retirada después.
        long guardThreatRetreatUnavailableEntityId;
        long guardThreatRetreatUnavailableUntilMs;
        Vec3d guardWaypoint;
        BlockPos guardWaypointInterest;
        // Visitas aleatorias del guardián a su hogar o cama.
        // El temporizador se pausa durante combate, escolta, órdenes manuales y otras prioridades.
        float guardVisitTimer = -1f, guardVisitRetry, guardVisitPause;
        int guardVisitRetries;
        bool guardVisitActive, guardVisitResumePatrol;
        GuardVisitDestination guardVisitDestination;
        BlockPos guardVisitPos;
        Vec3d guardVisitStand;
        readonly Dictionary<(int x, int y, int z), long> guardInterestVisited =
            new Dictionary<(int x, int y, int z), long>();
        readonly Dictionary<BlockPos, long> bad = new Dictionary<BlockPos, long>();

        // ---- depósito en cofre (por fases) ----
        enum DepPhase { Approach, Open, Transfer, Close }
        DepPhase depPhase = DepPhase.Approach;
        float depTimer;
        int depositFails;
        float depositBlockedUntil, storageSearchTimer;
        float ownerDeliveryRetryTimer, ownerDeliveryRouteWait;
        Vec3d depositStand;
        List<PathStep> depositApproachPath;
        Vec3d depositApproachOrigin;
        BlockPos depositFor, lastStorageFor;
        readonly HashSet<int> depSkipped = new HashSet<int>();

        // ---- temporizadores ----
        float scanTimer, actionCd, idleCd, healCd, blockedUntil, logTimer, fleeTimer, roamCd, jumpTimer;
        float healingExceptionRetryTimer;
        float attackLogCd, dangerLogCd, perishScan;
        float helpRequestCooldown;
        long fleeThreatEntityId;
        float escortThreatCountCooldown;
        float escortSeparationTimer;
        bool escortSeparationWarningSent;
        float guardThreatEvaluationCooldown;
        long guardThreatEvaluationTargetEntityId;
        bool cachedGuardThreatOutmatches;
        string cachedGuardThreatReason;
        int cachedEscortThreatCount;
        bool cachedEscortHasSuperiorThreat;
        // Presencia bruta de hostiles vivos en las zonas de Escolta, incluso si A*
        // los marca temporalmente inaccesibles. Separa "hay enemigos" de "puedo atacarlos ahora".
        bool cachedEscortHostilePresence;
        bool escortHelpConditionActive;
        int lastEscortHelpVariant = -1;
        float dtNow, stepSoundCd, hintDelay = 75f, deliverTimer;
        float bowDrawElapsed, bowReloadTimer, stoneThrowTimer, offhandScanCd, combatPathScanCd;
        float bowPositionScanCd;
        // Carga independiente de la mano para CollectibleBehaviorThrowable. No comparte
        // estado, tiempos ni variantes visuales con el tensado del arco.
        bool stoneCharging, stoneChargeStateCaptured, stoneChargeUsesNativeAimBehavior;
        float stoneChargeElapsed, stoneChargeMovingPenalty, stoneChargeSprintPenalty, stoneChargeFloatingPenalty;
        long stoneChargeTargetEntityId, stoneChargeLastTickMs, stoneChargeStartedMs;
        ItemSlot stoneChargeSlot;
        ItemStack stoneChargeStack;
        CollectibleBehaviorThrowable stoneChargeThrowable;
        AssetLocation stoneChargeProjectileAsset;
        // EntityProperties is immutable after world registration; cache only the
        // resolved projectile type, never a mutable projectile instance or velocity.
        AssetLocation stoneTrajectoryCacheCode;
        EntityProperties stoneTrajectoryCacheType;
        bool stoneTrajectoryCacheResolved;
        string stoneChargeAimAnimation;
        int stoneChargePreviousAiming, stoneChargePreviousAimingCancel;
        float stoneChargePreviousAimingAccuracy;
        double stoneChargePreviousRandPitch, stoneChargePreviousRandYaw;
        bool combatTargetValidationPending;
        // Contexto espacial de la ruta de combate activa. Debe sobrevivir entre ticks
        // para que PlanPath/Replan y OnNavFail usen el mismo filtro con que TryFight
        // validó el acceso (puesto normal frente a defensa local/daño/tormenta).
        bool combatNavigationGuardContextKnown;
        BlockPos combatNavigationGuardCenter;
        bool combatNavigationLocalContextKnown;
        Vec3d combatNavigationLocalCenter;
        double combatNavigationLocalRadius;
        // EntityId del objetivo terrestre que ya agotó una posición de tiro y está
        // probando el fallback melee validado. Se mantiene solo para ese objetivo.
        long bowMeleeFallbackTargetEntityId;
        // Diagnóstico por transición: permite saber si el guardia vuelve al mismo
        // hostil, cambia de objetivo o pierde repetidamente un objetivo inaccesible.
        long combatDiagnosticTargetEntityId, combatDiagnosticTargetStartedMs;
        long combatTargetScanMissTargetId, combatTargetScanMissSinceMs;
        // Al interrumpir un foco distante por daño real, se conserva ese EntityId para
        // retomarlo después de resolver al atacante cercano si continúa vivo y accesible.
        long deferredCombatTargetEntityId;
        long deferredCombatTargetUntilMs;
        long lastCombatNeuralAttackerChangeMs;
        long lastCombatNeuralAttackerSelectedId;
        long lastCombatNeuralAttackerBaselineId;
        long lastCombatPriorityOutcomeAttackerId;
        long lastCombatPriorityOutcomeCompetitorId;
        long lastCombatPriorityOutcomeMs;
        string combatDiagnosticTargetCode, combatDiagnosticTargetLastPosition;
        string combatDiagnosticTargetLastApproach;
        double combatDiagnosticTargetLastDistance;
        bool bowDrawing;
        long bowTargetEntityId, bowFiringTargetEntityId;
        ItemSlot bowDrawingSlot;
        string bowAimAnimation;
        string offhandItemCode, offhandAnimation;
        bool combatShieldMissingWarned;
        int combatShieldSourceSlotIndex = -1, combatShieldStashSlotIndex = -1;
        bool combatOffhandWasEmpty;
        Vec3d bowFiringStand;
        bool bowFiringUsesStone;
        enum CombatLineOfSightResult
        {
            Blocked,
            Clear,
            HostileIntercepted
        }

        struct CombatPathCacheEntry
        {
            public bool Safe;
            // Separar una política que todavía no ejecutó A* de una búsqueda limitada
            // y de una búsqueda completa que agotó todas las candidatas.
            public bool AStarSearchAttempted;
            public bool AStarSearchComplete;
            // Distingue una ruta A* confirmada cuya ejecución se atascó de los descartes
            // heredados que nunca llegaron a probar navegación. El primero conserva su
            // cooldown breve; el segundo puede revalidarse con el selector actual.
            public bool NavigationExecutionFailed;
            // Un fallo registrado fuera del radio melee se revalida una sola vez al
            // entrar el objetivo en el rango terrestre de 5 bloques.
            public bool MeleeRangeRecheckPending;
            public Vec3d Stand;
            public Vec3d TargetPosition;
            // A* negativo depende del punto de partida. No reutilizarlo si el
            // compañero se desplazó a una zona desde la que el objetivo podría ser accesible.
            public Vec3d SearchOrigin;
            public Vec3d RouteOrigin;
            public List<PathStep> Route;
            public bool RadiusConstrained;
            public int RadiusCenterX, RadiusCenterY, RadiusCenterZ;
            public float GuardRadius;
            // La defensa de tormenta y Escolta también tienen una burbuja móvil/local.
            // Un fallo dentro de esa burbuja no debe reutilizarse como inaccesibilidad global.
            public bool LocalRadiusConstrained;
            public double LocalCenterX, LocalCenterY, LocalCenterZ;
            public double LocalRadius;
            public int FailureCount;
            public long RetryAtMs;
            // Puntos de melee cuya línea de golpe parecía limpia desde el centro de
            // la celda A*, pero siguió bloqueada al llegar el NPC a su posición real.
            // Se excluyen durante una ventana corta para que la búsqueda pruebe otro flanco.
            public List<Vec3d> RejectedMeleeStands;
            public long RejectedMeleeStandsUntilMs;
        }
        // La caché evita repetir A* cada tick, pero ningún fallo se considera permanente:
        // el terreno puede cambiar, el hostil puede moverse y una búsqueda limitada puede
        // no haber agotado todas las conexiones posibles.
        readonly Dictionary<long, CombatPathCacheEntry> combatPathCache =
            new Dictionary<long, CombatPathCacheEntry>();
        // El depósito periódico de 180 s se desactiva: interrumpía los trabajos repetidamente.
        // El temporizador heredado queda solo para diagnóstico/reintentos internos; nunca
        // autoriza por sí mismo una descarga sin presión real de capacidad.
        const float AutoDepositInterval = float.MaxValue;
        float autoDepositTimer = AutoDepositInterval;
        float workDiagTimer;
        bool eating, climbingAnim, swimAnimOn, guardReturning;
        string locoAnim;
        Vec3d locoPrev;
        double locoSpeed;
        readonly List<Vec3d> patrolHistory = new List<Vec3d>();
        CompanionOrder lastOrder;
        CompanionRole lastRole;
        int lastWorkRevision;
        bool orderInit;
        string oneShotCode;
        float oneShotTimer;
        readonly Dictionary<string, float> notifyCd = new Dictionary<string, float>();

        // ---- tala estilo jugador ----
        float chopElapsed, chopNeeded, swingCd, collectTimer, collectScan;
        Vec3d collectCenter;
        // ---- desollar ----
        Entity skinTarget;
        Vec3d skinStand;
        float skinElapsed, skinScan, skinSwing, skinDuration;
        int skinEmptyScanFailures;
        // Solo permite salir del territorio mientras existe un desollado validado.
        // ResetJobKeepNav limpia el estado y habilita el retorno normal al puesto.
        bool guardSkinExcursion;
        // Mantiene el cadáver/progreso cuando una prioridad superior interrumpe
        // temporalmente el desollado. Se limpia solo al terminar/cancelar el trabajo.
        bool skinSuspendedByPriority;
        // Distingue la pausa de una tarea ya reanudada: mientras está suspendida,
        // un fallo A* pertenece a la prioridad superior; una vez reanudada, un fallo
        // de acceso sí puede registrar el cadáver como inaccesible.
        bool skinPriorityTaskResumed;
        // Toda reanudación de un desollado de Guardia/Trabajo debe recalcular su acceso
        // desde la posición actual y volver a comprobar cadáveres apilados antes de mover.
        bool skinAccessNeedsRevalidation;
        float skinResumeAccessRetryTimer;
        int skinResumeAccessFailures;
        // Registro temporal compartido de fallos de acceso a cadáveres.
        // Cada fallo cuenta una vez por comprobación de ruta o bloqueo real, nunca por tick.
        struct CorpseAccessFailure
        {
            public int Attempts;
            public long LastFailureAtMs;
            public long RetryAtMs;
        }
        readonly Dictionary<long, CorpseAccessFailure> badCorpses = new Dictionary<long, CorpseAccessFailure>();
        readonly Dictionary<string, BlockDropItemStack[]> dropCache = new Dictionary<string, BlockDropItemStack[]>();

        // Presupuesto compartido por todo el escaneo de cadáveres apilados; evita
        // que varios cuerpos bloqueados multipliquen el coste máximo de A* en un tick.
        sealed class SkinPathSearchBudget
        {
            public int RemainingExpansions;
        }

        // Emergencia de hambre: sin comida utilizable a 500 de saciedad, suspende el
        // trabajo y espera en el lugar actual. Solo las respuestas defensivas pueden
        // interrumpir este estado; no se guarda ni se calcula una ruta a casa/cama.
        const float HungerEmergencyStart = 500f;
        const float HungerEmergencyResume = 1000f;
        bool hungerBlocked;

        // Despeja vegetación que oculta/bloquea un cadáver, sin talar troncos ni destruir
        // árboles frutales o arbustos productivos.
        float foliageClearCd;

        // ---- hambre y vida ----
        float satLocal = -1, satSynced = -1, satSyncTimer, eatCd, starveCd;
        bool healthAwaitingMedicine, healedItemThisTick;
        double lastHours = -1;
        float hpTracked = -1;

        // ---- peligros y puertas ----
        readonly List<(BlockPos pos, long time)> openedDoors = new List<(BlockPos pos, long time)>();
        bool doorLogged, doorCloseWarned, handLogged;

        // ---- navegación acuática integrada en A* ----
        bool swimming;
        bool waterEscapeActive;
        long waterEscapeStartedAtMs = -1L;
        float waterDryTimer;
        int waterDrySamples;

        // ---- estado visual de tapa de cofre y fallback para contenedores no vanilla ----
        BlockPos lidPos;
        IInventory lidInv;
        IPlayer lidPlayer;
        bool lidInventoryOpenedByWorker, lidManagerOpenedByWorker;

        public CompanionWorker(Entity entity, EntityBehaviorCompanion comp)
        {
            this.entity = entity;
            this.comp = comp;
        }

        /// <summary>Al morir o expirar el contrato: cierra el cofre y suelta el estado.</summary>
        public void Cleanup()
        {
            ReleaseRescueClaim();
            CompleteGuardInterest(false);
            CloseLid();
            SaveWorldAwarenessOnCleanup();
            SaveNavTerrainLearning();
            SaveCoordinatorTerrainLearning();
            ResetAll();
            worldAwareness.Clear();
            worldLearningContextCache.Clear();
            ClearTerrainColumnCaches();
        }

        /// <summary>
        /// Detiene la IA laboral mientras EntityBehaviorMortallyWoundable mantiene al
        /// compañero en agonía. Se cancela el objetivo actual para que, tras el rescate,
        /// el coordinador vuelva a evaluar las tareas desde un estado limpio.
        /// </summary>
        public void EnterKnockout()
        {
            if (knockoutPaused) return;
            MarkKnockoutMemoryPending();
            ReleaseRescueClaim();
            knockoutPaused = true;
            sapi ??= entity.Api as ICoreServerAPI;
            CompleteGuardInterest(false);

            CloseLid();

            // No usar WakeUp() aquí: si el KO sucede mientras duerme, no debe teletransportar
            // al compañero a la posición previa a la cama ni apartarlo del lugar donde cayó.
            if (sleeping)
            {
                sleeping = false;
                sleepReturn = null;
                comp.ClearPersistedSleepState();
                StopAnim("sleep");
            }
            bedTrip = false;
            bedFor = null;
            bedStand = null;
            bedPreparedPath = null;
            bedRetryTimer = 0f;

            ResetAll();
            EntityAgent agent = entity as EntityAgent;
            agent?.Controls.StopAllMovement();
            agent?.ServerControls.StopAllMovement();
            ResetLocomotionAnimations();
            Log("KO: trabajador detenido; navegación, combate y tarea activa suspendidos hasta el rescate");
        }

        void ResetLocomotionAnimations()
        {
            if (!string.IsNullOrEmpty(locoAnim)) entity.AnimManager?.StopAnimation(locoAnim);
            entity.AnimManager?.StopAnimation("walk");
            entity.AnimManager?.StopAnimation("sprint");
            entity.AnimManager?.StopAnimation("climbup");
            entity.AnimManager?.StopAnimation("swim");
            entity.AnimManager?.StopAnimation("swimidle");
            locoAnim = null;
            locoSpeed = 0;
            locoPrev = new Vec3d(entity.Pos.X, entity.Pos.Y, entity.Pos.Z);
            climbingAnim = false;
            swimAnimOn = false;
            swimming = false;
        }

        /// <summary>
        /// Suspende por completo la IA del trabajador mientras el compañero viaja como
        /// pasajero. No toca el asiento ni la montura: TryMount/ TryUnmount del motor
        /// controlan exclusivamente el vínculo y la animación sugerida por el asiento.
        /// </summary>
        public void EnterPassengerMode()
        {
            sapi ??= entity.Api as ICoreServerAPI;
            CompleteGuardInterest(false);
            CloseLid();

            // Igual que en KO: no usar WakeUp(), porque podría teletransportarlo desde
            // la cama al iniciar el viaje. Solo se cancela el estado de sueño local.
            if (sleeping)
            {
                sleeping = false;
                sleepReturn = null;
                comp.ClearPersistedSleepState();
                StopAnim("sleep");
            }
            bedTrip = false;
            bedFor = null;
            bedStand = null;
            bedPreparedPath = null;
            bedRetryTimer = 0f;

            // El pasajero puede llegar nadando al barco. El trabajador deja de recibir
            // ticks al quedar montado, por lo que no tendrá oportunidad de ejecutar
            // EndSwim() después del embarque. Limpiar aquí las poses locomotoras evita
            // que swim/swimidle permanezcan superpuestas a la postura del asiento.
            ResetLocomotionAnimations();

            ResetAll();
            EntityAgent agent = entity as EntityAgent;
            agent?.Controls.StopAllMovement();
            agent?.ServerControls.StopAllMovement();
            Log("Montura: IA de trabajo, combate y navegación suspendida; pasajero pasivo");
        }

        /// <summary>Reinicia el coordinador cuando el jugador desmonta al compañero.</summary>
        public void ExitPassengerMode()
        {
            hpTracked = -1f;
            lastHours = -1;
            RecenterWorldAwarenessAfterPassengerRide();
            TaskCoordinatorResetForSession("desmontar; reevaluar tareas desde cero");
            Log("Montura: pasajero desmontado; la IA normal puede reanudarse");
        }

        /// <summary>Reanuda la IA solo después de que el comportamiento vanilla termina wounded-stand.</summary>
        public void ExitKnockout()
        {
            if (!knockoutPaused) return;

            // EntityBehaviorMortallyWoundable.recover() vanilla solo detiene
            // wounded-idle y wounded-resthead. Sus animaciones aleatorias de agonía
            // (look/spasm/trystand) pueden seguir activas y volver a imponer la pose
            // tumbada después de que wounded-stand haya terminado. Al completar el
            // KO, limpiamos todo el conjunto visual de agonía/recuperación y dejamos
            // que idle mantenga la pose normal de pie.
            string[] knockoutAnimations = {
                "wounded-idle",
                "wounded-resthead",
                "wounded-look",
                "wounded-spasm",
                "wounded-trystand",
                "wounded-stand"
            };
            foreach (string animation in knockoutAnimations)
                entity.AnimManager?.StopAnimation(animation);

            ResetLocomotionAnimations();
            knockoutPaused = false;
            hpTracked = -1f;
            lastHours = -1;
            TaskCoordinatorResetForSession("recuperación tras KO; reevaluar tareas desde cero");
            Log("KO: recuperación completada; se limpiaron animaciones residuales y el coordinador puede volver a asignar tareas");
            CompleteKnockoutPersonalMemory();
            NotifyKnockoutRecovered();
        }

        void Log(string msg)
        {
            sapi?.Logger.Notification("[Companions #" + entity.EntityId + "] " + msg);
        }

        string MyName()
        {
            return entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName ?? "Acompañante";
        }

        /// <summary>Mensaje al dueño con enfriamiento (el nombre del acompañante va siempre como {0}).</summary>
        void Say(string key, float cooldown, params object[] extra)
        {
            TrySay(key, cooldown, extra);
        }

        // Devuelve true solo cuando el mensaje se entregó realmente al jugador.
        // Esta ruta es para avisos funcionales/de estado: nunca se filtran por azar.
        // Los enfriamientos siguen evitando repetir el mismo aviso continuamente.
        bool TrySay(string key, float cooldown, params object[] extra)
        {
            return TrySayCore(key, cooldown, extra);
        }

        // Alias de entrega garantizada para avisos urgentes (tormentas y auxilio).
        bool TrySayCritical(string key, float cooldown, params object[] extra)
        {
            return TrySayCore(key, cooldown, extra);
        }

        // Exception notices are intentionally separate from ordinary dialogue keys:
        // this source package leaves the owner's language JSON files untouched.
        void NotifyTaskRecoveryError(bool skippedTask)
        {
            if (taskErrorNoticeCooldown > 0f || comp?.IsHired != true
                || string.IsNullOrEmpty(comp.OwnerUid)
                || !(sapi?.World?.PlayerByUid(comp.OwnerUid) is IServerPlayer owner)) return;

            // Set the cooldown before host messaging/sound calls: either may throw in
            // a modded environment, but must not cause repeated notices every tick.
            taskErrorNoticeCooldown = 180f;
            string language = owner.LanguageCode ?? string.Empty;
            bool spanish = language.StartsWith("es", StringComparison.OrdinalIgnoreCase);
            string message = skippedTask
                ? (spanish
                    ? MyName() + ": Una tarea ha fallado. La omitiré temporalmente e intentaré continuar con otra actividad."
                    : MyName() + ": A task failed. I will skip it temporarily and try to continue with another activity.")
                : (spanish
                    ? MyName() + ": He detectado un problema temporal. No reiniciaré mi IA; intentaré recuperarme y continuar."
                    : MyName() + ": I detected a temporary problem. I will not reset my AI; I will try to recover and continue.");
            owner.SendMessage(GlobalConstants.GeneralChatGroup, message, EnumChatType.Notification);
            CompanionSounds.Talk(entity, "IdleShort");
        }

        bool TrySayCore(string key, float cooldown, object[] extra)
        {
            if (notifyCd.TryGetValue(key, out float cd) && cd > 0) return false;
            if (comp == null || string.IsNullOrEmpty(comp.OwnerUid)
                || !(sapi?.World?.PlayerByUid(comp.OwnerUid) is IServerPlayer owner)) return false;

            var args = new object[1 + (extra?.Length ?? 0)];
            args[0] = MyName();
            if (extra != null) extra.CopyTo(args, 1);
            owner.SendMessage(GlobalConstants.GeneralChatGroup,
                Lang.GetL(owner.LanguageCode, "companionsmod:" + key, args), EnumChatType.Notification);
            CompanionSounds.Talk(entity, "IdleShort");
            notifyCd[key] = cooldown;
            return true;
        }

        // =====================================================================
        public void Tick(float dt)
        {
            try
            {
                TickInternal(dt);
            }
            catch (Exception ex)
            {
                dtNow = dt;
                TaskCoordinatorHandleException("Tick/global", ex);
                try
                {
                    StopNav();
                    HoldPosition();
                }
                catch (Exception recoveryEx)
                {
                    Log("TASK-DIAG RECOVERY-FAIL: no pude inmovilizar al acompañante tras la excepción: " + recoveryEx);
                }
            }
        }

        void TickInternal(float dt)
        {
            sapi ??= entity.Api as ICoreServerAPI;
            if (sapi == null) return;
            dtNow = dt;
            RenewSharedGuardInterestReservation();
            BeginAutonomyTick();
            if (!entity.Alive)
            {
                CancelStoneCharge();
                if (comp?.IsHired == true)
                    TaskCoordinatorTryClaim(AutonomyIntent.Dead, "entidad muerta; detener toda actividad");
                RecordAutonomyIntent(AutonomyIntent.Dead);
                StopNav();
                return;
            }

            tai ??= entity.GetBehavior<EntityBehaviorTaskAI>();
            if (tai == null)
            {
                CancelStoneCharge();
                logTimer -= dt;
                if (logTimer <= 0) { logTimer = 60; Log("ERROR: la entidad no tiene el comportamiento taskai; no puede caminar."); }
                RecordAutonomyIntent(AutonomyIntent.NoTaskAI);
                return;
            }
            RestorePersistedSleepStateIfNeeded();

            // Primer paso del motor universal: mantiene un mapa semántico/topográfico
            // incremental de los chunks cargados alrededor de cada compañero contratado.
            // Todavía no decide rutas ni altera prioridades laborales.
            TickWorldAwareness();
            TickPendingBowAimShots();
            TickHeldItemResync(dt);

            navStartRetryTimer = Math.Max(0f, navStartRetryTimer - dt);
            attackLogCd -= dt; dangerLogCd -= dt; scanTimer -= dt; actionCd -= dt; idleCd -= dt;
            helpRequestCooldown = Math.Max(0f, helpRequestCooldown - dt);
            ownerDeliveryRetryTimer = Math.Max(0f, ownerDeliveryRetryTimer - dt);
            escortThreatCountCooldown = Math.Max(0f, escortThreatCountCooldown - dt);
            guardThreatEvaluationCooldown = Math.Max(0f, guardThreatEvaluationCooldown - dt);
            offhandScanCd = Math.Max(0f, offhandScanCd - dt);
            bowReloadTimer = Math.Max(0f, bowReloadTimer - dt);
            stoneThrowTimer = Math.Max(0f, stoneThrowTimer - dt);
            // Si otra tarea o el coordinador abandona combate sin pasar por el bloque
            // de tiro, no dejar la animación aim ni el estado aiming enganchados.
            if (stoneCharging && sapi.World.ElapsedMilliseconds - stoneChargeLastTickMs > 500L)
                CancelStoneCharge();
            bowPositionScanCd = Math.Max(0f, bowPositionScanCd - dt);
            combatPathScanCd = Math.Max(0f, combatPathScanCd - dt);
            combatSleepHoldTimer = Math.Max(0f, combatSleepHoldTimer - dt);
            healCd -= dt; blockedUntil -= dt; roamCd -= dt; depositBlockedUntil -= dt; perishScan -= dt;
            healingExceptionRetryTimer = Math.Max(0f, healingExceptionRetryTimer - dt);
            bedRetryTimer = Math.Max(0, bedRetryTimer - dt);
            healthRetreatRetry = Math.Max(0, healthRetreatRetry - dt);
            foliageClearCd = Math.Max(0, foliageClearCd - dt);
            guardPostCombatPause = Math.Max(0, guardPostCombatPause - dt);
            guardWaypointPause = Math.Max(0, guardWaypointPause - dt);
            guardInterestScan -= dt;
            guardReturnRetry = Math.Max(0, guardReturnRetry - dt);
            guardExploreReturnRetry = Math.Max(0f, guardExploreReturnRetry - dt);
            if (notifyCd.Count > 0)
                foreach (string k in new List<string>(notifyCd.Keys)) notifyCd[k] -= dt;
            TryFlushPendingPlantWorkNotices();
            if (oneShotTimer > 0 && (oneShotTimer -= dt) <= 0 && oneShotCode != null) { StopAnim(oneShotCode); oneShotCode = null; }
            if (jumpTimer > 0 && (jumpTimer -= dt) <= 0) SetJump(false);

            // Procesa los cambios de orden/función ANTES de navegación.
            // Una orden nueva cancela cualquier recuperación anterior antes de iniciar
            // la navegación correspondiente al nuevo rol u orden.
            if (comp.IsHired)
            {
                CompanionRole earlyRole = comp.Role;
                CompanionOrder earlyOrder = comp.Order;
                int workRevision = comp.WorkRevision;
                if (!orderInit)
                {
                    orderInit = true;
                    lastOrder = earlyOrder;
                    lastRole = earlyRole;
                    lastWorkRevision = workRevision;
                }
                else if ((earlyOrder == CompanionOrder.Work && lastOrder != CompanionOrder.Work)
                    || earlyRole != lastRole || workRevision != lastWorkRevision)
                {
                    Log("cambio explícito de sesión de trabajo detectado: rol=" + lastRole + "→" + earlyRole
                        + "; orden=" + lastOrder + "→" + earlyOrder
                        + "; revisión=" + lastWorkRevision + "→" + workRevision);
                    // Cada pulsación explícita de rol/orden inicia una sesión de trabajo
                    // limpia, incluso si el jugador vuelve a seleccionar el mismo rol.
                    ResumeWork();
                }
                lastOrder = earlyOrder;
                lastRole = earlyRole;
                lastWorkRevision = workRevision;
            }

            WatchNavigation(dt);
            UpdateLocomotionAnim(dt);
            TickArmorSteps(dt);

            if (stuck)
            {
                stuck = false;
                if (!sleeping)
                {
                    navigating = false;
                    HandleStuck();
                    idleCd = 2;
                    roamCd = 2;
                }
            }

            // El motor central resuelve primero emergencias ambientales que no pueden
            // esperar a la evaluación médica, de combate o de las tareas del rol.
            if (TickSurvivalMotor(dt, SurvivalMotorPhase.Water, comp.Role, comp.Order,
                false, false)) return;

            // Sin contratar: recorre libremente toda la zona (y huye de hostiles)
            if (!comp.IsHired)
            {
                if (job != Job.None || sleeping || fighting || retreating) ResetAll();
                if (TickSurvivalMotor(dt, SurvivalMotorPhase.Unhired, comp.Role, comp.Order,
                    false, false)) return;
                if (TryGreet(dt))
                {
                    RecordAutonomyIntent(AutonomyIntent.Greeting);
                    return;
                }
                RecordAutonomyIntent(AutonomyIntent.UnhiredRoam);
                DoRoam();
                return;
            }

            CompanionRole role = comp.Role;
            CompanionOrder order = comp.Order;
            bool escortMode = role == CompanionRole.Guardian && comp.GuardianMode == CompanionGuardianMode.Escort;
            TickEscortSeparationWarning(escortMode, dt);
            bool recollectionCloseDefense = CompanionRoleRules.SupportsCloseWorkDefense(role)
                && order == CompanionOrder.Work && comp.RecollectionCloseDefense;

            bool hadFoodBeforeHungerTick = HasFood();
            TickHunger(dt);
            // Sin comida utilizable, 500 de saciedad activa una pausa de supervivencia.
            // La pausa se mantiene aunque el jugador reponga alimento: primero debe
            // comer y recuperar 1000 de saciedad para volver a aceptar trabajo.
            if (!hungerBlocked && satLocal >= 0f && satLocal <= HungerEmergencyStart && !HasFood())
            {
                hungerBlocked = true;
                eating = false;
                Log("emergencia por hambre: llegué a 500 de saciedad sin comida; suspendo mi profesión y permaneceré aquí");
                Say("msg-food-stop-work", 90f);
                if (TaskCoordinatorTryClaim(AutonomyIntent.HungerRecovery, "saciedad <= 500 sin comida utilizable"))
                    RecordAutonomyIntent(AutonomyIntent.HungerRecovery);
            }
            // Si el dueño acaba de introducir comida, no conservamos el cooldown de
            // un intento anterior que terminó sin alimentos: debe comer antes de trabajar.
            if (!hadFoodBeforeHungerTick && HasFood()
                && satLocal < EntityBehaviorCompanion.MaxSaturation * SurvivalNeedsStartFraction)
            {
                eating = true;
                eatCd = 0;
            }
            TickSurvivalMotor(dt, SurvivalMotorPhase.MedicalCare, role, order,
                escortMode, recollectionCloseDefense);
            CheckPerishables();
            CheckGearHints(dt);
            MaintainOffhandItem();
            if (comp.HomePos == null) Say("msg-need-home", 120); // hasta que le fijes un hogar

            // Un solo motor ordena retirada médica, tormenta, combate/huida, auxilio
            // y recuperación asistida. Los módulos especializados conservan sus reglas
            // y sus motores de ejecución; aquí solo se coordina la decisión y prioridad.
            if (TickSurvivalMotor(dt, SurvivalMotorPhase.HiredCritical, role, order,
                escortMode, recollectionCloseDefense)) return;

            // Después de una huida normal, volver primero al punto donde se interrumpió
            // Corte de hierba. No iniciar una búsqueda nueva desde el lugar al que escapó.
            if (role == CompanionRole.Harvester && order == CompanionOrder.Work)
            {
                try
                {
                    if (TickGrassWorkReturnAfterFlee()) return;
                }
                catch (Exception ex)
                {
                    // GrassWorkReturn runs before the general coordinated-work dispatcher.
                    // Attribute its exception explicitly so only HarvesterWork is skipped.
                    TaskCoordinatorHandleException("GrassWorkReturn", ex);
                    try
                    {
                        StopNav();
                        HoldPosition();
                    }
                    catch (Exception recoveryEx)
                    {
                        Log("TASK-DIAG RECOVERY-FAIL: no pude detener la navegación tras el fallo de GrassWorkReturn: "
                            + recoveryEx.Message);
                    }
                    return;
                }
            }

            // Conversación ambiental solo fuera de combate/peligro.
            TickCompanionDialogue(dt);

            // Emergencia por hambre: no busca alimento silvestre ni abandona el lugar actual.
            // Combate/huida ya tuvieron oportunidad de reclamar; si no hay peligro,
            // conserva la pausa hasta recuperar suficiente saciedad.
            if (hungerBlocked)
            {
                if (!TaskCoordinatorTryClaim(AutonomyIntent.HungerRecovery,
                    "saciedad <= 500 sin comida utilizable")) return;
                RecordAutonomyIntent(AutonomyIntent.HungerRecovery);
                TickFoodBlocked();
                if (!hungerBlocked)
                    TaskCoordinatorComplete(AutonomyIntent.HungerRecovery, "saciedad recuperada por encima de 1000");
                return;
            }

            // Comer obtiene su turno antes de reanudar la profesión.
            bool eatingActionReady = eating && satLocal >= 0
                && satLocal < EntityBehaviorCompanion.MaxSaturation * SurvivalNeedsStartFraction && HasFood();
            if (eatingActionReady
                && TaskCoordinatorTryClaim(AutonomyIntent.Eating, "comer antes de reanudar la profesión"))
            {
                if (TickEatingIfNeeded())
                {
                    RecordAutonomyIntent(AutonomyIntent.Eating);
                    return;
                }
                TaskCoordinatorComplete(AutonomyIntent.Eating, "ya no se requiere comer");
            }

            // El guardián puede haberse alejado para conseguir comida. Una vez satisfecha
            // esa necesidad, vuelve a su zona antes de reanudar la patrulla.
            if (role == CompanionRole.Guardian && comp.GuardianMode == CompanionGuardianMode.Guard
                && order != CompanionOrder.Follow && order != CompanionOrder.Pause
                && !(bedTrip || sleeping) && !guardVisitActive
                && !(guardExploreActive && guardWaypoint != null)
                && ReturnGuardToZone())
            {
                return;
            }

            // diagnóstico de por qué no duerme (cada 30 s de noche)
            if (IsNight() && !sleeping && order != CompanionOrder.Follow && !escortMode)
            {
                if (comp.BedPos == null) { LogCd("sleep", 30f, "no duerme: sin cama asignada"); Say("msg-no-bed-hint", 900); }
                else if (bedRetryTimer > 0) LogCd("sleep", 30f, "no duerme: volveré a buscar un acceso a la cama en " + bedRetryTimer.ToString("0") + " s");
                else if (order == CompanionOrder.Pause) LogCd("sleep", 30f, "no duerme: tengo la orden Pausa; solo duermo con la orden Continuar");
            }

            // 3. Órdenes del dueño
            if (order == CompanionOrder.Pause)
            {
                if (!TaskCoordinatorTryClaim(AutonomyIntent.ManualPause, "orden explícita de pausa")) return;
                RecordAutonomyIntent(AutonomyIntent.ManualPause);
                if (sleeping) WakeUp();
                if (bedTrip)
                {
                    StopNav();
                    bedTrip = false;
                    bedFor = null;
                    bedStand = null;
                    bedPreparedPath = null;
                    bedRetryTimer = 0;
                }
                HoldPosition();
                return;
            }
            if (order == CompanionOrder.Follow && !escortMode)
            {
                if (!TaskCoordinatorTryClaim(AutonomyIntent.FollowOwner, "orden explícita de seguir al dueño")) return;
                RecordAutonomyIntent(AutonomyIntent.FollowOwner);
                if (sleeping) WakeUp();
                if (bedTrip)
                {
                    StopNav();
                    bedTrip = false;
                    bedFor = null;
                    bedStand = null;
                    bedPreparedPath = null;
                    bedRetryTimer = 0;
                }
                guardPostCombatPause = 0; // nunca retrasar el regreso al dueño por la pausa de patrulla
                guardReturning = false;
                // Follow normal no recoge cadáveres ni ejecuta tareas de trabajo.
                // La defensa reactiva y la curación ya se evaluaron en HiredCritical.
                DoFollow();
                return;
            }

            // La modalidad Escolta usa la misma navegación de seguimiento existente,
            // pero su protección se gestiona arriba mediante TryFight().
            if (role == CompanionRole.Guardian && comp.GuardianMode == CompanionGuardianMode.Escort)
            {
                // Mantener el desollado ya iniciado; solo después se solicita retomar
                // la escolta, conservando la excepción de cadáveres cercanos.
                if (job == Job.Skin && TryRunCoordinatedSkin("modo Escolta", true)) return;
                if (!TaskCoordinatorTryClaim(AutonomyIntent.EscortOwner, "orden explícita de escolta")) return;
                RecordAutonomyIntent(AutonomyIntent.EscortOwner);
                if (sleeping) WakeUp();
                if (bedTrip)
                {
                    StopNav();
                    bedTrip = false;
                    bedFor = null;
                    bedStand = null;
                    bedPreparedPath = null;
                    bedRetryTimer = 0;
                }
                guardPostCombatPause = 0;
                guardReturning = false;
                if (TryRunCoordinatedSkin("modo Escolta", true)) return;
                DoFollow(escortMode: true);
                return;
            }

            // Guardia mantiene la respuesta inmediata tras despejar amenazas.
            if (role == CompanionRole.Guardian) guardPostCombatPause = 0f;

            // Todas las tareas ordinarias pasan por el mismo coordinador: desollado,
            // entrega, depósito, curiosidad y trabajo específico de la profesión.
            try
            {
                TickCoordinatedWork(role, order);
            }
            catch (Exception ex)
            {
                TaskCoordinatorHandleException("TickCoordinatedWork", ex);
                try
                {
                    StopNav();
                    HoldPosition();
                }
                catch (Exception recoveryEx)
                {
                    Log("TASK-DIAG RECOVERY-FAIL: no pude detener la navegación tras el fallo laboral: "
                        + recoveryEx.Message);
                }
            }
            return;
        }

        // Diagnóstico ligero para los dos trabajos vegetales integrados con World Awareness.
        // Permite distinguir depósito, fase, navegación, escaneo y temporizadores en logs.
        void LogWorkDiagnostic(CompanionRole role, CompanionOrder order)
        {
            bool track = order == CompanionOrder.Work && role == CompanionRole.Harvester;
            if (!track)
            {
                workDiagTimer = 0f;
                return;
            }

            workDiagTimer -= dtNow;
            if (workDiagTimer > 0f) return;
            workDiagTimer = 15f;

            string target = recollectionPos?.ToString() ?? "-";
            string mapProgress = (plantWorkSearchCursor + "/" + (plantWorkSearchColumns?.Count ?? 0));
            string deferredProgress = (plantWorkDeferredCursor + "/" + (plantWorkDeferredColumns?.Count ?? 0));
            string depositClock = autoDepositTimer >= 100000f ? "desactivado" : autoDepositTimer.ToString("0.0");
            Log("diagnóstico trabajo: rol=" + role
                + "; job=" + job
                + "; objetivo=" + target
                + "; nav=" + navigating
                + "; stand=" + (jobStand?.ToString() ?? "-")
                + "; standReached=" + (jobStand != null && Reached(jobStand, 1.6, 2.5))
                + "; plantPhase=" + plantWorkPhase + "/" + plantWorkKind
                + "; plantRetries=" + plantWorkRetries
                + "; plantMapCursor=" + mapProgress
                + "; plantDeferred=" + deferredProgress
                + "; plantNoProgress=" + plantWorkNoProgress.ToString("0.0")
                + "; startNodeFail=" + navStartFailCount
                + "; startNodeRetry=" + navStartRetryTimer.ToString("0.0")
                + "; lastPlanNoStart=" + lastPlanNoStart
                + "; depositing=" + depositing + "/" + depPhase
                + "; depTimer=" + depTimer.ToString("0.0")
                + "; depositBlocked=" + depositBlockedUntil.ToString("0.0")
                + "; storageOverflowPending=" + HasStorageOverflowPending()
                + "; completionPending=" + plantWorkCompletionDepositPending
                + "; completionKind=" + (plantWorkCompletionKind == PlantWorkKind.None ? "-" : plantWorkCompletionKind.ToString())
                + "; completionPartial=" + plantWorkCompletionWasPartial
                + "; completionDifferentChest=" + plantWorkCompletionNeedsDifferentChest
                + "; completionReported=" + plantWorkCompletionReported
                + "; depositRetryLegacy=" + depositClock
                + "; scan=" + scanTimer.ToString("0.0")
                + "; actionCd=" + actionCd.ToString("0.0")
                + "; grassCutPending=" + grassCutPending
                + "; grassCutRemaining=" + grassCutRemaining.ToString("0.0")
                + "; mapScan=" + worldAwareness.ScanProgress.ToString("0.00")
                + "; pos=" + entity.Pos.AsBlockPos);
        }

        // =====================================================================
        // Elegir la herramienta / arma adecuada entre todo lo que lleva
        // =====================================================================
        IEnumerable<ItemSlot> ToolCandidates()
        {
            InventoryGeneric inv = comp.GearInventory;
            for (int i = 0; i < CompanionGear.HotbarCount; i++) yield return inv[CompanionGear.HotbarStart + i];
            int cap = CompanionGear.StorageCapacity(inv);
            for (int i = 0; i < cap; i++) yield return inv[CompanionGear.StorageStart + i];
        }

        /// <summary>
        /// Selector central de herramientas: descarta objetos rotos, prioriza tier y,
        /// dentro del mismo tier, conserva la herramienta con mayor durabilidad restante.
        /// Todos los trabajos consultan este selector en vez de mantener inventarios paralelos.
        /// </summary>
        int RemainingDurability(ItemStack stack)
        {
            if (stack?.Collectible == null) return 0;
            try
            {
                // Los objetos sin durabilidad son equipo válido, no objetos rotos.
                // Se les asigna el máximo para que no queden excluidos ni pierdan
                // frente a herramientas idénticas que sí se desgastan.
                int maxDurability = stack.Collectible.GetMaxDurability(stack);
                if (maxDurability <= 0) return int.MaxValue;
                return Math.Max(0, stack.Collectible.GetRemainingDurability(stack));
            }
            catch
            {
                // Si un objeto modded no implementa la consulta estándar, no lo
                // declaramos roto por falta de información.
                return int.MaxValue;
            }
        }

        bool IsBrokenEquipment(ItemStack stack)
        {
            if (stack?.Collectible == null) return false;
            try
            {
                return stack.Collectible.GetMaxDurability(stack) > 0
                    && RemainingDurability(stack) <= 0;
            }
            catch { return false; }
        }

        // Memoria de la última herramienta/arma elegida por tipo de trabajo. Con el mismo tier (o el
        // mismo poder de ataque) la elección anterior se mantiene: el criterio de "más durabilidad
        // restante" hacía alternar hierro y hierro meteórico en cada bloque, porque el que se usa
        // pierde durabilidad y pasa a ser el peor, equipando y desequipando sin parar.
        readonly Dictionary<string, string> stableEquipmentChoice = new Dictionary<string, string>();

        /// <summary>
        /// Entre candidatos empatados devuelve el elegido la vez anterior si sigue disponible; si no,
        /// el de más durabilidad, y lo recuerda. Solo cambia de elección cuando deja de estar empatado
        /// (otro tier/poder superior) o la anterior se rompe o desaparece.
        /// </summary>
        ItemSlot PickStableEquipment(string key, List<ItemSlot> tied)
        {
            if (tied == null || tied.Count == 0) return null;

            // Si la elección anterior sigue disponible y continúa empatada por tier/poder,
            // se conserva incluso si está en almacenamiento. La presencia de otra candidata
            // equivalente en la hotbar no justifica cambiar entre hierro y meteórico.
            if (stableEquipmentChoice.TryGetValue(key, out string rememberedCode) && rememberedCode != null)
            {
                foreach (ItemSlot sl in tied)
                {
                    if (sl.Itemstack?.Collectible?.Code?.ToString() == rememberedCode)
                        return sl;
                }
            }

            // Solo al desaparecer/romperse la elección anterior se prefiere una candidata
            // equivalente que ya esté en la hotbar, para evitar movimientos innecesarios.
            foreach (ItemSlot sl in tied)
            {
                if (!IsHotbarSlot(sl)) continue;
                stableEquipmentChoice[key] = sl.Itemstack?.Collectible?.Code?.ToString();
                return sl;
            }

            ItemSlot best = null;
            int bestDurability = -1;
            foreach (ItemSlot sl in tied)
            {
                int d = RemainingDurability(sl.Itemstack);
                if (d > bestDurability) { best = sl; bestDurability = d; }
            }
            stableEquipmentChoice[key] = best?.Itemstack?.Collectible?.Code?.ToString();
            return best;
        }

        bool IsHotbarSlot(ItemSlot slot)
        {
            InventoryGeneric inv = comp?.GearInventory;
            if (inv == null || slot == null) return false;
            for (int i = 0; i < CompanionGear.HotbarCount; i++)
                if (ReferenceEquals(inv[CompanionGear.HotbarStart + i], slot)) return true;
            return false;
        }

        ItemSlot FindToolSlot(params EnumTool[] tools)
        {
            var tied = new List<ItemSlot>();
            int bestTier = int.MinValue;
            foreach (ItemSlot sl in ToolCandidates())
            {
                ItemStack stack = sl?.Itemstack;
                CollectibleObject c = stack?.Collectible;
                EnumTool? candidateTool = CompanionCompat.ToolOf(c, sl);
                if (candidateTool == null || Array.IndexOf(tools, candidateTool.Value) < 0) continue;
                if (RemainingDurability(stack) <= 0) continue;
                int tier = CompanionCompat.ToolTier(c, sl);
                if (tier > bestTier) { bestTier = tier; tied.Clear(); }
                if (tier == bestTier) tied.Add(sl);
            }
            return PickStableEquipment("tool:" + string.Join("|", tools), tied);
        }

        /// <summary>Coloca el objeto en la hotbar (la ranura que le corresponde) si estaba en la mochila.</summary>
        ItemSlot EnsureInHotbar(ItemSlot src)
        {
            if (src?.Itemstack == null) return src;
            InventoryGeneric inv = comp.GearInventory;

            for (int i = 0; i < CompanionGear.HotbarCount; i++)
                if (ReferenceEquals(inv[CompanionGear.HotbarStart + i], src)) return src; // ya está en la hotbar

            string what = src.Itemstack.Collectible.Code?.ToString();

            // hueco libre
            for (int i = 0; i < CompanionGear.HotbarCount; i++)
            {
                ItemSlot h = inv[CompanionGear.HotbarStart + i];
                if (h.Itemstack != null) continue;
                h.Itemstack = src.Itemstack;
                src.Itemstack = null;
                h.MarkDirty(); src.MarkDirty();
                Log("equipa " + what + " en la hotbar (ranura " + (i + 1) + ")");
                return h;
            }

            // Hotbar llena: solo desplaza un objeto roto o una herramienta del mismo
            // tipo que sea estrictamente peor. Nunca sacrifica otra herramienta útil.
            EnumTool? wanted = CompanionCompat.ToolOf(src.Itemstack.Collectible, src);
            int replacementIndex = -1;
            int lowestTier = int.MaxValue;
            int lowestDurability = int.MaxValue;
            int sourceTier = wanted != null ? CompanionCompat.ToolTier(src.Itemstack.Collectible, src) : int.MinValue;
            bool sourceIsMeleeWeapon = wanted == null && !CompanionGear.IsBowItem(src.Itemstack.Collectible)
                && (CompanionCompat.AttackPower(src.Itemstack) > 0.5f
                    || CompanionCompat.IsConfiguredWeapon(src.Itemstack.Collectible));
            float sourceAttackPower = sourceIsMeleeWeapon ? CompanionCompat.AttackPower(src.Itemstack) : 0f;
            float weakestWeaponPower = float.MaxValue;
            for (int i = 0; i < CompanionGear.HotbarCount; i++)
            {
                ItemSlot h = inv[CompanionGear.HotbarStart + i];
                ItemStack current = h.Itemstack;
                if (current == null) { replacementIndex = i; break; }
                CollectibleObject currentCollectible = current.Collectible;
                bool currentIsToolOrWeapon = CompanionCompat.ToolOf(currentCollectible, h) != null
                    || CompanionGear.IsBowItem(currentCollectible)
                    || currentCollectible != null && (CompanionCompat.AttackPower(current) > 0.5f
                        || CompanionCompat.IsConfiguredWeapon(currentCollectible));

                // Primero se prefiere retirar equipo realmente roto, sin importar su tipo.
                if (currentIsToolOrWeapon && IsBrokenEquipment(current))
                {
                    replacementIndex = i;
                    break;
                }

                // Si no hay equipo roto, solo se reemplaza una herramienta del mismo
                // tipo que sea objetivamente inferior a la seleccionada para este trabajo.
                // Las armas solo se desplazan por otra arma cuerpo a cuerpo con más ataque.
                // Esta comparación es independiente de EnumTool: muchas espadas no son herramientas.
                // No se sacrifica un arco, una herramienta ni un arma equivalente para hacer sitio.
                bool currentIsMeleeWeapon = CompanionCompat.ToolOf(currentCollectible, h) == null
                    && !CompanionGear.IsBowItem(currentCollectible)
                    && (CompanionCompat.AttackPower(current) > 0.5f
                        || CompanionCompat.IsConfiguredWeapon(currentCollectible));
                if (sourceIsMeleeWeapon && currentIsMeleeWeapon)
                {
                    float currentAttackPower = CompanionCompat.AttackPower(current);
                    if (currentAttackPower + 0.001f < sourceAttackPower
                        && currentAttackPower < weakestWeaponPower)
                    {
                        replacementIndex = i;
                        weakestWeaponPower = currentAttackPower;
                    }
                }

                bool sameTool = wanted != null && CompanionCompat.ToolOf(currentCollectible, h) == wanted;
                if (!sameTool) continue;
                int currentTier = CompanionCompat.ToolTier(currentCollectible, h);
                int currentDurability = RemainingDurability(current);
                // Solo un tier estrictamente inferior se desplaza: con el mismo tier ya no se cambia
                // por una durabilidad algo mayor (provocaba equipar/desequipar sin fin).
                bool inferior = currentTier < sourceTier;
                if (inferior && (currentTier < lowestTier
                    || currentTier == lowestTier && currentDurability < lowestDurability))
                {
                    replacementIndex = i;
                    lowestTier = currentTier;
                    lowestDurability = currentDurability;
                }
            }

            // No hay un motivo objetivo para desplazar otro objeto: la herramienta/arma
            // puede seguir usándose desde su ranura de almacenamiento (SetHeld copia su
            // stack visual), pero no expulsamos equipo equivalente ni de otra categoría.
            if (replacementIndex < 0)
            {
                LogCd("hotbar-full-retain-" + what, 60f,
                    "mantengo " + what + " en almacenamiento: la hotbar está llena y no hay equipo roto ni inferior que deba sustituir");
                return src;
            }

            ItemSlot replacement = inv[CompanionGear.HotbarStart + replacementIndex];
            ItemStack displaced = replacement.Itemstack;
            replacement.Itemstack = src.Itemstack;
            src.Itemstack = displaced;
            replacement.MarkDirty(); src.MarkDirty();
            Log("equipa " + what + " en la hotbar y conserva el objeto desplazado en almacenamiento (ranura " + (replacementIndex + 1) + ")");
            return replacement;
        }

        /// <summary>Guadaña siempre antes que cuchillo para cortar césped; el cuchillo es respaldo.</summary>
        ItemSlot FindGrassToolSlot()
        {
            ItemSlot scythe = FindToolSlot(EnumTool.Scythe);
            return scythe ?? FindToolSlot(EnumTool.Knife);
        }

        ItemSlot UseGrassTool()
        {
            return EnsureInHotbar(FindGrassToolSlot());
        }


        /// <summary>Busca la herramienta y la pasa a la hotbar para usarla.</summary>
        ItemSlot UseTool(params EnumTool[] tools)
        {
            return EnsureInHotbar(FindToolSlot(tools));
        }

        /// <summary>
        /// El arma con más poder de ataque de todo lo que lleva. A igual poder se mantiene la última
        /// elegida (misma razón que en FindToolSlot: evitar alternar hierro y hierro meteórico).
        /// </summary>
        ItemSlot FindWeaponSlot()
        {
            var tied = new List<ItemSlot>();
            float bestAp = 0.5f;
            foreach (ItemSlot sl in ToolCandidates())
            {
                ItemStack st = sl.Itemstack;
                if (st?.Collectible == null || CompanionGear.IsBagItem(st.Collectible)) continue;
                if (CompanionGear.IsBowItem(st.Collectible)) continue;
                if (RemainingDurability(st) <= 0) continue;
                float ap = CompanionCompat.AttackPower(st);
                if (ap <= 0.5f) continue;
                if (ap > bestAp + 0.001f) { bestAp = ap; tied.Clear(); }
                if (Math.Abs(ap - bestAp) <= 0.001f) tied.Add(sl);
            }
            return PickStableEquipment("weapon", tied);
        }

        // =====================================================================
        // Sin contratar: al detectar a un jugador se le acerca y le propone el trato por el chat
        // =====================================================================
        /// <summary>Borra lo que había descartado y los temporizadores: vuelve a buscar trabajo enseguida.</summary>
        void ResumeWork()
        {
            // Una nueva orden explícita inicia otra pasada, salvo que aún haya una
            // descarga pendiente: esa carga debe terminar de guardarse primero.
            if (!plantWorkCompletionDepositPending) ResetPlantWorkCompletionState();
            ClearGrassWorkReturnAfterFlee();
            recollectionDefenseFleeRequested = false;
            recollectionDefenseFleeHoldTimer = 0f;
            recollectionDefenseRetreatCooldown = 0f;
            recollectionDefenseRetreatUnavailableUntilMs = 0L;
            // Volver a seleccionar Guardia/Trabajo puede incrementar WorkRevision
            // (por ejemplo, al cambiar el radio). No debe borrar una excursión vertical
            // que todavía necesita regresar a su ancla segura. Solo se conserva cuando
            // el rol y la orden siguen siendo exactamente Guardian/Work.
            bool preserveGuardExploration = comp != null
                && lastRole == CompanionRole.Guardian
                && comp.Role == CompanionRole.Guardian
                && lastOrder == CompanionOrder.Work
                && comp.Order == CompanionOrder.Work
                && (guardExploreActive || guardExploreReturnStack.Count > 0);
            // Una orden/función nueva cancela también cualquier tensado de arco anterior:
            // no debe quedar bowaim ni una mano ocupada al pasar de Guardia a Escolta,
            // Pausa, Seguirme u otro trabajo.
            CancelBowDraw();
            CancelStoneCharge();
            bowReloadTimer = 0;
            stoneThrowTimer = 0;
            combatTargetScanMissTargetId = 0L;
            combatTargetScanMissSinceMs = 0L;
            fighting = false;
            SetHeld(null);

            // Un cambio de Escolta/Pausa a Trabajo no debe heredar una ruta, una
            // alarma de atasco ni una animación de escalada/nado iniciada por la orden anterior.
            if (tai != null) tai.PathTraverser.Stop();
            navigating = false;
            stuck = false;
            failRequested = false;
            directMode = false;
            navTarget = null;
            navAge = progTimer = noProgress = 0;
            ClearPathState();
            if (climbingAnim) StopWalkAnim();
            if (jumpTimer > 0) { jumpTimer = 0; SetJump(false); }
            if (!entity.Swimming && !entity.FeetInLiquid && (swimming || waterEscapeActive))
                EndSwim();

            bad.Clear();
            badCorpses.Clear();
            noPathTarget = null;
            noPathUntilMs = 0;
            pathFailStreak = 0;
            replans = 0;
            blockedCells.Clear();
            scanTimer = 0; idleCd = 0; roamCd = 0; skinScan = 0; skinEmptyScanFailures = 0;
            blockedUntil = 0; depositBlockedUntil = 0;
            guardPostCombatPause = 0; guardWaypointPause = 0;
            if (preserveGuardExploration)
            {
                // Marcar el conector interrumpido antes de limpiar el waypoint; así no
                // vuelve a seleccionarse inmediatamente al regresar al ancla.
                CompleteGuardInterest(false);
            }
            else if (guardWaypointInterest != null)
            {
                // Al cambiar de rol/orden, libera también la reserva compartida.
                CompleteGuardInterest(false);
            }
            guardWaypoint = null;
            guardWaypointInterest = null;
            if (preserveGuardExploration)
            {
                // El tramo actual se interrumpió por la actualización de la orden;
                // regresa al último ancla conocido antes de descubrir otra conexión.
                guardExploreActive = guardExploreReturnStack.Count > 0;
                guardExploreReturning = guardExploreReturnStack.Count > 0;
                guardExploreReturnRetry = 0f;
                guardExploreReturnFailures = 0;
                guardExploreNoNavElapsed = 0f;
                ResetGuardExplorationProgressWatch();
                SaveGuardExplorationMemory();
            }
            else
            {
                guardInterestVisited.Clear();
                ResetGuardExploration(false);
            }
            guardReturnRetry = 0; guardReturning = false;
            CancelGuardVisit(false);
            guardVisitResumePatrol = false;
            guardThreatRetreating = false;
            guardThreatEntityId = 0;
            guardThreatRetreatUnavailableEntityId = 0L;
            guardThreatRetreatUnavailableUntilMs = 0L;
            guardVisitTimer = -1f;
            ResetJob();
            // TaskCoordinatorResetForSession cierra centralmente cualquier interacción
            // física de depósito y conserva la carga/overflow pendiente.
            TaskCoordinatorResetForSession("nueva sesión de rol/orden");
            Log(preserveGuardExploration
                ? "retoma el trabajo como Guardian; conservo la memoria de exploración y regreso al último punto seguro"
                : "retoma el trabajo como " + comp.Role + " (estado de navegación y memoria temporal reiniciados)");
        }

        void LogCd(string key, float cooldown, string msg)
        {
            key = "log:" + key;
            if (notifyCd.TryGetValue(key, out float cd) && cd > 0) return;
            notifyCd[key] = cooldown;
            Log(msg);
        }

        string greetUid;
        int greetStep;
        float greetTimer;
        List<string> greetLines;

        bool HasGreeted(string uid)
        {
            string[] list = entity.Attributes.GetString("companion:greeted", "").Split(',');
            return Array.IndexOf(list, uid) >= 0;
        }

        void MarkGreeted(string uid)
        {
            string cur = entity.Attributes.GetString("companion:greeted", "");
            if (HasGreeted(uid)) return;
            entity.Attributes.SetString("companion:greeted", cur.Length > 0 ? cur + "," + uid : uid);
        }

        List<string> LoadGreetLines(string lang)
        {
            int v = entity.Attributes.GetInt("companion:dialog", 0);
            if (v <= 0 || v > 5)
            {
                v = rand.Next(1, 6);
                entity.Attributes.SetInt("companion:dialog", v);
            }

            var list = new List<string>();
            for (int n = 1; n <= 8; n++)
            {
                string key = "companionsmod:npc-v" + v + "-l" + n;
                string t = Lang.GetL(lang, key, EntityBehaviorCompanion.HireCostGears, EntityBehaviorCompanion.HireMonths);
                if (string.IsNullOrEmpty(t) || t == key || t.Contains("npc-v")) break;
                list.Add(t);
            }
            return list;
        }

        bool TryGreet(float dt)
        {
            var modSys = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
            IServerPlayer sp;

            if (greetUid != null) sp = sapi.World.PlayerByUid(greetUid) as IServerPlayer;
            else
            {
                sp = sapi.World.NearestPlayer(entity.Pos.X, entity.Pos.Y, entity.Pos.Z) as IServerPlayer;
                if (sp?.Entity == null) return false;
                double d0 = entity.Pos.XYZ.DistanceTo(sp.Entity.Pos.XYZ);
                if (d0 > 22 || HasGreeted(sp.PlayerUID) || modSys.PlayerAtCompanionLimit(sp.PlayerUID)) return false;

                greetUid = sp.PlayerUID;
                greetStep = 0;
                greetTimer = 0.6f;
                greetLines = null;
                Log("detecta a " + sp.PlayerName + "; se acerca a saludar");
            }

            if (sp?.Entity == null || modSys.PlayerAtCompanionLimit(greetUid))
            {
                greetUid = null;
                greetLines = null;
                return false;
            }

            double d = entity.Pos.XYZ.DistanceTo(sp.Entity.Pos.XYZ);
            if (d > 40)
            {
                greetUid = null;
                greetLines = null;
                StopNav();
                return false;
            } // el jugador se fue lejos

            if (d > 4.5)
            {
                GoTo(sp.Entity.Pos.XYZ, d > 12 ? 0.05f : 0.04f, 3.0f, 1.5);
                return true;
            }

            StopNav();
            FaceTowards(sp.Entity.Pos.X, sp.Entity.Pos.Z);
            greetLines ??= LoadGreetLines(sp.LanguageCode);

            greetTimer -= dt;
            if (greetTimer > 0) return true;

            if (greetStep < greetLines.Count)
            {
                string line = greetLines[greetStep];
                sp.SendMessage(GlobalConstants.GeneralChatGroup, MyName() + ": «" + line + "»", EnumChatType.OthersMessage);
                CompanionSounds.Talk(entity, greetStep == 0 ? "Meet" : "Idle");
                greetStep++;
                greetTimer = Math.Min(6.5f, 2.2f + line.Length * 0.035f); // da tiempo a leer cada línea
            }
            else
            {
                sp.SendMessage(GlobalConstants.GeneralChatGroup,
                    Lang.GetL(sp.LanguageCode, "companionsmod:npc-hint"), EnumChatType.Notification);
                MarkGreeted(greetUid);
                greetUid = null;
                greetLines = null;
                roamCd = 6f; // sigue paseando cerca por si aceptas
            }
            return true;
        }

        // =====================================================================
        // Sin contratar: pasea sin límites por la zona
        // =====================================================================
        void DoRoam()
        {
            if (navigating || roamCd > 0) return;
            roamCd = 0.8f + (float)rand.NextDouble() * 2.2f; // pausas cortas: se ve vivo

            IBlockAccessor ba = sapi.World.BlockAccessor;
            double ang = rand.NextDouble() * Math.PI * 2;
            double dist = 8 + rand.NextDouble() * 16;
            int x = (int)(entity.Pos.X + Math.Cos(ang) * dist);
            int z = (int)(entity.Pos.Z + Math.Sin(ang) * dist);

            var probe = new BlockPos(x, 0, z);
            if (ba.GetMapChunkAtBlockPos(probe) == null) return; // zona sin cargar

            // primero a la altura a la que está (sirve dentro de construcciones); si no, al terreno
            Vec3d t = FindStandNear(new BlockPos(x, (int)Math.Floor(entity.Pos.Y), z), 2, true);
            if (t == null)
            {
                int y = ba.GetTerrainMapheightAt(probe) + 1;
                if (ba.GetBlock(new BlockPos(x, y - 1, z)).IsLiquid()) return; // evitar agua
                t = new Vec3d(x + 0.5, y, z + 0.5);
            }
            GoTo(t, 0.025f, 1.0f);
        }

        // La navegación acuática usa las rutas y el seguidor de A* compartidos.
        // Este método solo limpia el estado visual/táctico al confirmar tierra firme.
        void EndSwim()
        {
            if (swimAnimOn) { swimAnimOn = false; StopAnim("swim"); }
            swimming = false;
            waterEscapeActive = false;
            waterEscapeStartedAtMs = -1L;
            waterEscapeRouteActive = false;
            waterEscapeRetryTimer = 0f;
            waterAscendPulseCooldown = 0f;
            ResetWaterExitRetryState();
            ResetWaterExitSearch();
            waterRouteKind = WaterRouteKind.None;
            waterDryTimer = 0f;
            waterDrySamples = 0;
            plannedWaterTraversalGraceUntilMs = 0L;
            SetJump(false);
            directMode = false;
            StopNav();
        }

        /// <summary>Con armadura puesta se oye al caminar (sonidos de sounds/wearable que suenen a pasos o metal).</summary>
        void TickArmorSteps(float dt)
        {
            stepSoundCd -= dt;
            if (!navigating || stepSoundCd > 0 || !comp.IsHired || sleeping) return;

            string armorCode = null;
            InventoryGeneric inv = comp.GearInventory;
            for (int i = CompanionGear.Armor1; i <= CompanionGear.Armor3 && armorCode == null; i++)
                armorCode = inv[i].Itemstack?.Collectible?.Code?.Path;
            if (armorCode == null) return;

            stepSoundCd = navSpeed >= 0.045f ? 0.34f : 0.52f;
            AssetLocation snd = CompanionSounds.PickWearable(armorCode, "walk", "step", "move", "rattle", "clink", "jingle", "rustle");
            if (snd == null) return;
            try { sapi.World.PlaySoundAt(snd, entity, null, true, 16f, 0.45f); } catch { }
        }

        void SetJump(bool on)
        {
            if (entity is EntityAgent agent)
            {
                agent.Controls.Jump = on;
                agent.ServerControls.Jump = on;
            }
        }

        /// <summary>Sin nada que hacer por ahora se queda en su sitio (solo el guardián patrulla).</summary>
        void Hold()
        {
            SetHeld(null);
        }

        void HoldPosition()
        {
            if (sleeping)
            {
                SetHeld(null);
                return;
            }
            ResetTreeSearch();
            if (depPhase != DepPhase.Approach) AbortDeposit();
            // Una espera segura no debe borrar el cadáver seleccionado si el coordinador
            // ya suspendió CorpseSalvage por hambre, retirada médica o una emergencia.
            if (!SuspendSkinForPriorityInterruption("espera en posición segura")
                && (job != Job.None || navigating)) ResetJob();
            SetHeld(null);
        }

        // =====================================================================
        // Seguir al dueño
        // =====================================================================
        void TickEscortSeparationWarning(bool escortMode, float dt)
        {
            if (!escortMode)
            {
                escortSeparationTimer = 0f;
                escortSeparationWarningSent = false;
                return;
            }

            Entity owner = (sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer)?.Entity;
            if (owner == null) return;

            double distance = entity.Pos.XYZ.DistanceTo(owner.Pos.XYZ);
            if (distance > 8.0)
            {
                escortSeparationTimer += Math.Max(0f, dt);
                // El aviso de separación se limita también por tiempo real de mensaje.
                // La histéresis de distancia evita repetirlo mientras siga lejos; el cooldown
                // adicional evita ráfagas si la distancia oscila alrededor del umbral.
                if (!escortSeparationWarningSent && escortSeparationTimer >= 0.5f
                    && TrySay("msg-escort-left-behind", 10f))
                    escortSeparationWarningSent = true;
            }
            else
            {
                escortSeparationTimer = 0f;
                if (distance <= 6.0) escortSeparationWarningSent = false;
            }
        }

        void DoFollow(bool escortMode = false)
        {
            CancelBowDraw();
            // Si Guardia cambia a la orden general Seguirme mientras estaba combatiendo,
            // el seguimiento no debe conservar el estado de combate anterior.
            fighting = false;
            Entity owner = (sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer)?.Entity;
            if (owner == null) { HoldPosition(); return; }

            ResetJobKeepNav();
            SetHeld(null);

            double ownerDistance = entity.Pos.XYZ.DistanceTo(owner.Pos.XYZ);
            if (ownerDistance > 45)
            {
                entity.TeleportToDouble(owner.Pos.X + 1.5, owner.Pos.Y, owner.Pos.Z + 1.5);
                StopNav();
                return;
            }

            // No cancelar una transición física Leap porque el dueño cambie de celda
            // durante la carrera o en el aire. La nueva posición se recoge al aterrizar.
            if (leapPhase != NavLeapPhase.None) return;

            Vec3d followTarget = ResolveFollowGroundTarget(owner);
            if (followTarget == null) { HoldPosition(); return; }
            double d = entity.Pos.XYZ.DistanceTo(followTarget);
            double followStartDistance = escortMode ? 2.15d : 2.25d;
            float followStopDistance = escortMode ? 1.85f : 2.0f;
            if (d > followStartDistance)
            {
                float sp = ownerDistance > 12 ? RunSpeed : FollowSpeed;
                // Follow normal conserva una separación mínima de 2 bloques. Escolta
                // mantiene su margen histórico; ambos usan el mismo destino apoyado.
                GoTo(followTarget, sp, followStopDistance, ownerDistance > 12 ? 2.5 : 1.5);
            }
            else StopNav();
        }

        // =====================================================================
        // Leñador
        // =====================================================================
        /// <summary>true si debe seguir con lo suyo; false si ya se ocupó de la mochila (llevarla al cofre o esperar).</summary>
        bool BagOk()
        {
            bool storageOverflowPending = HasStorageOverflowPending();
            bool bagThresholdReached = FreeStorageSlots() <= 2d || storageOverflowPending;

            // No se descubren cofres cercanos automáticamente: el destino solo puede
            // ser el que el jugador asignó a este compañero. Un desbordamiento real
            // también detiene la producción aunque queden equivalentes de ranura libres.
            if (bagThresholdReached && HasLoot() && comp.StoragePos == null)
                Say("msg-storage-assign-required", 120);

            if (depositing || bagThresholdReached)
            {
                // El Cosechador puede entregar al dueño si no hay cofre asignado. Si el
                // jugador ya asignó uno y una pila concreta no cupo, se respeta ese cofre.
                if (!depositing && comp.Role == CompanionRole.Harvester && HasLoot()
                    && (!storageOverflowPending || comp.StoragePos == null)
                    && ownerDeliveryRetryTimer <= 0f && PlayerNearSurface(out _))
                {
                    deliveringToOwner = true;
                    TaskCoordinatorLogRequest(AutonomyIntent.Deposit,
                        storageOverflowPending
                            ? "desbordamiento real sin cofre asignado; entrega al propietario solicitada por BagOk"
                            : "mochila cerca del límite; entrega al propietario solicitada por BagOk");
                    return false;
                }
                if (CanDeposit() && HasLoot())
                {
                    depositing = true;
                    TaskCoordinatorLogRequest(AutonomyIntent.Deposit,
                        storageOverflowPending ? "BagOk detectó desbordamiento real" : "BagOk detectó capacidad insuficiente");
                    return false;
                }

                depositing = false;
                if (storageOverflowPending || FreeStorageSlots() <= 0d)
                {
                    if (storageOverflowPending && comp.StoragePos != null)
                        LogCd("storage-overflow-waiting", 15f,
                            "detengo la producción mientras el cofre asignado espera su siguiente reintento");
                    else
                        Say(comp.StoragePos == null ? "msg-storage-assign-required" : "msg-storage-full", 120);
                    Hold();
                    return false;
                }
            }
            return true;
        }


        // ---- entrega al jugador (cosechador) ----

        bool PlayerNearSurface(out IServerPlayer pl)
        {
            return PlayerNearSurface(out pl, 12.0);
        }

        bool PlayerNearSurface(out IServerPlayer pl, double detectionRange)
        {
            pl = sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer;
            if (pl?.Entity == null || pl.Entity.Pos.Dimension != entity.Pos.Dimension) return false;

            // Distancia tridimensional, misma dimensión y comprobación de superficie:
            // el cuidador no confunde coordenadas de otro mundo ni entrega a alguien
            // que esté en una cueva o en otro nivel/dimensión.
            double distance3d = entity.Pos.XYZ.DistanceTo(pl.Entity.Pos.XYZ);
            if (distance3d > detectionRange || Math.Abs(pl.Entity.Pos.Y - entity.Pos.Y) > 8) return false;
            int ground = sapi.World.BlockAccessor.GetTerrainMapheightAt(pl.Entity.Pos.AsBlockPos);
            return pl.Entity.Pos.Y >= ground - 2 && entity.Pos.Y >= sapi.World.BlockAccessor.GetTerrainMapheightAt(entity.Pos.AsBlockPos) - 2;
        }

        void DoDeliver(IServerPlayer pl)
        {
            if (!TaskCoordinatorRequireOwner(AutonomyIntent.Deposit, "DoDeliver")) return;
            if (!HasLoot())
            {
                deliveringToOwner = false;
                depositing = false;
                ownerDeliveryRetryTimer = 0f;
                ownerDeliveryRouteWait = 0f;
                deliverTimer = 0f;
                SetStorageOverflowPending(false);
                return;
            }
            if (pl?.Entity == null)
            {
                SwitchOwnerDeliveryToChest("el propietario dejó de estar disponible");
                return;
            }

            SetHeld(null);
            Vec3d tp = pl.Entity.Pos.XYZ;
            double d = entity.Pos.XYZ.DistanceTo(tp);
            double verticalDelta = Math.Abs(tp.Y - entity.Pos.Y);

            // La cercanía solo habilita el intento. La ruta se valida con el navegador
            // compartido; si A* confirma que no hay ruta, HandleStuck derivará al cofre.
            // GoTo también puede rechazar silenciosamente un destino aún suprimido por
            // un fallo previo. En ese caso solo esperamos sus reintentos de apoyo inicial;
            // si no hay navegación ni reintento pendiente, activamos el mismo fallback.
            if (d > 2.8 || verticalDelta > 1.6)
            {
                GoTo(tp, d > 12 ? RunSpeed : FollowSpeed, 1.4f, 1.0);
                if (navigating)
                {
                    ownerDeliveryRouteWait = 0f;
                }
                else if (!stuck && !Reached(tp, 2.8, 1.6))
                {
                    // Los fallos de apoyo inicial son reintentables. No los confundimos
                    // con un bloqueo instantáneo, pero tampoco dejamos que un jugador
                    // móvil reinicie indefinidamente ese contador del navegador.
                    ownerDeliveryRouteWait += dtNow;
                    if (navStartRetryTimer <= 0f || ownerDeliveryRouteWait >= 2.0f)
                        SwitchOwnerDeliveryToChest("el navegador no consiguió iniciar una ruta estable hacia el propietario");
                }
                return;
            }

            ownerDeliveryRouteWait = 0f;
            StopNav();
            FaceTowards(tp.X, tp.Z);
            deliverTimer -= dtNow;
            if (deliverTimer > 0) return;
            deliverTimer = 0.35f;

            InventoryGeneric bag = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(bag);
            for (int i = 0; i < cap; i++)
            {
                ItemSlot from = bag[CompanionGear.StorageStart + i];
                ItemStack stack = from.Itemstack;
                if (stack == null || CompanionGear.IsEquipmentLike(stack)) continue;

                ItemStack give = stack.Clone();
                if (pl.InventoryManager.TryGiveItemstack(give, true))
                {
                    from.Itemstack = null;
                    from.MarkDirty();
                    depositing = false;
                    PlayOnce("placeblock", 0.5f);
                    Say("msg-delivered", 60);
                    if (!HasLoot())
                    {
                        deliveringToOwner = false;
                        ownerDeliveryRetryTimer = 0f;
                        ownerDeliveryRouteWait = 0f;
                        SetStorageOverflowPending(false);
                    }
                    else if (FreeStorageSlots() > 2d)
                    {
                        deliveringToOwner = false;
                        ownerDeliveryRetryTimer = 0f;
                        ownerDeliveryRouteWait = 0f;
                    }
                }
                else
                {
                    Say("msg-deliver-full", 60);
                    SwitchOwnerDeliveryToChest("el propietario no pudo recibir la pila");
                }
                return;
            }
            depositing = false; // ya no queda nada que entregar
            deliveringToOwner = false;
            ownerDeliveryRetryTimer = 0f;
            ownerDeliveryRouteWait = 0f;
            SetStorageOverflowPending(false);
        }

        /// <summary>
        /// Abandona únicamente la entrega al jugador y cambia a depósito en cofre.
        /// No reinicia el trabajo suspendido ni modifica el navegador compartido.
        /// </summary>
        void SwitchOwnerDeliveryToChest(string reason)
        {
            deliveringToOwner = false;
            ownerDeliveryRetryTimer = Math.Max(ownerDeliveryRetryTimer, OwnerDeliveryRetryDelay);
            ownerDeliveryRouteWait = 0f;
            deliverTimer = 0f;
            stuck = false;
            if (navigating) StopNav();
            SetHeld(null);

            if (!HasLoot())
            {
                depositing = false;
                SetStorageOverflowPending(false);
                return;
            }

            // No se sustituyen contenedores asignados por proximidad. Si falta la
            // asignación o está bloqueada, conservar la carga y pedir intervención.
            if (comp.StoragePos == null) storageSearchTimer = 0f;
            else if (depositBlockedUntil > 0f) storageSearchTimer = 0f;

            depositing = HasLoot() && CanDeposit();
            if (depositing)
            {
                string why = reason ?? "entrega al propietario cancelada";
                TaskCoordinatorLogRequest(AutonomyIntent.Deposit,
                    why + "; cambio automático al depósito en cofre");
                Log("no puedo completar la entrega al propietario; cambio automáticamente al depósito en cofre y conservo la carga; causa=" + why);
            }
            else
            {
                depositing = false;
                Log("no puedo alcanzar al propietario y no hay un cofre utilizable ahora; conservo los objetos y reintentaré más tarde; causa="
                    + (reason ?? "sin ruta o contenedor válido"));
                Say(comp.StoragePos == null ? "msg-storage-assign-required" : "msg-chest-unreachable", 120);
            }
        }


        /// <summary>
        /// Cuando el radio asignado ya no contiene troncos, vuelve al centro de trabajo
        /// mediante el navegador compartido. No se activa si hay árboles candidatos
        /// pero no se ha encontrado un acceso utilizable.
        /// </summary>
        bool ReturnToLumberjackWorkCenter()
        {
            BlockPos workCenter = comp?.WorkAnchor;
            if (workCenter == null || workCenter.dimension != entity.Pos.Dimension) return false;

            double dx = entity.Pos.X - (workCenter.X + 0.5);
            double dz = entity.Pos.Z - (workCenter.Z + 0.5);
            if (dx * dx + dz * dz <= 2.25 && Math.Abs(entity.Pos.Y - workCenter.Y) <= 2.5)
            {
                if (navigating) StopNav();
                return false;
            }

            Vec3d stand = FindAccessibleStandNear(workCenter, 3, true, 12);
            if (stand == null)
            {
                StopNav();
                LogCd("lumberjack-return-home-no-stand", 30f,
                    "el sector está despejado, pero no encuentro una posición transitable junto al centro de trabajo "
                    + workCenter + "; mantengo la espera y reintentaré");
                return false;
            }

            if (Reached(stand, 1.5, 2.5))
            {
                StopNav();
                return false;
            }

            LogCd("lumberjack-return-home", 15f,
                "sector sin troncos válidos; regreso al centro de trabajo " + workCenter);
            GoTo(stand, WalkSpeed, 1.0f, 1.0);
            return true;
        }

        void DoChop()
        {
            if (!TaskCoordinatorRequireOwner(AutonomyIntent.LumberjackWork, "DoChop")) return;
            // Recoger los objetos que sueltan los troncos/hojas tras talar.
            if (collectTimer > 0)
            {
                collectTimer -= dtNow;
                collectScan -= dtNow;
                if (collectScan <= 0) { collectScan = 0.5f; CollectNearbyItems(); }
                if (collectTimer <= 0)
                {
                    CollectNearbyItems();
                    depositing = false;
                    scanTimer = 0;
                    SetHeld(null);
                }
                return;
            }

            if (job != Job.Chop && !BagOk()) return;

            // La modalidad Talador se ocupa exclusivamente de troncos. La limpieza
            if (job != Job.Chop)
            {
                if (scanTimer > 0) { Hold(); return; }
                if (!FindTree(out bool treeSearchPending))
                {
                    if (treeSearchPending)
                    {
                        Hold();
                        return;
                    }
                    scanTimer = 5f;
                    Say("msg-no-trees", 300);
                    depositing = CanDeposit() && HasLoot();
                    // Primero se completa el depósito. Después de vaciar la mochila,
                    // un sector despejado no debe dejarlo inmóvil junto al cofre.
                    if (!depositing && treeSearchHadNoCandidates)
                        ReturnToLumberjackWorkCenter();
                    Hold();
                    return;
                }
            }

            if (logs.Count == 0) { ResetJob(); return; }

            ItemSlot axeSlot = UseTool(EnumTool.Axe);
            if (axeSlot == null) { ResetJob(); Say("msg-need-axe", 90); return; }
            SetHeld(axeSlot.Itemstack);

            if (!Reached(jobStand, 1.8, 2.5))
            {
                GoTo(jobStand, WalkSpeed, 1.0f);
                return;
            }

            StopNav();

            BlockPos lowest = logs[logs.Count - 1];
            FaceTowards(lowest.X + 0.5, lowest.Z + 0.5);

            // Se replica el tiempo de ItemAxe.OnBlockBreaking:
            // resistencia del tronco × sqrt(resistencia ponderada del árbol / 1.45) / velocidad real del hacha.
            if (chopNeeded <= 0)
            {
                bool tierTooLow;
                chopNeeded = CalculateVanillaTreeChopTime(lowest, axeSlot, out tierTooLow);
                if (tierTooLow)
                {
                    Say("msg-axe-too-weak", 120);
                    Log("el hacha no tiene el tier requerido por este árbol; lo dejo para una herramienta mejor");
                    long until = sapi.World.ElapsedMilliseconds + 180000;
                    foreach (BlockPos p in logs) bad[p] = until;
                    ResetJob();
                    scanTimer = 8f;
                    return;
                }
                if (chopNeeded <= 0) { ResetJob(); return; }
                chopElapsed = 0;
                swingCd = 0;
                Log("talando " + logs.Count + " troncos con " + axeSlot.Itemstack.Collectible.Code
                    + "; tiempo estimado según resistencia vanilla del árbol y velocidad del hacha: "
                    + chopNeeded.ToString("0.0") + "s");
            }

            chopElapsed += dtNow;
            swingCd -= dtNow;
            if (swingCd <= 0)
            {
                swingCd = 0.9f;
                PlayOnce("axechop", 0.8f);
                IBlockAccessor woodAccessor = sapi.World.BlockAccessor;
                Block woodBlock = woodAccessor.GetBlock(lowest);
                if (woodBlock != null)
                {
                    BlockSounds woodSounds = woodBlock.GetSounds(woodAccessor,
                        new BlockSelection(lowest, BlockFacing.UP, woodBlock), axeSlot.Itemstack);
                    PlayWoodChopSound(woodSounds, lowest);
                }
            }
            if (chopElapsed < chopNeeded) return;

            FellTree(lowest, axeSlot);
        }

        /// <summary>Trabajo independiente: corta solo arbustos/hojas con tijeras para obtener sus drops.</summary>
        float CalculateVanillaTreeChopTime(BlockPos lowest, ItemSlot axeSlot, out bool tierTooLow)
        {
            tierTooLow = false;
            IBlockAccessor ba = sapi.World.BlockAccessor;
            Block baseLog = ba.GetBlock(lowest);
            CollectibleObject axe = axeSlot?.Itemstack?.Collectible;
            if (baseLog?.Code == null || axe == null) return 0;

            int totalTreeResistance = 0;
            int woodTier = 0;
            bool vanillaTreeFound = false;
            if (axe is ItemAxe vanillaAxe)
            {
                Stack<BlockPos> treeBlocks = vanillaAxe.FindTree(sapi.World, lowest, out totalTreeResistance, out woodTier);
                vanillaTreeFound = treeBlocks != null && treeBlocks.Count > 0 && totalTreeResistance > 0;
            }

            if (vanillaTreeFound && woodTier > 0)
            {
                // ItemAxe suma el requisito de minería del bloque raíz al tier
                // derivado del treeFellingGroupSpreadIndex antes de validar el hacha.
                int requiredMiningTier = baseLog.GetRequiredMiningTier(sapi.World, lowest);
                int effectiveWoodTier = woodTier + requiredMiningTier - 4;
                if (effectiveWoodTier < requiredMiningTier) effectiveWoodTier = requiredMiningTier;
                if (CompanionCompat.ToolTier(axe, axeSlot) < effectiveWoodTier - 3)
                {
                    tierTooLow = true;
                    return 0;
                }
            }

            if (!vanillaTreeFound)
            {
                // Compatibilidad para troncos log-grown que no exponen los atributos del grupo vanilla.
                foreach (BlockPos p in logs)
                {
                    Block b = ba.GetBlock(p);
                    if (!IsTreeFellingLog(b)) continue;
                    int spread = b.Attributes?["treeFellingGroupSpreadIndex"].AsInt(0) ?? 0;
                    totalTreeResistance += Math.Max(4, spread + 1);
                }
            }

            float treeResistance = (float)Math.Sqrt(Math.Max(1, totalTreeResistance) / 1.45f);
            float blockResistance = Math.Max(0f, baseLog.GetResistance(ba, lowest));
            EnumBlockMaterial material = baseLog.GetBlockMaterial(ba, lowest);
            Dictionary<EnumBlockMaterial, float> miningSpeeds = axe.GetMiningSpeeds(axeSlot);
            float miningSpeed = 1f;
            if (miningSpeeds != null && miningSpeeds.TryGetValue(material, out float value))
                miningSpeed = value;
            miningSpeed *= axe.GetMiningSpeedModifier(axeSlot.Itemstack);
            miningSpeed = Math.Max(0.0001f, miningSpeed);

            // La duración es resistencia del bloque × resistencia ponderada del árbol / velocidad real.
            // No se aplica mínimo ni máximo fijo: así tier, metal y tamaño real del árbol influyen como en vanilla.
            return Math.Max(0f, blockResistance * treeResistance / miningSpeed);
        }

        /// <summary>Reproduce el sonido de golpe de hacha configurado por el tronco, una vez por golpe visual.</summary>
        void PlayWoodChopSound(BlockSounds blockSounds, BlockPos pos)
        {
            if (blockSounds == null || pos == null) return;
            try
            {
                SoundAttributes sound = blockSounds.GetBreakSound(EnumTool.Axe);
                if (sound.Location == null) sound = blockSounds.Break;
                if (sound.Location == null) return;
                sapi.World.PlaySoundAt(sound, pos, 0.0, null, 1f);
            }
            catch (Exception e)
            {
                LogCd("wood-chop-sound", 30f, "no se pudo reproducir el sonido del hacha: " + e.Message);
            }
        }

        /// <summary>Derriba el árbol con el comportamiento de ItemAxe, que aplica la resistencia y los drops del grupo completo.</summary>
        void FellTree(BlockPos lowest, ItemSlot toolSlot)
        {
            IBlockAccessor ba = sapi.World.BlockAccessor;
            CollectibleObject axe = toolSlot.Itemstack?.Collectible;
            Vec3d center = new Vec3d(lowest.X + 0.5, lowest.Y + 1, lowest.Z + 0.5);

            string toolName = toolSlot.Itemstack?.GetName();
            try
            {
                if (axe != null)
                {
                    var sel = new BlockSelection { Position = lowest.Copy(), Face = BlockFacing.UP, HitPosition = new Vec3d(0.5, 0.5, 0.5) };
                    axe.OnBlockBrokenWith(sapi.World, entity, toolSlot, sel, 1f);
                }
            }
            catch (Exception e)
            {
                Log("el hacha falló al talar (" + e.Message + "); uso el método de respaldo");
            }

            if (toolSlot.Itemstack == null && toolName != null) Say("msg-item-broke", 5, toolName);

            // Respaldo para árboles/variantes que no usan el grupo nativo de ItemAxe.
            Block after = ba.GetBlock(lowest);
            if (IsTreeFellingLog(after))
            {
                for (int i = logs.Count - 1; i >= 0; i--)
                {
                    BlockPos p = logs[i];
                    Block b = ba.GetBlock(p);
                    if (!IsTreeFellingLog(b)) continue;
                    ItemStack[] drops = b.GetDrops(sapi.World, p, null);
                    ba.BreakBlock(p, null, 0f);
                    if (drops != null) foreach (ItemStack d in drops) AddCarry(d);
                    WearItem(toolSlot, 1);
                }
            }

            NoteCoordinatorTerrainOutcome(true, lowest);
            Log("árbol derribado");
            logs.Clear();
            job = Job.None;
            chopNeeded = 0;
            collectCenter = center;
            collectTimer = 5f;
            collectScan = 0.6f;
        }

        /// <summary>Recoge los objetos sueltos cerca del árbol caído (lo que no cabe se queda en el suelo).</summary>
        void CollectNearbyItems()
        {
            if (collectCenter == null || HasStorageOverflowPending()) return;
            Entity[] found = sapi.World.GetEntitiesAround(collectCenter, 14f, 14f, e => e is EntityItem && e.Alive);
            if (found == null || found.Length == 0) return;
            foreach (Entity e in found)
            {
                // Si una de las pilas acaba de desbordarse, no seguir llenando la
                // mochila durante la misma pasada. El objeto restante sigue en el suelo.
                if (HasStorageOverflowPending()) break;
                var ei = (EntityItem)e;
                ItemStack st = ei.Itemstack;
                if (st == null) { e.Die(EnumDespawnReason.PickedUp); continue; }
                int left = AddToBag(st);
                if (left <= 0) e.Die(EnumDespawnReason.PickedUp);
                else st.StackSize = left;
            }
        }

        bool IsTreeFellingLog(Block block)
        {
            if (block?.Code == null || block.BlockMaterial != EnumBlockMaterial.Wood) return false;
            if (block.Code.Path.StartsWith("log-grown", StringComparison.OrdinalIgnoreCase)) return true;
            string group = block.Attributes?["treeFellingGroupCode"].AsString();
            int spread = block.Attributes?["treeFellingGroupSpreadIndex"].AsInt(0) ?? 0;
            bool canChop = block.Attributes?["treeFellingCanChop"].AsBool(true) ?? true;
            return canChop && !string.IsNullOrEmpty(group) && spread >= 2;
        }

        bool IsProtectedTreeTrunkBridge(Block block)
        {
            string path = block?.Code?.Path;
            if (string.IsNullOrEmpty(path)) return false;
            // Estos bloques sustituyen un tronco generado. Se atraviesan al agrupar
            // el árbol para que la resina (activa o ya cosechada) y la colmena en tronco
            // no dividan el mismo árbol en grupos separados.
            return path.StartsWith("log-resin-", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("log-resinharvested-", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("wildbeehive-inlog-", StringComparison.OrdinalIgnoreCase);
        }

        bool IsProtectedTreeResourceBlock(Block block, out string resource)
        {
            resource = null;
            string path = block?.Code?.Path;
            if (string.IsNullOrEmpty(path)) return false;

            // Los bloques resinharvested no coinciden con el prefijo log-resin- y sí
            // pueden talarse; solo se protege la resina que sigue disponible.
            if (path.StartsWith("log-resin-", StringComparison.OrdinalIgnoreCase))
            {
                resource = "resina";
                return true;
            }

            // Incluye colmenas salvajes en el tronco y bajo las ramas/hojas.
            if (path.StartsWith("wildbeehive-", StringComparison.OrdinalIgnoreCase))
            {
                resource = "colmena silvestre";
                return true;
            }

            return false;
        }

        bool TryFindProtectedTreeResource(HashSet<BlockPos> treeBounds, IBlockAccessor blockAccessor, out string resource)
        {
            resource = null;
            if (treeBounds == null || treeBounds.Count == 0 || blockAccessor == null) return false;

            // Las colmenas salvajes pueden quedar bajo hojas/ramas y no necesariamente
            // sustituyen un tronco. Revisamos un pequeño volumen alrededor de cada
            // tronco/puente del grupo. El conjunto evita volver a consultar posiciones
            // compartidas y mantiene el coste proporcional al árbol, no a su caja total.
            const int horizontalMargin = 3;
            const int belowMargin = 2;
            const int aboveMargin = 3;
            var scanned = new HashSet<BlockPos>();

            foreach (BlockPos anchor in treeBounds)
            {
                if (anchor == null) continue;
                for (int y = anchor.Y - belowMargin; y <= anchor.Y + aboveMargin; y++)
                for (int z = anchor.Z - horizontalMargin; z <= anchor.Z + horizontalMargin; z++)
                for (int x = anchor.X - horizontalMargin; x <= anchor.X + horizontalMargin; x++)
                {
                    if (y < 0 || y >= sapi.World.BlockAccessor.MapSizeY) continue;
                    BlockPos checkPos = new BlockPos(x, y, z, anchor.dimension);
                    if (!scanned.Add(checkPos)) continue;
                    Block checkBlock = blockAccessor.GetBlock(checkPos);
                    if (IsProtectedTreeResourceBlock(checkBlock, out resource)) return true;
                }
            }

            return false;
        }

        void ResetTreeSearch()
        {
            treeSearchActive = false;
            treeSearchScanComplete = false;
            treeSearchCursor = 0;
            treeSearchSpan = 0;
            treeSearchRadius = 0;
            treeSearchCandidateIndex = 0;
            treeSearchTestedTrees = 0;
            treeSearchSawBlockedTreeAccess = false;
            treeSearchCenter = null;
            treeSearchOrigin = null;
            treeSearchCandidates.Clear();
            treeSearchProcessedTreeBlocks.Clear();
        }

        void BeginTreeSearch(BlockPos workCenter, int radius)
        {
            ResetTreeSearch();
            treeSearchActive = true;
            treeSearchCenter = workCenter.Copy();
            treeSearchRadius = radius;
            treeSearchSpan = radius * 2 + 1;
            treeSearchOrigin = new Vec3d(entity.Pos.X, entity.Pos.Y, entity.Pos.Z);
            treeSearchHadNoCandidates = false;
        }

        bool FindTree(out bool pending)
        {
            pending = false;
            if (entity?.Pos == null || sapi?.World?.BlockAccessor == null || comp == null)
            {
                ResetTreeSearch();
                treeSearchHadNoCandidates = false;
                return false;
            }

            BlockPos workCenter = comp.EnsureWorkAnchor(entity.Pos.AsBlockPos);
            int radius = comp.LumberjackRadius;
            if (!treeSearchActive || treeSearchCenter == null
                || treeSearchCenter.dimension != workCenter.dimension
                || treeSearchCenter.X != workCenter.X || treeSearchCenter.Y != workCenter.Y
                || treeSearchCenter.Z != workCenter.Z || treeSearchRadius != radius)
            {
                BeginTreeSearch(workCenter, radius);
            }

            IBlockAccessor ba = sapi.World.BlockAccessor;
            if (!treeSearchScanComplete)
            {
                AdvanceTreeSearchScan(ba);
                if (!treeSearchScanComplete)
                {
                    pending = true;
                    LogCd("tree-search-progress", 15f,
                        "búsqueda progresiva de árboles: columnas " + treeSearchCursor + "/"
                        + (treeSearchSpan * treeSearchSpan) + "; troncos candidatos="
                        + treeSearchCandidates.Count);
                    return false;
                }

                treeSearchCandidates.Sort((a, b) => a.dist.CompareTo(b.dist));
                treeSearchHadNoCandidates = treeSearchCandidates.Count == 0;
                if (treeSearchHadNoCandidates)
                    return FinishTreeSearchWithoutTarget(workCenter);
            }

            // Agrupar y comprobar un árbol por tick mantiene acotada la fase posterior
            // al barrido. Los límites y las protecciones del agrupamiento siguen siendo
            // exactamente los del motor de tala anterior.
            int candidateChecks = 0;
            int groupsProcessedThisTick = 0;
            bool selectedTree = false;
            long now = sapi.World.ElapsedMilliseconds;
            while (treeSearchCandidateIndex < treeSearchCandidates.Count
                && candidateChecks < TreeSearchCandidateChecksPerTick
                && groupsProcessedThisTick < 1
                && !selectedTree)
            {
                var candidate = treeSearchCandidates[treeSearchCandidateIndex++];
                candidateChecks++;
                BlockPos best = candidate.pos;
                if (treeSearchProcessedTreeBlocks.Contains(best)) continue;
                if (bad.TryGetValue(best, out long candidateUntil) && candidateUntil > now)
                {
                    treeSearchProcessedTreeBlocks.Add(best);
                    continue;
                }

                Block root = ba.GetBlock(best);
                if (!IsTreeFellingLog(root)) continue;
                string rootGroup = root.Attributes?["treeFellingGroupCode"].AsString();
                string rootCode = root.Code?.ToString();

                // No unir árboles distintos por el mero hecho de que sus troncos estén en contacto.
                bool SameTree(Block other)
                {
                    if (!IsTreeFellingLog(other)) return false;
                    string otherGroup = other.Attributes?["treeFellingGroupCode"].AsString();
                    if (!string.IsNullOrEmpty(rootGroup))
                        return string.Equals(rootGroup, otherGroup, StringComparison.Ordinal);
                    return string.Equals(rootCode, other.Code?.ToString(), StringComparison.Ordinal);
                }

                var found = new List<BlockPos>();
                var seen = new HashSet<BlockPos> { best };
                var queue = new Queue<BlockPos>();
                queue.Enqueue(best);
                while (queue.Count > 0 && found.Count < MaxTreeBlocks)
                {
                    BlockPos c = queue.Dequeue();
                    Block currentBlock = ba.GetBlock(c);
                    if (IsTreeFellingLog(currentBlock)) found.Add(c);
                    // Los bloques de resina y las colmenas que sustituyen troncos son
                    // puentes de conectividad, pero nunca se incluyen para romperlos.
                    else if (!IsProtectedTreeTrunkBridge(currentBlock)) continue;

                    for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        if (dx == 0 && dy == 0 && dz == 0) continue;
                        BlockPos n = c.AddCopy(dx, dy, dz);
                        if (seen.Contains(n)) continue;
                        Block nb = ba.GetBlock(n);
                        if (!SameTree(nb) && !IsProtectedTreeTrunkBridge(nb)) continue;
                        seen.Add(n);
                        queue.Enqueue(n);
                    }
                }

                if (found.Count == 0) continue;
                // Incluye la frontera ya descubierta para no contar de nuevo este grupo.
                foreach (BlockPos treeBlock in seen)
                    treeSearchProcessedTreeBlocks.Add(treeBlock);
                treeSearchTestedTrees++;
                groupsProcessedThisTick++;

                if (TryFindProtectedTreeResource(seen, ba, out string protectedResource))
                {
                    long protectedUntil = now + 300000;
                    foreach (BlockPos treeBlock in seen) bad[treeBlock] = protectedUntil;
                    LogCd("tree-protected-resource", 15f,
                        "árbol del grupo " + (rootGroup ?? rootCode)
                        + " protegido: contiene " + protectedResource + "; lo ignoro sin talarlo");
                    continue;
                }

                found.Sort((a, b) => b.Y.CompareTo(a.Y));
                BlockPos lowest = found[found.Count - 1];
                Vec3d stand = FindAccessibleStandNear(lowest, 2, false, 6);
                if (stand == null)
                {
                    treeSearchSawBlockedTreeAccess = true;
                    Log("árbol en " + lowest + " sin sitio accesible; lo ignoro temporalmente");
                    foreach (BlockPos pos in found) bad[pos] = now + 90000;
                    continue;
                }

                logs = found;
                jobStand = stand;
                job = Job.Chop;
                chopNeeded = 0;
                chopElapsed = 0;
                double centerDx = lowest.X + 0.5 - workCenter.X;
                double centerDz = lowest.Z + 0.5 - workCenter.Z;
                double distanceFromWorkCenter = Math.Sqrt(centerDx * centerDx + centerDz * centerDz);
                Log("árbol del grupo " + (rootGroup ?? rootCode) + " con " + found.Count
                    + " tronco(s) en " + lowest + "; voy a " + stand
                    + "; centroTrabajo=" + workCenter + "; distanciaCentro=" + distanceFromWorkCenter.ToString("0.0")
                    + "; radio=" + comp.LumberjackRadius + "; gruposEvaluados=" + treeSearchTestedTrees);
                selectedTree = true;
            }

            if (selectedTree)
            {
                ResetTreeSearch();
                return true;
            }

            if (treeSearchCandidateIndex >= treeSearchCandidates.Count)
                return FinishTreeSearchWithoutTarget(workCenter);

            pending = true;
            return false;
        }

        void AdvanceTreeSearchScan(IBlockAccessor ba)
        {
            int totalColumns = treeSearchSpan * treeSearchSpan;
            int processedColumns = 0;
            long now = sapi.World.ElapsedMilliseconds;
            Vec3d origin = treeSearchOrigin ?? entity.Pos.XYZ;
            // La altura del área de trabajo no representa necesariamente la altura
            // del terreno en todas las columnas (laderas, terrazas y árboles en desnivel).
            // Resolver la superficie por columna evita omitir troncos fuera de la franja
            // vertical del ancla. Se conserva una franja de seguridad si el mapa aún no
            // ofrece una altura válida para esa columna.
            int fallbackMinY = Math.Max(0, treeSearchCenter.Y - 8);
            int fallbackMaxY = Math.Min(ba.MapSizeY - 1, treeSearchCenter.Y + 20);

            while (treeSearchCursor < totalColumns && processedColumns < TreeSearchColumnsPerTick)
            {
                int index = treeSearchCursor++;
                int dx = (index % treeSearchSpan) - treeSearchRadius;
                int dz = (index / treeSearchSpan) - treeSearchRadius;
                if (dx * dx + dz * dz > treeSearchRadius * treeSearchRadius) continue;
                processedColumns++;

                int x = treeSearchCenter.X + dx;
                int z = treeSearchCenter.Z + dz;
                int terrainSurface = ba.GetTerrainMapheightAt(
                    new BlockPos(x, treeSearchCenter.Y, z, treeSearchCenter.dimension));
                int minY = terrainSurface > 0
                    ? Math.Max(0, terrainSurface - 4) : fallbackMinY;
                int maxY = terrainSurface > 0
                    ? Math.Min(ba.MapSizeY - 1, terrainSurface + 32) : fallbackMaxY;
                for (int y = minY; y <= maxY; y++)
                {
                    BlockPos pos = new BlockPos(x, y, z, treeSearchCenter.dimension);
                    Block block = ba.GetBlock(pos);
                    if (!IsTreeFellingLog(block)) continue;
                    if (bad.TryGetValue(pos, out long until) && until > now) continue;
                    double distance = origin.SquareDistanceTo(x + 0.5, y + 0.5, z + 0.5);
                    treeSearchCandidates.Add((pos, distance));
                }
            }

            if (treeSearchCursor >= totalColumns)
                treeSearchScanComplete = true;
        }

        bool FinishTreeSearchWithoutTarget(BlockPos workCenter)
        {
            int candidateCount = treeSearchCandidates.Count;
            int testedTrees = treeSearchTestedTrees;
            bool sawBlockedTreeAccess = treeSearchSawBlockedTreeAccess;
            if (candidateCount == 0)
            {
                treeSearchHadNoCandidates = true;
                LogCd("tree-radius-empty", 15f,
                    "no hay troncos de tala válidos en radio " + comp.LumberjackRadius
                    + " alrededor del centro de trabajo " + workCenter);
            }
            else
            {
                LogCd("tree-radius-no-access", 15f,
                    "revisé " + testedTrees + " grupo(s) de árboles distintos entre " + candidateCount
                    + " tronco(s) candidatos; no encontré un acceso utilizable dentro del radio "
                    + comp.LumberjackRadius + " del centro " + workCenter);
                if (sawBlockedTreeAccess)
                    NoteCoordinatorTerrainOutcome(false, workCenter);
            }
            ResetTreeSearch();
            return false;
        }

        // =====================================================================
        // Cosechador
        // =====================================================================


        // =====================================================================
        // Cosechador: cortar y recoger hierba silvestre (cuchillo o guadaña).
        // Replica el estado vanilla tallgrass=eaten para que la planta pueda regenerarse.
        // =====================================================================
        void DoHarvestGrass()
        {
            if (plantWorkCompletionDepositPending || plantWorkCompletionReported)
            {
                Hold();
                return;
            }
            if (!TaskCoordinatorRequireOwner(AutonomyIntent.HarvesterWork, "DoHarvestGrass")) return;
            if (TickPlantWorkVerification(PlantWorkKind.Grass)) return;
            if (!BagOk()) return;
            if (!EnsurePlantWorkTarget(PlantWorkKind.Grass)) return;

            ItemSlot tool = grassCutPending && grassCutToolSlot?.Itemstack?.Collectible != null
                && RemainingDurability(grassCutToolSlot.Itemstack) > 0
                ? grassCutToolSlot : UseGrassTool();
            if (tool == null) { ResetJob(); return; }
            SetHeld(tool.Itemstack);

            if (!StepPlantWork(PlantWorkKind.Grass, recollectionPos, 2,
                1.05, 1.25, 1.6, 2.5, GrassWorkSpeed, 1.0f, "césped")) return;

            IBlockAccessor ba = sapi.World.BlockAccessor;
            Block grass = ba.GetBlock(recollectionPos);
            if (!IsCuttableTallGrass(grass))
            {
                if (grassCutPending) ResetGrassCut();
                LogCd("grass-stale", 10f, "el objetivo de hierba ya no estaba disponible al llegar; lo descarto");
                ClearPlantWorkTarget(PlantWorkKind.Grass, false, "libero el objetivo de césped obsoleto");
                return;
            }

            Block eaten = sapi.World.GetBlock(grass.CodeWithVariant("tallgrass", "eaten"));
            if (eaten == null || eaten.Id == 0 || eaten.Id == grass.Id)
            {
                if (grassCutPending) ResetGrassCut();
                Log("la hierba " + grass.Code + " no tiene una variante tallgrass=eaten válida; la omito");
                ClearPlantWorkTarget(PlantWorkKind.Grass, true, "aplazo la planta sin variante de rebrote");
                return;
            }

            FaceTowards(recollectionPos.X + 0.5, recollectionPos.Z + 0.5);
            if (!grassCutPending)
            {
                if (actionCd > 0) return;
                bool usingScythe = CompanionCompat.ToolOf(tool.Itemstack?.Collectible, tool) == EnumTool.Scythe;
                EnumTool? toolType = CompanionCompat.ToolOf(tool.Itemstack?.Collectible, tool);
                string cutAnimation = GetToolBlockHitAnimation(tool, usingScythe ? "scythe" : "knifecut");
                float cutDuration = GetVanillaBlockBreakDuration(grass, recollectionPos, tool);
                // La guadaña ejecuta un barrido de hasta seis bloques por golpe.
                // Evita que una velocidad de rotura muy alta reinicie/cancele la
                // animación casi instantáneamente; el cuchillo conserva el tiempo vanilla.
                if (usingScythe) cutDuration = Math.Max(cutDuration, 0.80f);
                grassCutPending = true;
                grassCutToolSlot = tool;
                grassCutScythe = usingScythe;
                grassCutToolType = toolType;
                grassCutAnimation = cutAnimation;
                grassCutRemaining = cutDuration;
                PlayOnce(cutAnimation, cutDuration);
                return;
            }

            if (!string.IsNullOrEmpty(grassCutAnimation)
                && !entity.AnimManager.IsAnimationActive(grassCutAnimation)
                && grassCutRemaining > 0)
            {
                PlayOnce(grassCutAnimation, grassCutRemaining);
            }

            grassCutRemaining -= dtNow;
            if (grassCutRemaining > 0) return;

            bool usingScytheNow = grassCutScythe;
            EnumTool? actualToolType = grassCutToolType ?? CompanionCompat.ToolOf(tool.Itemstack?.Collectible, tool);
            BlockSounds grassSounds = grass.GetSounds(ba,
                new BlockSelection(recollectionPos, BlockFacing.UP, grass), tool.Itemstack);

            int collected = 0;
            int cutBlocks = 0;
            List<BlockPos> patch = usingScytheNow
                ? FindScytheGrassPatch(recollectionPos)
                : new List<BlockPos> { recollectionPos.Copy() };
            foreach (BlockPos cutPos in patch)
            {
                if (tool.Itemstack == null) break;
                Block currentGrass = ba.GetBlock(cutPos);
                if (!CompanionWorldAwareness.TryGetTallGrassVariant(
                    currentGrass, out string grassVariantKey, out string grassState)
                    || grassState.Equals("eaten", StringComparison.OrdinalIgnoreCase)) continue;
                Block currentEaten = sapi.World.GetBlock(currentGrass.CodeWithVariant(grassVariantKey, "eaten"));
                if (currentEaten == null || currentEaten.Id == 0 || currentEaten.Id == currentGrass.Id) continue;

                ItemStack[] drops = GetGrassDropsForCompanion(currentGrass, cutPos, actualToolType);
                if (drops != null)
                {
                    foreach (ItemStack drop in drops)
                    {
                        if (drop == null || drop.StackSize <= 0) continue;
                        int amount = drop.StackSize;
                        AddCarry(drop);
                        collected += amount;
                    }
                }
                ba.SetBlock(currentEaten.BlockId, cutPos);
                ba.MarkBlockDirty(cutPos);
                // Cutting any grass block invalidates the whole observed vertical section
                // for this X/Z column. Requeue every column touched by a scythe sweep so
                // other grass layers in that column are rediscovered after revalidation,
                // even when the main search cursor already passed it.
                worldAwareness.InvalidateCell(cutPos.X, cutPos.Y, cutPos.Z);
                DeferPlantWorkColumn(cutPos.X, cutPos.Z);
                WearItem(tool, 1);
                cutBlocks++;
            }

            if (cutBlocks == 0)
            {
                LogCd("grass-empty-patch", 8f, "el área de corte ya no contenía hierba válida");
            }
            else
            {
                PlayGrassCutSound(grassSounds, recollectionPos, actualToolType);
                Log("barrido de " + (usingScytheNow ? "guadaña" : "cuchillo") + ": bloques cortados " + cutBlocks + ", objetos recogidos " + collected);
            }

            ResetGrassCut();
            BeginPlantWorkVerification(cutBlocks > 0);
        }

        /// <summary>
        /// Replica el tiempo de rotura de Block.OnGettingBroken en Vanilla 1.22.7:
        /// resistencia del bloque dividida por CollectibleObject.GetMiningSpeed.
        /// Tallgrass normal tiene resistencia 0.5; las variantes nevadas pueden diferir.
        /// </summary>
        float GetVanillaBlockBreakDuration(Block block, BlockPos pos, ItemSlot tool)
        {
            if (block == null || pos == null || tool?.Itemstack?.Collectible == null) return 0.5f;

            float resistance = block.GetResistance(sapi.World.BlockAccessor, pos);
            if (!(resistance > 0) || float.IsNaN(resistance) || float.IsInfinity(resistance)) resistance = 0.5f;

            float miningSpeed = 1f;
            try
            {
                BlockSelection selection = new BlockSelection(pos, BlockFacing.UP, block);
                miningSpeed = tool.Itemstack.Collectible.GetMiningSpeed(tool.Itemstack, selection, block, null);
            }
            catch (Exception ex)
            {
                // Fallback equivalente al multiplicador por material si un objeto de otro
                // mod no permite consultar GetMiningSpeed sin un IPlayer real.
                try
                {
                    Dictionary<EnumBlockMaterial, float> speeds = tool.Itemstack.Collectible.GetMiningSpeeds(tool);
                    EnumBlockMaterial material = block.GetBlockMaterial(sapi.World.BlockAccessor, pos);
                    if (speeds != null && speeds.TryGetValue(material, out float configured) && configured > 0)
                        miningSpeed = configured * GlobalConstants.ToolMiningSpeedModifier;
                }
                catch { miningSpeed = 1f; }
                LogCd("grass-mining-speed", 60f, "no pude consultar la velocidad vanilla de la herramienta; uso el valor de seguridad: " + ex.Message);
            }

            if (!(miningSpeed > 0) || float.IsNaN(miningSpeed) || float.IsInfinity(miningSpeed)) miningSpeed = 1f;
            float duration = resistance / miningSpeed;
            // El cliente vanilla evalúa el progreso de rotura en pasos de unos 40 ms.
            return Math.Max(0.04f, (float)Math.Ceiling(duration / 0.04f) * 0.04f);
        }

        void ResetGrassCut()
        {
            if (!string.IsNullOrEmpty(grassCutAnimation))
            {
                StopAnim(grassCutAnimation);
                if (oneShotCode == grassCutAnimation)
                {
                    oneShotCode = null;
                    oneShotTimer = 0;
                }
            }
            grassCutPending = false;
            grassCutToolSlot = null;
            grassCutScythe = false;
            grassCutRemaining = 0;
            grassCutAnimation = null;
            grassCutToolType = null;
        }

        /// <summary>Reproduce el sonido de rotura configurado por Vanilla para la hierba y herramienta.</summary>
        void PlayGrassCutSound(BlockSounds blockSounds, BlockPos pos, EnumTool? actualTool)
        {
            if (blockSounds == null || pos == null) return;

            try
            {
                SoundAttributes sound = actualTool.HasValue
                    ? blockSounds.GetBreakSound(actualTool.Value)
                    : blockSounds.Break;

                // Algunos bloques pueden no definir sonido de rotura.
                if (sound.Location == null) return;

                sapi.World.PlaySoundAt(sound, pos, 0.0, null, 1f);
            }
            catch (Exception e)
            {
                LogCd("grass-cut-sound", 30f, "no se pudo reproducir el sonido de corte: " + e.Message);
            }
        }

        /// <summary>
        /// Selecciona el mejor rectángulo 3x2 alrededor de la hierba objetivo para la guadaña.
        /// Siempre incluye el objetivo principal y solo añade bloques de hierba alta válidos
        /// que permanezcan dentro del radio configurado.
        /// </summary>
        List<BlockPos> FindScytheGrassPatch(BlockPos anchor)
        {
            var best = new List<BlockPos> { anchor.Copy() };
            BlockPos center = entity.Pos.AsBlockPos;
            int radius = Math.Max(1, comp.HarvesterRadius);
            long bestScore = -1;

            // Desliza ventanas 3x2 en ambas orientaciones (3x2 y 2x3)
            // para aprovechar la hierba cercana sin depender del eje del mundo.
            for (int orientation = 0; orientation < 2; orientation++)
            {
                int widthX = orientation == 0 ? 3 : 2;
                int depthZ = orientation == 0 ? 2 : 3;
                for (int startX = -widthX + 1; startX <= 0; startX++)
                for (int startZ = -depthZ + 1; startZ <= 0; startZ++)
                {
                    var patch = new List<BlockPos>(6);
                    for (int dx = 0; dx < widthX; dx++)
                    for (int dz = 0; dz < depthZ; dz++)
                    {
                        BlockPos pos = new BlockPos(anchor.X + startX + dx, anchor.Y, anchor.Z + startZ + dz);
                        int rx = pos.X - center.X, rz = pos.Z - center.Z;
                        if (rx * rx + rz * rz > radius * radius) continue;

                        Block current = sapi.World.BlockAccessor.GetBlock(pos);
                        if (!IsCuttableTallGrass(current)) continue;
                        Block eaten = sapi.World.GetBlock(current.CodeWithVariant("tallgrass", "eaten"));
                        if (eaten == null || eaten.Id == 0 || eaten.Id == current.Id) continue;
                        if (!patch.Exists(p => p.Equals(pos))) patch.Add(pos);
                    }

                    // Primero maximizar cantidad de bloques; en empates, preferir
                    // el rectángulo más compacto respecto al bloque objetivo.
                    long distancePenalty = 0;
                    foreach (BlockPos patchPos in patch)
                    {
                        int dx = patchPos.X - anchor.X;
                        int dz = patchPos.Z - anchor.Z;
                        distancePenalty += dx * dx + dz * dz;
                    }
                    long score = patch.Count * 100L - distancePenalty;
                    if (patch.Exists(p => p.Equals(anchor)) && score > bestScore)
                    {
                        bestScore = score;
                        best = patch;
                    }
                }
            }

            best.Sort((a, b) =>
            {
                int adx = a.X - anchor.X, adz = a.Z - anchor.Z;
                int bdx = b.X - anchor.X, bdz = b.Z - anchor.Z;
                return (adx * adx + adz * adz).CompareTo(bdx * bdx + bdz * bdz);
            });
            return best;
        }

        ItemStack[] GetGrassDropsForCompanion(Block grass, BlockPos pos, EnumTool? actualTool)
        {
            if (grass == null) return null;
            var result = new List<ItemStack>();
            IServerPlayer owner = sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer;
            bool preventDefault = false;
            float dropQuantityMultiplier = 1f;

            // Mantener los drops definidos por comportamientos especiales del bloque.
            if (grass.BlockBehaviors != null)
            {
                foreach (BlockBehavior behavior in grass.BlockBehaviors)
                {
                    if (behavior == null) continue;
                    EnumHandling handling = EnumHandling.PassThrough;
                    ItemStack[] behaviorDrops = behavior.GetDrops(sapi.World, pos, owner, ref dropQuantityMultiplier, ref handling);
                    if (behaviorDrops != null)
                        foreach (ItemStack stack in behaviorDrops)
                            if (stack != null && stack.StackSize > 0) result.Add(stack);

                    if (handling == EnumHandling.PreventSubsequent)
                        return behaviorDrops;
                    if (handling == EnumHandling.PreventDefault) preventDefault = true;
                }
            }

            if (preventDefault) return result.ToArray();
            if (grass.Drops == null) return result.Count > 0 ? result.ToArray() : null;

            foreach (BlockDropItemStack dropDef in grass.Drops)
            {
                if (dropDef == null) continue;

                // El tallgrass vanilla puede declarar el cuchillo como requisito. Para esta
                // tarea admitimos tanto cuchillo como guadaña, según la herramienta equipada.
                if (dropDef.Tool.HasValue)
                {
                    bool compatibleGrassTool = dropDef.Tool.Value == EnumTool.Knife || dropDef.Tool.Value == EnumTool.Scythe;
                    if (!compatibleGrassTool || (actualTool != EnumTool.Knife && actualTool != EnumTool.Scythe)) continue;
                }

                float multiplier = dropQuantityMultiplier;
                if (owner?.Entity != null && !string.IsNullOrEmpty(dropDef.DropModbyStat))
                    multiplier *= owner.Entity.Stats.GetBlended(dropDef.DropModbyStat);

                ItemStack stack = dropDef.GetNextItemStack(multiplier);
                if (stack == null || stack.StackSize <= 0) continue;

                // GetNextItemStack clona el stack configurado, pero no resuelve por sí
                // solo los coleccionables que requieren importación/resolución contextual.
                if (stack.Collectible is IResolvableCollectible resolvable)
                {
                    var resolvedSlot = new DummySlot(stack);
                    resolvable.Resolve(resolvedSlot, sapi.World);
                    stack = resolvedSlot.Itemstack;
                }
                if (stack == null || stack.StackSize <= 0) continue;

                result.Add(stack);
                if (dropDef.LastDrop) break;
            }

            return result.Count > 0 ? result.ToArray() : null;
        }

        static bool IsCuttableTallGrass(Block block)
        {
            return CompanionWorldAwareness.IsCuttableGrass(block);
        }

        // =====================================================================
        // Desollar cadáveres (cuchillo en cualquier parte de su inventario)
        // =====================================================================
        BlockDropItemStack[] GetHarvestDrops(Entity e)
        {
            string key = e.Code.ToString();
            if (dropCache.TryGetValue(key, out BlockDropItemStack[] cached))
            {
                if (cached == null || cached.Length == 0)
                    LogCd("skin-no-harvestable-drops-" + key, 60f,
                        "no puedo desollar " + key + ": su definición no ofrece drops válidos en el comportamiento harvestable");
                return cached;
            }

            BlockDropItemStack[] drops = null;
            try
            {
                JsonObject[] behaviors = e.Properties?.Server?.BehaviorsAsJsonObj;
                if (behaviors != null)
                {
                    foreach (JsonObject b in behaviors)
                    {
                        if (b["code"].AsString() != "harvestable") continue;
                        drops = b["drops"].AsObject<BlockDropItemStack[]>();
                        break;
                    }
                }
                if (drops != null)
                {
                    foreach (BlockDropItemStack d in drops) d?.Resolve(sapi.World, "companion loot", e.Code.Domain);
                }
            }
            catch (Exception ex)
            {
                Log("no pude leer el botín de " + key + ": " + ex.Message);
                drops = null;
            }
            dropCache[key] = drops;
            if (drops == null || drops.Length == 0)
                LogCd("skin-no-harvestable-drops-" + key, 60f,
                    "no puedo desollar " + key + ": su definición no ofrece drops válidos en el comportamiento harvestable");
            return drops;
        }

        /// <summary>Omite cadáveres bajo tres o más bloques continuos de agua.</summary>
        bool CorpseTooHard(Entity e)
        {
            IBlockAccessor ba = sapi.World.BlockAccessor;
            BlockPos q = e.Pos.AsBlockPos;
            int depth = 0;
            for (int i = 0; i < 14; i++)
            {
                if (!ba.GetBlock(q).IsLiquid()) break;
                depth++;
                q = q.UpCopy();
            }
            if (depth >= 3)
            {
                LogCd("skin-deep-water-" + e.EntityId, 60f,
                    "ignoro el cadáver " + e.Code + "; está bajo " + depth + " bloques continuos de agua");
                return true;
            }

            // El guardia usa un radio móvil 3D de 20 bloques; A* decide si puede
            // alcanzar una posición de desollado incluso con grandes desniveles.
            // Los demás perfiles conservan su límite vertical histórico.
            if (comp?.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Guard
                && comp.Order == CompanionOrder.Work) return false;

            double dy = entity.Pos.Y - e.Pos.Y;
            return dy > 4 || dy < -4;
        }

        bool IsLootableCorpse(Entity e)
        {
            if (e == null || e == entity || e.Alive || e.Code == null) return false;
            if (e.WatchedAttributes.GetBool("harvested", false) || IsCorpseAccessCoolingDown(e.EntityId)) return false;
            if (CorpseTooHard(e)) return false;
            BlockDropItemStack[] drops = GetHarvestDrops(e);
            return drops != null && drops.Length > 0;
        }

        bool IsGuardWorkProfile()
        {
            return comp != null
                && comp.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Guard
                && comp.Order == CompanionOrder.Work;
        }

        bool IsEscortCombatProfile()
        {
            return comp != null
                && comp.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Escort
                && comp.Order != CompanionOrder.Pause;
        }

        bool IsFollowOwnerProfile()
        {
            return comp?.IsHired == true
                && comp.Order == CompanionOrder.Follow
                && !IsEscortCombatProfile();
        }

        bool IsWorkCloseDefenseProfile()
        {
            return comp?.IsHired == true
                && CompanionRoleRules.SupportsCloseWorkDefense(comp.Role)
                && comp.Order == CompanionOrder.Work
                && comp.RecollectionCloseDefense;
        }

        bool IsGuardSkinExcursionActive()
        {
            return guardSkinExcursion && job == Job.Skin && skinTarget != null
                && IsGuardWorkProfile();
        }

        bool CanSkinFromStand(Vec3d stand, Entity corpse)
        {
            if (stand == null || corpse == null) return false;
            double dx = stand.X - corpse.Pos.X;
            double dz = stand.Z - corpse.Pos.Z;
            // El punto elegido queda a un máximo de un bloque horizontal del cadáver.
            // El seguidor puede terminar dentro de esa celda con hasta 0.8 bloques de
            // desviación; el límite de interacción final vuelve a comprobarse en TrySkin.
            return Math.Sqrt(dx * dx + dz * dz) <= 1.0
                && Math.Abs(stand.Y - corpse.Pos.Y) <= 1.25;
        }

        bool IsActiveCorpseObstacle(Entity otherCorpse, Entity targetCorpse)
        {
            if (otherCorpse == null || otherCorpse == targetCorpse
                || (targetCorpse != null && otherCorpse.EntityId == targetCorpse.EntityId)
                || otherCorpse.Alive || otherCorpse.Code == null || otherCorpse.Pos == null
                || entity?.Pos == null || otherCorpse.SelectionBox == null
                || otherCorpse.Pos.Dimension != entity.Pos.Dimension)
                return false;

            // LootCorpse marca harvested antes de solicitar DeadDecay.DecayNow().
            // GetEntitiesAround puede seguir devolviendo esa misma referencia durante
            // el escaneo actual; una entidad ya cosechada no debe bloquear otros cadáveres.
            return otherCorpse.WatchedAttributes == null
                || !otherCorpse.WatchedAttributes.GetBool("harvested", false);
        }

        bool SkinActorOverlapsOtherCorpse(Vec3d actorFeet, Entity otherCorpse)
        {
            if (actorFeet == null || entity?.Pos == null || entity.SelectionBox == null
                || !IsActiveCorpseObstacle(otherCorpse, null))
                return false;

            Cuboidf actorBox = entity.SelectionBox;
            Cuboidf corpseBox = otherCorpse.SelectionBox;
            const double clearance = 0.035d;
            double actorMinX = actorFeet.X + actorBox.X1;
            double actorMaxX = actorFeet.X + actorBox.X2;
            double actorMinY = actorFeet.Y + actorBox.Y1;
            double actorMaxY = actorFeet.Y + actorBox.Y2;
            double actorMinZ = actorFeet.Z + actorBox.Z1;
            double actorMaxZ = actorFeet.Z + actorBox.Z2;

            double corpseMinX = otherCorpse.Pos.X + corpseBox.X1 - clearance;
            double corpseMaxX = otherCorpse.Pos.X + corpseBox.X2 + clearance;
            double corpseMinY = otherCorpse.Pos.Y + corpseBox.Y1 - clearance;
            double corpseMaxY = otherCorpse.Pos.Y + corpseBox.Y2 + clearance;
            double corpseMinZ = otherCorpse.Pos.Z + corpseBox.Z1 - clearance;
            double corpseMaxZ = otherCorpse.Pos.Z + corpseBox.Z2 + clearance;

            return actorMaxX > corpseMinX && actorMinX < corpseMaxX
                && actorMaxY > corpseMinY && actorMinY < corpseMaxY
                && actorMaxZ > corpseMinZ && actorMinZ < corpseMaxZ;
        }

        Entity FindCorpseBlockingSkinSegment(Vec3d from, Vec3d to, Entity targetCorpse,
            Entity[] nearbyCorpses, bool allowEscapeFromInitialOverlap)
        {
            if (from == null || to == null || entity?.Pos == null
                || nearbyCorpses == null || nearbyCorpses.Length == 0)
                return null;

            double dx = to.X - from.X;
            double dy = to.Y - from.Y;
            double dz = to.Z - from.Z;
            double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            int samples = Math.Max(1, (int)Math.Ceiling(distance / 0.20d));

            foreach (Entity other in nearbyCorpses)
            {
                if (!IsActiveCorpseObstacle(other, targetCorpse)) continue;
                // El destino debe quedar libre incluso cuando el tramo es de longitud cero.
                if (SkinActorOverlapsOtherCorpse(to, other)) return other;

                bool startsOverlapping = SkinActorOverlapsOtherCorpse(from, other);
                double ignoreUntil = allowEscapeFromInitialOverlap && startsOverlapping
                    ? Math.Min(0.45d, distance * 0.5d) : 0d;
                for (int i = 0; i <= samples; i++)
                {
                    double travelled = distance * i / samples;
                    if (travelled <= ignoreUntil) continue;
                    double t = i / (double)samples;
                    Vec3d sample = new Vec3d(from.X + dx * t, from.Y + dy * t, from.Z + dz * t);
                    if (SkinActorOverlapsOtherCorpse(sample, other)) return other;
                }
            }
            return null;
        }

        int CountNearbyStackedCorpses(Entity targetCorpse, Entity[] nearbyCorpses)
        {
            if (targetCorpse?.Pos == null || targetCorpse.SelectionBox == null || nearbyCorpses == null)
                return 0;

            Cuboidf targetBox = targetCorpse.SelectionBox;
            double minX = targetCorpse.Pos.X + targetBox.X1 - 0.35d;
            double maxX = targetCorpse.Pos.X + targetBox.X2 + 0.35d;
            double minY = targetCorpse.Pos.Y + targetBox.Y1 - 0.45d;
            double maxY = targetCorpse.Pos.Y + targetBox.Y2 + 0.45d;
            double minZ = targetCorpse.Pos.Z + targetBox.Z1 - 0.35d;
            double maxZ = targetCorpse.Pos.Z + targetBox.Z2 + 0.35d;
            int count = 0;

            foreach (Entity other in nearbyCorpses)
            {
                if (!IsActiveCorpseObstacle(other, targetCorpse)) continue;
                if (other.Pos.Dimension != targetCorpse.Pos.Dimension) continue;
                Cuboidf box = other.SelectionBox;
                double otherMinX = other.Pos.X + box.X1;
                double otherMaxX = other.Pos.X + box.X2;
                double otherMinY = other.Pos.Y + box.Y1;
                double otherMaxY = other.Pos.Y + box.Y2;
                double otherMinZ = other.Pos.Z + box.Z1;
                double otherMaxZ = other.Pos.Z + box.Z2;
                if (otherMaxX > minX && otherMinX < maxX
                    && otherMaxY > minY && otherMinY < maxY
                    && otherMaxZ > minZ && otherMinZ < maxZ)
                    count++;
            }
            return count;
        }

        bool IsGuardSkinRouteClearOfCorpseStack(Vec3d origin, List<PathStep> route,
            Entity targetCorpse, Entity[] nearbyCorpses, out Entity blocker)
        {
            blocker = null;
            if (origin == null || route == null) return false;
            Vec3d previous = origin;
            bool firstSegment = true;
            foreach (PathStep step in route)
            {
                if (step.Target == null) return false;
                blocker = FindCorpseBlockingSkinSegment(previous, step.Target, targetCorpse,
                    nearbyCorpses, firstSegment);
                if (blocker != null) return false;
                previous = step.Target;
                firstSegment = false;
            }
            return true;
        }

        /// <summary>
        /// Recalcula el acceso al mismo cadáver al reanudar CorpseSalvage. No reclama ni
        /// libera tareas: solo valida geometría y devuelve un punto/ruta para TrySkin.
        /// Así la suspensión del coordinador no puede reutilizar un waypoint obsoleto.
        /// </summary>
        bool TryFindResumedGuardSkinAccess(Entity targetCorpse, out Vec3d stand,
            out List<PathStep> route, out string detail)
        {
            stand = null;
            route = null;
            detail = "sin detalle";
            if (targetCorpse?.Pos == null || entity?.Pos == null || sapi?.World == null)
            {
                detail = "objetivo o mundo no disponible";
                return false;
            }
            if (targetCorpse.WatchedAttributes != null
                && targetCorpse.WatchedAttributes.GetBool("harvested", false))
            {
                detail = "el cadáver ya fue cosechado durante la suspensión";
                return false;
            }

            Vec3d origin = entity.Pos.XYZ;
            float radius = (float)GuardSkinExcursionMaxDistance;
            Entity[] found = sapi.World.GetEntitiesAround(origin, radius, radius,
                e => e != null && e != entity && !e.Alive && e.Code != null
                    && e.Pos != null && e.Pos.Dimension == entity.Pos.Dimension
                    && (e.WatchedAttributes == null || !e.WatchedAttributes.GetBool("harvested", false)));
            var nearbyList = found == null ? new List<Entity>() : new List<Entity>(found);
            bool targetIncluded = false;
            foreach (Entity other in nearbyList)
            {
                if (other == targetCorpse || other.EntityId == targetCorpse.EntityId)
                {
                    targetIncluded = true;
                    break;
                }
            }
            if (!targetIncluded) nearbyList.Add(targetCorpse);
            Entity[] nearby = nearbyList.ToArray();

            int stackedNeighbors = CountNearbyStackedCorpses(targetCorpse, nearby);
            bool hasCorpseStack = stackedNeighbors > 0;
            const int normalStandChecks = 2;
            int standChecks = hasCorpseStack ? 4 : normalStandChecks;
            int expansionLimit = hasCorpseStack ? 1750 : 0;
            SkinPathSearchBudget sharedBudget = hasCorpseStack
                ? new SkinPathSearchBudget { RemainingExpansions = MaxExpand } : null;
            int approachRejected = 0;
            int routeRejected = 0;
            Entity lastBlocker = null;

            System.Func<Vec3d, bool> standFilter = p =>
            {
                if (!CanSkinFromStand(p, targetCorpse)) return false;
                Entity blocker = FindCorpseBlockingSkinSegment(origin, p, targetCorpse, nearby,
                    allowEscapeFromInitialOverlap: true);
                if (blocker == null) return true;
                approachRejected++;
                lastBlocker = blocker;
                return false;
            };
            System.Func<List<PathStep>, bool> pathFilter = candidatePath =>
            {
                if (IsGuardSkinRouteClearOfCorpseStack(origin, candidatePath, targetCorpse, nearby,
                    out Entity blocker)) return true;
                routeRejected++;
                if (blocker != null) lastBlocker = blocker;
                return false;
            };

            stand = FindAccessibleStandNear(targetCorpse.Pos.AsBlockPos, 1, true, standChecks,
                null, standFilter, 0.3, out route, rejectEmptyPathOutsideArrival: true,
                pathExpansionLimit: expansionLimit, pathFilter: pathFilter,
                sharedPathBudget: sharedBudget);

            if (stand == null || route == null || !CanSkinFromStand(stand, targetCorpse))
            {
                detail = "sin punto/ruta libre; accesosDirectosBloqueados=" + approachRejected
                    + "; rutasConColisión=" + routeRejected
                    + "; vecinosApilados=" + stackedNeighbors
                    + "; expansionesRestantes=" + (sharedBudget?.RemainingExpansions ?? -1)
                    + "; bloqueador=" + (lastBlocker?.Code?.ToString() ?? "ninguno");
                stand = null;
                route = null;
                return false;
            }

            detail = "punto=" + stand + "; pasos=" + route.Count
                + "; vecinosApilados=" + stackedNeighbors
                + "; accesosDescartados=" + (approachRejected + routeRejected);
            return true;
        }

        /// <summary>
        /// Para Guardia/Trabajo, busca cadáveres en una esfera móvil de 20 bloques
        /// centrada en el NPC y solo acepta aquellos con una posición adyacente cuya
        /// ruta A* ya haya sido confirmada por la navegación unificada.
        /// </summary>
        Entity FindNearestAccessibleGuardCorpse(out Vec3d accessibleStand, out List<PathStep> accessiblePath)
        {
            accessibleStand = null;
            accessiblePath = null;
            Vec3d origin = entity.Pos.XYZ;
            // Primero contamos entidades muertas sin filtrar por harvestable. Así el log
            // distingue "no hay cuerpos" de "hay cuerpos, pero no tienen drops que el
            // sistema pueda recoger"; antes ambos casos parecían el mismo fallo.
            Entity[] nearby = sapi.World.GetEntitiesAround(origin, 20f, 20f,
                e => e != null && e != entity && !e.Alive && e.Code != null);
            if (nearby == null || nearby.Length == 0)
            {
                LogCd("skin-guard-scan-empty", 15f,
                    "escaneo de desollado del Guardia: no hay entidades muertas dentro de 20 bloques");
                return null;
            }

            Array.Sort(nearby, (a, b) =>
            {
                double da = origin.SquareDistanceTo(a.Pos.X, a.Pos.Y, a.Pos.Z);
                double db = origin.SquareDistanceTo(b.Pos.X, b.Pos.Y, b.Pos.Z);
                return da.CompareTo(db);
            });

            const double maxDistanceSq = 20.0 * 20.0;
            const int maxCorpseCandidates = 3;
            const int maxStandPathChecks = 2;
            SkinPathSearchBudget stackedPathBudget = new SkinPathSearchBudget
            {
                RemainingExpansions = MaxExpand
            };
            int testedCandidates = 0;
            int alreadyHarvested = 0;
            int coolingDown = 0;
            int tooHard = 0;
            int withoutDrops = 0;
            int outsideMode = 0;
            int failedAccess = 0;

            foreach (Entity candidate in nearby)
            {
                if (stackedPathBudget.RemainingExpansions <= 0) break;
                if (candidate == null) continue;
                if (origin.SquareDistanceTo(candidate.Pos.X, candidate.Pos.Y, candidate.Pos.Z) > maxDistanceSq)
                    continue;
                if (candidate.WatchedAttributes.GetBool("harvested", false))
                {
                    alreadyHarvested++;
                    continue;
                }
                if (IsCorpseAccessCoolingDown(candidate.EntityId))
                {
                    coolingDown++;
                    continue;
                }
                if (CorpseTooHard(candidate))
                {
                    tooHard++;
                    continue;
                }
                BlockDropItemStack[] drops = GetHarvestDrops(candidate);
                if (drops == null || drops.Length == 0)
                {
                    withoutDrops++;
                    continue;
                }
                if (!CanSkinInCurrentMode(candidate))
                {
                    outsideMode++;
                    continue;
                }
                if (testedCandidates >= maxCorpseCandidates) break;

                // Si hay cadáveres apilados junto al objetivo, probar más lados, pero
                // descartar primero los corredores que atraviesan sus cajas físicas.
                // Así evitamos gastar MaxExpand en una aproximación que el cuerpo de
                // otro cadáver bloquea aunque A* solo vea el terreno y los bloques.
                int stackedNeighbors = CountNearbyStackedCorpses(candidate, nearby);
                bool hasCorpseStack = stackedNeighbors > 0;
                if (hasCorpseStack && stackedPathBudget.RemainingExpansions <= 0) break;
                testedCandidates++;
                int skinStandChecks = hasCorpseStack ? 4 : maxStandPathChecks;
                int skinExpansionLimit = hasCorpseStack ? Math.Min(1750, stackedPathBudget.RemainingExpansions) : 0;
                int stackApproachRejected = 0;
                int stackRouteRejected = 0;
                Entity lastStackingBlocker = null;
                System.Func<Vec3d, bool> skinStandFilter = p =>
                {
                    if (!CanSkinFromStand(p, candidate)) return false;
                    Entity blocker = FindCorpseBlockingSkinSegment(origin, p, candidate, nearby,
                        allowEscapeFromInitialOverlap: true);
                    if (blocker == null) return true;
                    stackApproachRejected++;
                    lastStackingBlocker = blocker;
                    return false;
                };
                System.Func<List<PathStep>, bool> skinRouteFilter = route =>
                {
                    if (IsGuardSkinRouteClearOfCorpseStack(origin, route, candidate, nearby,
                        out Entity blocker)) return true;
                    stackRouteRejected++;
                    if (blocker != null) lastStackingBlocker = blocker;
                    return false;
                };

                Vec3d stand = FindAccessibleStandNear(candidate.Pos.AsBlockPos, 1, true,
                    skinStandChecks, null, skinStandFilter, 0.3,
                    out List<PathStep> route, rejectEmptyPathOutsideArrival: true,
                    pathExpansionLimit: skinExpansionLimit, pathFilter: skinRouteFilter,
                    sharedPathBudget: hasCorpseStack ? stackedPathBudget : null);
                if (stand == null || route == null || !CanSkinFromStand(stand, candidate))
                {
                    failedAccess++;
                    if (stackApproachRejected > 0 || stackRouteRejected > 0)
                    {
                        LogCd("skin-guard-stack-blocked-" + candidate.EntityId, 15f,
                            "descarto accesos de desollado bloqueados por otros cadáveres; objetivo="
                            + candidate.Code + " (#" + candidate.EntityId + ")"
                            + "; bloqueador=" + (lastStackingBlocker?.Code?.ToString() ?? "desconocido")
                            + (lastStackingBlocker != null ? " (#" + lastStackingBlocker.EntityId + ")" : "")
                            + "; accesosDirectosBloqueados=" + stackApproachRejected
                            + "; rutasConColisión=" + stackRouteRejected
                            + "; vecinosApilados=" + stackedNeighbors
                            + "; A* limitado por intento=" + (hasCorpseStack ? skinExpansionLimit : MaxExpand));
                    }
                    RegisterCorpseAccessFailure(candidate, true);
                    continue;
                }
                if (hasCorpseStack && (stackApproachRejected > 0 || stackRouteRejected > 0))
                    LogCd("skin-guard-stack-alternative-" + candidate.EntityId, 10f,
                        "encontré un acceso alternativo al cadáver evitando la pila; lados descartados="
                        + (stackApproachRejected + stackRouteRejected)
                        + "; vecinosApilados=" + stackedNeighbors + "; punto=" + stand);

                accessibleStand = stand;
                accessiblePath = route;
                return candidate;
            }

            LogCd("skin-guard-scan-summary", 15f,
                "escaneo de desollado del Guardia: muertos=" + nearby.Length
                + "; sinDropsHarvestable=" + withoutDrops
                + "; yaCosechados=" + alreadyHarvested
                + "; enfriamientoAcceso=" + coolingDown
                + "; agua/terreno=" + tooHard
                + "; fueraDelModo=" + outsideMode
                + "; rutasFallidas=" + failedAccess
                + "; rutasComprobadas=" + testedCandidates);
            return null;
        }

        bool TryFindNewSkinCandidate(out Entity corpse, out Vec3d accessibleStand, out List<PathStep> accessiblePath)
        {
            corpse = null;
            accessibleStand = null;
            accessiblePath = null;
            if (FindToolSlot(EnumTool.Knife) == null)
            {
                LogCd("skin-guard-no-knife", 30f,
                    "no puedo iniciar el desollado: el acompañante no lleva un cuchillo utilizable en su inventario");
                return false;
            }
            if (FreeStorageSlots() < 2d)
            {
                LogCd("skin-guard-no-capacity", 30f,
                    "pospongo el desollado: hacen falta al menos dos espacios libres en el inventario");
                return false;
            }

            if (IsGuardWorkProfile())
            {
                // Para Guardia no basta con detectar el cadáver: el punto adyacente y
                // su ruta A* deben estar confirmados antes de solicitar CorpseSalvage.
                corpse = FindNearestAccessibleGuardCorpse(out accessibleStand, out accessiblePath);
            }
            else
            {
                corpse = sapi.World.GetNearestEntity(entity.Pos.XYZ, 20f, 6f,
                    e => IsLootableCorpse(e) && CanSkinInCurrentMode(e));
                if (corpse != null && (!IsLootableCorpse(corpse) || !CanSkinInCurrentMode(corpse)))
                    corpse = null;
            }

            return corpse != null;
        }

        void ScheduleSkinNoCandidateRetry(string reason)
        {
            skinEmptyScanFailures = Math.Min(3, skinEmptyScanFailures + 1);
            skinScan = Math.Min(15f, 5f * skinEmptyScanFailures); // 5 s, 10 s, luego 15 s
            LogCd("skin-no-usable-corpse", 15f,
                "no solicito la tarea de desollado porque no confirmé un cadáver utilizable; "
                + (reason ?? "sin detalle") + "; próximo escaneo en " + skinScan.ToString("0") + " s");
        }

        /// <summary>
        /// Follow normal no recolecta cadáveres. Guardian/Escort conserva la política
        /// heredada de desollado cercano; Guardia puede iniciar excursiones desde su puesto.
        /// </summary>
        bool CanSkinInCurrentMode(Entity corpse)
        {
            if (corpse == null) return false;
            bool sameSuspendedTarget = (skinSuspendedByPriority || skinPriorityTaskResumed
                || skinSuspendedForStorage) && job == Job.Skin && skinTarget == corpse;

            if (IsFollowOwnerProfile()) return false;

            if (comp.Order == CompanionOrder.Follow)
            {
                Entity owner = (sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer)?.Entity;
                if (owner == null) return false;

                // Este camino solo lo conserva Guardian/Escort: el Follow normal ya salió
                // arriba. La modalidad de escolta puede retomar el mismo cadáver cercano;
                // no se amplía el permiso a una búsqueda de recolección general.
                if (sameSuspendedTarget)
                    return owner.Pos.XYZ.DistanceTo(corpse.Pos.XYZ) <= 12.0;
                return entity.Pos.XYZ.DistanceTo(owner.Pos.XYZ) <= 10.0
                    && entity.Pos.XYZ.DistanceTo(corpse.Pos.XYZ) <= 5.0
                    && owner.Pos.XYZ.DistanceTo(corpse.Pos.XYZ) <= 12.0;
            }

            if (IsGuardWorkProfile())
            {
                // El cadáver se validó al elegirlo (radio del puesto y alcance de 20 bloques en línea
                // recta). Pero la ruta A* puede rodear: 48 pasos para 17 bloques, con escaleras que
                // primero se alejan del cadáver. Repetir la comprobación recta desde la posición
                // ACTUAL cancelaba el desollado a los pocos pasos, la patrulla volvía a bajar, el
                // escaneo lo elegía de nuevo y el Guardia subía y bajaba la escalera sin fin. Una vez
                // iniciado, el mismo cadáver conserva el permiso (con un tope de seguridad) mientras
                // el propio cadáver siga dentro del puesto o la excursión ya esté autorizada.
                bool underway = job == Job.Skin && skinTarget == corpse;
                if (underway && !sameSuspendedTarget)
                {
                    return (guardSkinExcursion || InsideGuardRadius(corpse.Pos.XYZ, PatrolCenter()))
                        && entity.Pos.XYZ.DistanceTo(corpse.Pos.XYZ) <= GuardSkinExcursionMaxDistance;
                }

                bool alreadyOnExcursion = (guardSkinExcursion || sameSuspendedTarget)
                    && job == Job.Skin && skinTarget == corpse;
                return (alreadyOnExcursion || InsideGuardRadius(entity.Pos.XYZ, PatrolCenter()))
                    && (sameSuspendedTarget || entity.Pos.XYZ.DistanceTo(corpse.Pos.XYZ) <= 20.0);
            }

            return comp.Order == CompanionOrder.Work;
        }

        /// <summary>
        /// Detiene solamente el movimiento/equipo del desollado cuando una tarea de mayor
        /// prioridad toma el coordinador. No borra skinTarget ni el tiempo ya invertido.
        /// </summary>
        bool SuspendSkinForPriorityInterruption(string reason)
        {
            if (job != Job.Skin || skinTarget == null || !IsLootableCorpse(skinTarget))
                return false;

            skinSuspendedByPriority = true;
            skinPriorityTaskResumed = false;
            skinAccessNeedsRevalidation = IsGuardWorkProfile();
            if (IsGuardWorkProfile())
            {
                // El objetivo ya fue validado para una excursión del Guardia. Una retirada
                // puede sacarlo momentáneamente del círculo del puesto; conservar el mismo
                // cadáver autoriza el regreso una vez que la amenaza haya sido resuelta.
                guardSkinExcursion = true;
            }
            SetHeld(null);
            StopNav();
            LogCd("skin-priority-suspend-" + skinTarget.EntityId, 3f,
                "suspendo desollado por " + (reason ?? "prioridad superior")
                + "; conservo cadáver=" + skinTarget.EntityId
                + " y progreso=" + skinElapsed.ToString("0.0")
                + "/" + skinDuration.ToString("0.0") + " s");
            return true;
        }

        /// <summary>
        /// Si un cadáver está oculto dentro de hojas o un arbusto ornamental, abre un pequeño
        /// corredor alrededor del cuerpo. Excluye árboles frutales y arbustos con cosecha.
        /// </summary>
        bool TryClearFoliageForCorpse(Entity corpse)
        {
            if (corpse == null || foliageClearCd > 0) return false;
            Vec3d from = entity.Pos.XYZ;
            Vec3d to = corpse.Pos.XYZ;
            double dx = to.X - from.X, dz = to.Z - from.Z;
            if (dx * dx + dz * dz > 20.25) return false; // no despejar vegetación a distancia

            IBlockAccessor ba = sapi.World.BlockAccessor;
            int steps = Math.Max(2, (int)Math.Ceiling(Math.Sqrt(dx * dx + dz * dz) * 4.0));
            for (int i = Math.Max(1, steps - 12); i <= steps; i++)
            {
                double t = i / (double)steps;
                double x = from.X + dx * t;
                double z = from.Z + dz * t;
                double yBase = from.Y + 0.75 + (to.Y - from.Y) * t;
                for (int h = -1; h <= 2; h++)
                {
                    int y = (int)Math.Floor(yBase + h * 0.45);
                    BlockPos p = new BlockPos((int)Math.Floor(x), y, (int)Math.Floor(z));
                    Block block = ba.GetBlock(p);
                    if (!IsClearableCorpseFoliage(block, p, ba)) continue;

                    ItemStack[] drops = block.GetDrops(sapi.World, p, null);
                    ba.BreakBlock(p, null, 0f); // los drops se calculan manualmente, sin duplicarlos
                    if (drops != null) foreach (ItemStack stack in drops) if (stack != null) AddCarry(stack);
                    foliageClearCd = 0.45f;
                    StopNav();
                    Log("aparté vegetación que bloqueaba el acceso al cadáver: " + block.Code);
                    return true;
                }
            }
            return false;
        }

        bool IsClearableCorpseFoliage(Block block, BlockPos pos, IBlockAccessor ba)
        {
            if (block == null || block.Id == 0 || block.IsLiquid() || block.Code == null) return false;
            BlockEntity be = ba.GetBlockEntity(pos);
            if (be is BlockEntityFruitTreePart || block.GetBEBehavior<BEBehaviorFruitingBush>(pos) != null) return false;
            if (block is BlockFruitTreeFoliage || block is BlockFruitTreeBranch
                || block.GetBehavior<BlockBehaviorFruitingBush>() != null) return false;

            string path = block.Code.Path.ToLowerInvariant();
            // Exclusiones por código antes de aceptar el material Leaves: algunos bloques
            // de frutos/hojas pueden no tener su BE cargado en el instante de la inspección.
            if (path.Contains("berry") || path.Contains("fruit") || path.Contains("crop")) return false;
            if (block.BlockMaterial == EnumBlockMaterial.Leaves) return true;
            if (block.BlockMaterial != EnumBlockMaterial.Plant) return false;

            // Solo arbustos/hojas ornamentales; no arranca flores ni plantas decorativas
            // altas que no estén identificadas como vegetación de arbusto.
            return path.Contains("bush") || path.Contains("shrub") || path.Contains("leaf") || path.Contains("leaves");
        }

        bool TrySkin(Entity prevalidatedCorpse = null, Vec3d prevalidatedStand = null,
            List<PathStep> prevalidatedPath = null)
        {
            // Rechazar antes de reclamar CorpseSalvage: una llamada directa que
            // encuentre overflow no debe crear un propietario sin acción ejecutable.
            if (HasStorageOverflowPending()) return false;
            if (!TaskCoordinatorRequireOwner(AutonomyIntent.CorpseSalvage, "TrySkin")) return false;
            if (job != Job.None && job != Job.Skin) return false;
            ItemSlot knife = FindToolSlot(EnumTool.Knife);
            if (knife == null)
            {
                if (job == Job.Skin) { ResetJob(); SetHeld(null); }
                return false;
            }

            if (FreeStorageSlots() < 2d)
            {
                if (job == Job.Skin && !skinSuspendedForStorage)
                {
                    skinSuspendedForStorage = true;
                    SetHeld(null);
                    StopNav();
                    TaskCoordinatorSuspendCurrent("necesito dos espacios libres para terminar el desollado; conservaré el cadáver y el progreso");
                }
                return false;
            }
            if (skinSuspendedForStorage)
            {
                skinSuspendedForStorage = false;
                skinAccessNeedsRevalidation = IsGuardWorkProfile();
                skinPriorityTaskResumed = true;
                TaskCoordinatorLogResume(AutonomyIntent.CorpseSalvage, "hay espacio de nuevo; retomo el mismo cadáver y su progreso");
            }

            if (job != Job.Skin)
            {
                // La selección y, para Guardia, la validación A* ya ocurrieron antes
                // de que el coordinador concediera CorpseSalvage. No buscar de nuevo aquí.
                if (prevalidatedCorpse == null
                    || !IsLootableCorpse(prevalidatedCorpse)
                    || !CanSkinInCurrentMode(prevalidatedCorpse))
                {
                    ScheduleSkinNoCandidateRetry("el cadáver dejó de ser utilizable antes de iniciar la tarea");
                    return false;
                }

                skinScan = 3f;
                skinEmptyScanFailures = 0;
                Entity corpse = prevalidatedCorpse;
                Vec3d accessibleStand = prevalidatedStand;
                skinTarget = corpse;
                skinStand = accessibleStand;
                skinAccessNeedsRevalidation = false;
                skinResumeAccessFailures = 0;
                if (IsGuardWorkProfile() && skinStand != null)
                {
                    double standDx = skinStand.X - entity.Pos.X;
                    double standDz = skinStand.Z - entity.Pos.Z;
                    Log("punto de desollado validado: cadáver=" + corpse.Code
                        + "; posición=" + skinStand
                        + "; distanciaInicial=" + Math.Sqrt(standDx * standDx + standDz * standDz).ToString("0.00"));
                }
                guardSkinExcursion = false;
                if (IsGuardWorkProfile())
                {
                    BlockPos guardSkinCenter = PatrolCenter();
                    bool routeLeavesGuardRadius = false;
                    if (prevalidatedPath != null)
                    {
                        foreach (PathStep step in prevalidatedPath)
                        {
                            if (step.Target != null && !InsideGuardRadius(step.Target, guardSkinCenter))
                            {
                                routeLeavesGuardRadius = true;
                                break;
                            }
                        }
                    }
                    // La ruta A* ya se validó. Si necesita salir temporalmente de la esfera
                    // para rodear una pared o subir una escalera, no debe activar el retorno
                    // al puesto a mitad del trayecto.
                    guardSkinExcursion = !InsideGuardRadius(corpse.Pos.XYZ, guardSkinCenter)
                        || (skinStand != null && !InsideGuardRadius(skinStand, guardSkinCenter))
                        || routeLeavesGuardRadius;
                }
                skinElapsed = 0;
                skinSwing = 0;
                skinDuration = 0;
                job = Job.Skin;
                Log("voy a desollar " + corpse.Code + " con " + knife.Itemstack.Collectible.Code);
                if (guardSkinExcursion)
                {
                    double distance = entity.Pos.XYZ.DistanceTo(corpse.Pos.XYZ);
                    Log("inicio excursión temporal de desollado fuera del puesto; cadáver a "
                        + distance.ToString("0.0") + " bloques, conservaré el hogar y volveré a la patrulla al terminar");
                }
            }

            // Una suspensión puede cambiar la posición del NPC, la pila de cadáveres o
            // el espacio libre alrededor del objetivo. Revalidar el mismo cadáver antes
            // de reutilizar su antiguo stand; no perder skinElapsed/skinDuration.
            if (job == Job.Skin && skinAccessNeedsRevalidation && IsGuardWorkProfile()
                && IsLootableCorpse(skinTarget) && CanSkinInCurrentMode(skinTarget))
            {
                if (TryFindResumedGuardSkinAccess(skinTarget, out Vec3d resumedStand,
                    out List<PathStep> resumedPath, out string revalidationDetail))
                {
                    skinStand = resumedStand;
                    prevalidatedStand = resumedStand;
                    prevalidatedPath = resumedPath;
                    skinAccessNeedsRevalidation = false;
                    skinResumeAccessFailures = 0;
                    Log("revalidé el acceso al mismo cadáver al reanudar el desollado; "
                        + revalidationDetail + "; progreso conservado="
                        + skinElapsed.ToString("0.0") + "/" + skinDuration.ToString("0.0") + " s");
                }
                else
                {
                    skinResumeAccessFailures++;
                    skinPriorityTaskResumed = false;
                    SetHeld(null);
                    StopNav();
                    if (skinResumeAccessFailures >= 3)
                    {
                        Entity failedCorpse = skinTarget;
                        RegisterCorpseAccessFailure(failedCorpse, true);
                        ResetJob();
                        ScheduleSkinNoCandidateRetry("tres revalidaciones de reanudación sin acceso libre; "
                            + revalidationDetail);
                        TaskCoordinatorComplete(AutonomyIntent.CorpseSalvage,
                            "acceso al cadáver obstruido tras tres reanudaciones");
                        Log("abandono temporal del cadáver tras tres revalidaciones fallidas; se conserva el cooldown "
                            + "para probar otro cuerpo sin bloquear el coordinador");
                    }
                    else
                    {
                        skinResumeAccessRetryTimer = 8f;
                        TaskCoordinatorYieldCorpseSalvageForRetry(
                            "acceso obstruido al reanudar; conservaré objetivo y progreso para reintentar");
                        LogCd("skin-resume-access-retry-" + skinTarget.EntityId, 8f,
                            "no reanudo el movimiento hacia el cadáver porque el acceso cambió durante la suspensión; "
                            + revalidationDetail + "; mantengo el mismo objetivo y "
                            + skinElapsed.ToString("0.0") + "/" + skinDuration.ToString("0.0")
                            + " s; reintentaré tras 8 s");
                    }
                    return false;
                }
            }

            // Si cambia la orden o el jugador se aleja, cancela el desollado y retoma el rol.
            if (!IsLootableCorpse(skinTarget) || !CanSkinInCurrentMode(skinTarget))
            {
                ResetJob(); SetHeld(null);
                // Sin espera, el siguiente escaneo volvía a elegir el mismo cadáver en el acto.
                ScheduleSkinNoCandidateRetry("el cadáver dejó de cumplir las condiciones durante la aproximación");
                return false;
            }
            if (TryClearFoliageForCorpse(skinTarget)) return true;
            knife = EnsureInHotbar(knife);

            Vec3d cp = skinTarget.Pos.XYZ;
            double dx = cp.X - entity.Pos.X, dz = cp.Z - entity.Pos.Z;
            // El navegador calcula superficies de apoyo con una tolerancia vertical
            // de hasta 1.25 bloques. Mantener la misma tolerancia aquí evita que el
            // trabajador rechace una posición que A* ya considera la misma superficie
            // y entre en un ciclo de rutas vacías junto al cadáver.
            // El límite real de interacción sigue validándose por separado abajo.
            bool atValidatedStand = skinStand == null || Reached(skinStand, 0.8, 1.25);
            bool corpseInSkinRange = Math.Sqrt(dx * dx + dz * dz) <= 1.8
                && Math.Abs(cp.Y - entity.Pos.Y) <= 2.5;
            if (!corpseInSkinRange || !atValidatedStand)
            {
                SetHeld(null);
                // Guardia debe llegar a la posición adyacente cuya ruta A* se validó
                // antes de aceptar el cadáver; no basta con acercarse a distancia de interacción.
                if (prevalidatedPath != null && skinStand != null)
                    GoToWithPreparedPath(skinStand, WalkSpeed, 0.25f, prevalidatedPath);
                else
                    GoTo(skinStand ?? cp, WalkSpeed, skinStand != null ? 0.25f : 1.0f, 1.5);
                if (skinStand != null)
                {
                    double standDx = skinStand.X - entity.Pos.X;
                    double standDz = skinStand.Z - entity.Pos.Z;
                    double corpseDistance = entity.Pos.XYZ.DistanceTo(cp);
                    LogCd("skin-approach-" + skinTarget.EntityId, 5f,
                        "me aproximo al punto validado de desollado; distanciaPunto="
                        + Math.Sqrt(standDx * standDx + standDz * standDz).ToString("0.00")
                        + "; diferenciaVerticalPunto=" + Math.Abs(skinStand.Y - entity.Pos.Y).ToString("0.00")
                        + "; distanciaCadáver=" + corpseDistance.ToString("0.00")
                        + "; punto=" + skinStand + "; posición=" + entity.Pos.XYZ);
                }
                return true;
            }

            StopNav();
            FaceTowards(cp.X, cp.Z);
            SetHeld(knife.Itemstack);

            // ItemKnife vanilla mantiene la interacción durante:
            // GetKnifeHarvestingSpeed(slot) * IHarvestable.GetHarvestDuration(slot, entity) + 0.15s.
            // EntityBehaviorHarvestable usa 5 segundos base, ajustados por la estadística
            // animalHarvestingTime del trabajador. No usamos el valor fijo de 3 segundos.
            if (skinDuration <= 0)
                skinDuration = GetVanillaSkinningDuration(knife, skinTarget);

            skinElapsed += dtNow;
            skinSwing -= dtNow;
            if (skinSwing <= 0)
            {
                skinSwing = 0.8f;
                IHarvestable harvestable = skinTarget.GetInterface<IHarvestable>();
                string skinAnimation = harvestable?.HarvestAnimation;
                if (string.IsNullOrWhiteSpace(skinAnimation)) skinAnimation = "knifecut";
                PlayOnce(skinAnimation, 0.7f);
            }
            if (skinElapsed < skinDuration) return true;

            LootCorpse(skinTarget, knife);
            ResetJob();
            SetHeld(null);
            return true;
        }

        float GetVanillaSkinningDuration(ItemSlot knife, Entity corpse)
        {
            IHarvestable harvestable = corpse?.GetInterface<IHarvestable>();
            float harvestDuration = 5f;
            try
            {
                if (harvestable != null)
                    harvestDuration = harvestable.GetHarvestDuration(knife, entity);
                else
                    harvestDuration *= entity.Stats.GetBlended("animalHarvestingTime");
            }
            catch (Exception ex)
            {
                LogCd("skin-duration", 60f, "no pude consultar la duración vanilla del cadáver; uso 5 segundos: " + ex.Message);
                harvestDuration = 5f;
            }

            float knifeSpeed = 1f;
            try
            {
                if (knife?.Itemstack?.Collectible is ItemKnife vanillaKnife)
                {
                    // Llama directamente al mismo método público que usa ItemKnife vanilla.
                    knifeSpeed = vanillaKnife.GetKnifeHarvestingSpeed(knife);
                }
                else if (knife?.Itemstack?.Collectible != null)
                {
                    // Mismo cálculo de ItemKnife.GetKnifeHarvestingSpeed para cuchillos de mods.
                    Dictionary<EnumBlockMaterial, float> speeds = knife.Itemstack.Collectible.GetMiningSpeeds(knife);
                    float plantSpeed = 1f;
                    if (speeds != null && speeds.TryGetValue(EnumBlockMaterial.Plant, out float configured) && configured > 0)
                        plantSpeed = configured;
                    float denominator = ((plantSpeed - 1f) * 0.5f) + 1f;
                    knifeSpeed = denominator > 0 ? 1f / denominator : 1f;
                }
            }
            catch (Exception ex)
            {
                LogCd("skin-knife-speed", 60f, "no pude consultar el multiplicador vanilla del cuchillo; uso velocidad normal: " + ex.Message);
                knifeSpeed = 1f;
            }

            if (!(harvestDuration > 0) || float.IsNaN(harvestDuration) || float.IsInfinity(harvestDuration)) harvestDuration = 5f;
            if (!(knifeSpeed > 0) || float.IsNaN(knifeSpeed) || float.IsInfinity(knifeSpeed)) knifeSpeed = 1f;

            // ItemKnife.OnHeldInteractStep deja terminar 0.15 s después del umbral de
            // GetKnifeHarvestingSpeed * GetHarvestDuration; el servidor completa entonces.
            return Math.Max(0.25f, knifeSpeed * harvestDuration + 0.15f);
        }

        void LootCorpse(Entity corpse, ItemSlot knife)
        {
            if (corpse != null) badCorpses.Remove(corpse.EntityId);
            BlockDropItemStack[] drops = GetHarvestDrops(corpse);
            int total = 0;
            if (drops != null)
            {
                foreach (BlockDropItemStack d in drops)
                {
                    ItemStack st = d?.GetNextItemStack(1f);
                    if (st == null || st.StackSize <= 0) continue;
                    total += st.StackSize;
                    AddCarry(st);
                }
            }
            corpse.WatchedAttributes.SetBool("harvested", true);
            corpse.WatchedAttributes.MarkPathDirty("harvested");
            WearItem(knife, 1);
            Log("desollado " + corpse.Code + ": " + total + " objetos");

            // El jugador provoca este mismo cierre cuando vacía el inventario
            // harvestable: si está vacío y el cadáver tiene deaddecay, se llama
            // a DecayNow(). Aquí el botín se genera fuera del inventario vanilla,
            // por lo que solicitamos la descomposición solo después de AddCarry()
            // para cada pila (incluidos los excedentes que se dejan en el suelo).
            // No usamos SetHarvested() ni eliminamos la entidad directamente.
            EntityBehaviorDeadDecay deadDecay = corpse.GetBehavior<EntityBehaviorDeadDecay>();
            if (deadDecay != null)
            {
                try
                {
                    deadDecay.DecayNow();
                    Log("cadáver " + corpse.Code + ": descomposición inmediata solicitada tras recoger el botín");
                }
                catch (Exception ex)
                {
                    // Si un comportamiento de descomposición de un mod falla, no
                    // forzamos el borrado: el cadáver conserva su ciclo normal.
                    Log("no pude activar la descomposición inmediata de " + corpse.Code
                        + "; conservará su ciclo normal: " + ex.Message);
                }
            }
            else
            {
                // Sin deaddecay no existe un bloque de descomposición vanilla que
                // podamos respetar; dejamos que esa entidad siga su ciclo normal.
                Log("cadáver " + corpse.Code + " no tiene EntityBehaviorDeadDecay; no fuerzo su eliminación");
            }
        }

        // =====================================================================
        // Patrullero: combate cuerpo a cuerpo + arquería opcional.
        // Guardia y Escolta comparten la misma táctica; Escolta conserva la detección
        // de amenazas alrededor del dueño y el resto de su comportamiento de seguimiento.
        // =====================================================================
        void TraceCombatTargetAcquired(Entity foe, Vec3d approachStand)
        {
            if (foe == null) return;
            combatTargetScanMissTargetId = 0L;
            combatTargetScanMissSinceMs = 0L;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            string code = foe.Code?.Path ?? foe.GetType().Name;
            bool changed = combatDiagnosticTargetEntityId != foe.EntityId;
            if (changed)
            {
                Entity previousFocus = combatDiagnosticTargetEntityId != 0L
                    ? sapi?.World?.GetEntityById(combatDiagnosticTargetEntityId)
                    : (deferredCombatTargetEntityId != 0L
                        ? sapi?.World?.GetEntityById(deferredCombatTargetEntityId) : null);
                bool isImmediateAttacker = comp?.IsRecentCombatAttacker(foe) == true
                    && entity?.Pos != null
                    && entity.Pos.XYZ.SquareDistanceTo(foe.Pos.X, foe.Pos.Y, foe.Pos.Z)
                        <= CombatRecentAttackerInterruptDistance * CombatRecentAttackerInterruptDistance;
                if (isImmediateAttacker)
                {
                    if (previousFocus != null && previousFocus.Alive
                        && previousFocus.EntityId != foe.EntityId)
                    {
                        // Si estamos retomando el foco que había quedado pospuesto,
                        // primero retiramos esa reserva antigua y después posponemos el
                        // foco que acabamos de abandonar. DeferCombatTarget conserva por
                        // diseño una reserva viva; sin este orden, la reserva antigua
                        // se protegía a sí misma, luego se borraba al retomarla y dejaba
                        // libre otra vez el cambio entre los mismos dos atacantes.
                        if (deferredCombatTargetEntityId == foe.EntityId)
                            ClearDeferredCombatTarget("retomé el foco anterior y transfiero la reserva al objetivo que acabo de interrumpir");
                        DeferCombatTarget(previousFocus, now);
                        RecordCombatTargetPriorityOutcomeOnce(foe, previousFocus);
                        Log("combate: priorizo al atacante que me hizo daño; id=" + foe.EntityId
                            + "; foco anterior pospuesto=" + previousFocus.EntityId
                            + "; lo retomaré cuando la amenaza cercana esté resuelta");
                    }
                    else
                    {
                        LogCd("combat-recent-attacker-acquired-" + foe.EntityId, 12f,
                            "combate: selecciono un atacante reciente por daño recibido; id=" + foe.EntityId
                            + "; distancia=" + entity.Pos.XYZ.DistanceTo(foe.Pos.XYZ).ToString("0.0"));
                    }
                }
                if (combatDiagnosticTargetEntityId != 0L)
                    TraceCombatTargetLost("el selector cambió a otra entidad");
                if (deferredCombatTargetEntityId == foe.EntityId)
                    ClearDeferredCombatTarget("retomé el objetivo que había quedado pospuesto");
                flyingMeleeTargetEntityId = 0L;

                combatDiagnosticTargetEntityId = foe.EntityId;
                combatDiagnosticTargetStartedMs = now;
                combatDiagnosticTargetCode = code;
            }

            combatDiagnosticTargetLastPosition = foe.Pos.XYZ.ToString();
            combatDiagnosticTargetLastApproach = approachStand?.ToString() ?? "directo/sin punto separado";
            combatDiagnosticTargetLastDistance = entity.Pos.XYZ.DistanceTo(foe.Pos.XYZ);
            if (changed)
            {
                double verticalDelta = foe.Pos.Y - entity.Pos.Y;
                Log("combate: objetivo confirmado; id=" + foe.EntityId
                    + "; tipo=" + code
                    + "; posiciónHostil=" + combatDiagnosticTargetLastPosition
                    + "; distancia=" + combatDiagnosticTargetLastDistance.ToString("0.0")
                    + "; deltaY=" + verticalDelta.ToString("0.0")
                    + "; vuelo=" + IsFlyingCombatTarget(foe)
                    + "; aproximación=" + combatDiagnosticTargetLastApproach
                    + "; posiciónAcompañante=" + entity.Pos.XYZ);
            }
        }

        // Consultado por el parche de daño para validar que el jugador ayuda contra
        // el mismo hostil que el compañero combate o del que se está replegando.
        internal bool IsCombatTarget(Entity target)
        {
            return target != null
                && entity != null
                && entity.World != null
                && target.World == entity.World
                && entity.Pos.Dimension == target.Pos.Dimension
                && (combatDiagnosticTargetEntityId == target.EntityId
                    || (guardThreatRetreating && guardThreatEntityId == target.EntityId)
                    || (fleeing && fleeThreatEntityId == target.EntityId));
        }

        // Durante una travesía acuática no permitir que WaterEscape preempta un
        // combate cuyo foco sigue validado. La navegación de combate utiliza el A*
        // mixto para alcanzar una posición de ataque; al perderse el foco, el escape
        // de emergencia vuelve a poder reclamar su prioridad normal.
        bool HasActiveCombatTargetForWaterTraversal()
        {
            if (!fighting || combatDiagnosticTargetEntityId == 0L
                || sapi?.World == null || entity?.Pos == null) return false;
            Entity target = sapi.World.GetEntityById(combatDiagnosticTargetEntityId);
            return target != null && target.Alive && target.Pos != null
                && target.Pos.Dimension == entity.Pos.Dimension
                && IsCombatTarget(target);
        }

        void TraceCombatTargetLost(string reason)
        {
            if (combatDiagnosticTargetEntityId == 0) return;
            combatTargetScanMissTargetId = 0L;
            combatTargetScanMissSinceMs = 0L;
            // La pérdida explícita del foco cancela también el A* incremental ligado
            // a ese objetivo; ningún candidato antiguo puede retener Combat después.
            if (combatPositionSearch != null
                && combatPositionSearch.TargetEntityId == combatDiagnosticTargetEntityId)
                combatPositionSearch = null;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            long trackedMs = Math.Max(0L, now - combatDiagnosticTargetStartedMs);
            Log("combate: objetivo perdido/no alcanzable; id=" + combatDiagnosticTargetEntityId
                + "; tipo=" + (combatDiagnosticTargetCode ?? "desconocido")
                + "; últimaPosiciónHostil=" + (combatDiagnosticTargetLastPosition ?? "-")
                + "; últimaDistancia=" + combatDiagnosticTargetLastDistance.ToString("0.0")
                + "; últimoPuntoAproximación=" + (combatDiagnosticTargetLastApproach ?? "-")
                + "; tiempoSeguimientoMs=" + trackedMs
                + "; posiciónAcompañante=" + entity.Pos.XYZ
                + "; motivo=" + (reason ?? "sin hostiles alcanzables"));
            combatDiagnosticTargetEntityId = 0;
            combatDiagnosticTargetStartedMs = 0L;
            flyingMeleeTargetEntityId = 0L;
            combatDiagnosticTargetCode = null;
            combatDiagnosticTargetLastPosition = null;
            combatDiagnosticTargetLastApproach = null;
            combatDiagnosticTargetLastDistance = 0d;
        }

        bool HasGuardHostilePresenceInZone()
        {
            if (!IsGuardWorkProfile() || sapi?.World == null || entity?.Pos == null) return false;

            BlockPos guardCenter = IsGuardSkinExcursionActive() ? null : PatrolCenter();
            float radius = IsGuardSkinExcursionActive() ? 9f : comp.GuardianRadius;
            Entity[] nearby = sapi.World.GetEntitiesAround(entity.Pos.XYZ, radius, radius, e => IsHostile(e));
            if (nearby == null || nearby.Length == 0) return false;

            double maxDistanceSq = radius * radius;
            foreach (Entity candidate in nearby)
            {
                if (!IsHostile(candidate) || candidate.Pos.Dimension != entity.Pos.Dimension) continue;
                double dx = entity.Pos.X - candidate.Pos.X;
                double dy = entity.Pos.Y - candidate.Pos.Y;
                double dz = entity.Pos.Z - candidate.Pos.Z;
                double distanceSq = dx * dx + dy * dy + dz * dz;
                if (distanceSq > maxDistanceSq) continue;

                // La percepción normal del Guardia es móvil e individual: el radio
                // GuardianRadius se mide desde la posición actual del propio NPC. El
                // WorkAnchor fijo sigue limitando rutas/stands, pero no recorta el radar.
                double distance = Math.Sqrt(distanceSq);
                LogCd("guard-mobile-hostile-detected-" + candidate.EntityId, 12f,
                    "detecto " + candidate.Code + " (id=" + candidate.EntityId + ") a "
                    + distance.ToString("0.0") + " bloques del Guardia, dentro de su radio móvil asignado de "
                    + radius.ToString("0") + "; la detección inicia validación de acceso; el ataque requiere stand y ruta A* confirmados");

                // Esta función informa presencia para el radar/diagnóstico del Guardia,
                // no elegibilidad de combate ni propiedad de tareas. Un hostil sin ruta
                // sigue existiendo dentro de la zona, pero FindNearestCombatTarget lo omite
                // por EntityId/backoff. Desollado y rescate aplican sus propias puertas
                // locales y solo ceden ante Combat/Flee o peligro real cercano.
                if (IsKnownUnreachableCombatTarget(candidate, guardCenter, allowUnrestrictedSearch: true))
                {
                    LogCd("guard-zone-unreachable-" + candidate.EntityId, 15f,
                        "mantengo la alerta de presencia de " + candidate.Code + " (id="
                        + candidate.EntityId + "), pero no reclamo Combat porque su acceso está en backoff");
                    return true;
                }

                if (IsFlyingCombatTarget(candidate)
                    && !HasCombatRangedAttackReady()
                    && !IsMeleeReachableCombatTarget(candidate, Math.Sqrt(dx * dx + dy * dy + dz * dz))
                    && !IsFlyingMeleeApproachable(candidate, Math.Sqrt(dx * dx + dy * dy + dz * dz)))
                {
                    CacheTemporarilyUnengageableCombatTarget(candidate, 7000L, guardCenter);
                    LogCd("guard-zone-flying-no-bow-" + candidate.EntityId, 20f,
                        "mantengo la alerta de presencia de " + candidate.Code
                        + ", pero no reclamo Combat: vuela fuera del alcance melee y no tengo arco con flechas");
                    return true;
                }

                // Cualquier hostil dentro del volumen sigue bloqueando tareas sensibles;
                // solo el selector con acceso/ruta positiva puede obtener el foco Combat.
                return true;
            }
            return false;
        }

        int CountHostilesWithin(Vec3d center, double radius, float verticalRange = 5f)
        {
            if (center == null || sapi?.World == null) return 0;
            Entity[] nearby = sapi.World.GetEntitiesAround(center, (float)radius, verticalRange,
                candidate => IsHostile(candidate) && !ShouldIgnoreUndergroundHostileForWork(candidate));
            if (nearby == null || nearby.Length == 0) return 0;

            double radiusSq = radius * radius;
            int count = 0;
            foreach (Entity candidate in nearby)
            {
                if (candidate == null || !IsHostile(candidate)
                    || candidate.Pos.Dimension != entity.Pos.Dimension
                    || ShouldIgnoreUndergroundHostileForWork(candidate)) continue;
                double dx = center.X - candidate.Pos.X;
                double dy = center.Y - candidate.Pos.Y;
                double dz = center.Z - candidate.Pos.Z;
                if (dx * dx + dy * dy + dz * dz <= radiusSq) count++;
            }
            return count;
        }

        bool TryFight(bool stormDefense = false, bool damageResponse = false, Entity preferredThreat = null)
        {
            // Protección adicional contra llamadas futuras desde otro motor: mientras
            // StormSafety no confirme la llegada física al dueño o al refugio, Combat
            // no puede validar objetivos, reclamar navegación ni ejecutar ataques.
            if (temporalStormSafetyActive && !temporalStormFallbackDefenseActive
                && (!stormDefense || (!temporalStormOwnerDefenseJoined
                    && !temporalStormHomeDefenseActive)))
            {
                SuspendStormCombatForTravel("StormSafety aún no confirmó la llegada al destino seguro; ignoro combate hasta entonces");
                return false;
            }
            if (sleeping && !stormDefense) return false;
            bool escort = !stormDefense && IsEscortCombatProfile();
            bool followOrderMode = !stormDefense && IsFollowOwnerProfile();
            Entity ownerEnt = (escort || stormDefense || followOrderMode)
                ? (sapi?.World?.PlayerByUid(comp.OwnerUid) as IServerPlayer)?.Entity
                : null;
            Entity ownerDefenseThreat = followOrderMode
                ? comp?.GetOwnerDefenseThreat(ownerEnt, FollowDefenseRadius)
                : comp?.GetOwnerDefenseThreat();
            bool ownerDefenseMode = ownerDefenseThreat != null && IsHostile(ownerDefenseThreat);
            combatTargetValidationPending = false;
            combatNavigationLocalContextKnown = false;
            combatNavigationLocalCenter = null;
            combatNavigationLocalRadius = 0d;
            // El llamador decide si Follow debe permanecer en seguimiento y defensa reactiva,
            // si Guardian/Escort debe proteger proactivamente o si la tormenta exige defensa universal.
            bool recollectionDefense = IsWorkCloseDefenseProfile();
            bool closeDefense = recollectionDefense || stormDefense;
            // La defensa cercana del trabajo conserva el punto de trabajo desde el
            // que comenzó este combate. No se recentra cada tick: eso permitiría que
            // una persecución de arco/melee arrastrara progresivamente al NPC fuera
            // del área de trabajo. El ancla se libera al terminar la sesión.
            if (recollectionDefense)
            {
                if (!fighting || combatSessionDefenseAnchor == null)
                    combatSessionDefenseAnchor = entity.Pos.XYZ.Clone();
            }
            else
            {
                combatSessionDefenseAnchor = null;
            }
            if (!stormDefense && !ownerDefenseMode && !temporalStormSafetyActive && recollectionDefense
                && (fleeing || damageResponseFleeActive) && recollectionDefenseFleeRequested
                && recollectionDefenseRetreatUnavailableUntilMs <= (sapi?.World?.ElapsedMilliseconds ?? 0L)
                && (recollectionDefenseFleeHoldTimer > 0f
                    || CountHostilesWithin(entity.Pos.XYZ, 6.0) > 1))
            {
                // Mientras la retirada siga vigente no re-seleccionar un enemigo cada
                // tick. Esto evita alternar Combat/Flee cuando dos mobs se cruzan
                // dentro de la burbuja de defensa y permite que la ruta de retirada avance.
                return false;
            }
            // La caché negativa debe usar el mismo contexto espacial que la búsqueda
            // que seleccionó el objetivo. Solo la defensa normal del puesto está limitada
            // al centro/radio de patrulla; daño, tormenta, Escolta, recolección y excursión
            // defensiva usan su burbuja local sin restricción de puesto.
            BlockPos combatSearchGuardCenter = !stormDefense
                && !(damageResponse || damageResponseCombatActive)
                && !escort && !recollectionDefense && !IsGuardSkinExcursionActive()
                && IsGuardWorkProfile() ? PatrolCenter() : null;
            combatNavigationGuardContextKnown = true;
            combatNavigationGuardCenter = combatSearchGuardCenter?.Copy();
            bool stormOwnerAvailable = stormDefense && ownerEnt != null
                && ownerEnt.Pos.Dimension == entity.Pos.Dimension;
            // La distancia al jugador por sí sola no basta: StormSafety debe haber
            // confirmado el nodo de suelo y su tolerancia de llegada antes de habilitar
            // la defensa. Así no se pelea durante un tramo final todavía incompleto.
            bool stormOwnerJoined = stormOwnerAvailable
                && temporalStormOwnerDefenseJoined;
            bool stormHomeJoined = stormDefense && temporalStormHomeDefenseActive
                && temporalStormDefenseAnchor != null;
            bool stormDefenseJoined = stormOwnerJoined || stormHomeJoined;
            // La defensa puede anclarse al suelo alcanzado junto al dueño o al stand
            // del hogar. No usar la coordenada aérea del jugador después de que el
            // protocolo de reunión ya resolvió una superficie transitable.
            Vec3d stormCombatAnchor = !stormDefense ? null
                : stormDefenseJoined && temporalStormDefenseAnchor != null
                    ? temporalStormDefenseAnchor.Clone()
                : stormOwnerAvailable ? ownerEnt.Pos.XYZ : entity.Pos.XYZ;
            double stormCombatAnchorRadius = !stormDefense ? 0d
                : stormDefenseJoined ? 5.0d : 3.5d;
            Vec3d combatLocalAnchor = stormDefense ? stormCombatAnchor
                : followOrderMode && ownerEnt != null
                    && ownerEnt.Pos.Dimension == entity.Pos.Dimension ? ownerEnt.Pos.XYZ
                : ownerDefenseMode ? null
                : escort && ownerEnt != null && ownerEnt.Pos.Dimension == entity.Pos.Dimension
                    && entity.Pos.XYZ.DistanceTo(ownerEnt.Pos.XYZ) <= 30d
                        ? ownerEnt.Pos.XYZ
                : recollectionDefense ? combatSessionDefenseAnchor : null;
            // La detección Follow se limita a 8 bloques; el filtro A* añade 2.5 bloques
            // para acomodar la separación real del NPC (2 bloques) respecto del dueño.
            double combatLocalAnchorRadius = stormDefense ? stormCombatAnchorRadius
                : followOrderMode && combatLocalAnchor != null ? FollowDefenseRadius + 2.5d
                : ownerDefenseMode ? 0d
                : escort && combatLocalAnchor != null ? 14d
                : recollectionDefense && combatLocalAnchor != null ? 6d : 0d;
            // La posición del dueño puede cambiar mientras se ejecuta una ruta A* ya
            // preparada. Revalidar cada waypoint restante contra el ancla actual para
            // que el NPC no salga de su perímetro defensivo por seguir una ruta antigua.
            if (stormDefense && stormDefenseJoined && stormCombatAnchor != null
                && navigating && path != null && pathIdx >= 0 && pathIdx < path.Count)
            {
                bool routeLeavesDefenseBubble = false;
                for (int i = pathIdx; i < path.Count; i++)
                {
                    if (path[i].Target != null
                        && path[i].Target.DistanceTo(stormCombatAnchor) > 5.05d)
                    {
                        routeLeavesDefenseBubble = true;
                        break;
                    }
                }
                if (routeLeavesDefenseBubble)
                {
                    CancelBowDraw();
                    CancelStoneCharge();
                    StopNav();
                    bowFiringStand = null;
                    bowFiringTargetEntityId = 0L;
                    LogCd("storm-combat-route-anchor-moved", 4f,
                        "cambió el ancla defensiva; invalido el tramo A* que saldría de su burbuja y recalculo en el entorno seguro");
                }
            }
            if (stormDefense && bowFiringStand != null
                && (!stormDefenseJoined || stormCombatAnchor == null
                    || bowFiringStand.DistanceTo(stormCombatAnchor) > 5.25d))
            {
                CancelBowDraw();
                CancelStoneCharge();
                bowFiringStand = null;
                bowFiringTargetEntityId = 0L;
                if (navigating) StopNav();
            }
            Entity foe = null;
            Vec3d approachStand = null;
            List<PathStep> approachPath = null;

            if (damageResponse || damageResponseCombatActive)
            {
                if (stormDefense)
                {
                    // Durante el regreso no perseguir ni sostener un duelo lejos del
                    // destino. Tras la llegada, detectar desde el ancla permite elegir
                    // amenazas cercanas; la aproximación melee sigue limitada a 5 bloques.
                    if (stormDefenseJoined && stormCombatAnchor != null)
                        foe = FindNearestCombatTarget(stormCombatAnchor, 14f, 6f, 0f, null,
                            out approachStand, out approachPath, combatLocalAnchor, combatLocalAnchorRadius,
                            forcedPreferredTarget: ownerDefenseMode ? ownerDefenseThreat : null);
                }
                else if (ownerDefenseMode)
                {
                    // Centrar la búsqueda en el agresor del dueño permite que el compañero
                    // lo encuentre aunque esté en el borde de su radio de asistencia. Follow
                    // limita detección y aproximación a la burbuja local de 8 bloques;
                    // Guardian/Escort y los demás perfiles conservan el alcance histórico.
                    double separation = entity.Pos.XYZ.DistanceTo(ownerDefenseThreat.Pos.XYZ);
                    float pursuitDistance = (float)Math.Min(
                        followOrderMode ? FollowDefenseRadius + 2.5d : 28d,
                        Math.Max(3d, separation + 1.5d));
                    foe = FindNearestCombatTarget(ownerDefenseThreat.Pos.XYZ, 4f, 4f,
                        pursuitDistance, null, out approachStand, out approachPath,
                        combatLocalAnchor, combatLocalAnchorRadius,
                        forcedPreferredTarget: ownerDefenseThreat);
                }
                else
                {
                    double damageDefenseRadius = followOrderMode
                        ? FollowDefenseRadius : CombatDamageResponseRadius;
                    foe = FindNearestCombatTarget(entity.Pos.XYZ,
                        (float)damageDefenseRadius, (float)damageDefenseRadius,
                        (float)damageDefenseRadius, null,
                        out approachStand, out approachPath, combatLocalAnchor, combatLocalAnchorRadius);
                }
            }
            else if (stormDefense)
            {
                // Durante la tormenta primero debe llegar al dueño o al refugio
                // alternativo. El guard de entrada y StormSafety impiden incluso una
                // respuesta por daño durante el trayecto; al llegar solo cubre el ancla.
                if (stormDefenseJoined && stormCombatAnchor != null)
                {
                    // Detecta hostiles alrededor del dueño reunido o del hogar alcanzado.
                    // El kit normal puede elegir arco/piedras/melee; stands y rutas quedan dentro de la burbuja del ancla.
                    foe = FindNearestCombatTarget(stormCombatAnchor, 14f, 6f, 0f, null,
                        out approachStand, out approachPath, combatLocalAnchor, combatLocalAnchorRadius);
                }
            }
            else if (escort)
            {
                // Escolta cubre primero al dueño cuando está dentro del radio de vínculo,
                // pero nunca pierde su defensa local si el dueño se aleja más de 30 bloques.
                if (ownerEnt != null && ownerEnt.Pos.Dimension == entity.Pos.Dimension
                    && entity.Pos.XYZ.DistanceTo(ownerEnt.Pos.XYZ) <= 30d)
                    foe = FindNearestCombatTarget(ownerEnt.Pos.XYZ, 14f, 6f, 0, null,
                        out approachStand, out approachPath, combatLocalAnchor, combatLocalAnchorRadius);

                // Siempre comprobar amenazas alrededor del propio Escolta. Esta búsqueda
                // también permite apoyar al compañero atacado si el reparto de objetivos
                // confirma que el enemigo le ha causado daño real.
                if (foe == null)
                    foe = FindNearestCombatTarget(entity.Pos.XYZ, 9f, 6f, 0, null,
                        out approachStand, out approachPath, combatLocalAnchor, combatLocalAnchorRadius);
            }
            else if (IsGuardSkinExcursionActive())
            {
                // Fuera del puesto solo mantiene defensa inmediata alrededor de sí
                // mismo. No amplía el territorio normal que la patrulla protege.
                foe = FindNearestCombatTarget(entity.Pos.XYZ, 9f, 6f, 9f, null, out approachStand, out approachPath);
            }
            else if (recollectionDefense)
            {
                // Burbuja defensiva pequeña alrededor del compañero; no usa el radio
                // ni el centro de patrulla propios del Guardia.
                foe = FindNearestCombatTarget(entity.Pos.XYZ, 6f, 5f, 6f, null,
                    out approachStand, out approachPath, combatLocalAnchor, combatLocalAnchorRadius);
            }
            else
            {
                // Guardia normal: búsqueda 3D dentro del radio esférico del puesto.
                BlockPos patrolCenter = PatrolCenter();
                float guardRadius = comp.GuardianRadius;
                // El radar se centra en el NPC que patrulla (y usa su radio individual).
                // El ancla persistente se conserva solo para validar posiciones/rutas de
                // combate; no debe recortar la detección móvil a un segundo círculo fijo.
                foe = FindNearestCombatTarget(entity.Pos.XYZ, guardRadius, guardRadius, guardRadius,
                    patrolCenter, out approachStand, out approachPath,
                    movingGuardDetectionRadius: true);
            }

            guardCombatThreatPresent = !stormDefense && IsGuardWorkProfile()
                && (foe != null || HasGuardHostilePresenceInZone());
            // La percepción de Escolta se actualiza también cuando el selector no encuentra
            // una ruta A*: conserva su política de zona protectora propia, independiente
            // del radar móvil del Guardia.
            if (escort) UpdateEscortThreatCache(ownerEnt);

            // La defensa junto al dueño/refugio usa el kit normal completo. Si no hay
            // un arma utilizable (melee, arco con flechas o piedras), no se ataca a puño.
            bool hasUsableKitForCurrentDefense = HasUsableCombatKit();
            if (!hasUsableKitForCurrentDefense)
            {
                Entity unarmedThreat = foe;
                if (unarmedThreat == null && (damageResponse || damageResponseCombatActive))
                {
                    double unarmedDefenseRadius = followOrderMode
                        ? FollowDefenseRadius : CombatDamageResponseRadius;
                    unarmedThreat = FindNearestRecentDamageThreatForDefense(unarmedDefenseRadius)
                        ?? FindNearestHostileForDamageDefense(unarmedDefenseRadius);
                }
                // La presencia bruta solo informa de que el radar ve hostiles; no equivale
                // a una amenaza ejecutable ni bloquea tareas por sí misma. Solo una amenaza
                // seleccionada/atacable o un atacante reciente de daño confirmado puede
                // ceder el movimiento a la retirada.
                bool threatStillPresent = unarmedThreat != null;
                if (threatStillPresent)
                {
                    CancelBowDraw();
                    if (stormDefense)
                    {
                        // Sin arma utilizable no existe ataque seguro que ejecutar. No
                        // abandonar el ancla segura ni activar Flee durante la tormenta.
                        if (fighting)
                        {
                            fighting = false;
                            bowFiringStand = null;
                            bowFiringTargetEntityId = 0;
                            SetHeld(null);
                            StopNav();
                            TraceCombatTargetLost("sin arma utilizable durante la tormenta; permanezco en el ancla segura");
                        }
                        if (coordinatedTaskOwner == AutonomyIntent.Combat)
                            TaskCoordinatorComplete(AutonomyIntent.Combat, "sin arma utilizable; se mantiene protección en el ancla segura");
                    }
                    else
                    {
                        if (fighting)
                        {
                            fighting = false;
                            CancelBowDraw();
                            bowFiringStand = null;
                            bowFiringTargetEntityId = 0;
                            SetHeld(null);
                            MaintainOffhandItem();
                            StopNav();
                            TraceCombatTargetLost("sin arma utilizable; cedo el combate para buscar una retirada segura");
                        }
                        else
                        {
                            bowFiringStand = null;
                            bowFiringTargetEntityId = 0;
                            SetHeld(null);
                            StopNav();
                        }
                        if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.Combat)
                            TaskCoordinatorComplete(AutonomyIntent.Combat, "no queda equipo utilizable; cedo el turno a supervivencia");
                    }
                    // La falta de arma permite huida en perfiles normales; Follow conserva
                    // la proximidad al dueño, y StormSafety nunca abandona el ancla segura.
                    bool wasDamageResponse = !stormDefense
                        && (damageResponse || damageResponseCombatActive || damageResponseFleeActive);
                    damageResponseCombatActive = false;
                    if (followOrderMode)
                        damageResponseFleeActive = false;
                    else if (wasDamageResponse)
                        damageResponseFleeActive = true;
                    Say("msg-no-weapon", 600);
                    LogCd("combat-unarmed-yield", 8f,
                        stormDefense
                            ? "no tengo arma utilizable; no golpearé con los puños ni abandonaré el ancla segura durante la protección temporal"
                            : followOrderMode
                                ? "no tengo arma utilizable durante Follow; no golpearé con los puños ni iniciaré huida, permaneceré junto al dueño"
                                : "cedo el turno de combate: no tengo arma utilizable; la supervivencia puede buscar retirada y no mantendré persecución ni golpes con los puños");
                    return false;
                }
            }

            if (foe == null)
            {
                // Mantener Combat solo mientras exista una búsqueda incremental real y
                // su objetivo siga vivo, en la misma dimensión y en el mismo contexto.
                // Un cooldown aislado no puede bloquear al NPC cuando el escaneo dejó
                // de ver al enemigo o la búsqueda ya fue cancelada.
                CombatPositionSearchState pendingSearch = combatPositionSearch;
                long pendingNow = sapi?.World?.ElapsedMilliseconds ?? 0L;
                Entity pendingTarget = pendingSearch != null && sapi?.World != null
                    ? sapi.World.GetEntityById(pendingSearch.TargetEntityId) : null;
                Vec3d pendingDetectionCenter = pendingSearch?.LocalCenter ?? entity.Pos.XYZ;
                double pendingDetectionRadius = pendingSearch != null
                    && pendingSearch.LocalCenter != null && pendingSearch.LocalRadius > 0d
                        ? pendingSearch.LocalRadius
                    : combatSearchGuardCenter != null
                        ? Math.Max(0d, comp?.GuardianRadius ?? 0f)
                        : followOrderMode ? FollowDefenseRadius + 2.5d
                    : (damageResponse || damageResponseCombatActive)
                            ? CombatDamageResponseRadius
                            : recollectionDefense ? 6d : 9d;
                bool pendingTargetWithinDetection = pendingTarget != null
                    && pendingDetectionCenter.DistanceTo(pendingTarget.Pos.XYZ)
                        <= pendingDetectionRadius + CombatTargetLockGrace;
                bool activePendingSearch = fighting && combatTargetValidationPending
                    && pendingSearch != null
                    && pendingSearch.TargetEntityId == combatDiagnosticTargetEntityId
                    && pendingSearch.TargetDimension == entity.Pos.Dimension
                    && pendingTarget != null && pendingTarget.Alive
                    && pendingTarget.Pos.Dimension == entity.Pos.Dimension
                    && IsHostile(pendingTarget)
                    && pendingSearch.TargetPosition != null
                    && pendingSearch.TargetPosition.DistanceTo(pendingTarget.Pos.XYZ) <= 1.5d
                    && pendingTargetWithinDetection
                    && pendingNow >= pendingSearch.StartedAtMs
                    && pendingNow - pendingSearch.StartedAtMs <= 6000L;
                if (activePendingSearch)
                {
                    combatSleepHoldTimer = Math.Max(combatSleepHoldTimer, CombatSleepGraceSeconds);
                    CancelBowDraw();
                    CancelStoneCharge();
                    return true;
                }

                // Un único fallo de consulta espacial no debe hacer GRANT/COMPLETE
                // repetido sobre el mismo enemigo vivo. Esta histéresis dura menos de
                // un segundo y solo retiene el mismo objetivo si sigue hostil, dentro
                // del mismo radio individual/local y sin backoff de acceso activo.
                // No amplía el radar ni mantiene objetivos con ruta ya declarada fallida.
                bool scanGraceProfile = IsGuardWorkProfile() || escort || recollectionDefense;
                Entity scanMissTarget = scanGraceProfile && fighting
                    && combatDiagnosticTargetEntityId != 0L && sapi?.World != null
                        ? sapi.World.GetEntityById(combatDiagnosticTargetEntityId) : null;
                Vec3d scanGraceCenter = pendingSearch?.LocalCenter
                    ?? combatLocalAnchor
                    ?? (escort && ownerEnt != null ? ownerEnt.Pos.XYZ : entity.Pos.XYZ);
                double scanGraceRadius = pendingSearch != null
                    && pendingSearch.LocalCenter != null && pendingSearch.LocalRadius > 0d
                        ? pendingSearch.LocalRadius
                        : combatLocalAnchor != null && combatLocalAnchorRadius > 0d
                            ? combatLocalAnchorRadius
                            : combatSearchGuardCenter != null
                                ? Math.Max(0d, comp?.GuardianRadius ?? 0f)
                                : escort && ownerEnt != null ? 14d
                                    : followOrderMode ? FollowDefenseRadius + 2.5d
                                : (damageResponse || damageResponseCombatActive)
                                        ? CombatDamageResponseRadius
                                        : recollectionDefense ? 6d : 9d;
                bool sameTargetStillValidForGrace = scanMissTarget != null
                    && scanMissTarget.Alive && scanMissTarget.World == sapi.World
                    && scanMissTarget.Pos.Dimension == entity.Pos.Dimension
                    && IsHostile(scanMissTarget)
                    && scanGraceCenter != null
                    && scanGraceCenter.DistanceTo(scanMissTarget.Pos.XYZ)
                        <= scanGraceRadius + CombatTargetLockGrace
                    && !IsKnownUnreachableCombatTarget(scanMissTarget, combatSearchGuardCenter,
                        allowUnrestrictedSearch: true, localCenter: combatLocalAnchor,
                        localRadius: combatLocalAnchorRadius);
                if (sameTargetStillValidForGrace)
                {
                    long missNow = pendingNow;
                    if (combatTargetScanMissTargetId != scanMissTarget.EntityId
                        || combatTargetScanMissSinceMs <= 0L || missNow < combatTargetScanMissSinceMs)
                    {
                        combatTargetScanMissTargetId = scanMissTarget.EntityId;
                        combatTargetScanMissSinceMs = missNow > 0L ? missNow : 1L;
                    }
                    long missElapsed = Math.Max(0L, missNow - combatTargetScanMissSinceMs);
                    if (missElapsed <= 750L)
                    {
                        combatSleepHoldTimer = Math.Max(combatSleepHoldTimer, CombatSleepGraceSeconds);
                        CancelBowDraw();
                        CancelStoneCharge();
                        LogCd("combat-scan-miss-grace-" + scanMissTarget.EntityId, 1f,
                            "la consulta omitió transitoriamente al mismo objetivo vivo; conservo Combat durante "
                            + Math.Max(0L, 750L - missElapsed) + " ms y vuelvo a validar en el siguiente tick");
                        return true;
                    }
                }
                else
                {
                    combatTargetScanMissTargetId = 0L;
                    combatTargetScanMissSinceMs = 0L;
                }
                long supervisorNow = sapi?.World?.ElapsedMilliseconds ?? 0L;
                if (combatSupervisorTargetId != 0L
                    && combatSupervisorLastTargetSeenMs >= 0L
                    && (supervisorNow < combatSupervisorLastTargetSeenMs
                        || supervisorNow - combatSupervisorLastTargetSeenMs > 45000L))
                    ResetCombatSupervisorState();
                if (guardCombatThreatPresent || (escort && cachedEscortHostilePresence))
                {
                    // La presencia de un enemigo sin objetivo/ruta confirmados queda como
                    // señal de radar/diagnóstico. No reclama Combat ni modifica fighting;
                    // desollado y rescate ya aplican sus controles locales independientes.
                    LogCd("combat-hostile-presence-no-route", 8f,
                        "hay hostiles vivos en la zona, pero ninguno tiene un ataque/ruta confirmados; "
                        + "libero Combat y conservo solo las restricciones de seguridad del perfil");
                }
                TraceCombatTargetLost("el escaneo actual no devolvió ningún hostil alcanzable; libero el foco y permito reanudar la tarea anterior");
                combatTargetValidationPending = false;
                bool completedDamageResponse = damageResponseCombatActive;
                damageResponseCombatActive = false;
                if (completedDamageResponse && !fighting)
                {
                    StopNav();
                    SetHeld(null);
                    MaintainOffhandItem();
                }
                ResetCombatStyleCommitment();
                guardThreatRetreating = false;
                guardThreatEntityId = 0;
                guardThreatEvaluationTargetEntityId = 0;
                guardThreatEvaluationCooldown = 0f;
                cachedGuardThreatOutmatches = false;
                cachedGuardThreatReason = null;
                // El enfriamiento de ayuda es global por acompañante: resolver o perder
                // el objetivo no debe permitir otra notificación antes de los 180 s.
                escortThreatCountCooldown = 0f;
                cachedEscortThreatCount = 0;
                cachedEscortHasSuperiorThreat = false;
                escortHelpConditionActive = false;
                bowFiringStand = null;
                bowFiringTargetEntityId = 0;
                bowPositionScanCd = 0f;
                CancelBowDraw();
                if (fighting)
                {
                    combatSleepHoldTimer = Math.Max(combatSleepHoldTimer, CombatSleepGraceSeconds);
                    fighting = false;
                    SetHeld(null);
                    MaintainOffhandItem(); // restaurar luz/objeto secundario al terminar la defensa
                    StopNav(); // no conservar una ruta antigua hacia el último enemigo
                    if (!escort && !stormDefense)
                    {
                        skinScan = 0f; // buscar cadáveres al despejar la amenaza.
                        if (!closeDefense)
                        {
                            guardPostCombatPause = 0f;
                            if (!guardExploreActive)
                            {
                                CompleteGuardInterest(false);
                                guardWaypoint = null;
                            }
                            guardWaypointPause = 0;
                        }
                    }
                    Log("amenaza eliminada o inaccesible; recupero mi orden anterior");
                }
                if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.Combat)
                    TaskCoordinatorComplete(AutonomyIntent.Combat, "no quedan hostiles alcanzables");
                CompleteDamageResponseLearningIfClear();
                return false;
            }

            combatNavigationLocalContextKnown = combatLocalAnchor != null
                && combatLocalAnchorRadius > 0d;
            combatNavigationLocalCenter = combatNavigationLocalContextKnown
                ? combatLocalAnchor.Clone() : null;
            combatNavigationLocalRadius = combatNavigationLocalContextKnown
                ? combatLocalAnchorRadius : 0d;
            TraceCombatTargetAcquired(foe, approachStand);
            RememberCombatSupervisorTarget(foe);
            combatSleepHoldTimer = CombatSleepGraceSeconds;

            // La defensa cercana no debe apropiarse de Combat cuando el enemigo supera
            // el equipo: dejamos el turno libre para que TryFlee active la huida en el
            // mismo tick, evitando un empate de prioridad Combat/Flee.
            if (closeDefense)
            {
                float defenseRadius = stormDefense ? (stormDefenseJoined ? 5f : 2.5f) : 6f;
                Vec3d defenseCenter = stormDefenseJoined && stormCombatAnchor != null
                    ? stormCombatAnchor : entity.Pos.XYZ;
                Entity[] closeHostiles = sapi.World.GetEntitiesAround(defenseCenter, defenseRadius, 5f,
                    candidate => IsHostile(candidate));
                int closeHostileCount = 0;
                if (closeHostiles != null)
                {
                    foreach (Entity candidate in closeHostiles)
                    {
                        if (!IsHostile(candidate) || candidate.Pos.Dimension != entity.Pos.Dimension) continue;
                        double dx = defenseCenter.X - candidate.Pos.X;
                        double dy = defenseCenter.Y - candidate.Pos.Y;
                        double dz = defenseCenter.Z - candidate.Pos.Z;
                        if (dx * dx + dy * dy + dz * dz <= defenseRadius * defenseRadius) closeHostileCount++;
                    }
                }
                // El arco con munición también es equipo utilizable. El selector común
                // decidirá si existe distancia real para disparar o si debe aproximarse
                // con melee; esta comprobación no fuerza una huida solo por llevar arco.
                bool hasCloseDefenseWeapon = FindWeaponSlot()?.Itemstack != null
                    || HasCombatRangedAttackReady();
                EntityBehaviorHealth closeHealth = entity.GetBehavior<EntityBehaviorHealth>();
                float closeHealthFraction = closeHealth != null && closeHealth.MaxHealth > 0
                    ? closeHealth.Health / closeHealth.MaxHealth : 1f;
                bool lowHealthRetreat = recollectionDefense && closeHostileCount > 0
                    && closeHealthFraction <= 0.55f;
                long nowMs = sapi.World.ElapsedMilliseconds;
                bool recollectionRetreatUnavailable = recollectionDefense
                    && recollectionDefenseRetreatUnavailableUntilMs > nowMs;
                if (!stormDefense && (!hasCloseDefenseWeapon || lowHealthRetreat)
                    && !recollectionRetreatUnavailable)
                {
                    string fleeReason = lowHealthRetreat
                        ? "mi salud bajó al " + (closeHealthFraction * 100f).ToString("0") + "% con un hostil cerca"
                        : "no tengo arma utilizable para defenderme";
                    YieldRecollectionCombatToFlee(fleeReason);
                    return false;
                }
                if (guardThreatEvaluationTargetEntityId != foe.EntityId
                    || guardThreatEvaluationCooldown <= 0f)
                {
                    guardThreatEvaluationTargetEntityId = foe.EntityId;
                    cachedGuardThreatOutmatches = ShouldRetreatFromHostile(foe, out cachedGuardThreatReason);
                    guardThreatEvaluationCooldown = 0.35f;
                }
                bool hasReadyCloseSupport = recollectionDefense
                    && closeHostileCount >= 1
                    && closeHostileCount <= MaxHostilesWithCombatSupport
                    && closeHealthFraction > HealthRetreatStart
                    && HasNearbyCombatSupportPartner(14f);
                if (!stormDefense && !recollectionDefense && cachedGuardThreatOutmatches
                    && !hasReadyCloseSupport && !recollectionRetreatUnavailable)
                {
                    YieldRecollectionCombatToFlee("la amenaza supera mi equipo: "
                        + (cachedGuardThreatReason ?? "amenaza superior"));
                    return false;
                }
            }

            // La agresión contra el dueño obliga a defenderlo incluso si este compañero
            // ya estaba ejecutando una huida por otro perfil. Convertir Flee→Combat de
            // forma explícita evita el empate de prioridad 20/20 del coordinador. La
            // retirada médica por salud baja ya se ejecutó antes de entrar en TryFight.
            if (ownerDefenseMode)
            {
                recollectionDefenseFleeRequested = false;
                recollectionDefenseFleeHoldTimer = 0f;
                if (fleeing)
                {
                    CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                        DecisionLearningOutcome.Interrupted);
                    fleeing = false;
                    fleeTimer = 0f;
                    fleeThreatEntityId = 0L;
                    StopNav();
                    LogCd("owner-defense-preempts-flee", 3f,
                        "el agresor del dueño tiene prioridad; cancelo la huida normal y cambio a defensa activa");
                }
            }

            // Si el hostil acaba de entrar en la burbuja de seis bloques, la defensa
            // cercana puede cambiar de huida a combate. Combat y Flee comparten prioridad,
            // por lo que liberamos explícitamente Flee antes de solicitar el nuevo turno.
            // Las amenazas superiores ya salieron por el helper de cesión correspondiente.
            if (recollectionDefense && fleeing)
            {
                CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                    DecisionLearningOutcome.Interrupted);
                fleeing = false;
                fleeTimer = 0f;
                recollectionDefenseFleeRequested = false;
                recollectionDefenseFleeHoldTimer = 0f;
                StopNav();
                if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.Flee)
                    TaskCoordinatorComplete(AutonomyIntent.Flee, "hostil entró en el radio de defensa cercana");
                Log("hostil dentro del radio de defensa cercana; dejo de huir y me preparo para combatir");
            }

            // Obtener permiso antes de evaluar retirada táctica, cambiar equipo o movernos
            // hacia el enemigo. El coordinador aplica la prioridad defensiva del Guardia.
            if (comp?.IsHired == true)
            {
                // Durante una tormenta, StormSafety ya posee la sesión. TryFight sigue
                // ejecutando exactamente el mismo selector/arco/melee/A*, pero Combat es
                // una subacción y no debe reclamar el coordinador ni desplazar al padre.
                if (!stormDefense)
                {
                    bool transferredOwnerDefense = ownerDefenseMode
                        && coordinatedTaskOwner == AutonomyIntent.Flee
                        && TaskCoordinatorTransferFleeToCombat(
                            "el atacante dañó al dueño; defensa del propietario prevalece sobre la huida normal");
                    if (!transferredOwnerDefense
                        && !TaskCoordinatorTryClaim(AutonomyIntent.Combat, damageResponse
                            ? "daño hostil confirmado; interrumpir el trabajo y defenderse"
                            : "hostil alcanzable; iniciar defensa")) return false;
                    RecordAutonomyIntent(AutonomyIntent.Combat);
                }
            }
            if (damageResponse || damageResponseCombatActive)
            {
                damageResponseCombatActive = true;
                damageResponseFleeActive = false;
                BeginDamageResponseLearning(preferredThreat ?? foe);
            }
            CancelSleepForCombat();

            // Estilo de combate por distancia; las retiradas de seguridad permanecen separadas.
            string retreatReason = null;
            bool enemyOutmatchesEquipment;
            int escortHostileCount = 0;
            if (escort)
            {
                UpdateEscortThreatCache(ownerEnt);
                escortHostileCount = cachedEscortThreatCount;
                enemyOutmatchesEquipment = cachedEscortHasSuperiorThreat;
            }
            else
            {
                // El perfil de ataque del mob se obtiene de sus tareas JSON. No hace falta
                // volver a recorrerlo cada tick mientras se mantiene el mismo objetivo:
                // reevaluar cada 0,35 s acelera la decisión sin ocultar cambios de enemigo
                // y mantiene una respuesta rápida si cambia el equipo o el perfil de combate.
                if (guardThreatEvaluationTargetEntityId != foe.EntityId
                    || guardThreatEvaluationCooldown <= 0f)
                {
                    guardThreatEvaluationTargetEntityId = foe.EntityId;
                    cachedGuardThreatOutmatches = ShouldRetreatFromHostile(foe, out cachedGuardThreatReason);
                    guardThreatEvaluationCooldown = 0.35f;
                }
                enemyOutmatchesEquipment = cachedGuardThreatOutmatches;
                retreatReason = cachedGuardThreatReason;

                // La amenaza táctica se determina por equipo y superioridad numérica.
                // La salud baja pertenece exclusivamente a HealthRetreat: no debe
                // disfrazarse como inferioridad de equipo ni enviar el aviso de ayuda.
                if (!escort && !closeDefense)
                {
                    EntityBehaviorHealth guardHealth = entity.GetBehavior<EntityBehaviorHealth>();
                    float guardHealthFraction = guardHealth != null && guardHealth.MaxHealth > 0f
                        ? guardHealth.Health / guardHealth.MaxHealth : 1f;
                    double localRadius = Math.Min(6d, Math.Max(2d, comp.GuardianRadius));
                    int localHostiles = CountHostilesWithin(entity.Pos.XYZ, localRadius,
                        Math.Max(5f, comp.GuardianRadius));
                    // La amenaza puede estar todavía a 10-14 bloques cuando se confirma
                    // el objetivo. Contar solo a seis bloques devolvía cero y hacía que
                    // cada Guardia evaluara el mismo rival como un duelo individual.
                    // Esta cuenta local de apoyo no amplía detección ni persecución: solo
                    // mide el grupo alrededor del objetivo que TryFight ya seleccionó.
                    int teamHostiles = CountHostilesWithin(foe.Pos.XYZ, 14d,
                        Math.Max(8f, comp.GuardianRadius));
                    int hostilesForTeamDecision = Math.Max(localHostiles, Math.Max(1, teamHostiles));
                    bool hasReadySupportPartner = HasNearbyCombatSupportPartner(14f);
                    bool teamCanHoldTwoAgainstSmallGroup = hostilesForTeamDecision <= MaxHostilesWithCombatSupport
                        && guardHealthFraction > HealthRetreatStart
                        && hasReadySupportPartner;

                    if (enemyOutmatchesEquipment && !teamCanHoldTwoAgainstSmallGroup
                        && hostilesForTeamDecision <= MaxHostilesWithCombatSupport)
                    {
                        string supportBlock = guardHealthFraction <= HealthRetreatStart
                            ? "mi salud está por debajo del umbral médico"
                            : !hasReadySupportPartner
                                ? "no hay un compañero armado y con salud suficiente a 14 bloques"
                                : "la cantidad de hostiles supera el límite de defensa coordinada";
                        LogCd("guard-team-support-unavailable-" + foe.EntityId, 8f,
                            "no puedo mantener una defensa coordinada contra " + hostilesForTeamDecision
                            + " hostil(es): " + supportBlock);
                    }

                    if (enemyOutmatchesEquipment && teamCanHoldTwoAgainstSmallGroup)
                    {
                        LogCd("guard-team-hold-" + foe.EntityId, 4f,
                            "el enemigo supera mi equipo, pero hay un compañero armado cerca; mantenemos la defensa coordinada contra el grupo");
                        enemyOutmatchesEquipment = false;
                        retreatReason = null;
                    }

                    if (!enemyOutmatchesEquipment && !teamCanHoldTwoAgainstSmallGroup
                        && ShouldRetreatFromHostileGroup(foe, hostilesForTeamDecision, out string groupReason))
                    {
                        enemyOutmatchesEquipment = true;
                        retreatReason = groupReason;
                    }
                }
            }

            if (!escort && !closeDefense && !followOrderMode && enemyOutmatchesEquipment)
            {
                long retreatNowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
                if (guardThreatRetreatUnavailableEntityId == foe.EntityId
                    && retreatNowMs < guardThreatRetreatUnavailableUntilMs)
                {
                    // La salida A* de esta misma amenaza ya falló hace poco. Mantener
                    // otra retirada idéntica solo volvería a dejar al Guardia inmóvil;
                    // defenderse temporalmente permite que el selector/A* encuentre
                    // otro ángulo de ataque o libere Combat si tampoco existe acceso.
                    enemyOutmatchesEquipment = false;
                    retreatReason = null;
                    LogCd("guard-retreat-path-unavailable-" + foe.EntityId, 8f,
                        "la retirada no tenía una ruta ejecutable; mantengo defensa temporal y volveré a evaluar la retirada después del margen de recuperación");
                }
                else
                {
                    if (guardThreatRetreatUnavailableEntityId == foe.EntityId)
                    {
                        guardThreatRetreatUnavailableEntityId = 0L;
                        guardThreatRetreatUnavailableUntilMs = 0L;
                    }
                    BeginGuardThreatRetreat(foe, retreatReason);
                    return true;
                }
            }

            if (escort)
            {
                bool outnumbered = escortHostileCount > 2;
                if (enemyOutmatchesEquipment || outnumbered)
                {
                    if (!escortHelpConditionActive)
                    {
                        string cause = enemyOutmatchesEquipment
                            ? "enemigo por encima del equipo"
                            : "más de dos hostiles en el área protectora";
                        Log("Escolta solicita apoyo de combate (" + cause + "), pero permanece combatiendo junto al dueño");
                    }
                    escortHelpConditionActive = true;
                    SendThreatHelpRequest(true, foe);
                }
                else
                {
                    // La situación ya no requiere ayuda. El estado de la condición se
                    // limpia, pero el cooldown global de 180 s se conserva para evitar
                    // que una amenaza nueva genere otra notificación inmediata.
                    escortHelpConditionActive = false;
                }
            }
            // No reiniciar el cooldown del Guardia aquí: TryFight se evalúa cada tick.
            // El reinicio provocaba una notificación por tick mientras la amenaza persistía.

            guardThreatRetreating = false;
            guardThreatEntityId = 0;
            guardThreatRetreatSearch = null;

            EnsureCombatSessionStarted(closeDefense, stormDefense);

            double dist = entity.Pos.XYZ.DistanceTo(foe.Pos.XYZ);
            bool flyingTarget = IsFlyingCombatTarget(foe);
            bool flyingTargetMeleeReachable = !flyingTarget || IsMeleeReachableCombatTarget(foe, dist);
            bool flyingTargetMeleeApproachable = flyingTarget
                && (flyingTargetMeleeReachable || IsFlyingMeleeApproachable(foe, dist));
            if (flyingTarget && flyingTargetMeleeReachable) flyingMeleeTargetEntityId = foe.EntityId;
            else if (flyingMeleeTargetEntityId == foe.EntityId) flyingMeleeTargetEntityId = 0L;
            // El arco no debe ceder ante melee a siete bloques: esa distancia exponía
            // innecesariamente al acompañante y anulaba el combate reservado. La transición
            // terrestre ocurre cerca del contacto real; el margen aéreo sigue usando la
            // distancia corporal y sus límites verticales propios.
            float meleeSwitchDistance = flyingTarget
                ? (flyingTargetMeleeReachable ? 2.4f : 1.8f) : GroundMeleeSwitchDistance;
            // La defensa local de tormenta mantiene el mismo arsenal que el combate
            // normal: arco/munición a distancia, piedras como alternativa y melee.
            ItemSlot bowSlot = FindBowSlot();
            ItemSlot arrowSlot = bowSlot != null ? FindArrowSlot() : null;
            ItemSlot stoneSlot = (bowSlot == null || arrowSlot == null)
                ? FindStoneSlot() : null;
            bool useStoneRanged = bowSlot?.Itemstack == null || arrowSlot?.Itemstack == null;
            bool rangedEquipmentReady = !useStoneRanged
                ? bowSlot?.Itemstack != null && arrowSlot?.Itemstack != null
                : stoneSlot?.Itemstack != null;
            ItemSlot rangedSlot = useStoneRanged ? stoneSlot : bowSlot;
            if (!rangedEquipmentReady)
            {
                CancelStoneCharge();
                if (bowSlot == null)
                {
                    CancelBowDraw();
                    if (!entity.Attributes.GetBool("companion:archery-bow-broken", false))
                        SayArcheryOncePerGameDay("no-bow", "msg-no-bow");
                }
                if (arrowSlot == null && bowSlot != null)
                    SayArcheryOncePerGameDay("no-arrows", "msg-no-arrows");
            }
            else if (useStoneRanged)
            {
                CancelBowDraw();
                SayStoneThrowOncePerGameDay();
            }
            if (flyingTarget && !flyingTargetMeleeReachable
                && !flyingTargetMeleeApproachable && !rangedEquipmentReady)
            {
                CancelBowDraw();
                CancelStoneCharge();
                SetHeld(null);
                StopNav();
                CacheTemporarilyUnengageableCombatTarget(foe, 7000L, combatSearchGuardCenter,
                    localCenter: combatLocalAnchor, localRadius: combatLocalAnchorRadius);
                LogCd("combat-flying-no-ranged-kit-" + foe.EntityId, 20f,
                    "no intento golpear a " + foe.Code + " en el aire: está fuera del alcance melee y no dispongo de arco con flechas ni piedras");
                return true;
            }

            bool meleeWeaponAvailable = FindWeaponSlot()?.Itemstack != null;
            double meleeBodyDistance = CombatMeleeBodyDistance(foe, dist);
            bool forceMeleeForTarget = bowMeleeFallbackTargetEntityId == foe.EntityId
                && !flyingTarget;
            if (bowMeleeFallbackTargetEntityId != 0L
                && bowMeleeFallbackTargetEntityId != foe.EntityId)
            {
                bowMeleeFallbackTargetEntityId = 0L;
            }
            if (forceMeleeForTarget && HasClearShotFrom(entity.Pos.XYZ, foe))
            {
                // Si la línea vuelve a estar despejada, el objetivo puede recuperar arco.
                forceMeleeForTarget = false;
                bowMeleeFallbackTargetEntityId = 0L;
            }
            bool shouldUseBow = ResolveCombatStyleCommitment(foe,
                rangedEquipmentReady && !forceMeleeForTarget,
                meleeWeaponAvailable, flyingTarget, flyingTargetMeleeReachable,
                meleeBodyDistance, meleeSwitchDistance, useStoneRanged);
            if (shouldUseBow)
            {
                LogCd("combat-style-reserved-" + foe.EntityId, 8f,
                    (useStoneRanged ? "estilo reservado: lanzamiento de piedra a distancia; separación corporal="
                        : "estilo reservado: arco por distancia; separación corporal=")
                    + meleeBodyDistance.ToString("0.0")
                    + "; distancia del proyectil=" + CombatShotDistance(entity.Pos.XYZ, foe, useStoneRanged).ToString("0.0"));
                SetCombatLearningPending(foe, DecisionLearningAction.Ranged,
                    CombatShotDistance(entity.Pos.XYZ, foe, useStoneRanged), HasClearShotFrom(entity.Pos.XYZ, foe));
                // Una posición validada para arco no es intercambiable con una de piedra:
                // cambian alcance y anillo de separación. Invalidar solo el estado de tiro
                // cuando cambia la familia de proyectil, no la memoria del objetivo ni el A*.
                CombatPositionSearchMode rangedMode = useStoneRanged
                    ? CombatPositionSearchMode.Stone : CombatPositionSearchMode.Bow;
                if (bowFiringTargetEntityId == foe.EntityId && bowFiringStand != null
                    && bowFiringUsesStone != useStoneRanged)
                {
                    bowFiringStand = null;
                    bowFiringTargetEntityId = 0L;
                    bowPositionScanCd = 0f;
                    if (combatPositionSearch?.TargetEntityId == foe.EntityId
                        && combatPositionSearch.Mode != rangedMode)
                        combatPositionSearch = null;
                }

                // Conservar las reglas de rango del modo seleccionado. Si la línea está
                // bloqueada, buscar una posición accesible con el A* incremental compartido.
                SetHeld(rangedSlot.Itemstack);
                bowFiringUsesStone = useStoneRanged;

                // No disparar a ciegas contra paredes, techos, escaleras u otras entidades.
                // Si no hay línea limpia, buscar un punto de tiro accesible alrededor del
                // objetivo y navegar hasta él antes de volver a tensar.
                double currentShotDistance = CombatShotDistance(entity.Pos.XYZ, foe, useStoneRanged);
                bool currentShotRangeValid = IsCombatShotRangeValid(currentShotDistance,
                    useStoneRanged, flyingTarget, meleeSwitchDistance);
                bool currentShotPositionValid = currentShotRangeValid
                    && HasClearShotFrom(entity.Pos.XYZ, foe)
                    && (!useStoneRanged || CanStoneTrajectoryReachFrom(entity.Pos.XYZ, foe));
                if (!currentShotPositionValid)
                {
                    CancelBowDraw();
                    CancelStoneCharge();
                    if (bowFiringTargetEntityId != foe.EntityId)
                    {
                        bowFiringTargetEntityId = foe.EntityId;
                        bowFiringStand = null;
                        bowPositionScanCd = 0f;
                    }

                    if (approachStand != null && approachPath != null && approachPath.Count > 0
                        && (bowFiringStand == null || bowFiringTargetEntityId != foe.EntityId
                            || bowFiringStand.DistanceTo(approachStand) >= 0.45d))
                    {
                        // FindNearestCombatTarget ya confirmó esta posición de tiro y
                        // preparó su ruta. Reutilizarla evita una segunda búsqueda A*
                        // en TryFight y elimina la ventana en que bowPositionScanCd podía
                        // hacer descartar el objetivo pese a que el selector tenía acceso.
                        bowFiringStand = approachStand.Clone();
                        bowFiringTargetEntityId = foe.EntityId;
                        if (entity.Pos.XYZ.DistanceTo(bowFiringStand) > 0.15d)
                        {
                            GoToCombatApproach(bowFiringStand, approachPath, 0.15f,
                                combatSearchGuardCenter);
                            LogCd("combat-bow-use-selector-route-" + foe.EntityId, 5f,
                                "reutilizo la posición de tiro y la ruta A* ya validadas por el selector");
                            return true;
                        }
                    }

                    if (bowFiringStand != null)
                    {
                        // Una ruta A* confirmada no debe reiniciarse porque la línea de
                        // tiro fluctúe mientras el NPC todavía cruza una puerta o un
                        // pasillo. Conserva el punto de tiro actual hasta llegar; allí se
                        // vuelve a evaluar la visibilidad y, si hace falta, se busca otro.
                        if (entity.Pos.XYZ.DistanceTo(bowFiringStand) > 0.15
                            && navigating && navTarget != null
                            && navTarget.DistanceTo(bowFiringStand) < 0.45)
                        {
                            LogCd("combat-bow-route-keep-" + foe.EntityId, 5f,
                                "mantengo la ruta de combate al punto de tiro confirmado hasta alcanzarlo; destino="
                                + bowFiringStand);
                            return true;
                        }

                        double cachedFiringRange = CombatShotDistance(bowFiringStand, foe, useStoneRanged);
                        bool cachedFiringStandStillValid = IsCombatShotRangeValid(cachedFiringRange,
                            useStoneRanged, flyingTarget, meleeSwitchDistance)
                            && HasClearShotFrom(bowFiringStand, foe)
                            && (!useStoneRanged || CanStoneTrajectoryReachFrom(bowFiringStand, foe));
                        if (!cachedFiringStandStillValid)
                        {
                            // El enemigo o el terreno cambió: no perseguir una posición
                            // de tiro que ya dejó de servir para este objetivo.
                            bowFiringStand = null;
                            bowPositionScanCd = 0f;
                        }
                        else if (entity.Pos.XYZ.DistanceTo(bowFiringStand) > 0.15)
                        {
                            // Terminar el ajuste del tirador hasta el margen exacto del arco;
                            // no declarar llegada mientras todavía falte ese pequeño tramo.
                            GoTo(bowFiringStand, FightSpeed, 0.15f, 0.45, combatPrecision: true);
                            return true;
                        }
                    }

                    bowFiringStand = null;
                    bool bowPositionSearchAttempted = false;
                    bool continuingBowPositionSearch = combatPositionSearch != null
                        && combatPositionSearch.TargetEntityId == foe.EntityId
                        && combatPositionSearch.Mode == (useStoneRanged
                            ? CombatPositionSearchMode.Stone : CombatPositionSearchMode.Bow);
                    if (bowPositionScanCd <= 0f || continuingBowPositionSearch)
                    {
                        bowPositionScanCd = 0.55f;
                        // El brazo de protección previo a reunirse con el dueño puede omitir
                        // la búsqueda de tiro; inicializar la ruta conserva un resultado nulo
                        // explícito mientras el planificador incremental está desactivado.
                        List<PathStep> firingRoute = null;
                        // Mientras todavía regresa al dueño, no abandona ese trayecto para
                        // buscar ángulos de arco. Una vez dentro de la burbuja compartida,
                        // cualquier punto de tiro y todos sus waypoints quedan tethered a 5 m.
                        bowPositionSearchAttempted = !(stormDefense && !stormDefenseJoined);
                        Vec3d incrementalBowStand = null;
                        bool incrementalBowIncomplete = false;
                        CombatPositionSearchStatus bowPositionStatus = bowPositionSearchAttempted
                            ? SearchCombatPositionIncremental(foe,
                                useStoneRanged ? CombatPositionSearchMode.Stone : CombatPositionSearchMode.Bow,
                                useStoneRanged ? (float)Math.Max(5.5d, meleeSwitchDistance + 1.0d)
                                    : meleeSwitchDistance, flyingTarget, 5, MaxExpand,
                                combatSearchGuardCenter, combatLocalAnchor, combatLocalAnchorRadius,
                                null, out incrementalBowStand, out firingRoute,
                                out incrementalBowIncomplete)
                            : CombatPositionSearchStatus.Failed;
                        if (bowPositionStatus == CombatPositionSearchStatus.Pending)
                        {
                            CancelBowDraw();
                            SetHeld(rangedSlot.Itemstack);
                            combatTargetValidationPending = true;
                            LogCd("combat-bow-position-wait-" + foe.EntityId, 3f,
                                "mantengo la tarea de combate mientras termina la búsqueda incremental de posición de tiro");
                            return true;
                        }
                        bowFiringStand = bowPositionStatus == CombatPositionSearchStatus.Found
                            ? incrementalBowStand : null;
                        if (bowFiringStand != null && entity.Pos.XYZ.DistanceTo(bowFiringStand) > 0.15)
                        {
                            // Incluso un ajuste corto puede ser necesario para despejar
                            // una esquina y alcanzar la línea de tiro exacta.
                            GoToCombatApproach(bowFiringStand, firingRoute, 0.15f, combatSearchGuardCenter);
                            return true;
                        }
                    }

                    // Contra un volador no se inventa un ataque melee cuando su cuerpo
                    // está fuera de alcance. Se conserva el arco, se detiene la persecución
                    // inútil y se reintenta encontrar una posición de tiro tras el cooldown.
                    bowFiringStand = null;
                    CancelBowDraw();
                    if (flyingTarget && !flyingTargetMeleeReachable)
                    {
                        SetHeld(rangedSlot.Itemstack);
                        StopNav();
                        bowPositionScanCd = Math.Max(bowPositionScanCd, 0.75f);
                        CacheTemporarilyUnengageableCombatTarget(foe, 6000L, combatSearchGuardCenter,
                            localCenter: combatLocalAnchor, localRadius: combatLocalAnchorRadius,
                            searchAttempted: bowPositionSearchAttempted);
                        LogCd("combat-flying-no-shot-stand-" + foe.EntityId, 8f,
                            "no encontré una posición de tiro accesible contra " + foe.Code
                            + "; lo aparto temporalmente para atender otros objetivos y reintentar después");
                        // Una búsqueda completa de posiciones de tiro ya confirmó que
                        // este objetivo no se puede resolver ahora. El Guardia no debe
                        // conservarlo como foco ni detener la patrulla/desollado durante
                        // todo el backoff; la caché lo aparta y el siguiente tick puede
                        // seleccionar otra amenaza alcanzable.
                        if (IsGuardWorkProfile() && IsCurrentCombatTarget(foe))
                            TraceCombatTargetLost("sin posición de tiro accesible; cedo el foco durante el enfriamiento del objetivo");
                        return true;
                    }

                    // Recuperar el fallback melee del comportamiento funcional anterior:
                    // si el arco no obtiene una posición alcanzable contra un objetivo
                    // terrestre, intentar una posición melee distinta, pero solo con
                    // arma, línea física y ruta A* confirmadas. Los voladores ya salieron
                    // por la rama anterior y nunca reciben este fallback terrestre.
                    ItemSlot fallbackWeapon = EnsureInHotbar(FindWeaponSlot());
                    if (!flyingTarget && fallbackWeapon?.Itemstack != null)
                    {
                        RecordCombatLearningOutcome(DecisionLearningOutcome.PathUnavailable, foe);
                        bowMeleeFallbackTargetEntityId = foe.EntityId;
                        Vec3d meleeApproach = approachStand;
                        List<PathStep> meleeApproachRoute = approachPath;
                        bool meleeSearchIncomplete = false;
                        bool meleeSearchPending = false;
                        long meleeRetryMs = 0L;
                        bool meleeFallbackFound = meleeApproach != null
                            && meleeApproachRoute != null && meleeApproachRoute.Count > 0;
                        if (!meleeFallbackFound)
                            meleeFallbackFound = TryFindValidatedCombatMeleeApproach(foe,
                                combatSearchGuardCenter, out meleeApproach, out meleeApproachRoute,
                                out meleeSearchIncomplete, out meleeRetryMs, out meleeSearchPending,
                                combatLocalAnchor, combatLocalAnchorRadius);
                        if (!meleeFallbackFound && meleeSearchPending)
                        {
                            combatTargetValidationPending = true;
                            LogCd("combat-melee-fallback-incremental-wait-" + foe.EntityId, 3f,
                                "la búsqueda melee alternativa sigue procesándose entre ticks; conservo la defensa sin lanzar otra búsqueda síncrona");
                            return true;
                        }
                        if (meleeFallbackFound && meleeApproach != null
                            && meleeApproachRoute != null && meleeApproachRoute.Count > 0)
                        {
                            SetCombatLearningPending(foe, DecisionLearningAction.Melee,
                                meleeBodyDistance, true);
                            SetHeld(fallbackWeapon.Itemstack);
                            bowFiringStand = null;
                            bowFiringTargetEntityId = 0L;
                            bowPositionScanCd = 0f;
                            CancelBowDraw();
                            GoToCombatApproach(meleeApproach, meleeApproachRoute, 0.08f,
                                combatSearchGuardCenter);
                            LogCd("combat-bow-tryfight-melee-fallback-" + foe.EntityId, 8f,
                                "sin posición de tiro alcanzable; cambio a una aproximación melee terrestre validada por A* y línea de golpe");
                            return true;
                        }

                        bowFiringStand = null;
                        bowFiringTargetEntityId = 0L;
                        bowPositionScanCd = Math.Max(bowPositionScanCd, 0.75f);
                        StopNav();
                        CancelBowDraw();
                        if (IsCurrentCombatTarget(foe))
                            TraceCombatTargetLost("fallaron tanto el punto de tiro como la aproximación melee validada; cedo el foco durante el backoff");
                        LogCd("combat-bow-melee-fallback-no-access-" + foe.EntityId, 8f,
                            "no hay acceso de arco ni stand melee con ruta A*; reintentaré en "
                            + meleeRetryMs + " ms"
                            + (meleeSearchIncomplete ? " (búsqueda limitada)" : " (búsqueda agotada)"));
                        return true;
                    }

                    // Sin arma melee no se autoriza convertir el arco en una persecución
                    // cuerpo a cuerpo ni golpear con los puños. Se cede el foco temporal.
                    RecordCombatLearningOutcome(DecisionLearningOutcome.PathUnavailable, foe);
                    SetHeld(rangedSlot?.Itemstack);
                    bowFiringTargetEntityId = 0L;
                    bowPositionScanCd = Math.Max(bowPositionScanCd, 0.75f);
                    StopNav();
                    CacheTemporarilyUnengageableCombatTarget(foe, 6000L, combatSearchGuardCenter,
                        localCenter: combatLocalAnchor, localRadius: combatLocalAnchorRadius,
                        searchAttempted: bowPositionSearchAttempted);
                    if (IsCurrentCombatTarget(foe))
                        TraceCombatTargetLost("sin posición de tiro ni arma melee; cedo temporalmente el foco");
                    LogCd("combat-bow-no-access-yield-" + foe.EntityId, 8f,
                        "no hay posición de tiro y tampoco llevo arma melee utilizable; no inicio una persecución desarmada");
                    return true;
                }

                // PathTraverser controla el rumbo mientras recorre los waypoints. Girar
                // hacia el enemigo en cada tick antes de llegar al punto de tiro pisa su
                // orientación de ruta y deja al NPC empujando la pared/ventana. Solo mirar
                // al objetivo cuando la línea de tiro ya es válida y se puede disparar.
                FaceTowards(foe.Pos.X, foe.Pos.Z);
                bowFiringStand = null;
                bowFiringTargetEntityId = foe.EntityId;
                bowPositionScanCd = 0f;
                StopNav();
                float selectedRangedCooldown = useStoneRanged ? stoneThrowTimer : bowReloadTimer;
                if (selectedRangedCooldown > 0f)
                {
                    CancelBowDraw();
                    CancelStoneCharge();
                    SetHeld(rangedSlot.Itemstack);
                    return true;
                }

                if (useStoneRanged)
                {
                    if (bowDrawing || bowDrawingSlot != null) CancelBowDraw();
                    SetHeld(stoneSlot.Itemstack);
                    TickStoneThrow(stoneSlot, foe, dtNow);
                    return true;
                }

                // El arco no debe heredar una carga de mano iniciada con piedras.
                CancelStoneCharge();
                if (!bowDrawing || bowTargetEntityId != foe.EntityId || !ReferenceEquals(bowDrawingSlot, bowSlot))
                {
                    CancelBowDraw();
                    BeginBowDraw(bowSlot, foe);
                }

                if (bowDrawing)
                {
                    // EntityPlayerBot actualiza las poses de manos desde su propio controlador.
                    // Reafirmar bowaim mientras dura el tensado evita que esa actualización
                    // sustituya la pose de apuntado después de equipar las manos.
                    if (!string.IsNullOrEmpty(bowAimAnimation)
                        && !entity.AnimManager.IsAnimationActive(bowAimAnimation))
                    {
                        entity.AnimManager.StartAnimation(bowAimAnimation);
                    }

                    bowDrawElapsed += dtNow;
                    int renderVariant = GameMath.Clamp((int)Math.Ceiling(bowDrawElapsed * 4f), 1, 3);
                    // La animación del arco solo cambia de variante tres veces durante
                    // el tensado. No marcar inventario/manos como dirty en cada tick.
                    if (bowSlot.Itemstack.Attributes.GetInt("renderVariant", 0) != renderVariant)
                    {
                        bowSlot.Itemstack.Attributes.SetInt("renderVariant", renderVariant);
                        bowSlot.MarkDirty();
                        ForceHeldVisual(bowSlot.Itemstack);
                    }

                    if (bowDrawElapsed >= BowDrawDuration)
                    {
                        FireArrow(bowSlot, arrowSlot, foe, BowShotDistance(entity.Pos.XYZ, foe), combatSearchGuardCenter);
                    }
                }
                return true;
            }

            // Cerca del enemigo, o sin equipo a distancia: melee como antes. Esta rama
            // solo es válida para un volador si su volumen corporal está realmente
            // dentro del alcance; en caso contrario nunca ejecuta daño a través del aire.
            if (flyingTarget && !flyingTargetMeleeReachable && !flyingTargetMeleeApproachable)
            {
                CancelBowDraw();
                SetHeld(bowSlot?.Itemstack);
                StopNav();
                LogCd("combat-flying-melee-denied-" + foe.EntityId, 8f,
                    "mantengo distancia: " + foe.Code + " sigue fuera del alcance corporal de melee");
                return true;
            }
            LogCd("combat-style-frontal-" + foe.EntityId, 8f,
                "estilo frontal: melee por distancia corta; separación corporal="
                + meleeBodyDistance.ToString("0.0"));
            CombatLineOfSightResult meleeLine = TraceMeleeLineOfSightFrom(
                entity.Pos.XYZ, foe, out Entity meleeInterceptor);
            SetCombatLearningPending(foe, DecisionLearningAction.Melee,
                dist, meleeLine == CombatLineOfSightResult.Clear);
            CancelBowDraw();
            CancelStoneCharge();
            bowFiringStand = null;
            bowFiringTargetEntityId = 0;
            bowPositionScanCd = 0f;
            ItemSlot wslot = EnsureInHotbar(FindWeaponSlot());
            ItemStack weapon = wslot?.Itemstack;
            if (weapon == null)
            {
                // Segunda barrera: no ejecutar jamás el daño base de puños si una ruta
                // táctica o de emergencia acaba entrando en la rama melee sin arma.
                CancelBowDraw();
                SetHeld(null);
                StopNav();
                Say("msg-no-weapon", 600);
                LogCd("combat-fist-attack-blocked", 8f,
                    "ataque cuerpo a cuerpo cancelado: no hay un arma utilizable en el inventario del compañero");
                return false;
            }
            SetHeld(weapon);

            bool flightCanStrikeMelee = !flyingTarget || flyingTargetMeleeReachable;
            double meleeInterceptorDistance = meleeInterceptor != null
                ? entity.Pos.XYZ.DistanceTo(meleeInterceptor.Pos.XYZ) : double.MaxValue;
            bool canStrikeHostileInterceptor = meleeLine == CombatLineOfSightResult.HostileIntercepted
                && meleeInterceptor != null
                && CombatMeleeBodyDistance(meleeInterceptor, meleeInterceptorDistance) <= 2.4d;
            if (meleeLine == CombatLineOfSightResult.HostileIntercepted
                && meleeInterceptor != null && !canStrikeHostileInterceptor)
            {
                // Un hostil delante no es una pared ni invalida el acceso al objetivo.
                // Si todavía está fuera de alcance, conservar la aproximación existente
                // (o avanzar hacia el objetivo) y reevaluar; nunca lanzar la búsqueda de
                // flancos A* por la mera presencia de esa entidad.
                bool reachedExistingApproach = approachStand != null
                    && entity.Pos.XYZ.DistanceTo(approachStand) <= 0.20d;
                if (approachStand != null && !reachedExistingApproach)
                    GoToCombatApproach(approachStand, approachPath, 0.08f, combatSearchGuardCenter);
                else if (!navigating || navTarget == null)
                    GoTo(meleeInterceptor.Pos.XYZ, FightSpeed, 1.5f, 1.5, combatPrecision: true);
                LogCd("combat-melee-hostile-interceptor-approaching-" + meleeInterceptor.EntityId, 3f,
                    "hostil " + meleeInterceptor.Code + " ocupa el corredor melee, pero aún está fuera de alcance; conservo/continúo la aproximación sin marcar WorldBlocked ni buscar otro flanco");
                return true;
            }
            if ((flightCanStrikeMelee && CombatMeleeBodyDistance(foe, dist) <= 2.4d)
                || canStrikeHostileInterceptor)
            {
                if (meleeLine == CombatLineOfSightResult.Blocked)
                {
                    // Una puerta cerrada, pared u otra entidad bloquea el golpe. No
                    // aplicar daño, desgaste ni animación de impacto a través del obstáculo.
                    // Si A* ya validó un punto alternativo con línea despejada, usar esa
                    // aproximación incluso aunque la distancia directa al enemigo sea
                    // inferior a 2,4 bloques: la cercanía no significa que exista acceso.
                    CancelBowDraw();
                    RecordCombatLearningOutcome(DecisionLearningOutcome.WorldBlocked, foe);
                    if (approachStand != null && HasMeleeLineOfSightFrom(approachStand, foe))
                    {
                        double standDx = entity.Pos.X - approachStand.X;
                        double standDz = entity.Pos.Z - approachStand.Z;
                        double horizontalStandDistance = Math.Sqrt(standDx * standDx + standDz * standDz);
                        double verticalStandDistance = Math.Abs(entity.Pos.Y - approachStand.Y);
                        if (horizontalStandDistance <= 0.08d && verticalStandDistance <= 0.5d)
                        {
                            // A* validó la línea desde el centro geométrico de la celda,
                            // pero el compañero ya llegó y el raycast real sigue chocando.
                            // No volver a mandar al mismo punto: descartarlo temporalmente
                            // y pedir al selector otro flanco con LOS comprobada.
                            RejectCombatMeleeStand(foe, approachStand, combatSearchGuardCenter,
                                combatLocalAnchor, combatLocalAnchorRadius);
                            combatPathScanCd = 0f;
                            combatTargetValidationPending = true;
                            StopNav();
                            LogCd("combat-melee-stand-rejected-los-" + foe.EntityId, 4f,
                                "ya llegué al punto de ataque, pero la línea real sigue bloqueada; "
                                + "descarto este flanco y buscaré otra posición en vez de repetir la ruta: "
                                + approachStand);
                        }
                        else
                        {
                            // Acercarse con una tolerancia más precisa. La validación de
                            // LOS desde el centro de la celda no basta para declarar llegada.
                            GoToCombatApproach(approachStand, approachPath, 0.08f, combatSearchGuardCenter);
                            LogCd("combat-melee-reposition-los-" + foe.EntityId, 5f,
                                "el golpe a " + foe.Code + " está bloqueado; avanzo al punto validado "
                                + "y centraré la posición antes de volver a comprobar el golpe "
                                + approachStand);
                        }
                    }
                    else
                    {
                        // La posición validada pudo quedar obsoleta (por ejemplo, alguien
                        // cerró una puerta después del cálculo). Invalidarla permite buscar
                        // otro acceso, pero no repetir daño ni A* en cada tick: la nueva
                        // búsqueda quedará bajo el backoff temporal por EntityId.
                        bool preserveRejectedStandState = combatPathCache.TryGetValue(foe.EntityId,
                            out CombatPathCacheEntry blockedStandCache)
                            && HasReusableRejectedCombatMeleeStands(blockedStandCache, foe,
                                combatSearchGuardCenter, combatLocalAnchor, combatLocalAnchorRadius,
                                sapi?.World?.ElapsedMilliseconds ?? 0L);
                        if (preserveRejectedStandState)
                        {
                            blockedStandCache.RetryAtMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
                            blockedStandCache.SearchOrigin = entity.Pos.XYZ.Clone();
                            combatPathCache[foe.EntityId] = blockedStandCache;
                        }
                        else
                        {
                            combatPathCache.Remove(foe.EntityId);
                        }
                        combatTargetValidationPending = true;
                        StopNav();
                        LogCd("combat-melee-blocked-los-" + foe.EntityId, 5f,
                            "el golpe a " + foe.Code + " está bloqueado por un obstáculo; buscaré otro acceso antes de atacar");
                    }
                    return true;
                }

                Entity meleeAttackTarget = foe;
                if (meleeLine == CombatLineOfSightResult.HostileIntercepted && meleeInterceptor != null)
                {
                    double interceptorDistance = meleeInterceptorDistance;
                    if (CombatMeleeBodyDistance(meleeInterceptor, interceptorDistance) > 2.4d)
                    {
                        // El rayo confirma que otro hostil ocupa el corredor de golpe,
                        // pero todavía está fuera del alcance corporal. No es una pared:
                        // conservar Combat/la navegación actual y volver a comprobar,
                        // sin invalidar la ruta ni pedir otro flanco a A*.
                        LogCd("combat-melee-hostile-interceptor-out-of-reach-" + meleeInterceptor.EntityId, 3f,
                            "otro hostil intercepta el golpe a " + foe.Code
                            + ", pero aún está fuera del alcance melee; mantengo el acceso actual y reevalúo");
                        return true;
                    }
                    meleeAttackTarget = meleeInterceptor;
                    SetCombatLearningPending(meleeAttackTarget, DecisionLearningAction.Melee,
                        interceptorDistance, true);
                    LogCd("combat-melee-hostile-interceptor-" + foe.EntityId + "-" + meleeInterceptor.EntityId, 3f,
                        "otro hostil se interpone entre el compañero y " + foe.Code
                        + "; lo golpeo como amenaza inmediata sin cambiar el foco táctico principal");
                }

                // Un stand melee que ya fue validado por A* puede quedar a unos
                // centímetros del alcance corporal mientras el NPC sigue avanzando.
                // Detener la ruta en cada golpe hacía que el siguiente tick volviera
                // a solicitar el mismo tramo de uno/dos pasos, sin progreso real.
                // Mantenerla solo cuando sigue siendo exactamente la aproximación
                // validada del objetivo actual; los interceptores y ataques directos
                // conservan el comportamiento anterior.
                bool keepValidatedMeleeApproach = meleeAttackTarget == foe
                    && approachStand != null
                    && navigating && navTarget != null
                    && navTarget.DistanceTo(approachStand) < 0.45d
                    && entity.Pos.XYZ.DistanceTo(approachStand) > 0.20d;
                if (keepValidatedMeleeApproach)
                {
                    LogCd("combat-melee-keep-validated-route-" + foe.EntityId, 5f,
                        "mantengo la ruta A* hacia el stand melee validado mientras ejecuto el golpe; evitaré reiniciar la misma aproximación en cada tick");
                }
                else
                {
                    StopNav();
                    FaceTowards(meleeAttackTarget.Pos.X, meleeAttackTarget.Pos.Z);
                }
                if (actionCd <= 0)
                {
                    float dmg = 0.5f;
                    int tier = 0;
                    if (weapon?.Collectible != null)
                    {
                        float ap = CompanionCompat.AttackPower(weapon);
                        dmg = ap > 0 ? ap : 0.5f;
                        tier = CompanionCompat.WeaponDamageTier(weapon);
                        // Bonificación exclusiva del daño de armas melee ejecutado por
                        // el compañero. No se aplica a jugadores, puños ni proyectiles.
                        dmg *= 1.10f;
                    }
                    EntityBehaviorHealth targetHealth = meleeAttackTarget.GetBehavior<EntityBehaviorHealth>();
                    float targetHealthBefore = targetHealth?.Health ?? -1f;
                    meleeAttackTarget.ReceiveDamage(new DamageSource
                    {
                        Source = EnumDamageSource.Entity,
                        SourceEntity = entity,
                        Type = EnumDamageType.SlashingAttack,
                        DamageTier = tier
                    }, dmg);
                    // La muestra positiva de melee requiere daño realmente observado;
                    // una llamada aceptada contra un enemigo inmune no es un golpe exitoso.
                    if (targetHealthBefore >= 0f)
                    {
                        float targetHealthAfter = targetHealth?.Health ?? targetHealthBefore;
                        bool confirmedDamage = targetHealthAfter < targetHealthBefore - 0.001f;
                        RecordCombatLearningOutcome(confirmedDamage
                            ? DecisionLearningOutcome.Success : DecisionLearningOutcome.ExecutionFailure, meleeAttackTarget);
                    }
                    else
                    {
                        // El ataque ocurrió, pero no existe una medición de salud que
                        // permita confirmar el resultado; no reutilizar la muestra luego.
                        RecordCombatLearningOutcome(DecisionLearningOutcome.Unresolved, meleeAttackTarget);
                    }
                    if (wslot != null) WearItem(wslot, 1);

                    EnumTool? wt = CompanionCompat.ToolOf(weapon?.Collectible, wslot);
                    PlayOnce(weapon == null ? "breakhand" : wt == EnumTool.Spear ? "spearhit" : wt == EnumTool.Sword ? "swordhit" : "hit", 0.7f);
                    actionCd = 0.75f;
                    if (attackLogCd <= 0)
                    {
                        attackLogCd = 10f;
                        Log("ataco a " + meleeAttackTarget.Code
                            + (meleeAttackTarget.EntityId != foe.EntityId
                                ? " (interceptor hostil delante de " + foe.Code + ")" : "")
                            + " con " + (weapon?.Collectible?.Code?.ToString() ?? "los puños")
                            + " (daño " + dmg.ToString("0.0") + ")");
                    }
                }
            }
            else
            {
                Vec3d target = approachStand;
                List<PathStep> targetRoute = approachPath;
                bool meleeSearchPending = false;
                if (target == null
                    && !TryFindValidatedCombatMeleeApproach(foe, combatSearchGuardCenter,
                        out target, out targetRoute, out bool meleeSearchIncomplete,
                        out long meleeRetryMs, out meleeSearchPending,
                        combatLocalAnchor, combatLocalAnchorRadius))
                {
                    if (meleeSearchPending)
                    {
                        combatTargetValidationPending = true;
                        LogCd("combat-melee-approach-incremental-wait-" + foe.EntityId, 3f,
                            "sigo validando la aproximación melee con A* incremental; no libero ni cambio el foco mientras la búsqueda está activa");
                        return true;
                    }
                    StopNav();
                    CancelBowDraw();
                    TraceCombatTargetLost("no hay punto de ataque melee con ruta A* y línea de golpe confirmadas; libero Combat durante el backoff");
                    LogCd("combat-melee-no-access-" + foe.EntityId, 8f,
                        "no persigo la posición del enemigo sin una aproximación A* confirmada; "
                        + "reintentaré en " + meleeRetryMs + " ms"
                        + (meleeSearchIncomplete ? " (búsqueda limitada)" : " (búsqueda agotada)"));
                    return true;
                }
                GoToCombatApproach(target, targetRoute, 0.08f, combatSearchGuardCenter);
            }
            return true;
        }

        void YieldRecollectionCombatToFlee(string reason)
        {
            bool damageTriggered = damageResponseCombatActive;
            if (damageTriggered)
            {
                damageResponseCombatActive = false;
                damageResponseFleeActive = true;
            }
            if (IsWorkCloseDefenseProfile())
            {
                recollectionDefenseFleeRequested = true;
                recollectionDefenseFleeHoldTimer = Math.Max(recollectionDefenseFleeHoldTimer, 2.25f);
            }

            if (fighting)
            {
                fighting = false;
                CancelBowDraw();
                CancelStoneCharge();
                bowFiringStand = null;
                bowFiringTargetEntityId = 0;
                SetHeld(null);
                MaintainOffhandItem(); // devolver la mano secundaria al ceder la defensa a huida
                StopNav();
                TraceCombatTargetLost(reason ?? "defensa cercana cedida a huida");
            }
            if (!damageTriggered && comp?.IsHired == true
                && coordinatedTaskOwner == AutonomyIntent.Combat)
                TaskCoordinatorComplete(AutonomyIntent.Combat, "defensa cercana cedida a huida");
            LogCd("recollection-defense-yield", 5f,
                (reason ?? "amenaza peligrosa") + "; cedo el turno a la huida");
        }

        struct HostileAttackProfile
        {
            public float Damage;
            public int DamageTier;
            public bool ProjectileDamage;
            public bool Known;
        }

        static bool IsProjectileAttackTask(string taskCode)
        {
            if (string.IsNullOrEmpty(taskCode)) return false;

            // Los task codes de disparo, lanzamiento y ataques a distancia indican
            // que el daño llegará mediante un proyectil. Los task codes desconocidos
            // se tratan como físicos: es la estimación más conservadora (20% de escudo).
            return taskCode.Contains("shoot")
                || taskCode.Contains("throw")
                || taskCode.Contains("projectile")
                || taskCode.Contains("ranged");
        }

        bool TryReadHostileAttackProfile(Entity hostile, out HostileAttackProfile profile)
        {
            profile = new HostileAttackProfile { Damage = 0f, DamageTier = -1, ProjectileDamage = false, Known = false };
            if (hostile?.Properties?.Server?.BehaviorsAsJsonObj == null) return false;

            try
            {
                foreach (JsonObject behavior in hostile.Properties.Server.BehaviorsAsJsonObj)
                {
                    if (!string.Equals(behavior?["code"].AsString(), "taskai", StringComparison.OrdinalIgnoreCase)) continue;
                    JsonObject[] tasks = behavior["aitasks"].AsArray();
                    if (tasks == null) continue;

                    foreach (JsonObject task in tasks)
                    {
                        string taskCode = task?["code"].AsString("")?.ToLowerInvariant() ?? "";
                        if (!(taskCode.Contains("attack") || taskCode.Contains("melee")
                            || IsProjectileAttackTask(taskCode))) continue;

                        bool meleeTask = taskCode.Contains("meleeattack");
                        bool projectileAttack = !meleeTask && IsProjectileAttackTask(taskCode);
                        // Los AiTaskMeleeAttack vanilla usan daño=2 y tier=0 cuando
                        // la entidad no declara esos campos explícitamente.
                        float damage = task["damage"].AsFloat(meleeTask ? 2f : -1f);
                        int tier = task["damageTier"].AsInt(meleeTask ? 0 : -1);
                        ApplyEntityTypeFloatOverride(task["damageByType"], entity, ref damage);
                        ApplyEntityTypeIntOverride(task["damageTierByType"], entity, ref tier);
                        if (damage < 0f && tier < 0) continue;
                        if (damage < 0f) damage = 3f;
                        if (tier < 0) tier = 0;

                        // Para decidir riesgo se toma el ataque más peligroso declarado
                        // por la IA, no el primer task encontrado.
                        bool equalRawThreat = tier == profile.DamageTier
                            && Math.Abs(damage - profile.Damage) <= 0.0001f;
                        // Si ambos ataques declaran el mismo daño/tier, conservar el
                        // físico: al recibirlo el escudo reduce 20%, no 30%, por lo que
                        // evita subestimar el peor caso cuando una IA ofrece ambas vías.
                        bool preferPhysicalOnTie = equalRawThreat
                            && profile.ProjectileDamage && !projectileAttack;
                        if (!profile.Known || tier > profile.DamageTier
                            || (tier == profile.DamageTier && damage > profile.Damage)
                            || preferPhysicalOnTie)
                        {
                            profile.Damage = damage;
                            profile.DamageTier = tier;
                            profile.ProjectileDamage = projectileAttack;
                            profile.Known = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogCd("guard-threat-read", 60f, "no pude leer el perfil de ataque de " + hostile.Code + ": " + ex.Message);
            }
            return profile.Known;
        }

        void ApplyEntityTypeFloatOverride(JsonObject mapObject, Entity target, ref float value)
        {
            if (mapObject == null || !mapObject.Exists || target?.Code == null) return;
            try
            {
                Dictionary<string, float> map = mapObject.AsObject<Dictionary<string, float>>();
                if (map == null) return;
                string code = target.Code.ToString();
                string path = target.Code.Path;
                int bestSpecificity = -1;
                foreach (var pair in map)
                {
                    if (!EntityCodePatternMatches(pair.Key, code, path)) continue;
                    int specificity = pair.Key.Replace("*", "").Length;
                    if (specificity <= bestSpecificity) continue;
                    bestSpecificity = specificity;
                    value = pair.Value;
                }
            }
            catch { }
        }

        void ApplyEntityTypeIntOverride(JsonObject mapObject, Entity target, ref int value)
        {
            if (mapObject == null || !mapObject.Exists || target?.Code == null) return;
            try
            {
                Dictionary<string, int> map = mapObject.AsObject<Dictionary<string, int>>();
                if (map == null) return;
                string code = target.Code.ToString();
                string path = target.Code.Path;
                int bestSpecificity = -1;
                foreach (var pair in map)
                {
                    if (!EntityCodePatternMatches(pair.Key, code, path)) continue;
                    int specificity = pair.Key.Replace("*", "").Length;
                    if (specificity <= bestSpecificity) continue;
                    bestSpecificity = specificity;
                    value = pair.Value;
                }
            }
            catch { }
        }

        static bool EntityCodePatternMatches(string pattern, string fullCode, string path)
        {
            if (string.IsNullOrEmpty(pattern)) return false;
            if (pattern == "*") return true;
            bool full = WildcardCodeMatch(fullCode, pattern);
            return full || WildcardCodeMatch(path, pattern);
        }

        static bool WildcardCodeMatch(string value, string pattern)
        {
            if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(pattern)) return false;
            int firstStar = pattern.IndexOf('*');
            if (firstStar < 0) return string.Equals(value, pattern, StringComparison.OrdinalIgnoreCase);
            string[] parts = pattern.Split('*');
            int cursor = 0;
            if (!pattern.StartsWith("*", StringComparison.Ordinal) && parts[0].Length > 0)
            {
                if (!value.StartsWith(parts[0], StringComparison.OrdinalIgnoreCase)) return false;
                cursor = parts[0].Length;
            }
            int start = pattern.StartsWith("*", StringComparison.Ordinal) ? 0 : 1;
            for (int i = start; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0) continue;
                int found = value.IndexOf(part, cursor, StringComparison.OrdinalIgnoreCase);
                if (found < 0) return false;
                cursor = found + part.Length;
            }
            if (!pattern.EndsWith("*", StringComparison.Ordinal) && parts.Length > 0 && parts[parts.Length - 1].Length > 0)
                return value.EndsWith(parts[parts.Length - 1], StringComparison.OrdinalIgnoreCase);
            return true;
        }

        bool CombatPathSpatialContextMatches(CombatPathCacheEntry cached, BlockPos guardCenter,
            Vec3d localCenter = null, double localRadius = 0d)
        {
            bool sameSearchContext = guardCenter == null
                ? !cached.RadiusConstrained
                : cached.RadiusConstrained
                    && cached.RadiusCenterX == guardCenter.X
                    && cached.RadiusCenterY == guardCenter.Y
                    && cached.RadiusCenterZ == guardCenter.Z
                    && Math.Abs(cached.GuardRadius - comp.GuardianRadius) < 0.01f;
            if (!sameSearchContext) return false;

            bool localConstrained = localCenter != null && localRadius > 0d;
            bool sameLocalContext = !localConstrained
                ? !cached.LocalRadiusConstrained
                : cached.LocalRadiusConstrained
                    && Math.Abs(cached.LocalRadius - localRadius) < 0.1d
                    && (new Vec3d(cached.LocalCenterX, cached.LocalCenterY,
                        cached.LocalCenterZ)).SquareDistanceTo(localCenter.X, localCenter.Y, localCenter.Z) <= 2.25d;
            return sameLocalContext;
        }

        bool CombatPathContextMatches(CombatPathCacheEntry cached, BlockPos guardCenter,
            Vec3d localCenter = null, double localRadius = 0d)
        {
            if (!CombatPathSpatialContextMatches(cached, guardCenter, localCenter, localRadius))
                return false;

            // Una ruta positiva conserva su punto de destino y vuelve a calcularse desde
            // la posición actual si el origen cambió. Un resultado negativo, en cambio,
            // solo demuestra inaccesibilidad desde el origen y las burbujas usadas.
            if (cached.Safe) return true;
            return cached.SearchOrigin != null && entity?.Pos != null
                && entity.Pos.XYZ.DistanceTo(cached.SearchOrigin) <= 2.5d;
        }

        bool HasReusableRejectedCombatMeleeStands(CombatPathCacheEntry cached, Entity target,
            BlockPos guardCenter, Vec3d localCenter, double localRadius, long nowMs)
        {
            return target != null
                && cached.RejectedMeleeStands != null && cached.RejectedMeleeStands.Count > 0
                && nowMs < cached.RejectedMeleeStandsUntilMs
                && cached.TargetPosition != null
                && target.Pos.XYZ.DistanceTo(cached.TargetPosition) <= 1.5d
                && CombatPathSpatialContextMatches(cached, guardCenter, localCenter, localRadius);
        }

        bool IsKnownUnreachableCombatTarget(Entity hostile, BlockPos guardCenter = null,
            bool allowUnrestrictedSearch = false, Vec3d localCenter = null, double localRadius = 0d)
        {
            if (hostile == null || !combatPathCache.TryGetValue(hostile.EntityId, out CombatPathCacheEntry cached))
                return false;
            bool sameContext = CombatPathContextMatches(cached, guardCenter, localCenter, localRadius);
            // Una búsqueda sin radio de patrulla es más permisiva que la búsqueda
            // restringida al puesto. Si ni siquiera encontró acceso desde el mismo
            // origen, el detector de presencia puede tratarla como inaccesible también
            // dentro del puesto; el caso inverso no es válido.
            if (!sameContext && allowUnrestrictedSearch && guardCenter != null
                && !cached.RadiusConstrained && cached.SearchOrigin != null && entity?.Pos != null
                && entity.Pos.XYZ.DistanceTo(cached.SearchOrigin) <= 2.5d)
                sameContext = true;
            if (!sameContext || cached.Safe
                || cached.RetryAtMs <= (sapi?.World?.ElapsedMilliseconds ?? 0L)) return false;

            // El fallo pertenece al EntityId durante su enfriamiento, pero solo mientras
            // el compañero siga cerca del origen de búsqueda y dentro del mismo contexto
            // de patrulla. El movimiento del hostil por sí solo no reinicia el backoff;
            // moverse el compañero a otra zona sí permite validar un nuevo acceso.
            return true;
        }

        void UpdateEscortThreatCache(Entity ownerEnt)
        {
            if (sapi == null || entity?.Pos == null)
            {
                cachedEscortThreatCount = 0;
                cachedEscortHasSuperiorThreat = false;
                cachedEscortHostilePresence = false;
                escortThreatCountCooldown = 0f;
                return;
            }
            if (escortThreatCountCooldown > 0f) return;

            // Reutiliza exactamente los volúmenes originales de percepción del Escolta:
            // 14 bloques alrededor del dueño y 9 alrededor del compañero, con 6 verticales.
            // La presencia bruta se calcula ANTES del filtro A*: un enemigo no deja de
            // existir para la protección solo porque no haya una ruta de ataque disponible.
            // cachedEscortThreatCount conserva su semántica previa (hostiles utilizables para
            // evaluación táctica), por lo que no cambia la retirada ni las alertas existentes.
            var seen = new HashSet<long>();
            cachedEscortThreatCount = 0;
            cachedEscortHasSuperiorThreat = false;
            cachedEscortHostilePresence = false;
            bool hasOwner = ownerEnt != null && ownerEnt.Alive
                && ownerEnt.Pos.Dimension == entity.Pos.Dimension;

            if (hasOwner)
            {
                Entity[] aroundOwner = sapi.World.GetEntitiesAround(ownerEnt.Pos.XYZ, 14f, 6f, e => IsHostile(e));
                if (aroundOwner != null)
                {
                    foreach (Entity hostile in aroundOwner)
                    {
                        if (hostile == null || !hostile.Alive || hostile.Pos.Dimension != entity.Pos.Dimension) continue;
                        cachedEscortHostilePresence = true;
                        if (IsKnownUnreachableCombatTarget(hostile) || !seen.Add(hostile.EntityId)) continue;
                        cachedEscortThreatCount++;
                        if (!cachedEscortHasSuperiorThreat && ShouldRetreatFromHostile(hostile, out _))
                            cachedEscortHasSuperiorThreat = true;
                    }
                }
            }

            Entity[] aroundCompanion = sapi.World.GetEntitiesAround(entity.Pos.XYZ, 9f, 6f, e => IsHostile(e));
            if (aroundCompanion != null)
            {
                foreach (Entity hostile in aroundCompanion)
                {
                    if (hostile == null || !hostile.Alive || hostile.Pos.Dimension != entity.Pos.Dimension) continue;
                    cachedEscortHostilePresence = true;
                    // Sin dueño disponible solo se usa la presencia local para impedir
                    // desuello; se conservan los antiguos contadores tácticos en cero.
                    if (!hasOwner || IsKnownUnreachableCombatTarget(hostile)
                        || !seen.Add(hostile.EntityId)) continue;
                    cachedEscortThreatCount++;
                    if (!cachedEscortHasSuperiorThreat && ShouldRetreatFromHostile(hostile, out _))
                        cachedEscortHasSuperiorThreat = true;
                }
            }

            escortThreatCountCooldown = 0.5f;
        }

        void GetBestAvailableCombatOffense(out bool hasOffense, out int bestTier,
            out float bestPower)
        {
            ItemStack melee = FindWeaponSlot()?.Itemstack;
            hasOffense = melee?.Collectible != null;
            bestTier = CompanionCompat.WeaponDamageTier(melee);
            bestPower = melee?.Collectible == null ? 0f : CompanionCompat.AttackPower(melee);

            ItemStack bow = FindBowSlot()?.Itemstack;
            ItemStack arrow = bow != null ? FindArrowSlot()?.Itemstack : null;
            bool usableBowSet = bow?.Collectible != null && arrow?.Collectible != null;
            ItemStack stone = usableBowSet ? null : FindStoneSlot()?.Itemstack;
            if (!usableBowSet && stone?.Collectible == null) return;

            // El arco conserva su potencia de conjunto; la piedra cuenta como arma
            // contundente elemental de tier cero y potencia muy baja. Un arco sin flechas
            // nunca se evalúa como conjunto ofensivo incompleto ni desreferencia arrow.
            int rangedTier = usableBowSet ? CompanionCompat.BowDamageTier(bow.Collectible) : 0;
            float rangedPower = usableBowSet
                ? CompanionCompat.ProjectileDamage(bow.Collectible) + CompanionCompat.ProjectileDamage(arrow.Collectible)
                : 1.0f;
            hasOffense = true;
            if (rangedTier > bestTier || (rangedTier == bestTier && rangedPower > bestPower))
            {
                bestTier = rangedTier;
                bestPower = rangedPower;
            }
        }

        bool ShouldRetreatFromHostile(Entity foe, out string reason)
        {
            reason = null;
            if (foe == null || comp == null) return false;
            if (!HasUsableCombatKit())
            {
                reason = "no dispongo de arma cuerpo a cuerpo, arco con flechas compatibles ni piedras";
                return true;
            }
            bool hasProfile = TryReadHostileAttackProfile(foe, out HostileAttackProfile profile);
            bool bear = (foe.Code?.Path ?? "").IndexOf("bear", StringComparison.OrdinalIgnoreCase) >= 0;

            GetBestAvailableCombatOffense(out bool hasOffensiveWeapon,
                out int weaponTier, out float weaponPower);

            float averageArmorTier = comp.GetAverageArmorTier();
            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            float hp = health?.Health ?? 20f;

            if (!hasProfile)
            {
                // Sin perfil no podemos afirmar que el siguiente impacto sea casi letal.
                // El aviso de equipo insuficiente no se dispara solo por una etiqueta de
                // especie o por tiers bajos: el peligro debe estar respaldado por daño.
                return false;
            }

            float expectedDamage = comp.EstimateIncomingCombatDamage(
                profile.Damage, profile.DamageTier, profile.ProjectileDamage);
            bool armorBelowAttackTier = profile.DamageTier > averageArmorTier + 0.05f;
            // No declarar que el equipo es insuficiente por un golpe simplemente
            // doloroso ni por la salud actual baja. La retirada médica tiene su propio
            // umbral; esta evaluación se reserva para impactos casi letales junto con
            // una desventaja real de armadura/arma frente al perfil del enemigo.
            bool nearLethalHit = expectedDamage >= Math.Max(5f, hp * 0.80f);
            bool weaponUnderTiered = !hasOffensiveWeapon || weaponTier < profile.DamageTier;
            bool weaponWeak = !hasOffensiveWeapon
                || weaponPower < Math.Max(4.5f, profile.Damage * 0.65f);
            bool weaponOutmatched = weaponUnderTiered && weaponWeak;

            if (bear && nearLethalHit
                && (averageArmorTier < 2.5f || weaponOutmatched))
            {
                reason = "oso peligroso para el equipo actual";
                return true;
            }
            if (nearLethalHit && (armorBelowAttackTier || weaponOutmatched))
            {
                reason = armorBelowAttackTier
                    ? "impacto casi letal frente a la protección disponible"
                    : "impacto casi letal y arma claramente insuficiente";
                return true;
            }
            return false;
        }

        bool ShouldRetreatFromHostileGroup(Entity foe, int nearbyHostileCount, out string reason)
        {
            reason = null;
            if (foe == null || nearbyHostileCount < 2) return false;
            if (!HasUsableCombatKit())
            {
                reason = "grupo de hostiles presente y no dispongo de equipo de combate utilizable";
                return true;
            }

            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            float currentHealthFraction = health != null && health.MaxHealth > 0f
                ? health.Health / health.MaxHealth : 1f;
            // Dos compañeros listos pueden sostener el combate contra hasta tres rivales.
            // La retirada médica crítica conserva prioridad en TickHealthRetreat.
            if (nearbyHostileCount <= MaxHostilesWithCombatSupport
                && currentHealthFraction > HealthRetreatStart
                && HasNearbyCombatSupportPartner(14f)) return false;

            float healthFraction = health != null && health.MaxHealth > 0f
                ? health.Health / health.MaxHealth : 1f;
            bool lowHealth = healthFraction <= 0.65f;
            bool hasProfile = TryReadHostileAttackProfile(foe, out HostileAttackProfile profile);
            float averageArmorTier = comp?.GetAverageArmorTier() ?? 0f;
            GetBestAvailableCombatOffense(out bool hasOffensiveWeapon,
                out int weaponTier, out float weaponPower);
            bool poorWeapon = !hasOffensiveWeapon || (hasProfile
                && (weaponTier < profile.DamageTier
                    || weaponPower < Math.Max(4.5f, profile.Damage * 0.65f)));
            bool poorArmor = hasProfile && profile.DamageTier > averageArmorTier + 0.05f;

            // La cantidad sola no ordena huir: se combina con salud y capacidad real
            // para resistir y responder. La amenaza individual se evalúa por separado.
            if (nearbyHostileCount >= 2 && (lowHealth || (poorArmor && poorWeapon)))
            {
                reason = "grupo de " + nearbyHostileCount
                    + " hostiles y capacidad de supervivencia reducida";
                return true;
            }

            return false;
        }

        bool IsLocalThreatRetreatRouteSafeFrom(Entity foe)
        {
            if (foe == null || !foe.Alive || entity?.Pos == null
                || !navigating || navTarget == null) return false;

            double currentDistance = entity.Pos.XYZ.DistanceTo(foe.Pos.XYZ);
            if (navTarget.DistanceTo(foe.Pos.XYZ) < currentDistance + 0.75d) return false;

            // No conservar una ruta que abre distancia al final pero atraviesa primero
            // la zona inmediata del atacante. Se tolera solo ruido sub-bloque.
            if (path != null)
            {
                for (int i = Math.Max(0, pathIdx); i < path.Count; i++)
                {
                    if (path[i].Target.DistanceTo(foe.Pos.XYZ) < currentDistance - 0.50d)
                        return false;
                }
            }
            return true;
        }

        bool IsLocalThreatRetreatSearchSafeFrom(LocalThreatRetreatSearchState search, Entity foe)
        {
            if (foe == null || !foe.Alive || entity?.Pos == null || search == null
                || search.Origin == null || entity.Pos.XYZ.DistanceTo(search.Origin) > 1d
                || search.CandidateIndex < 0 || search.CandidateIndex >= search.Candidates.Count)
                return false;

            LocalThreatRetreatCandidate candidate = search.Candidates[search.CandidateIndex];
            return candidate?.Stand != null
                && candidate.Stand.DistanceTo(foe.Pos.XYZ)
                    >= entity.Pos.XYZ.DistanceTo(foe.Pos.XYZ) + 0.75d;
        }

        bool BeginLocalThreatRetreatSearch(Entity foe, out LocalThreatRetreatSearchState search)
        {
            search = null;
            if (foe == null || entity?.Pos == null || !foe.Alive) return false;

            Vec3d position = entity.Pos.XYZ.Clone();
            double awayX = position.X - foe.Pos.X;
            double awayZ = position.Z - foe.Pos.Z;
            double awayLength = Math.Sqrt(awayX * awayX + awayZ * awayZ);
            if (awayLength < 0.1d)
            {
                awayX = 1d;
                awayZ = 0d;
                awayLength = 1d;
            }
            awayX /= awayLength;
            awayZ /= awayLength;

            // Una retirada de emergencia debe buscar apoyo transitable cerca del nivel
            // físico actual. La altura del mapa exterior no es una posición alcanzable
            // garantizada cuando el Guardia está bajo tierra, en cuevas o desniveles.
            PrepNav();
            CombatEnvironmentContext environment = GetCombatEnvironmentContext(position);
            int baseY = (int)Math.Floor(position.Y + 0.05d);
            double currentThreatDistance = position.DistanceTo(foe.Pos.XYZ);
            bool learnedFleeSelection = HasDecisionLearningExperience(
                DecisionLearningDomain.Combat, DecisionLearningAction.Flee);
            var candidates = new List<LocalThreatRetreatCandidate>(24);
            var occupied = new List<Vec3d>(24);
            double[] angles = { 0d, Math.PI / 4d, -Math.PI / 4d,
                Math.PI / 2d, -Math.PI / 2d, 3d * Math.PI / 4d,
                -3d * Math.PI / 4d, Math.PI };
            double[] distances = { 3.5d, 5d };

            foreach (double distance in distances)
            foreach (double angle in angles)
            {
                double cos = Math.Cos(angle), sin = Math.Sin(angle);
                double dirX = awayX * cos - awayZ * sin;
                double dirZ = awayX * sin + awayZ * cos;
                int x = (int)Math.Floor(position.X + dirX * distance);
                int z = (int)Math.Floor(position.Z + dirZ * distance);

                for (int yOffset = -1; yOffset <= 1; yOffset++)
                {
                    if (!TryStand(x, baseY + yOffset, z,
                        out double surface, out BlockPos door, out bool ladder)) continue;
                    if (door != null || ladder || Math.Abs(surface - position.Y) > 1.25d) continue;

                    Vec3d stand = new Vec3d(x + 0.5d, surface, z + 0.5d);
                    double travelDistance = stand.DistanceTo(position);
                    double threatDistance = stand.DistanceTo(foe.Pos.XYZ);
                    if (travelDistance < 1.75d || travelDistance > 6.5d
                        || threatDistance < currentThreatDistance + 1d) continue;

                    bool duplicate = false;
                    foreach (Vec3d prior in occupied)
                    {
                        if (prior.DistanceTo(stand) < 0.75d) { duplicate = true; break; }
                    }
                    if (duplicate) continue;
                    occupied.Add(stand);

                    // BuildFleeLearningFeatures conserva el mismo dominio/acción de
                    // aprendizaje que RunAwayFrom; solo cambia cómo se valida la ruta.
                    double baseScore = travelDistance * 0.65d
                        - (threatDistance - currentThreatDistance) * 2.2d
                        + Math.Abs(surface - position.Y) * 1.5d
                        + GetCombatRetreatExitPenalty(position, stand, environment);
                    // No construir el vector completo ni consultar World Awareness para
                    // cada casilla geométrica. Primero conservamos las mejores 12 por
                    // geometría y solo entonces aplicamos el riesgo aprendido.
                    candidates.Add(new LocalThreatRetreatCandidate
                    {
                        Stand = stand,
                        BaseScore = baseScore,
                        LearnedPenalty = 0d,
                        Score = baseScore,
                        Angle = Math.Atan2(dirZ, dirX)
                    });
                }
            }

            candidates.Sort((a, b) => a.BaseScore.CompareTo(b.BaseScore));
            const int learningShortlistLimit = 8;
            if (candidates.Count > learningShortlistLimit)
                candidates.RemoveRange(learningShortlistLimit, candidates.Count - learningShortlistLimit);

            foreach (LocalThreatRetreatCandidate candidate in candidates)
            {
                candidate.Features = BuildFleeLearningFeatures(foe, candidate.Stand, navigationPrepared: true);
                candidate.LearnedPenalty = learnedFleeSelection && candidate.Features != null
                    ? GetLearnedRiskPenalty(candidate.Features, 1.25d) : 0d;
                candidate.Score = candidate.BaseScore + candidate.LearnedPenalty;
            }
            candidates.Sort((a, b) => a.Score.CompareTo(b.Score));

            var selected = new List<LocalThreatRetreatCandidate>(LocalThreatRetreatMaxCandidates);
            foreach (LocalThreatRetreatCandidate candidate in candidates)
            {
                bool directionAlreadyCovered = false;
                foreach (LocalThreatRetreatCandidate prior in selected)
                {
                    double delta = Math.Abs(candidate.Angle - prior.Angle);
                    delta = Math.Min(delta, Math.PI * 2d - delta);
                    if (delta < Math.PI / 4d) { directionAlreadyCovered = true; break; }
                }
                if (directionAlreadyCovered) continue;
                selected.Add(candidate);
                if (selected.Count >= LocalThreatRetreatMaxCandidates) break;
            }

            if (selected.Count == 0) return false;

            search = new LocalThreatRetreatSearchState
            {
                ThreatEntityId = foe.EntityId,
                ThreatPosition = foe.Pos.XYZ.Clone(),
                StartedAtMs = sapi?.World?.ElapsedMilliseconds ?? 0L,
                Origin = position.Clone(),
                LearnedSelection = learnedFleeSelection
            };
            search.Candidates.AddRange(selected);
            blockedCells.Clear();
            blockedLeapEdges.Clear();
            lastPlanNoStart = false;
            LogCd("local-threat-retreat-search-start-" + foe.EntityId, 2f,
                "inicio retirada incremental con " + selected.Count
                + " destino(s) local(es) transitables; presupuesto="
                + LocalThreatRetreatExpansionsPerTick + " elementos de cola/tick y máximo total compartido="
                + LocalThreatRetreatTotalMaxExpansions + " (máximo por candidato="
                + LocalThreatRetreatCandidateMaxExpansions + ")");
            return true;
        }

        bool IsPreparedLocalRetreatRouteSafeFrom(Entity foe, Vec3d destination, List<PathStep> route)
        {
            if (foe == null || !foe.Alive || entity?.Pos == null || destination == null
                || route == null || route.Count == 0) return false;
            double currentDistance = entity.Pos.XYZ.DistanceTo(foe.Pos.XYZ);
            if (destination.DistanceTo(foe.Pos.XYZ) < currentDistance + 0.75d) return false;
            for (int i = 0; i < route.Count; i++)
            {
                if (route[i].Target.DistanceTo(foe.Pos.XYZ) < currentDistance - 0.50d)
                    return false;
            }
            return true;
        }

        // true = búsqueda pendiente o ruta iniciada; false = no se pudo validar ninguna
        // salida. routeStarted distingue una ruta aceptada de una búsqueda que continúa.
        bool AdvanceLocalThreatRetreatSearch(Entity foe, LocalThreatRetreatSearchState search,
            out bool routeStarted)
        {
            routeStarted = false;
            if (search == null || foe == null || !foe.Alive) return false;

            // Si el foco cambió por daño reciente o el mismo enemigo se desplazó bastante,
            // recontextualizar el destino activo sin perder el presupuesto ya consumido.
            bool threatContextChanged = search.ThreatEntityId != foe.EntityId
                || search.ThreatPosition == null
                || search.ThreatPosition.DistanceTo(foe.Pos.XYZ) > 1.5d;
            if (threatContextChanged)
            {
                search.ThreatEntityId = foe.EntityId;
                search.ThreatPosition = foe.Pos.XYZ.Clone();
                PrepNav();
                if (search.CandidateIndex >= 0 && search.CandidateIndex < search.Candidates.Count)
                {
                    LocalThreatRetreatCandidate current = search.Candidates[search.CandidateIndex];
                    if (current != null)
                    {
                        current.Features = BuildFleeLearningFeatures(foe, current.Stand, navigationPrepared: true);
                        current.LearnedPenalty = search.LearnedSelection
                            ? GetLearnedRiskPenalty(current.Features, 1.25d) : 0d;
                    }
                }
            }

            const int tickBudget = LocalThreatRetreatExpansionsPerTick;
            int remainingTickBudget = tickBudget;
            while (remainingTickBudget > 0
                && search.CandidateIndex < search.Candidates.Count
                && search.TotalExpanded < LocalThreatRetreatTotalMaxExpansions)
            {
                LocalThreatRetreatCandidate candidate = search.Candidates[search.CandidateIndex];
                if (candidate?.Stand == null)
                {
                    search.CandidateIndex++;
                    search.ActivePath = null;
                    continue;
                }

                if (search.ActivePath == null)
                {
                    search.ActivePath = new IncrementalPathSearchState();
                    lastPlanNoStart = false;
                    bool started = BeginIncrementalPathSearch(search.ActivePath,
                        entity.Pos.XYZ, candidate.Stand, 0.8d,
                        goalHeightTolerance: 1.25d, learningPenalty: 0.40d,
                        respectBlockedCells: true);
                    if (!started)
                    {
                        search.ActivePath = null;
                        if (lastPlanNoStart)
                        {
                            LogCd("local-threat-retreat-no-start-" + foe.EntityId, 3f,
                                "no encuentro un nodo transitable bajo el compañero para iniciar la retirada; mantengo la tarea defensiva sin una búsqueda síncrona adicional");
                            return false;
                        }
                        search.CandidateIndex++;
                        continue;
                    }
                }

                int beforeExpanded = search.ActivePath.Expanded;
                List<PathStep> route;
                int previousCandidatesExpanded = Math.Max(0,
                    search.TotalExpanded - search.ActivePath.Expanded);
                int candidateTotalLimit = Math.Min(LocalThreatRetreatCandidateMaxExpansions,
                    LocalThreatRetreatTotalMaxExpansions - previousCandidatesExpanded);
                int boundedTickBudget = Math.Min(remainingTickBudget,
                    LocalThreatRetreatTotalMaxExpansions - search.TotalExpanded);
                bool completed = AdvanceIncrementalPathSearch(search.ActivePath,
                    boundedTickBudget, candidateTotalLimit, out route);
                int used = Math.Max(0, search.ActivePath.Expanded - beforeExpanded);
                int workItems = Math.Max(0, search.ActivePath.LastDequeued);
                search.TotalExpanded += used;
                // Las entradas obsoletas de PriorityQueue también son trabajo real.
                // Descontarlas impide que varios candidatos multipliquen el presupuesto
                // cuando A* actualiza repetidamente el mismo nodo.
                remainingTickBudget -= Math.Max(used, workItems);

                if (!completed) break;

                if (route != null && route.Count > 0
                    && IsPreparedLocalRetreatRouteSafeFrom(foe, candidate.Stand, route))
                {
                    float[] features = candidate.Features ?? BuildFleeLearningFeatures(
                        foe, candidate.Stand, navigationPrepared: true);
                    Vec3d stand = candidate.Stand.Clone();
                    search.ActivePath = null;
                    GoToWithPreparedPath(stand, FleeSpeed, 0.75f, route);
                    if (!navigating)
                    {
                        RecordDecisionOutcome(features, DecisionLearningOutcome.ExecutionFailure);
                        return false;
                    }
                    SetCombatRetreatLearningPending(features);
                    LogCd("local-threat-retreat-route-ready-" + foe.EntityId, 2f,
                        "retirada local confirmada con A* incremental; destino=" + stand
                        + "; pasos=" + route.Count + "; expansiones=" + search.TotalExpanded
                        + "; presupuesto por tick=" + tickBudget);
                    routeStarted = true;
                    return true;
                }

                search.CandidateIndex++;
                search.ActivePath = null;
            }

            if (search.CandidateIndex >= search.Candidates.Count
                || search.TotalExpanded >= LocalThreatRetreatTotalMaxExpansions)
            {
                if (search.Candidates.Count > 0 && search.Candidates[0]?.Features != null)
                    RecordDecisionOutcome(search.Candidates[0].Features,
                        DecisionLearningOutcome.PathUnavailable);
                LogCd("local-threat-retreat-search-exhausted-" + foe.EntityId, 4f,
                    "no confirmé una retirada local después de " + search.TotalExpanded
                    + " expansiones distribuidas entre " + search.CandidateIndex
                    + " candidato(s); no ejecuto otra búsqueda A* síncrona en este ciclo");
                return false;
            }

            LogCd("local-threat-retreat-search-pending-" + foe.EntityId, 2f,
                "continúo la retirada táctica A* en el siguiente tick; candidato="
                + (search.CandidateIndex + 1) + "/" + search.Candidates.Count
                + "; expansiones acumuladas=" + search.TotalExpanded + "/"
                + LocalThreatRetreatTotalMaxExpansions
                + "; límite de este tick=" + tickBudget
                + "; máximo por candidato=" + LocalThreatRetreatCandidateMaxExpansions);
            return true;
        }

        void StopNavForHealthThreatReplan()
        {
            plannedWaterDestinationActive = false;
            plannedWaterTraversalGraceUntilMs = 0L;
            waterWaypointValidationAtMs = 0L;
            // Variante deliberadamente acotada de StopNav: sustituye solo la ruta, pero
            // conserva retreating, healthRetreatFor y el propietario HealthRetreat.
            if (ShouldPreserveGuardCombatClimbTransition()) return;
            ClearCombatRetreatLearningPending();
            if (navigating) tai?.PathTraverser?.Stop();
            navigating = false;
            directMode = false;
            stuck = false;
            failRequested = false;
            navTarget = null;
            ClearPathState();
            StopWalkAnim();
        }

        bool TickGuardHealthThreatRetreat(Entity foe)
        {
            if (foe == null || !foe.Alive || entity?.Pos == null) return false;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            double distance = entity.Pos.XYZ.DistanceTo(foe.Pos.XYZ);

            // Mantener el mismo umbral que RunAwayFrom: una ruta existente no se altera
            // por un atacante a siete bloques o más, salvo que ya sea insegura.
            if (navigating && distance >= 7d) return true;
            if (navigating && ShouldPreserveGuardCombatClimbTransition()) return true;
            if (IsLocalThreatRetreatRouteSafeFrom(foe)) return true;

            bool preserveSearch = IsLocalThreatRetreatSearchSafeFrom(healthThreatRetreatSearch, foe);
            if (!preserveSearch)
            {
                healthThreatRetreatSearch = null;
                if (navigating) StopNavForHealthThreatReplan();
            }

            if (healthThreatRetreatSearch == null)
            {
                bool anyThreatCooling = healthThreatRetreatUnavailableEntityId == 0L
                    && now < healthThreatRetreatRetryUntilMs;
                bool sameThreatStillCooling = healthThreatRetreatUnavailableEntityId == foe.EntityId
                    && now < healthThreatRetreatRetryUntilMs
                    && healthThreatRetreatUnavailablePosition != null
                    && healthThreatRetreatUnavailablePosition.DistanceTo(foe.Pos.XYZ) <= 2d;
                if (anyThreatCooling || sameThreatStillCooling) return true;

                healthThreatRetreatUnavailableEntityId = 0L;
                healthThreatRetreatRetryUntilMs = 0L;
                healthThreatRetreatUnavailablePosition = null;
                if (!BeginLocalThreatRetreatSearch(foe, out healthThreatRetreatSearch))
                {
                    healthThreatRetreatUnavailableEntityId = foe.EntityId;
                    healthThreatRetreatUnavailablePosition = foe.Pos.XYZ.Clone();
                    healthThreatRetreatRetryUntilMs = now + 1000L;
                    LogCd("health-local-retreat-no-stand-" + foe.EntityId, 3f,
                        "no encontré un punto transitable de retirada en el nivel actual; reintentaré sin bloquear el tick");
                    return true;
                }
            }

            bool routeStarted;
            if (!AdvanceLocalThreatRetreatSearch(foe, healthThreatRetreatSearch, out routeStarted))
            {
                healthThreatRetreatSearch = null;
                healthThreatRetreatUnavailableEntityId = foe.EntityId;
                healthThreatRetreatUnavailablePosition = foe.Pos.XYZ.Clone();
                healthThreatRetreatRetryUntilMs = now + 1000L;
                return true;
            }
            if (routeStarted)
            {
                healthThreatRetreatSearch = null;
                healthThreatRetreatUnavailableEntityId = 0L;
                healthThreatRetreatRetryUntilMs = 0L;
                healthThreatRetreatUnavailablePosition = null;
            }
            return true;
        }

        void FailGuardThreatRetreatToCloseDefense(Entity foe)
        {
            long failedThreatId = foe?.EntityId ?? guardThreatEntityId;
            guardThreatRetreatSearch = null;
            guardThreatRetreatUnavailableEntityId = failedThreatId;
            guardThreatRetreatUnavailableUntilMs =
                (sapi?.World?.ElapsedMilliseconds ?? 0L) + 6000L;
            guardThreatRetreating = false;
            guardThreatEntityId = 0L;
            fighting = true;
            LogCd("guard-retreat-local-route-unavailable-" + failedThreatId, 6f,
                "no hay una retirada local segura con ruta confirmada; mantengo defensa cercana y reintentaré después del margen de recuperación");
        }

        void BeginGuardThreatRetreat(Entity foe, string reason)
        {
            if (foe == null || !foe.Alive) return;

            bool newRetreat = !guardThreatRetreating;
            bool preserveClimb = navigating && ShouldPreserveGuardCombatClimbTransition();
            bool preserveRoute = preserveClimb || IsLocalThreatRetreatRouteSafeFrom(foe);
            bool preserveSearch = IsLocalThreatRetreatSearchSafeFrom(guardThreatRetreatSearch, foe);

            if (newRetreat)
            {
                // Cancelar combate y trabajo solo una vez. ResetJob detiene la ruta;
                // repetirlo cada tick impediría que el NPC avanzara al huir.
                CancelBowDraw();
                CancelStoneCharge();
                bowFiringStand = null;
                bowFiringTargetEntityId = 0;
                bool preservedSkin = SuspendSkinForPriorityInterruption("retirada táctica del Guardia");
                if (!preservedSkin && damageResponseCombatActive)
                {
                    // La retirada por daño hostil conserva también los demás módulos
                    // suspendidos; para el resto de retiradas se mantiene el reinicio
                    // heredado de sus estados temporales.
                    SetHeld(null);
                    StopNav();
                    Log("suspendo temporalmente el módulo de trabajo durante la retirada defensiva; conservaré su objetivo y progreso");
                }
                else if (!preservedSkin)
                {
                    ResetJob();
                }
                SetHeld(null);
                LogCd("guard-threat-help", 180f,
                    "amenaza demasiado peligrosa (" + reason + "); Guardia se retira y pide ayuda");
            }
            else if (!preserveClimb && !preserveRoute && !preserveSearch)
            {
                // Si cambió el atacante, abandonar solo la ruta/búsqueda táctica, no
                // reiniciar otra vez los módulos de trabajo que ya están suspendidos.
                if (navigating) StopNav();
                guardThreatRetreatSearch = null;
            }

            // ResetJob/SuspendSkin/StopNav limpian flags de navegación al detener la ruta.
            // Reafirmar la propiedad táctica después de esa limpieza es imprescindible:
            // de otro modo cada tick parecía una retirada nueva y reiniciaba la búsqueda.
            guardThreatRetreating = true;
            guardThreatEntityId = foe.EntityId;
            fighting = false;

            // La condición se sigue evaluando cada tick para mantener la retirada,
            // pero SendThreatHelpRequest solo entrega un aviso cada 180 s reales por
            // acompañante; perder/reencontrar el objetivo no reinicia ese reloj.
            bool groupThreat = (reason ?? "").StartsWith("grupo de ", StringComparison.OrdinalIgnoreCase);
            bool equipmentThreat = (reason ?? "").StartsWith("impacto casi letal", StringComparison.OrdinalIgnoreCase)
                || (reason ?? "").StartsWith("oso peligroso", StringComparison.OrdinalIgnoreCase);
            SendThreatHelpRequest(false, foe, groupThreat, equipmentThreat);

            if (preserveClimb || preserveRoute)
            {
                LogCd("guard-retreat-route-preserved-" + foe.EntityId, 3f,
                    preserveClimb
                        ? "conservo la transición de escalera actual hasta salir a una plataforma segura"
                        : "conservo la ruta de retirada porque todavía abre distancia del atacante actual");
                return;
            }

            if (!preserveSearch) guardThreatRetreatSearch = null;
            if (guardThreatRetreatSearch == null
                && !BeginLocalThreatRetreatSearch(foe, out guardThreatRetreatSearch))
            {
                FailGuardThreatRetreatToCloseDefense(foe);
                return;
            }

            bool routeStarted;
            if (!AdvanceLocalThreatRetreatSearch(foe, guardThreatRetreatSearch, out routeStarted))
            {
                guardThreatRetreatSearch = null;
                FailGuardThreatRetreatToCloseDefense(foe);
                return;
            }
            if (routeStarted) guardThreatRetreatSearch = null;
        }

        void SendThreatHelpRequest(bool escort, Entity foe, bool groupThreat = false,
            bool equipmentThreat = false)
        {
            if (helpRequestCooldown > 0f || sapi == null) return;
            IServerPlayer owner = sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer;
            if (owner == null) return;

            string key;
            object[] args;
            if (escort)
            {
                int variant = rand.Next(7);
                if (variant == lastEscortHelpVariant)
                    variant = (variant + 1 + rand.Next(6)) % 7;
                lastEscortHelpVariant = variant;
                key = "msg-escort-need-help-" + (variant + 1);
                args = new object[] { MyName() };
            }
            else if (groupThreat)
            {
                key = "msg-guard-group-need-help";
                args = new object[] { MyName() };
            }
            else if (equipmentThreat)
            {
                // Solo una amenaza individual con daño esperado casi letal y
                // desventaja real de protección/arma usa el aviso de equipo.
                key = "msg-guard-need-help";
                args = new object[] { MyName(), foe?.Code?.Path ?? "enemigo" };
            }
            else
            {
                // La falta de arma utilizable no se presenta como un enemigo que
                // supere el equipo: conserva su aviso específico de rearmado.
                key = "msg-no-weapon";
                args = new object[] { MyName() };
            }

            string message = Lang.GetL(owner.LanguageCode, "companionsmod:" + key, args);
            owner.SendMessage(GlobalConstants.GeneralChatGroup, message, EnumChatType.Notification);
            // Aviso de ayuda como máximo una vez cada tres minutos reales por compañero,
            // incluso si el selector alterna entre objetivos o pierde/reencuentra al mismo.
            helpRequestCooldown = 180f;
        }

        // El objetivo se reserva desde TraceCombatTargetAcquired, antes de que el
        // coordinador marque fighting=true. Esto evita que dos compañeros lo elijan
        // simultáneamente durante el mismo ciclo de decisión.
        internal long ActiveCombatTargetEntityId => guardThreatRetreating
            ? guardThreatEntityId : combatDiagnosticTargetEntityId;

        internal bool CanProvideCombatSupport
        {
            get
            {
                if (comp?.IsHired != true || !entity.Alive || comp.Order == CompanionOrder.Pause
                    || sleeping || fleeing || retreating) return false;
                if (!IsGuardWorkProfile() && !IsWorkCloseDefenseProfile()) return false;
                // Una retirada táctica del Guardia no lo convierte en un NPC ausente:
                // sigue armado y puede volver a la defensa cuando su compañero sostiene
                // el frente. La retirada médica y la huida real sí lo excluyen.
                EntityBehaviorMortallyWoundable woundable = entity.GetBehavior<EntityBehaviorMortallyWoundable>();
                if (woundable != null && woundable.HealthState != EnumEntityHealthState.Normal) return false;
                EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
                if (health != null && health.MaxHealth > 0f
                    && health.Health / health.MaxHealth <= HealthRetreatStart) return false;
                return FindWeaponSlot()?.Itemstack != null || HasCombatRangedAttackReady();
            }
        }

        bool HasNearbyCombatSupportPartner(float radius)
        {
            if ((!IsGuardWorkProfile() && !IsWorkCloseDefenseProfile())
                || comp?.IsHired != true || radius <= 0f) return false;
            CompanionsModSystem system = sapi?.ModLoader?.GetModSystem<CompanionsModSystem>();
            if (system == null) return false;
            double radiusSq = radius * radius;
            foreach (long allyId in system.GetHiredCompanionIds(comp.OwnerUid))
            {
                if (allyId == entity.EntityId) continue;
                Entity ally = sapi.World.GetEntityById(allyId);
                if (ally == null || !ally.Alive || ally.Pos.Dimension != entity.Pos.Dimension
                    || entity.Pos.XYZ.SquareDistanceTo(ally.Pos.XYZ) > radiusSq) continue;
                EntityBehaviorCompanion allyBehavior = ally.GetBehavior<EntityBehaviorCompanion>();
                if (allyBehavior?.IsHired == true && allyBehavior.OwnerUid == comp.OwnerUid
                    && allyBehavior.CanProvideCombatSupport) return true;
            }
            return false;
        }

        internal bool NeedsSupportAgainst(Entity target)
        {
            if (target == null) return false;
            if (guardThreatRetreating && guardThreatEntityId == target.EntityId) return true;
            if ((retreating || fleeing) && combatDiagnosticTargetEntityId == target.EntityId) return true;
            if (!fighting || combatDiagnosticTargetEntityId != target.EntityId) return false;
            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            float fraction = health != null && health.MaxHealth > 0f
                ? health.Health / health.MaxHealth : 1f;
            if (fraction <= 0.55f && fraction > HealthRetreatStart) return true;
            return ShouldRetreatFromHostile(target, out _) && !HasNearbyCombatSupportPartner(14f);
        }

        void RejectCombatMeleeStand(Entity target, Vec3d rejectedStand, BlockPos guardCenter,
            Vec3d localCenter, double localRadius)
        {
            if (target == null || rejectedStand == null) return;

            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            bool hasPrevious = combatPathCache.TryGetValue(target.EntityId, out CombatPathCacheEntry previous);
            bool sameContext = hasPrevious
                && CombatPathContextMatches(previous, guardCenter, localCenter, localRadius);
            bool preserveRejectedStands = hasPrevious
                && HasReusableRejectedCombatMeleeStands(previous, target, guardCenter,
                    localCenter, localRadius, nowMs);
            var rejected = preserveRejectedStands
                ? new List<Vec3d>(previous.RejectedMeleeStands) : new List<Vec3d>();

            bool alreadyRejected = false;
            foreach (Vec3d existing in rejected)
            {
                if (existing == null) continue;
                double dx = existing.X - rejectedStand.X;
                double dz = existing.Z - rejectedStand.Z;
                if (dx * dx + dz * dz <= 0.20d && Math.Abs(existing.Y - rejectedStand.Y) <= 0.45d)
                {
                    alreadyRejected = true;
                    break;
                }
            }
            if (!alreadyRejected) rejected.Add(rejectedStand.Clone());
            // La búsqueda de stands ya está acotada; guardar solo los últimos doce puntos
            // rechazados evita crecimiento y permite probar otros flancos del perímetro.
            while (rejected.Count > 12) rejected.RemoveAt(0);

            combatPathCache[target.EntityId] = new CombatPathCacheEntry
            {
                Safe = false,
                AStarSearchComplete = false,
                TargetPosition = target.Pos.XYZ.Clone(),
                SearchOrigin = entity?.Pos?.XYZ?.Clone(),
                RadiusConstrained = guardCenter != null,
                RadiusCenterX = guardCenter?.X ?? 0,
                RadiusCenterY = guardCenter?.Y ?? 0,
                RadiusCenterZ = guardCenter?.Z ?? 0,
                GuardRadius = guardCenter != null ? comp.GuardianRadius : 0f,
                LocalRadiusConstrained = localCenter != null && localRadius > 0d,
                LocalCenterX = localCenter?.X ?? 0d,
                LocalCenterY = localCenter?.Y ?? 0d,
                LocalCenterZ = localCenter?.Z ?? 0d,
                LocalRadius = localRadius,
                FailureCount = sameContext ? previous.FailureCount : 0,
                RetryAtMs = nowMs,
                RejectedMeleeStands = rejected,
                RejectedMeleeStandsUntilMs = nowMs + 30000L
            };
        }

        Entity FindNearestCombatTarget(Vec3d center, float horRange, float vertRange, float maxDistance3D,
            BlockPos guardCenter, out Vec3d approachStand, out List<PathStep> approachPath,
            Vec3d localCenter = null, double localRadius = 0d,
            bool movingGuardDetectionRadius = false, Entity forcedPreferredTarget = null)
        {
            // Separar el centro del radar de la restricción espacial de A*. Para el
            // Guardia normal la detección es móvil desde entity.Pos y no se intersecta
            // con el WorkAnchor; el A* sigue usando guardCenter para stands y rutas.
            BlockPos candidateDetectionGuardCenter = movingGuardDetectionRadius ? null : guardCenter;
            approachStand = null;
            approachPath = null;
            long nowMs = sapi.World.ElapsedMilliseconds;
            Entity[] nearby = sapi.World.GetEntitiesAround(center, horRange, vertRange, e => IsHostile(e));
            if (movingGuardDetectionRadius)
            {
                int insideMobileSphere = 0;
                if (nearby != null)
                {
                    double mobileRadiusSq = maxDistance3D > 0f
                        ? maxDistance3D * maxDistance3D : double.MaxValue;
                    foreach (Entity detected in nearby)
                    {
                        if (detected == null || !detected.Alive
                            || detected.Pos.Dimension != entity.Pos.Dimension) continue;
                        double dx = detected.Pos.X - entity.Pos.X;
                        double dy = detected.Pos.Y - entity.Pos.Y;
                        double dz = detected.Pos.Z - entity.Pos.Z;
                        if (dx * dx + dy * dy + dz * dz <= mobileRadiusSq)
                            insideMobileSphere++;
                    }
                }
                LogCd("guard-mobile-target-scan", 10f,
                    "escaneo móvil Guardia; centro=NPC actual; radio horizontal="
                    + horRange.ToString("0.0") + "; vertical=" + vertRange.ToString("0.0")
                    + "; esfera 3D=" + maxDistance3D.ToString("0.0")
                    + "; hostiles devueltos=" + (nearby?.Length ?? 0)
                    + "; dentro de la esfera=" + insideMobileSphere
                    + "; radio individual configurado=" + (comp?.GuardianRadius ?? 0f).ToString("0.0"));
            }

            // El foco que fue interrumpido por un atacante real no se pierde. Se vuelve
            // a incluir dentro de una ventana acotada aunque haya salido del radio corto
            // usado para la búsqueda ordinaria; A* seguirá validando su acceso antes de
            // permitir que el NPC reanude el ataque.
            Entity deferredTarget = TryGetDeferredCombatTarget(center,
                Math.Max(horRange, 24f), Math.Max(vertRange, 12f), 0f, candidateDetectionGuardCenter, nowMs,
                localCenter, localRadius);

            double targetLockGrace = (IsGuardWorkProfile() || IsEscortCombatProfile()) && fighting
                && combatDiagnosticTargetEntityId != 0L ? CombatTargetLockGrace : 0d;
            nearby = IncludeTacticalLockedCombatTarget(nearby, center, horRange, vertRange,
                maxDistance3D, candidateDetectionGuardCenter, targetLockGrace);

            if ((nearby == null || nearby.Length == 0) && deferredTarget != null)
                nearby = new Entity[] { deferredTarget };
            if (nearby == null || nearby.Length == 0) return null;

            long lockedTargetId = fighting ? combatDiagnosticTargetEntityId : 0L;
            Entity allySupportTarget = null;
            if (lockedTargetId == 0L && comp?.IsHired == true && nearby.Length > 0)
            {
                CompanionsModSystem coordination = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
                if (coordination != null)
                {
                    var unclaimed = new List<Entity>(nearby.Length + 1);
                    Entity sharedSuperiorTarget = null;
                    Entity sharedDefenseTarget = null;
                    foreach (Entity candidate in nearby)
                    {
                        if (candidate == null) continue;
                        bool assignedToAlly = coordination.IsCombatTargetAssignedToAlly(
                            comp.OwnerUid, entity.EntityId, candidate);
                        bool supportRequested = coordination.IsCombatTargetNeedingAllySupport(
                            comp.OwnerUid, entity.EntityId, candidate);
                        if (assignedToAlly)
                        {
                            if (sharedSuperiorTarget == null
                                && ShouldRetreatFromHostile(candidate, out _))
                                sharedSuperiorTarget = candidate;
                            if (sharedDefenseTarget == null && IsWorkCloseDefenseProfile())
                                sharedDefenseTarget = candidate;
                            continue;
                        }
                        unclaimed.Add(candidate);
                        if (supportRequested && allySupportTarget == null)
                        {
                            allySupportTarget = candidate;
                            LogCd("combat-ally-support-" + candidate.EntityId, 5f,
                                "priorizo apoyo al compañero que ya tiene este objetivo porque el hostil le causó daño real o solicitó apoyo; máximo dos compañeros por enemigo");
                        }
                    }
                    if (unclaimed.Count == 0 && sharedSuperiorTarget != null
                        && coordination.HasCombatTargetSupportCapacity(
                            comp.OwnerUid, entity.EntityId, sharedSuperiorTarget))
                        unclaimed.Add(sharedSuperiorTarget);
                    else if (unclaimed.Count == 0 && sharedDefenseTarget != null
                        && coordination.HasCombatTargetSupportCapacity(
                            comp.OwnerUid, entity.EntityId, sharedDefenseTarget))
                        unclaimed.Add(sharedDefenseTarget);

                    // El foco pospuesto pertenecía a este mismo compañero. No romper el
                    // reparto de objetivos si otro aliado ya lo está atendiendo, salvo que
                    // ese aliado necesite apoyo contra un enemigo superior.
                    if (deferredTarget != null
                        && !coordination.IsCombatTargetAssignedToAlly(
                            comp.OwnerUid, entity.EntityId, deferredTarget))
                        unclaimed.Add(deferredTarget);
                    else if (deferredTarget != null && NeedsSupportAgainst(deferredTarget)
                        && coordination.HasCombatTargetSupportCapacity(
                            comp.OwnerUid, entity.EntityId, deferredTarget))
                        unclaimed.Add(deferredTarget);
                    nearby = unclaimed.ToArray();
                }
            }

            // Si el objetivo pospuesto no ha sido reclamado por otro compañero, añadirlo
            // incluso cuando la consulta local no lo devolvió. Evitar duplicar EntityIds.
            if (deferredTarget != null && nearby != null
                && Array.FindIndex(nearby, e => e?.EntityId == deferredTarget.EntityId) < 0)
            {
                bool assignedToAlly = comp?.IsHired == true
                    && sapi.ModLoader.GetModSystem<CompanionsModSystem>()?.IsCombatTargetAssignedToAlly(
                        comp.OwnerUid, entity.EntityId, deferredTarget) == true;
                CompanionsModSystem coordination = comp?.IsHired == true
                    ? sapi.ModLoader.GetModSystem<CompanionsModSystem>() : null;
                bool canSupport = coordination != null
                    && coordination.HasCombatTargetSupportCapacity(
                        comp.OwnerUid, entity.EntityId, deferredTarget);
                if (!assignedToAlly || (NeedsSupportAgainst(deferredTarget) && canSupport))
                {
                    var expanded = new List<Entity>(nearby.Length + 1);
                    expanded.AddRange(nearby);
                    expanded.Add(deferredTarget);
                    nearby = expanded.ToArray();
                }
            }
            if (forcedPreferredTarget != null && forcedPreferredTarget.Alive
                && IsHostile(forcedPreferredTarget)
                && (nearby == null || Array.FindIndex(nearby,
                    e => e?.EntityId == forcedPreferredTarget.EntityId) < 0))
            {
                var forcedCandidates = nearby == null
                    ? new List<Entity>(1) : new List<Entity>(nearby);
                forcedCandidates.Add(forcedPreferredTarget);
                nearby = forcedCandidates.ToArray();
            }
            if (nearby == null || nearby.Length == 0) return null;

            // El bloqueo de cambios solo se aplica si el foco pospuesto sigue siendo
            // candidato válido tras los límites del perfil y el reparto entre aliados.
            Entity deferredSwitchLock = deferredTarget != null
                && Array.FindIndex(nearby, e => e?.EntityId == deferredTarget.EntityId) >= 0
                ? deferredTarget : null;

            float lockedTargetMaxDistance = maxDistance3D > 0f
                ? maxDistance3D + (float)targetLockGrace : maxDistance3D;
            bool urgentAlternative = lockedTargetId != 0L && deferredSwitchLock == null
                && HasUrgentCombatAlternative(nearby, center, lockedTargetId, lockedTargetMaxDistance,
                    candidateDetectionGuardCenter);
            Entity urgentRecentAttacker = FindNearestRecentCombatAttacker(
                nearby, center, candidateDetectionGuardCenter, lockedTargetId, deferredSwitchLock);

            // La red de prioridad de objetivos solo interviene al iniciar un combate nuevo,
            // sin atacante inmediato ni foco pospuesto. Primero identifica al rival más
            // cercano y después puntúa cada alternativa respecto a ese mismo competidor;
            // así las características de entrenamiento y predicción tienen el mismo significado.
            long nearestTargetId = 0L;
            long neuralPreferredTargetId = 0L;
            Dictionary<long, double> learnedTargetScores = null;
            Entity nearestCandidate = null;
            Entity secondNearestCandidate = null;
            double nearestDistance = double.MaxValue;
            double secondNearestDistance = double.MaxValue;
            if (forcedPreferredTarget == null && lockedTargetId == 0L
                && urgentRecentAttacker == null && deferredTarget == null
                && HasDecisionLearningExperience(DecisionLearningDomain.Combat,
                    DecisionLearningAction.CombatTargetPriority))
            {
                foreach (Entity candidate in nearby)
                {
                    if (candidate == null || !IsHostile(candidate)) continue;
                    if (candidateDetectionGuardCenter != null
                        && !InsideGuardRadius(candidate.Pos.XYZ, candidateDetectionGuardCenter)) continue;
                    double distance = center.DistanceTo(candidate.Pos.XYZ);
                    if (distance < nearestDistance)
                    {
                        secondNearestDistance = nearestDistance;
                        secondNearestCandidate = nearestCandidate;
                        nearestDistance = distance;
                        nearestCandidate = candidate;
                    }
                    else if (distance < secondNearestDistance)
                    {
                        secondNearestDistance = distance;
                        secondNearestCandidate = candidate;
                    }
                }
                nearestTargetId = nearestCandidate?.EntityId ?? 0L;
                if (nearestCandidate != null)
                {
                    learnedTargetScores = new Dictionary<long, double>();
                    double bestLearnedScore = double.MaxValue;
                    foreach (Entity candidate in nearby)
                    {
                        if (candidate == null || !IsHostile(candidate)) continue;
                        if (candidateDetectionGuardCenter != null
                            && !InsideGuardRadius(candidate.Pos.XYZ, candidateDetectionGuardCenter)) continue;
                        double distance = center.DistanceTo(candidate.Pos.XYZ);
                        Entity competitor = candidate.EntityId == nearestCandidate.EntityId
                            ? secondNearestCandidate : nearestCandidate;
                        // La prioridad aprendida es un desempate, no un sustituto de la
                        // distancia ni de las reglas de atacante reciente/foco bloqueado.
                        double score = distance + GetCombatTargetPriorityPenalty(candidate, competitor);
                        learnedTargetScores[candidate.EntityId] = score;
                        if (score < bestLearnedScore)
                        {
                            bestLearnedScore = score;
                            neuralPreferredTargetId = candidate.EntityId;
                        }
                    }
                    if (neuralPreferredTargetId == nearestTargetId
                        || !learnedTargetScores.TryGetValue(nearestTargetId, out double nearestScore)
                        || !learnedTargetScores.TryGetValue(neuralPreferredTargetId, out double learnedScore)
                        || nearestScore - learnedScore < 0.35d)
                    {
                        neuralPreferredTargetId = 0L;
                        learnedTargetScores = null;
                    }
                }
            }

            Entity currentLockForSort = lockedTargetId != 0L
                ? sapi.World.GetEntityById(lockedTargetId) : null;
            bool currentLockStillValid = currentLockForSort != null
                && currentLockForSort.Alive && IsHostile(currentLockForSort);
            Array.Sort(nearby, (a, b) =>
            {
                if (forcedPreferredTarget != null)
                {
                    bool aForced = a?.EntityId == forcedPreferredTarget.EntityId;
                    bool bForced = b?.EntityId == forcedPreferredTarget.EntityId;
                    if (aForced != bForced) return aForced ? -1 : 1;
                }
                if (urgentRecentAttacker != null)
                {
                    bool aRecent = a?.EntityId == urgentRecentAttacker.EntityId;
                    bool bRecent = b?.EntityId == urgentRecentAttacker.EntityId;
                    if (aRecent != bRecent) return aRecent ? -1 : 1;
                }
                else if (allySupportTarget != null)
                {
                    bool aSupport = a?.EntityId == allySupportTarget.EntityId;
                    bool bSupport = b?.EntityId == allySupportTarget.EntityId;
                    if (aSupport != bSupport) return aSupport ? -1 : 1;
                }
                else
                {
                    if (deferredTarget != null && !currentLockStillValid)
                    {
                        bool aDeferred = a?.EntityId == deferredTarget.EntityId;
                        bool bDeferred = b?.EntityId == deferredTarget.EntityId;
                        if (aDeferred != bDeferred) return aDeferred ? -1 : 1;
                    }
                    else if (urgentAlternative)
                    {
                        bool aRetaliatory = a != null && comp?.IsRetaliatoryHostile(a) == true;
                        bool bRetaliatory = b != null && comp?.IsRetaliatoryHostile(b) == true;
                        if (aRetaliatory != bRetaliatory) return aRetaliatory ? -1 : 1;
                    }
                    else if (lockedTargetId != 0L)
                    {
                        bool aLocked = a?.EntityId == lockedTargetId;
                        bool bLocked = b?.EntityId == lockedTargetId;
                        if (aLocked != bLocked) return aLocked ? -1 : 1;
                    }
                    else if (deferredTarget != null)
                    {
                        bool aDeferred = a?.EntityId == deferredTarget.EntityId;
                        bool bDeferred = b?.EntityId == deferredTarget.EntityId;
                        if (aDeferred != bDeferred) return aDeferred ? -1 : 1;
                    }
                    else if (learnedTargetScores != null
                        && learnedTargetScores.TryGetValue(a?.EntityId ?? 0L, out double scoreA)
                        && learnedTargetScores.TryGetValue(b?.EntityId ?? 0L, out double scoreB))
                    {
                        int learnedCompare = scoreA.CompareTo(scoreB);
                        if (learnedCompare != 0) return learnedCompare;
                    }
                }
                double da = center.SquareDistanceTo(a.Pos.X, a.Pos.Y, a.Pos.Z);
                double db = center.SquareDistanceTo(b.Pos.X, b.Pos.Y, b.Pos.Z);
                return da.CompareTo(db);
            });

            int testedCombatPaths = 0;
            bool quickRangedChecked = false;
            bool quickRangedReady = false;
            bool quickRangedUsesStone = false;

            // La caché es temporal para ambos resultados. Entidades muertas y entradas
            // inactivas se retiran; nunca se conserva un descarte permanente por EntityId.
            if (combatPathCache.Count > 0)
            {
                var stale = new List<long>();
                foreach (var entry in combatPathCache)
                {
                    Entity cachedHostile = sapi.World.GetEntityById(entry.Key);
                    if (cachedHostile == null || !cachedHostile.Alive
                        || entry.Value.RetryAtMs < nowMs - 30000)
                        stale.Add(entry.Key);
                }
                foreach (long id in stale) combatPathCache.Remove(id);
            }

            while (combatPathCache.Count > 128)
            {
                long oldestId = 0;
                long oldestTime = long.MaxValue;
                foreach (var entry in combatPathCache)
                {
                    if (entry.Value.RetryAtMs < oldestTime)
                    {
                        oldestTime = entry.Value.RetryAtMs;
                        oldestId = entry.Key;
                    }
                }
                if (oldestId == 0) break;
                combatPathCache.Remove(oldestId);
            }

            foreach (Entity candidate in nearby)
            {
                if (!IsHostile(candidate)) continue;
                double dx = entity.Pos.X - candidate.Pos.X;
                double dy = entity.Pos.Y - candidate.Pos.Y;
                double dz = entity.Pos.Z - candidate.Pos.Z;
                double distSq = dx * dx + dy * dy + dz * dz;
                bool isTacticalLockedTarget = lockedTargetId != 0L
                    && candidate.EntityId == lockedTargetId;
                bool isDeferredTarget = deferredTarget != null
                    && candidate.EntityId == deferredTarget.EntityId;
                double candidateMaxDistance = maxDistance3D > 0f
                    ? Math.Max(maxDistance3D + (isTacticalLockedTarget ? targetLockGrace : 0d),
                        isDeferredTarget ? 24d : 0d)
                    : 0d;
                if (candidateMaxDistance > 0d
                    && distSq > candidateMaxDistance * candidateMaxDistance) continue;
                if (candidateDetectionGuardCenter != null
                    && !InsideGuardRadius(candidate.Pos.XYZ, candidateDetectionGuardCenter)) continue;

                bool flyingCandidate = IsFlyingCombatTarget(candidate);
                double candidateBodyDistance = CombatMeleeBodyDistance(candidate, Math.Sqrt(distSq));
                bool recentAttackerProbePending = comp?.HasPendingRecentCombatAttackerPathProbe(candidate) == true;

                bool hasCached = combatPathCache.TryGetValue(candidate.EntityId, out CombatPathCacheEntry cached);

                // Un stand melee validado con A* también es un acceso positivo. Mientras
                // el NPC recorre la ruta, no exigir LOS desde su posición intermedia ni
                // completar Combat por un cambio transitorio del raycast; al llegar al
                // stand la selección vuelve a exigir línea física antes de atacar.
                bool activeMeleeApproachUsable = hasCached && cached.Safe
                    && !flyingCandidate && cached.Stand != null
                    && CombatPathContextMatches(cached, guardCenter, localCenter, localRadius)
                    && cached.TargetPosition != null
                    && candidate.Pos.XYZ.DistanceTo(cached.TargetPosition) <= 1.5d
                    && (guardCenter == null || InsideGuardRadius(cached.Stand, guardCenter))
                    && (localCenter == null || localRadius <= 0d
                        || cached.Stand.DistanceTo(localCenter) <= localRadius)
                    && CombatMeleeBodyDistanceFrom(cached.Stand, candidate,
                        cached.Stand.DistanceTo(candidate.Pos.XYZ)) <= 2.4d
                    && entity.Pos.XYZ.DistanceTo(cached.Stand) > 0.15d;
                if (activeMeleeApproachUsable)
                {
                    approachStand = cached.Stand.Clone();
                    if (cached.RouteOrigin != null
                        && entity.Pos.XYZ.DistanceTo(cached.RouteOrigin) <= 1.5d)
                        approachPath = cached.Route;
                    LogCd("combat-melee-active-approach-keep-" + candidate.EntityId, 5f,
                        "conservo el objetivo y el stand melee ya validados por A* mientras completo la aproximación; revalidaré la línea al llegar");
                    NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                    return candidate;
                }

                // Una posición de tiro que ya fue validada por A* es un acceso positivo.
                // Debe sobrevivir a un resultado negativo/melee previo del mismo EntityId;
                // de lo contrario el siguiente tick puede liberar Combat justo después de
                // que TryFight empezó a recorrer la ruta confirmada.
                bool activeBowApproachUsable = HasCombatRangedAttackReady(out bool activeApproachUsesStone)
                    && bowFiringUsesStone == activeApproachUsesStone
                    && bowFiringTargetEntityId == candidate.EntityId
                    && bowFiringStand != null
                    // Mientras aún no ha llegado al stand, una ruta A* positiva conserva
                    // el acceso aunque el rayo de tiro cambie por un mob que se interpone
                    // o por un obstáculo dinámico. En el stand se vuelve a exigir LOS real.
                    && entity.Pos.XYZ.DistanceTo(bowFiringStand) > 0.15d
                    && IsCombatShotRangeValid(CombatShotDistance(bowFiringStand, candidate,
                        bowFiringUsesStone), bowFiringUsesStone, flyingCandidate, GroundMeleeSwitchDistance)
                    && (guardCenter == null || InsideGuardRadius(bowFiringStand, guardCenter))
                    && (localCenter == null || localRadius <= 0d
                        || bowFiringStand.DistanceTo(localCenter) <= localRadius);
                if (activeBowApproachUsable)
                {
                    approachStand = bowFiringStand.Clone();
                    NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                    LogCd("combat-bow-active-approach-keep-" + candidate.EntityId, 5f,
                        "conservo el objetivo y la posición de tiro A* ya validados; no libero Combat entre ticks");
                    return candidate;
                }

                // La caché negativa debe consultarse ANTES de cualquier vía rápida
                // de selección (incluida la prioridad del arco). De lo contrario, un
                // enemigo sin acceso vuelve a ser devuelto por el bloque de arco en
                // cada tick, aunque su EntityId ya tenga un fallo A* vigente.
                if (hasCached && !CombatPathContextMatches(cached, guardCenter, localCenter, localRadius))
                {
                    // El resultado negativo A* pertenece a su origen y se invalida
                    // cuando el NPC cambia de lado del obstáculo. Los flancos rechazados
                    // por LOS física describen coordenadas concretas y se conservan si
                    // el objetivo y la burbuja espacial no cambiaron.
                    if (HasReusableRejectedCombatMeleeStands(cached, candidate, guardCenter,
                        localCenter, localRadius, nowMs))
                    {
                        cached.Safe = false;
                        cached.AStarSearchAttempted = false;
                        cached.AStarSearchComplete = false;
                        cached.NavigationExecutionFailed = false;
                        cached.Stand = null;
                        cached.Route = null;
                        cached.RouteOrigin = null;
                        cached.SearchOrigin = entity.Pos.XYZ.Clone();
                        cached.RetryAtMs = nowMs;
                        combatPathCache[candidate.EntityId] = cached;
                    }
                    else
                    {
                        combatPathCache.Remove(candidate.EntityId);
                        hasCached = false;
                        cached = default;
                    }
                }

                if (hasCached && !cached.Safe && IsGuardWorkProfile() && !flyingCandidate)
                {
                    bool hostileMovedSinceSearch = cached.TargetPosition == null
                        || candidate.Pos.XYZ.DistanceTo(cached.TargetPosition) > 1.5d;
                    if (hostileMovedSinceSearch)
                    {
                        // La ruta negativa pertenece también a la posición del hostil.
                        // Si cambió de celda/planta, revalidar desde cero y no heredar el
                        // backoff de una geometría que ya no existe.
                        combatPathCache.Remove(candidate.EntityId);
                        hasCached = false;
                        cached = default;
                        LogCd("guard-hostile-moved-recheck-" + candidate.EntityId, 5f,
                            "el hostil cambió de posición desde la última búsqueda; invalido su resultado negativo y vuelvo a validar acceso A*");
                    }
                    else if (!cached.AStarSearchAttempted && !cached.NavigationExecutionFailed)
                    {
                        // Entradas negativas heredadas sin búsqueda A* ni fallo de
                        // ejecución (por ejemplo, el antiguo descarte por distancia sin
                        // arco) no son pruebas de inaccesibilidad y pueden revalidarse.
                        cached.RetryAtMs = nowMs;
                        combatPathCache[candidate.EntityId] = cached;
                        LogCd("guard-no-astar-cache-recheck-" + candidate.EntityId, 8f,
                            "la entrada negativa no contiene una búsqueda A* ni un fallo de navegación; permito la validación melee del Guardia");
                    }
                    else
                    {
                        // Normalizar también entradas creadas por ramas auxiliares. El
                        // límite corto corresponde solo a búsquedas A* incompletas; una
                        // búsqueda agotada conserva su backoff progresivo de hasta 15 s.
                        long retryCap = GetCombatTargetRetryCapMs(candidate,
                            cached.AStarSearchComplete, cached.AStarSearchAttempted);
                        if (retryCap != long.MaxValue && cached.RetryAtMs > nowMs + retryCap)
                        {
                            cached.RetryAtMs = nowMs + retryCap;
                            combatPathCache[candidate.EntityId] = cached;
                        }
                    }
                }

                if (hasCached && !cached.Safe && !flyingCandidate)
                {
                    if (candidateBodyDistance > GroundMeleeSwitchDistance
                        && !cached.MeleeRangeRecheckPending)
                    {
                        // Una entrada negativa puede haberse creado por no disponer de
                        // arco o por fallar una aproximación cuando el rival aún estaba
                        // lejos. Registrar la transición sin reabrir A* mientras siga lejos.
                        cached.MeleeRangeRecheckPending = true;
                        combatPathCache[candidate.EntityId] = cached;
                    }
                    else if (candidateBodyDistance <= GroundMeleeSwitchDistance
                        && cached.MeleeRangeRecheckPending)
                    {
                        // Al entrar en melee, retirar una sola vez el backoff anterior.
                        // Esto NO concede acceso: más abajo se exige un stand melee con
                        // línea física y ruta positiva del A* compartido.
                        cached.MeleeRangeRecheckPending = false;
                        cached.RetryAtMs = nowMs;
                        combatPathCache[candidate.EntityId] = cached;
                        LogCd("combat-melee-range-recheck-" + candidate.EntityId, 4f,
                            "el objetivo entró en el radio melee terrestre de 5 bloques; habilito una revalidación A* controlada sin exigir golpe directo desde la posición actual");
                    }
                }

                // Solo un impacto nuevo, aún no consumido, puede abrir una validación
                // extraordinaria. La memoria de represalia (45 s) conserva la hostilidad
                // y prioridad defensiva, pero no demuestra que ahora exista acceso.
                bool directRangedAccessNow = false;
                bool directMeleeAccessNow = false;
                if (hasCached && !cached.Safe && nowMs < cached.RetryAtMs
                    && !recentAttackerProbePending)
                {
                    // Una ruta negativa anterior no puede bloquear un ataque que ahora
                    // sí es físicamente ejecutable desde la posición actual. Esto cubre
                    // tanto el alcance melee limpio como un tiro directo; no autoriza
                    // perseguir al enemigo ni convierte una detección en ruta positiva.
                    directMeleeAccessNow = IsMeleeReachableCombatTarget(candidate, Math.Sqrt(distSq))
                        && HasMeleeLineOfSightFrom(entity.Pos.XYZ, candidate);
                    if (directMeleeAccessNow)
                    {
                        // El enemigo se volvió atacable desde la posición actual. No
                        // repetir A*: devolverlo sin stand permite el ataque inmediato
                        // que TryFight ya valida por alcance corporal y línea limpia.
                        // Si había flancos rechazados recientemente, conservarlos con
                        // reintento inmediato: la línea directa puede volver a bloquearse
                        // cuando el objetivo se mueva y no debemos olvidar ese historial.
                        bool preserveRejectedStandState = HasReusableRejectedCombatMeleeStands(cached,
                            candidate, guardCenter, localCenter, localRadius, nowMs);
                        if (preserveRejectedStandState)
                        {
                            cached.RetryAtMs = nowMs;
                            cached.SearchOrigin = entity.Pos.XYZ.Clone();
                            combatPathCache[candidate.EntityId] = cached;
                        }
                        else
                        {
                            combatPathCache.Remove(candidate.EntityId);
                        }
                        NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                        LogCd("combat-direct-melee-access-" + candidate.EntityId, 5f,
                            "el objetivo vuelve a ser atacable cuerpo a cuerpo desde la posición actual; limpio el fallo A* anterior");
                        return candidate;
                    }
                }
                if (hasCached && !cached.Safe && nowMs < cached.RetryAtMs
                    && !recentAttackerProbePending && !directMeleeAccessNow && HasCombatRangedAttackReady())
                {
                    // Un fallo A* de aproximación no invalida una capacidad distinta:
                    // si ahora existe línea de tiro limpia desde la posición actual,
                    // el arco ya tiene acceso positivo y puede resolverlo sin navegar.
                    bool rangedTarget = IsFlyingCombatTarget(candidate);
                    bool directUsesStone = !HasCombatBowAndAmmo();
                    double shotDistanceNow = CombatShotDistance(entity.Pos.XYZ, candidate, directUsesStone);
                    directRangedAccessNow = IsCombatShotRangeValid(shotDistanceNow, directUsesStone,
                        rangedTarget, GroundMeleeSwitchDistance)
                        && HasClearShotFrom(entity.Pos.XYZ, candidate)
                        && (!directUsesStone || CanStoneTrajectoryReachFrom(entity.Pos.XYZ, candidate));
                }
                if (hasCached && !cached.Safe && nowMs < cached.RetryAtMs
                    && !recentAttackerProbePending && !directMeleeAccessNow && !directRangedAccessNow)
                {
                    long retryInMs = Math.Max(0L, cached.RetryAtMs - nowMs);
                    string cachedPathState = cached.NavigationExecutionFailed
                        ? "ruta A* confirmada, pero falló su ejecución"
                        : !cached.AStarSearchAttempted
                            ? "sin búsqueda A* ejecutada"
                            : cached.AStarSearchComplete ? "A* agotó las candidatas"
                            : "búsqueda A* incompleta";
                    LogCd("combat-path-cache-skip-" + candidate.EntityId, 10f,
                        "omito A* y la selección temprana de arco para el objetivo sin acceso confirmado; id="
                        + candidate.EntityId + "; estado=" + cachedPathState
                        + "; fallo=" + cached.FailureCount
                        + "; próximo intento en=" + retryInMs + " ms");

                    // Un foco sin una ruta positiva no puede mantener la tarea Combat.
                    // Se libera para que el coordinador reanude el trabajo suspendido;
                    // la entrada negativa impide que el mismo enemigo lo reclame otra vez.
                    if (IsCurrentCombatTarget(candidate))
                    {
                        TraceCombatTargetLost(cached.NavigationExecutionFailed
                            ? "la ruta A* anterior se confirmó, pero falló al ejecutarse; libero el foco durante la recuperación breve"
                            : !cached.AStarSearchAttempted
                                ? "todavía no se ejecutó A* para este objetivo; libero el foco durante el aplazamiento táctico"
                                : cached.AStarSearchComplete
                                ? "A* agotó las posiciones de ataque sin ruta accesible; libero el foco durante el enfriamiento"
                                : "A* quedó incompleto y no confirmó acceso; libero el foco para reintentar tras el backoff corto");
                    }
                    continue;
                }

                if ((recentAttackerProbePending || directMeleeAccessNow || directRangedAccessNow)
                    && hasCached && !cached.Safe)
                {
                    // Un impacto real nuevo concede exactamente una revalidación A*;
                    // una línea de golpe o tiro limpia concede acceso directo sin esperar
                    // el backoff. No borrar los flancos melee rechazados: el siguiente
                    // cálculo debe probar otra posición en lugar de repetir la misma.
                    bool preserveRejectedStandState = HasReusableRejectedCombatMeleeStands(cached,
                        candidate, guardCenter, localCenter, localRadius, nowMs);
                    if (preserveRejectedStandState)
                    {
                        cached.RetryAtMs = nowMs;
                        cached.SearchOrigin = entity.Pos.XYZ.Clone();
                        combatPathCache[candidate.EntityId] = cached;
                    }
                    else
                    {
                        combatPathCache.Remove(candidate.EntityId);
                        hasCached = false;
                        cached = default;
                    }
                }

                bool canMeleeFlyingCandidate = !flyingCandidate
                    || IsMeleeReachableCombatTarget(candidate, Math.Sqrt(distSq));
                if (flyingCandidate && !quickRangedChecked)
                {
                    quickRangedChecked = true;
                    quickRangedReady = HasCombatRangedAttackReady(out quickRangedUsesStone);
                }

                // Una línea de tiro/lanzamiento real permite resolver el objetivo desde
                // la posición actual. Si está bloqueada, no devolverlo todavía: primero
                // se exige una posición y ruta A* positiva antes de conceder Combat.
                double minimumCandidateBowDistance = flyingCandidate
                    ? (canMeleeFlyingCandidate ? 2.4 : 1.8) : GroundMeleeSwitchDistance;
                bool inBowRange = candidateBodyDistance > minimumCandidateBowDistance;
                if (inBowRange)
                {
                    if (!quickRangedChecked)
                    {
                        quickRangedChecked = true;
                        quickRangedReady = HasCombatRangedAttackReady(out quickRangedUsesStone);
                    }
                    bool bowShouldOwnTarget = !flyingCandidate || !canMeleeFlyingCandidate;
                    if (quickRangedReady && bowShouldOwnTarget)
                    {
                        double rangedDistanceNow = CombatShotDistance(entity.Pos.XYZ, candidate, quickRangedUsesStone);
                        bool shotRangeNowValid = IsCombatShotRangeValid(rangedDistanceNow,
                            quickRangedUsesStone, flyingCandidate, GroundMeleeSwitchDistance);
                        bool lineOfSightNow = shotRangeNowValid && HasClearShotFrom(entity.Pos.XYZ, candidate);
                        if (lineOfSightNow)
                        {
                            // Acceso directo y limpio: no se necesita movimiento.
                            if (recentAttackerProbePending)
                                comp?.ConsumeRecentCombatAttackerPathProbe(candidate);
                            NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                            return candidate;
                        }

                        // Una posición de tiro ya calculada para este EntityId es
                        // reutilizable mientras conserve rango y línea de tiro.
                        bool cachedBowStandUsable = bowFiringTargetEntityId == candidate.EntityId
                            && bowFiringUsesStone == quickRangedUsesStone
                            && bowFiringStand != null
                            && (localCenter == null || localRadius <= 0d
                                || bowFiringStand.DistanceTo(localCenter) <= localRadius)
                            && IsCombatShotRangeValid(CombatShotDistance(bowFiringStand, candidate,
                                bowFiringUsesStone), bowFiringUsesStone, flyingCandidate, GroundMeleeSwitchDistance)
                            && HasClearShotFrom(bowFiringStand, candidate);
                        if (cachedBowStandUsable)
                        {
                            approachStand = bowFiringStand;
                            NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                            return candidate;
                        }

                        if (recentAttackerProbePending)
                            comp?.ConsumeRecentCombatAttackerPathProbe(candidate);
                        CombatPositionSearchStatus bowSearchStatus = SearchCombatPositionIncremental(
                            candidate, quickRangedUsesStone ? CombatPositionSearchMode.Stone : CombatPositionSearchMode.Bow,
                            quickRangedUsesStone ? (float)Math.Max(5.5d, GroundMeleeSwitchDistance + 1.0d)
                                : (flyingCandidate ? 1.8f : GroundMeleeSwitchDistance),
                            flyingCandidate, 5, MaxExpand, guardCenter, localCenter, localRadius,
                            null, out Vec3d validatedBowStand, out List<PathStep> validatedBowRoute,
                            out bool bowSearchIncomplete);
                        if (bowSearchStatus == CombatPositionSearchStatus.Pending)
                        {
                            combatTargetValidationPending = true;
                            LogCd("combat-bow-incremental-wait-" + candidate.EntityId, 3f,
                                "mantengo la búsqueda de tiro entre ticks; todavía no concedo Combat sin una ruta A* confirmada");
                            return null;
                        }
                        if (bowSearchStatus == CombatPositionSearchStatus.Found
                            && validatedBowStand != null && validatedBowRoute != null
                            && validatedBowRoute.Count > 0)
                        {
                            approachStand = validatedBowStand;
                            approachPath = validatedBowRoute;
                            NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                            LogCd("combat-bow-prevalidated-" + candidate.EntityId, 6f,
                                "objetivo a distancia aceptado tras confirmar una posición de tiro y su ruta A*: "
                                + validatedBowStand);
                            return candidate;
                        }

                        if (flyingCandidate)
                        {
                            // Un volador fuera del alcance melee no puede convertirse en
                            // objetivo de un golpe terrestre ficticio.
                            CacheTemporarilyUnengageableCombatTarget(candidate, 6000L,
                                guardCenter, searchComplete: !bowSearchIncomplete,
                                localCenter: localCenter, localRadius: localRadius,
                                searchAttempted: true);
                            if (IsCurrentCombatTarget(candidate))
                                TraceCombatTargetLost("sin línea ni posición de tiro A* contra el volador; cedo el foco temporalmente");
                            LogCd("combat-bow-no-access-" + candidate.EntityId, 8f,
                                "no hay posición de tiro con ruta A* contra el volador; no invento un fallback melee");
                            continue;
                        }

                        // Para un objetivo terrestre, recuperar la alternativa que usaba
                        // la fuente funcional: fijar el EntityId y dejar que el bloque melee
                        // busque un stand con línea válida y ruta A*. El flag fuerza melee
                        // solo para este objetivo y se limpia cuando reaparece un tiro limpio.
                        bowMeleeFallbackTargetEntityId = candidate.EntityId;
                        CacheTemporarilyUnengageableCombatTarget(candidate, 6000L,
                            guardCenter, searchComplete: false,
                            localCenter: localCenter, localRadius: localRadius,
                            searchAttempted: true);
                        LogCd("combat-bow-melee-fallback-" + candidate.EntityId, 8f,
                            "no hay línea ni posición de tiro A*; pruebo una aproximación melee con ruta y línea de golpe validadas");
                    }
                }

                if (inBowRange && !quickRangedReady
                    && (!IsGuardWorkProfile() || flyingCandidate))
                {
                    // Los perfiles distintos de Guardia mantienen su política de no
                    // iniciar persecuciones melee largas sin arco. Un Guardia de Trabajo,
                    // en cambio, debe defender su radio móvil: contra enemigos terrestres
                    // permite que el A* común busque una aproximación melee dentro del
                    // contexto espacial del puesto. Los voladores siguen requiriendo arco
                    // o alcance melee físico real.
                    CacheTemporarilyUnengageableCombatTarget(candidate, 2000L,
                        guardCenter, searchComplete: false,
                        localCenter: localCenter, localRadius: localRadius);
                    if (IsCurrentCombatTarget(candidate))
                        TraceCombatTargetLost("enemigo a distancia sin arco en un perfil que no puede iniciar aproximación melee larga");
                    LogCd("combat-no-ranged-kit-long-target-" + candidate.EntityId, 8f,
                        "sin arco ni piedras utilizables; no inicio persecución melee larga fuera del perfil Guardia");
                    continue;
                }
                if (inBowRange && !quickRangedReady
                    && IsGuardWorkProfile() && !flyingCandidate)
                {
                    LogCd("guard-unarmed-melee-approach-" + candidate.EntityId, 8f,
                        "Guardia sin arco: enemigo dentro del radio móvil de vigilancia; busco una aproximación melee validada mediante A*");
                }

                bool canApproachFlyingMeleeCandidate = flyingCandidate
                    && IsFlyingMeleeApproachable(candidate, Math.Sqrt(distSq));
                if (flyingCandidate && !canMeleeFlyingCandidate
                    && !canApproachFlyingMeleeCandidate)
                {
                    // Un volador fuera del alcance corporal solo puede ser seleccionado
                    // por tiro directo o por un punto de tiro con ruta A* ya confirmado.
                    // Tener arco equipado no es, por sí solo, acceso al objetivo.
                    if (recentAttackerProbePending)
                        comp?.ConsumeRecentCombatAttackerPathProbe(candidate);
                    CacheTemporarilyUnengageableCombatTarget(candidate, 6000L,
                        guardCenter, searchComplete: false,
                        localCenter: localCenter, localRadius: localRadius);
                    if (IsCurrentCombatTarget(candidate))
                        TraceCombatTargetLost("sin tiro directo ni posición de tiro A*; libero el foco del volador");
                    LogCd("combat-flying-no-shot-access-" + candidate.EntityId, 12f,
                        "el volador no tiene tiro directo ni punto de tiro con ruta A*; lo aplazo sin reclamar Combat");
                    continue;
                }

                double cachedStandDistance = cached.Stand == null
                    ? double.MaxValue : cached.Stand.DistanceTo(candidate.Pos.XYZ);
                bool cachedStandStillUsable = cached.Safe && cached.Stand != null
                    && (localCenter == null || localRadius <= 0d
                        || cached.Stand.DistanceTo(localCenter) <= localRadius)
                    && CombatMeleeBodyDistanceFrom(cached.Stand, candidate, cachedStandDistance) <= 2.4d
                    && HasMeleeLineOfSightFrom(cached.Stand, candidate);
                bool keepGuardCombatStand = IsGuardWorkProfile()
                    && IsCurrentCombatTarget(candidate) && cachedStandStillUsable;
                if (hasCached && cachedStandStillUsable
                    && (nowMs < cached.RetryAtMs || keepGuardCombatStand))
                {
                    approachStand = cached.Stand;
                    // Mantener el mismo flanco mientras siga dentro del alcance melee.
                    // El antiguo criterio invalidaba el stand si el mob se movía >1.5
                    // bloques o vencía el TTL de 1.2 s; el score volvía a elegir otro
                    // flanco desde la posición actual y reiniciaba pathIdx repetidamente.
                    // La ruta solo se reutiliza desde su origen; fuera de él, GoTo recalcula
                    // A* hacia este mismo stand estable, sin cambiar el punto de combate.
                    if (cached.RouteOrigin != null
                        && entity.Pos.XYZ.DistanceTo(cached.RouteOrigin) <= 1.5)
                        approachPath = cached.Route;
                    if (recentAttackerProbePending)
                        comp?.ConsumeRecentCombatAttackerPathProbe(candidate);
                    NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                    return candidate;
                }

                // La detección de hostiles sigue ejecutándose en cada tick, pero la búsqueda
                // de posiciones melee es deliberadamente más lenta: un A* vertical puede
                // examinar miles de nodos y varios enemigos pueden competir por el mismo tick.
                // El backoff de la entidad sigue evitando repetir un resultado negativo.
                bool continuingIncrementalMeleeSearch = combatPositionSearch != null
                    && combatPositionSearch.TargetEntityId == candidate.EntityId
                    && combatPositionSearch.Mode == CombatPositionSearchMode.Melee;
                if (testedCombatPaths >= 1 || (combatPathScanCd > 0f
                    && !recentAttackerProbePending && !continuingIncrementalMeleeSearch))
                {
                    // Si el foco actual todavía no tiene resultado negativo ni ruta
                    // obsoleta, puede esperar solo a que venza el cooldown global A*.
                    // Esto evita un parpadeo de un tick sin restaurar la antigua gracia
                    // de seis segundos que mantenía Combat tras fallar una ruta.
                    if (testedCombatPaths == 0 && combatPathScanCd > 0f
                        && IsCurrentCombatTarget(candidate))
                    {
                        combatTargetValidationPending = true;
                        LogCd("combat-path-budget-wait-" + candidate.EntityId, 3f,
                            "espero el cooldown breve del presupuesto A* antes de confirmar acceso; no detengo la navegación");
                        return null;
                    }
                    // Un candidato que ya falló en este mismo ciclo o no es el foco
                    // actual no puede mantener Combat sin una ruta positiva.
                    if (IsCurrentCombatTarget(candidate))
                        TraceCombatTargetLost("no hay presupuesto A* disponible para confirmar acceso; libero el foco sin detener otra tarea");
                    continue;
                }
                testedCombatPaths++;
                combatPathScanCd = 0.75f;
                if (recentAttackerProbePending)
                    comp?.ConsumeRecentCombatAttackerPathProbe(candidate);
                bool searchIncomplete;
                int previousUnreachableFailures = hasCached && !cached.Safe
                    ? Math.Max(0, cached.FailureCount) : 0;
                List<Vec3d> rejectedMeleeStands = hasCached
                    && HasReusableRejectedCombatMeleeStands(cached, candidate, guardCenter,
                        localCenter, localRadius, nowMs)
                        ? new List<Vec3d>(cached.RejectedMeleeStands) : null;
                // El combate a distancia conserva el presupuesto barato. En contacto
                // cercano (o al validar el foco/atacante actual) necesitamos más margen:
                // los logs de la sesión mostraron búsquedas cortadas en 2200 expansiones
                // incluso con el hostil a menos de un bloque, lo que hacía perder Combat
                // y volver a reclamarlo al tick siguiente. No se eleva MaxExpand global ni
                // se prueban varios enemigos por tick: el máximo sigue siendo 7000.
                bool closeCombatValidation = distSq <= 36d;
                bool priorityCombatValidation = isTacticalLockedTarget || recentAttackerProbePending;
                int initialCombatBudget = closeCombatValidation ? 3600
                    : priorityCombatValidation ? 3000 : 2200;
                int combatExpansionBudget = Math.Min(MaxExpand,
                    initialCombatBudget + previousUnreachableFailures * 1200);
                int combatPathChecks = Math.Min(4, 2 + previousUnreachableFailures / 2);
                CombatPositionSearchStatus meleeSearchStatus = SearchCombatPositionIncremental(
                    candidate, CombatPositionSearchMode.Melee, 0f, false,
                    combatPathChecks, combatExpansionBudget, guardCenter, localCenter, localRadius,
                    rejectedMeleeStands, out Vec3d stand, out List<PathStep> route,
                    out searchIncomplete);
                if (meleeSearchStatus == CombatPositionSearchStatus.Pending)
                {
                    combatTargetValidationPending = true;
                    LogCd("combat-melee-incremental-wait-" + candidate.EntityId, 3f,
                        "continúo la búsqueda de aproximación melee en el planificador compartido; no repito A* síncrono ni reclamo un objetivo sin ruta");
                    return null;
                }
                if (meleeSearchStatus != CombatPositionSearchStatus.Found) stand = null;

                int failureCount = stand != null ? 0
                    : (hasCached && !cached.Safe ? cached.FailureCount + 1 : 1);
                long retryDelay = GetCombatTargetRetryDelayMs(candidate, failureCount,
                    searchIncomplete, closeCombatValidation);
                combatPathCache[candidate.EntityId] = new CombatPathCacheEntry
                {
                    Safe = stand != null,
                    AStarSearchAttempted = true,
                    AStarSearchComplete = stand == null && !searchIncomplete,
                    MeleeRangeRecheckPending = !flyingCandidate
                        && candidateBodyDistance > GroundMeleeSwitchDistance,
                    Stand = stand,
                    TargetPosition = candidate.Pos.XYZ.Clone(),
                    SearchOrigin = entity.Pos.XYZ.Clone(),
                    RouteOrigin = stand != null ? entity.Pos.XYZ.Clone() : null,
                    Route = route,
                    RadiusConstrained = guardCenter != null,
                    RadiusCenterX = guardCenter?.X ?? 0,
                    RadiusCenterY = guardCenter?.Y ?? 0,
                    RadiusCenterZ = guardCenter?.Z ?? 0,
                    GuardRadius = guardCenter != null ? comp.GuardianRadius : 0f,
                    LocalRadiusConstrained = localCenter != null && localRadius > 0d,
                    LocalCenterX = localCenter?.X ?? 0d,
                    LocalCenterY = localCenter?.Y ?? 0d,
                    LocalCenterZ = localCenter?.Z ?? 0d,
                    LocalRadius = localRadius,
                    FailureCount = failureCount,
                    RetryAtMs = stand != null ? nowMs + 3000L : nowMs + retryDelay,
                    RejectedMeleeStands = rejectedMeleeStands,
                    RejectedMeleeStandsUntilMs = rejectedMeleeStands != null
                        ? cached.RejectedMeleeStandsUntilMs : 0L
                };
                if (stand == null)
                {
                    LogCd("combat-path-unreachable-" + candidate.EntityId, 8f,
                        "todavía no confirmé una ruta hacia " + candidate.Code
                        + "; id=" + candidate.EntityId + "; fallo=" + failureCount
                        + "; reintento=" + retryDelay + " ms"
                        + (searchIncomplete ? "; la búsqueda quedó limitada" : "; búsqueda de acceso agotada"));
                    if (IsCurrentCombatTarget(candidate))
                        TraceCombatTargetLost(searchIncomplete
                            ? "A* no confirmó acceso dentro del presupuesto; libero Combat y reintentaré después del backoff"
                            : "A* agotó las posiciones de ataque sin ruta accesible; libero Combat durante el backoff");
                    continue;
                }

                approachStand = stand;
                approachPath = route;
                NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                return candidate;
            }
            return null;
        }

        double BowShotDistance(Vec3d shooterFeet, Entity target)
        {
            if (shooterFeet == null || target == null) return double.MaxValue;
            Vec3d origin = new Vec3d(shooterFeet.X, shooterFeet.Y + entity.LocalEyePos.Y, shooterFeet.Z);
            Vec3d aimPoint = target.Pos.XYZ.Add(0, target.SelectionBox.Y2 * 0.55, 0);
            return origin.DistanceTo(aimPoint);
        }

        double StoneShotDistance(Vec3d shooterFeet, Entity target) => BowShotDistance(shooterFeet, target);

        double CombatShotDistance(Vec3d shooterFeet, Entity target, bool stone) =>
            stone ? StoneShotDistance(shooterFeet, target) : BowShotDistance(shooterFeet, target);

        const double StoneMaximumShotRange = 15.0d;

        bool IsCombatShotRangeValid(double distance, bool stone, bool flyingTarget, double meleeSwitchDistance)
        {
            double minimum = stone ? Math.Max(5.5d, meleeSwitchDistance + 1.0d)
                : (flyingTarget ? 1.5d : meleeSwitchDistance);
            // Las piedras tienen un límite táctico propio; los arcos conservan su
            // alcance sin tope fijo. Todas las rutas de selección/carga/liberación
            // pasan por esta validación compartida.
            return distance > minimum && (!stone || distance <= StoneMaximumShotRange);
        }

        void GoToCombatApproach(Vec3d stand, List<PathStep> confirmedRoute,
            float stopDistance, BlockPos guardCenter)
        {
            if (stand == null || entity?.Pos == null) return;
            combatNavigationGuardContextKnown = true;
            combatNavigationGuardCenter = guardCenter?.Copy();
            double arrivalTolerance = Math.Max(0.05, stopDistance);
            if (entity.Pos.XYZ.DistanceTo(stand) <= arrivalTolerance)
            {
                // Si el objetivo cambió y ya estamos en el margen solicitado para
                // este punto de combate, no continuar una trayectoria anterior.
                // El arco usa un margen mucho más preciso que el melee.
                if (navigating && navTarget != null && navTarget.DistanceTo(stand) >= 0.45)
                    StopNav();
                return;
            }
            if (confirmedRoute != null && confirmedRoute.Count > 0)
                GoToWithPreparedPath(stand, FightSpeed, stopDistance, confirmedRoute, combatPrecision: true);
            else
                GoTo(stand, FightSpeed, stopDistance, 1.5, combatPrecision: true);
        }

        /// <summary>
        /// Busca posiciones de aproximación al enemigo y devuelve también la misma ruta
        /// A* que validó el acceso. Evita calcular primero para validar y luego otra vez
        /// para caminar. Todos los waypoints respetan el radio del puesto si se proporciona.
        /// </summary>
        bool IsRejectedCombatMeleeStand(Vec3d candidate, IList<Vec3d> rejectedStands)
        {
            if (candidate == null || rejectedStands == null || rejectedStands.Count == 0) return false;
            foreach (Vec3d rejected in rejectedStands)
            {
                if (rejected == null) continue;
                double dx = candidate.X - rejected.X;
                double dz = candidate.Z - rejected.Z;
                if (dx * dx + dz * dz <= 0.20d && Math.Abs(candidate.Y - rejected.Y) <= 0.45d)
                    return true;
            }
            return false;
        }

        bool IsHostileCombatInterceptor(Entity candidate)
        {
            if (candidate == null || !candidate.Alive || candidate == entity
                || candidate is IProjectile
                || candidate.Code == null || candidate.World != entity?.World
                || entity?.Pos == null || candidate.Pos.Dimension != entity.Pos.Dimension)
                return false;

            // Las reglas hostiles externas son la fuente explícita de hostilidad. No
            // exigir IsCreature aquí: algunos mods implementan NPC/agents hostiles sin
            // marcar esa bandera, aunque su código esté incluido en hostiles.json.
            return IsHostile(candidate);
        }

        CombatLineOfSightResult TraceCombatRayFrom(Vec3d shooterFeet, Entity target,
            Vec3d aimPoint, out Entity hostileInterceptor)
        {
            hostileInterceptor = null;
            if (shooterFeet == null || target == null || !target.Alive
                || aimPoint == null || sapi?.World == null || entity?.Pos == null)
                return CombatLineOfSightResult.Blocked;

            Vec3d origin = new Vec3d(shooterFeet.X,
                shooterFeet.Y + entity.LocalEyePos.Y, shooterFeet.Z);
            BlockSelection blockHit = null;
            EntitySelection entityHit = null;
            sapi.World.RayTraceForSelection(origin, aimPoint, ref blockHit, ref entityHit,
                null, hitEntity => hitEntity != entity);

            // RayTraceForSelection devuelve la primera intersección entre bloque y
            // entidad. Si entityHit está presente, esa es la entidad que ocupa primero
            // el corredor; no exigir blockHit == null, pues una implementación/mod puede
            // conservar también la selección de bloque más lejana.
            Entity hit = entityHit?.Entity;
            if (hit == target && hit.Alive)
                return CombatLineOfSightResult.Clear;

            if (IsHostileCombatInterceptor(hit))
            {
                hostileInterceptor = hit;
                return CombatLineOfSightResult.HostileIntercepted;
            }

            return CombatLineOfSightResult.Blocked;
        }

        /// <summary>
        /// Comprueba un corredor melee concreto. A diferencia del raycast de selección
        /// vanilla, también examina las cajas de selección de todos los hostiles cercanos:
        /// la entidad interpuesta no desaparece de la clasificación cuando el raycast
        /// devuelve primero un bloque o cambia la entidad seleccionada entre ticks.
        /// Un bloque solo gana si su impacto está antes del hostil.
        /// </summary>
        CombatLineOfSightResult TraceMeleeRayFrom(Vec3d shooterFeet, Entity target,
            Vec3d aimPoint, Entity[] corridorHostiles, out Entity hostileInterceptor)
        {
            hostileInterceptor = null;
            if (shooterFeet == null || target == null || !target.Alive
                || aimPoint == null || sapi?.World == null || entity?.Pos == null)
                return CombatLineOfSightResult.Blocked;

            Vec3d origin = new Vec3d(shooterFeet.X,
                shooterFeet.Y + entity.LocalEyePos.Y, shooterFeet.Z);
            BlockSelection blockHit = null;
            EntitySelection entityHit = null;
            sapi.World.RayTraceForSelection(origin, aimPoint, ref blockHit, ref entityHit,
                null, hitEntity => hitEntity != entity);

            double targetEntry = 1d;
            if (!TryGetEntitySegmentEntry(origin, aimPoint, target, out targetEntry))
            {
                if (entityHit?.Entity == target) targetEntry = 1d;
                else return CombatLineOfSightResult.Blocked;
            }

            // HitPosition es local a BlockSelection.Position. Convertirlo a espacio
            // mundial y proyectarlo sobre el segmento para poder ordenar correctamente
            // bloque, hostil interpuesto y objetivo. Si el API no entrega punto de impacto,
            // se usa el centro del bloque como estimación conservadora.
            double blockEntry = double.MaxValue;
            if (blockHit?.Position != null)
            {
                Vec3d hitLocal = blockHit.HitPosition;
                Vec3d blockWorldHit = hitLocal != null
                    ? new Vec3d(blockHit.Position.X + hitLocal.X,
                        blockHit.Position.Y + hitLocal.Y,
                        blockHit.Position.Z + hitLocal.Z)
                    : new Vec3d(blockHit.Position.X + 0.5d,
                        blockHit.Position.Y + 0.5d,
                        blockHit.Position.Z + 0.5d);
                blockEntry = SegmentParameter(origin, aimPoint, blockWorldHit);
            }

            double neutralEntityEntry = double.MaxValue;
            Entity selectedEntity = entityHit?.Entity;
            if (selectedEntity != null && selectedEntity != target
                && !IsHostileCombatInterceptor(selectedEntity))
            {
                neutralEntityEntry = TryGetEntitySegmentEntry(origin, aimPoint, selectedEntity,
                    out double selectedEntry)
                    ? selectedEntry
                    // El raycast ya confirmó que esta entidad fue seleccionada en el
                    // corredor. Usar su proyección como respaldo si la caja de selección
                    // devuelta por un mod no coincide con la caja que trazó el motor.
                    : SegmentParameter(origin, aimPoint, selectedEntity.Pos.XYZ);
            }

            Entity nearestHostile = null;
            double nearestHostileEntry = double.MaxValue;
            if (corridorHostiles != null)
            {
                foreach (Entity candidate in corridorHostiles)
                {
                    if (candidate == null || candidate == target || !candidate.Alive
                        || !IsHostileCombatInterceptor(candidate)) continue;
                    if (!TryGetEntitySegmentEntry(origin, aimPoint, candidate,
                        out double candidateEntry)) continue;

                    // Un hostil que solo queda detrás del objetivo no intercepta el golpe.
                    if (candidateEntry >= targetEntry - 0.0001d
                        || candidateEntry >= blockEntry
                        || candidateEntry >= neutralEntityEntry
                        || candidateEntry >= nearestHostileEntry)
                        continue;

                    nearestHostile = candidate;
                    nearestHostileEntry = candidateEntry;
                }
            }

            // entityHit puede contener un hostil que no haya entrado en la consulta
            // espacial por límites de chunk/caja; conservarlo como respaldo geométrico.
            if (selectedEntity != null && selectedEntity != target
                && IsHostileCombatInterceptor(selectedEntity))
            {
                double selectedHostileEntry = TryGetEntitySegmentEntry(origin, aimPoint,
                    selectedEntity, out double geometricSelectedEntry)
                    ? geometricSelectedEntry
                    // Respaldo para hostiles cuyos mods alteran la caja de selección:
                    // si el raycast los seleccionó, su centro proyectado permite ordenar
                    // el impacto frente al bloque sin perder la clasificación hostil.
                    : SegmentParameter(origin, aimPoint, selectedEntity.Pos.XYZ);
                if (selectedHostileEntry < targetEntry - 0.0001d
                    && selectedHostileEntry < blockEntry
                    && selectedHostileEntry < neutralEntityEntry
                    && selectedHostileEntry < nearestHostileEntry)
                {
                    nearestHostile = selectedEntity;
                    nearestHostileEntry = selectedHostileEntry;
                }
            }

            if (nearestHostile != null)
            {
                hostileInterceptor = nearestHostile;
                return CombatLineOfSightResult.HostileIntercepted;
            }

            if (targetEntry < blockEntry && targetEntry < neutralEntityEntry)
                return CombatLineOfSightResult.Clear;

            return CombatLineOfSightResult.Blocked;
        }

        /// <summary>
        /// Comprueba melee contra varios puntos de la caja del objetivo. Cada corredor
        /// usa intersección geométrica contra todos los hostiles próximos, no solo la
        /// entidad que el selector de raycast haya devuelto como primera.
        /// </summary>
        CombatLineOfSightResult TraceMeleeLineOfSightFrom(Vec3d shooterFeet, Entity target,
            out Entity hostileInterceptor)
        {
            hostileInterceptor = null;
            if (shooterFeet == null || target == null || !target.Alive)
                return CombatLineOfSightResult.Blocked;

            Cuboidf box = target.SelectionBox;
            double centerX = (box.X1 + box.X2) * 0.5;
            double centerY = (box.Y1 + box.Y2) * 0.5;
            double centerZ = (box.Z1 + box.Z2) * 0.5;
            var aimOffsets = new List<Vec3d>
            {
                new Vec3d(centerX, centerY, centerZ),
                new Vec3d(centerX, box.Y1 + (box.Y2 - box.Y1) * 0.28, centerZ),
                new Vec3d(centerX, box.Y1 + (box.Y2 - box.Y1) * 0.72, centerZ)
            };

            if (box.X2 - box.X1 > 0.95f)
            {
                aimOffsets.Add(new Vec3d(box.X1 * 0.75 + box.X2 * 0.25, centerY, centerZ));
                aimOffsets.Add(new Vec3d(box.X1 * 0.25 + box.X2 * 0.75, centerY, centerZ));
            }
            if (box.Z2 - box.Z1 > 0.95f)
            {
                aimOffsets.Add(new Vec3d(centerX, centerY, box.Z1 * 0.75 + box.Z2 * 0.25));
                aimOffsets.Add(new Vec3d(centerX, centerY, box.Z1 * 0.25 + box.Z2 * 0.75));
            }

            Vec3d corridorOrigin = new Vec3d(shooterFeet.X,
                shooterFeet.Y + entity.LocalEyePos.Y, shooterFeet.Z);
            Vec3d centerAimPoint = target.Pos.XYZ.Add(centerX, centerY, centerZ);
            double corridorDx = centerAimPoint.X - corridorOrigin.X;
            double corridorDy = centerAimPoint.Y - corridorOrigin.Y;
            double corridorDz = centerAimPoint.Z - corridorOrigin.Z;
            double corridorHorizontalRange = Math.Sqrt(corridorDx * corridorDx
                + corridorDz * corridorDz) * 0.5d + 2.5d;
            double corridorVerticalRange = Math.Abs(corridorDy) * 0.5d + 2.5d;
            Vec3d corridorMidpoint = new Vec3d(
                (corridorOrigin.X + centerAimPoint.X) * 0.5d,
                (corridorOrigin.Y + centerAimPoint.Y) * 0.5d,
                (corridorOrigin.Z + centerAimPoint.Z) * 0.5d);
            Entity[] corridorHostiles = sapi?.World?.GetEntitiesAround(corridorMidpoint,
                (float)Math.Max(2.5d, corridorHorizontalRange),
                (float)Math.Max(2.5d, corridorVerticalRange),
                candidate => candidate != target && IsHostileCombatInterceptor(candidate));

            Entity bestInterceptor = null;
            double bestDistanceSq = double.MaxValue;
            foreach (Vec3d offset in aimOffsets)
            {
                Vec3d aimPoint = target.Pos.XYZ.Add(offset.X, offset.Y, offset.Z);
                CombatLineOfSightResult result = TraceMeleeRayFrom(shooterFeet, target,
                    aimPoint, corridorHostiles, out Entity interceptor);
                if (result == CombatLineOfSightResult.Clear)
                    return CombatLineOfSightResult.Clear;
                if (result != CombatLineOfSightResult.HostileIntercepted || interceptor == null)
                    continue;

                double distanceSq = shooterFeet.SquareDistanceTo(
                    interceptor.Pos.X, interceptor.Pos.Y, interceptor.Pos.Z);
                if (distanceSq >= bestDistanceSq) continue;
                bestDistanceSq = distanceSq;
                bestInterceptor = interceptor;
            }

            if (bestInterceptor != null)
            {
                hostileInterceptor = bestInterceptor;
                return CombatLineOfSightResult.HostileIntercepted;
            }
            return CombatLineOfSightResult.Blocked;
        }

        double SegmentParameter(Vec3d start, Vec3d end, Vec3d point)
        {
            double dx = end.X - start.X;
            double dy = end.Y - start.Y;
            double dz = end.Z - start.Z;
            double lengthSq = dx * dx + dy * dy + dz * dz;
            if (lengthSq <= 1e-10d) return 0d;
            double t = ((point.X - start.X) * dx + (point.Y - start.Y) * dy
                + (point.Z - start.Z) * dz) / lengthSq;
            return Math.Max(0d, Math.Min(1d, t));
        }

        bool TryGetEntitySegmentEntry(Vec3d start, Vec3d end, Entity candidate,
            out double entry)
        {
            entry = double.MaxValue;
            if (start == null || end == null || candidate?.Pos == null
                || candidate.SelectionBox == null) return false;

            Cuboidf box = candidate.SelectionBox;
            const double corridorEpsilon = 0.06d;
            double minX = candidate.Pos.X + box.X1 - corridorEpsilon;
            double minY = candidate.Pos.Y + box.Y1 - corridorEpsilon;
            double minZ = candidate.Pos.Z + box.Z1 - corridorEpsilon;
            double maxX = candidate.Pos.X + box.X2 + corridorEpsilon;
            double maxY = candidate.Pos.Y + box.Y2 + corridorEpsilon;
            double maxZ = candidate.Pos.Z + box.Z2 + corridorEpsilon;

            double tMin = 0d;
            double tMax = 1d;
            if (!ClipSegmentAxis(start.X, end.X - start.X, minX, maxX,
                    ref tMin, ref tMax)
                || !ClipSegmentAxis(start.Y, end.Y - start.Y, minY, maxY,
                    ref tMin, ref tMax)
                || !ClipSegmentAxis(start.Z, end.Z - start.Z, minZ, maxZ,
                    ref tMin, ref tMax)) return false;

            entry = Math.Max(0d, tMin);
            return tMax >= entry && entry <= 1d;
        }

        bool ClipSegmentAxis(double origin, double delta, double minimum, double maximum,
            ref double tMin, ref double tMax)
        {
            if (Math.Abs(delta) <= 1e-10d)
                return origin >= minimum && origin <= maximum;

            double t1 = (minimum - origin) / delta;
            double t2 = (maximum - origin) / delta;
            if (t1 > t2)
            {
                double swap = t1;
                t1 = t2;
                t2 = swap;
            }
            tMin = Math.Max(tMin, t1);
            tMax = Math.Min(tMax, t2);
            return tMax >= tMin;
        }

        bool HasMeleeLineOfSightFrom(Vec3d shooterFeet, Entity target)
        {
            return TraceMeleeLineOfSightFrom(shooterFeet, target, out _) != CombatLineOfSightResult.Blocked;
        }

        /// <summary>
        /// Comprueba la línea de tiro. Un hostil que se interpone es un blanco válido
        /// para el proyectil; paredes y entidades no hostiles siguen exigiendo otro acceso.
        /// FireArrow vuelve a resolver el interceptor al disparar y registra el impacto
        /// contra la entidad que realmente estaba delante del objetivo táctico.
        /// </summary>
        bool HasClearShotFrom(Vec3d shooterFeet, Entity target)
        {
            if (shooterFeet == null || target == null || !target.Alive) return false;
            Vec3d aimPoint = target.Pos.XYZ.Add(0, target.SelectionBox.Y2 * 0.55, 0);
            return TraceCombatRayFrom(shooterFeet, target, aimPoint, out _) != CombatLineOfSightResult.Blocked;
        }

        /// <summary>
        /// Busca una superficie de suelo con línea de tiro limpia. Las candidatas se puntúan
        /// por distancia de disparo y coste de movimiento; solo se prueban unas pocas rutas A*
        /// para mantener acotado el coste cuando hay muchos hostiles.
        /// </summary>
        bool IsUndergroundHostile(Entity hostile)
        {
            if (hostile == null) return false;
            int surfaceY = sapi.World.BlockAccessor.GetTerrainMapheightAt(hostile.Pos.AsBlockPos);
            return hostile.Pos.Y < surfaceY - 2;
        }

        ItemSlot FindBowSlot()
        {
            bool foundBrokenBow = false;
            InventoryGeneric inv = comp.GearInventory;
            ItemSlot assignedBow = inv[CompanionGear.BowSlot];
            if (CompanionGear.IsBowItem(assignedBow.Itemstack?.Collectible))
            {
                if (CompanionCompat.IsUsable(assignedBow.Itemstack))
                {
                    entity.Attributes.SetBool("companion:archery-bow-broken", false);
                    return assignedBow;
                }
                foundBrokenBow = true;
            }

            // Compatibilidad: también reconoce arcos que ya estuvieran en la hotbar o el botín.
            foreach (ItemSlot slot in ToolCandidates())
            {
                ItemStack stack = slot.Itemstack;
                if (!CompanionGear.IsBowItem(stack?.Collectible)) continue;
                if (!CompanionCompat.IsUsable(stack))
                {
                    foundBrokenBow = true;
                    continue;
                }
                entity.Attributes.SetBool("companion:archery-bow-broken", false);
                return slot;
            }

            entity.Attributes.SetBool("companion:archery-bow-broken", foundBrokenBow);
            if (foundBrokenBow)
                SayArcheryOncePerGameDay("bow-broken", "msg-bow-broken");
            return null;
        }

        ItemSlot FindArrowSlot()
        {
            InventoryGeneric inv = comp.GearInventory;
            ItemStack bowStack = FindBowSlot()?.Itemstack;
            for (int i = 0; i < CompanionGear.ArrowCount; i++)
            {
                ItemSlot assigned = inv[CompanionGear.ArrowStart + i];
                if (CompanionGear.IsArrowItem(assigned.Itemstack) && assigned.Itemstack.StackSize > 0
                    && CompanionGear.AmmoFits(bowStack, assigned.Itemstack))
                    return assigned;
            }

            // Compatibilidad: acepta munición que ya estuviera guardada en hotbar/almacenamiento.
            foreach (ItemSlot slot in ToolCandidates())
            {
                ItemStack stack = slot.Itemstack;
                if (CompanionGear.IsArrowItem(stack) && stack.StackSize > 0
                    && CompanionGear.AmmoFits(bowStack, stack)) return slot;
            }
            return null;
        }

        ItemSlot FindStoneSlot()
        {
            InventoryGeneric inventory = comp?.GearInventory;
            if (inventory == null) return null;
            // Las piedras solo se reconocen en las cuatro ranuras de munición designadas;
            // nunca se extraen accidentalmente de hotbar o almacenamiento.
            for (int i = 0; i < CompanionGear.ArrowCount; i++)
            {
                ItemSlot slot = inventory[CompanionGear.ArrowStart + i];
                if (CompanionGear.IsThrowingStoneItem(slot?.Itemstack)) return slot;
            }
            return null;
        }

        bool HasCombatRangedAttackReady(out bool useStone)
        {
            useStone = false;
            if (HasCombatBowAndAmmo()) return true;
            ItemSlot stone = FindStoneSlot();
            if (stone?.Itemstack == null) return false;
            useStone = true;
            return true;
        }

        bool HasCombatRangedAttackReady() => HasCombatRangedAttackReady(out _);

        void SayStoneThrowOncePerGameDay()
        {
            SayArcheryOncePerGameDay("no-bow-stones", "msg-no-bow-stones");
        }

        void SayArcheryOncePerGameDay(string situation, string messageKey)
        {
            if (!(sapi.World.PlayerByUid(comp.OwnerUid) is IServerPlayer owner)) return;

            int today = (int)Math.Floor(sapi.World.Calendar.TotalDays);
            // Si el arco acaba de romperse, no enviar además un segundo aviso
            // de "no tengo arco" durante el mismo día de juego.
            if (situation == "no-bow"
                && entity.Attributes.GetInt("companion:archeryNotice:bow-broken", -1) == today) return;
            string attr = "companion:archeryNotice:" + situation;
            if (entity.Attributes.GetInt(attr, -1) == today) return;
            entity.Attributes.SetInt(attr, today);
            owner.SendMessage(GlobalConstants.GeneralChatGroup,
                Lang.GetL(owner.LanguageCode, "companionsmod:" + messageKey, MyName()), EnumChatType.Notification);
        }

        void BeginBowDraw(ItemSlot bowSlot, Entity target)
        {
            if (bowSlot?.Itemstack == null || target == null) return;
            bowDrawing = true;
            bowDrawElapsed = 0;
            bowTargetEntityId = target.EntityId;
            bowDrawingSlot = bowSlot;
            bowAimAnimation = bowSlot.Itemstack.Collectible.Attributes?["aimAnimation"].AsString("bowaim") ?? "bowaim";
            SetOffhand(null);
            bowSlot.Itemstack.Attributes.SetInt("renderVariant", 1);
            bowSlot.MarkDirty();
            ForceHeldVisual(bowSlot.Itemstack);
            entity.Attributes.SetInt("aiming", 1);
            entity.Attributes.SetInt("aimingCancel", 0);
            // ItemBow vanilla llama directamente a AnimManager.StartAnimation(aimAnimation).
            // Hacemos lo mismo para que el cliente reciba el cambio de pose del NPC.
            if (!entity.AnimManager.StartAnimation(bowAimAnimation))
                Log("no se pudo iniciar la animación de tensado '" + bowAimAnimation + "'");
            try { sapi.World.PlaySoundAt(new AssetLocation("sounds/bow-draw"), entity, null, false, 8f); } catch { }
        }

        void CancelBowDraw()
        {
            if (!bowDrawing && bowDrawingSlot == null) return;
            if (bowAimAnimation != null) StopAnim(bowAimAnimation);
            entity.Attributes.SetInt("aiming", 0);

            ItemSlot previousBowSlot = bowDrawingSlot;
            if (previousBowSlot?.Itemstack != null)
            {
                previousBowSlot.Itemstack.Attributes.SetInt("renderVariant", 0);
                previousBowSlot.MarkDirty();
            }
            bowDrawing = false;
            bowDrawElapsed = 0;
            bowTargetEntityId = 0;
            bowDrawingSlot = null;
            bowAimAnimation = null;
            ForceHeldVisual(previousBowSlot?.Itemstack);
        }

        void ForceHeldVisual(ItemStack stack)
        {
            ItemSlot right = (entity as EntityAgent)?.RightHandItemSlot;
            InventoryBase dress = entity.GetBehavior<EntityBehaviorContainer>()?.Inventory;
            ItemSlot gearRight = (dress != null && dress.Count >= 16) ? dress[15] : null;
            bool changed = ForcePutHand(right, stack);
            if (gearRight != null && !ReferenceEquals(right, gearRight)) changed |= ForcePutHand(gearRight, stack);
            if (changed) entity.WatchedAttributes.MarkAllDirty();
        }

        bool ForcePutHand(ItemSlot hand, ItemStack stack)
        {
            if (hand == null) return false;
            if (stack == null)
            {
                if (hand.Itemstack == null) return false;
                hand.Itemstack = null;
                hand.MarkDirty();
                return true;
            }

            if (hand.Itemstack != null)
            {
                int currentVariant = hand.Itemstack.Attributes?.GetInt("renderVariant", 0) ?? 0;
                int desiredVariant = stack.Attributes?.GetInt("renderVariant", 0) ?? 0;
                bool sameStack = hand.Itemstack.Equals(sapi.World, stack, GlobalConstants.IgnoredStackAttributes);
                // renderVariant puede estar incluido entre los atributos ignorados:
                // compararlo aparte garantiza que el arco sí actualice su aspecto al tensar.
                if (sameStack && currentVariant == desiredVariant) return false;
            }

            hand.Itemstack = stack.Clone();
            hand.MarkDirty();
            return true;
        }

        bool TrySolveArrowVelocity(Vec3d origin, Vec3d targetPoint, Vec3d targetMotion,
            double launchSpeed, EntityProperties arrowType, out Vec3d velocity, out double solvedFlightTicks)
        {
            // Mantiene los valores de respaldo históricos del proyectil de flecha; los
            // lanzamientos Throwable pasan por el mismo integrador con sus propios datos.
            return TrySolveProjectileVelocity(origin, targetPoint, targetMotion, launchSpeed,
                arrowType, 0.1d, 18000, 0.75d, 0.25d, true,
                out velocity, out solvedFlightTicks);
        }

        bool TrySolveProjectileVelocity(Vec3d origin, Vec3d targetPoint, Vec3d targetMotion,
            double launchSpeed, EntityProperties projectileType, double timeStep, int maxFlightSteps,
            double fallbackGravityFactor, double fallbackAirDragFactor, bool useFallbackWithoutPassivePhysics,
            out Vec3d velocity, out double solvedFlightTicks)
        {
            velocity = null;
            solvedFlightTicks = 0d;
            if (origin == null || targetPoint == null || launchSpeed <= 0.001d
                || timeStep <= 0.001d || maxFlightSteps <= 0) return false;

            // EntityBehaviorPassivePhysics aplica primero arrastre y después gravedad.
            // Los factores se leen del tipo real del proyectil, no se copian del arco.
            double gravityFactor = fallbackGravityFactor;
            double airDragFactor = fallbackAirDragFactor;
            bool hasPassivePhysics = false;
            JsonObject[] behaviors = projectileType?.Server?.BehaviorsAsJsonObj;
            if (behaviors != null)
            {
                foreach (JsonObject behavior in behaviors)
                {
                    if (behavior["code"].AsString() != "passivephysics") continue;
                    hasPassivePhysics = true;
                    gravityFactor = behavior["gravityFactor"].AsDouble(1.0d);
                    JsonObject airDrag = behavior["airDragFactor"];
                    airDragFactor = airDrag.Exists
                        ? airDrag.AsDouble(1.0d)
                        : behavior["airDragFallingFactor"].AsDouble(1.0d);
                    break;
                }
            }

            // Sin passivephysics no se presupone una gravedad/arrastre ajenos al tipo.
            if (!hasPassivePhysics && !useFallbackWithoutPassivePhysics)
            {
                gravityFactor = 0d;
                airDragFactor = 0d;
            }

            double airDragValue = 1.0d - (1.0d - GlobalConstants.AirDragAlways) * airDragFactor;
            airDragValue = Math.Max(0.01d, Math.Min(1.0d, airDragValue));
            double dragStep = Math.Pow(airDragValue, 33.0d * timeStep / 60.0d);
            double gravityStep = GlobalConstants.GravityPerSecond * gravityFactor / 60.0d * timeStep;

            double unitVelocity = 1.0d;
            double gravityVelocity = 0.0d;
            double distanceCoefficient = 0.0d;
            double gravityOffset = 0.0d;
            double previousError = double.NaN;
            double previousCoefficient = 0.0d;
            double previousGravityOffset = 0.0d;
            double previousTicks = 0.0d;

            for (int i = 1; i <= maxFlightSteps; i++)
            {
                unitVelocity *= dragStep;
                distanceCoefficient += unitVelocity * timeStep;
                gravityVelocity = gravityVelocity * dragStep - gravityStep;
                gravityOffset += gravityVelocity * timeStep;

                double ticks = i * timeStep;
                double dx = targetPoint.X + targetMotion.X * ticks - origin.X;
                double dy = targetPoint.Y + targetMotion.Y * ticks - origin.Y;
                double dz = targetPoint.Z + targetMotion.Z * ticks - origin.Z;
                double horizontal = Math.Sqrt(dx * dx + dz * dz);
                if (horizontal < 0.0001d || distanceCoefficient < 0.0001d) continue;

                double requiredHorizontalSpeed = horizontal / distanceCoefficient;
                double requiredVerticalSpeed = (dy - gravityOffset) / distanceCoefficient;
                double requiredSpeed = Math.Sqrt(requiredHorizontalSpeed * requiredHorizontalSpeed
                    + requiredVerticalSpeed * requiredVerticalSpeed);
                double error = requiredSpeed - launchSpeed;

                if (!double.IsNaN(previousError) && previousError > 0.0d && error <= 0.0d)
                {
                    // Interpolar entre los dos pasos que encierran la velocidad de lanzamiento.
                    double denom = previousError - error;
                    double blend = denom <= 0.000001d ? 1.0d : previousError / denom;
                    blend = Math.Max(0.0d, Math.Min(1.0d, blend));
                    double solvedTicks = previousTicks + (ticks - previousTicks) * blend;
                    double solvedCoefficient = previousCoefficient
                        + (distanceCoefficient - previousCoefficient) * blend;
                    double solvedGravityOffset = previousGravityOffset
                        + (gravityOffset - previousGravityOffset) * blend;

                    dx = targetPoint.X + targetMotion.X * solvedTicks - origin.X;
                    dy = targetPoint.Y + targetMotion.Y * solvedTicks - origin.Y;
                    dz = targetPoint.Z + targetMotion.Z * solvedTicks - origin.Z;
                    horizontal = Math.Sqrt(dx * dx + dz * dz);
                    if (horizontal < 0.0001d || solvedCoefficient < 0.0001d) return false;

                    double vx = dx / solvedCoefficient;
                    double vy = (dy - solvedGravityOffset) / solvedCoefficient;
                    double vz = dz / solvedCoefficient;
                    double actualSpeed = Math.Sqrt(vx * vx + vy * vy + vz * vz);
                    if (actualSpeed < 0.0001d) return false;

                    // La normalización solo corrige la interpolación numérica; no altera
                    // ProjectileSpeed ni modifica la velocidad del proyectil vanilla.
                    double scale = launchSpeed / actualSpeed;
                    velocity = new Vec3d(vx * scale, vy * scale, vz * scale);
                    solvedFlightTicks = solvedTicks;
                    return true;
                }

                previousError = error;
                previousCoefficient = distanceCoefficient;
                previousGravityOffset = gravityOffset;
                previousTicks = ticks;
            }

            return false;
        }

        EntityProperties ResolveStoneProjectileType(CollectibleBehaviorThrowable throwable,
            out AssetLocation projectileAsset)
        {
            projectileAsset = null;
            if (throwable == null || sapi?.World == null
                || string.IsNullOrWhiteSpace(throwable.ThrownProjectileCode)) return null;

            try
            {
                projectileAsset = new AssetLocation(throwable.ThrownProjectileCode);
            }
            catch
            {
                projectileAsset = null;
                return null;
            }

            if (!stoneTrajectoryCacheResolved || stoneTrajectoryCacheCode == null
                || !stoneTrajectoryCacheCode.Equals(projectileAsset))
            {
                stoneTrajectoryCacheCode = projectileAsset;
                try { stoneTrajectoryCacheType = sapi.World.GetEntityType(projectileAsset); }
                catch { stoneTrajectoryCacheType = null; }
                stoneTrajectoryCacheResolved = true;
            }

            return stoneTrajectoryCacheType;
        }

        Vec3d GetStoneThrowableSpawnOrigin(Vec3d shooterFeet, double yaw,
            CollectibleBehaviorThrowable throwable)
        {
            if (shooterFeet == null || throwable == null) return null;
            // Coincide con EntityProjectile.GetProjectileDirection: BehindCopy(ForwardOffset)
            // más LocalEyePos/VerticalOffset y el desplazamiento lateral de la mano.
            double sinYaw = Math.Sin(yaw);
            double cosYaw = Math.Cos(yaw);
            return new Vec3d(
                shooterFeet.X + sinYaw * throwable.ForwardOffset + entity.LocalEyePos.X
                    - cosYaw * throwable.HorizontalOffset,
                shooterFeet.Y + entity.LocalEyePos.Y + throwable.VerticalOffset,
                shooterFeet.Z + cosYaw * throwable.ForwardOffset + entity.LocalEyePos.Z
                    + sinYaw * throwable.HorizontalOffset);
        }

        bool TrySolveStoneThrowableAim(Vec3d shooterFeet, Entity target,
            CollectibleBehaviorThrowable throwable, EntityProperties projectileType,
            double timeStep, int maxFlightSteps, out double solvedYaw, out double solvedPitch,
            out double solvedFlightTicks)
        {
            solvedYaw = 0d;
            solvedPitch = 0d;
            solvedFlightTicks = 0d;
            if (shooterFeet == null || target == null || !target.Alive || throwable == null
                || projectileType == null || throwable.ProjectileSpeed <= 0.001f
                || throwable.RandomThrowYaw) return false;

            Vec3d targetPoint = target.Pos.XYZ.Add(0, target.SelectionBox.Y2 * 0.55d, 0);
            double dx = targetPoint.X - shooterFeet.X;
            double dz = targetPoint.Z - shooterFeet.Z;
            if (dx * dx + dz * dz < 0.0001d) return false;

            double yaw = Math.Atan2(-dx, -dz);
            Vec3d solvedVelocity = null;
            // El origen vanilla depende del yaw por los offsets de avance y mano.
            // Iterar corrige esa pequeña dependencia sin cambiar la posición del NPC.
            // Se mantiene un número acotado de iteraciones porque esta validación también
            // puede ejecutarse durante la búsqueda de posiciones A*.
            for (int iteration = 0; iteration < 3; iteration++)
            {
                Vec3d projectileOrigin = GetStoneThrowableSpawnOrigin(shooterFeet, yaw, throwable);
                if (projectileOrigin == null
                    || !TrySolveProjectileVelocity(projectileOrigin, targetPoint, target.Pos.Motion,
                        throwable.ProjectileSpeed * StoneThrowLaunchForceMultiplier,
                        projectileType, timeStep, maxFlightSteps, 1.0d, 1.0d, false,
                        out solvedVelocity, out solvedFlightTicks))
                    return false;

                double speed = solvedVelocity.Length();
                if (speed <= 0.001d) return false;
                double nextYaw = Math.Atan2(-solvedVelocity.X, -solvedVelocity.Z);
                double yawDelta = Math.Abs(Math.Atan2(Math.Sin(nextYaw - yaw), Math.Cos(nextYaw - yaw)));
                yaw = nextYaw;
                if (yawDelta < 0.0001d) break;
            }

            // Afinar desde el origen correspondiente al yaw actualizado. Así el
            // pitch/tiempo estimado y el ángulo temporal de Throwable convergen con el
            // mismo offset vanilla de mano/avance, sin una búsqueda iterativa ilimitada.
            for (int refinement = 0; refinement < 2; refinement++)
            {
                Vec3d finalOrigin = GetStoneThrowableSpawnOrigin(shooterFeet, yaw, throwable);
                if (finalOrigin == null
                    || !TrySolveProjectileVelocity(finalOrigin, targetPoint, target.Pos.Motion,
                        throwable.ProjectileSpeed * StoneThrowLaunchForceMultiplier,
                        projectileType, timeStep, maxFlightSteps, 1.0d, 1.0d, false,
                        out solvedVelocity, out solvedFlightTicks))
                    return false;

                double finalSpeed = solvedVelocity.Length();
                if (finalSpeed <= 0.001d) return false;
                double correctedYaw = Math.Atan2(-solvedVelocity.X, -solvedVelocity.Z);
                solvedPitch = Math.Asin(Math.Max(-0.999999d,
                    Math.Min(0.999999d, solvedVelocity.Y / finalSpeed)));
                double yawDelta = Math.Abs(Math.Atan2(Math.Sin(correctedYaw - yaw),
                    Math.Cos(correctedYaw - yaw)));
                yaw = correctedYaw;
                if (yawDelta < 0.0001d) break;
            }

            solvedYaw = yaw;
            return solvedFlightTicks > 0d;
        }

        bool CanStoneTrajectoryReachFrom(Vec3d shooterFeet, Entity target)
        {
            if (target == null || !target.Alive || shooterFeet == null) return false;
            if (!IsCombatShotRangeValid(StoneShotDistance(shooterFeet, target), true,
                IsFlyingCombatTarget(target), GroundMeleeSwitchDistance)) return false;
            ItemSlot stoneSlot = FindStoneSlot();
            CollectibleBehaviorThrowable throwable = GetThrowableBehavior(stoneSlot?.Itemstack?.Collectible);
            if (throwable == null) return false;
            // Un objeto configurado con yaw aleatorio no admite apuntado dirigido: se
            // conserva su semántica vanilla y no se fuerza una falsa restricción balística.
            if (throwable.RandomThrowYaw) return true;
            // La línea de tiro puede tener un hostil interpuesto: el proyectil vanilla
            // impactará primero a ese interceptor, por lo que la validación balística
            // debe usar el mismo blanco efectivo que ReleaseStone.
            Vec3d aimPoint = target.Pos.XYZ.Add(0, target.SelectionBox.Y2 * 0.55d, 0);
            CombatLineOfSightResult lane = TraceCombatRayFrom(shooterFeet, target, aimPoint,
                out Entity hostileInterceptor);
            if (lane == CombatLineOfSightResult.Blocked) return false;
            Entity shotTarget = lane == CombatLineOfSightResult.HostileIntercepted
                && hostileInterceptor != null ? hostileInterceptor : target;

            EntityProperties projectileType = ResolveStoneProjectileType(throwable, out _);
            if (projectileType == null) return false;
            return TrySolveStoneThrowableAim(shooterFeet, shotTarget, throwable, projectileType,
                1.0d, 240, out _, out _, out _);
        }

        double NextGaussian()
        {
            double u1 = Math.Max(1e-12, rand.NextDouble());
            double u2 = rand.NextDouble();
            return Math.Sqrt(-2d * Math.Log(u1)) * Math.Cos(2d * Math.PI * u2);
        }

        void FireArrow(ItemSlot bowSlot, ItemSlot arrowSlot, Entity target, double distance,
            BlockPos combatSearchGuardCenter)
        {
            if (bowSlot?.Itemstack == null || arrowSlot?.Itemstack == null
                || target == null || !target.Alive)
            {
                CancelBowDraw();
                return;
            }

            Entity tacticalTarget = target;
            CombatLineOfSightResult shotLane = TraceCombatRayFrom(entity.Pos.XYZ, tacticalTarget,
                tacticalTarget.Pos.XYZ.Add(0, tacticalTarget.SelectionBox.Y2 * 0.55, 0),
                out Entity hostileShotInterceptor);
            if (shotLane == CombatLineOfSightResult.Blocked)
            {
                // La línea pudo cambiar mientras el compañero tensaba el arco. No
                // disparar a través de una pared/entidad no hostil que apareció después
                // de la última validación ni consumir la flecha: revaluar en el siguiente ciclo.
                CancelBowDraw();
                bowReloadTimer = 0.35f;
                LogCd("combat-bow-lane-blocked-before-release-" + tacticalTarget.EntityId, 3f,
                    "la línea de tiro se bloqueó durante el tensado; cancelo el disparo sin consumir munición ni atravesar el obstáculo");
                return;
            }
            Entity shotTarget = shotLane == CombatLineOfSightResult.HostileIntercepted
                && hostileShotInterceptor != null ? hostileShotInterceptor : tacticalTarget;

            ItemStack bowStack = bowSlot.Itemstack;
            ItemStack arrowPreview = arrowSlot.Itemstack;
            string material = null;
            if (arrowPreview.Collectible.Variant != null)
            {
                foreach (KeyValuePair<string, string> variant in arrowPreview.Collectible.Variant)
                {
                    if (string.Equals(variant.Key, "material", StringComparison.OrdinalIgnoreCase))
                    {
                        material = variant.Value;
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(material)) material = "flint";
            string arrowEntityCode = CompanionCompat.ArrowEntityCode(arrowPreview);
            if (string.IsNullOrWhiteSpace(arrowEntityCode)) arrowEntityCode = "arrow-" + material;
            EntityProperties arrowType = null;
            try { arrowType = sapi.World.GetEntityType(new AssetLocation(arrowEntityCode)); }
            catch (Exception ex) { Log("código de proyectil inválido " + arrowEntityCode + ": " + ex.Message); }
            if (arrowType == null)
            {
                Log("no existe la entidad de proyectil de la flecha " + arrowEntityCode + "; cancelo el disparo y mantengo la regla de distancia");
                CancelBowDraw();
                bowReloadTimer = BowReleaseCooldown;
                return;
            }

            Vec3d origin = entity.Pos.XYZ.Add(0, entity.LocalEyePos.Y, 0);
            Vec3d targetPoint = shotTarget.Pos.XYZ.Add(0, shotTarget.SelectionBox.Y2 * 0.55, 0);
            double launchSpeed = entity.Stats.GetBlended("bowDrawingStrength");
            if (launchSpeed <= 0.001) launchSpeed = 0.8;

            // Resolver la trayectoria con el arrastre y la gravedad del proyectil real.
            // No se aplica distancia máxima: si no existe solución física, no se consume
            // munición ni se fabrica un vector que ignore la caída vanilla.
            if (!TrySolveArrowVelocity(origin, targetPoint, shotTarget.Pos.Motion, launchSpeed,
                arrowType, out Vec3d velocity, out double solvedFlightTicks))
            {
                if (shotTarget.EntityId != tacticalTarget.EntityId)
                {
                    // La línea estaba interceptada por otro hostil, pero la distancia
                    // extrema/cercana no permite una trayectoria balística fiable hacia él.
                    // No convertirlo en fallo de ruta del objetivo táctico ni buscar otro
                    // flanco: conservar el foco y volver a evaluar tras el ciclo de recarga.
                    CancelBowDraw();
                    bowReloadTimer = BowReleaseCooldown;
                    LogCd("combat-bow-interceptor-no-trajectory-" + shotTarget.EntityId, 3f,
                        "un hostil intercepta la línea de tiro, pero no hay solución balística segura hacia él; conservo el objetivo táctico y reevalúo sin buscar otra ruta");
                    return;
                }
                RecordCombatLearningOutcome(DecisionLearningOutcome.PathUnavailable, target);
                bool flying = IsFlyingCombatTarget(target);
                bool flyingMeleeReachable = !flying
                    || IsMeleeReachableCombatTarget(target, entity.Pos.XYZ.DistanceTo(target.Pos.XYZ));
                if (flying && !flyingMeleeReachable)
                {
                    CacheTemporarilyUnengageableCombatTarget(target, 6000L, combatSearchGuardCenter);
                    LogCd("combat-bow-ballistic-unavailable-" + target.EntityId, 8f,
                        "no existe una trayectoria balística viable con la física del proyectil contra el objetivo volador; reintentaré más tarde");
                }
                else
                {
                    CacheTemporarilyUnengageableCombatTarget(target, 6000L, combatSearchGuardCenter);
                    if (IsGuardWorkProfile() && IsCurrentCombatTarget(target))
                        TraceCombatTargetLost("sin solución balística física; conservo la regla de arco a distancia y cedo el foco temporalmente");
                    LogCd("combat-bow-ballistic-unavailable-" + target.EntityId, 6f,
                        "el arco no tiene una trayectoria balística viable; no convierto un objetivo lejano en melee");
                }
                CancelBowDraw();
                bowReloadTimer = 0.35f;
                return;
            }

            Entity arrowEntity = sapi.World.ClassRegistry.CreateEntity(arrowType);
            IProjectile projectile = arrowEntity as IProjectile;
            if (arrowEntity == null || projectile == null)
            {
                Log("no se pudo crear el proyectil " + arrowEntityCode + "; cancelo el disparo y mantengo la regla de distancia");
                CancelBowDraw();
                bowReloadTimer = BowReleaseCooldown;
                return;
            }

            // Captura el contexto exacto de este disparo antes de consumir la flecha.
            // La red ajusta solo la dispersión angular; no modifica la fuerza ni la física.
            float[] aimFeatures = BuildBowAimLearningFeatures(shotTarget, origin,
                origin.DistanceTo(targetPoint), HasClearShotFrom(entity.Pos.XYZ, shotTarget),
                bowStack, arrowPreview);
            double angularSpread = GetLearnedBowAngularSpread(aimFeatures,
                out float aimConfidence, out float expectedAimRisk);

            ItemStack arrowStack = arrowSlot.TakeOut(1);
            arrowSlot.MarkDirty();
            if (arrowStack == null)
            {
                CancelBowDraw();
                return;
            }

            float damage = CompanionCompat.ProjectileDamage(bowStack.Collectible)
                + CompanionCompat.ProjectileDamage(arrowStack.Collectible);
            float breakChance = CompanionCompat.ArrowBreakChance(arrowStack);
            projectile.FiredBy = entity;
            projectile.Damage = damage;
            projectile.DamageTier = CompanionCompat.BowDamageTier(bowStack.Collectible);
            projectile.ProjectileStack = arrowStack;
            projectile.DropOnImpactChance = 1 - breakChance;
            projectile.IgnoreInvFrames = bowStack.Collectible.Attributes?["ignoreInvFrames"].AsBool(false) ?? false;
            projectile.WeaponStack = bowStack;

            // Ruido gaussiano continuo: no hay tirada binaria de acierto/fallo. La
            // dispersión se reduce conforme la red aprende de impactos atribuibles.
            double vx = velocity.X, vy = velocity.Y, vz = velocity.Z;
            double velocityLength = Math.Sqrt(vx * vx + vy * vy + vz * vz);
            if (velocityLength < 0.001) velocityLength = 0.001;
            double yaw = Math.Atan2(-vx, -vz);
            double pitch = Math.Asin(Math.Max(-0.99, Math.Min(0.99, vy / velocityLength)));
            double yawOffset = Math.Max(-2.5d * angularSpread,
                Math.Min(2.5d * angularSpread, NextGaussian() * angularSpread));
            double pitchOffset = Math.Max(-2.5d * angularSpread,
                Math.Min(2.5d * angularSpread, NextGaussian() * angularSpread));
            yaw += yawOffset;
            pitch += pitchOffset;
            double cosPitch = Math.Cos(pitch);
            velocity = new Vec3d(-cosPitch * Math.Sin(yaw) * velocityLength,
                Math.Sin(pitch) * velocityLength,
                -cosPitch * Math.Cos(yaw) * velocityLength);

            entity.Pos.Yaw = (float)yaw;
            arrowEntity.Pos.SetPosWithDimension(entity.Pos.BehindCopy(0.21).XYZ.Add(0, entity.LocalEyePos.Y, 0));
            arrowEntity.Pos.Motion.Set(velocity.X, velocity.Y, velocity.Z);
            arrowEntity.World = sapi.World;
            projectile.PreInitialize();

            sapi.World.PlaySoundAt(new AssetLocation("sounds/bow-release"), entity, null, false, 8f);
            sapi.World.SpawnPriorityEntity(arrowEntity);
            RegisterPendingBowAimShot(arrowEntity, shotTarget, aimFeatures, solvedFlightTicks);
            // El arma sí ejecutó la acción táctica Bow; Aim queda pendiente hasta atribuir
            // el impacto de este proyectil exacto.
            if (shotTarget.EntityId != tacticalTarget.EntityId)
                SetCombatLearningPending(shotTarget, DecisionLearningAction.Bow,
                    origin.DistanceTo(targetPoint), true);
            RecordCombatLearningOutcome(DecisionLearningOutcome.Success, shotTarget);
            bool bowWillBreak = bowStack.Collectible.GetMaxDurability(bowStack) > 0
                && bowStack.Collectible.GetRemainingDurability(bowStack) <= 1;
            bowStack.Collectible.DamageItem(sapi.World, entity, bowSlot);
            bowSlot.MarkDirty();
            if (bowWillBreak || bowSlot.Itemstack == null)
            {
                entity.Attributes.SetBool("companion:archery-bow-broken", true);
                SayArcheryOncePerGameDay("bow-broken", "msg-bow-broken");
            }

            CancelBowDraw();
            bowReloadTimer = BowReleaseCooldown;
            PlayOnce("bowhit", 0.55f);
            if (attackLogCd <= 0)
            {
                attackLogCd = 10f;
                Log("disparo a " + shotTarget.Code + "; dispersión="
                    + (angularSpread * 57.2957795d).ToString("0.00") + "°; confianza de puntería="
                    + aimConfidence.ToString("0.00") + "; riesgo estimado=" + expectedAimRisk.ToString("0.00"));
            }
        }

        const double StoneThrowAngularSpread = 0.085d;
        // Incremento exclusivo de la fuerza de lanzamiento de piedras del acompañante.
        // El mismo multiplicador alimenta la solución balística y el vector real tras
        // el SpawnProjectile vanilla para que la trayectoria calculada coincida con el vuelo.
        const double StoneThrowLaunchForceMultiplier = 1.30d;
        const float StoneThrowCooldown = 0.85f;

        CollectibleBehaviorThrowable GetThrowableBehavior(CollectibleObject collectible)
        {
            if (collectible?.CollectibleBehaviors == null) return null;
            foreach (CollectibleBehavior behavior in collectible.CollectibleBehaviors)
            {
                if (behavior is CollectibleBehaviorThrowable throwable) return throwable;
            }
            return null;
        }

        Entity FindNewThrowableProjectile(Vec3d origin, HashSet<long> previousProjectileIds,
            AssetLocation expectedProjectileCode)
        {
            if (origin == null || previousProjectileIds == null || expectedProjectileCode == null
                || sapi?.World == null) return null;
            Entity[] nearby = sapi.World.GetEntitiesAround(origin, 10f, 10f,
                candidate => candidate is IProjectile && !previousProjectileIds.Contains(candidate.EntityId));
            if (nearby == null || nearby.Length == 0) return null;

            Entity best = null;
            double bestDistance = double.MaxValue;
            foreach (Entity candidate in nearby)
            {
                if (candidate == null || candidate.Pos.Dimension != entity.Pos.Dimension
                    || candidate is not IProjectile projectile
                    || (candidate.Code != null && !candidate.Code.Equals(expectedProjectileCode))) continue;
                // CollectibleBehaviorThrowable asigna FiredBy antes de insertar el
                // proyectil. Exigir el lanzador exacto evita capturar piedras ajenas
                // durante un combate con varios NPC/proyectiles simultáneos.
                if (projectile.FiredBy == null || projectile.FiredBy.EntityId != entity.EntityId) continue;
                ItemStack projectileStack = projectile.ProjectileStack;
                if (projectileStack == null || !CompanionGear.IsThrowingStoneItem(projectileStack)) continue;
                double distance = origin.SquareDistanceTo(candidate.Pos.XYZ);
                if (distance < bestDistance)
                {
                    best = candidate;
                    bestDistance = distance;
                }
            }
            return best;
        }

        bool TryValidateStoneThrowable(CollectibleBehaviorThrowable throwable, Entity target,
            out AssetLocation declaredProjectileAsset, out EntityProperties declaredProjectileType)
        {
            declaredProjectileAsset = null;
            declaredProjectileType = null;
            if (throwable == null || target == null || sapi?.World == null) return false;

            string declaredProjectileCode = throwable.ThrownProjectileCode;
            try
            {
                if (!string.IsNullOrWhiteSpace(declaredProjectileCode))
                    declaredProjectileAsset = new AssetLocation(declaredProjectileCode);
            }
            catch (Exception ex)
            {
                LogCd("combat-stone-projectile-code-invalid-" + target.EntityId, 20f,
                    "la piedra declara un ThrownProjectileCode inválido (" + declaredProjectileCode
                    + "): " + ex.GetType().Name + "; conservo la munición");
                return false;
            }

            try
            {
                declaredProjectileType = ResolveStoneProjectileType(throwable, out AssetLocation resolvedAsset);
                if (resolvedAsset != null) declaredProjectileAsset = resolvedAsset;
            }
            catch (Exception ex)
            {
                LogCd("combat-stone-projectile-code-lookup-" + target.EntityId, 20f,
                    "no pude resolver el proyectil " + declaredProjectileCode + " ("
                    + ex.GetType().Name + "); conservo la munición");
                return false;
            }

            if (declaredProjectileType == null)
            {
                LogCd("combat-stone-projectile-type-missing-" + target.EntityId, 20f,
                    "CollectibleBehaviorThrowable declara ThrownProjectileCode='"
                    + (declaredProjectileCode ?? "") + "', pero ese tipo no está registrado; conservo la piedra");
                return false;
            }

            try
            {
                Entity projectileProbe = sapi.World.ClassRegistry.CreateEntity(declaredProjectileType);
                if (projectileProbe is IProjectile) return true;
                LogCd("combat-stone-projectile-not-interface-" + target.EntityId, 20f,
                    "el tipo " + declaredProjectileAsset + " declarado por la piedra no implementa IProjectile; conservo la munición");
            }
            catch (Exception ex)
            {
                LogCd("combat-stone-projectile-probe-failed-" + target.EntityId, 20f,
                    "no pude validar el tipo " + declaredProjectileAsset + " como IProjectile ("
                    + ex.GetType().Name + "); conservo la munición");
            }
            return false;
        }

        void TickStoneThrow(ItemSlot stoneSlot, Entity target, float dt)
        {
            if (stoneCharging && (target == null || target.EntityId != stoneChargeTargetEntityId
                || !ReferenceEquals(stoneSlot, stoneChargeSlot)
                || !ReferenceEquals(stoneSlot?.Itemstack, stoneChargeStack)))
            {
                CancelStoneCharge();
            }

            if (!stoneCharging)
            {
                BeginStoneCharge(stoneSlot, target);
                return;
            }

            long nowMs = sapi.World.ElapsedMilliseconds;
            stoneChargeLastTickMs = nowMs;
            if (!(entity is EntityAgent thrower) || stoneChargeThrowable == null
                || stoneChargeSlot?.Itemstack == null || !CompanionGear.IsThrowingStoneItem(stoneChargeSlot.Itemstack)
                || !ReferenceEquals(stoneChargeSlot.Itemstack, stoneChargeStack)
                || target == null || !target.Alive)
            {
                CancelStoneCharge();
                stoneThrowTimer = 0.25f;
                return;
            }

            double currentDistance = StoneShotDistance(entity.Pos.XYZ, target);
            if (!IsCombatShotRangeValid(currentDistance, true, IsFlyingCombatTarget(target), GroundMeleeSwitchDistance))
            {
                CancelStoneCharge();
                stoneThrowTimer = 0.25f;
                LogCd("combat-stone-charge-range-lost-" + target.EntityId, 3f,
                    "cancelo la carga manual: el objetivo entró en el margen melee; conservo la piedra");
                return;
            }

            CombatLineOfSightResult shotLane = TraceCombatRayFrom(entity.Pos.XYZ, target,
                target.Pos.XYZ.Add(0, target.SelectionBox.Y2 * 0.55, 0), out Entity _);
            if (shotLane == CombatLineOfSightResult.Blocked)
            {
                CancelStoneCharge();
                stoneThrowTimer = 0.25f;
                LogCd("combat-stone-charge-line-lost-" + target.EntityId, 3f,
                    "cancelo la carga manual porque se bloqueó la línea de lanzamiento; conservo la piedra");
                return;
            }

            stoneChargeElapsed = Math.Max(0f, (nowMs - stoneChargeStartedMs) / 1000f);
            if (!string.IsNullOrEmpty(stoneChargeAimAnimation)
                && !entity.AnimManager.IsAnimationActive(stoneChargeAimAnimation))
            {
                entity.AnimManager.StartAnimation(stoneChargeAimAnimation);
            }

            EnumHandling stepHandling = EnumHandling.PassThrough;
            bool keepHolding;
            try
            {
                keepHolding = stoneChargeThrowable.OnHeldInteractStep(stoneChargeElapsed,
                    stoneChargeSlot, thrower, null, null, ref stepHandling);
            }
            catch (Exception ex)
            {
                Log("falló OnHeldInteractStep de Throwable durante la carga de piedra: "
                    + ex.GetType().Name + ": " + ex.Message);
                CancelStoneCharge();
                stoneThrowTimer = StoneThrowCooldown;
                return;
            }

            UpdateStoneChargeAimAccuracy(stoneChargeSlot, thrower, dt, stoneChargeElapsed);
            if (!keepHolding)
            {
                CancelStoneCharge();
                stoneThrowTimer = StoneThrowCooldown;
                return;
            }

            // El tiempo proviene del propio Throwable; no comparte la duración de tensado del arco.
            if (stoneChargeElapsed + 0.0001f < Math.Max(0f, stoneChargeThrowable.WindupTimeSec))
                return;

            ReleaseStone(stoneChargeSlot, target, stoneChargeThrowable, thrower);
        }

        void BeginStoneCharge(ItemSlot stoneSlot, Entity target)
        {
            if (stoneSlot?.Itemstack == null || !CompanionGear.IsThrowingStoneItem(stoneSlot.Itemstack)
                || target == null || !target.Alive)
            {
                stoneThrowTimer = StoneThrowCooldown;
                return;
            }

            double currentDistance = StoneShotDistance(entity.Pos.XYZ, target);
            if (!IsCombatShotRangeValid(currentDistance, true, IsFlyingCombatTarget(target), GroundMeleeSwitchDistance))
            {
                stoneThrowTimer = 0.25f;
                return;
            }

            CombatLineOfSightResult shotLane = TraceCombatRayFrom(entity.Pos.XYZ, target,
                target.Pos.XYZ.Add(0, target.SelectionBox.Y2 * 0.55, 0), out Entity _);
            if (shotLane == CombatLineOfSightResult.Blocked)
            {
                stoneThrowTimer = 0.25f;
                return;
            }

            EntityAgent thrower = entity as EntityAgent;
            CollectibleBehaviorThrowable throwable = GetThrowableBehavior(stoneSlot.Itemstack.Collectible);
            if (thrower == null || throwable == null)
            {
                stoneThrowTimer = StoneThrowCooldown;
                LogCd("combat-stone-throwable-behavior-missing-" + target.EntityId, 20f,
                    "la piedra equipada no expone CollectibleBehaviorThrowable; conservo el objeto y no fabrico otro proyectil");
                return;
            }

            if (!TryValidateStoneThrowable(throwable, target, out AssetLocation declaredProjectileAsset,
                out _))
            {
                stoneThrowTimer = StoneThrowCooldown;
                return;
            }

            // Guardar el estado compartido de apuntado antes de iniciar la interacción.
            // La carga de la mano no reutiliza bowDrawing, bowDrawElapsed ni bowaim.
            stoneChargePreviousAiming = entity.Attributes.GetInt("aiming", 0);
            stoneChargePreviousAimingCancel = entity.Attributes.GetInt("aimingCancel", 0);
            stoneChargePreviousAimingAccuracy = entity.Attributes.GetFloat("aimingAccuracy", 0f);
            stoneChargePreviousRandPitch = entity.WatchedAttributes.GetDouble("aimingRandPitch", 1d);
            stoneChargePreviousRandYaw = entity.WatchedAttributes.GetDouble("aimingRandYaw", 1d);
            stoneChargeStateCaptured = true;
            stoneChargeUsesNativeAimBehavior = entity.GetBehavior<EntityBehaviorAimingAccuracy>() != null;
            stoneChargeMovingPenalty = 0f;
            stoneChargeSprintPenalty = 0f;
            stoneChargeFloatingPenalty = 0f;
            stoneChargeElapsed = 0f;
            stoneChargeStartedMs = sapi.World.ElapsedMilliseconds;
            stoneChargeLastTickMs = stoneChargeStartedMs;
            stoneChargeTargetEntityId = target.EntityId;
            stoneChargeSlot = stoneSlot;
            stoneChargeStack = stoneSlot.Itemstack;
            stoneChargeThrowable = throwable;
            stoneChargeProjectileAsset = declaredProjectileAsset;
            stoneChargeAimAnimation = throwable.AimAnimation;
            stoneCharging = true;

            try
            {
                // Forzar la transición 0 -> 1 para que EntityBehaviorAimingAccuracy
                // inicialice sus modificadores igual que una interacción vanilla nueva.
                entity.Attributes.SetInt("aiming", 0);
                entity.Attributes.SetInt("aimingCancel", 0);
                EnumHandHandling handHandling = EnumHandHandling.NotHandled;
                EnumHandling startHandling = EnumHandling.PassThrough;
                throwable.OnHeldInteractStart(stoneSlot, thrower, null, null, true,
                    ref handHandling, ref startHandling);
                if (handHandling != EnumHandHandling.PreventDefault)
                {
                    CancelStoneCharge();
                    stoneThrowTimer = 0.25f;
                    return;
                }

                // Las entidades companion que no incluyen EntityBehaviorAimingAccuracy
                // reciben la misma semilla aleatoria que ese comportamiento vanilla.
                if (!stoneChargeUsesNativeAimBehavior)
                {
                    entity.WatchedAttributes.SetDouble("aimingRandPitch", sapi.World.Rand.NextDouble() - 0.5d);
                    entity.WatchedAttributes.SetDouble("aimingRandYaw", sapi.World.Rand.NextDouble() - 0.5d);
                }

                LogCd("combat-stone-hand-charge-start-" + target.EntityId, 4f,
                    "inicio carga manual vanilla de piedra; WindupTimeSec="
                    + Math.Max(0f, throwable.WindupTimeSec).ToString("0.00")
                    + "; proyectil=" + declaredProjectileAsset);
            }
            catch (Exception ex)
            {
                Log("falló OnHeldInteractStart de Throwable al iniciar la carga de piedra: "
                    + ex.GetType().Name + ": " + ex.Message);
                CancelStoneCharge();
                stoneThrowTimer = StoneThrowCooldown;
            }
        }

        void UpdateStoneChargeAimAccuracy(ItemSlot stoneSlot, EntityAgent thrower, float dt, float secondsUsed)
        {
            // Si el NPC ya tiene el comportamiento vanilla, este actualiza aimingAccuracy
            // durante sus propios ticks y gestiona movimiento, sprint, flotación y daño.
            if (stoneChargeUsesNativeAimBehavior || stoneSlot?.Itemstack == null) return;

            float rangedAccuracy = Math.Max(0.001f, entity.Stats.GetBlended("rangedWeaponsAcc"));
            float itemSpeedMul = stoneSlot.Itemstack.ItemAttributes?["rangedWeaponsSpeedMul"].AsFloat(1f) ?? 1f;
            float aimSpeed = entity.Stats.GetBlended("rangedWeaponsSpeed") * itemSpeedMul;
            float maxVanillaAccuracy = Math.Min(1f - 0.075f / rangedAccuracy, 1f);
            float accuracy = GameMath.Clamp(secondsUsed * aimSpeed * 1.7f, 0f, maxVanillaAccuracy);
            if (secondsUsed >= 0.75f)
                accuracy += GameMath.Sin(secondsUsed * 8f) / 80f / Math.Max(1f, rangedAccuracy);

            float safeDt = Math.Max(0f, dt);
            if (thrower.Controls.TriesToMove)
                stoneChargeMovingPenalty = GameMath.Clamp(stoneChargeMovingPenalty + safeDt / 0.75f, 0f, 0.2f);
            else
                stoneChargeMovingPenalty = GameMath.Clamp(stoneChargeMovingPenalty - safeDt / 2f, 0f, 0.2f);

            if (thrower.Controls.TriesToMove && thrower.Controls.Sprint)
                stoneChargeSprintPenalty = GameMath.Clamp(stoneChargeSprintPenalty + safeDt / 0.75f, 0f, 0.3f);
            else
                stoneChargeSprintPenalty = GameMath.Clamp(stoneChargeSprintPenalty - safeDt / 2f, 0f, 0.3f);

            if (entity.Swimming && !entity.OnGround)
                stoneChargeFloatingPenalty = GameMath.Clamp(stoneChargeFloatingPenalty + safeDt / 0.75f, 0f, 0.2f);
            else
                stoneChargeFloatingPenalty = GameMath.Clamp(stoneChargeFloatingPenalty - safeDt / 2f, 0f, 0.2f);

            float divisor = Math.Max(1f, rangedAccuracy);
            accuracy -= (stoneChargeMovingPenalty + stoneChargeSprintPenalty
                + stoneChargeFloatingPenalty) / divisor;
            entity.Attributes.SetFloat("aimingAccuracy", accuracy);
        }

        void CancelStoneCharge()
        {
            if (!stoneCharging && !stoneChargeStateCaptured) return;

            CollectibleBehaviorThrowable throwable = stoneChargeThrowable
                ?? GetThrowableBehavior(stoneChargeStack?.Collectible);
            EntityAgent thrower = entity as EntityAgent;
            if (stoneCharging && throwable != null && thrower != null)
            {
                try
                {
                    EnumHandling cancelHandling = EnumHandling.PassThrough;
                    throwable.OnHeldInteractCancel(stoneChargeElapsed, stoneChargeSlot,
                        thrower, null, null, EnumItemUseCancelReason.Dropped, ref cancelHandling);
                }
                catch (Exception ex)
                {
                    Log("falló OnHeldInteractCancel de Throwable al cancelar piedra: "
                        + ex.GetType().Name + ": " + ex.Message);
                }
                try
                {
                    if (!string.IsNullOrEmpty(stoneChargeAimAnimation))
                        thrower.StopAnimation(stoneChargeAimAnimation);
                }
                catch { }
            }

            RestoreStoneChargeAttributes();
            ClearStoneChargeState();
        }

        void RestoreStoneChargeAttributes()
        {
            if (!stoneChargeStateCaptured || entity == null) return;
            entity.Attributes.SetInt("aiming", stoneChargePreviousAiming);
            entity.Attributes.SetInt("aimingCancel", stoneChargePreviousAimingCancel);
            entity.Attributes.SetFloat("aimingAccuracy", stoneChargePreviousAimingAccuracy);
            entity.WatchedAttributes.SetDouble("aimingRandPitch", stoneChargePreviousRandPitch);
            entity.WatchedAttributes.SetDouble("aimingRandYaw", stoneChargePreviousRandYaw);
        }

        void ClearStoneChargeState()
        {
            stoneCharging = false;
            stoneChargeStateCaptured = false;
            stoneChargeUsesNativeAimBehavior = false;
            stoneChargeElapsed = 0f;
            stoneChargeMovingPenalty = 0f;
            stoneChargeSprintPenalty = 0f;
            stoneChargeFloatingPenalty = 0f;
            stoneChargeTargetEntityId = 0L;
            stoneChargeLastTickMs = 0L;
            stoneChargeStartedMs = 0L;
            stoneChargeSlot = null;
            stoneChargeStack = null;
            stoneChargeThrowable = null;
            stoneChargeProjectileAsset = null;
            stoneChargeAimAnimation = null;
        }

        void ReleaseStone(ItemSlot stoneSlot, Entity target, CollectibleBehaviorThrowable throwable, EntityAgent thrower)
        {
            if (stoneSlot?.Itemstack == null || !ReferenceEquals(stoneSlot.Itemstack, stoneChargeStack)
                || target == null || !target.Alive)
            {
                CancelStoneCharge();
                stoneThrowTimer = 0.25f;
                return;
            }

            double currentDistance = StoneShotDistance(entity.Pos.XYZ, target);
            if (!IsCombatShotRangeValid(currentDistance, true, IsFlyingCombatTarget(target), GroundMeleeSwitchDistance))
            {
                CancelStoneCharge();
                stoneThrowTimer = 0.25f;
                return;
            }

            CombatLineOfSightResult shotLane = TraceCombatRayFrom(entity.Pos.XYZ, target,
                target.Pos.XYZ.Add(0, target.SelectionBox.Y2 * 0.55, 0), out Entity hostileInterceptor);
            if (shotLane == CombatLineOfSightResult.Blocked)
            {
                CancelStoneCharge();
                stoneThrowTimer = 0.25f;
                return;
            }

            Entity shotTarget = shotLane == CombatLineOfSightResult.HostileIntercepted
                && hostileInterceptor != null ? hostileInterceptor : target;
            if (!TryValidateStoneThrowable(throwable, target, out AssetLocation declaredProjectileAsset,
                out EntityProperties declaredProjectileType)
                || stoneChargeProjectileAsset == null
                || !stoneChargeProjectileAsset.Equals(declaredProjectileAsset))
            {
                CancelStoneCharge();
                stoneThrowTimer = StoneThrowCooldown;
                return;
            }

            Vec3d origin = entity.Pos.XYZ.Add(0, entity.LocalEyePos.Y, 0);
            Vec3d targetPoint = shotTarget.Pos.XYZ.Add(0, shotTarget.SelectionBox.Y2 * 0.55, 0);
            double dx = targetPoint.X - origin.X;
            double dy = targetPoint.Y - origin.Y;
            double dz = targetPoint.Z - origin.Z;
            double horizontalDistance = Math.Sqrt(dx * dx + dz * dz);
            double directDistance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (directDistance <= 0.001d)
            {
                CancelStoneCharge();
                stoneThrowTimer = StoneThrowCooldown;
                return;
            }

            ItemStack stonePreview = stoneSlot.Itemstack.Clone();
            float[] aimFeatures = BuildBowAimLearningFeatures(shotTarget, origin,
                origin.DistanceTo(targetPoint), HasClearShotFrom(entity.Pos.XYZ, shotTarget),
                null, stonePreview, true);
            double angularSpread = GetLearnedBowAngularSpread(aimFeatures,
                out float aimConfidence, out float expectedAimRisk, StoneThrowAngularSpread);

            // Capturar los proyectiles existentes inmediatamente antes del Stop: el nuevo
            // Throwable debe identificarse por id, código, lanzador y stack propios.
            var previousProjectileIds = new HashSet<long>();
            Entity[] previousProjectiles = sapi.World.GetEntitiesAround(origin, 10f, 10f,
                candidate => candidate is IProjectile);
            if (previousProjectiles != null)
                foreach (Entity previous in previousProjectiles)
                    if (previous != null) previousProjectileIds.Add(previous.EntityId);

            double ballisticYaw = Math.Atan2(-dx, -dz);
            double ballisticPitch = horizontalDistance <= 0.001d
                ? (double)entity.Pos.Pitch
                : Math.Atan2(dy, horizontalDistance);
            double solvedFlightTicks = 0d;
            bool ballisticAimSolved = false;
            if (!throwable.RandomThrowYaw)
            {
                ballisticAimSolved = TrySolveStoneThrowableAim(entity.Pos.XYZ, shotTarget,
                    throwable, declaredProjectileType, 0.1d, 3600,
                    out ballisticYaw, out ballisticPitch, out solvedFlightTicks);
                if (!ballisticAimSolved)
                {
                    CancelStoneCharge();
                    stoneThrowTimer = 0.55f;
                    LogCd("combat-stone-no-ballistic-arc-" + shotTarget.EntityId, 5f,
                        "no existe una trayectoria física para esta posición con ProjectileSpeed="
                        + throwable.ProjectileSpeed.ToString("0.000")
                        + "; no consumo la piedra y dejo que la búsqueda A* pruebe una posición de lanzamiento alcanzable");
                    return;
                }
            }

            float previousYaw = entity.Pos.Yaw;
            float previousPitch = entity.Pos.Pitch;
            int stackBefore = stoneSlot.Itemstack.StackSize;
            Entity spawnedProjectile = null;
            bool stopCompleted = false;
            float appliedAimAccuracy = entity.Attributes.GetFloat("aimingAccuracy", 0f);
            try
            {
                // EntityProjectile.GetProjectileDirection usa -sin(yaw), -cos(yaw)
                // y +sin(pitch). La orientación temporal solo dura durante OnHeldInteractStop;
                // el cuerpo conserva la orientación visual de la animación hacia el objetivo.
                entity.Pos.Yaw = (float)ballisticYaw;
                entity.Pos.Pitch = (float)ballisticPitch;
                EnumHandling stopHandling = EnumHandling.PassThrough;
                throwable.OnHeldInteractStop(stoneChargeElapsed, stoneSlot, thrower,
                    null, null, ref stopHandling);
                stopCompleted = true;
                spawnedProjectile = FindNewThrowableProjectile(origin, previousProjectileIds,
                    declaredProjectileAsset);
            }
            catch (Exception ex)
            {
                Log("falló OnHeldInteractStop de Throwable al lanzar piedra: "
                    + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                entity.Pos.Yaw = previousYaw;
                entity.Pos.Pitch = previousPitch;
                if (stopCompleted)
                {
                    if (!string.IsNullOrEmpty(stoneChargeAimAnimation))
                    {
                        try { thrower.StopAnimation(stoneChargeAimAnimation); } catch { }
                    }
                    RestoreStoneChargeAttributes();
                    ClearStoneChargeState();
                }
                else
                {
                    CancelStoneCharge();
                }
            }

            if (spawnedProjectile is not IProjectile projectile)
            {
                stoneThrowTimer = StoneThrowCooldown;
                int stackAfter = stoneSlot.Itemstack?.StackSize ?? 0;
                LogCd("combat-stone-vanilla-throw-no-projectile-" + target.EntityId, 8f,
                    "Throwable completó " + (stopCompleted ? "Stop" : "no pudo completar Stop")
                    + " pero no apareció el IProjectile " + declaredProjectileAsset
                    + "; piedras antes/después=" + stackBefore + "/" + stackAfter
                    + "; no creo un proyectil sustituto ni atribuyo un impacto falso");
                SetHeld(stoneSlot.Itemstack);
                return;
            }

            if (projectile.FiredBy == null)
                projectile.FiredBy = entity;
            else if (projectile.FiredBy.EntityId != entity.EntityId)
            {
                stoneThrowTimer = StoneThrowCooldown;
                LogCd("combat-stone-projectile-owner-mismatch-" + spawnedProjectile.EntityId, 20f,
                    "el proyectil vanilla apareció con otro FiredBy; no lo atribuyo ni entreno la puntería de este acompañante");
                SetHeld(stoneSlot.Itemstack);
                return;
            }

            // Throwable vanilla crea el proyectil, aplica dispersión/offsets y conserva
            // sonido, animación, consumo y colisiones. Aplicamos el aumento solo al vector
            // inicial de ESTA piedra ya creada: nunca se modifica el collectible compartido,
            // otros jugadores/NPCs ni la física pasiva posterior.
            Vec3d projectileMotion = spawnedProjectile.Pos.Motion;
            double vanillaSpeed = projectileMotion.Length();
            if (vanillaSpeed > 0.001d)
            {
                projectileMotion.X *= StoneThrowLaunchForceMultiplier;
                projectileMotion.Y *= StoneThrowLaunchForceMultiplier;
                projectileMotion.Z *= StoneThrowLaunchForceMultiplier;
            }
            double effectiveLaunchSpeed = projectileMotion.Length();
            // El tiempo de atribución refleja la solución física calculada con la fuerza
            // aumentada, no la distancia recta dividida por la velocidad inicial.
            double flightTicks = solvedFlightTicks > 0d
                ? solvedFlightTicks
                : Math.Max(1d, directDistance / Math.Max(0.05d, effectiveLaunchSpeed));
            RegisterPendingBowAimShot(spawnedProjectile, shotTarget, aimFeatures, flightTicks, false);
            SetCombatLearningPending(shotTarget, DecisionLearningAction.Ranged,
                origin.DistanceTo(targetPoint), true);
            RecordCombatLearningOutcome(DecisionLearningOutcome.Success, shotTarget);

            stoneThrowTimer = StoneThrowCooldown;
            SetHeld(stoneSlot.Itemstack);
            if (attackLogCd <= 0)
            {
                attackLogCd = 8f;
                Log("lancé una piedra vanilla a " + shotTarget.Code + "; alcance="
                    + currentDistance.ToString("0.0") + "; velocidad base="
                    + vanillaSpeed.ToString("0.000") + "; velocidad de salida="
                    + effectiveLaunchSpeed.ToString("0.000") + " (+30% fuerza)"
                    + "; puntería al soltar="
                    + appliedAimAccuracy.ToString("0.000")
                    + (ballisticAimSolved ? "; inclinación balística="
                        + (ballisticPitch * 57.2957795d).ToString("0.00") + "°; vuelo previsto="
                        + solvedFlightTicks.ToString("0.0") + " ticks" : "; trayectoria vanilla aleatoria")
                    + "; dispersión aprendida prevista="
                    + (angularSpread * 57.2957795d).ToString("0.00") + "°; confianza de puntería="
                    + aimConfidence.ToString("0.00") + "; riesgo estimado=" + expectedAimRisk.ToString("0.00"));
            }
        }

        bool IsHostile(Entity e)
        {
            if (e == null || !e.Alive || e is IProjectile || e.Code == null)
                return false;

            // Los jugadores siguen excluidos por defecto. Solo entran en la lista de
            // objetivos si este compañero concreto registró que ese jugador dañó a su dueño.
            bool retaliatoryHostile = comp?.IsRetaliatoryHostile(e) == true;
            if (e is EntityPlayer && !retaliatoryHostile) return false;

            // IsCreature filtra props y proyectiles, pero varios mods implementan sus
            // NPC/agentes hostiles como Entity viva sin activar esa bandera. Una regla
            // explícita de companionsmod-hostiles.json debe prevalecer sobre esa
            // clasificación incompleta de terceros; IsHostileCode ya aplica las
            // excepciones neverHostile y retaliatoryWhenAttacked antes de aceptarlos.
            bool hostileByConfiguredCode = CompanionHostiles.IsHostileCode(e.Code);
            bool explicitlyConfiguredNonCreature = !e.IsCreature
                && CompanionHostiles.IsExplicitHostileCode(e.Code);
            if (!e.IsCreature && !explicitlyConfiguredNonCreature && !retaliatoryHostile)
                return false;

            // Lista unificada: reglas JSON (config/companionsmod-hostiles) + respaldo vanilla.
            // Los prefijos vanilla solo valen para criaturas; los NPC no-creature deben
            // estar incluidos expresamente en JSON para no confundir proyectiles Bowtorn.
            return hostileByConfiguredCode || explicitlyConfiguredNonCreature || retaliatoryHostile;
        }

        // =====================================================================
        // Huir (todos menos el guardián)
        // =====================================================================
        bool ShouldIgnoreUndergroundHostileForWork(Entity hostile)
        {
            if (hostile == null || comp == null || !comp.IsHired
                || comp.Order != CompanionOrder.Work
                || (comp.Role != CompanionRole.Harvester && comp.Role != CompanionRole.Lumberjack))
                return false;

            // Cosechador y Leñador no deben abandonar una profesión por criaturas
            // que están bajo la superficie y no pueden alcanzar desde su zona de trabajo.
            try { return IsUndergroundHostile(hostile); }
            catch { return false; }
        }

        bool ShouldFleeRecollectionDefenseThreat(Entity foe)
        {
            if (foe == null) return false;
            if (FindWeaponSlot()?.Itemstack == null) return true;
            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            if (health != null && health.MaxHealth > 0
                && health.Health / health.MaxHealth <= 0.55f) return true;

            int closeHostileCount = CountHostilesWithin(entity.Pos.XYZ, 6.0, 5f);

            if (guardThreatEvaluationTargetEntityId != foe.EntityId
                || guardThreatEvaluationCooldown <= 0f)
            {
                guardThreatEvaluationTargetEntityId = foe.EntityId;
                cachedGuardThreatOutmatches = ShouldRetreatFromHostile(foe, out cachedGuardThreatReason);
                guardThreatEvaluationCooldown = 0.35f;
            }
            float healthFraction = health != null && health.MaxHealth > 0f
                ? health.Health / health.MaxHealth : 1f;
            bool supportedSmallGroup = closeHostileCount <= MaxHostilesWithCombatSupport
                && closeHostileCount >= 1
                && healthFraction > HealthRetreatStart
                && HasNearbyCombatSupportPartner(14f);
            if (cachedGuardThreatOutmatches && !supportedSmallGroup) return true;
            return ShouldRetreatFromHostileGroup(foe, closeHostileCount, out _);
        }

        bool TryFlee(float dt, Entity preferredThreat = null, bool preserveWorkState = false)
        {
            if (sleeping) return false;
            bool stormFleeSuppressed = temporalStormSafetyActive && !temporalStormFallbackDefenseActive;
            if (stormFleeSuppressed)
            {
                // Ningún caller puede convertir la protección de tormenta en una huida.
                // StormSafety mantiene el ancla segura (dueño, hogar, cama o posición local) y
                // TryFight atiende la amenaza usando el motor de combate común.
                if (fleeing)
                {
                    CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                        DecisionLearningOutcome.Interrupted);
                    fleeing = false;
                    fleeTimer = 0f;
                    fleeThreatEntityId = 0L;
                }
                damageResponseFleeActive = false;
                return false;
            }

            bool recollectionDefense = IsWorkCloseDefenseProfile();
            if (recollectionDefense)
            {
                recollectionDefenseFleeHoldTimer = Math.Max(0f, recollectionDefenseFleeHoldTimer - dt);
                recollectionDefenseRetreatCooldown = Math.Max(0f, recollectionDefenseRetreatCooldown - dt);
                long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
                if (recollectionDefenseRetreatUnavailableUntilMs > 0L
                    && nowMs >= recollectionDefenseRetreatUnavailableUntilMs)
                    recollectionDefenseRetreatUnavailableUntilMs = 0L;
            }
            else
            {
                recollectionDefenseFleeHoldTimer = 0f;
                recollectionDefenseRetreatCooldown = 0f;
                recollectionDefenseRetreatUnavailableUntilMs = 0L;
            }
            // Defensa cercana: no huir por detecciones lejanas. TryFight controla
            // primero la burbuja de 6 bloques; la huida solo se concede dentro de ella
            // cuando falta un arma, hay varios hostiles o la amenaza supera el equipo.
            float fleeDetectionRadius = recollectionDefense ? 6f : 14f;
            Entity foe = preferredThreat != null && IsHostile(preferredThreat)
                && preferredThreat.Pos.Dimension == entity.Pos.Dimension
                ? preferredThreat : null;
            // Durante la tormenta, una amenaza situada junto al dueño pero todavía
            // lejos del compañero no debe disparar una huida en dirección contraria
            // al refugio. Solo se considera una amenaza realmente local al NPC.
            const double stormLocalThreatDistance = 8d;
            if (stormFleeSuppressed && foe != null
                && foe.Pos.XYZ.DistanceTo(entity.Pos.XYZ) > stormLocalThreatDistance)
                foe = null;

            if (foe == null && stormFleeSuppressed)
            {
                Entity owner = (sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer)?.Entity;
                if (owner != null && owner.Pos.Dimension == entity.Pos.Dimension
                    && entity.Pos.XYZ.DistanceTo(owner.Pos.XYZ) <= 30d)
                {
                    Entity ownerThreat = sapi.World.GetNearestEntity(owner.Pos.XYZ, 12f, 6f,
                        e => IsHostile(e) && (stormFleeSuppressed || !ShouldIgnoreUndergroundHostileForWork(e)));
                    if (ownerThreat != null
                        && ownerThreat.Pos.XYZ.DistanceTo(entity.Pos.XYZ) <= stormLocalThreatDistance)
                        foe = ownerThreat;
                }
            }
            if (foe == null)
            {
                foe = sapi.World.GetNearestEntity(entity.Pos.XYZ, fleeDetectionRadius,
                    recollectionDefense ? 5f : 6f,
                    e => IsHostile(e) && (stormFleeSuppressed || !ShouldIgnoreUndergroundHostileForWork(e)));
                if (stormFleeSuppressed && foe != null
                    && foe.Pos.XYZ.DistanceTo(entity.Pos.XYZ) > stormLocalThreatDistance)
                    foe = null;
            }

            // Una respuesta de daño puede prolongar la retirada hasta 25 bloques, pero
            // solo mientras siga presente un atacante real de la memoria reciente. No
            // mantener Flee por cualquier hostil ajeno/inaccesible que nunca causó daño.
            if (foe == null && (preserveWorkState || damageResponseFleeActive))
                foe = FindNearestRecentDamageThreatForDefense();

            // El aprendizaje solo puede adelantar la detección de huida unos cuatro
            // bloques. Nunca reduce los radios originales ni altera la defensa cercana.
            if (foe == null && !recollectionDefense && !stormFleeSuppressed
                && sapi?.World != null)
            {
                Entity extendedThreat = sapi.World.GetNearestEntity(entity.Pos.XYZ,
                    fleeDetectionRadius + 4f, 6f,
                    e => IsHostile(e) && !ShouldIgnoreUndergroundHostileForWork(e));
                if (extendedThreat != null
                    && extendedThreat.Pos.XYZ.DistanceTo(entity.Pos.XYZ) > fleeDetectionRadius
                    && TryGetSurvivalRisk(DecisionLearningAction.Flee, extendedThreat, null, false,
                        out float fleeRisk, out float fleeConfidence)
                    && fleeConfidence >= 0.25f && fleeRisk <= 0.32f)
                {
                    foe = extendedThreat;
                    LogCd("survival-neural-early-flee", 12f,
                        "aprendizaje de supervivencia recomienda anticipar la huida; riesgo previsto="
                        + fleeRisk.ToString("0.00") + "; confianza=" + fleeConfidence.ToString("0.00"));
                }
            }
            // Si la única amenaza registrada está lejos de nosotros, cancelar la huida
            // genérica y devolver el control al protocolo de tormenta para continuar
            // la ruta hacia el dueño. No conservar el destino de superficie anterior.
            if (stormFleeSuppressed && foe == null)
            {
                fleeTimer = 0f;
                if (fleeing)
                {
                    fleeing = false;
                    CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                        DecisionLearningOutcome.Interrupted);
                    StopNav();
                    LogCd("storm-flee-remote-cancel", 5f,
                        "la amenaza ya no está en mi radio inmediato; cancelo la huida y vuelvo a buscar al dueño");
                }
                if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.Flee)
                    TaskCoordinatorComplete(AutonomyIntent.Flee,
                        "amenaza fuera del radio inmediato; reanudo el regreso al ancla segura durante la tormenta");
                return false;
            }
            bool localRetreatUnavailable = recollectionDefense && !stormFleeSuppressed
                && recollectionDefenseRetreatUnavailableUntilMs > (sapi?.World?.ElapsedMilliseconds ?? 0L);
            if (recollectionDefense && !stormFleeSuppressed
                && !recollectionDefenseFleeRequested && fleeTimer <= 0f
                && !localRetreatUnavailable && ShouldFleeRecollectionDefenseThreat(foe))
            {
                recollectionDefenseFleeRequested = true;
                recollectionDefenseFleeHoldTimer = Math.Max(recollectionDefenseFleeHoldTimer, 2.25f);
            }
            if (recollectionDefense && !stormFleeSuppressed
                && !recollectionDefenseFleeRequested && fleeTimer <= 0f)
                foe = null; // No huir por una detección que la defensa puede asumir.
            if (foe != null) fleeThreatEntityId = foe.EntityId;
            else if (!fleeing && fleeTimer <= 0f) fleeThreatEntityId = 0;
            bool fleeRequired = foe != null || fleeTimer > 0f;
            if (!fleeRequired)
            {
                fleeThreatEntityId = 0;
                if (recollectionDefense)
                    recollectionDefenseFleeHoldTimer = 0f;
                if (fleeing)
                {
                    fleeing = false;
                    recollectionDefenseFleeRequested = false;
                    StopNav(); // cancelar el destino de huida antes de reanudar trabajo/seguimiento
                    CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                        DecisionLearningOutcome.Success);
                    Log("amenaza alejada; recupero mi orden anterior");
                }
                else if (recollectionDefense)
                {
                    recollectionDefenseFleeRequested = false;
                }
                damageResponseFleeActive = false;
                if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.Flee)
                    TaskCoordinatorComplete(AutonomyIntent.Flee, "amenaza alejada; puede reanudarse la tarea suspendida");
                CompleteDamageResponseLearningIfClear();
                return false;
            }
            bool damageTriggeredResponse = preserveWorkState || damageResponseCombatActive
                || damageResponseFleeActive;
            if (comp?.IsHired == true)
            {
                string fleeReason = damageTriggeredResponse
                    ? "daño hostil confirmado; interrumpir el trabajo y retirarse"
                    : "hostil próximo; iniciar/continuar huida";
                bool transferred = damageTriggeredResponse
                    && TaskCoordinatorTransferCombatToFlee(fleeReason);
                if (!transferred && !TaskCoordinatorTryClaim(AutonomyIntent.Flee, fleeReason)) return false;
                RecordAutonomyIntent(AutonomyIntent.Flee);
            }
            if (damageTriggeredResponse)
            {
                damageResponseFleeActive = true;
                damageResponseCombatActive = false;
                BeginDamageResponseLearning(preferredThreat ?? FindNearestRecentDamageThreatForDefense());
            }
            // El temporizador solo se refresca después de que el coordinador conceda
            // la huida; una tarea de mayor prioridad no debe mutar su estado de peligro.
            if (foe != null) fleeTimer = 5f;
            fleeTimer -= dt;

            if (!fleeing)
            {
                if (temporalStormSafetyActive)
                {
                    // La huida es temporal y está subordinada al protocolo de tormenta:
                    // no borrar la veta/árbol/cadáver que la profesión deberá reanudar.
                    if (depPhase != DepPhase.Approach) AbortDeposit();
                    SetHeld(null);
                    StopNav();
                }
                else if (damageResponseFleeActive)
                {
                    // Interrupción defensiva por daño: suspender navegación/equipo, pero
                    // conservar el estado real de todos los módulos para reanudarlos.
                    SetHeld(null);
                    StopNav();
                    Log("suspendo temporalmente el módulo de trabajo por daño hostil; conservaré su objetivo y progreso durante la retirada");
                }
                else if (!SuspendSkinForPriorityInterruption("huida táctica"))
                {
                    CaptureGrassWorkReturnAfterFlee();
                    ResetJob();
                }
                fleeing = true;
                BeginSurvivalLearningObservation(DecisionLearningAction.Flee, foe);
                SetHeld(null);
                Log("hostil detectado; huyo");
            }

            if (foe != null && (!navigating || foe.Pos.XYZ.DistanceTo(entity.Pos.XYZ) < 7))
            {
                if (recollectionDefense && !stormFleeSuppressed)
                {
                    if (!navigating || recollectionDefenseRetreatCooldown <= 0f)
                    {
                        if (!TryRunAwayFromRecollectionThreat(foe))
                        {
                            // No convertir un fallo de A* en una huida perpetua sin
                            // movimiento. Durante un margen corto permite defenderse;
                            // se volverá a probar la retirada cuando venza el plazo.
                            recollectionDefenseRetreatUnavailableUntilMs =
                                (sapi?.World?.ElapsedMilliseconds ?? 0L) + 6000L;
                            recollectionDefenseFleeHoldTimer = 0f;
                            recollectionDefenseFleeRequested = false;
                            fleeing = false;
                            fleeTimer = 0f;
                            fleeThreatEntityId = 0L;
                            CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                                DecisionLearningOutcome.ExecutionFailure, 0.65f);
                            StopNav();
                            if (damageResponseFleeActive && coordinatedTaskOwner == AutonomyIntent.Flee)
                            {
                                // Sin una salida navegable, el perfil de defensa laboral vuelve a combatir
                                // cercana. El coordinador transfiere Flee→Combat sin reanudar
                                // ni retirar de la pila el módulo de trabajo suspendido.
                                damageResponseFleeActive = false;
                                damageResponseCombatActive = true;
                                TaskCoordinatorTransferFleeToCombat(
                                    "no existe ruta local de retirada; mantengo defensa cercana hasta despejar la amenaza");
                                LogCd("damage-response-no-retreat-route", 4f,
                                    "no hay ruta local de retirada; vuelvo a defensa cercana y mantengo el trabajo suspendido");
                            }
                            else if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.Flee)
                                TaskCoordinatorComplete(AutonomyIntent.Flee,
                                    "no hay ruta local de retirada; cedo temporalmente el turno para defenderme");
                            LogCd("recollection-local-retreat-unavailable", 4f,
                                "no encontré una retirada local con ruta confirmada; dejo de insistir en destinos exteriores y me preparo para defenderme");
                            return true;
                        }
                    }
                }
                else
                {
                    RunAwayFrom(foe);
                }
            }
            return true;
        }

        bool TryRunAwayFromRecollectionThreat(Entity foe)
        {
            if (foe == null || !IsHostile(foe) || entity?.Pos == null) return false;

            Vec3d position = entity.Pos.XYZ;
            double awayX = position.X - foe.Pos.X;
            double awayZ = position.Z - foe.Pos.Z;
            double awayLength = Math.Sqrt(awayX * awayX + awayZ * awayZ);
            if (awayLength < 0.1)
            {
                awayX = 1.0;
                awayZ = 0.0;
                awayLength = 1.0;
            }
            awayX /= awayLength;
            awayZ /= awayLength;

            // Buscar una casilla de retirada cerca del compañero y a su altura actual.
            // Nunca usar GetTerrainMapheightAt: ese mapa puede devolver la superficie
            // exterior (p. ej. y=108) cuando el NPC está realmente en otro nivel (y=111).
            PrepNav();
            int baseY = (int)Math.Floor(position.Y + 0.05);
            double currentThreatDistance = position.DistanceTo(foe.Pos.XYZ);
            double[] angles = { 0.0, Math.PI / 4.0, -Math.PI / 4.0,
                Math.PI / 2.0, -Math.PI / 2.0, 3.0 * Math.PI / 4.0,
                -3.0 * Math.PI / 4.0, Math.PI };
            double[] distances = { 3.5, 5.0 };
            var candidates = new List<(Vec3d stand, double score, float[] features,
                double baseScore, double learnedPenalty)>();
            bool learnedFleeSelection = HasDecisionLearningExperience(
                DecisionLearningDomain.Combat, DecisionLearningAction.Flee);
            Vec3d bestUnlearnedStand = null;
            double bestUnlearnedScore = double.MaxValue;
            double bestUnlearnedPenalty = 0d;

            foreach (double distance in distances)
            foreach (double angle in angles)
            {
                double cos = Math.Cos(angle), sin = Math.Sin(angle);
                double dirX = awayX * cos - awayZ * sin;
                double dirZ = awayX * sin + awayZ * cos;
                int x = (int)Math.Floor(position.X + dirX * distance);
                int z = (int)Math.Floor(position.Z + dirZ * distance);

                for (int yOffset = -1; yOffset <= 1; yOffset++)
                {
                    if (!TryStand(x, baseY + yOffset, z,
                        out double surface, out BlockPos door, out bool ladder)) continue;
                    if (door != null || ladder || Math.Abs(surface - position.Y) > 1.25) continue;

                    Vec3d stand = new Vec3d(x + 0.5, surface, z + 0.5);
                    double travelDistance = stand.DistanceTo(position);
                    double threatDistance = stand.DistanceTo(foe.Pos.XYZ);
                    if (travelDistance < 1.75 || travelDistance > 6.5
                        || threatDistance < currentThreatDistance + 1.0) continue;

                    bool duplicate = false;
                    foreach (var prior in candidates)
                    {
                        if (prior.stand.DistanceTo(stand) < 0.75) { duplicate = true; break; }
                    }
                    if (duplicate) continue;

                    // Prefer a nearby retreat candidate that opens distance from the enemy without
                    // forcing a long detour or a change of floor. Antes de tener muestras
                    // balanceadas no construir vectores ni consultar el mapa por cada stand.
                    float[] learningFeatures = learnedFleeSelection
                        ? BuildCombatPositionLearningFeatures(foe, DecisionLearningAction.Flee,
                            stand, threatDistance, true)
                        : null;
                    double baseScore = travelDistance * 0.65
                        - (threatDistance - currentThreatDistance) * 2.2
                        + Math.Abs(surface - position.Y) * 1.5;
                    double learnedPenalty = learnedFleeSelection
                        ? GetLearnedRiskPenalty(learningFeatures, 1.25d) : 0d;
                    if (baseScore < bestUnlearnedScore)
                    {
                        bestUnlearnedScore = baseScore;
                        bestUnlearnedStand = stand;
                        bestUnlearnedPenalty = learnedPenalty;
                    }
                    double score = baseScore + learnedPenalty;
                    candidates.Add((stand, score, learningFeatures, baseScore, learnedPenalty));
                }
            }

            candidates.Sort((a, b) => a.score.CompareTo(b.score));
            int tested = 0;
            foreach (var candidate in candidates)
            {
                if (tested++ >= 4) break;
                List<PathStep> route = FindPath(position, candidate.stand, 0.8, 1800);
                float[] learningFeatures = candidate.features ?? BuildCombatPositionLearningFeatures(
                    foe, DecisionLearningAction.Flee, candidate.stand,
                    candidate.stand.DistanceTo(foe.Pos.XYZ), true);
                if (route == null || route.Count == 0)
                {
                    RecordDecisionOutcome(learningFeatures, DecisionLearningOutcome.PathUnavailable);
                    continue;
                }

                bool neuralReversedRetreatRanking = learnedFleeSelection
                    && bestUnlearnedStand != null
                    && candidate.stand.DistanceTo(bestUnlearnedStand) > 0.75d
                    && bestUnlearnedPenalty - candidate.learnedPenalty
                        > candidate.baseScore - bestUnlearnedScore + 0.01d;
                if (neuralReversedRetreatRanking)
                {
                    // Confirmar que la alternativa geométrica original también tenía
                    // una ruta válida. Si no, el cambio fue consecuencia de A* y no de
                    // la puntuación neuronal.
                    List<PathStep> geometricRoute = FindPath(position, bestUnlearnedStand, 0.8, 1800);
                    if (geometricRoute != null && geometricRoute.Count > 0)
                    {
                        GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Combat);
                        LogCd("neural-flee-retreat-choice-" + foe.EntityId, 8f,
                            "Decision Learning cambió el punto de retirada local: descartó una alternativa geométrica también transitable por su mayor riesgo aprendido");
                    }
                }
                GoToWithPreparedPath(candidate.stand, FleeSpeed, 0.75f, route);
                if (navigating)
                    SetCombatRetreatLearningPending(learningFeatures);
                else
                    RecordDecisionOutcome(learningFeatures, Reached(candidate.stand, 0.75, 1.1)
                        ? DecisionLearningOutcome.Success : DecisionLearningOutcome.ExecutionFailure);
                recollectionDefenseRetreatCooldown = 1.1f;
                recollectionDefenseRetreatUnavailableUntilMs = 0L;
                LogCd("recollection-local-retreat", 3f,
                    "me retiro por una ruta local confirmada y conservo la altura del terreno donde estoy");
                return true;
            }
            return false;
        }

        void RunAwayFrom(Entity foe)
        {
            if (temporalStormSafetyActive && !temporalStormFallbackDefenseActive)
            {
                LogCd("storm-runaway-suppressed", 8f,
                    "omito la huida durante la tormenta y permanezco en el ancla segura; la amenaza debe resolverse con Combat");
                return;
            }

            Vec3d p = entity.Pos.XYZ;

            if (navigating && foe.Pos.XYZ.DistanceTo(p) >= 7) return;

            double fleeDx = p.X - foe.Pos.X, fleeDz = p.Z - foe.Pos.Z;
            double fleeLen = Math.Sqrt(fleeDx * fleeDx + fleeDz * fleeDz);
            if (fleeLen < 0.1) { fleeDx = 1; fleeDz = 0; fleeLen = 1; }
            Vec3d fleeDestination = null;
            float[] fleeFeatures = null;
            List<PathStep> fleeRoute = null;
            bool learnedFleeTurned = false;
            bool straightFleePathValid = false;
            bool learnedFleeSelection = HasDecisionLearningExperience(
                DecisionLearningDomain.Combat, DecisionLearningAction.Flee);
            if (learnedFleeSelection)
            {
                // Comparar tres salidas cercanas, pero puntuar solo destinos con una ruta
                // A* realmente transitable. Así la red no puede preferir una salida que el
                // navegador no puede ejecutar y no se vuelve a calcular la ruta al moverse.
                double[] angles = { 0d, -Math.PI / 6d, Math.PI / 6d };
                PrepNav();
                double bestScore = double.MaxValue;
                double selectedAngle = 0d;
                foreach (double angle in angles)
                {
                    double dirX = fleeDx / fleeLen * Math.Cos(angle) - fleeDz / fleeLen * Math.Sin(angle);
                    double dirZ = fleeDx / fleeLen * Math.Sin(angle) + fleeDz / fleeLen * Math.Cos(angle);
                    int candidateX = (int)Math.Floor(p.X + dirX * 16d);
                    int candidateZ = (int)Math.Floor(p.Z + dirZ * 16d);
                    int candidateY = sapi.World.BlockAccessor.GetTerrainMapheightAt(
                        new BlockPos(candidateX, 0, candidateZ)) + 1;
                    Vec3d candidate = new Vec3d(candidateX + 0.5, candidateY, candidateZ + 0.5);
                    List<PathStep> route = FindPath(p, candidate, 2.0, 2400);
                    if (route == null || route.Count == 0) continue;
                    if (Math.Abs(angle) < 0.01d) straightFleePathValid = true;

                    float[] features = BuildFleeLearningFeatures(foe, candidate, navigationPrepared: true);
                    double baseScore = Math.Abs(angle) * 0.75d + route.Count * 0.08d;
                    double score = baseScore + GetLearnedRiskPenalty(features, 2.5d);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        fleeDestination = candidate;
                        fleeFeatures = features;
                        fleeRoute = route;
                        selectedAngle = angle;
                    }
                }
                learnedFleeTurned = straightFleePathValid && Math.Abs(selectedAngle) > 0.01d;
            }

            if (fleeDestination == null)
            {
                int tx = (int)(p.X + fleeDx / fleeLen * 16);
                int tz = (int)(p.Z + fleeDz / fleeLen * 16);
                int ty = sapi.World.BlockAccessor.GetTerrainMapheightAt(new BlockPos(tx, 0, tz)) + 1;
                fleeDestination = new Vec3d(tx + 0.5, ty, tz + 0.5);
                fleeFeatures = BuildFleeLearningFeatures(foe, fleeDestination);
            }

            if (learnedFleeTurned)
                GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Combat);
            if (fleeRoute != null)
                GoToWithPreparedPath(fleeDestination, FleeSpeed, 2f, fleeRoute);
            else
                GoTo(fleeDestination, FleeSpeed, 2f, 4.0);
            if (navigating)
                SetCombatRetreatLearningPending(fleeFeatures);
            else
            {
                SetCombatRetreatLearningPending(fleeFeatures);
                RecordCombatRetreatLearningOutcome(Reached(fleeDestination, 2.0, 4.0)
                    ? DecisionLearningOutcome.Success : DecisionLearningOutcome.PathUnavailable);
            }
        }

        // =====================================================================
        // Vida: sin regeneración nativa; la controla el hambre. Medicina de las ranuras de curación.
        // =====================================================================
        /// <summary>Desgasta un objeto y avisa por el chat si se rompe.</summary>
        void WearItem(ItemSlot slot, int amount)
        {
            if (slot?.Itemstack?.Collectible == null) return;
            string name = slot.Itemstack.GetName();
            slot.Itemstack.Collectible.DamageItem(sapi.World, entity, slot, amount);
            if (slot.Itemstack == null) Say("msg-item-broke", 5, name);
        }

        void ApplyHeal(EntityBehaviorHealth hb, float amount)
        {
            hb.Health = Math.Min(hb.MaxHealth, hb.Health + amount);
            hpTracked = hb.Health;
        }

        bool HasHealingItem()
        {
            InventoryGeneric inv = comp.GearInventory;
            for (int i = CompanionGear.HealStart; i < CompanionGear.HealStart + CompanionGear.HealCount; i++)
                if (inv[i].Itemstack != null) return true;
            return false;
        }

        bool ShouldUseHealingAtCurrentHealth(EntityBehaviorHealth hb)
        {
            if (hb == null || hb.MaxHealth <= 0f) return false;
            float fraction = hb.Health / hb.MaxHealth;

            // La retirada médica es anterior a la autocuración ordinaria: al cruzar
            // el 45 %, primero debe reclamar HealthRetreat y ejecutar la huida.
            // Una vez retirada, puede seguir recuperándose hasta el 80 % establecido.
            bool criticalWaterEscapeHealing = comp?.IsHired == true
                && waterEscapeActive && entity.Swimming && fraction <= HealthRetreatStart;
            if (!temporalStormSafetyActive && !retreating && fraction <= HealthRetreatStart
                && !criticalWaterEscapeHealing)
                return false;

            return fraction < SurvivalNeedsStartFraction
                || (!temporalStormSafetyActive && retreating && fraction < HealthRetreatResume)
                || criticalWaterEscapeHealing;
        }

        // A modded healing item must never abort WaterEscape, StormSafety or the
        // remainder of the survival tick. A failed medical attempt is skipped briefly;
        // the worker and its current emergency owner remain active.
        void TryHealSafely(string context)
        {
            healedItemThisTick = false;
            if (healingExceptionRetryTimer > 0f) return;

            try
            {
                TryHeal();
            }
            catch (Exception ex)
            {
                healingExceptionRetryTimer = 5f;
                if (coordinatedTaskOwner == AutonomyIntent.MedicalCare)
                {
                    try
                    {
                        TaskCoordinatorComplete(AutonomyIntent.MedicalCare,
                            "curación omitida temporalmente tras una excepción");
                    }
                    catch (Exception cleanupException)
                    {
                        Log("TASK-DIAG MEDICAL-RELEASE-FAIL: no pude liberar la curación puntual: "
                            + cleanupException.Message);
                    }
                }

                LogCd("healing-exception-" + (context ?? "unknown"), 5f,
                    "omito temporalmente la acción médica que falló ("
                    + (context ?? "contexto desconocido") + "); la IA y la tarea de supervivencia continúan: " + ex);
                try { NotifyTaskRecoveryError(false); }
                catch (Exception noticeException)
                {
                    Log("TASK-DIAG CHAT-NOTICE-FAIL: no pude avisar del fallo médico: " + noticeException.Message);
                }
            }
        }

        void TryHeal()
        {
            healedItemThisTick = false;
            var hb = entity.GetBehavior<EntityBehaviorHealth>();
            if (hb == null || hb.MaxHealth <= 0f || !ShouldUseHealingAtCurrentHealth(hb)) return;
            if (hb.MaxHealth - hb.Health < 0.5f) return;

            InventoryGeneric inv = comp.GearInventory;
            bool hasHeal = HasHealingItem();

            // Si un aliado está en agonía, conserva al menos una unidad de medicina
            // compatible para el rescate. La autocuración sigue teniendo prioridad si
            // este NPC está en retirada médica crítica; con más de una unidad puede
            // usar una y dejar siempre una reservada para el compañero.
            Entity woundedAllyForRescue = null;
            int rescueMedicineUnits = 0;
            float ownHealthFraction = hb.MaxHealth > 0f ? hb.Health / hb.MaxHealth : 1f;
            if (hasHeal && comp?.IsHired == true && !temporalStormSafetyActive
                && ownHealthFraction > HealthRetreatStart)
            {
                woundedAllyForRescue = FindWoundedAllyNeedingRescue();
                if (woundedAllyForRescue != null)
                    rescueMedicineUnits = CountUsableRescueMedicineUnits(woundedAllyForRescue);
            }

            // herido y sin curaciones: insiste más cuanto más baja tiene la vida
            if (!hasHeal)
            {
                float frac = hb.Health / hb.MaxHealth;
                if (frac < 0.15f) Say("msg-hurt-3", 20);
                else if (frac < 0.30f) Say("msg-hurt-2", 45);
                else if (frac < 0.55f) Say("msg-hurt", 90);
                return;
            }
            if (healCd > 0) return;

            for (int i = CompanionGear.HealStart; i < CompanionGear.HealStart + CompanionGear.HealCount; i++)
            {
                ItemSlot sl = inv[i];
                CollectibleObject c = sl.Itemstack?.Collectible;
                if (c == null) continue;
                bool isRescueMedicine = woundedAllyForRescue != null
                    && TryGetRescueMedicine(sl, woundedAllyForRescue, out _, out _, out _, out _, out _);
                if (isRescueMedicine && rescueMedicineUnits <= 1) continue;

                float amount = 0;
                JsonObject attrs = c.Attributes;
                if (attrs != null && attrs["health"].Exists) amount = attrs["health"].AsFloat(0f);
                if (amount <= 0) amount = 4f; // vendas/cataplasmas sin valor legible

                bool claimedMedicalCare = false;
                if (comp?.IsHired == true && !temporalStormSafetyActive
                    && coordinatedTaskOwner != AutonomyIntent.HealthRetreat
                    && coordinatedTaskOwner != AutonomyIntent.WaterEscape
                    && coordinatedTaskOwner != AutonomyIntent.Sleep)
                {
                    // La curación puntual no desplaza combate/huida ni emergencias, pero
                    // obtiene permiso antes de consumir el objeto o modificar la salud.
                    if (!TaskCoordinatorTryClaim(AutonomyIntent.MedicalCare, "usar medicina disponible")) return;
                    claimedMedicalCare = true;
                }

                // Una curación de emergencia puede ejecutarse durante una tormenta aun
                // cuando el combate siga activo. No dejar que la carga Throwable continúe
                // en paralelo con la acción médica ni que suelta la piedra después.
                if (stoneCharging) CancelStoneCharge();

                float before = hb.Health;
                string code = c.Code?.ToString();
                ApplyHeal(hb, amount);
                sl.TakeOut(1);
                sl.MarkDirty();
                if (isRescueMedicine) rescueMedicineUnits--;
                PlayOnce("eat", 1.0f);
                healCd = 2f; // reintenta solo mientras siga bajo el umbral aplicable (70 % o retirada hasta 80 %)
                healedItemThisTick = true;
                if (healthAwaitingMedicine)
                {
                    healthAwaitingMedicine = false;
                    Log("recibí y usé una curación; podré volver al trabajo cuando me recupere lo suficiente");
                }
                Log("curado con " + code + ": " + before.ToString("0.0") + " -> " + hb.Health.ToString("0.0") + "/" + hb.MaxHealth.ToString("0.0"));
                if (claimedMedicalCare)
                    TaskCoordinatorComplete(AutonomyIntent.MedicalCare, "curación puntual aplicada");
                return;
            }
        }

        // =====================================================================
        // Hambre: saciedad que baja con el tiempo, come de sus ranuras de comida y de la mochila,
        // la curación pasiva gasta saciedad y se frena por debajo del 75 %.
        // =====================================================================
        static FoodNutritionProperties FoodOf(IWorldAccessor world, ItemStack st, Entity forEntity)
        {
            if (st?.Collectible == null) return null;
            try
            {
                FoodNutritionProperties np = st.Collectible.GetNutritionProperties(world, st, forEntity);
                return (np != null && np.Satiety > 0 && np.Health >= 0) ? np : null;
            }
            catch { return null; }
        }

        IEnumerable<ItemSlot> FoodCandidates()
        {
            // La detección no depende de que el jugador haya colocado el alimento en
            // las cuatro ranuras dedicadas. También puede comer desde hotbar, mochila,
            // almacenamiento y cualquier otra ranura que realmente contenga comida.
            // FoodOf filtra armas, herramientas, mochilas y objetos no comestibles.
            InventoryGeneric inv = comp.GearInventory;
            if (inv == null) yield break;
            for (int i = 0; i < inv.Count; i++)
            {
                ItemSlot slot = inv[i];
                if (slot?.Itemstack == null) continue;
                yield return slot;
            }
        }

        bool HasFood()
        {
            foreach (ItemSlot sl in FoodCandidates())
                if (FoodOf(sapi.World, sl.Itemstack, entity) != null) return true;
            return false;
        }

        bool TryEat(ref float sat)
        {
            foreach (ItemSlot sl in FoodCandidates())
            {
                FoodNutritionProperties np = FoodOf(sapi.World, sl.Itemstack, entity);
                if (np == null) continue;

                string code = sl.Itemstack.Collectible.Code.ToString();
                sat = Math.Min(EntityBehaviorCompanion.MaxSaturation, sat + np.Satiety);
                var hb = entity.GetBehavior<EntityBehaviorHealth>();
                // Algunos alimentos también restauran salud. Esa bonificación respeta
                // el mismo umbral que los medicamentos y no debe saltarse HealthRetreat.
                if (np.Health > 0 && hb != null && ShouldUseHealingAtCurrentHealth(hb))
                    ApplyHeal(hb, np.Health);
                sl.TakeOut(1);
                sl.MarkDirty();
                PlayOnce("eat", 1.2f);
                Log("comió " + code + " (+" + np.Satiety.ToString("0") + " saciedad)");
                return true;
            }
            return false;
        }

        /// <summary>
        /// Consume comida solo después de que el arbitraje superior haya descartado
        /// combate/huida. Devuelve true mientras comer deba mantener suspendida la tarea.
        /// </summary>
        bool TickEatingIfNeeded()
        {
            float threshold = EntityBehaviorCompanion.MaxSaturation * SurvivalNeedsStartFraction;
            if (!eating || satLocal < 0 || satLocal >= threshold || !HasFood()) return false;

            if (!SuspendSkinForPriorityInterruption("alimentación"))
            {
                if (job != Job.None) ResetJob();
                else StopNav();
            }
            SetHeld(null);

            if (eatCd <= 0f && !fighting && !fleeing)
            {
                if (TryEat(ref satLocal)) eatCd = 2.0f;
                else
                {
                    eating = false;
                    eatCd = 8f;
                }
                comp.SetSaturation(satLocal);
                satSynced = satLocal;
                satSyncTimer = 0f;
            }
            return true;
        }

        /// <summary>
        /// Emergencia por hambre: se queda donde está, sin volver al hogar/cama ni buscar
        /// alimento silvestre. Puede consumir la comida que el jugador le entregue.
        /// La profesión solo se libera al alcanzar el umbral de recuperación.
        /// </summary>
        void TickFoodBlocked()
        {
            if (!hungerBlocked) return;

            if (depositing)
            {
                if (depPhase != DepPhase.Approach) AbortDeposit();
                depositing = false;
                depSkipped.Clear();
            }
            if (deliveringToOwner) deliveringToOwner = false;
            if (!SuspendSkinForPriorityInterruption("emergencia por hambre"))
            {
                if (job != Job.None) ResetJob();
                else StopNav();
            }

            if (HasFood() && satLocal < HungerEmergencyResume)
            {
                eating = true;
                if (eatCd < 0f) eatCd = 0f;
                // Se ejecuta bajo el propietario HungerRecovery; no solicita una tarea
                // Eating aparte porque la emergencia mantiene bloqueadas las profesiones.
                TickEatingIfNeeded();
            }

            if (satLocal >= HungerEmergencyResume)
            {
                hungerBlocked = false;
                Log("emergencia por hambre finalizada: recuperé al menos 1000 de saciedad; puedo reanudar mi trabajo");
                Say("msg-food-recovered", 120f);
                return;
            }

            StopNav();
            HoldPosition();
            Say("msg-food-stop-work", 90f);
        }

        bool TickHealthRetreat()
        {
            if (sleeping && !temporalStormSafetyActive) return false;
            if (temporalStormSafetyActive && !temporalStormFallbackDefenseActive)
            {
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
                return false;
            }
            EntityBehaviorHealth hb = entity.GetBehavior<EntityBehaviorHealth>();
            if (hb == null || hb.MaxHealth <= 0) return false;
            float fraction = hb.Health / hb.MaxHealth;
            bool learnedEarlyRetreat = !retreating && fraction > HealthRetreatStart
                && ShouldStartLearnedEarlyHealthRetreat(fraction);

            if (!retreating && fraction > HealthRetreatStart && !learnedEarlyRetreat) return false;
            if (comp?.IsHired == true)
            {
                if (!TaskCoordinatorTryClaim(AutonomyIntent.HealthRetreat,
                    "salud crítica o retirada médica activa")) return false;
                RecordAutonomyIntent(AutonomyIntent.HealthRetreat);
            }

            if (!retreating && (fraction <= HealthRetreatStart || learnedEarlyRetreat))
            {
                retreating = true;
                BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalHealthRetreat);
                if (fleeing)
                    CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                        DecisionLearningOutcome.Interrupted);
                fighting = false;
                CancelStoneCharge();
                fleeing = false;
                fleeTimer = 0;
                fleeThreatEntityId = 0;
                bedTrip = false;
                bedFor = null;
                bedStand = null;
                bedPreparedPath = null;
                bedRetryTimer = 0;
                if (depositing)
                {
                    if (!temporalStormSafetyActive)
                    {
                        AbortDeposit();
                        depositing = false;
                        depSkipped.Clear();
                    }
                    else if (depPhase != DepPhase.Approach)
                    {
                        // En el fallback se cierra cualquier tapa abierta, pero se
                        // conserva depositing/progreso para reanudar tras la tormenta.
                        AbortDeposit();
                    }
                }
                if (temporalStormSafetyActive)
                {
                    // HealthRetreat del último fallback no debe borrar el trabajo que
                    // StormSafety mantiene suspendido para reanudarlo tras la tormenta.
                    // También cancela el arma/objetivo de combate anterior: la curación
                    // toma prioridad y la amenaza se vuelve a evaluar al terminar.
                    damageResponseCombatActive = false;
                    damageResponseFleeActive = false;
                    CancelBowDraw();
                    CancelStoneCharge();
                    bowFiringStand = null;
                    bowFiringTargetEntityId = 0L;
                    bowFiringUsesStone = false;
                    combatPositionSearch = null;
                    combatTargetValidationPending = false;
                    SetHeld(null);
                    StopNav();
                }
                else if (!SuspendSkinForPriorityInterruption("retirada médica"))
                {
                    if (job != Job.None) ResetJob();
                    else StopNav();
                }
                if (!temporalStormSafetyActive)
                {
                    CompleteGuardInterest(false);
                    guardWaypoint = null;
                    guardWaypointInterest = null;
                    guardWaypointPause = 0;
                    guardReturning = false;
                }
                healthRetreatFor = null;
                healthRetreatStand = null;
                healthRetreatRetry = 0;
                healthAwaitingMedicine = !healedItemThisTick && !HasHealingItem();
                Log("estoy herido (" + (fraction * 100f).ToString("0") + "%); interrumpo mi trabajo y me retiro para curarme");
                Say("msg-guard-health-retreat", 90f);
            }

            if (!retreating) return false;
            // Una retirada que continúa después de un fallo de ruta vuelve a abrir una
            // observación; el resultado anterior ya quedó etiquetado por HandleStuck.
            BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalHealthRetreat);

            // La disponibilidad de medicina se resuelve antes de mirar amenazas:
            // si ya recuperó el umbral de salida, no debe seguir huyendo solo porque
            // el enemigo permanezca en el radio de seguridad.
            if (healthAwaitingMedicine && fraction >= HealthRetreatResume && HasHealingItem())
            {
                healthAwaitingMedicine = false;
                Log("ya tengo curación disponible; podré reanudar cuando esté recuperado");
            }

            if (fraction >= HealthRetreatResume && !healthAwaitingMedicine)
            {
                retreating = false;
                healthRetreatFor = null;
                healthRetreatStand = null;
                healthRetreatRetry = 0;
                healthThreatRetreatSearch = null;
                healthThreatRetreatUnavailableEntityId = 0L;
                healthThreatRetreatRetryUntilMs = 0L;
                healthThreatRetreatUnavailablePosition = null;
                scanTimer = 0;
                idleCd = 0;
                roamCd = 0;
                Log("me he recuperado; vuelvo a mi trabajo o patrulla");
                if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.HealthRetreat)
                    TaskCoordinatorComplete(AutonomyIntent.HealthRetreat, "recuperación médica completada");
                return false;
            }

            // Si aún no ha recuperado lo suficiente, sigue escapando de la amenaza.
            // La curación se procesa en la fase global anterior sin cancelar esta ruta.
            Entity nearbyThreat = sapi.World.GetNearestEntity(entity.Pos.XYZ, 8f, 5f, e => IsHostile(e));
            if (nearbyThreat != null)
            {
                if (IsGuardWorkProfile())
                    TickGuardHealthThreatRetreat(nearbyThreat);
                else
                    RunAwayFrom(nearbyThreat);
                return true;
            }
            // Una amenaza que salió del radio ya no necesita consumir presupuesto A*;
            // el flujo continúa hacia la cama/hogar con la misma prioridad médica.
            healthThreatRetreatSearch = null;
            healthThreatRetreatUnavailableEntityId = 0L;
            healthThreatRetreatRetryUntilMs = 0L;
            healthThreatRetreatUnavailablePosition = null;

            if (hungerBlocked)
            {
                TickFoodBlocked();
                return true;
            }

            // Si tiene comida, la consume antes de reanudar su actividad normal.
            if (TickEatingIfNeeded()) return true;

            BlockPos destination = comp.BedPos;
            if (destination != null)
            {
                IBlockAccessor bedAccessor = sapi.World.BlockAccessor;
                if (destination.dimension != entity.Pos.Dimension
                    || bedAccessor.GetChunkAtBlockPos(destination) == null)
                {
                    // Una cama fuera del chunk/dimensión actual no se declara inexistente.
                    // La recuperación usa el hogar si está disponible, conservando la asignación.
                    LogCd("health-bed-unavailable", 30f, "no puedo verificar ahora la cama asignada; conservo su reserva y usaré el hogar si existe");
                    destination = null;
                    healthRetreatStand = null;
                    healthRetreatFor = null;
                }
                else if (!CompanionsModSystem.IsBedBlock(sapi.World, destination))
                {
                    comp.ClearBed();
                    destination = null;
                    healthRetreatStand = null;
                    healthRetreatFor = null;
                    Log("la posición asignada ya no contiene una cama válida; usaré el hogar para recuperarme");
                }
            }
            if (destination == null) destination = comp.HomePos;

            if (destination == null)
            {
                StopNav();
                HoldPosition();
                Say("msg-need-home", 120);
                LogCd("health-no-home", 60f, "no tengo cama ni hogar asignado; espero aquí mientras me recupero");
                return true;
            }

            if (healthRetreatFor == null || !healthRetreatFor.Equals(destination))
            {
                healthRetreatFor = destination.Copy();
                healthRetreatStand = null;
                healthRetreatRetry = 0;
            }

            if (healthRetreatStand == null && healthRetreatRetry <= 0)
            {
                healthRetreatStand = FindStandNear(destination, 4, true);
                if (healthRetreatStand == null)
                {
                    healthRetreatRetry = 8f;
                    LogCd("health-access", 30f, "no encuentro un lugar seguro junto a mi cama/hogar; volveré a intentarlo");
                }
            }

            if (healthRetreatStand == null)
            {
                StopNav();
                HoldPosition();
                return true;
            }

            if (!Reached(healthRetreatStand, 1.5, 2.5))
            {
                GoTo(healthRetreatStand, WalkSpeed, 0.8f);
                return true;
            }

            StopNav();
            HoldPosition();
            if (healthAwaitingMedicine)
            {
                Say("msg-hurt-stop-work", 90f);
                return true;
            }
            return true;
        }

        void TickHunger(float dt)
        {
            // adoptar cambios externos (p. ej. la saciedad inicial al contratar)
            float attr = comp.Saturation;
            if (satLocal < 0 || Math.Abs(attr - satSynced) > 1f) { satLocal = attr; satSynced = attr; }

            // consumo por el paso del tiempo de juego
            double nowHours = sapi.World.Calendar.TotalHours;
            if (lastHours < 0) lastHours = nowHours;
            double dh = Math.Max(0, nowHours - lastHours);
            lastHours = nowHours;
            satLocal = Math.Max(0f, satLocal - (float)(dh * SatietyPerGameHour));

            eatCd -= dt; starveCd -= dt;
            float max = EntityBehaviorCompanion.MaxSaturation;

            // El ciclo ordinario comienza por debajo del 70 % y se detiene al recuperarlo.
            if (!eating && satLocal < max * SurvivalNeedsStartFraction) eating = true;
            if (eating && satLocal >= max * SurvivalNeedsStartFraction) eating = false;

            // sin comida: cuanto más hambre, más insiste
            float hf = satLocal / max;
            if (!hungerBlocked && hf < SurvivalNeedsStartFraction && !HasFood())
            {
                if (hf < 0.10f) Say("msg-hungry-3", 20);
                else if (hf < 0.30f) Say("msg-hungry-2", 45);
                else Say("msg-hungry", 120);
            }

            // inanición
            if (satLocal <= 0 && starveCd <= 0)
            {
                starveCd = 6f;
                entity.ReceiveDamage(new DamageSource { Source = EnumDamageSource.Internal, Type = EnumDamageType.Hunger }, 0.5f);
            }

            var hb = entity.GetBehavior<EntityBehaviorHealth>();
            if (hb != null)
            {
                // anular la regeneración nativa del juego: solo se cura por saciedad, comida y medicina
                if (hpTracked < 0 || hb.Health < hpTracked) hpTracked = hb.Health;
                else if (hb.Health > hpTracked + 0.001f) hb.Health = hpTracked;

                // curación pasiva: gasta saciedad; por debajo del 75 % se frena, a 0 se detiene
                if (hb.Health < hb.MaxHealth && satLocal > 0)
                {
                    float factor = Math.Min(1f, satLocal / (max * 0.75f));
                    float gain = Math.Min(RegenPerSecond * factor * dt, hb.MaxHealth - hb.Health);
                    if (gain > 0)
                    {
                        ApplyHeal(hb, gain);
                        satLocal = Math.Max(0f, satLocal - gain * SatietyPerHp);
                    }
                }
            }

            // sincronizar con el cliente como mucho 1 vez por segundo
            satSyncTimer += dt;
            if (satSyncTimer >= 1f)
            {
                satSyncTimer = 0;
                if (Math.Abs(satLocal - satSynced) >= 0.5f) { comp.SetSaturation(satLocal); satSynced = satLocal; }
            }
        }

        /// <summary>Sugerencias: sin armadura o sin mochila extra rendiría mejor / estaría más protegido.</summary>
        void CheckGearHints(float dt)
        {
            if (hintDelay > 0) { hintDelay -= dt; return; }
            InventoryGeneric inv = comp.GearInventory;
            bool anyArmor = false;
            for (int i = CompanionGear.Armor1; i <= CompanionGear.Armor3; i++)
                if (inv[i].Itemstack != null) anyArmor = true;
            if (!anyArmor) Say("msg-no-armor", 600);
            if (!CompanionGear.HasAnyBackpack(inv)) Say("msg-no-bag", 600);
        }

        // ---- aviso de carne/pieles/perecederos en la mochila ----
        static bool IsPerishable(IWorldAccessor world, ItemStack st, Entity e)
        {
            CollectibleObject c = st?.Collectible;
            if (c == null) return false;

            string p = c.Code?.Path ?? "";
            if (p.Contains("meat") || p.Contains("fish") || p.Contains("poultry") || p.Contains("hide") || p.Contains("pelt")) return true;

            try
            {
                TransitionableProperties[] tp = c.GetTransitionableProperties(world, st, e);
                if (tp != null)
                {
                    foreach (TransitionableProperties t in tp)
                        if (t != null && t.Type == EnumTransitionType.Perish) return true;
                }
            }
            catch { }
            return false;
        }

        void CheckPerishables()
        {
            if (perishScan > 0) return;
            perishScan = 15f;

            InventoryGeneric inv = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(inv);
            int count = 0;
            var names = new List<string>();
            for (int i = 0; i < cap; i++)
            {
                ItemStack st = inv[CompanionGear.StorageStart + i].Itemstack;
                if (st == null || !IsPerishable(sapi.World, st, entity)) continue;
                count += st.StackSize;
                string n = st.GetName();
                if (names.Count < 3 && !names.Contains(n)) names.Add(n);
            }
            if (count > 0) Say("msg-perish", 300, count, string.Join(", ", names));
        }

        // =====================================================================
        // Dormir
        // =====================================================================
        void CancelSleepForCombat()
        {
            // El combate normal puede cancelar un viaje a la cama, pero nunca despierta
            // a quien ya se durmió. StormSafety/WaterEscape/órdenes usan la excepción
            // explícita CancelSleepState(..., wakeCommittedSleep: true).
            CancelSleepState("amenaza durante el viaje a la cama", wakeCommittedSleep: false);
        }

        void CancelSleepState(string reason, bool wakeCommittedSleep)
        {
            if (sleeping && !wakeCommittedSleep) return;

            bool hadSleepState = sleeping || bedTrip;
            if (sleeping) WakeUp();

            if (bedTrip)
            {
                StopNav();
                bedTrip = false;
                bedFor = null;
                bedStand = null;
                bedPreparedPath = null;
                bedRetryTimer = 0f;
            }

            coordinatedSuspendedTasks.Remove(AutonomyIntent.Sleep);
            if (coordinatedTaskOwner == AutonomyIntent.Sleep)
                TaskCoordinatorComplete(AutonomyIntent.Sleep, reason ?? "descanso cancelado");

            if (hadSleepState)
                LogCd("sleep-state-cancelled", 8f, "cancelo el estado de descanso: "
                    + (reason ?? "motivo no especificado"));
        }

        void RestorePersistedSleepStateIfNeeded()
        {
            if (sleepRestoreChecked) return;
            sleepRestoreChecked = true;

            if (!comp.TryGetPersistedSleepState(out Vec3d savedReturn, out float savedYaw)) return;

            CompanionOrder order = comp.Order;
            bool escortMode = comp.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Escort;
            bool stillSleepWindow = comp.IsHired
                && comp.BedPos != null
                && order != CompanionOrder.Follow
                && order != CompanionOrder.Pause
                && !escortMode
                && IsNight();

            // Primero recuperamos la posición previa a acostarse. Si el mundo ya está
            // de día o cambió la orden mientras estaba cerrado, despertamos limpiamente
            // desde la posición de cama en lugar de dejar al NPC allí de pie.
            sleeping = true;
            sleepReturn = savedReturn;
            sleepReturnYaw = savedYaw;
            if (!stillSleepWindow)
            {
                WakeUp(naturalMorning: !IsNight());
                Log("restauré y cerré el descanso guardado porque la cama, la orden o la ventana nocturna ya no permiten seguir durmiendo");
                return;
            }

            // La entidad ya se serializó en la posición de la cama al acostarse. No
            // calculamos otra ruta ni buscamos otra cama al cargar: restauramos el estado
            // visual y la posición de retorno que se guardó antes de teletransportarla.
            SetHeld(null);
            if (entity.AnimManager != null && !entity.AnimManager.IsAnimationActive("sleep"))
                entity.AnimManager.StartAnimation("sleep");
            Log("restauré el descanso guardado; conservo la cama asignada y sigo durmiendo sin reasignarla");
        }

        bool IsNight()
        {
            // Hora local del calendario de Vintage Story: dormir desde las 19:00
            // hasta las 06:00. Fuera de esta ventana nunca se inicia el viaje a la cama.
            double h = sapi.World.Calendar.HourOfDay;
            return h >= 19 || h < 6;
        }


        bool TryGetVanillaBedSleepPose(BlockPos bed, out double x, out double y, out double z, out float yaw)
        {
            x = bed.X + 0.5;
            y = bed.Y + 0.6;
            z = bed.Z + 0.5;
            yaw = entity.Pos.Yaw;

            try
            {
                IBlockAccessor ba = sapi.World.BlockAccessor;
                Block selectedBlock = ba.GetBlock(bed);
                if (selectedBlock?.Code == null || !CompanionsModSystem.IsBedBlock(sapi.World, bed))
                    return false;

                // La posición asignada puede ser cualquiera de las dos mitades.
                // Vanilla guarda el BE en la cabecera; si se seleccionó el pie,
                // la cabecera está una casilla en la dirección codificada del bloque.
                BlockFacing selectedFacing = BlockFacing.FromCode(selectedBlock.LastCodePart());
                BlockPos headPos = bed.Copy();
                if (selectedBlock.LastCodePart(1) == "feet" && selectedFacing != null)
                    headPos = bed.AddCopy(selectedFacing);

                BlockEntityBed bedEntity = null;
                string resolution = "BlockBed.GetMountable";
                try
                {
                    TreeAttribute mountTree = new TreeAttribute();
                    mountTree.SetInt("posx", bed.X);
                    mountTree.SetInt("posy", bed.InternalY);
                    mountTree.SetInt("posz", bed.Z);
                    bedEntity = BlockBed.GetMountable(sapi.World, mountTree) as BlockEntityBed;
                }
                catch (Exception ex)
                {
                    LogCd("bed-mount-resolver", 30f,
                        "BlockBed.GetMountable no resolvió la cama asignada; pruebo el BE directamente: " + ex.Message);
                }

                if (bedEntity == null)
                {
                    resolution = "BlockEntityBed en cabecera calculada";
                    bedEntity = ba.GetBlockEntity(headPos) as BlockEntityBed;
                }
                if (bedEntity == null)
                {
                    resolution = "BlockEntityBed en bloque seleccionado";
                    bedEntity = ba.GetBlockEntity(bed) as BlockEntityBed;
                }

                // Algunas camas moddeadas mantienen la cabecera en una posición
                // adyacente aunque su código no use exactamente el sufijo vanilla.
                if (bedEntity == null)
                {
                    foreach (BlockFacing side in BlockFacing.HORIZONTALS)
                    {
                        BlockPos candidate = bed.AddCopy(side);
                        Block candidateBlock = ba.GetBlock(candidate);
                        if (candidateBlock?.Code == null
                            || !CompanionsModSystem.IsBedBlock(sapi.World, candidate)) continue;
                        bedEntity = ba.GetBlockEntity(candidate) as BlockEntityBed;
                        if (bedEntity != null)
                        {
                            headPos = candidate;
                            resolution = "BlockEntityBed adyacente";
                            break;
                        }
                    }
                }

                EntityPos seat = bedEntity?.Position;
                if (seat != null)
                {
                    x = seat.X;
                    y = seat.Y;
                    z = seat.Z;
                    yaw = seat.Yaw;
                    LogCd("bed-pose-resolved", 30f,
                        "asiento de cama resuelto mediante " + resolution
                        + "; posición=" + x.ToString("0.00") + "," + y.ToString("0.00") + "," + z.ToString("0.00")
                        + "; yaw=" + (yaw * 57.2957795f).ToString("0.0") + "°");
                    return true;
                }

                // Respaldo geométrico equivalente a BlockEntityBed.Position. Conserva
                // el eje y sentido reales del cabecero; ya no deja al NPC mirando con el
                // yaw anterior en el centro arbitrario de la mitad seleccionada.
                Block headBlock = ba.GetBlock(headPos);
                BlockFacing facing = headBlock?.Code != null
                    ? BlockFacing.FromCode(headBlock.LastCodePart()) : selectedFacing;
                if (facing == null) return false;

                float y2 = 0.5f;
                try
                {
                    Cuboidf[] boxes = headBlock.GetCollisionBoxes(ba, headPos);
                    if (boxes != null && boxes.Length > 0) y2 = boxes[0].Y2;
                }
                catch { }

                BlockFacing seatSide = facing.Opposite;
                double offsetX = 0.5;
                double offsetZ = 0.5;
                if (seatSide == BlockFacing.NORTH) { offsetX = 0.5; offsetZ = 1.0; }
                else if (seatSide == BlockFacing.EAST) { offsetX = 0.0; offsetZ = 0.5; }
                else if (seatSide == BlockFacing.SOUTH) { offsetX = 0.5; offsetZ = 0.0; }
                else if (seatSide == BlockFacing.WEST) { offsetX = 1.0; offsetZ = 0.5; }

                x = headPos.X + offsetX;
                y = headPos.Y + y2;
                z = headPos.Z + offsetZ;
                yaw = facing.HorizontalAngleIndex * GameMath.PIHALF + GameMath.PIHALF;
                LogCd("bed-pose-manual", 30f,
                    "BE de cama no disponible; apliqué geometría y orientación vanilla desde la cabecera "
                    + headPos + "; dirección=" + facing.Code
                    + "; yaw=" + (yaw * 57.2957795f).ToString("0.0") + "°");
                return true;
            }
            catch (Exception ex)
            {
                LogCd("bed-pose-fallback", 60f,
                    "no pude resolver el asiento ni la orientación de la cama; uso posición central de respaldo: " + ex.Message);
                return false;
            }
        }

        /// <summary>Obtiene las casillas físicas de la cama asignada sin asumir que siempre mide un bloque.</summary>
        List<BlockPos> GetBedFootprint(BlockPos bed)
        {
            var footprint = new List<BlockPos>(2);
            if (bed == null || sapi?.World == null) return footprint;
            footprint.Add(bed.Copy());

            try
            {
                IBlockAccessor ba = sapi.World.BlockAccessor;
                Block selected = ba.GetBlock(bed);
                if (selected?.Code == null) return footprint;

                BlockEntityBed baseBedEntity = ba.GetBlockEntity(bed) as BlockEntityBed;
                if (baseBedEntity == null)
                {
                    try
                    {
                        TreeAttribute mountTree = new TreeAttribute();
                        mountTree.SetInt("posx", bed.X);
                        mountTree.SetInt("posy", bed.InternalY);
                        mountTree.SetInt("posz", bed.Z);
                        baseBedEntity = BlockBed.GetMountable(sapi.World, mountTree) as BlockEntityBed;
                    }
                    catch { }
                }

                BlockFacing facing = BlockFacing.FromCode(selected.LastCodePart());
                string part = selected.LastCodePart(1) ?? string.Empty;
                BlockPos other = null;
                if (facing != null && string.Equals(part, "feet", StringComparison.OrdinalIgnoreCase))
                    other = bed.AddCopy(facing); // la cabecera está delante de los pies
                else if (facing != null && string.Equals(part, "head", StringComparison.OrdinalIgnoreCase))
                    other = bed.AddCopy(facing.Opposite);

                if (other != null && other.dimension == bed.dimension
                    && CompanionsModSystem.IsBedBlock(sapi.World, other))
                {
                    footprint.Add(other);
                    return footprint;
                }

                // Algunas camas moddeadas exponen el par con sufijos head/feet
                // aunque la posición persistida apunte a una mitad sin sufijo estándar.
                foreach (BlockFacing side in BlockFacing.HORIZONTALS)
                {
                    BlockPos candidate = bed.AddCopy(side);
                    Block candidateBlock = ba.GetBlock(candidate);
                    if (candidateBlock?.Code == null
                        || !CompanionsModSystem.IsBedBlock(sapi.World, candidate)) continue;

                    if (baseBedEntity != null)
                    {
                        BlockEntityBed candidateBedEntity = ba.GetBlockEntity(candidate) as BlockEntityBed;
                        if (candidateBedEntity == null)
                        {
                            try
                            {
                                TreeAttribute candidateMount = new TreeAttribute();
                                candidateMount.SetInt("posx", candidate.X);
                                candidateMount.SetInt("posy", candidate.InternalY);
                                candidateMount.SetInt("posz", candidate.Z);
                                candidateBedEntity = BlockBed.GetMountable(sapi.World, candidateMount) as BlockEntityBed;
                            }
                            catch { }
                        }
                        if (candidateBedEntity != null
                            && (ReferenceEquals(candidateBedEntity, baseBedEntity)
                                || (candidateBedEntity.Pos != null && baseBedEntity.Pos != null
                                    && candidateBedEntity.Pos.Equals(baseBedEntity.Pos))))
                        {
                            footprint.Add(candidate);
                            break;
                        }
                    }

                    string candidatePart = candidateBlock.LastCodePart(1) ?? string.Empty;
                    BlockFacing candidateFacing = BlockFacing.FromCode(candidateBlock.LastCodePart());
                    bool formsPair = false;
                    if (candidateFacing != null)
                    {
                        if (string.Equals(candidatePart, "feet", StringComparison.OrdinalIgnoreCase))
                            formsPair = candidate.AddCopy(candidateFacing).Equals(bed);
                        else if (string.Equals(candidatePart, "head", StringComparison.OrdinalIgnoreCase))
                            formsPair = candidate.AddCopy(candidateFacing.Opposite).Equals(bed);
                    }
                    if (formsPair)
                    {
                        footprint.Add(candidate);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                LogCd("bed-footprint", 30f, "no pude resolver todas las mitades de la cama; usaré la posición asignada: " + ex.Message);
            }
            return footprint;
        }

        /// <summary>Solo acepta una superficie lateral real a cualquiera de las casillas de la cama.</summary>
        bool IsBedApproachStand(Vec3d stand, List<BlockPos> footprint)
        {
            if (stand == null || footprint == null || footprint.Count == 0) return false;
            int sx = (int)Math.Floor(stand.X);
            int sz = (int)Math.Floor(stand.Z);
            foreach (BlockPos part in footprint)
            {
                if (part == null || part.dimension != entity.Pos.Dimension) continue;
                int dx = Math.Abs(sx - part.X);
                int dz = Math.Abs(sz - part.Z);
                if (dx + dz != 1) continue; // no diagonales ni casillas ocupadas por la cama
                // La superficie debe quedar a la altura del suelo de la cama,
                // permitiendo un escalón natural, pero no pisos/remates muy alejados.
                if (Math.Abs(stand.Y - (part.Y + 1.0)) > 0.85) continue;
                return true;
            }
            return false;
        }

        bool IsAlreadyAtBedStand(Vec3d stand, List<BlockPos> footprint)
        {
            if (stand == null || !IsBedApproachStand(entity.Pos.XYZ, footprint)) return false;
            int currentX = (int)Math.Floor(entity.Pos.X);
            int currentY = (int)Math.Floor(entity.Pos.Y);
            int currentZ = (int)Math.Floor(entity.Pos.Z);
            int targetX = (int)Math.Floor(stand.X);
            int targetZ = (int)Math.Floor(stand.Z);
            return currentX == targetX && currentZ == targetZ
                && Math.Abs(entity.Pos.Y - stand.Y) <= 0.85
                && TryStand(currentX, currentY, currentZ, out double surface, out BlockPos door, out bool ladder)
                && door == null && !ladder && Math.Abs(surface - entity.Pos.Y) <= 0.45;
        }

        bool IsAtUsableBedApproach(List<BlockPos> footprint)
        {
            if (!IsBedApproachStand(entity.Pos.XYZ, footprint)) return false;
            int x = (int)Math.Floor(entity.Pos.X);
            int y = (int)Math.Floor(entity.Pos.Y);
            int z = (int)Math.Floor(entity.Pos.Z);
            return TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)
                && door == null && !ladder && Math.Abs(surface - entity.Pos.Y) <= 0.45;
        }

        bool DoSleep()
        {
            // La protección temporal tiene prioridad absoluta sobre el descanso.
            // Este guard defensivo impide iniciar o mantener un viaje a la cama
            // aunque otro flujo vuelva a invocar DoSleep durante la tormenta.
            if (temporalStormSafetyActive)
            {
                CancelSleepState("StormSafety tiene prioridad sobre el descanso", wakeCommittedSleep: true);
                return false;
            }

            // El compromiso se valida en HiredCritical. No volver a consultar la cama
            // cada tick: un chunk descargado o una edición del bloque no debe despertar
            // al acompañante antes del amanecer.
            if (sleeping) return true;

            bool escortMode = comp?.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Escort;
            if (comp?.IsHired != true || !IsNight()
                || comp.Order == CompanionOrder.Follow
                || comp.Order == CompanionOrder.Pause
                || escortMode
                || !ShouldPrioritizeNightSleep(comp.Order, escortMode))
            {
                CancelSleepState("las condiciones actuales no permiten iniciar el descanso", wakeCommittedSleep: false);
                return false;
            }

            BlockPos bed = comp.BedPos;
            if (bed == null) return false;
            // Una asignación en otro chunk/dimensión no es prueba de que la cama haya
            // desaparecido. No borrarla por una lectura temporalmente no disponible.
            if (bed.dimension != entity.Pos.Dimension)
            {
                if (bedTrip) StopNav();
                bedTrip = false;
                bedStand = null;
                bedPreparedPath = null;
                bedFor = null;
                bedRetryTimer = Math.Max(bedRetryTimer, 10f);
                LogCd("sleep-bed-dimension", 60f, "la cama asignada está en otra dimensión; conservo la asignación y no intento dormir aquí");
                return false;
            }
            IBlockAccessor bedAccessor = sapi.World.BlockAccessor;
            if (bedAccessor.GetChunkAtBlockPos(bed) == null)
            {
                if (bedTrip) StopNav();
                bedTrip = false;
                bedStand = null;
                bedPreparedPath = null;
                bedFor = null;
                bedRetryTimer = Math.Max(bedRetryTimer, 3f);
                LogCd("sleep-bed-unloaded", 30f, "el chunk de la cama asignada aún no está cargado; conservo la asignación y reintentaré");
                return false;
            }
            if (!CompanionsModSystem.IsBedBlock(sapi.World, bed))
            {
                comp.ClearBed();
                bedFor = null;
                bedStand = null;
                bedPreparedPath = null;
                bedTrip = false;
                bedRetryTimer = 0;
                Log("la posición asignada ya no contiene una cama válida; elimino la asignación");
                return false;
            }

            // Mantiene el cooldown de la corrección antigua de cama, pero nunca
            // conserva una ruta/stand que haya sido rechazado o haya fallado.
            if (bedRetryTimer > 0)
            {
                if (bedTrip) StopNav();
                bedTrip = false;
                bedPreparedPath = null;
                return false;
            }

            if (bedFor == null || !bedFor.Equals(bed))
            {
                bedFor = bed.Copy();
                bedStand = null;
                bedPreparedPath = null;
            }

            List<BlockPos> bedFootprint = GetBedFootprint(bed);
            if (bedFootprint.Count == 0) bedFootprint.Add(bed.Copy());

            // El bloque pudo rotarse, reemplazarse o perder apoyo desde la última
            // búsqueda. No reutilizar un punto/ruta que ya no rodea la cama real.
            if (bedStand != null)
            {
                int cachedX = (int)Math.Floor(bedStand.X);
                int cachedY = (int)Math.Floor(bedStand.Y);
                int cachedZ = (int)Math.Floor(bedStand.Z);
                bool cachedStandValid = IsBedApproachStand(bedStand, bedFootprint)
                    && TryStand(cachedX, cachedY, cachedZ, out double cachedSurface,
                        out BlockPos cachedDoor, out bool cachedLadder)
                    && cachedDoor == null && !cachedLadder
                    && Math.Abs(cachedSurface - bedStand.Y) <= 0.45;
                if (!cachedStandValid)
                {
                    if (bedTrip) StopNav();
                    bedTrip = false;
                    bedStand = null;
                    bedPreparedPath = null;
                }
            }

            if (!IsAtUsableBedApproach(bedFootprint))
            {
                if (bedStand == null || bedPreparedPath == null)
                {
                    bedStand = FindAccessibleStandNear(bed, 3, true, 8, null,
                        candidate => IsBedApproachStand(candidate, bedFootprint), 0.25,
                        out bedPreparedPath, rejectEmptyPathOutsideArrival: false,
                        allowAlreadyReachedStand: true, requireDifferentStartNodeAsGoal: true,
                        goalHeightToleranceOverride: 0.45, pathExpansionLimit: 2400);
                }

                if (bedStand == null || bedPreparedPath == null)
                {
                    if (bedTrip) StopNav();
                    bedTrip = false;
                    bedFor = null;
                    bedStand = null;
                    bedPreparedPath = null;
                    bedRetryTimer = 10f; // conservar el enfriamiento del parche de cama ya existente
                    LogCd("bedaccess", 20f, "ningún acceso lateral a la cama superó TryStand y A*; descarto los puntos y volveré a buscar");
                    return false;
                }

                if (!IsAlreadyAtBedStand(bedStand, bedFootprint))
                {
                    if (!bedTrip)
                    {
                        CompleteGuardInterest(false);
                        guardWaypoint = null;
                        guardWaypointPause = 0;
                        if (!SuspendSkinForPriorityInterruption("viaje a descansar"))
                            ResetJob();
                        SetHeld(null);
                        bedTrip = true;
                    }
                    // Ejecuta exactamente la ruta confirmada; no vuelve a escoger
                    // el mismo punto por geometría ni lanza un A* distinto cada tick.
                    GoToWithPreparedPath(bedStand, WalkSpeed, 0.35f, bedPreparedPath);
                    return true;
                }
            }
            PrepNav();
            int standX = (int)Math.Floor(entity.Pos.X);
            int standY = (int)Math.Floor(entity.Pos.Y);
            int standZ = (int)Math.Floor(entity.Pos.Z);
            if (!IsAtUsableBedApproach(bedFootprint)
                || !TryStand(standX, standY, standZ, out double actualSleepSurface,
                    out BlockPos sleepDoor, out bool sleepLadder)
                || sleepDoor != null || sleepLadder
                || Math.Abs(actualSleepSurface - entity.Pos.Y) > 0.45)
            {
                StopNav();
                bedTrip = false;
                bedFor = null;
                bedStand = null;
                bedPreparedPath = null;
                bedRetryTimer = 3f;
                LogCd("bed-stand-invalid", 15f,
                    "no inicio el descanso: el punto junto a la cama no tiene apoyo estable; buscaré otra posición lateral");
                return false;
            }

            StopNav();
            CompleteGuardInterest(false);
            guardWaypoint = null;
            guardWaypointPause = 0;
            bedTrip = false;
            bedPreparedPath = null;
            if (!sleeping)
            {
                // Despedida únicamente al iniciar el descanso real junto a la cama.
                // No se dispara al entrar en la ventana nocturna ni durante un viaje fallido.
                TrySpeakGoodnight();
                sleeping = true;
                // La posición real del NPC acaba de superar TryStand y la tolerancia
                // de llegada. Guardar su punto exacto evita un salto lateral innecesario
                // al despertar si quedó unos centímetros fuera del centro de bedStand.
                sleepReturn = entity.Pos.XYZ.Clone();
                sleepReturnYaw = entity.Pos.Yaw;
                comp.PersistSleepState(sleepReturn, sleepReturnYaw);
                SetHeld(null);
                bool vanillaBedPose = TryGetVanillaBedSleepPose(
                    bed, out double sleepX, out double sleepY, out double sleepZ, out float sleepYaw);
                entity.TeleportToDouble(sleepX, sleepY, sleepZ);
                entity.Pos.Yaw = sleepYaw;
                Log("durmiendo en la cama " + bed + (vanillaBedPose
                    ? "; posición y orientación vanilla del cabecero aplicadas"
                    : "; uso la posición central de respaldo porque no pude resolver el asiento vanilla"));
                StartAnim("sleep");
            }
            return true;
        }

        void WakeUp(bool naturalMorning = false)
        {
            bool wasSleeping = sleeping;
            if (sleeping && sleepReturn != null)
            {
                entity.TeleportToDouble(sleepReturn.X, sleepReturn.Y, sleepReturn.Z);
                entity.Pos.Yaw = sleepReturnYaw;
                sleepReturn = null;
            }
            sleeping = false;
            comp.ClearPersistedSleepState();
            bedTrip = false;
            bedRetryTimer = 0;
            bedStand = null;
            bedFor = null;
            bedPreparedPath = null;
            StopAnim("sleep");
            if (wasSleeping && naturalMorning)
                companionMorningGreetingPending = true;
        }

        // =====================================================================
        // Almacenar en el cofre: caminar hasta él, abrirlo, pasar las pilas una a una, cerrarlo.
        // Nunca tira nada al suelo.
        // =====================================================================
        bool CanDeposit()
        {
            // La posición asignada es el único destino permitido. Los cooldowns solo
            // aplazan el reintento de ese mismo contenedor; no habilitan sustitutos.
            return comp.StoragePos != null && depositBlockedUntil <= 0;
        }




        /// <summary>Porcentaje de ranuras de botín ocupadas; equipo y mochilas no cuentan.</summary>
        bool IsStorageAt75Percent()
        {
            InventoryGeneric inv = comp.GearInventory;
            int capacity = CompanionGear.StorageCapacity(inv);
            if (capacity <= 0) return false;

            int occupiedLootSlots = 0;
            for (int i = 0; i < capacity; i++)
            {
                ItemStack stack = inv[CompanionGear.StorageStart + i].Itemstack;
                if (stack != null && !CompanionGear.IsEquipmentLike(stack)) occupiedLootSlots++;
            }

            return occupiedLootSlots >= Math.Ceiling(capacity * 0.75d);
        }

        /// <summary>Hay botín (no equipo, ni comida ni curas de sus ranuras) en la mochila.</summary>
        bool HasLoot()
        {
            InventoryGeneric inv = comp?.GearInventory;
            if (inv == null) return false;
            int cap = CompanionGear.StorageCapacity(inv);
            for (int i = 0; i < cap; i++)
            {
                ItemStack st = inv[CompanionGear.StorageStart + i].Itemstack;
                if (st != null && !CompanionGear.IsEquipmentLike(st)) return true;
            }
            return false;
        }

        bool HasStorageOverflowRequest()
        {
            return entity?.WatchedAttributes != null
                && entity.WatchedAttributes.GetBool(StorageOverflowPendingAttribute, false);
        }

        /// <summary>
        /// La marca solo permanece mientras exista botín en la mochila. Si el jugador
        /// vacía manualmente el inventario, se limpia para que Deposit pueda liberarse.
        /// Si GearInventory aún no está inicializado durante la carga, conservamos la
        /// marca hasta que la primera lectura válida pueda comprobarlo.
        /// </summary>
        bool HasStorageOverflowPending()
        {
            if (!HasStorageOverflowRequest()) return false;
            if (comp?.GearInventory == null) return true;
            if (HasLoot()) return true;
            SetStorageOverflowPending(false);
            return false;
        }

        void SetStorageOverflowPending(bool pending)
        {
            if (entity?.WatchedAttributes == null) return;
            bool current = entity.WatchedAttributes.GetBool(StorageOverflowPendingAttribute, false);
            if (current == pending) return;
            entity.WatchedAttributes.SetBool(StorageOverflowPendingAttribute, pending);
            entity.WatchedAttributes.MarkPathDirty(StorageOverflowPendingAttribute);
        }

        void RegisterStorageOverflowIfNeeded(int leftoverCount)
        {
            if (leftoverCount <= 0 || comp == null || !comp.IsHired || !HasLoot()) return;
            bool wasPending = HasStorageOverflowRequest();
            SetStorageOverflowPending(true);
            if (!wasPending)
            {
                // Un intento anterior del mismo cofre no debe retrasar una carga nueva
                // que acaba de desbordarse en una pila concreta.
                depositBlockedUntil = 0f;
                autoDepositTimer = 0f;
            }
            LogCd("storage-overflow-detected", 10f,
                "desbordamiento real detectado al insertar una pila; queda botín dentro de la mochila; libresEquivalentes="
                + FreeStorageSlots().ToString("0.00") + "; cofreAsignado=" + (comp.StoragePos != null));
            if (!wasPending)
            {
                if (comp.StoragePos == null) Say("msg-bag-full", 120);
                else LogCd("storage-overflow-assigned-chest", 10f,
                    "la pila excedente quedó en el suelo; el botín ya guardado se descargará en el cofre asignado "
                    + comp.StoragePos + "; no se solicita reasignación");
            }
        }

        // El contenedor asignado es el único destino. Los rechazos se registran para
        // diagnóstico y el cooldown depositBlockedUntil programa el siguiente intento;
        // no se conserva una lista de candidatos ni se busca un sustituto por proximidad.
        void RejectStoragePosition(BlockPos pos, string reason)
        {
            if (pos == null) return;
            LogCd("storage-reject-" + pos.X + "-" + pos.Y + "-" + pos.Z, 20f,
                "se aplazó el intento del único cofre asignado " + pos + ": " + (reason ?? "acceso no válido"));
        }

        bool ChestCanAcceptLoot(IInventory chestInv, out bool empty, bool allowLockedPreview = false)
        {
            return ChestCanAcceptLoot(chestInv, out empty, out _, allowLockedPreview);
        }

        bool ChestCanAcceptLoot(IInventory chestInv, out bool empty, out int compatibleStacks,
            bool allowLockedPreview = false)
        {
            empty = true;
            compatibleStacks = 0;
            if (chestInv == null) return false;
            InventoryGeneric bag = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(bag);
            for (int i = 0; i < chestInv.Count; i++)
                if (chestInv[i]?.Itemstack != null) { empty = false; break; }

            bool previewLockedInventory = allowLockedPreview && chestInv.PutLocked;
            for (int bi = 0; bi < cap; bi++)
            {
                ItemSlot from = bag[CompanionGear.StorageStart + bi];
                ItemStack stack = from?.Itemstack;
                if (stack == null || CompanionGear.IsEquipmentLike(stack)) continue;
                bool stackFits = false;
                for (int ci = 0; ci < chestInv.Count; ci++)
                {
                    ItemSlot to = chestInv[ci];
                    if (to == null) continue;

                    if (!previewLockedInventory)
                    {
                        // Comprobación definitiva: respeta restricciones del slot,
                        // inventario, etiquetas, categoría y espacio real.
                        if (!to.CanHold(from) || !to.CanTakeFrom(from)) continue;
                    }
                    else
                    {
                        // Algunos contenedores ponen PutLocked hasta recibir Open().
                        // Antes de abrir, se estima compatibilidad sin modificar el
                        // bloqueo. La validación estricta se repite después de OpenLid.
                        if (stack.Collectible == null
                            || (stack.Collectible.GetStorageFlags(stack) & to.StorageType) <= 0)
                            continue;
                        if (!to.CanStoreTags.IsEmpty
                            && !stack.Collectible.GetTags(stack).Overlaps(to.CanStoreTags))
                            continue;
                        if (to.GetRemainingSlotSpace(stack) <= 0) continue;
                        if (to.Inventory != null && !to.Inventory.CanContain(to, from)) continue;
                        if (to.Itemstack != null
                            && (to.Itemstack.Collectible == null
                                || to.Itemstack.Collectible.GetMergableQuantity(
                                    to.Itemstack, stack, EnumMergePriority.AutoMerge) <= 0))
                            continue;
                    }

                    if (to.Itemstack == null
                        || (to.Itemstack.Equals(sapi.World, stack, GlobalConstants.IgnoredStackAttributes)
                            && to.GetRemainingSlotSpace(stack) > 0))
                    {
                        stackFits = true;
                        break;
                    }
                }
                if (stackFits) compatibleStacks++;
            }
            return compatibleStacks > 0;
        }

        bool CanOwnerUseStorageClaim(BlockPos pos, out IPlayer owner, out string reason)
        {
            owner = null;
            reason = null;
            owner = sapi.World.PlayerByUid(comp.OwnerUid);
            // Sin el propietario conectado no existe una identidad autenticada con la
            // que consultar las ACL ni abrir el inventario. No suponemos permiso.
            if (owner == null)
            {
                reason = "propietario desconectado; no puedo verificar el permiso de uso";
                return false;
            }

            try
            {
                ILandClaimAPI claims = sapi.World.Claims;
                if (claims != null)
                {
                    EnumWorldAccessResponse claimAccess = claims.TestAccess(
                        owner, pos, EnumBlockAccessFlags.Use);
                    if (claimAccess != EnumWorldAccessResponse.Granted)
                    {
                        reason = "permisos de parcela/uso: " + claimAccess;
                        return false;
                    }
                }
            }
            catch (Exception e)
            {
                reason = "falló la comprobación de permisos de parcela: " + e.Message;
                return false;
            }
            return true;
        }

        bool CanOwnerAccessStorageContainer(IInventory inventory, BlockPos pos,
            EntityPos accessPosition, out string reason)
        {
            reason = null;
            if (!CanOwnerUseStorageClaim(pos, out IPlayer owner, out reason)) return false;

            try
            {
                // Esta llamada requiere la posición real del actor que intenta abrir
                // el contenedor. Durante la búsqueda se usa la cara candidata; nunca
                // la posición lejana desde la que comenzó la búsqueda.
                EntityPos actorPosition = accessPosition ?? entity.Pos;
                if (inventory is InventoryBase inventoryBase
                    && !inventoryBase.CanPlayerAccess(owner, actorPosition))
                {
                    reason = "InventoryBase.CanPlayerAccess rechazó esta cara de interacción";
                    return false;
                }
            }
            catch (Exception e)
            {
                reason = "falló la comprobación de acceso al inventario: " + e.Message;
                return false;
            }
            return true;
        }

        bool CanOwnerModifyStorageContainer(IInventory inventory, out string reason)
        {
            reason = null;
            IPlayer owner = sapi.World.PlayerByUid(comp.OwnerUid);
            // La transferencia exige un propietario conectado y un inventario abierto
            // bajo su identidad. Si no está disponible, no modificamos el contenedor.
            if (owner == null)
            {
                reason = "propietario desconectado; no puedo abrir/modificar el inventario en su nombre";
                return false;
            }

            try
            {
                if (!inventory.HasOpened(owner))
                {
                    reason = "el inventario no confirmó Open() para el propietario";
                    return false;
                }
                if (inventory is InventoryBase inventoryBase
                    && !inventoryBase.CanPlayerModify(owner, entity.Pos))
                {
                    reason = "InventoryBase.CanPlayerModify rechazó la transferencia después de Open()";
                    return false;
                }
            }
            catch (Exception e)
            {
                reason = "falló la comprobación de permisos de modificación: " + e.Message;
                return false;
            }
            return true;
        }

        bool TryGetStorageContainer(BlockPos chest, out IBlockEntityContainer container, out string reason)
        {
            container = null;
            reason = null;
            if (chest == null)
            {
                reason = "posición no asignada";
                return false;
            }
            if (chest.dimension != entity.Pos.Dimension)
            {
                reason = "el cofre está en otra dimensión";
                return false;
            }
            IBlockAccessor blockAccessor = sapi.World.BlockAccessor;
            if (blockAccessor.GetChunkAtBlockPos(chest) == null)
            {
                reason = "el chunk del cofre todavía no está cargado";
                return false;
            }

            Block block = blockAccessor.GetBlock(chest);
            if (block == null || block.Id == 0)
            {
                reason = "la posición asignada ahora está vacía";
                return false;
            }
            container = blockAccessor.GetBlockEntity(chest) as IBlockEntityContainer;
            if (container == null)
            {
                reason = "el bloque ya no implementa IBlockEntityContainer";
                return false;
            }
            if (container.Inventory == null)
            {
                reason = "el contenedor no tiene inventario disponible";
                container = null;
                return false;
            }
            if (CompanionGear.IsGroundStorage(container))
            {
                reason = "el almacenamiento en el suelo no es compatible";
                container = null;
                return false;
            }
            if (!CanOwnerUseStorageClaim(chest, out _, out reason))
            {
                container = null;
                return false;
            }
            return true;
        }

        bool ChestRouteEndsAtStand(List<PathStep> route, Vec3d stand)
        {
            if (route == null || route.Count == 0 || stand == null) return false;
            PathStep last = route[route.Count - 1];
            double dx = last.Target.X - stand.X;
            double dz = last.Target.Z - stand.Z;
            return dx * dx + dz * dz <= 0.01 * 0.01
                && Math.Abs(last.Target.Y - stand.Y) <= 0.08;
        }

        /// <summary>
        /// Busca una superficie transitable en una de las cuatro caras del contenedor.
        /// A diferencia de una mera proximidad, exige que A* termine en la celda y altura
        /// exactas de la cara, y conserva la misma ruta que se usará al caminar.
        /// </summary>
        Vec3d FindAccessibleChestStand(BlockPos chest, int maxPathChecks = 12)
        {
            return FindAccessibleChestStand(chest, maxPathChecks, out _, out _);
        }

        Vec3d FindAccessibleChestStand(BlockPos chest, int maxPathChecks,
            out List<PathStep> confirmedRoute, out string failureReason)
        {
            confirmedRoute = null;
            failureReason = null;
            if (chest == null)
            {
                failureReason = "posición de cofre nula";
                return null;
            }

            PrepNav();
            if (!TryGetStorageContainer(chest, out IBlockEntityContainer targetContainer, out failureReason))
                return null;

            Vec3d me = entity.Pos.XYZ;
            var candidates = new List<(Vec3d stand, double score)>();
            int[,] directions = { { 1, 0 }, { -1, 0 }, { 0, 1 }, { 0, -1 } };
            int geometryRejected = 0;
            int permissionFaceRejected = 0;

            // El acceso es por una celda cardinal contigua. No se acepta estar en
            // diagonal ni simplemente cerca del contenedor: debe existir suelo,
            // altura corporal libre y una cara concreta que el NPC pueda ocupar.
            for (int d = 0; d < directions.GetLength(0); d++)
            {
                int x = chest.X + directions[d, 0];
                int z = chest.Z + directions[d, 1];
                for (int dy = -1; dy <= 1; dy++)
                {
                    int y = chest.Y + dy;
                    if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder))
                    {
                        geometryRejected++;
                        continue;
                    }
                    if (door != null || ladder)
                    {
                        geometryRejected++;
                        continue;
                    }
                    if (Math.Abs(surface - (chest.Y + 0.5)) > 1.6)
                    {
                        geometryRejected++;
                        continue;
                    }

                    Vec3d stand = new Vec3d(x + 0.5, surface, z + 0.5);
                    EntityPos predictedActorPosition = new EntityPos(stand.X, stand.Y, stand.Z,
                        entity.Pos.Yaw, entity.Pos.Pitch, entity.Pos.Roll)
                    {
                        Dimension = entity.Pos.Dimension
                    };
                    if (!CanOwnerAccessStorageContainer(targetContainer.Inventory, chest,
                        predictedActorPosition, out string faceAccessReason))
                    {
                        permissionFaceRejected++;
                        LogCd("deposit-face-permission-rejected-" + chest + "-" + x + "-" + y + "-" + z,
                            15f,
                            "descarto esta cara porque el inventario no permite acceder desde esa posición; cara="
                            + stand + "; motivo=" + (faceAccessReason ?? "acceso denegado"));
                        continue;
                    }
                    double distance = me.SquareDistanceTo(stand.X, stand.Y, stand.Z);
                    double verticalPenalty = Math.Abs(surface - (chest.Y + 0.5)) * 4.0;
                    candidates.Add((stand, distance + verticalPenalty));
                }
            }

            candidates.Sort((a, b) => a.score.CompareTo(b.score));
            int tested = 0;
            Vec3d bestStand = null;
            List<PathStep> bestRoute = null;
            double bestRouteCost = double.PositiveInfinity;
            string bestStats = null;
            foreach (var candidate in candidates)
            {
                if (IsAtChestInteractionFace(chest, candidate.stand))
                {
                    confirmedRoute = new List<PathStep>();
                    LogCd("deposit-face-already-reached", 10f,
                        "el NPC ya está en la celda cardinal exacta de interacción del contenedor; punto="
                        + candidate.stand + "; cofre=" + chest);
                    return candidate.stand;
                }

                if (tested >= Math.Max(1, maxPathChecks)) break;
                tested++;
                blockedCells.Clear();
                NavSearchStats stats = new NavSearchStats();
                List<PathStep> route = FindPath(me, candidate.stand, 0.20, MaxExpand, stats,
                    requireDifferentStartNodeAsGoal: true,
                    nodeFilter: null,
                    goalHeightToleranceOverride: 0.35,
                    requireStartNodeSameHorizontalCell: true);

                if (route != null && route.Count > 0 && ChestRouteEndsAtStand(route, candidate.stand))
                {
                    // El último waypoint debe alcanzarse dentro de la celda objetivo;
                    // evita que el seguidor termine en el límite de la celda contigua.
                    PathStep final = route[route.Count - 1];
                    final.Precise = true;
                    route[route.Count - 1] = final;
                    double routeCost = ChestRouteCost(me, route);
                    if (routeCost < bestRouteCost)
                    {
                        bestStand = candidate.stand;
                        bestRoute = route;
                        bestRouteCost = routeCost;
                        bestStats = stats.Summary();
                    }
                    continue;
                }

                string routeReason = route == null ? stats.Outcome : "la ruta no terminó en la celda/superficie exacta";
                LogCd("deposit-face-route-rejected-" + chest + "-" + tested, 10f,
                    "descarto una cara candidata del contenedor; cara=" + candidate.stand
                    + "; motivo=" + routeReason + "; " + stats.Summary());
            }

            if (bestRoute != null)
            {
                confirmedRoute = bestRoute;
                string face = ChestFaceName(chest, bestStand);
                LogCd("deposit-face-stand-" + chest, 10f,
                    "elegí la cara de acceso con menor recorrido A* confirmado; cofre=" + chest
                    + "; cara=" + face + " " + bestStand
                    + "; costeRuta=" + bestRouteCost.ToString("0.00")
                    + "; pasos=" + bestRoute.Count + "; carasProbadas=" + tested
                    + "; " + bestStats);
                return bestStand;
            }

            failureReason = candidates.Count == 0
                ? (permissionFaceRejected > 0
                    ? "ninguna cara transitable supera el permiso de acceso del inventario"
                    : "ninguna de las cuatro caras tiene una superficie corporalmente transitable")
                : "ninguna cara probada tiene una ruta A* que termine en su celda exacta";
            LogCd("deposit-face-search-failed-" + chest, 15f,
                "sin acceso físico confirmado al contenedor " + chest
                + "; caras candidatas=" + candidates.Count
                + "; descartes geométricos=" + geometryRejected
                + "; caras rechazadas por permiso=" + permissionFaceRejected
                + "; rutas probadas=" + tested
                + "; origen=" + me);
            return null;
        }

        double ChestRouteCost(Vec3d origin, List<PathStep> route)
        {
            if (origin == null || route == null) return double.PositiveInfinity;
            Vec3d previous = origin;
            double cost = 0;
            for (int i = 0; i < route.Count; i++)
            {
                PathStep step = route[i];
                double dx = step.Target.X - previous.X;
                double dy = step.Target.Y - previous.Y;
                double dz = step.Target.Z - previous.Z;
                cost += Math.Sqrt(dx * dx + dy * dy + dz * dz);
                // Si dos caras son casi igual de accesibles, preferir el trayecto
                // sencillo; el salto sigue siendo válido si ahorra una distancia real.
                if (step.Kind == StepKind.Leap) cost += 0.45 + 0.15 * step.LeapGapCells;
                else if (step.Kind == StepKind.Door) cost += 0.15;
                else if (step.Kind == StepKind.ClimbUp || step.Kind == StepKind.ClimbDown) cost += 0.10;
                previous = step.Target;
            }
            return cost;
        }

        string ChestFaceName(BlockPos chest, Vec3d stand)
        {
            int dx = (int)Math.Floor(stand.X) - chest.X;
            int dz = (int)Math.Floor(stand.Z) - chest.Z;
            if (dx > 0) return "este";
            if (dx < 0) return "oeste";
            if (dz > 0) return "sur";
            if (dz < 0) return "norte";
            return "no-cardinal";
        }

        bool IsDepositApproachRouteCurrent()
        {
            if (depositApproachPath == null || depositApproachOrigin == null) return false;
            Vec3d current = entity.Pos.XYZ;
            if ((int)Math.Floor(current.X) != (int)Math.Floor(depositApproachOrigin.X)
                || (int)Math.Floor(current.Z) != (int)Math.Floor(depositApproachOrigin.Z))
                return false;
            double dx = current.X - depositApproachOrigin.X;
            double dz = current.Z - depositApproachOrigin.Z;
            return dx * dx + dz * dz <= 0.35 * 0.35
                && Math.Abs(current.Y - depositApproachOrigin.Y) <= 0.45;
        }

        bool IsAtChestInteractionFace(BlockPos chest, Vec3d expectedStand)
        {
            if (chest == null || expectedStand == null || entity?.Pos == null) return false;
            if (chest.dimension != entity.Pos.Dimension) return false;

            int standX = (int)Math.Floor(expectedStand.X);
            int standZ = (int)Math.Floor(expectedStand.Z);
            int faceDistance = Math.Abs(standX - chest.X) + Math.Abs(standZ - chest.Z);
            if (faceDistance != 1) return false;

            // La coordenada continua debe pertenecer a la misma celda que la cara
            // validada. Estar a menos de un bloque del centro no basta: puede ser
            // otra celda, justo el falso positivo que producía el bucle de aproximación.
            int currentX = (int)Math.Floor(entity.Pos.X);
            int currentZ = (int)Math.Floor(entity.Pos.Z);
            if (currentX != standX || currentZ != standZ) return false;

            Vec3d chestCenter = new Vec3d(chest.X + 0.5, chest.Y + 0.5, chest.Z + 0.5);
            double dx = entity.Pos.X - chestCenter.X;
            double dz = entity.Pos.Z - chestCenter.Z;
            return Reached(expectedStand, 0.75, 0.45)
                && dx * dx + dz * dz <= 1.85 * 1.85
                && Math.Abs(entity.Pos.Y - chestCenter.Y) <= 1.8;
        }

        void DoDeposit()
        {
            if (!TaskCoordinatorRequireOwner(AutonomyIntent.Deposit, "DoDeposit")) return;
            // Si el jugador vació la mochila durante la aproximación/transferencia,
            // cerrar ahora el inventario abierto y terminar la sesión sin volver a
            // abrir un cofre vacío ni conservar una ruta logística zombi.
            if (!HasLoot())
            {
                CloseLid();
                depPhase = DepPhase.Approach;
                depTimer = 0f;
                depositing = false;
                deliveringToOwner = false;
                depositFor = null;
                depositStand = null;
                depositApproachPath = null;
                depositApproachOrigin = null;
                depSkipped.Clear();
                SetStorageOverflowPending(false);
                return;
            }
            BlockPos chest = comp.StoragePos;
            if (chest == null) { depositing = false; return; }

            if (!TryGetStorageContainer(chest, out IBlockEntityContainer assignedContainer, out string storageReason))
            {
                CloseLid();
                depPhase = DepPhase.Approach;
                depTimer = 0f;
                depositApproachPath = null;
                depositApproachOrigin = null;
                depositStand = null;
                depositFor = null;

                // Un chunk no cargado o una dimensión distinta representan falta de
                // observación, no un cofre destruido. Conservamos la asignación y
                // reintentamos después, sin planificar sobre datos desconocidos.
                if (storageReason == "el chunk del cofre todavía no está cargado"
                    || storageReason == "el cofre está en otra dimensión")
                {
                    // No insistir cada tick en un chunk que todavía no está cargado.
                    // Conservamos la asignación y reintentamos exactamente ese contenedor.
                    depositBlockedUntil = Math.Max(depositBlockedUntil, 15f);
                    depositing = false;
                    LogCd("deposit-storage-unobserved", 15f,
                        "no puedo observar el cofre asignado; conservo su posición y reintentaré ese mismo destino: "
                        + chest + "; motivo=" + storageReason);
                    return;
                }

                if (storageReason == "propietario desconectado; no puedo verificar el permiso de uso")
                {
                    // Sin propietario conectado no se pueden comprobar las ACL de ningún
                    // cofre. No hacemos un barrido inútil ni descartamos la asignación.
                    depositBlockedUntil = Math.Max(depositBlockedUntil, 5f);
                    depositing = false;
                    LogCd("deposit-storage-owner-offline", 15f,
                        "conservo el cofre asignado; reintentaré cuando el propietario pueda autenticar el acceso: "
                        + chest);
                    return;
                }

                Log("el contenedor asignado dejó de ser válido; posición=" + chest + "; motivo=" + storageReason);
                comp.ClearStorage();
                lastStorageFor = null;
                depositing = false;
                depositBlockedUntil = 0f;
                depositBlockedUntil = 15f;
                Say(storageReason == "el almacenamiento en el suelo no es compatible"
                    ? "msg-storage-ground-unsupported" : "msg-storage-assign-required", 120);
                return;
            }

            var chestCenter = new Vec3d(chest.X + 0.5, chest.Y + 0.5, chest.Z + 0.5);

            // La apertura y la transferencia exigen estar físicamente en la celda de
            // una cara adyacente. La mera distancia al centro no demuestra acceso.
            if (depPhase != DepPhase.Approach
                && (depositFor == null || !depositFor.Equals(chest)
                    || !IsAtChestInteractionFace(chest, depositStand)))
            {
                CloseLid();
                depPhase = DepPhase.Approach;
                depTimer = 0f;
                depositStand = null;
                depositFor = null;
                depositApproachPath = null;
                depositApproachOrigin = null;
                LogCd("deposit-face-access-lost", 5f,
                    "perdí el acceso físico por la cara del contenedor; cerraré y volveré a validar la aproximación");
                return;
            }

            if (depPhase == DepPhase.Approach)
            {
                if (depositFor == null || !depositFor.Equals(chest) || depositStand == null)
                {
                    depositFor = chest.Copy();
                    depositStand = FindAccessibleChestStand(chest, 12,
                        out depositApproachPath, out string standAccessReason);
                    depositApproachOrigin = depositApproachPath != null ? entity.Pos.XYZ.Clone() : null;
                    if (depositStand == null) LogCd("deposit-stand-rejected", 10f,
                        "el contenedor está detectado, pero no hay una cara con ruta A* exacta; cofre="
                        + chest + "; motivo=" + (standAccessReason ?? "sin motivo"));

                    // Un bloqueo de la ruta de trabajo anterior no debe impedir esta
                    // aproximación, porque la nueva ruta ya fue validada para el cofre.
                    if (depositStand != null && noPathTarget != null
                        && noPathTarget.DistanceTo(depositStand) < 3.0)
                    {
                        noPathTarget = null;
                        noPathUntilMs = 0;
                        blockedCells.Clear();
                        LogCd("deposit-clear-stale-path", 10f,
                            "limpié el bloqueo de una ruta anterior para acercarme al contenedor");
                    }
                }

                if (depositStand == null)
                {
                    RejectStoragePosition(chest,
                        "no encontré una cara con ruta A* confirmada junto al contenedor");
                    LogCd("deposit-stand", 20f,
                        "no encuentro una cara adyacente con ruta confirmada para el cofre asignado; conservaré el botín y reintentaré ese mismo destino");
                    depositBlockedUntil = 45f;
                    autoDepositTimer = 0f;
                    plantWorkCompletionNeedsDifferentChest = false;
                    depositing = false;
                    Say("msg-chest-unreachable", 120);
                    return;
                }

                if (!IsAtChestInteractionFace(chest, depositStand))
                {
                    // Si la ruta prevalidada ya está caminándose, no recalcularla cada
                    // tick. Se conserva exactamente el mismo destino que aprobó A*.
                    if (navigating && navTarget != null
                        && navTarget.DistanceTo(depositStand) < 0.45)
                        return;

                    // Si la ruta anterior terminó sin alcanzar la cara, se vuelve a
                    // validar desde la posición actual; no se acepta la cercanía como éxito.
                    if (depositApproachPath != null && !IsDepositApproachRouteCurrent())
                    {
                        depositApproachPath = null;
                        depositApproachOrigin = null;
                        LogCd("deposit-stale-prepared-route", 10f,
                            "la ruta preparada ya no parte de mi posición actual; volveré a validar el acceso al cofre");
                    }
                    if (depositApproachPath == null)
                    {
                        depositStand = FindAccessibleChestStand(chest, 12,
                            out depositApproachPath, out string retryReason);
                        depositApproachOrigin = depositApproachPath != null ? entity.Pos.XYZ.Clone() : null;
                        if (depositStand == null)
                        {
                            RejectStoragePosition(chest,
                                "la revalidación A* desde la posición actual no encontró una cara accesible: "
                                + (retryReason ?? "sin motivo"));
                            depositFor = null;
                            LogCd("deposit-replan-no-face", 10f,
                                "la ruta anterior no terminó en la cara del contenedor y no pude validar otra para el cofre asignado; motivo="
                                + (retryReason ?? "sin motivo") + "; conservaré el botín y reintentaré ese mismo destino");
                            depositBlockedUntil = Math.Max(depositBlockedUntil, 20f);
                            depositing = false;
                            Say("msg-chest-unreachable", 120);
                            return;
                        }
                        if (IsAtChestInteractionFace(chest, depositStand))
                        {
                            depositApproachPath = null;
                            depositApproachOrigin = null;
                        }
                    }

                    if (depositApproachPath != null && depositApproachPath.Count > 0)
                    {
                        if (ShouldPreserveGuardCombatClimbTransition()) return;
                        List<PathStep> confirmedRoute = depositApproachPath;
                        GoToWithPreparedPath(depositStand, WalkSpeed, 0.10f, confirmedRoute);
                        depositApproachPath = null;
                        depositApproachOrigin = null;
                        if (!navigating && !IsAtChestInteractionFace(chest, depositStand))
                        {
                            depositStand = null;
                            depositFor = null;
                            LogCd("deposit-prepared-route-not-started", 5f,
                                "la ruta validada al contenedor no se inició; volveré a buscar una cara desde mi posición actual");
                        }
                    }
                    else if (!IsAtChestInteractionFace(chest, depositStand))
                    {
                        // Una ruta vacía nunca demuestra acceso por sí sola: solo es
                        // válida cuando IsAtChestInteractionFace confirmó la celda real.
                        depositStand = null;
                        depositFor = null;
                        depositApproachPath = null;
                        depositApproachOrigin = null;
                        LogCd("deposit-empty-route-rejected", 5f,
                            "rechacé una ruta vacía porque el NPC todavía no está en la celda de interacción del contenedor");
                    }
                    return;
                }

                StopNav();
                depositApproachPath = null;
                depositApproachOrigin = null;
                SetHeld(null);
                FaceTowards(chestCenter.X, chestCenter.Z);
                if (!CanOwnerAccessStorageContainer(assignedContainer.Inventory, chest,
                    entity.Pos, out string accessReason))
                {
                    depPhase = DepPhase.Approach;
                    depTimer = 0f;
                    depositStand = null;
                    depositFor = null;
                    depositApproachPath = null;
                    depositApproachOrigin = null;
                    RejectStoragePosition(chest,
                        "el acceso real fue rechazado al llegar: " + (accessReason ?? "acceso denegado"));
                    LogCd("deposit-final-access-rejected", 10f,
                        "la cara parecía válida durante la planificación, pero el acceso real fue rechazado al llegar; "
                        + "motivo=" + (accessReason ?? "acceso denegado")
                        + "; posición=" + entity.Pos.XYZ + "; cofre=" + chest);
                    depositBlockedUntil = Math.Max(depositBlockedUntil, 20f);
                    depositing = false;
                    Say("msg-chest-unreachable", 120);
                    return;
                }
                PlayOnce("placeblock", 0.9f);
                OpenLid(assignedContainer, chest);

                // La capacidad y los permisos se revisan otra vez después de abrir el
                // inventario (algunos contenedores actualizan PutLocked/retrieveOnly al
                // recibir Open). No iniciar una fase de transferencia si ningún objeto
                // puede entrar: conservar toda la carga y dejar que el dueño libere o
                // reasigne explícitamente el almacenamiento.
                bool ownerCanModify = CanOwnerModifyStorageContainer(
                    assignedContainer.Inventory, out string modifyReason);
                bool inventoryCanAccept = ownerCanModify
                    && ChestCanAcceptLoot(assignedContainer.Inventory, out _);
                if (!inventoryCanAccept)
                {
                    CloseLid();
                    depPhase = DepPhase.Approach;
                    depTimer = 0f;
                    depositStand = null;
                    depositFor = null;
                    depositApproachPath = null;
                    depositApproachOrigin = null;
                    IPlayer storageOwner = sapi.World.PlayerByUid(comp.OwnerUid);
                    RejectStoragePosition(chest,
                        "el inventario no aceptó los objetos después de abrir y volver a comprobar permisos/capacidad");
                    LogCd("deposit-container-rejects-loot", 10f,
                        "el cofre asignado está físicamente accesible, pero no superó la validación final después de abrirlo; "
                        + "motivo=" + (modifyReason ?? "ningún slot acepta los objetos actuales")
                        + "; PutLocked=" + assignedContainer.Inventory.PutLocked
                        + "; TakeLocked=" + assignedContainer.Inventory.TakeLocked
                        + "; slots=" + assignedContainer.Inventory.Count
                        + "; propietarioConectado=" + (storageOwner != null)
                        + "; bloque=" + (sapi.World.BlockAccessor.GetBlock(chest)?.Code?.ToString() ?? "desconocido"));
                    depositBlockedUntil = Math.Max(depositBlockedUntil, 20f);
                    depositing = false;
                    Say("msg-storage-full", 120);
                    return;
                }

                depSkipped.Clear();
                depPhase = DepPhase.Open;
                depTimer = 0.65f;
                Log("llegué a una cara accesible del contenedor; inventario preparado, comienzo la transferencia");
                return;
            }

            FaceTowards(chestCenter.X, chestCenter.Z);
            depTimer -= dtNow;

            if (depPhase == DepPhase.Open)
            {
                if (depTimer <= 0)
                {
                    depPhase = DepPhase.Transfer;
                    depTimer = 0f;
                    Log("contenedor abierto; transfiriendo objetos");
                }
                return;
            }

            if (depPhase == DepPhase.Transfer)
            {
                if (depTimer > 0) return;
                depTimer = 0.25f;
                var cont = sapi.World.BlockAccessor.GetBlockEntity(chest) as IBlockEntityContainer;
                bool hasMoreToProcess = false;
                try
                {
                    hasMoreToProcess = cont?.Inventory != null && TransferOneStack(cont.Inventory);
                }
                catch (Exception e)
                {
                    LogCd("deposit-transfer-exception", 10f,
                        "falló una transferencia al contenedor; conservaré los objetos y reintentaré: " + e.Message);
                    hasMoreToProcess = false;
                }

                if (!hasMoreToProcess)
                {
                    (cont as BlockEntity)?.MarkDirty(true);
                    depPhase = DepPhase.Close;
                    depTimer = 0.45f;
                    PlayOnce("placeblock", 0.6f);
                    CloseLid();
                    Log("terminó el intento de transferencia; reviso si queda botín");
                }
                return;
            }

            // Close
            if (depTimer > 0) return;
            CloseLid();
            depPhase = DepPhase.Approach;
            depositing = false;
            depositFails = 0;
            depositFor = null;
            depositStand = null;
            depositApproachPath = null;
            depositApproachOrigin = null;
            depSkipped.Clear();
            autoDepositTimer = AutoDepositInterval;
            int remainingLoot = CountLoot();
            Log("depósito finalizado; quedan " + remainingLoot + " objetos de botín en el inventario");
            if (remainingLoot <= 0) SetStorageOverflowPending(false);
            if (remainingLoot <= 0 && plantWorkCompletionDepositPending)
            {
                CompletePlantWorkCompletionAfterDeposit();
            }
            if (remainingLoot > 0)
            {
                // Política estricta: no transferir el sobrante a cofres cercanos no
                // asignados. Se conserva en la mochila hasta vaciar/asignar el cofre.
                scanTimer = 10f;
                depositBlockedUntil = Math.Max(depositBlockedUntil, 20f);
                autoDepositTimer = 0f;
                plantWorkCompletionNeedsDifferentChest = false;
                Say("msg-storage-full", 120);
                LogCd("deposit-leftovers", 20f,
                    "el cofre asignado no admite el botín restante; conservo esos objetos y reintentaré únicamente ese cofre");
            }
        }

        void OpenLid(IBlockEntityContainer cont, BlockPos pos)
        {
            if (lidPos != null || lidInv != null || cont?.Inventory == null) return;

            // Simular el ciclo funcional completo del jugador sin abrir una GUI:
            // 1) IInventory.Open dispara OnInventoryOpened (por ejemplo, libera
            //    PutLocked/retrieveOnly según el propietario).
            // 2) InventoryManager.OpenInventory registra el contenedor como abierto.
            // Los dos estados son independientes en la API y ambos forman parte del
            // flujo Vanilla de apertura. Solo cerramos los que abrimos nosotros.
            if (sapi.World.PlayerByUid(comp.OwnerUid) is IServerPlayer owner)
            {
                try
                {
                    bool openedInventory = cont.Inventory.HasOpened(owner);
                    bool openedManager = owner.InventoryManager.OpenedInventories.Contains(cont.Inventory);

                    if (!openedInventory)
                    {
                        cont.Inventory.Open(owner);
                        lidInventoryOpenedByWorker = true;
                    }
                    if (!openedManager)
                    {
                        owner.InventoryManager.OpenInventory(cont.Inventory);
                        lidManagerOpenedByWorker = true;
                    }

                    if (lidInventoryOpenedByWorker || lidManagerOpenedByWorker)
                    {
                        lidInv = cont.Inventory;
                        lidPlayer = owner;
                    }
                }
                catch (Exception e)
                {
                    Log("no pude completar la apertura funcional del inventario: " + e.Message);
                    // Si Open() alcanzó a registrar el jugador antes de fallar el
                    // segundo paso, CloseLid lo limpiará usando los flags existentes.
                    if (lidInventoryOpenedByWorker || lidManagerOpenedByWorker)
                    {
                        lidInv = cont.Inventory;
                        lidPlayer = owner;
                    }
                }
            }

            // La tapa usa el paquete Vanilla independiente del inventario.
            if (cont is BlockEntityOpenableContainer openable)
            {
                try
                {
                    byte[] packet = SerializerUtil.Serialize(new OpenContainerLidPacket(entity.EntityId, true));
                    sapi.Network.BroadcastBlockEntityPacket(
                        pos,
                        (int)EnumBlockContainerPacketId.OpenLidOthers,
                        packet
                    );
                    if (openable.OpenSound != null && openable.OpenSound.Location != null)
                        sapi.World.PlaySoundAt(openable.OpenSound, pos, 0);
                    lidPos = pos.Copy();
                }
                catch (Exception e)
                {
                    Log("no pude activar la apertura vanilla del cofre: " + e.Message);
                }
            }
            else if (lidInv == null)
            {
                LogCd("deposit-generic-open", 30f,
                    "contenedor externo sin propietario disponible; intentaré transferir si admite cambios");
            }
        }

        void CloseLid()
        {
            // Cierra la tapa visual con el paquete vanilla y reproduce el sonido propio
            // del bloque. Se envía solo una vez al terminar o cancelar el depósito.
            if (lidPos != null)
            {
                BlockPos closingPos = lidPos.Copy();
                try
                {
                    byte[] packet = SerializerUtil.Serialize(new OpenContainerLidPacket(entity.EntityId, false));
                    sapi.Network.BroadcastBlockEntityPacket(
                        closingPos,
                        (int)EnumBlockContainerPacketId.OpenLidOthers,
                        packet
                    );

                    if (sapi.World.BlockAccessor.GetBlockEntity(closingPos) is BlockEntityOpenableContainer openable
                        && openable.CloseSound != null && openable.CloseSound.Location != null)
                    {
                        sapi.World.PlaySoundAt(openable.CloseSound, closingPos, 0);
                    }
                }
                catch (Exception e) { Log("no pude activar el cierre vanilla del cofre: " + e.Message); }
                lidPos = null;
            }

            if (lidInv != null)
            {
                IInventory closingInventory = lidInv;
                IPlayer closingPlayer = lidPlayer;
                bool closeInventoryState = lidInventoryOpenedByWorker;
                bool closeManagerState = lidManagerOpenedByWorker;
                lidInv = null;
                lidPlayer = null;
                lidInventoryOpenedByWorker = false;
                lidManagerOpenedByWorker = false;

                if (closingPlayer != null)
                {
                    if (closeInventoryState)
                    {
                        try
                        {
                            if (closingInventory.HasOpened(closingPlayer)) closingInventory.Close(closingPlayer);
                        }
                        catch (Exception e) { Log("no pude cerrar el estado IInventory del cofre: " + e.Message); }
                    }
                    if (closeManagerState)
                    {
                        try
                        {
                            if (closingPlayer.InventoryManager.OpenedInventories.Contains(closingInventory))
                                closingPlayer.InventoryManager.CloseInventory(closingInventory);
                        }
                        catch (Exception e) { Log("no pude cerrar el estado InventoryManager del cofre: " + e.Message); }
                    }
                }
            }
        }

        void AbortDeposit()
        {
            CloseLid();
            depPhase = DepPhase.Approach;
            depTimer = 0;
        }

        int CountLoot()
        {
            InventoryGeneric inv = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(inv), n = 0;
            for (int i = 0; i < cap; i++)
            {
                ItemStack st = inv[CompanionGear.StorageStart + i].Itemstack;
                if (st != null && !CompanionGear.IsEquipmentLike(st)) n += st.StackSize;
            }
            return n;
        }

        /// <summary>Pasa una pila de la mochila al cofre. false cuando ya no queda nada por mover.</summary>
        bool TransferOneStack(IInventory chestInv)
        {
            if (chestInv == null) return false;

            InventoryGeneric bag = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(bag);

            for (int bi = 0; bi < cap; bi++)
            {
                if (depSkipped.Contains(bi)) continue;
                ItemSlot from = bag[CompanionGear.StorageStart + bi];
                ItemStack stack = from.Itemstack;
                if (stack == null || CompanionGear.IsEquipmentLike(stack)) continue;

                bool movedAny = false;
                // Utilizar la operación nativa del inventario. A diferencia de la
                // asignación directa de Itemstack, TryPutInto respeta CanHold,
                // PutLocked/retrieveOnly, límites de pila y el manejo de slots especiales.
                for (int i = 0; i < chestInv.Count && from.Itemstack != null; i++)
                {
                    ItemSlot sink = chestInv[i];
                    if (sink == null) continue;
                    int quantity = from.Itemstack.StackSize;
                    if (quantity <= 0) break;

                    int moved = from.TryPutInto(sapi.World, sink, quantity);
                    if (moved <= 0) continue;

                    movedAny = true;
                    from.MarkDirty();
                    sink.MarkDirty();
                    // Un solo movimiento por llamada mantiene el trabajo distribuido
                    // entre ticks y permite que el cofre sincronice cada pila.
                    (chestInv as InventoryBase)?.MarkSlotDirty(i);
                    LogCd("deposit-moved-" + bi, 3f,
                        "guardé " + moved + " de " + (stack?.GetName() ?? "un objeto") + " en el cofre");
                    return true;
                }

                if (!movedAny)
                {
                    depSkipped.Add(bi);
                    LogCd("deposit-skip-" + bi, 30f,
                        "el cofre no acepta el objeto " + stack.GetName() + "; lo conservo y pruebo el siguiente");
                }
                return true;
            }

            return false;
        }

        // =====================================================================
        // Inactivo (casi quieto, para que no parezca que deambula sin sentido)
        // =====================================================================
        BlockPos PatrolCenter()
        {
            BlockPos previousAnchor = comp?.WorkAnchor;
            BlockPos workCenter = comp?.EnsureWorkAnchor(entity.Pos.AsBlockPos) ?? entity.Pos.AsBlockPos;
            if (previousAnchor == null || previousAnchor.dimension != workCenter.dimension
                || previousAnchor.X != workCenter.X || previousAnchor.Y != workCenter.Y || previousAnchor.Z != workCenter.Z)
                LogCd("guard-work-anchor-initialized", 60f,
                    "centro de patrulla inicializado/migrado en la posición actual del compañero: " + workCenter);
            return workCenter;
        }

        bool InsideGuardRadius(Vec3d pos, BlockPos center)
        {
            // El radio de Guardia es una esfera real: la distancia vertical también
            // cuenta, evitando que el puesto controle indefinidamente todos los pisos.
            double dx = pos.X - (center.X + 0.5);
            double dy = pos.Y - (center.Y + 0.5);
            double dz = pos.Z - (center.Z + 0.5);
            double radius = comp.GuardianRadius;
            return dx * dx + dy * dy + dz * dz <= radius * radius;
        }

        bool IsGuardStorageDepositExcursionActive()
        {
            if (comp == null || comp.Role != CompanionRole.Guardian
                || comp.GuardianMode != CompanionGuardianMode.Guard
                || comp.Order != CompanionOrder.Work
                || !depositing
                || comp.StoragePos == null
                || coordinatedTaskOwner != AutonomyIntent.Deposit)
                return false;

            // depositing solo se activa desde una necesidad real (umbral del 75%,
            // dos ranuras libres o logística necesaria para reanudar un desollado).
            // Una vez iniciada, mantenemos la excursión hasta cerrar esa transferencia,
            // aunque liberar la primera pila ya haya reducido la presión de capacidad.
            return true;
        }

        bool ReturnGuardToZone()
        {
            BlockPos center = PatrolCenter();
            // Después de una visita a una cama situada fuera del radio, permite que
            // la siguiente selección aleatoria de patrulla lo lleve de vuelta al área.
            // No fuerza una segunda ruta fija al hogar inmediatamente.
            if (guardVisitResumePatrol)
            {
                if (InsideGuardRadius(entity.Pos.XYZ, center)) guardVisitResumePatrol = false;
                else
                {
                    guardReturning = false;
                    guardReturnRetry = 0;
                    return false;
                }
            }

            // Durante una excursión válida, la exploración conserva la navegación
            // también en los intervalos entre dos waypoints. DoIdle() vuelve a llamar
            // a este método cuando guardWaypoint es null; sin esta protección el
            // retorno al puesto cancela la memoria y manda al guardián hacia abajo
            // antes de que pueda examinar la siguiente conexión.
            if (comp.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Guard
                && comp.Order == CompanionOrder.Work
                && guardExploreActive
                && guardExploreReturnStack.Count > 0)
            {
                guardReturning = false;
                guardReturnRetry = 0f;
                LogCd("guard-explore-zone-hold", 20f,
                    "mantengo la exploración activa; el retorno al puesto espera hasta completar el recorrido memorizado");
                return false;
            }

            if (InsideGuardRadius(entity.Pos.XYZ, center))
            {
                guardReturning = false;
                guardReturnRetry = 0;
                if (coordinatedTaskOwner == AutonomyIntent.GuardReturn)
                    TaskCoordinatorComplete(AutonomyIntent.GuardReturn, "Guardia volvió al radio de su puesto");
                return false;
            }

            // Excepción temporal específica del desollado: conserva esta tarea después
            // de validar cadáver y ruta, con el mismo límite de 60 bloques que la
            // autorización de CanSkinInCurrentMode. Al completarse, ResetJob la limpia.
            if (IsGuardSkinExcursionActive()
                && IsLootableCorpse(skinTarget)
                && entity.Pos.XYZ.DistanceTo(skinTarget.Pos.XYZ) <= GuardSkinExcursionMaxDistance)
            {
                guardReturning = false;
                guardReturnRetry = 0f;
                LogCd("guard-skin-excursion-hold", 20f,
                    "mantengo la excursión de desollado validada; regresaré al puesto al terminar el cadáver");
                return false;
            }

            if (IsGuardStorageDepositExcursionActive())
            {
                guardReturning = false;
                guardReturnRetry = 0f;
                LogCd("guard-storage-deposit-hold", 20f,
                    "mantengo el viaje al cofre asignado porque hay una necesidad real de capacidad; regresaré al puesto al terminar el depósito");
                return false;
            }

            // El retorno debe adquirir autoridad antes de abandonar un objetivo o detener
            // la ruta de otra tarea. Si otra emergencia tiene prioridad, el llamador espera.
            if (!TaskCoordinatorTryClaim(AutonomyIntent.GuardReturn, "fuera del radio de guardia; regresar al puesto"))
                return true;
            RecordAutonomyIntent(AutonomyIntent.GuardReturn);

            // Si una ruta imprevista saca al guardián de la esfera, no conserva
            // una excursión vertical abierta que pueda intentar continuar fuera de zona.
            if (guardExploreActive && !guardVisitResumePatrol) ResetGuardExploration(false);
            if (job == Job.Skin
                && !SuspendSkinForPriorityInterruption("regreso al puesto del Guardia"))
            {
                ResetJob();
                SetHeld(null);
            }
            CompleteGuardInterest(false);
            guardWaypoint = null;
            guardWaypointPause = 0;
            if (guardReturning && navigating) return true; // dejar que termine la ruta al hogar
            if (guardReturnRetry > 0) return true; // esperar antes de repetir una ruta fallida

            StopNav();
            guardReturning = true;
            Vec3d returnSpot = FindGuardAnchorStand(center, 3, Math.Min(60, comp.GuardianRadius));
            if (returnSpot != null)
            {
                GoTo(returnSpot, RunSpeed, 1.0f, 1.5);
                guardReturnRetry = 2.0f;
                LogCd("guardreturn", 20f, "salí del radio de guardia; regreso al hogar usando la navegación del terreno");
                return true;
            }

            guardReturnRetry = 5f;
            LogCd("guardreturnfail", 30f, "estoy fuera del radio de guardia, pero no encuentro un acceso seguro al hogar; volveré a intentarlo");
            return true; // no continuar patrullando/combatiendo fuera de la zona
        }

        void CompleteGuardInterest(bool reached)
        {
            if (guardWaypointInterest == null) return;
            var key = (guardWaypointInterest.X, guardWaypointInterest.Y, guardWaypointInterest.Z);
            // Mantener una conexión explorada fuera de la lista durante varios minutos
            // evita ciclos entre habitaciones mientras el Guardia recorre una base grande.
            // Una ruta fallida recibe un enfriamiento corto para permitir un nuevo intento.
            guardInterestVisited[key] = sapi.World.ElapsedMilliseconds + (reached ? 300000 : 15000);
            if (comp?.IsHired == true)
            {
                CompanionsModSystem modSystem = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
                modSystem?.CompleteGuardInterestReservation(comp.OwnerUid, entity.Pos.Dimension,
                    PatrolCenter(), guardWaypointInterest, entity.EntityId, reached);
            }
            guardWaypointInterest = null;
        }

        double GuardPatrolSectorPenalty(Vec3d target, BlockPos center, int lane)
        {
            if (target == null || center == null || lane == 0) return 0.0;
            // División suave Este/Oeste respecto al mismo puesto. No se bloquea ninguna
            // mitad: si el lado preferido no ofrece destinos seguros, el otro sigue válido.
            double signedDistance = (target.X - (center.X + 0.5)) * lane;
            if (signedDistance >= 0.0) return 0.0;
            return 6.0 + Math.Min(8.0, -signedDistance * 0.32);
        }

        bool IsSharedGuardInterestAvailable(BlockPos center, BlockPos interest)
        {
            if (comp?.IsHired != true || center == null || interest == null) return true;
            CompanionsModSystem modSystem = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
            return modSystem == null || modSystem.IsGuardInterestAvailable(comp.OwnerUid,
                entity.Pos.Dimension, center, interest, entity.EntityId);
        }

        bool TryReserveSharedGuardInterest(BlockPos center, BlockPos interest)
        {
            if (comp?.IsHired != true || center == null || interest == null) return true;
            CompanionsModSystem modSystem = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
            return modSystem == null || modSystem.TryReserveGuardInterest(comp.OwnerUid,
                entity.Pos.Dimension, center, interest, entity.EntityId);
        }

        void RenewSharedGuardInterestReservation()
        {
            if (guardWaypointInterest == null || !guardExploreActive || guardExploreReturning
                || comp?.IsHired != true || comp.Role != CompanionRole.Guardian
                || comp.GuardianMode != CompanionGuardianMode.Guard || comp.Order != CompanionOrder.Work
                || fighting || fleeing || retreating || sleeping || knockoutPaused
                || (entity as EntityAgent)?.MountedOn != null) return;

            CompanionsModSystem modSystem = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
            if (modSystem == null || modSystem.RenewGuardInterestReservation(comp.OwnerUid,
                entity.Pos.Dimension, PatrolCenter(), guardWaypointInterest, entity.EntityId)) return;

            // Se perdió la reserva mientras esta excursión estaba suspendida. No continuar
            // hacia un conector que la otra entidad pudo reclamar; regresar por el ancla propia.
            CompleteGuardInterest(false);
            StopNav();
            guardWaypoint = null;
            if (guardExploreReturnStack.Count > 0)
            {
                guardExploreActive = true;
                guardExploreReturning = true;
                guardExploreReturnRetry = 0f;
            }
            else ResetGuardExploration(false);
            guardWaypointPause = 0.5f;
            LogCd("guard-explore-reservation-lost", 20f,
                "otra patrulla reclamó esta conexión mientras estaba suspendida; regreso por mi ancla segura");
        }

        bool InterestCoolingDown(BlockPos pos, long now)
        {
            if (pos == null) return true;
            return guardInterestVisited.TryGetValue((pos.X, pos.Y, pos.Z), out long until) && until > now;
        }

        void StartGuardWaypoint(Vec3d target, BlockPos interest = null)
        {
            if (target == null) return;
            if (interest != null && !TryPushGuardExplorationAnchor())
            {
                guardInterestVisited[(interest.X, interest.Y, interest.Z)] = sapi.World.ElapsedMilliseconds + 30000;
                if (comp?.IsHired == true)
                {
                    CompanionsModSystem modSystem = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
                    modSystem?.CompleteGuardInterestReservation(comp.OwnerUid, entity.Pos.Dimension,
                        PatrolCenter(), interest, entity.EntityId, false);
                }
                LogCd("guard-explore-anchor", 20f,
                    "no inicio esta excursión porque no pude guardar un punto seguro de regreso; probaré otra conexión");
                return;
            }
            CompleteGuardInterest(false);
            guardWaypoint = target.Clone();
            guardWaypointInterest = interest?.Copy();
            if (interest != null)
            {
                guardExploreNoNavElapsed = 0f;
                ResetGuardExplorationProgressWatch();
            }
            patrolHistory.Add(target.Clone());
            if (patrolHistory.Count > 8) patrolHistory.RemoveAt(0);
            if (interest != null)
                LogCd("guard-explore-start", 20f,
                    "detecté una conexión cercana; investigaré el otro extremo y conservaré esta ruta para regresar");
            GoTo(target, 0.025f, 1.0f, 1.0);
        }

        bool TryFindGuardInterest(out Vec3d target, out BlockPos interestKey)
        {
            target = null;
            interestKey = null;
            if (guardExploreReturnStack.Count >= GuardExplorationMaxDepth) return false;

            PrepNav();
            IBlockAccessor ba = sapi.World.BlockAccessor;
            BlockPos here = entity.Pos.AsBlockPos;
            // Escaneo local 3D: el guardia avanza por habitaciones y vuelve a escanear
            // en cada extremo alcanzado, en vez de barrer un cubo enorme en cada ciclo.
            int verticalScan = Math.Min(60, comp.GuardianRadius);
            BlockPos min = new BlockPos(here.X - 8, Math.Max(0, here.Y - verticalScan), here.Z - 8);
            BlockPos max = new BlockPos(here.X + 8, Math.Min(ba.MapSizeY - 1, here.Y + verticalScan), here.Z + 8);
            var doors = new List<BlockPos>();
            var ladderColumns = new Dictionary<(int x, int z), List<int>>();
            var trapdoors = new List<BlockPos>();
            var stairCells = new List<BlockPos>();

            ba.WalkBlocks(min, max, (block, x, y, z) =>
            {
                if (block == null || block.Id == 0) return;
                BKind kind = KindAt(block, x, y, z);
                if (kind == BKind.Door)
                {
                    BlockPos door = ResolveDoorBase(new BlockPos(x, y, z)) ?? new BlockPos(x, y, z);
                    if (doors.Count < 24 && !doors.Exists(p => p.Equals(door))) doors.Add(door);
                }
                else if (kind == BKind.Ladder)
                {
                    var column = (x, z);
                    if (!ladderColumns.TryGetValue(column, out List<int> ys))
                    {
                        ys = new List<int>();
                        ladderColumns[column] = ys;
                    }
                    if (!ys.Contains(y)) ys.Add(y);
                }
                else if (kind == BKind.Trapdoor)
                {
                    var pos = new BlockPos(x, y, z);
                    if (!trapdoors.Exists(p => p.Equals(pos))) trapdoors.Add(pos);
                }
                else if (kind == BKind.Stairs || kind == BKind.Ramp)
                {
                    stairCells.Add(new BlockPos(x, y, z));
                }
            });

            // Agrupa los segmentos contiguos de cada columna de escalera de mano y
            // prolonga el tramo hasta sus extremos reales mientras los chunks carguen.
            var verticalEndpoints = new List<(BlockPos pos, BlockPos key, int outward)>();
            foreach (var column in ladderColumns)
            {
                List<int> ys = column.Value;
                ys.Sort();
                if (ys.Count == 0) continue;
                int clusterStart = 0;
                for (int i = 1; i <= ys.Count; i++)
                {
                    bool endCluster = i == ys.Count || ys[i] > ys[i - 1] + 1;
                    if (!endCluster) continue;

                    int minY = ys[clusterStart];
                    int maxY = ys[i - 1];
                    int x = column.Key.x, z = column.Key.z;
                    while (minY > 0 && IsCellLoaded(x, minY - 1, z)
                        && KindAt(Bk(x, minY - 1, z), x, minY - 1, z) == BKind.Ladder) minY--;
                    while (maxY < ba.MapSizeY - 2 && IsCellLoaded(x, maxY + 1, z)
                        && KindAt(Bk(x, maxY + 1, z), x, maxY + 1, z) == BKind.Ladder) maxY++;

                    BlockPos ladderKey = new BlockPos(x, int.MinValue, z);
                    if (minY == maxY)
                    {
                        verticalEndpoints.Add((new BlockPos(x, minY, z), ladderKey, 0));
                    }
                    else
                    {
                        verticalEndpoints.Add((new BlockPos(x, minY, z), ladderKey, -1));
                        verticalEndpoints.Add((new BlockPos(x, maxY, z), ladderKey, 1));
                    }
                    clusterStart = i;
                }
            }

            foreach (BlockPos trapdoor in trapdoors)
            {
                verticalEndpoints.Add((trapdoor.Copy(), trapdoor.Copy(), -1));
                verticalEndpoints.Add((trapdoor.Copy(), trapdoor.Copy(), 1));
            }

            // Agrupa escaleras/rampas conectadas y toma los extremos del tramo completo.
            var remainingStairs = new HashSet<(int x, int y, int z)>();
            foreach (BlockPos stair in stairCells) remainingStairs.Add((stair.X, stair.Y, stair.Z));
            var stairEndpoints = new List<(BlockPos pos, BlockPos key, int outward)>();
            var stairQueue = new Queue<BlockPos>();
            while (remainingStairs.Count > 0)
            {
                (int x, int y, int z) seed = default;
                foreach (var key in remainingStairs) { seed = key; break; }
                remainingStairs.Remove(seed);
                stairQueue.Enqueue(new BlockPos(seed.x, seed.y, seed.z));
                var cluster = new List<BlockPos>();
                while (stairQueue.Count > 0)
                {
                    BlockPos current = stairQueue.Dequeue();
                    cluster.Add(current);
                    for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        if (dx == 0 && dy == 0 && dz == 0) continue;
                        var neighbour = (current.X + dx, current.Y + dy, current.Z + dz);
                        if (!remainingStairs.Remove(neighbour)) continue;
                        stairQueue.Enqueue(new BlockPos(neighbour.Item1, neighbour.Item2, neighbour.Item3));
                    }
                }

                BlockPos lowest = cluster[0], highest = cluster[0];
                foreach (BlockPos p in cluster)
                {
                    if (p.Y < lowest.Y) lowest = p;
                    if (p.Y > highest.Y) highest = p;
                }
                BlockPos keyPos = new BlockPos(lowest.X, lowest.Y, lowest.Z);
                if (lowest.Equals(highest))
                {
                    BlockPos farthest = lowest;
                    double farthestSq = 0;
                    foreach (BlockPos p in cluster)
                    {
                        double dx = p.X - lowest.X, dz = p.Z - lowest.Z;
                        double d2 = dx * dx + dz * dz;
                        if (d2 > farthestSq) { farthestSq = d2; farthest = p; }
                    }
                    stairEndpoints.Add((lowest.Copy(), keyPos, 0));
                    if (!farthest.Equals(lowest)) stairEndpoints.Add((farthest.Copy(), keyPos, 0));
                }
                else
                {
                    stairEndpoints.Add((lowest.Copy(), keyPos, -1));
                    stairEndpoints.Add((highest.Copy(), keyPos, 1));
                }
            }

            // Evita multiplicar búsquedas A* en bases densas: evalúa primero las
            // conexiones más cercanas, con un cupo por categoría.
            doors.Sort((a, b) =>
            {
                double da = (a.X - here.X) * (double)(a.X - here.X) + (a.Y - here.Y) * (double)(a.Y - here.Y) + (a.Z - here.Z) * (double)(a.Z - here.Z);
                double db = (b.X - here.X) * (double)(b.X - here.X) + (b.Y - here.Y) * (double)(b.Y - here.Y) + (b.Z - here.Z) * (double)(b.Z - here.Z);
                return da.CompareTo(db);
            });
            if (doors.Count > 12) doors.RemoveRange(12, doors.Count - 12);
            verticalEndpoints.Sort((a, b) =>
            {
                double da = (a.pos.X - here.X) * (double)(a.pos.X - here.X) + (a.pos.Y - here.Y) * (double)(a.pos.Y - here.Y) + (a.pos.Z - here.Z) * (double)(a.pos.Z - here.Z);
                double db = (b.pos.X - here.X) * (double)(b.pos.X - here.X) + (b.pos.Y - here.Y) * (double)(b.pos.Y - here.Y) + (b.pos.Z - here.Z) * (double)(b.pos.Z - here.Z);
                return da.CompareTo(db);
            });
            if (verticalEndpoints.Count > 12) verticalEndpoints.RemoveRange(12, verticalEndpoints.Count - 12);
            stairEndpoints.Sort((a, b) =>
            {
                double da = (a.pos.X - here.X) * (double)(a.pos.X - here.X) + (a.pos.Y - here.Y) * (double)(a.pos.Y - here.Y) + (a.pos.Z - here.Z) * (double)(a.pos.Z - here.Z);
                double db = (b.pos.X - here.X) * (double)(b.pos.X - here.X) + (b.pos.Y - here.Y) * (double)(b.pos.Y - here.Y) + (b.pos.Z - here.Z) * (double)(b.pos.Z - here.Z);
                return da.CompareTo(db);
            });
            if (stairEndpoints.Count > 12) stairEndpoints.RemoveRange(12, stairEndpoints.Count - 12);

            BlockPos center = PatrolCenter();
            int patrolLane = comp?.IsHired == true
                ? sapi.ModLoader.GetModSystem<CompanionsModSystem>()?.GetGuardPatrolLane(
                    comp.OwnerUid, entity.EntityId, entity.Pos.Dimension, center) ?? 0
                : 0;
            double bestScore = double.MaxValue;
            BlockPos chosenInterest = null;
            Vec3d bestTarget = null;
            long now = sapi.World.ElapsedMilliseconds;
            double maxLeg = comp.GuardianRadius;
            // Presupuesto independiente por categoría: una puerta inaccesible no
            // puede consumir toda la comprobación e impedir que se pruebe una escalera.
            int[] roundTripChecks = new int[3];

            void Consider(Vec3d stand, BlockPos key, double bias, int category)
            {
                if (stand == null || key == null || InterestCoolingDown(key, now)
                    || !IsSharedGuardInterestAvailable(center, key)) return;
                if (!InsideGuardRadius(stand, center)) return;
                double distance = entity.Pos.XYZ.DistanceTo(stand);
                if (distance < 2.25 || distance > maxLeg) return;
                double score = distance + bias + rand.NextDouble() * 0.9
                    + GuardPatrolSectorPenalty(stand, center, patrolLane) * 0.65;
                if (score >= bestScore || roundTripChecks[category] >= 2) return;

                // No elegir solo por proximidad: el A* debe demostrar una ruta de ida
                // y vuelta. Cada familia dispone de dos intentos para no dejar que
                // puertas bloqueadas monopolicen la búsqueda de escaleras y rampas.
                roundTripChecks[category]++;
                if (!HasGuardExplorationRoundTrip(stand))
                {
                    guardInterestVisited[(key.X, key.Y, key.Z)] = now + 15000;
                    if (comp?.IsHired == true)
                    {
                        CompanionsModSystem modSystem = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
                        modSystem?.MarkGuardInterestAttemptFailed(comp.OwnerUid, entity.Pos.Dimension,
                            center, key, entity.EntityId);
                    }
                    return;
                }

                bestScore = score;
                bestTarget = stand;
                chosenInterest = key.Copy();
            }

            // Puertas: el destino queda al otro lado del vano y obliga a observar
            // la habitación contigua; el A* compartido gestiona su apertura.
            foreach (BlockPos door in doors)
            {
                double vx = door.X + 0.5 - entity.Pos.X;
                double vz = door.Z + 0.5 - entity.Pos.Z;
                int[,] dirs = { { 1, 0 }, { -1, 0 }, { 0, 1 }, { 0, -1 } };
                for (int i = 0; i < 4; i++)
                {
                    int dx = dirs[i, 0], dz = dirs[i, 1];
                    if (vx * dx + vz * dz <= 0.1) continue;
                    Vec3d stand = FindStandNear(new BlockPos(door.X + dx * 2, door.Y, door.Z + dz * 2), 1, true);
                    Consider(stand, door, -0.8, 0);
                }
            }

            // Escaleras de mano/trampillas: inspecciona el extremo superior o inferior.
            foreach (var endpoint in verticalEndpoints)
            {
                int[] dirs = endpoint.outward == 0 ? new[] { 1, -1 } : new[] { endpoint.outward };
                foreach (int dir in dirs)
                {
                    BlockPos probe = new BlockPos(endpoint.pos.X, endpoint.pos.Y + dir, endpoint.pos.Z);
                    Vec3d stand = FindStandNear(probe, 2, true);
                    if (stand == null || (stand.Y - entity.Pos.Y) * dir < 0.85) continue;
                    Consider(stand, endpoint.key, -1.1, 1);
                }
            }

            // Escaleras normales/rampas: seleccionar el extremo opuesto del tramo.
            foreach (var endpoint in stairEndpoints)
            {
                int[] dirs = endpoint.outward == 0 ? new[] { 1, -1 } : new[] { endpoint.outward };
                foreach (int dir in dirs)
                {
                    BlockPos probe = new BlockPos(endpoint.pos.X, endpoint.pos.Y + dir, endpoint.pos.Z);
                    Vec3d stand = FindStandNear(probe, 2, true);
                    if (stand == null) continue;
                    if (endpoint.outward != 0 && (stand.Y - entity.Pos.Y) * dir < 0.85) continue;
                    Consider(stand, endpoint.key, -0.7, 2);
                }
            }

            // Los candidatos aceptados ya superaron la comprobación A* de ida y vuelta.

            var expired = new List<(int x, int y, int z)>();
            foreach (var pair in guardInterestVisited)
                if (pair.Value <= now) expired.Add(pair.Key);
            foreach (var key in expired) guardInterestVisited.Remove(key);

            target = bestTarget;
            interestKey = chosenInterest;
            if (target != null && interestKey != null && !TryReserveSharedGuardInterest(center, interestKey))
            {
                // Si otra entidad tomó el conector entre la evaluación y la reserva,
                // no se inicia una excursión duplicada; la patrulla ordinaria sigue disponible.
                target = null;
                interestKey = null;
                return false;
            }
            return target != null;
        }

        float RandomGuardVisitInterval()
        {
            // Intervalos reales suficientemente separados para que la patrulla no parezca un bucle.
            return 75f + (float)rand.NextDouble() * 105f;
        }

        void CancelGuardVisit(bool scheduleNext)
        {
            guardVisitActive = false;
            guardVisitDestination = GuardVisitDestination.None;
            guardVisitPos = null;
            guardVisitStand = null;
            guardVisitRetry = 0;
            guardVisitPause = 0;
            guardVisitRetries = 0;
            if (scheduleNext) guardVisitTimer = RandomGuardVisitInterval();
        }

        bool TryBeginGuardVisit()
        {
            EnsureGuardExplorationMemoryLoaded();
            if (guardExploreActive || guardExploreReturnStack.Count > 0) return false;

            var destinations = new List<(BlockPos pos, GuardVisitDestination kind)>();
            BlockPos home = comp.HomePos;
            BlockPos bed = comp.BedPos;
            bool belowHome = home != null && entity.Pos.Y < home.Y - 3.0;
            if (home != null) destinations.Add((home.Copy(), GuardVisitDestination.Home));
            if (bed != null && (home == null || !bed.Equals(home)))
                destinations.Add((bed.Copy(), GuardVisitDestination.Bed));
            if (destinations.Count == 0) return false;

            // Si está claramente por debajo del hogar (por ejemplo, dentro de una
            // habitación subterránea), intenta regresar allí para salir por los
            // conectores del terreno. La cama queda como alternativa.
            // En terreno normal conserva la elección aleatoria entre ambos destinos.
            if (!belowHome)
            {
                for (int i = destinations.Count - 1; i > 0; i--)
                {
                    int j = rand.Next(i + 1);
                    var tmpDestination = destinations[i];
                    destinations[i] = destinations[j];
                    destinations[j] = tmpDestination;
                }
            }

            foreach (var destination in destinations)
            {
                Vec3d stand = FindGuardAnchorStand(destination.pos, 3, Math.Min(60, comp.GuardianRadius));
                if (stand == null) continue;

                if (comp?.IsHired == true)
                {
                    if (!TaskCoordinatorTryClaim(AutonomyIntent.GuardVisit,
                        "visita de Guardia: destino accesible confirmado")) return false;
                    RecordAutonomyIntent(AutonomyIntent.GuardVisit);
                }

                if (guardExploreActive) ResetGuardExploration(false);
                CompleteGuardInterest(false);
                guardWaypoint = null;
                guardWaypointInterest = null;
                guardWaypointPause = 0;
                guardReturning = false;
                StopNav();

                guardVisitActive = true;
                guardVisitDestination = destination.kind;
                guardVisitPos = destination.pos.Copy();
                guardVisitStand = stand;
                guardVisitRetry = 4f;
                guardVisitRetries = 0;

                string label = destination.kind == GuardVisitDestination.Bed ? "la cama" : "el hogar";
                LogCd("guard-visit-start", 12f, "inicio un regreso aleatorio a " + label);
                GoTo(guardVisitStand, WalkSpeed, 1.0f, 1.5);
                return true;
            }

            return false;
        }

        bool TickGuardVisit()
        {
            if (!guardVisitActive) return false;

            if (guardVisitStand != null && Reached(guardVisitStand, 1.6, 2.5))
            {
                StopNav();
                GuardVisitDestination reached = guardVisitDestination;
                CancelGuardVisit(false);
                guardVisitResumePatrol = !InsideGuardRadius(entity.Pos.XYZ, PatrolCenter());
                guardVisitPause = 3f + (float)rand.NextDouble() * 6f;
                guardVisitTimer = RandomGuardVisitInterval();
                string label = reached == GuardVisitDestination.Bed ? "la cama" : "el hogar";
                LogCd("guard-visit-arrive", 12f, "llegué a " + label + "; después retomaré mi recorrido aleatorio");
                return true;
            }

            if (navigating) return true;
            guardVisitRetry = Math.Max(0f, guardVisitRetry - dtNow);
            if (guardVisitRetry > 0f) return true;

            if (++guardVisitRetries > 4)
            {
                string label = guardVisitDestination == GuardVisitDestination.Bed ? "la cama" : "el hogar";
                LogCd("guard-visit-fail", 30f, "no pude completar el regreso a " + label + "; retomaré la patrulla y volveré a intentarlo más tarde");
                CancelGuardVisit(false);
                guardVisitTimer = 45f + (float)rand.NextDouble() * 45f;
                return true;
            }

            Vec3d retryStand = FindGuardAnchorStand(guardVisitPos, 3, Math.Min(60, comp.GuardianRadius));
            if (retryStand == null)
            {
                guardVisitRetry = 6f;
                return true;
            }

            guardVisitStand = retryStand;
            GoTo(guardVisitStand, WalkSpeed, 1.0f, 1.5);
            guardVisitRetry = 4f;
            return true;
        }

        /// <summary>
        /// Resuelve un punto de apoyo próximo al ancla, pero admite grandes diferencias de altura.
        /// El pathfinder debe demostrar una ruta real hasta él; esto permite volver desde una sala
        /// subterránea hacia el hogar por escaleras, rampas, trampillas o puertas conocidas.
        /// </summary>
        Vec3d FindGuardAnchorStand(BlockPos target, int horizontalRadius, int verticalRange)
        {
            if (target == null) return null;
            PrepNav();
            Vec3d me = entity.Pos.XYZ;
            var candidates = new List<(Vec3d stand, double score)>();

            for (int dx = -horizontalRadius; dx <= horizontalRadius; dx++)
            for (int dz = -horizontalRadius; dz <= horizontalRadius; dz++)
            for (int dy = -verticalRange; dy <= verticalRange; dy++)
            {
                int x = target.X + dx;
                int y = target.Y + dy;
                int z = target.Z + dz;
                if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)) continue;
                if (ladder || door != null) continue;

                Vec3d stand = new Vec3d(x + 0.5, surface, z + 0.5);
                double anchorDist = dx * dx + dy * dy + dz * dz;
                double dMe = me.SquareDistanceTo(stand.X, stand.Y, stand.Z);
                double score = anchorDist * 1000.0 + dMe;
                candidates.Add((stand, score));
            }

            candidates.Sort((a, b) => a.score.CompareTo(b.score));
            int tested = 0;
            foreach (var candidate in candidates)
            {
                blockedCells.Clear();
                if (FindPath(me, candidate.stand, 0.8) != null) return candidate.stand;
                if (++tested >= 8) break;
            }
            return null;
        }

        /// <summary>Patrulla natural del guardián dentro de un radio fijo desde su hogar.</summary>
        void DoIdle(int radius, float minCd, float maxCd)
        {
            SetHeld(null);
            EnsureGuardExplorationMemoryLoaded();
            if (guardPostCombatPause > 0) { StopNav(); return; }

            if (guardVisitPause > 0f)
            {
                guardVisitPause = Math.Max(0f, guardVisitPause - dtNow);
                if (guardVisitPause > 0f) { StopNav(); return; }
            }
            if (guardVisitActive)
            {
                TickGuardVisit();
                return;
            }

            if (guardVisitTimer < 0f) guardVisitTimer = RandomGuardVisitInterval();
            else guardVisitTimer = Math.Max(0f, guardVisitTimer - dtNow);

            if (navigating) return;

            if (guardWaypoint != null)
            {
                if (guardExploreActive)
                {
                    // Un único validador para la excursión, incluso si DoIdle recibe
                    // el control tras una liberación/preempción del coordinador.
                    TickGuardExplorationWaypoint(minCd, maxCd);
                    return;
                }

                // Patrulla ordinaria: mantener exactamente su criterio anterior.
                double arrivalRadius = guardWaypointInterest != null ? 1.25 : 1.5;
                double arrivalHeight = guardWaypointInterest != null ? 2.25 : 2.0;
                if (Reached(guardWaypoint, arrivalRadius, arrivalHeight))
                {
                    CompleteGuardInterest(true);
                    guardWaypoint = null;
                    guardWaypointPause = minCd + (float)rand.NextDouble() * Math.Max(0.1f, maxCd - minCd);
                }
                else
                {
                    CompleteGuardInterest(false);
                    guardWaypoint = null;
                }
                return;
            }
            if (guardWaypointPause > 0) return;
            if (guardVisitTimer <= 0f)
            {
                if (TryBeginGuardVisit()) return;
                // No hay ancla accesible o asignada: no insistir cada tick.
                guardVisitTimer = 30f + (float)rand.NextDouble() * 30f;
            }
            if (ReturnGuardToZone()) return;

            if (guardExploreReturning)
            {
                StartGuardExplorationReturn();
                return;
            }

            if (guardInterestScan <= 0)
            {
                guardInterestScan = guardExploreActive ? 8f : 14f;
                if (TryFindGuardInterest(out Vec3d interest, out BlockPos interestKey))
                {
                    StartGuardWaypoint(interest, interestKey);
                    return;
                }

                // Sin más puertas o conexiones pendientes en esta habitación, retrocede
                // por el último anclaje seguro. Repite hasta volver al punto de partida.
                if (guardExploreReturnStack.Count > 0)
                {
                    StartGuardExplorationReturn();
                    return;
                }
                if (guardExploreActive) ResetGuardExploration(false);
            }

            IBlockAccessor ba = sapi.World.BlockAccessor;
            BlockPos center = PatrolCenter();
            int patrolLane = comp?.IsHired == true
                ? sapi.ModLoader.GetModSystem<CompanionsModSystem>()?.GetGuardPatrolLane(
                    comp.OwnerUid, entity.EntityId, entity.Pos.Dimension, center) ?? 0
                : 0;
            Vec3d best = null;
            double bestScore = double.MaxValue;
            double patrolRadius = Math.Max(4.0, radius - 1.5);
            // Muestra puntos dentro de una esfera 3D alrededor del puesto, no solo
            // un anillo horizontal. Así los radios 25/40/60 amplían el área real
            // de patrulla también hacia habitaciones superiores e inferiores.
            for (int k = 0; k < 28; k++)
            {
                double verticalUnit = rand.NextDouble() * 2.0 - 1.0;
                double angle = rand.NextDouble() * Math.PI * 2.0;
                double radial = patrolRadius * Math.Pow(rand.NextDouble(), 1.0 / 3.0);
                double horizontal = radial * Math.Sqrt(Math.Max(0.0, 1.0 - verticalUnit * verticalUnit));
                int x = (int)Math.Floor(center.X + 0.5 + Math.Cos(angle) * horizontal);
                int z = (int)Math.Floor(center.Z + 0.5 + Math.Sin(angle) * horizontal);
                int y = (int)Math.Floor(center.Y + 0.5 + verticalUnit * radial);
                y = Math.Max(1, Math.Min(ba.MapSizeY - 3, y));
                if (ba.GetMapChunkAtBlockPos(new BlockPos(x, y, z)) == null) continue;

                Vec3d t = FindStandNear(new BlockPos(x, y, z), 2, true);
                if (t == null || !InsideGuardRadius(t, center)) continue;

                double d = entity.Pos.XYZ.DistanceTo(t);
                // El radio define el volumen total, pero cada desplazamiento conserva
                // un tramo razonable para que A* pueda navegar por puertas y niveles.
                double maxPatrolLeg = guardVisitResumePatrol
                    ? Math.Min(radius, 48.0)
                    : Math.Min(radius, Math.Max(12.0, radius * 0.5));
                if (d < 3 || d > maxPatrolLeg) continue;
                double recent = double.MaxValue;
                foreach (Vec3d h in patrolHistory) recent = Math.Min(recent, h.DistanceTo(t));
                if (recent < 3.5) continue;
                // Prefiere recorridos moderados y no repite enseguida el mismo tramo.
                double preferredLeg = Math.Min(maxPatrolLeg * 0.55, Math.Max(6.5, radius * 0.22));
                double score = Math.Abs(d - preferredLeg) - Math.Min(recent, 10) * 0.18
                    + rand.NextDouble() * 1.2 + GuardPatrolSectorPenalty(t, center, patrolLane);
                if (score < bestScore) { bestScore = score; best = t; }
            }

            if (best == null)
            {
                guardWaypointPause = 1.5f + (float)rand.NextDouble() * 1.5f;
                return;
            }
            StartGuardWaypoint(best);
        }

        // =====================================================================
        // Mochila (12 ranuras + las de la mochila extra)
        // =====================================================================
        double FreeStorageSlots()
        {
            InventoryGeneric bag = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(bag);
            double availableSlotEquivalents = 0d;
            for (int i = 0; i < cap; i++)
            {
                ItemSlot slot = bag[CompanionGear.StorageStart + i];
                ItemStack stack = slot.Itemstack;
                if (stack == null)
                {
                    // Una ranura vacía equivale a una pila completa disponible.
                    if (slot.GetRemainingSlotSpace(null) > 0) availableSlotEquivalents += 1d;
                    continue;
                }

                if (stack.Collectible == null) continue;
                int effectiveStackLimit = Math.Min(slot.MaxSlotStackSize, stack.Collectible.MaxStackSize);
                if (effectiveStackLimit <= 0) continue;
                int stackRoom = Math.Max(0, effectiveStackLimit - stack.StackSize);
                int room = Math.Min(slot.GetRemainingSlotSpace(stack), stackRoom);
                if (room > 0) availableSlotEquivalents += (double)room / effectiveStackLimit;
            }
            return availableSlotEquivalents;
        }

        /// <summary>Guarda en la mochila (fusiona con pilas iguales) y devuelve lo que NO cupo.</summary>
        int AddToBag(ItemStack stack)
        {
            if (stack == null || stack.StackSize <= 0 || stack.Collectible == null) return 0;
            InventoryGeneric bag = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(bag);
            ItemStack rest = stack.Clone();

            for (int i = 0; i < cap && rest.StackSize > 0; i++)
            {
                ItemSlot slot = bag[CompanionGear.StorageStart + i];
                if (slot.Itemstack?.Collectible == null
                    || !slot.Itemstack.Equals(sapi.World, rest, GlobalConstants.IgnoredStackAttributes)) continue;
                int itemStackRoom = Math.Max(0, slot.Itemstack.Collectible.MaxStackSize - slot.Itemstack.StackSize);
                int room = Math.Min(slot.GetRemainingSlotSpace(rest), itemStackRoom);
                int n = Math.Min(room, rest.StackSize);
                if (n <= 0) continue;
                slot.Itemstack.StackSize += n;
                rest.StackSize -= n;
                slot.MarkDirty();
            }
            for (int i = 0; i < cap && rest.StackSize > 0; i++)
            {
                ItemSlot slot = bag[CompanionGear.StorageStart + i];
                if (slot.Itemstack != null) continue;
                int room = Math.Min(slot.GetRemainingSlotSpace(rest), rest.Collectible?.MaxStackSize ?? 0);
                int n = Math.Min(room, rest.StackSize);
                if (n <= 0) continue;
                slot.Itemstack = rest.Clone();
                slot.Itemstack.StackSize = n;
                rest.StackSize -= n;
                slot.MarkDirty();
            }

            // Punto único de registro: AddCarry() y CollectNearbyItems() convergen aquí.
            // El sobrante conserva el comportamiento de su llamador (quedarse en el suelo
            // o permanecer como EntityItem); nunca se destruye ni se duplica.
            RegisterStorageOverflowIfNeeded(rest.StackSize);
            return rest.StackSize;
        }

        /// <summary>
        /// Añade producción agrícola solo si la pila completa cabe en la mochila.
        /// A diferencia de AddCarry, nunca genera entidades de ítem en el suelo.
        /// </summary>

        /// <summary>Botín nuevo: lo que no cabe se deja en el suelo junto a él (nunca se vacía lo que ya lleva).</summary>
        void AddCarry(ItemStack stack)
        {
            if (stack == null || stack.StackSize <= 0) return;
            // Después del primer overflow no añadir más producción en este tick (por
            // ejemplo, más drops de una guadañada o de un cadáver con varias pilas).
            // Todo el excedente sigue existiendo como entidad en el mundo.
            if (HasStorageOverflowPending())
            {
                sapi.World.SpawnItemEntity(stack.Clone(), entity.Pos.XYZ);
                return;
            }

            int left = AddToBag(stack);
            if (left <= 0) return;
            ItemStack rest = stack.Clone();
            rest.StackSize = left;
            sapi.World.SpawnItemEntity(rest, entity.Pos.XYZ);
            // Si no se pudo insertar ni una unidad (por ejemplo, mochila sin
            // capacidad de botín), no existe carga que depositar y por tanto no se
            // crea la marca persistente. Se conserva el aviso local de falta de sitio.
            if (comp?.StoragePos == null && !HasStorageOverflowRequest())
                Say("msg-bag-full", 120);
        }

        // =====================================================================
        // Objeto en la mano (se ve en el modelo) y orientación
        // =====================================================================
        void SetHeld(ItemStack stack)
        {
            // Cualquier cambio real del objeto en la mano cancela la interacción Throwable
            // en curso. Reafirmar la misma pila durante el tick de piedra no la interrumpe.
            if (stoneCharging && !ReferenceEquals(stack, stoneChargeStack)) CancelStoneCharge();
            // Limpiar la mano principal también cancela cualquier tensado que quedara
            // activo al cambiar a Seguirme, pausa, supervivencia o una orden distinta.
            if (stack == null && bowDrawing) CancelBowDraw();
            ItemSlot a = (entity as EntityAgent)?.RightHandItemSlot;
            InventoryBase dress = entity.GetBehavior<EntityBehaviorContainer>()?.Inventory;
            ItemSlot b = (dress != null && dress.Count >= 16) ? dress[15] : null;

            if (!handLogged)
            {
                handLogged = true;
                Log("mano: RightHandItemSlot=" + (a != null) + ", gear[15]=" + (b != null) + ", mismo=" + ReferenceEquals(a, b));
            }

            bool changed = PutHand(a, stack);
            if (b != null && !ReferenceEquals(a, b)) changed |= PutHand(b, stack);
            if (changed) entity.WatchedAttributes.MarkAllDirty();
        }

        bool UsesCombatShieldMode()
        {
            if (comp?.IsHired != true) return false;

            // Guardia y Escolta usan el escudo solo mientras fighting está activo.
            // Fuera del combate, Escolta recupera la luz portátil y nunca deja el
            // escudo asignado como objeto secundario normal.
            if (comp.Role == CompanionRole.Guardian)
                return comp.GuardianMode == CompanionGuardianMode.Guard
                    || comp.GuardianMode == CompanionGuardianMode.Escort;

            return IsWorkCloseDefenseProfile();
        }

        ItemSlot FindCombatShieldSlot()
        {
            InventoryGeneric inv = comp?.GearInventory;
            if (inv == null) return null;

            // Preferir la ranura secundaria configurada manualmente; si allí hay una
            // linterna, buscar el escudo en cualquier otra ranura del inventario,
            // incluidas la hotbar y las ranuras de almacenamiento de mochilas.
            ItemSlot preferred = inv.Count > CompanionGear.OffhandSlot ? inv[CompanionGear.OffhandSlot] : null;
            if (CompanionGear.IsShieldItem(preferred?.Itemstack?.Collectible)
                && !IsBrokenEquipment(preferred.Itemstack)) return preferred;

            for (int i = 0; i < inv.Count; i++)
            {
                if (i == CompanionGear.OffhandSlot) continue;
                ItemSlot slot = inv[i];
                ItemStack stack = slot?.Itemstack;
                if (!CompanionGear.IsShieldItem(stack?.Collectible) || IsBrokenEquipment(stack)) continue;
                return slot;
            }
            return null;
        }

        int FindEmptyCombatStashSlot(InventoryGeneric inventory)
        {
            if (inventory == null) return -1;
            int capacity = CompanionGear.StorageCapacity(inventory);
            for (int i = 0; i < capacity; i++)
            {
                int slotIndex = CompanionGear.StorageStart + i;
                if (inventory[slotIndex]?.Itemstack == null) return slotIndex;
            }
            return -1;
        }

        bool EnsureCombatShieldInOffhand(ItemSlot shieldSlot)
        {
            InventoryGeneric inventory = comp?.GearInventory;
            if (inventory == null || shieldSlot?.Itemstack == null
                || inventory.Count <= CompanionGear.OffhandSlot) return false;

            int sourceIndex = -1;
            for (int i = 0; i < inventory.Count; i++)
            {
                if (ReferenceEquals(inventory[i], shieldSlot)) { sourceIndex = i; break; }
            }
            if (sourceIndex < 0) return false;

            ItemSlot offhandSlot = inventory[CompanionGear.OffhandSlot];
            if (sourceIndex == CompanionGear.OffhandSlot) return true;

            // Mantener el intercambio temporal ya realizado mientras siga el mismo
            // escudo en la ranura secundaria.
            if (combatShieldSourceSlotIndex >= 0
                && CompanionGear.IsShieldItem(offhandSlot.Itemstack?.Collectible)) return true;

            if (combatShieldSourceSlotIndex >= 0 && !RestoreTemporaryCombatShield()) return false;

            ItemStack shield = shieldSlot.Itemstack;
            ItemStack assignedOffhand = offhandSlot.Itemstack;
            int stashIndex = -1;
            if (assignedOffhand != null)
            {
                int storageEnd = CompanionGear.StorageStart + CompanionGear.StorageCapacity(inventory);
                stashIndex = sourceIndex >= CompanionGear.StorageStart && sourceIndex < storageEnd
                    ? sourceIndex : FindEmptyCombatStashSlot(inventory);
                if (stashIndex < 0) return false;
            }

            combatShieldSourceSlotIndex = sourceIndex;
            combatShieldStashSlotIndex = stashIndex;
            combatOffhandWasEmpty = assignedOffhand == null;

            offhandSlot.Itemstack = shield;
            if (stashIndex == sourceIndex)
            {
                // El escudo venía de almacenamiento: deja allí la luz/objeto asignado.
                shieldSlot.Itemstack = assignedOffhand;
            }
            else
            {
                if (stashIndex >= 0) inventory[stashIndex].Itemstack = assignedOffhand;
                shieldSlot.Itemstack = null;
            }

            offhandSlot.MarkDirty();
            shieldSlot.MarkDirty();
            if (stashIndex >= 0 && stashIndex != sourceIndex) inventory[stashIndex].MarkDirty();
            return true;
        }

        bool RestoreTemporaryCombatShield()
        {
            if (combatShieldSourceSlotIndex < 0) return true;
            InventoryGeneric inventory = comp?.GearInventory;
            if (inventory == null || inventory.Count <= CompanionGear.OffhandSlot) return false;

            ItemSlot offhandSlot = inventory[CompanionGear.OffhandSlot];
            ItemSlot shieldSource = combatShieldSourceSlotIndex < inventory.Count
                ? inventory[combatShieldSourceSlotIndex] : null;
            if (!CompanionGear.IsShieldItem(offhandSlot?.Itemstack?.Collectible))
            {
                // El usuario pudo cambiar el equipo manualmente durante el combate.
                // No sobrescribir esa elección; el objeto guardado sigue en inventario.
                ClearTemporaryCombatShieldState();
                return true;
            }

            if (shieldSource == null) return false;
            ItemStack shield = offhandSlot.Itemstack;
            if (combatShieldStashSlotIndex == combatShieldSourceSlotIndex
                && combatShieldStashSlotIndex >= CompanionGear.StorageStart)
            {
                if (shieldSource.Itemstack == null) return false;
                offhandSlot.Itemstack = shieldSource.Itemstack;
                shieldSource.Itemstack = shield;
            }
            else
            {
                if (shieldSource.Itemstack != null) return false;
                if (combatOffhandWasEmpty)
                {
                    offhandSlot.Itemstack = null;
                }
                else
                {
                    ItemSlot stash = combatShieldStashSlotIndex >= 0
                        && combatShieldStashSlotIndex < inventory.Count
                        ? inventory[combatShieldStashSlotIndex] : null;
                    if (stash?.Itemstack == null) return false;
                    offhandSlot.Itemstack = stash.Itemstack;
                    stash.Itemstack = null;
                    stash.MarkDirty();
                }
                shieldSource.Itemstack = shield;
            }

            offhandSlot.MarkDirty();
            shieldSource.MarkDirty();
            ClearTemporaryCombatShieldState();
            return true;
        }

        void ClearTemporaryCombatShieldState()
        {
            combatShieldSourceSlotIndex = -1;
            combatShieldStashSlotIndex = -1;
            combatOffhandWasEmpty = false;
        }

        ItemSlot FindCombatRestoreLightSlot()
        {
            InventoryGeneric inv = comp?.GearInventory;
            if (inv == null) return null;

            // Primero recuperar la fuente portátil que el propietario dejó asignada.
            ItemSlot preferred = inv.Count > CompanionGear.OffhandSlot ? inv[CompanionGear.OffhandSlot] : null;
            if (CompanionGear.IsOffhandLightItem(preferred?.Itemstack?.Collectible)) return preferred;

            // Si gear[23] estaba ocupada por el escudo, buscar un farol/antorcha/lámpara
            // real solo entre hotbar y almacenamiento activo. IsOffhandLightItem rechaza
            // cualquier objeto que solo emita luz (LightHsv) sin ser portátil.
            foreach (ItemSlot slot in ToolCandidates())
            {
                if (CompanionGear.IsOffhandLightItem(slot?.Itemstack?.Collectible)) return slot;
            }
            return null;
        }

        void MaintainOffhandItem()
        {
            if (sleeping)
            {
                RestoreTemporaryCombatShield();
                SetOffhand(null, "descanso nocturno comprometido");
                return;
            }

            if (!comp.IsHired)
            {
                RestoreTemporaryCombatShield();
                combatShieldMissingWarned = false;
                SetOffhand(null, "acompañante no contratado");
                return;
            }

            bool shieldMode = fighting && UsesCombatShieldMode();
            ItemSlot combatShield = shieldMode ? FindCombatShieldSlot() : null;
            if (shieldMode && combatShield == null && !combatShieldMissingWarned)
            {
                // No marcar el aviso como entregado si el dueño está desconectado.
                // Si ya existe cooldown, corresponde a una entrega anterior correcta.
                bool delivered = TrySay("msg-no-shield", 900f);
                if (delivered)
                {
                    combatShieldMissingWarned = true;
                    Log("combate defensivo sin escudo: continúo con el arma normal; el escudo es opcional");
                }
                else if (notifyCd.TryGetValue("msg-no-shield", out float shieldNoticeCooldown)
                    && shieldNoticeCooldown > 0f)
                {
                    combatShieldMissingWarned = true; // El aviso ya se había entregado dentro del cooldown.
                }
                else
                {
                    LogCd("offhand-shield-notice-pending", 30f,
                        "aviso de escudo pendiente: se enviará cuando el dueño esté disponible");
                }
            }
            else if (!shieldMode)
            {
                combatShieldMissingWarned = false;
            }

            // Solo una acción de arco realmente activa utiliza ambas manos durante el
            // tensado/retroceso. No basta con que quede un cooldown viejo del arco:
            // al cambiar a piedra o melee debe conservarse el escudo en la secundaria.
            bool bowOwnsBothHands = bowDrawing
                || (fighting && bowFiringTargetEntityId != 0L
                    && !bowFiringUsesStone && bowReloadTimer > 0f);
            if (bowOwnsBothHands)
            {
                SetOffhand(null, "arco usando ambas manos");
                return;
            }

            if (shieldMode)
            {
                if (combatShield?.Itemstack != null)
                {
                    if (EnsureCombatShieldInOffhand(combatShield))
                    {
                        ItemSlot equippedShield = comp.GearInventory[CompanionGear.OffhandSlot];
                        SetOffhand(equippedShield.Itemstack, "escudo colocado en la ranura secundaria durante combate");
                    }
                    else
                    {
                        // Si el inventario está lleno y no hay una ranura segura donde
                        // guardar el objeto secundario original, conservar su equipo y
                        // seguir luchando sin forzar una copia visual desde almacenamiento.
                        ItemSlot assigned = FindOffhandItemSlot();
                        SetOffhand(assigned?.Itemstack, "sin espacio seguro para intercambiar el escudo a la ranura secundaria");
                        LogCd("offhand-shield-no-stash", 30f,
                            "no equipé el escudo automático: no hay espacio de almacenamiento para preservar el objeto secundario asignado");
                    }
                }
                else
                {
                    RestoreTemporaryCombatShield();
                    // Sin escudo no se bloquea ni se cancela el combate. Si lleva luz,
                    // la conserva visible y recibe un único aviso por episodio.
                    ItemSlot light = FindCombatRestoreLightSlot();
                    SetOffhand(light?.Itemstack, light == null
                        ? "no hay linterna/antorcha portátil válida para restaurar"
                        : "restaurar luz portátil válida");
                }
                return;
            }

            if (!RestoreTemporaryCombatShield())
            {
                // No tapar un intercambio pendiente con una copia visual distinta.
                SetOffhand(comp.GearInventory[CompanionGear.OffhandSlot].Itemstack,
                    "restaurando la mano secundaria al terminar el combate");
                return;
            }

            // Fuera del combate, Guardia y Escolta recuperan una luz portátil. Escolta
            // no debe caer al escudo como fallback: en modo normal usa linterna/antorcha
            // y solo muestra el escudo cuando fighting activa el modo defensivo.
            bool escortMode = comp.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Escort;
            ItemSlot offhandSlot;
            if (UsesCombatShieldMode())
            {
                ItemSlot light = FindCombatRestoreLightSlot();
                offhandSlot = light ?? (escortMode ? null : FindOffhandItemSlot());
            }
            else
            {
                offhandSlot = FindOffhandItemSlot();
            }
            if (offhandSlot?.Itemstack == null)
            {
                SetOffhand(null, "no hay objeto portátil válido asignado a la mano secundaria");
                return;
            }

            // Si el jugador cambió la fuente de luz en la ranura, actualizar sin esperar
            // al intervalo de mantenimiento periódico.
            string wantedCode = offhandSlot.Itemstack.Collectible?.Code?.ToString();
            if (wantedCode != offhandItemCode) offhandScanCd = 0;
            else if (CompanionGear.IsShieldItem(offhandSlot.Itemstack.Collectible))
            {
                // Las variantes de escudo pueden compartir Code y diferir por atributos
                // del ItemStack; sincronizar también esos cambios con la mano real.
                ItemStack held = (entity as EntityAgent)?.LeftHandItemSlot?.Itemstack;
                if (held == null || !held.Equals(sapi.World, offhandSlot.Itemstack, GlobalConstants.IgnoredStackAttributes))
                    offhandScanCd = 0;
            }
            if (offhandScanCd > 0) return;
            offhandScanCd = 0.65f;

            SetOffhand(offhandSlot.Itemstack, "objeto secundario permitido asignado");
        }

        ItemSlot FindOffhandItemSlot()
        {
            InventoryGeneric inv = comp.GearInventory;
            if (inv == null || inv.Count <= CompanionGear.OffhandSlot) return null;

            // Solo se utiliza la ranura que el jugador asignó expresamente para luz/escudo.
            ItemSlot assigned = inv[CompanionGear.OffhandSlot];
            return CompanionGear.IsOffhandItem(assigned.Itemstack?.Collectible) ? assigned : null;
        }

        void SetOffhand(ItemStack stack, string reason = "sin detalle")
        {
            ItemSlot left = (entity as EntityAgent)?.LeftHandItemSlot;
            InventoryBase dress = entity.GetBehavior<EntityBehaviorContainer>()?.Inventory;
            ItemSlot dressLeft = (dress != null && dress.Count >= 17) ? dress[16] : null;

            bool changed = PutHand(left, stack);
            if (dressLeft != null && !ReferenceEquals(left, dressLeft)) changed |= PutHand(dressLeft, stack);
            if (changed) entity.WatchedAttributes.MarkAllDirty();

            string itemCode = stack?.Collectible?.Code?.ToString();
            if (!string.Equals(itemCode, offhandItemCode, StringComparison.OrdinalIgnoreCase))
                Log("mano secundaria: " + (itemCode ?? "vacía") + "; motivo=" + (reason ?? "sin detalle"));
            offhandItemCode = itemCode;

            // La pose holdinglanternlefthand solo se usa con luces. Los escudos deben
            // mantener su comportamiento visual propio y no heredar el agarre de linterna.
            string wantedAnimation = stack == null || CompanionGear.IsShieldItem(stack.Collectible)
                ? null : "holdinglanternlefthand";
            if (offhandAnimation != wantedAnimation)
            {
                if (offhandAnimation != null) entity.AnimManager.StopAnimation(offhandAnimation);
                offhandAnimation = wantedAnimation;
                if (offhandAnimation != null) entity.AnimManager.StartAnimation(offhandAnimation);
            }
            else if (offhandAnimation != null && !entity.AnimManager.IsAnimationActive(offhandAnimation))
            {
                // EntityPlayerBot puede actualizar las poses automáticas de mano en su
                // propio tick; reactivar el agarre genérico cuando el offhand sigue ocupado.
                entity.AnimManager.StartAnimation(offhandAnimation);
            }
        }

        // Los objetos de las manos solo se reenviaban a los clientes cuando cambiaban. Si el cliente
        // perdía esa actualización (entidad que sale y vuelve a entrar en su rango, carga de chunk,
        // paquete tardío) la herramienta o el arma seguía en la mano del servidor pero dejaba de
        // dibujarse hasta el siguiente cambio. Un reenvío periódico, sin tocar el contenido, lo repara.
        const float HeldItemResyncSeconds = 4f;
        float heldItemResyncTimer = HeldItemResyncSeconds;

        void TickHeldItemResync(float dt)
        {
            heldItemResyncTimer -= dt;
            if (heldItemResyncTimer > 0f) return;
            heldItemResyncTimer = HeldItemResyncSeconds;

            EntityAgent agent = entity as EntityAgent;
            if (agent == null || comp?.IsHired != true) return;
            ItemSlot right = agent.RightHandItemSlot;
            ItemSlot left = agent.LeftHandItemSlot;
            if (right?.Itemstack != null) right.MarkDirty();
            if (left?.Itemstack != null && !ReferenceEquals(left, right)) left.MarkDirty();
        }

        bool PutHand(ItemSlot hand, ItemStack stack)
        {
            if (hand == null) return false;
            if (stack == null)
            {
                if (hand.Itemstack == null) return false;
                hand.Itemstack = null;
                hand.MarkDirty();
                return true;
            }
            if (hand.Itemstack != null && hand.Itemstack.Equals(sapi.World, stack, GlobalConstants.IgnoredStackAttributes)) return false;
            hand.Itemstack = stack.Clone();
            hand.MarkDirty();
            return true;
        }

        void FaceTowards(double x, double z)
        {
            entity.Pos.Yaw = (float)Math.Atan2(x - entity.Pos.X, z - entity.Pos.Z);
        }

        // =====================================================================
        // Posiciones para pararse (los cofres, troncos y camas son sólidos:
        // el pathfinder no puede llegar "dentro" de ellos)
        // =====================================================================
        /// <summary>Detiene la ruta de trabajo vegetal sin alterar la navegación de otros roles.</summary>
        void StopPlantWorkNavigation()
        {
            if (tai != null) tai.PathTraverser.Stop();
            navigating = false;
            ClearPathState();
            StopWalkAnim();
            noPathTarget = null;
            noPathUntilMs = 0;
            blockedCells.Clear();
            ClearStartNodeRetry();
            replans = 0;
        }

        /// <summary>Elige una superficie junto al objetivo y confirma que el pathfinder puede alcanzarla.</summary>
        Vec3d FindAccessibleStandNear(BlockPos target, int r, bool nearTarget, int maxPathChecks = 16,
            BlockPos requiredRadiusCenter = null, System.Func<Vec3d, bool> standFilter = null, double pathTolerance = 0.8)
        {
            return FindAccessibleStandNear(target, r, nearTarget, maxPathChecks,
                requiredRadiusCenter, standFilter, pathTolerance, out _);
        }

        Vec3d FindAccessibleStandNear(BlockPos target, int r, bool nearTarget, int maxPathChecks,
            BlockPos requiredRadiusCenter, System.Func<Vec3d, bool> standFilter, double pathTolerance,
            out List<PathStep> confirmedPath, bool rejectEmptyPathOutsideArrival = false,
            bool allowAlreadyReachedStand = false, bool requireDifferentStartNodeAsGoal = false,
            double? goalHeightToleranceOverride = null, int pathExpansionLimit = 0,
            System.Func<List<PathStep>, bool> pathFilter = null,
            SkinPathSearchBudget sharedPathBudget = null)
        {
            confirmedPath = null;
            PrepNav();
            Vec3d me = entity.Pos.XYZ;
            var candidates = new List<(Vec3d stand, double score)>();
            for (int dx = -r; dx <= r; dx++)
            for (int dz = -r; dz <= r; dz++)
            for (int dy = -2; dy <= 2; dy++)
            {
                if (dx == 0 && dz == 0 && dy == 0) continue;
                int x = target.X + dx, y = target.Y + dy, z = target.Z + dz;
                if (!TryStand(x, y, z, out double sf, out BlockPos door, out bool ladder)) continue;
                if (ladder || door != null) continue;
                Vec3d stand = new Vec3d(x + 0.5, sf, z + 0.5);
                if (requiredRadiusCenter != null && !InsideGuardRadius(stand, requiredRadiusCenter)) continue;
                if (standFilter != null && !standFilter(stand)) continue;
                double dMe = me.SquareDistanceTo(stand.X, stand.Y, stand.Z);
                double score = nearTarget ? (dx * dx + dz * dz + dy * dy) * 1000.0 + dMe : dMe;
                candidates.Add((stand, score));
            }
            candidates.Sort((a, b) => a.score.CompareTo(b.score));
            int tested = 0;
            foreach (var candidate in candidates)
            {
                // Si el NPC ya ocupa físicamente este mismo punto lateral válido,
                // una ruta vacía es llegada real y no un falso positivo de A*.
                if (allowAlreadyReachedStand && standFilter != null && standFilter(me))
                {
                    int currentX = (int)Math.Floor(me.X);
                    int currentY = (int)Math.Floor(me.Y);
                    int currentZ = (int)Math.Floor(me.Z);
                    if (currentX == (int)Math.Floor(candidate.stand.X)
                        && currentZ == (int)Math.Floor(candidate.stand.Z)
                        && Math.Abs(me.Y - candidate.stand.Y) <= 0.85
                        && TryStand(currentX, currentY, currentZ, out double currentSurface,
                            out BlockPos currentDoor, out bool currentLadder)
                        && currentDoor == null && !currentLadder
                        && Math.Abs(currentSurface - me.Y) <= 0.45)
                    {
                        confirmedPath = new List<PathStep>();
                        return candidate.stand;
                    }
                }

                blockedCells.Clear();
                int requestedExpansionLimit = pathExpansionLimit > 0 ? pathExpansionLimit : MaxExpand;
                NavSearchStats pathStats = null;
                if (sharedPathBudget != null)
                {
                    if (sharedPathBudget.RemainingExpansions <= 0) break;
                    requestedExpansionLimit = Math.Min(requestedExpansionLimit,
                        sharedPathBudget.RemainingExpansions);
                    pathStats = new NavSearchStats();
                }
                List<PathStep> route = FindPath(me, candidate.stand, pathTolerance,
                    requestedExpansionLimit, pathStats,
                    requireDifferentStartNodeAsGoal, null, goalHeightToleranceOverride);
                if (sharedPathBudget != null && pathStats != null)
                    sharedPathBudget.RemainingExpansions = Math.Max(0,
                        sharedPathBudget.RemainingExpansions - pathStats.Expanded);
                if (route != null)
                {
                    // Filtros específicos de una tarea (p. ej. el espacio corporal
                    // durante el desollado) pueden invalidar una ruta antes de ejecutarla.
                    // La búsqueda de terreno sigue siendo común y no cambia su grafo.
                    if (pathFilter != null && !pathFilter(route))
                    {
                        if (++tested >= Math.Max(1, maxPathChecks)) break;
                        continue;
                    }

                    // Para Guardia/Trabajo, una ruta vacía no confirma el acceso si
                    // la posición continua aún está fuera del umbral real de TrySkin.
                    // Se prueba otro punto adyacente en lugar de suspender la patrulla
                    // con un destino que A* considera alcanzado prematuramente.
                    if (rejectEmptyPathOutsideArrival && route.Count == 0
                        && !Reached(candidate.stand, 0.8, 1.25))
                    {
                        double horizontalDx = candidate.stand.X - me.X;
                        double horizontalDz = candidate.stand.Z - me.Z;
                        double horizontalSq = horizontalDx * horizontalDx + horizontalDz * horizontalDz;
                        LogCd("guard-skin-stand-empty-route", 5f,
                            "descarto un punto de desollado cuya ruta A* quedó vacía antes de la llegada física; probaré otro acceso"
                            + "; pos=" + me + "; punto=" + candidate.stand
                            + "; distanciaHorizontal=" + Math.Sqrt(horizontalSq).ToString("0.00")
                            + "; umbral=0.80");
                        if (++tested >= Math.Max(1, maxPathChecks)) break;
                        continue;
                    }
                    confirmedPath = route;
                    if (rejectEmptyPathOutsideArrival)
                        LogCd("guard-skin-stand-route", 5f,
                            "acceso de desollado validado; pasos=" + route.Count
                            + "; pos=" + me + "; punto=" + candidate.stand);
                    return candidate.stand;
                }
                if (++tested >= Math.Max(1, maxPathChecks)) break;
            }
            return null;
        }

        /// <summary>nearTarget: elige la casilla más pegada al objetivo (cofre, cama); si no, la más cercana a él.</summary>
        Vec3d FindStandNear(BlockPos target, int r, bool nearTarget = false, bool excludeTargetFootprint = false)
        {
            PrepNav();
            Vec3d me = entity.Pos.XYZ;
            Vec3d best = null;
            double bestScore = double.MaxValue;

            for (int dx = -r; dx <= r; dx++)
            for (int dz = -r; dz <= r; dz++)
            for (int dy = -2; dy <= 2; dy++)
            {
                if (dx == 0 && dz == 0 && dy == 0) continue;
                int x = target.X + dx, y = target.Y + dy, z = target.Z + dz;
                if (excludeTargetFootprint)
                {
                    // No usar un punto en la misma columna ni encima de cualquiera
                    // de las dos mitades de la cama: al despertar podía quedar sin
                    // apoyo navegable y A* devolvía sin-nodo-inicial.
                    if (dx == 0 && dz == 0) continue;
                    BlockPos footprintPos = new BlockPos(x, target.Y, z, target.dimension);
                    if (CompanionsModSystem.IsBedBlock(sapi.World, footprintPos)) continue;
                }
                if (!TryStand(x, y, z, out double sf, out BlockPos door, out bool lad)) continue;
                if (lad || door != null) continue; // no pararse en puertas ni escaleras

                double dMe = me.SquareDistanceTo(x + 0.5, sf, z + 0.5);
                double score = nearTarget ? (dx * dx + dz * dz + dy * dy) * 1000.0 + dMe : dMe;
                if (score < bestScore) { bestScore = score; best = new Vec3d(x + 0.5, sf, z + 0.5); }
            }
            return best;
        }

        static bool Standable(IBlockAccessor ba, BlockPos p)
        {
            Block feet = ba.GetBlock(p);
            Block head = ba.GetBlock(p.UpCopy());
            Block below = ba.GetBlock(p.DownCopy());
            return Passable(feet) && Passable(head) && below.SideSolid[BlockFacing.UP.Index];
        }

        static bool Passable(Block b)
        {
            if (b.Id == 0) return true;
            return (b.CollisionBoxes == null || b.CollisionBoxes.Length == 0) && !b.IsLiquid();
        }

        // =====================================================================
        // Navegación y animaciones
        // =====================================================================
        bool Reached(Vec3d t, double horiz, double vert)
        {
            Vec3d p = entity.Pos.XYZ;
            double dx = t.X - p.X, dz = t.Z - p.Z;
            return Math.Sqrt(dx * dx + dz * dz) <= horiz && Math.Abs(t.Y - p.Y) <= vert;
        }

        void HandleStuck()
        {
            // La retirada táctica del Guardia mantiene fighting=false, por lo que no
            // entra en las ramas normales de recuperación de combate/huida. Si su ruta
            // falla, liberar ese estado y volver temporalmente a defensa: mantener
            // Combat como propietario mientras RunAwayFrom repite el mismo destino
            // produciría una espera sin movimiento ni salida.
            if (guardThreatRetreating && guardThreatEntityId != 0L)
            {
                long failedThreatId = guardThreatEntityId;
                Entity failedThreat = sapi?.World?.GetEntityById(failedThreatId);
                guardThreatRetreatUnavailableEntityId = failedThreatId;
                guardThreatRetreatUnavailableUntilMs = (sapi?.World?.ElapsedMilliseconds ?? 0L) + 6000L;
                guardThreatRetreating = false;
                guardThreatEntityId = 0L;
                StopNav();
                if (failedThreat != null && failedThreat.Alive && IsHostile(failedThreat)
                    && HasUsableCombatKit())
                {
                    fighting = true;
                    LogCd("guard-retreat-route-failed-" + failedThreatId, 6f,
                        "A* no pudo ejecutar la retirada táctica; dejo de insistir en esa ruta y mantengo defensa temporal contra la amenaza para evitar un bloqueo");
                }
                else
                {
                    fighting = false;
                    damageResponseCombatActive = false;
                    TraceCombatTargetLost("falló la retirada táctica y la amenaza dejó de ser válida");
                    if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.Combat)
                        TaskCoordinatorComplete(AutonomyIntent.Combat, "la retirada falló y ya no queda una amenaza válida");
                    CompleteDamageResponseLearningIfClear();
                    LogCd("guard-retreat-no-threat-" + failedThreatId, 8f,
                        "la retirada falló y la amenaza ya no es válida; libero el estado táctico");
                }
                return;
            }

            // Fallo de una ruta A* iniciada específicamente por Recovery: registrar
            // el fallo real y dejar que el motor vuelva a buscar una ruta alternativa.
            if (preservationRouteActive && preservationExitTarget != null
                && navTarget != null && navTarget.DistanceTo(preservationExitTarget) <= 0.65d)
            {
                preservationRouteActive = false;
                preservationExitTarget = null;
                CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalRecovery,
                    DecisionLearningOutcome.ExecutionFailure, 0.7f);
                preservationNextProbeAtMs = (sapi?.World?.ElapsedMilliseconds ?? 0L) + 1500L;
                StopNav();
                LogCd("preservation-a-star-failed", 8f,
                    "A* informó que la ruta de salida construida no pudo completarse; volveré a evaluar las escaleras y los bloques disponibles");
                return;
            }

            // Fallo real de desplazamiento durante una huida. No registrar como fallo
            // si el enemigo sigue activo sin una ruta atascada: eso queda sin resolver.
            if (fleeing && !fighting)
            {
                CompleteSurvivalLearningObservation(DecisionLearningAction.Flee,
                    DecisionLearningOutcome.ExecutionFailure, 0.65f);
                fleeing = false;
                fleeTimer = 0f;
                fleeThreatEntityId = 0L;
                StopNav();
                if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.Flee)
                    TaskCoordinatorComplete(AutonomyIntent.Flee, "la ruta de retirada quedó atascada; reintentaré con un nuevo destino");
                LogCd("survival-flee-a-star-failed", 8f,
                    "A* no pudo completar la ruta de retirada; volveré a evaluar la amenaza y otro destino seguro");
                return;
            }

            if (fighting)
            {
                // OnNavFail ya puso en espera temporal al enemigo y liberó la ruta.
                // No ejecutar ResetJob aquí: el combate debe poder elegir otra amenaza
                // sin perder un desollado suspendido ni el progreso de otro trabajo.
                LogCd("combat-stuck-recover", 8f,
                    "la ruta de combate falló; conservo el trabajo suspendido y busco otro objetivo accesible");
                return;
            }

            if (deliveringToOwner)
            {
                // La entrega es una submodalidad logística. Si su ruta falla, no dejar
                // que la recuperación genérica borre el trabajo suspendido del perfil.
                SwitchOwnerDeliveryToChest("falló la navegación durante la entrega al propietario");
                return;
            }

            // El regreso al punto guardado tras una huida no es un objetivo de
            // HarvestGrass. Si A* falla, no dejar que el ResetJob genérico lo borre
            // ni que el trabajador siga reclamando la misma coordenada eternamente.
            if (grassWorkReturnAfterFlee != null
                && comp?.IsHired == true && comp.Role == CompanionRole.Harvester
                && comp.Order == CompanionOrder.Work
                && !depositing && !fighting && !fleeing && !retreating
                && !hungerBlocked && !bedTrip && !waterEscapeActive
                && !temporalStormSafetyActive)
            {
                RegisterGrassWorkReturnNavigationFailure("A* informó que no pudo completar el regreso");
                return;
            }

            bool isPlantWorkJob = job == Job.HarvestGrass;
            bool higherPriorityIntent = depositing || fighting || fleeing || retreating || hungerBlocked || bedTrip;
            if (isPlantWorkJob && !higherPriorityIntent)
            {
                // Corte de hierba usa el coordinador compartido de World Awareness.
                // No se debe volver al antiguo sistema de aproximación si falla una ruta.
                if (HandlePlantWorkNavigationFailure()) return;

                if (plantWorkTarget != null)
                {
                    ClearPlantWorkTarget(plantWorkKind, true,
                        "falló una ruta fuera de la fase de aproximación; libero el objetivo y pruebo otro");
                }
                else
                {
                    StopPlantWorkNavigation();
                    ResetPlantWorkCoordinator();
                    if (job == Job.HarvestGrass)
                    {
                        recollectionPos = null;
                        jobStand = null;
                        ResetGrassCut();
                        scanTimer = 0f;
                        job = Job.None;
                    }
                }
                return;
            }

            long until = sapi.World.ElapsedMilliseconds + 180000;
            bool preserveSuspendedSkin = job == Job.Skin
                && (skinSuspendedByPriority || skinSuspendedForStorage)
                && !skinPriorityTaskResumed && skinTarget != null && IsLootableCorpse(skinTarget);
            if (retreating)
            {
                // Si HealthRetreat falla mientras CorpseSalvage está suspendido, el
                // fallo pertenece a la ruta médica, no al acceso al cadáver. Mantener
                // el objetivo y progreso. En Guardia/Trabajo, no iniciar otra búsqueda
                // local completa en el mismo tick ni en el siguiente: aplicar un margen
                // breve compartido incluso cuando falló la ejecución de una ruta válida.
                CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalHealthRetreat,
                    DecisionLearningOutcome.ExecutionFailure, 0.65f);
                healthRetreatStand = null;
                healthRetreatRetry = 4f;
                if (IsGuardWorkProfile())
                {
                    healthThreatRetreatUnavailableEntityId = 0L;
                    healthThreatRetreatUnavailablePosition = null;
                    healthThreatRetreatRetryUntilMs = (sapi?.World?.ElapsedMilliseconds ?? 0L) + 1000L;
                }
                LogCd("health-route", 30f, "no pude llegar al refugio; buscaré otro acceso seguro");
            }
            else if (job == Job.Chop)
            {
                foreach (BlockPos p in logs) bad[p] = until;
            }
            else if (job == Job.Skin && !preserveSuspendedSkin && skinTarget != null)
                RegisterCorpseAccessFailure(skinTarget);
            else if (comp.Role == CompanionRole.Guardian && guardExploreActive && guardExploreReturning)
            {
                RegisterGuardExplorationReturnFailure();
            }
            else if (comp.Role == CompanionRole.Guardian && guardExploreActive && guardWaypoint != null)
            {
                // Si falla la ida, no descarta la memoria: vuelve al último punto seguro
                // antes de intentar otra puerta o escalera.
                CompleteGuardInterest(false);
                guardWaypoint = null;
                guardWaypointInterest = null;
                guardExploreReturning = true;
                guardExploreReturnRetry = 0f;
                guardExploreReturnFailures = 0;
                guardWaypointPause = 1f;
                LogCd("guard-explore-leg-failed", 20f,
                    "no pude alcanzar el extremo de esta conexión; regreso al último punto seguro memorizado");
            }
            else if (comp.Role == CompanionRole.Guardian && guardWaypoint != null)
            {
                CompleteGuardInterest(false);
                guardWaypoint = null;
                guardWaypointPause = 2f;
            }
            else if (depositing)
            {
                // nunca se tira la carga: si no llega al cofre, lo deja para más tarde y avisa
                depositFails++;
                depPhase = DepPhase.Approach;
                if (depositFails >= 2)
                {
                    RejectStoragePosition(comp.StoragePos,
                        "se agotaron dos intentos de navegación hasta el cofre asignado");
                    Log("no llego al cofre asignado; conservo su asignación y no buscaré cofres no asignados");
                    depositBlockedUntil = 90f;
                    autoDepositTimer = 0f; // marca el reintento; la capacidad se revalida antes de iniciar
                    depositing = false;
                    depositFails = 0;
                    Say(comp.StoragePos == null ? "msg-storage-assign-required" : "msg-chest-unreachable", 120);
                }
            }
            else if (bedTrip)
            {
                bedStand = null;
                bedPreparedPath = null;
                bedFor = null;
                bedRetryTimer = 8f;
                LogCd("bedroute", 30f, "no pude llegar a la cama; volveré a calcular la ruta");
            }

            bedTrip = false;
            if (preserveSuspendedSkin)
            {
                // El destino cuya ruta falló era una prioridad temporal (retirada,
                // descanso, regreso o depósito), no el cadáver. Detener ese traverser
                // y conservar la tarea suspendida para que el coordinador la revalide.
                SetHeld(null);
                StopNav();
                if (guardReturning)
                {
                    guardReturning = false;
                    guardReturnRetry = 5f;
                }
                LogCd("skin-preserved-after-priority-nav-failure-" + skinTarget.EntityId, 8f,
                    "falló una ruta de prioridad o logística; conservo el mismo cadáver y el progreso de desollado; no lo marco inaccesible");
            }
            else
            {
                ResetJob();
            }
        }

        bool ShouldPreserveGuardCombatClimbTransition()
        {
            // Las emergencias de prioridad superior (muerte, salida del agua,
            // recuperación de navegación y retirada médica) sí pueden interrumpirla.
            if (autonomyIntentThisTick != AutonomyIntent.None
                && GetAutonomyPriority(autonomyIntentThisTick) < GetAutonomyPriority(AutonomyIntent.Combat))
                return false;

            if (!IsGuardWorkProfile() || !navigating || path == null
                || pathIdx < 0 || pathIdx >= path.Count)
                return false;

            StepKind activeKind = path[pathIdx].Kind;
            if (activeKind != StepKind.ClimbUp && activeKind != StepKind.ClimbDown)
                return false;

            // El primer tick de combate puede coincidir con una escalera que empezó
            // justo antes de detectar al enemigo. También puede caer justo en el límite
            // entre dos tramos verticales: el paso anterior seguirá siendo ClimbUp/Down,
            // aunque stepStarted esté temporalmente a false antes del tramo siguiente.
            bool continuingVerticalSequence = stepStarted
                || (pathIdx > 0 && (path[pathIdx - 1].Kind == StepKind.ClimbUp
                    || path[pathIdx - 1].Kind == StepKind.ClimbDown));
            if (IsGuardCombatNavigation() && continuingVerticalSequence)
                guardCombatClimbTransition = true;
            return guardCombatClimbTransition;
        }

        void StopNav()
        {
            plannedWaterDestinationActive = false;
            plannedWaterTraversalGraceUntilMs = 0L;
            // Una tarea superior cancela también una búsqueda de posiciones de combate
            // aún sin ruta ejecutable; no debe sobrevivir a un cambio de propietario.
            combatPositionSearch = null;
            guardThreatRetreatSearch = null;
            healthThreatRetreatSearch = null;
            // Si otra interrupción legítima cancela el recorrido acuático, limpiar sus
            // metadatos junto con la ruta compartida. WaterEscape permanece activo y
            // el coordinador puede solicitar una ruta nueva desde la posición real.
            if (waterEscapeRouteActive || waterEscapeSearchActive)
            {
                waterEscapeRouteActive = false;
                waterAscendPulseCooldown = 0f;
                waterRouteKind = WaterRouteKind.None;
                ResetWaterExitSearch();
                if (jumpTimer > 0f) { jumpTimer = 0f; SetJump(false); }
                waterEscapeRetryTimer = Math.Max(waterEscapeRetryTimer, 0.25f);
            }
            if (!navigating)
            {
                // Puede quedar una ruta de aprendizaje pendiente aunque el traverser
                // ya haya detenido el movimiento por otra transición del worker.
                DiscardNavigationLearningRoute(DecisionLearningOutcome.Interrupted);
                ClearCombatRetreatLearningPending();
                return;
            }
            if (ShouldPreserveGuardCombatClimbTransition())
            {
                LogCd("guard-combat-climb-stop-deferred", 2f,
                    "no cancelo la escalera a mitad de transición; terminaré la salida antes de detener o cambiar la ruta");
                return;
            }
            ClearCombatRetreatLearningPending();
            tai.PathTraverser.Stop();
            navigating = false;
            ClearPathState();
            StopWalkAnim();
        }

        void ResetJobKeepNav()
        {
            if (depPhase != DepPhase.Approach) AbortDeposit();
            ResetTreeSearch();
            job = Job.None;
            ResetPlantWorkCoordinator();
            ResetPlantWorkSearchCaches();
            chopNeeded = 0;
            logs.Clear();
            jobStand = null;
            recollectionPos = null;
            ResetGrassCut();
            skinTarget = null;
            skinStand = null;
            guardSkinExcursion = false;
            skinElapsed = 0;
            skinSwing = 0;
            skinDuration = 0;
            skinSuspendedForStorage = false;
            skinSuspendedByPriority = false;
            skinPriorityTaskResumed = false;
            skinAccessNeedsRevalidation = false;
            skinResumeAccessRetryTimer = 0f;
            skinResumeAccessFailures = 0;
        }

        void ResetJob()
        {
            ResetJobKeepNav();
            directMode = false;
            if (depPhase != DepPhase.Approach) depPhase = DepPhase.Approach;
            StopNav();
        }

        void ResetAll()
        {
            // Antes de descartar el estado táctico, guardar como no ejecutadas/interrumpidas
            // las decisiones pendientes. No usar el reinicio como una etiqueta de fallo.
            DiscardPendingDecisionLearning();
            // ResetAll representa un cambio de sesión/estado completo (KO, pasajero,
            // contrato o limpieza). No arrastrar una racha de flechas ni un compromiso
            // a melee a través de ese límite; el modelo persistente conserva su aprendizaje.
            ResetCombatSupervisorState();
            ReleaseRescueClaim();
            ResetPlantWorkCompletionState();
            ClearGrassWorkReturnAfterFlee();
            recollectionDefenseFleeRequested = false;
            recollectionDefenseFleeHoldTimer = 0f;
            recollectionDefenseRetreatCooldown = 0f;
            recollectionDefenseRetreatUnavailableUntilMs = 0L;
            CancelBowDraw();
            CancelStoneCharge();
            bowFiringStand = null;
            bowFiringTargetEntityId = 0L;
            bowFiringUsesStone = false;
            combatPositionSearch = null;
            ResetJob();
            depositing = false;
            deliveringToOwner = false;
            TaskCoordinatorResetForSession("ResetAll / orden o contrato reiniciado");
            autoDepositTimer = AutoDepositInterval;
            fleeing = false;
            fighting = false;
            damageResponseCombatActive = false;
            damageResponseFleeActive = false;
            fleeThreatEntityId = 0;
            guardCombatThreatPresent = false;
            combatSleepHoldTimer = 0f;
            retreating = false;
            healthRetreatFor = null;
            healthRetreatStand = null;
            healthRetreatRetry = 0;
            healthThreatRetreatUnavailableEntityId = 0L;
            healthThreatRetreatRetryUntilMs = 0L;
            healthThreatRetreatUnavailablePosition = null;
            healthThreatRetreatSearch = null;
            hungerBlocked = false;
            healthAwaitingMedicine = false;
            healedItemThisTick = false;
            fleeTimer = 0;
            CancelGuardVisit(false);
            guardVisitResumePatrol = false;
            guardVisitTimer = -1f;
            guardThreatRetreating = false;
            guardThreatEntityId = 0;
            SetHeld(null);
            RestoreTemporaryCombatShield();
            SetOffhand(null);
            if (sleeping) WakeUp();
        }

        // ---- animaciones (códigos definidos en helper.json) ----
        /// <summary>Caminar/correr se animan según el movimiento REAL (UpdateLocomotionAnim); aquí solo trepar y nadar.</summary>
        void StartWalkAnim(string code)
        {
            if (code == "climbup") { climbingAnim = true; StartAnim("climbup"); }
            else if (code == "swim") { swimAnimOn = true; StartAnim("swim"); }
        }

        void StopWalkAnim()
        {
            if (climbingAnim) { climbingAnim = false; StopAnim("climbup"); }
        }

        /// <summary>La animación de andar solo suena si de verdad se mueve (evita quedarse "andando" parado).</summary>
        void UpdateLocomotionAnim(float dt)
        {
            Vec3d p = entity.Pos.XYZ;
            if (locoPrev == null) { locoPrev = p; return; }
            double dx = p.X - locoPrev.X, dz = p.Z - locoPrev.Z;
            double v = Math.Sqrt(dx * dx + dz * dz) / Math.Max(dt, 0.001f);
            locoPrev = p;
            locoSpeed = locoSpeed * 0.75 + v * 0.25;

            string want = null;
            if (!(sleeping || swimming || climbingAnim))
            {
                if (locoSpeed > 3.0) want = "sprint";
                else if (locoSpeed > 0.5) want = "walk";
            }
            if (want == locoAnim) return;
            if (locoAnim != null) StopAnim(locoAnim);
            locoAnim = want;
            if (want != null) StartAnim(want);
        }

        string GetToolBlockHitAnimation(ItemSlot toolSlot, string fallback)
        {
            CollectibleObject collectible = toolSlot?.Itemstack?.Collectible;
            if (collectible == null) return fallback;

            // ItemKnife.GetHeldTpHitAnimation solo consulta knifeHitBlockAnimation
            // cuando byEntity es EntityPlayer con BlockSelection. Este compañero es
            // EntityPlayerBot, por lo que leemos el mismo atributo que ItemKnife carga
            // en OnLoaded y usamos su valor vanilla (knifecut) como fallback.
            if (CompanionCompat.ToolOf(collectible, toolSlot) == EnumTool.Knife)
            {
                string knifeAnimation = collectible.Attributes?["knifeHitBlockAnimation"].AsString("knifecut");
                return string.IsNullOrWhiteSpace(knifeAnimation) ? "knifecut" : knifeAnimation;
            }

            // Para el resto de herramientas, delega en la animación configurada por
            // el propio objeto, igual que el sistema de animaciones de mano vanilla.
            string hitAnimation = collectible.GetHeldTpHitAnimation(toolSlot, entity);
            return string.IsNullOrWhiteSpace(hitAnimation) ? fallback : hitAnimation;
        }

        void PlayOnce(string code, float duration)
        {
            if (oneShotCode != null && oneShotCode != code) StopAnim(oneShotCode);
            StopAnim(code);
            StartAnim(code);
            oneShotCode = code;
            oneShotTimer = duration;
        }

        void StartAnim(string code)
        {
            if (!entity.AnimManager.IsAnimationActive(code)) entity.AnimManager.StartAnimation(code);
        }

        void StopAnim(string code)
        {
            entity.AnimManager.StopAnimation(code);
        }
    }
}
