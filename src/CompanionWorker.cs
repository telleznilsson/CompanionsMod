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
        const int MaxTreeBlocks = 150;
        const int TreeSearchColumnsPerTick = 28;
        const int TreeSearchCandidateChecksPerTick = 256;
        const int StorageSearchRadius = 40; // búsqueda de cofres independiente del radio del trabajo (máximo de trabajo: 25)
        const int StorageSearchVerticalRange = 16;
        const float BowDrawDuration = 1.0f;       // Duración de tensado solicitada: 1 segundo.
        const float BowReleaseCooldown = 0.55f;  // Deja terminar bowhit antes del siguiente tensado.
        const float HealthRetreatStart = 0.45f;
        const float HealthRetreatResume = 0.80f;
        const int MaxHostilesWithCombatSupport = 3;
        const float OwnerDeliveryRetryDelay = 20f;
        const float CombatSleepGraceSeconds = 12f;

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
        int depositStandFailStreak;
        bool sleepRestoreChecked, sleepRestoredFromSave;
        bool knockoutPaused;
        // El Guardia conserva el turno defensivo mientras queden hostiles en su zona,
        // incluso si todos están en espera de una nueva validación de acceso.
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

        // Patrulla del guardián: el centro/radio son independientes del modo escolta.
        float guardPostCombatPause, guardWaypointPause, guardInterestScan, guardReturnRetry;
        bool guardThreatRetreating;
        long guardThreatEntityId;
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
        bool storageNeedsAlternativeSearch;
        float ownerDeliveryRetryTimer, ownerDeliveryRouteWait;
        Vec3d depositStand;
        List<PathStep> depositApproachPath;
        Vec3d depositApproachOrigin;
        BlockPos depositFor, lastStorageFor;
        readonly HashSet<int> depSkipped = new HashSet<int>();

        // Caché de candidatos de almacenamiento por posición física. Dos cofres que
        // comparten inventario se conservan como candidatos separados porque sus caras
        // transitables pueden ser distintas. La validez se reevalúa antes de cada ruta.
        readonly Dictionary<(int x, int y, int z), (long untilMs, bool routeDependent)> rejectedStorageUntilMs =
            new Dictionary<(int x, int y, int z), (long untilMs, bool routeDependent)>();
        readonly HashSet<(int x, int y, int z)> storageCandidateUsedThisScan =
            new HashSet<(int x, int y, int z)>();
        List<(BlockPos pos, bool empty, bool locked, int fitStacks, double distanceSq, string blockCode, int slots)> storageCandidateCache;
        int storageCandidateCursor;
        BlockPos storageCandidateScanOrigin;
        long storageCandidateScanAtMs, storageCandidateNextRescanMs;
        int storageCandidateScanDimension = int.MinValue;

        // ---- temporizadores ----
        float scanTimer, actionCd, idleCd, healCd, blockedUntil, logTimer, fleeTimer, roamCd, jumpTimer;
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
        float bowDrawElapsed, bowReloadTimer, offhandScanCd, combatPathScanCd;
        float bowPositionScanCd;
        bool combatTargetValidationPending;
        bool guardCombatNoTargetGraceActive;
        long guardCombatNoTargetSinceMs;
        // Evita que la presencia de hostiles sin ruta mantenga Combat/StopNav indefinidamente.
        bool guardCombatZoneNoPathGraceActive;
        long guardCombatZoneNoPathSinceMs;
        long guardCombatZoneRetryAtMs;
        long bowMeleeFallbackTargetEntityId;
        // Diagnóstico por transición: permite saber si el guardia vuelve al mismo
        // hostil, cambia de objetivo o pierde repetidamente un objetivo inaccesible.
        long combatDiagnosticTargetEntityId, combatDiagnosticTargetStartedMs;
        long combatTargetPathFailureEntityId, combatTargetPathFailureSinceMs;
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
        struct CombatPathCacheEntry
        {
            public bool Safe;
            // True solo cuando la búsqueda A* terminó de evaluar sus candidatas sin ruta.
            // Los fallos de movimiento y búsquedas incompletas conservan su gracia original.
            public bool AStarSearchComplete;
            public Vec3d Stand;
            public Vec3d TargetPosition;
            public Vec3d RouteOrigin;
            public List<PathStep> Route;
            // Vector de la misma evaluación neuronal que seleccionó este stand y su ruta A*.
            // Es temporal: no se persiste ni altera el formato de memoria compartida.
            public float[] LearningFeatures;
            public bool RadiusConstrained;
            public int RadiusCenterX, RadiusCenterY, RadiusCenterZ;
            public float GuardRadius;
            public int FailureCount;
            public long RetryAtMs;
            // El aplazamiento de un objetivo sin punto de tiro no es un fallo de su
            // ruta melee. Se conserva en la misma entrada, pero en campos separados,
            // para no destruir un stand cuerpo a cuerpo que A* ya hubiese validado.
            public long BowFallbackRetryAtMs;
            public Vec3d BowFallbackTargetPosition;
            public bool BowFallbackHoldWhenLineOfSight;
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
                sleepRestoredFromSave = false;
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
            ResetLocomotionAfterKnockout();
            Log("KO: trabajador detenido; navegación, combate y tarea activa suspendidos hasta el rescate");
        }

        void ResetLocomotionAfterKnockout()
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
                sleepRestoredFromSave = false;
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

            ResetLocomotionAfterKnockout();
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
        // Los avisos críticos de fin/espera de corte de hierba usan este resultado para
        // no marcarse como enviados si el dueño está desconectado o hay cooldown.
        bool TrySay(string key, float cooldown, params object[] extra)
        {
            if (notifyCd.TryGetValue(key, out float cd) && cd > 0) return false;
            if (comp == null || string.IsNullOrEmpty(comp.OwnerUid)
                || !(sapi?.World?.PlayerByUid(comp.OwnerUid) is IServerPlayer owner)) return false;

            var args = new object[1 + extra.Length];
            args[0] = MyName();
            extra.CopyTo(args, 1);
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
                if (comp?.IsHired == true)
                    TaskCoordinatorTryClaim(AutonomyIntent.Dead, "entidad muerta; detener toda actividad");
                RecordAutonomyIntent(AutonomyIntent.Dead);
                StopNav();
                return;
            }

            tai ??= entity.GetBehavior<EntityBehaviorTaskAI>();
            if (tai == null)
            {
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

            navStartRetryTimer = Math.Max(0f, navStartRetryTimer - dt);
            attackLogCd -= dt; dangerLogCd -= dt; scanTimer -= dt; actionCd -= dt; idleCd -= dt;
            helpRequestCooldown = Math.Max(0f, helpRequestCooldown - dt);
            ownerDeliveryRetryTimer = Math.Max(0f, ownerDeliveryRetryTimer - dt);
            escortThreatCountCooldown = Math.Max(0f, escortThreatCountCooldown - dt);
            guardThreatEvaluationCooldown = Math.Max(0f, guardThreatEvaluationCooldown - dt);
            offhandScanCd = Math.Max(0f, offhandScanCd - dt);
            bowReloadTimer = Math.Max(0f, bowReloadTimer - dt);
            bowPositionScanCd = Math.Max(0f, bowPositionScanCd - dt);
            combatPathScanCd = Math.Max(0f, combatPathScanCd - dt);
            combatSleepHoldTimer = Math.Max(0f, combatSleepHoldTimer - dt);
            healCd -= dt; blockedUntil -= dt; roamCd -= dt; depositBlockedUntil -= dt; perishScan -= dt;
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
                navigating = false;
                HandleStuck();
                idleCd = 2;
                roamCd = 2;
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
            bool recollectionCloseDefense = role == CompanionRole.Harvester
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
            if (!hadFoodBeforeHungerTick && HasFood() && satLocal < EntityBehaviorCompanion.MaxSaturation * 0.80f)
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
            if (role == CompanionRole.Harvester && order == CompanionOrder.Work
                && TickGrassWorkReturnAfterFlee())
            {
                return;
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
                && satLocal < EntityBehaviorCompanion.MaxSaturation * 0.80f && HasFood();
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

            // La ventana de sueño se evalúa antes del límite de guardia. Al amanecer,
            // primero despierta y vuelve a la posición junto a la cama; después se
            // comprueba si debe regresar al puesto. Durante el día se cancela cualquier
            // viaje pendiente a la cama.
            // Escolta y una pausa manual nunca se interrumpen para ir a dormir, incluso si la orden
            // general no es Follow. Si estaba durmiendo o viajando a la cama, despierta
            // y cancela ese desplazamiento para recuperar la protección/seguimiento.
            bool sleepWindow = !escortMode && order != CompanionOrder.Follow && order != CompanionOrder.Pause && IsNight() && comp.BedPos != null;
            bool combatPreventsSleep = fighting || fleeing || retreating
                || guardCombatThreatPresent || combatTargetValidationPending
                || combatSleepHoldTimer > 0f
                || coordinatedTaskOwner == AutonomyIntent.Combat
                || coordinatedSuspendedTasks.Contains(AutonomyIntent.Combat);
            if (combatPreventsSleep)
                CancelSleepForCombat();
            if (sleeping && !sleepWindow && coordinatedTaskOwner == AutonomyIntent.Sleep)
            {
                // Solo el fin natural de la noche genera el saludo matutino. Despertar
                // por combate o por una orden manual no debe fingir que ha amanecido.
                bool naturalMorningWake = !IsNight();
                WakeUp(naturalMorningWake);
                TaskCoordinatorComplete(AutonomyIntent.Sleep, "la ventana de sueño terminó o cambió la orden");
            }
            if (bedTrip && !sleepWindow && !sleeping
                && coordinatedTaskOwner == AutonomyIntent.Sleep)
            {
                // Cancelar la ruta de cama mientras Sleep todavía conserva la propiedad.
                StopNav();
                bedTrip = false;
                bedFor = null;
                bedStand = null;
                bedPreparedPath = null;
                bedRetryTimer = 0;
                TaskCoordinatorComplete(AutonomyIntent.Sleep, "el viaje a la cama dejó de ser aplicable");
            }
            // bedTrip no se activa por el simple inicio del horario nocturno.
            // DoSleep lo activa solo después de encontrar un punto accesible e iniciar
            // realmente el desplazamiento hacia la cama.

            // El viaje a la cama tiene prioridad sobre el límite del puesto.
            // DoSleep solo bloquea el ciclo cuando realmente viaja o ya está durmiendo;
            // si no encuentra acceso, deja continuar la IA normal.
            if (!combatPreventsSleep && sleepWindow && (sleeping || bedTrip || bedRetryTimer <= 0f))
            {
                if (!TaskCoordinatorTryClaim(AutonomyIntent.Sleep, "ventana nocturna; dormir o viajar a la cama")) return;
                if (role == CompanionRole.Guardian && guardVisitActive)
                    CancelGuardVisit(true);
                if (DoSleep())
                {
                    RecordAutonomyIntent(AutonomyIntent.Sleep);
                    return;
                }
                TaskCoordinatorComplete(AutonomyIntent.Sleep, "no hay acceso disponible a la cama; continuar con otras tareas");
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
            if (order == CompanionOrder.Follow)
            {
                // Un cadáver ya seleccionado conserva su continuidad antes de reclamar
                // el seguimiento; de lo contrario FollowOwner lo suspendería cada Tick.
                if (job == Job.Skin && TryRunCoordinatedSkin("orden Seguir", true)) return;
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
                // Un cadáver nuevo y cercano puede suspender el seguimiento de forma puntual.
                if (TryRunCoordinatedSkin("orden Seguir", true)) return;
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
                DoFollow();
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
                StopNav();
                HoldPosition();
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
            bowReloadTimer = 0;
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
            bowMeleeFallbackTargetEntityId = 0;
            guardVisitTimer = -1f;
            ResetJob();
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

            if (sp?.Entity == null || modSys.PlayerAtCompanionLimit(greetUid)) { greetUid = null; return false; }

            double d = entity.Pos.XYZ.DistanceTo(sp.Entity.Pos.XYZ);
            if (d > 40) { greetUid = null; StopNav(); return false; } // el jugador se fue lejos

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
                greetTimer = Math.Min(6.5f, 2.2f + line.Length * 0.035f); // da tiempo a leer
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
            waterEscapeRouteActive = false;
            waterEscapeRetryTimer = 0f;
            waterAscendPulseCooldown = 0f;
            ResetWaterExitRetryState();
            ResetWaterExitSearch();
            waterRouteKind = WaterRouteKind.None;
            waterDryTimer = 0f;
            waterDrySamples = 0;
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
            ResetTreeSearch();
            if (depPhase != DepPhase.Approach) AbortDeposit();
            if (job != Job.None || navigating) ResetJob();
            if (sleeping) WakeUp();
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

        void DoFollow()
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
            if (d > 2.15)
            {
                float sp = ownerDistance > 12 ? RunSpeed : FollowSpeed;
                // Seguir una superficie apoyada, no la coordenada aérea del dueño.
                // Un margen menor obliga a cruzar una abertura cuando los dos están
                // cerca pero separados por el hueco; el retarget sigue siendo estable.
                GoTo(followTarget, sp, 1.85f, ownerDistance > 12 ? 2.5 : 1.5);
            }
            else StopNav();
        }

        // =====================================================================
        // Leñador
        // =====================================================================
        /// <summary>true si debe seguir con lo suyo; false si ya se ocupó de la mochila (llevarla al cofre o esperar).</summary>
        bool BagOk()
        {
            bool bagThresholdReached = FreeStorageSlots() <= 2;

            // Si no hay destino confirmado, no esperamos a que el inventario llegue a
            // cero espacios para iniciar la búsqueda. Si el destino guardado está en un
            // chunk sin cargar, buscamos otro cofre visible sin borrar la asignación de respaldo.
            if (bagThresholdReached && HasLoot()
                && (comp.StoragePos == null || storageNeedsAlternativeSearch)
                && storageSearchTimer <= 0f)
            {
                storageSearchTimer = 30f;
                bool forceDifferent = comp.StoragePos != null;
                if (TrySelectNearbyStorageChest(forceDifferent, retainApproachRoute: false))
                {
                    storageNeedsAlternativeSearch = false;
                    depositBlockedUntil = 0f;
                }
            }

            if (depositing || bagThresholdReached)
            {
                if (!depositing && comp.Role == CompanionRole.Harvester && HasLoot()
                    && ownerDeliveryRetryTimer <= 0f && PlayerNearSurface(out _))
                {
                    deliveringToOwner = true;
                    TaskCoordinatorLogRequest(AutonomyIntent.Deposit, "mochila cerca del límite; entrega al propietario solicitada por BagOk");
                    return false;
                }
                if (CanDeposit() && HasLoot())
                {
                    depositing = true;
                    TaskCoordinatorLogRequest(AutonomyIntent.Deposit, "BagOk detectó capacidad insuficiente");
                    return false;
                }

                depositing = false;
                if (FreeStorageSlots() <= 0)
                {
                    Say(comp.StoragePos == null ? "msg-bag-full" : "msg-chest-unreachable", 120);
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
                    if (FreeStorageSlots() > 2)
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
                return;
            }

            // Un destino guardado puede faltar o estar temporalmente bloqueado.
            // La búsqueda reutiliza el radio ya establecido de 40 bloques.
            if (comp.StoragePos == null)
            {
                storageSearchTimer = 0f;
                if (!TrySelectNearbyStorageChest(false)) storageSearchTimer = 30f;
            }
            else if (depositBlockedUntil > 0f)
            {
                storageSearchTimer = 0f;
                TrySelectNearbyStorageChest(true);
            }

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
                Say("msg-chest-unreachable", 120);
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
            if (collectCenter == null) return;
            Entity[] found = sapi.World.GetEntitiesAround(collectCenter, 14f, 14f, e => e is EntityItem && e.Alive);
            if (found == null || found.Length == 0) return;
            foreach (Entity e in found)
            {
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
                    BlockPos checkPos = new BlockPos(x, y, z);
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
                && treeSearchTestedTrees < 12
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

            if (treeSearchTestedTrees >= 12 || treeSearchCandidateIndex >= treeSearchCandidates.Count)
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
            int minY = Math.Max(0, treeSearchCenter.Y - 8);
            int maxY = Math.Min(ba.MapSizeY - 1, treeSearchCenter.Y + 20);

            while (treeSearchCursor < totalColumns && processedColumns < TreeSearchColumnsPerTick)
            {
                int index = treeSearchCursor++;
                int dx = (index % treeSearchSpan) - treeSearchRadius;
                int dz = (index / treeSearchSpan) - treeSearchRadius;
                if (dx * dx + dz * dz > treeSearchRadius * treeSearchRadius) continue;
                processedColumns++;

                int x = treeSearchCenter.X + dx;
                int z = treeSearchCenter.Z + dz;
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

        bool IsRecollectionCloseDefenseProfile()
        {
            return comp != null
                && comp.Role == CompanionRole.Harvester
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
            int testedCandidates = 0;
            int alreadyHarvested = 0;
            int coolingDown = 0;
            int tooHard = 0;
            int withoutDrops = 0;
            int outsideMode = 0;
            int failedAccess = 0;

            foreach (Entity candidate in nearby)
            {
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
                testedCandidates++;

                // r=1 mantiene el punto de interacción junto al cuerpo. El ayudante
                // comprueba hasta dos posiciones y cada una debe tener una ruta real.
                Vec3d stand = FindAccessibleStandNear(candidate.Pos.AsBlockPos, 1, true,
                    maxStandPathChecks, null, p => CanSkinFromStand(p, candidate), 0.3,
                    out List<PathStep> route, rejectEmptyPathOutsideArrival: true);
                if (stand == null || route == null || !CanSkinFromStand(stand, candidate))
                {
                    failedAccess++;
                    RegisterCorpseAccessFailure(candidate, true);
                    continue;
                }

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
            if (FreeStorageSlots() < 2)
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
        /// Follow mantiene sus límites originales. Guardia puede iniciar una excursión
        /// desde dentro de su puesto hacia cualquier cadáver a 20 bloques; mientras la
        /// excursión esté activa, el mismo cadáver conserva el permiso aunque el NPC salga.
        /// </summary>
        bool CanSkinInCurrentMode(Entity corpse)
        {
            if (corpse == null) return false;

            if (comp.Order == CompanionOrder.Follow)
            {
                Entity owner = (sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer)?.Entity;
                if (owner == null) return false;

                // En Escolta solo aprovecha cadáveres realmente cercanos. Si el dueño
                // empieza a alejarse, la tarea se cancela y DoFollow recupera prioridad.
                return entity.Pos.XYZ.DistanceTo(owner.Pos.XYZ) <= 10.0
                    && entity.Pos.XYZ.DistanceTo(corpse.Pos.XYZ) <= 5.0
                    && owner.Pos.XYZ.DistanceTo(corpse.Pos.XYZ) <= 12.0;
            }

            if (IsGuardWorkProfile())
            {
                bool alreadyOnExcursion = guardSkinExcursion && job == Job.Skin && skinTarget == corpse;
                return (alreadyOnExcursion || InsideGuardRadius(entity.Pos.XYZ, PatrolCenter()))
                    && entity.Pos.XYZ.DistanceTo(corpse.Pos.XYZ) <= 20.0;
            }

            return comp.Order == CompanionOrder.Work;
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
            if (!TaskCoordinatorRequireOwner(AutonomyIntent.CorpseSalvage, "TrySkin")) return false;
            if (job != Job.None && job != Job.Skin) return false;
            ItemSlot knife = FindToolSlot(EnumTool.Knife);
            if (knife == null)
            {
                if (job == Job.Skin) { ResetJob(); SetHeld(null); }
                return false;
            }

            if (FreeStorageSlots() < 2)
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
                if (IsGuardWorkProfile() && skinStand != null)
                {
                    double standDx = skinStand.X - entity.Pos.X;
                    double standDz = skinStand.Z - entity.Pos.Z;
                    Log("punto de desollado validado: cadáver=" + corpse.Code
                        + "; posición=" + skinStand
                        + "; distanciaInicial=" + Math.Sqrt(standDx * standDx + standDz * standDz).ToString("0.00"));
                }
                guardSkinExcursion = IsGuardWorkProfile()
                    && (!InsideGuardRadius(corpse.Pos.XYZ, PatrolCenter())
                        || (skinStand != null && !InsideGuardRadius(skinStand, PatrolCenter())));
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

            // Si cambia la orden o el jugador se aleja, cancela el desollado y retoma el rol.
            if (!IsLootableCorpse(skinTarget) || !CanSkinInCurrentMode(skinTarget))
            {
                ResetJob(); SetHeld(null); return false;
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
        void TraceCombatTargetAcquired(Entity foe, Vec3d approachStand, bool damageResponseRange = false)
        {
            if (foe == null) return;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            string code = foe.Code?.Path ?? foe.GetType().Name;
            bool changed = combatDiagnosticTargetEntityId != foe.EntityId;
            if (changed)
            {
                Entity previousFocus = combatDiagnosticTargetEntityId != 0L
                    ? sapi?.World?.GetEntityById(combatDiagnosticTargetEntityId)
                    : (deferredCombatTargetEntityId != 0L
                        ? sapi?.World?.GetEntityById(deferredCombatTargetEntityId) : null);
                double attackerInterruptDistance = damageResponseRange || damageResponseCombatActive
                    ? CombatDamageResponseRadius : CombatRecentAttackerInterruptDistance;
                bool isImmediateAttacker = comp?.IsRecentCombatAttacker(foe) == true
                    && (combatDiagnosticTargetStartedMs <= 0L
                        || (comp?.GetRecentCombatAttackerLastHitMs(foe) ?? 0L)
                            >= combatDiagnosticTargetStartedMs)
                    && entity?.Pos != null
                    && entity.Pos.XYZ.SquareDistanceTo(foe.Pos.X, foe.Pos.Y, foe.Pos.Z)
                        <= attackerInterruptDistance * attackerInterruptDistance;
                if (isImmediateAttacker)
                {
                    if (previousFocus != null && previousFocus.Alive
                        && previousFocus.EntityId != foe.EntityId)
                    {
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
                ClearCombatTargetPathFailure();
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

        void TraceCombatTargetLost(string reason)
        {
            if (combatDiagnosticTargetEntityId == 0) return;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (IsGuardWorkProfile() && !string.IsNullOrEmpty(reason)
                && reason.IndexOf("A* agotó las posiciones de ataque", StringComparison.Ordinal) >= 0)
            {
                Entity temporarilyUnreachable = sapi?.World?.GetEntityById(combatDiagnosticTargetEntityId);
                if (temporarilyUnreachable != null && temporarilyUnreachable.Alive
                    && IsHostile(temporarilyUnreachable))
                    DeferCombatTarget(temporarilyUnreachable, now);
            }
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
            ClearCombatTargetPathFailure();
            combatDiagnosticTargetCode = null;
            combatDiagnosticTargetLastPosition = null;
            combatDiagnosticTargetLastApproach = null;
            combatDiagnosticTargetLastDistance = 0d;
        }

        bool HasGuardHostilePresenceInZone()
        {
            if (!IsGuardWorkProfile() || sapi?.World == null || entity?.Pos == null) return false;

            BlockPos guardCenter = GetCombatPathGuardCenter(temporalStormSafetyActive,
                damageResponseCombatActive, false);
            float radius = IsGuardSkinExcursionActive() ? 9f : comp.GuardianRadius;
            Entity[] nearby = sapi.World.GetEntitiesAround(entity.Pos.XYZ, radius, radius, e => IsHostile(e));
            if (nearby == null || nearby.Length == 0) return false;

            double maxDistanceSq = radius * radius;
            foreach (Entity candidate in nearby)
            {
                if (!IsHostile(candidate)) continue;
                if (IsDistantBowMeleeFallbackDeferred(candidate, guardCenter)
                    && comp?.HasPendingRecentCombatAttackerPathProbe(candidate) != true)
                {
                    LogCd("guard-zone-bow-fallback-deferred-" + candidate.EntityId, 15f,
                        "no cuento temporalmente a " + candidate.Code + " (id=" + candidate.EntityId
                        + ") como amenaza local: no hay punto de tiro accesible y está fuera del alcance melee");
                    continue;
                }
                double dx = entity.Pos.X - candidate.Pos.X;
                double dy = entity.Pos.Y - candidate.Pos.Y;
                double dz = entity.Pos.Z - candidate.Pos.Z;
                if (dx * dx + dy * dy + dz * dz > maxDistanceSq) continue;
                if (guardCenter != null && !InsideGuardRadius(candidate.Pos.XYZ, guardCenter)) continue;

                // Un atacante reciente solo vuelve a probar una ruta si todavía no hay
                // un resultado negativo vigente o si un impacto nuevo habilitó la única
                // revalidación inmediata. El coordinador puede conservar Combat por separado
                // mientras la memoria de daño siga activa, sin recalcular A* cada tick.
                bool knownUnreachable = IsKnownUnreachableCombatTarget(candidate);
                bool newDamageProbe = comp?.HasPendingRecentCombatAttackerPathProbe(candidate) == true;
                bool recentAttackerStillNeedsValidation = comp?.IsRecentCombatAttacker(candidate) == true
                    && (!knownUnreachable || newDamageProbe);
                // La represalia sigue elevando la prioridad ante un impacto nuevo.
                // Su ventana de memoria no debe invalidar una ruta negativa cada tick.
                bool retaliatoryThreat = comp?.IsRetaliatoryHostile(candidate) == true
                    && (!knownUnreachable || newDamageProbe);
                if (knownUnreachable && !retaliatoryThreat && !recentAttackerStillNeedsValidation)
                {
                    // La caché solo significa "no puedo llegar ahora", no elimina su
                    // hostilidad. Una amenaza que acaba de provocar represalia mantiene
                    // prioridad defensiva para que el selector vuelva a validar su acceso.
                    LogCd("guard-zone-unreachable-" + candidate.EntityId, 15f,
                        "ignoro presencia de " + candidate.Code + " (id=" + candidate.EntityId
                        + ") porque su ruta está temporalmente marcada como inaccesible; la patrulla puede continuar");
                    continue;
                }
                if (IsFlyingCombatTarget(candidate)
                    && !HasCombatBowAndAmmo()
                    && !IsMeleeReachableCombatTarget(candidate, Math.Sqrt(dx * dx + dy * dy + dz * dz))
                    && !IsFlyingMeleeApproachable(candidate, Math.Sqrt(dx * dx + dy * dy + dz * dz)))
                {
                    CacheTemporarilyUnengageableCombatTarget(candidate, 7000L, guardCenter);
                    LogCd("guard-zone-flying-no-bow-" + candidate.EntityId, 20f,
                        "ignoro temporalmente " + candidate.Code + " porque vuela fuera del alcance melee y no tengo arco con flechas; la patrulla puede continuar");
                    continue;
                }
                return true;
            }
            return false;
        }

        Entity FindImmediateSleepingCombatTarget(Vec3d center, float horRange, float vertRange,
            float maxDistance3D, BlockPos guardCenter)
        {
            if (center == null || sapi?.World == null) return null;
            Entity[] nearby = sapi.World.GetEntitiesAround(center, horRange, vertRange, e => IsHostile(e));
            if (nearby == null || nearby.Length == 0) return null;

            Array.Sort(nearby, (a, b) =>
            {
                double da = center.SquareDistanceTo(a.Pos.X, a.Pos.Y, a.Pos.Z);
                double db = center.SquareDistanceTo(b.Pos.X, b.Pos.Y, b.Pos.Z);
                return da.CompareTo(db);
            });

            bool bowReady = FindBowSlot()?.Itemstack != null && FindArrowSlot()?.Itemstack != null;
            double maxDistanceSq = maxDistance3D > 0 ? maxDistance3D * maxDistance3D : double.MaxValue;
            CompanionsModSystem coordination = comp?.IsHired == true
                ? sapi.ModLoader.GetModSystem<CompanionsModSystem>() : null;
            foreach (Entity candidate in nearby)
            {
                if (!IsHostile(candidate)) continue;
                // El despertar especial no debe saltarse el reparto de objetivos que
                // aplica FindNearestCombatTarget cuando el NPC ya está despierto.
                if (coordination != null && coordination.IsCombatTargetAssignedToAlly(
                    comp.OwnerUid, entity.EntityId, candidate)) continue;
                if (guardCenter != null && !InsideGuardRadius(candidate.Pos.XYZ, guardCenter)) continue;

                double dx = entity.Pos.X - candidate.Pos.X;
                double dy = entity.Pos.Y - candidate.Pos.Y;
                double dz = entity.Pos.Z - candidate.Pos.Z;
                double distanceSq = dx * dx + dy * dy + dz * dz;
                if (distanceSq > maxDistanceSq) continue;

                // Mientras duerme no ejecuta A*: solo despierta ante una amenaza que
                // puede resolver desde la posición actual. Un volador fuera del alcance
                // melee requiere arco, munición, rango y línea de tiro inmediata.
                bool flyingTarget = IsFlyingCombatTarget(candidate);
                bool meleeReachable = IsMeleeReachableCombatTarget(candidate, Math.Sqrt(distanceSq));
                if (flyingTarget && !meleeReachable)
                {
                    double flyingShotDistance = BowShotDistance(entity.Pos.XYZ, candidate);
                    if (bowReady && flyingShotDistance > 1.5
                        && HasClearShotFrom(entity.Pos.XYZ, candidate)) return candidate;
                    continue;
                }

                if (distanceSq <= 2.4 * 2.4 && HasClearShotFrom(entity.Pos.XYZ, candidate))
                    return candidate;

                if (bowReady)
                {
                    double shotDistance = BowShotDistance(entity.Pos.XYZ, candidate);
                    if (shotDistance > 7.0
                        && HasClearShotFrom(entity.Pos.XYZ, candidate))
                        return candidate;
                }
            }
            return null;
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
            combatTargetValidationPending = false;
            // El llamador decide si "Seguirme" es solo seguimiento (Guardia), si
            // debe proteger en Escolta o si la tormenta exige defensa cercana universal.
            bool recollectionDefense = comp.Role == CompanionRole.Harvester
                && comp.Order == CompanionOrder.Work && comp.RecollectionCloseDefense;
            bool closeDefense = recollectionDefense || stormDefense;
            if (recollectionDefense && (fleeing || damageResponseFleeActive) && recollectionDefenseFleeRequested
                && recollectionDefenseRetreatUnavailableUntilMs <= (sapi?.World?.ElapsedMilliseconds ?? 0L)
                && (recollectionDefenseFleeHoldTimer > 0f
                    || CountHostilesWithin(entity.Pos.XYZ, 6.0) > 1))
            {
                // Mientras la retirada siga vigente no re-seleccionar un enemigo cada
                // tick. Esto evita alternar Combat/Flee cuando dos mobs se cruzan
                // dentro de la burbuja de defensa y permite que la ruta de retirada avance.
                return false;
            }
            bool escort = !stormDefense && IsEscortCombatProfile();
            BlockPos combatPathGuardCenter = GetCombatPathGuardCenter(stormDefense,
                damageResponse || damageResponseCombatActive, escort);
            Entity ownerEnt = (escort || stormDefense)
                ? (sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer)?.Entity
                : null;
            bool stormOwnerJoined = stormDefense && ownerEnt != null
                && ownerEnt.Pos.Dimension == entity.Pos.Dimension
                && entity.Pos.XYZ.DistanceTo(ownerEnt.Pos.XYZ) <= 3.5d;
            Entity foe = null;
            Vec3d approachStand = null;
            List<PathStep> approachPath = null;

            if (damageResponse || damageResponseCombatActive)
            {
                // Daño confirmado: defender el área inmediata del compañero, incluso
                // cuando está en Seguir o fuera de la zona normal del puesto.
                foe = FindNearestCombatTarget(entity.Pos.XYZ, (float)CombatDamageResponseRadius,
                    (float)CombatDamageResponseRadius, (float)CombatDamageResponseRadius, null,
                    out approachStand, out approachPath, damageResponseRange: true);
            }
            else if (sleeping && !escort && !stormDefense)
            {
                // No validar rutas ni ejecutar A* durante el sueño. Solo una amenaza
                // inmediatamente atacable (melee/tiro con línea limpia) puede despertarlo.
                if (recollectionDefense)
                {
                    foe = FindImmediateSleepingCombatTarget(entity.Pos.XYZ, 6f, 5f, 6f, null);
                }
                else if (IsGuardSkinExcursionActive())
                {
                    foe = FindImmediateSleepingCombatTarget(entity.Pos.XYZ, 9f, 6f, 9f, null);
                }
                else
                {
                    BlockPos patrolCenter = PatrolCenter();
                    float guardRadius = comp.GuardianRadius;
                    foe = FindImmediateSleepingCombatTarget(entity.Pos.XYZ, guardRadius, guardRadius, guardRadius, patrolCenter);
                }
            }
            else if (stormDefense)
            {
                // Durante la tormenta primero debe reunirse físicamente con el dueño.
                // No seleccionamos enemigos alrededor del dueño mientras el acompañante
                // sigue lejos: perseguir uno de ellos desviaba su regreso al refugio.
                // Al llegar, la burbuja local pasa a cubrir el entorno inmediato de ambos.
                if (stormOwnerJoined)
                {
                    // Una vez junto al dueño, cubre solo un perímetro corto alrededor
                    // de ambos; no persigue enemigos que lo saquen del refugio.
                    foe = FindNearestCombatTarget(ownerEnt.Pos.XYZ, 5f, 5f, 5f, null,
                        out approachStand, out approachPath);
                }
                if (foe == null)
                {
                    // Mientras todavía regresa, solo un enemigo de contacto inmediato
                    // puede interrumpir el trayecto. No se distrae con hostiles a 6–8 bloques.
                    float returnThreatRadius = stormOwnerJoined ? 5f : 2.5f;
                    float returnThreatVertical = stormOwnerJoined ? 5f : 3f;
                    foe = FindNearestCombatTarget(entity.Pos.XYZ, returnThreatRadius,
                        returnThreatVertical, returnThreatRadius, null,
                        out approachStand, out approachPath);
                }
            }
            else if (escort)
            {
                // Escolta cubre primero al dueño cuando está dentro del radio de vínculo,
                // pero nunca pierde su defensa local si el dueño se aleja más de 30 bloques.
                if (ownerEnt != null && ownerEnt.Pos.Dimension == entity.Pos.Dimension
                    && entity.Pos.XYZ.DistanceTo(ownerEnt.Pos.XYZ) <= 30d)
                    foe = FindNearestCombatTarget(ownerEnt.Pos.XYZ, 14f, 6f, 0, null, out approachStand, out approachPath);

                // Siempre comprobar amenazas alrededor del propio Escolta. Esta búsqueda
                // también permite apoyar al compañero atacado si el reparto de objetivos
                // confirma que el enemigo le ha causado daño real.
                if (foe == null)
                    foe = FindNearestCombatTarget(entity.Pos.XYZ, 9f, 6f, 0, null, out approachStand, out approachPath);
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
                    out approachStand, out approachPath);
            }
            else
            {
                // Guardia normal: búsqueda 3D dentro del radio esférico del puesto.
                BlockPos patrolCenter = PatrolCenter();
                float guardRadius = comp.GuardianRadius;
                foe = FindNearestCombatTarget(entity.Pos.XYZ, guardRadius, guardRadius, guardRadius, patrolCenter, out approachStand, out approachPath);
            }

            guardCombatThreatPresent = !stormDefense && IsGuardWorkProfile()
                && (foe != null || HasGuardHostilePresenceInZone());
            if (foe != null || !guardCombatThreatPresent)
            {
                guardCombatZoneNoPathGraceActive = false;
                guardCombatZoneNoPathSinceMs = 0L;
                guardCombatZoneRetryAtMs = 0L;
            }
            // La percepción de Escolta se actualiza también cuando el selector no encuentra
            // una ruta A*: un hostil vivo e inaccesible sigue bloqueando el desollado.
            if (escort) UpdateEscortThreatCache(ownerEnt);

            if (foe == null)
            {
                Entity unresolvedDamageThreat = (damageResponse || damageResponseCombatActive)
                    ? FindNearestRecentDamageThreatForDefense() : null;
                if (unresolvedDamageThreat == null && (damageResponse || damageResponseCombatActive))
                    unresolvedDamageThreat = FindNearestHostileForDamageDefense();
                if (unresolvedDamageThreat != null)
                {
                    if (comp?.IsHired == true
                        && TaskCoordinatorTryClaim(AutonomyIntent.Combat,
                            "daño hostil confirmado; mantengo defensa aunque el objetivo no tenga ruta inmediata"))
                    {
                        damageResponseCombatActive = true;
                        damageResponseFleeActive = false;
                        BeginDamageResponseLearning(unresolvedDamageThreat);
                        if (!fighting)
                        {
                            fighting = true;
                            if (sleeping) WakeUp();
                            MaintainOffhandItem();
                        }
                        combatSleepHoldTimer = Math.Max(combatSleepHoldTimer, CombatSleepGraceSeconds);
                        CancelBowDraw();
                        SetHeld(null);
                        bool continueGuardRetreat = comp?.Role == CompanionRole.Guardian
                            && guardThreatRetreating;
                        if (!continueGuardRetreat) StopNav();
                        else if (!navigating) RunAwayFrom(unresolvedDamageThreat);
                        RecordAutonomyIntent(AutonomyIntent.Combat);
                        LogCd("combat-damage-threat-hold", 4f,
                            "mantengo prioridad defensiva por hostil en el alcance de respuesta; no reanudo trabajos mientras siga vivo en la zona");
                        return true;
                    }
                }

                if (fighting && combatTargetValidationPending)
                {
                    combatSleepHoldTimer = Math.Max(combatSleepHoldTimer, CombatSleepGraceSeconds);
                    // Hay otra amenaza cercana esperando su turno de validación A*.
                    // Mantener la prioridad de combate durante ese breve intervalo evita
                    // reactivar un trabajo entre dos búsquedas y producir parpadeos de estado.
                    CancelBowDraw();
                    StopNav();
                    return true;
                }
                if (escort && cachedEscortHostilePresence)
                {
                    // Igual que el Guardia, el Escolta dormido no despierta ni ejecuta A*
                    // por un enemigo inaccesible. La compuerta de desuello sigue bloqueada
                    // por cachedEscortHostilePresence mientras permanezca vivo en la zona.
                    if (sleeping)
                    {
                        LogCd("escort-combat-sleep-no-path", 20f,
                            "sigo dormido: hay hostiles vivos en la zona de Escolta, pero ninguno es atacable desde aquí; no desollaré");
                        return false;
                    }
                    if (comp?.IsHired == true
                        && TaskCoordinatorTryClaim(AutonomyIntent.Combat,
                            "quedan hostiles vivos en las zonas de Escolta; mantengo protección antes de desollar"))
                    {
                        if (!fighting)
                        {
                            fighting = true;
                            if (job == Job.Skin && skinTarget != null)
                            {
                                SetHeld(null);
                                StopNav();
                                LogCd("escort-combat-suspend-skin", 5f,
                                    "pauso el desollado porque aún quedan hostiles vivos en la zona de Escolta; conservo cadáver y progreso");
                            }
                            else if (job != Job.None) ResetJob();
                        }
                        CancelBowDraw();
                        SetHeld(null);
                        StopNav();
                        RecordAutonomyIntent(AutonomyIntent.Combat);
                        LogCd("escort-combat-zone-hold", 8f,
                            "mantengo prioridad de Escolta: quedan hostiles vivos dentro del radio del dueño o del acompañante, aunque no haya una ruta de ataque confirmada");
                        return true;
                    }
                }

                if (guardCombatThreatPresent)
                {
                    // La presencia de un hostil dentro del puesto no demuestra que exista
                    // una ruta de ataque. Se concede una ventana breve para que el selector
                    // vuelva a validar (por ejemplo, después de caer a otro nivel); si A*
                    // sigue sin ofrecer objetivo alcanzable, se libera Combat temporalmente.
                    // Así no se reclama la tarea ni se ejecuta StopNav en cada tick para siempre.
                    long zoneNow = sapi?.World?.ElapsedMilliseconds ?? 0L;
                    if (zoneNow >= guardCombatZoneRetryAtMs)
                    {
                        if (sleeping)
                        {
                            LogCd("guard-combat-sleep-no-path", 20f,
                                "sigo durmiendo: hay hostiles en la zona, pero ninguno es atacable desde aquí; "
                                + "no ejecutaré A* ni despertaré para perseguirlos a ciegas");
                            return false;
                        }

                        bool firstNoPathTick = !guardCombatZoneNoPathGraceActive;
                        if (firstNoPathTick)
                        {
                            guardCombatZoneNoPathGraceActive = true;
                            guardCombatZoneNoPathSinceMs = zoneNow;
                        }

                        long noPathElapsed = zoneNow - guardCombatZoneNoPathSinceMs;
                        if (noPathElapsed >= 0L && noPathElapsed < 2500L
                            && comp?.IsHired == true
                            && TaskCoordinatorTryClaim(AutonomyIntent.Combat,
                                "hostiles presentes sin ruta; revalidación temporal de combate"))
                        {
                            if (!fighting)
                            {
                                fighting = true;
                                if (job == Job.Skin && skinTarget != null)
                                {
                                    SetHeld(null);
                                    StopNav();
                                    LogCd("combat-suspend-skin", 5f,
                                        "pauso el desollado durante la revalidación de amenazas; conservaré cadáver y progreso");
                                }
                                else ResetJob();
                            }
                            CancelBowDraw();
                            SetHeld(null);
                            if (firstNoPathTick) StopNav();
                            RecordAutonomyIntent(AutonomyIntent.Combat);
                            LogCd("guard-combat-zone-no-path-grace", 1f,
                                "hostiles presentes pero sin ruta confirmada; revalido durante una ventana limitada");
                            return true;
                        }

                        // No prolongar el bloqueo por una presencia bruta que A* no puede
                        // alcanzar. El Combat actual se completa más abajo y se permite
                        // reanudar patrulla/trabajo; tras 8 s se vuelve a explorar la zona.
                        guardCombatZoneRetryAtMs = zoneNow + 8000L;
                        guardCombatZoneNoPathGraceActive = false;
                        guardCombatZoneNoPathSinceMs = 0L;
                        LogCd("guard-combat-zone-no-path-release", 2f,
                            "libero temporalmente Combat: los hostiles siguen en la zona, pero no hay ruta de ataque confirmada; volveré a comprobarlos");
                    }
                }

                // Combat Transition Fix1: si el último objetivo dejó de aparecer en el
                // escaneo local, conserva brevemente la prioridad Combat. El siguiente
                // tick vuelve a buscar amenazas sin reanudar la patrulla entre enemigos.
                // No se activa si hay una amenaza conocida en la zona (rama anterior).
                if (guardCombatZoneRetryAtMs <= (sapi?.World?.ElapsedMilliseconds ?? 0L)
                    && HoldGuardCombatTargetTransition()) return true;

                TraceCombatTargetLost("el escaneo actual no devolvió ningún hostil alcanzable");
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
                bowMeleeFallbackTargetEntityId = 0;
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

            ResetGuardCombatNoTargetGrace();
            TraceCombatTargetAcquired(foe, approachStand,
                damageResponse || damageResponseCombatActive);
            combatSleepHoldTimer = CombatSleepGraceSeconds;

            // La defensa cercana no debe apropiarse de Combat cuando el enemigo supera
            // el equipo: dejamos el turno libre para que TryFlee active la huida en el
            // mismo tick, evitando un empate de prioridad Combat/Flee.
            if (closeDefense)
            {
                float defenseRadius = stormDefense ? (stormOwnerJoined ? 5f : 2.5f) : 6f;
                Vec3d defenseCenter = entity.Pos.XYZ;
                if (stormOwnerJoined && ownerEnt.Pos.XYZ.DistanceTo(foe.Pos.XYZ) <= 5d)
                    defenseCenter = ownerEnt.Pos.XYZ;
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
                // Un arco sin arma cuerpo a cuerpo no es defensa suficiente a corta
                // distancia: si el enemigo ya está a rango de melee, activa la huida
                // en vez de exponerse peleando con los puños.
                bool hasCloseDefenseWeapon = FindWeaponSlot()?.Itemstack != null;
                double bowDistance = BowShotDistance(entity.Pos.XYZ, foe);
                // En una tormenta no se considera el arco como defensa: la prioridad
                // es permanecer junto al dueño y responder cuerpo a cuerpo a amenazas
                // cercanas. Si solo lleva arco, conserva la retirada de seguridad.
                if (!stormDefense && !hasCloseDefenseWeapon
                    && bowDistance > 7.5d)
                    hasCloseDefenseWeapon = FindBowSlot()?.Itemstack != null && FindArrowSlot()?.Itemstack != null;
                int maximumCloseHostiles = stormDefense ? 2 : 1;
                EntityBehaviorHealth closeHealth = entity.GetBehavior<EntityBehaviorHealth>();
                float closeHealthFraction = closeHealth != null && closeHealth.MaxHealth > 0
                    ? closeHealth.Health / closeHealth.MaxHealth : 1f;
                bool lowHealthRetreat = recollectionDefense && closeHostileCount > 0
                    && closeHealthFraction <= 0.55f;
                long nowMs = sapi.World.ElapsedMilliseconds;
                bool recollectionRetreatUnavailable = recollectionDefense
                    && recollectionDefenseRetreatUnavailableUntilMs > nowMs;
                string recollectionGroupReason = null;
                bool recollectionGroupRetreat = recollectionDefense
                    && ShouldRetreatFromHostileGroup(foe, closeHostileCount, out recollectionGroupReason);
                bool tooManyStormHostiles = stormDefense && closeHostileCount > maximumCloseHostiles;
                if ((!hasCloseDefenseWeapon || tooManyStormHostiles || recollectionGroupRetreat || lowHealthRetreat)
                    && !recollectionRetreatUnavailable)
                {
                    string fleeReason = lowHealthRetreat
                        ? "mi salud bajó al " + (closeHealthFraction * 100f).ToString("0") + "% con un hostil cerca"
                        : !hasCloseDefenseWeapon
                            ? "no tengo arma para defenderme"
                            : recollectionGroupRetreat
                                ? recollectionGroupReason
                                : "hay " + closeHostileCount + " hostiles cerca";
                    if (stormDefense) YieldStormDefenseToFlee(foe, fleeReason);
                    else YieldRecollectionCombatToFlee(fleeReason);
                    return false;
                }
                if (recollectionRetreatUnavailable && recollectionGroupRetreat)
                    LogCd("recollection-no-retreat-fallback", 3f,
                        "no encontré una salida local navegable; mantengo la defensa para no quedarme inmóvil recibiendo golpes");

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
                if (cachedGuardThreatOutmatches && !hasReadyCloseSupport && !recollectionRetreatUnavailable)
                {
                    if (stormDefense)
                        YieldStormDefenseToFlee(foe, "la amenaza supera mi equipo: "
                            + (cachedGuardThreatReason ?? "amenaza superior"));
                    else YieldRecollectionCombatToFlee("la amenaza supera mi equipo: "
                        + (cachedGuardThreatReason ?? "amenaza superior"));
                    return false;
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
                if (!TaskCoordinatorTryClaim(AutonomyIntent.Combat, damageResponse
                    ? "daño hostil confirmado; interrumpir el trabajo y defenderse"
                    : "hostil alcanzable; iniciar defensa")) return false;
                RecordAutonomyIntent(AutonomyIntent.Combat);
            }
            if (damageResponse || damageResponseCombatActive)
            {
                damageResponseCombatActive = true;
                damageResponseFleeActive = false;
                BeginDamageResponseLearning(preferredThreat ?? foe);
            }
            CancelSleepForCombat();

            // El Guardia conserva la retirada táctica ante una amenaza superior.
            // El Escolta nunca abandona al dueño ni huye por esta evaluación: escanea
            // todos los hostiles de sus dos zonas protectoras y solo pide apoyo si
            // alguno supera su equipo o si hay más de dos oponentes.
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

                // El Guardia también aplica supervivencia por salud y superioridad
                // numérica. No sustituye la retirada médica (45%/80%): es una
                // retirada táctica ante una amenaza presente, mientras aún puede
                // moverse y conservar la orden de patrulla.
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
                        && guardHealthFraction <= 0.55f && foe.Pos.XYZ.DistanceTo(entity.Pos.XYZ) <= 8d)
                    {
                        enemyOutmatchesEquipment = true;
                        retreatReason = "salud baja (" + (guardHealthFraction * 100f).ToString("0")
                            + "%) con un hostil en la zona";
                    }

                    if (!enemyOutmatchesEquipment && !teamCanHoldTwoAgainstSmallGroup
                        && ShouldRetreatFromHostileGroup(foe, hostilesForTeamDecision, out string groupReason))
                    {
                        enemyOutmatchesEquipment = true;
                        retreatReason = groupReason;
                    }
                }
            }

            if (!escort && !closeDefense && enemyOutmatchesEquipment)
            {
                BeginGuardThreatRetreat(foe, retreatReason);
                return true;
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

            if (!fighting)
            {
                // Una nueva sesión de combate, incluso contra el mismo EntityId,
                // debe elegir su estilo sin heredar la táctica de la sesión anterior.
                ResetCombatStyleCommitment();
                if (!closeDefense && !guardExploreActive)
                {
                    CompleteGuardInterest(false);
                    guardWaypoint = null;
                }
                fighting = true;
                if (job == Job.Skin && skinTarget != null)
                {
                    // El coordinador ya suspendió CorpseSalvage al conceder Combate.
                    // Detenemos la ruta y soltamos el cuchillo, pero conservamos el
                    // cadáver, el tiempo acumulado y la duración para retomarlos cuando
                    // no queden hostiles. ResetJob() aquí borraría el objetivo suspendido.
                    SetHeld(null);
                    StopNav();
                    LogCd("combat-suspend-skin", 5f,
                        "pauso el desollado por una amenaza; conservaré el cadáver y el progreso para retomarlos al despejar el combate");
                }
                else if (stormDefense || damageResponseCombatActive)
                {
                    // Tormenta y respuesta a daño suspenden el movimiento, no el trabajo.
                    // No borrar árbol, cosecha, cadáver ni cachés: el coordinador reanudará
                    // el módulo exacto cuando la amenaza desaparezca.
                    if (stormDefense && depPhase != DepPhase.Approach) AbortDeposit();
                    SetHeld(null);
                    StopNav();
                    if (damageResponseCombatActive)
                        Log("suspendo temporalmente el módulo de trabajo por daño hostil; conservaré su objetivo y progreso");
                }
                else
                {
                    ResetJob();
                }
                if (sleeping) WakeUp();
                MaintainOffhandItem(); // equipar el escudo contextual al comenzar la defensa
                Log("hostil detectado; combato");
            }

            double dist = entity.Pos.XYZ.DistanceTo(foe.Pos.XYZ);
            double bowShotDistance = BowShotDistance(entity.Pos.XYZ, foe);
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
            float meleeSwitchDistance = flyingTarget ? 1.8f : 2.8f;
            CombatEnvironmentContext combatEnvironment = GetCombatEnvironmentContext(entity.Pos.XYZ);
            CombatEnvironmentContext targetEnvironment = GetCombatEnvironmentContext(
                foe.Pos.XYZ, false, true);
            float preferredBowStandOff = ResolveCombatBowStandOff(combatEnvironment, targetEnvironment);
            // El alcance de tiro no tiene corte artificial: lo determina la solución
            // balística del proyectil con su propia gravedad y arrastre vanilla.
            bool forceMeleeForTarget = bowMeleeFallbackTargetEntityId == foe.EntityId;
            if (flyingTarget && !flyingTargetMeleeReachable) forceMeleeForTarget = false;
            if (bowMeleeFallbackTargetEntityId != 0 && bowMeleeFallbackTargetEntityId != foe.EntityId)
            {
                // Un objetivo nuevo recibe una decisión táctica independiente.
                bowMeleeFallbackTargetEntityId = 0;
            }
            if (bowMeleeFallbackTargetEntityId == foe.EntityId
                && bowShotDistance >= preferredBowStandOff
                && HasClearShotFrom(entity.Pos.XYZ, foe)
                && !IsBowMeleeFallbackHoldActive(foe, combatPathGuardCenter))
            {
                // Solo se reconsidera el arco cuando la posición actual es realmente
                // utilizable. Una línea limpia no basta si el tiro sigue fuera del
                // rango táctico o si la física del proyectil ya falló para este objetivo.
                forceMeleeForTarget = false;
                bowMeleeFallbackTargetEntityId = 0;
            }

            // La protección temporal es exclusivamente cuerpo a cuerpo: no equipa,
            // tensa ni busca posiciones de arco. Fuera de tormentas se mantiene el
            // comportamiento táctico normal de Guardia/Escolta.
            ItemSlot bowSlot = stormDefense ? null : FindBowSlot();
            ItemSlot arrowSlot = stormDefense ? null : FindArrowSlot();
            if (!stormDefense && bowSlot == null)
            {
                CancelBowDraw();
                if (!entity.Attributes.GetBool("companion:archery-bow-broken", false))
                    SayArcheryOncePerGameDay("no-bow", "msg-no-bow");
            }
            if (!stormDefense && arrowSlot == null) SayArcheryOncePerGameDay("no-arrows", "msg-no-arrows");

            bool rangedEquipmentReady = bowSlot?.Itemstack != null && arrowSlot?.Itemstack != null;
            // Medir la línea actual solo cuando el arco es una opción real (o contra un
            // volador fuera del alcance melee). La comprobación se reutiliza más abajo.
            bool currentBowLineOfSight = rangedEquipmentReady && !stormDefense
                && (bowShotDistance > meleeSwitchDistance
                    || (flyingTarget && !flyingTargetMeleeReachable))
                && HasClearShotFrom(entity.Pos.XYZ, foe);
            LogCd("combat-engagement-environment-" + foe.EntityId, 8f,
                "campo de batalla=" + (combatEnvironment.Valid ? combatEnvironment.Kind.ToString() : "Unknown")
                + "→" + (targetEnvironment.Valid ? targetEnvironment.Kind.ToString() : "Unknown")
                + "; espacio compañero=" + combatEnvironment.ManeuverSpace.ToString("0.00")
                + "; espacio objetivo=" + targetEnvironment.ManeuverSpace.ToString("0.00")
                + "; techo objetivo=" + targetEnvironment.OverheadCover.ToString("0.00")
                + "; paredes objetivo=" + targetEnvironment.WallEnclosure.ToString("0.00")
                + "; equipo arco/flechas=" + (rangedEquipmentReady ? "listo" : "no disponible")
                + "; línea de tiro=" + (currentBowLineOfSight ? "despejada" : "no disponible")
                + "; separación arco=" + preferredBowStandOff.ToString("0.0"));
            if (!stormDefense && flyingTarget && !flyingTargetMeleeReachable
                && !flyingTargetMeleeApproachable && !rangedEquipmentReady)
            {
                CancelBowDraw();
                SetHeld(null);
                StopNav();
                CacheTemporarilyUnengageableCombatTarget(foe, 7000L, combatPathGuardCenter);
                LogCd("combat-flying-no-ranged-kit-" + foe.EntityId, 20f,
                    "no intento golpear a " + foe.Code + " en el aire: está fuera del alcance melee y no dispongo de arco y flechas");
                return true;
            }

            bool shouldUseBow = !stormDefense && rangedEquipmentReady && !forceMeleeForTarget
                && ((flyingTarget && !flyingTargetMeleeReachable)
                    || (!flyingTarget && bowShotDistance > meleeSwitchDistance));

            // La red sigue evaluando ambos estilos y recibe sus predicciones como antes,
            // pero su preferencia se entrega al compromiso por objetivo: no puede
            // desmontar una ruta de arco ni cancelar el tensado por una oscilación de un tick.
            bool neuralStyleDecisionAvailable = false;
            bool neuralPrefersBow = shouldUseBow;
            float neuralStyleConfidence = 0f;
            float neuralStyleRiskAdvantage = 0f;
            if (!stormDefense && rangedEquipmentReady && !forceMeleeForTarget && !flyingTarget
                && bowShotDistance > 2.8d)
            {
                bool bowLos = currentBowLineOfSight;
                bool meleeLos = HasMeleeLineOfSightFrom(entity.Pos.XYZ, foe);
                float[] bowFeatures = BuildCombatLearningFeatures(foe,
                    DecisionLearningAction.Bow, bowShotDistance, bowLos);
                float[] meleeFeatures = BuildCombatLearningFeatures(foe,
                    DecisionLearningAction.Melee, dist, meleeLos);
                if (TryPredictDecisionRisk(bowFeatures, out float bowRisk, out float bowConfidence)
                    && TryPredictDecisionRisk(meleeFeatures, out float meleeRisk, out float meleeConfidence)
                    && Math.Min(bowConfidence, meleeConfidence) >= 0.18f)
                {
                    GetDecisionLearning()?.NotePrediction(bowFeatures, 0d);
                    GetDecisionLearning()?.NotePrediction(meleeFeatures, 0d);
                    neuralStyleConfidence = Math.Min(bowConfidence, meleeConfidence);
                    if (bowRisk + 0.07f < meleeRisk)
                    {
                        neuralStyleDecisionAvailable = true;
                        neuralPrefersBow = true;
                        neuralStyleRiskAdvantage = meleeRisk - bowRisk;
                    }
                    else if (meleeRisk + 0.07f < bowRisk)
                    {
                        neuralStyleDecisionAvailable = true;
                        neuralPrefersBow = false;
                        neuralStyleRiskAdvantage = bowRisk - meleeRisk;
                    }
                }
            }

            shouldUseBow = ResolveCombatStyleCommitment(foe, shouldUseBow,
                rangedEquipmentReady, forceMeleeForTarget, stormDefense, flyingTarget,
                flyingTargetMeleeReachable, bowShotDistance, preferredBowStandOff,
                neuralStyleDecisionAvailable, neuralPrefersBow, neuralStyleConfidence,
                neuralStyleRiskAdvantage);

            if (shouldUseBow)
            {
                // Si A* está ejecutando una transición de salto/subida hacia el
                // punto de tiro, no interpretar una línea de visión fugaz como
                // permiso para disparar. BeginBowDraw + StopNav interrumpían el
                // impulso o el siguiente desnivel, provocando el ciclo salto/arco.
                // Se conserva la ruta y el arco equipado; TryFight revaluará el tiro
                // cuando DoWalkStep/DoLeapStep confirme la llegada a la plataforma.
                if (IsCombatNavigationJumpTransitionPending())
                {
                    CancelBowDraw();
                    SetHeld(bowSlot.Itemstack);
                    LogCd("combat-bow-wait-navigation-jump-" + foe.EntityId, 2.5f,
                        "pospongo el tensado del arco: A* todavía está ejecutando una transición de salto o subida hacia la posición de tiro; "
                        + "mantengo la ruta hasta confirmar el waypoint y aterrizar en superficie segura");
                    return true;
                }

                LogCd("combat-style-reserved-" + foe.EntityId, 8f,
                    "estilo reservado: arco; entorno=" + combatEnvironment.Kind
                    + "; distancia=" + bowShotDistance.ToString("0.0")
                    + "; distanciaPreferida=" + preferredBowStandOff.ToString("0.0"));
                SetCombatLearningPending(foe, DecisionLearningAction.Bow,
                    bowShotDistance, currentBowLineOfSight);
                // Conservar el rango táctico del arco incluso entre distintos niveles.
                // Si la línea está bloqueada, buscar una posición de tiro accesible antes
                // de considerar el cambio a combate cuerpo a cuerpo.
                SetHeld(bowSlot.Itemstack);

                // No disparar a ciegas contra paredes, techos, escaleras u otras entidades.
                // Si no hay línea limpia, buscar un punto de tiro accesible alrededor del
                // objetivo y navegar hasta él antes de volver a tensar.
                double minCurrentShotRange = flyingTarget ? 1.5 : meleeSwitchDistance;
                bool currentShotRangeValid = bowShotDistance > minCurrentShotRange
                    && (bowShotDistance >= preferredBowStandOff || flyingTarget);
                bool currentShotPositionValid = currentShotRangeValid
                    && currentBowLineOfSight;
                if (!currentShotPositionValid)
                {
                    CancelBowDraw();
                    if (bowFiringTargetEntityId != foe.EntityId)
                    {
                        bowFiringTargetEntityId = foe.EntityId;
                        bowFiringStand = null;
                        bowPositionScanCd = 0f;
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

                        double cachedFiringRange = BowShotDistance(bowFiringStand, foe);
                        double minCachedFiringRange = flyingTarget ? 1.5 : meleeSwitchDistance + 1.0;
                        bool cachedFiringStandStillValid = cachedFiringRange > minCachedFiringRange
                            && HasClearShotFrom(bowFiringStand, foe);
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
                            GoTo(bowFiringStand, FightSpeed, 0.15f, 0.45);
                            return true;
                        }
                    }

                    bowFiringStand = null;
                    if (bowPositionScanCd <= 0f)
                    {
                        bowPositionScanCd = 0.55f;
                        List<PathStep> firingRoute;
                        bowFiringStand = FindBowFiringPosition(foe, combatPathGuardCenter,
                            meleeSwitchDistance, out firingRoute, flyingTarget);
                        if (bowFiringStand != null && entity.Pos.XYZ.DistanceTo(bowFiringStand) > 0.15)
                        {
                            // Incluso un ajuste corto puede ser necesario para despejar
                            // una esquina y alcanzar la línea de tiro exacta.
                            GoToCombatApproach(bowFiringStand, firingRoute, 0.15f);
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
                        SetHeld(bowSlot.Itemstack);
                        StopNav();
                        bowPositionScanCd = Math.Max(bowPositionScanCd, 0.75f);
                        CacheTemporarilyUnengageableCombatTarget(foe, 6000L, combatPathGuardCenter);
                        bowMeleeFallbackTargetEntityId = 0L;
                        CacheBowMeleeFallback(foe, 6500L, combatPathGuardCenter,
                            holdWhenLineOfSight: true);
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

                    // No encontrar una posición de tiro no significa que el enemigo sea
                    // inaccesible por navegación. Para un terrestre a distancia moderada,
                    // se conserva el foco y el selector debe confirmar un stand y una ruta
                    // A* antes de iniciar melee. Nunca se persigue a ciegas ni se amplía
                    // este margen para fallos balísticos reales.
                    RecordCombatLearningOutcome(DecisionLearningOutcome.PathUnavailable, foe);
                    double fallbackBodyDistance = CombatMeleeBodyDistance(foe, dist);
                    SetHeld(bowSlot.Itemstack);
                    CancelBowDraw();
                    StopNav();
                    if (fallbackBodyDistance <= CombatBowNoStandApproachMaxDistance)
                    {
                        bowMeleeFallbackTargetEntityId = foe.EntityId;
                        bool keepMeleeAgainstLineFlicker = fallbackBodyDistance
                            <= CombatBowMeleeFallbackMaxDistance;
                        CacheBowMeleeFallback(foe, 6500L, combatPathGuardCenter,
                            holdWhenLineOfSight: keepMeleeAgainstLineFlicker);
                        LogCd("bow-melee-fallback-astar-" + foe.EntityId, 8f,
                            "no encontré un punto de tiro contra " + foe.Code
                            + "; distancia corporal=" + fallbackBodyDistance.ToString("0.0")
                            + "; solicitaré una aproximación terrestre A* limitada (máximo "
                            + CombatBowNoStandApproachMaxRouteLength.ToString("0.0")
                            + " bloques), sin persecución directa; reintentaré arco si reaparece una línea de tiro válida");
                    }
                    else
                    {
                        bowMeleeFallbackTargetEntityId = 0L;
                        CacheBowMeleeFallback(foe, 6500L, combatPathGuardCenter,
                            holdWhenLineOfSight: false);
                        if (IsCurrentCombatTarget(foe))
                            TraceCombatTargetLost("sin posición de tiro accesible y fuera del radio de aproximación terrestre A*; aplazo el objetivo");
                        LogCd("bow-melee-fallback-deferred-" + foe.EntityId, 8f,
                            "no encontré un punto de tiro contra " + foe.Code
                            + "; distancia corporal=" + fallbackBodyDistance.ToString("0.0")
                            + "; supera el límite de aproximación A* de "
                            + CombatBowNoStandApproachMaxDistance.ToString("0.0")
                            + " bloques; no iniciaré persecución melee y reintentaré después");
                    }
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
                if (bowReloadTimer > 0f)
                {
                    CancelBowDraw();
                    SetHeld(bowSlot.Itemstack);
                    return true;
                }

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
                        FireArrow(bowSlot, arrowSlot, foe, bowShotDistance, combatPathGuardCenter);
                    }
                }
                return true;
            }

            // Cerca del enemigo, o sin arco/munición: melee como antes. Esta rama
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
                "estilo frontal: melee; entorno=" + combatEnvironment.Kind
                + "; distancia corporal=" + dist.ToString("0.0"));
            bool flightCanStrikeMelee = !flyingTarget || flyingTargetMeleeReachable;
            bool currentMeleePositionUsable = flightCanStrikeMelee
                && CombatMeleeBodyDistance(foe, dist) <= 2.4
                && HasMeleeLineOfSightFrom(entity.Pos.XYZ, foe);
            bool arrivedAtSelectedApproachStand = approachStand != null
                && entity.Pos.XYZ.DistanceTo(approachStand) <= 0.90d;
            float[] meleeApproachFeatures = null;
            Vec3d learningApproachStand = null;
            if (approachStand != null
                && (!currentMeleePositionUsable || arrivedAtSelectedApproachStand))
            {
                if (combatPathCache.TryGetValue(foe.EntityId, out CombatPathCacheEntry meleeCache)
                    && meleeCache.Stand != null
                    && meleeCache.Stand.DistanceTo(approachStand) <= 0.25d)
                    meleeApproachFeatures = meleeCache.LearningFeatures;
                if (meleeApproachFeatures == null)
                {
                    double standBodyGap = CombatMeleeBodyDistanceFrom(approachStand, foe,
                        approachStand.DistanceTo(foe.Pos.XYZ));
                    meleeApproachFeatures = BuildMeleeApproachLearningFeatures(foe,
                        approachStand, standBodyGap, approachPath,
                        HasMeleeLineOfSightFrom(approachStand, foe));
                }
                learningApproachStand = approachStand;
            }
            SetCombatLearningPending(foe, DecisionLearningAction.Melee,
                dist, HasMeleeLineOfSightFrom(entity.Pos.XYZ, foe),
                meleeApproachFeatures, learningApproachStand);
            CancelBowDraw();
            bowFiringStand = null;
            bowFiringTargetEntityId = 0;
            bowPositionScanCd = 0f;
            ItemSlot wslot = EnsureInHotbar(FindWeaponSlot());
            ItemStack weapon = wslot?.Itemstack;
            if (weapon == null) Say("msg-no-weapon", 600);
            SetHeld(weapon);

            if (flightCanStrikeMelee && CombatMeleeBodyDistance(foe, dist) <= 2.4)
            {
                if (!HasMeleeLineOfSightFrom(entity.Pos.XYZ, foe))
                {
                    // Una puerta cerrada, pared u otra entidad bloquea el golpe. No
                    // aplicar daño, desgaste ni animación de impacto a través del obstáculo.
                    // Si A* ya validó un punto alternativo con línea despejada, usar esa
                    // aproximación incluso aunque la distancia directa al enemigo sea
                    // inferior a 2,4 bloques: la cercanía no significa que exista acceso.
                    CancelBowDraw();
                    bool validatedApproachStand = approachStand != null
                        && meleeApproachFeatures != null
                        && HasMeleeLineOfSightFrom(approachStand, foe);
                    if (!validatedApproachStand)
                        RecordCombatLearningOutcome(DecisionLearningOutcome.WorldBlocked, foe);
                    if (validatedApproachStand)
                    {
                        // El obstáculo bloquea la posición actual, no la candidata
                        // seleccionada. Conservar ese vector para que un fallo real de
                        // la ruta se asocie al stand validado y no se pierda aquí.
                        GoToCombatApproach(approachStand, approachPath, 0.25f);
                        LogCd("combat-melee-reposition-los-" + foe.EntityId, 5f,
                            "el golpe a " + foe.Code + " está bloqueado; avanzo al punto validado con línea despejada "
                            + approachStand);
                    }
                    else
                    {
                        // La posición validada pudo quedar obsoleta (por ejemplo, alguien
                        // cerró una puerta después del cálculo). Invalidarla permite buscar
                        // otro acceso, pero no repetir daño ni A* en cada tick: la nueva
                        // búsqueda quedará bajo el backoff temporal por EntityId.
                        CacheTemporarilyUnengageableCombatTarget(foe, 750L,
                            combatPathGuardCenter);
                        combatTargetValidationPending = true;
                        StopNav();
                        LogCd("combat-melee-blocked-los-" + foe.EntityId, 5f,
                            "el golpe a " + foe.Code + " está bloqueado por un obstáculo; buscaré otro acceso antes de atacar");
                    }
                    return true;
                }

                StopNav();
                FaceTowards(foe.Pos.X, foe.Pos.Z);
                if (actionCd <= 0)
                {
                    float dmg = 0.5f;
                    int tier = 0;
                    if (weapon?.Collectible != null)
                    {
                        float ap = CompanionCompat.AttackPower(weapon);
                        dmg = ap > 0 ? ap : 0.5f;
                        tier = CompanionCompat.WeaponDamageTier(weapon);
                    }
                    EntityBehaviorHealth targetHealth = foe.GetBehavior<EntityBehaviorHealth>();
                    float targetHealthBefore = targetHealth?.Health ?? -1f;
                    foe.ReceiveDamage(new DamageSource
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
                            ? DecisionLearningOutcome.Success : DecisionLearningOutcome.ExecutionFailure, foe);
                    }
                    else
                    {
                        // El ataque ocurrió, pero no existe una medición de salud que
                        // permita confirmar el resultado; no reutilizar la muestra luego.
                        RecordCombatLearningOutcome(DecisionLearningOutcome.Unresolved, foe);
                    }
                    if (wslot != null) WearItem(wslot, 1);

                    EnumTool? wt = CompanionCompat.ToolOf(weapon?.Collectible, wslot);
                    PlayOnce(weapon == null ? "breakhand" : wt == EnumTool.Spear ? "spearhit" : wt == EnumTool.Sword ? "swordhit" : "hit", 0.7f);
                    actionCd = 0.75f;
                    if (attackLogCd <= 0)
                    {
                        attackLogCd = 10f;
                        Log("ataco a " + foe.Code + " con " + (weapon?.Collectible?.Code?.ToString() ?? "los puños") + " (daño " + dmg.ToString("0.0") + ")");
                    }
                }
            }
            else
            {
                Vec3d target = approachStand ?? foe.Pos.XYZ;
                if (approachStand != null) GoToCombatApproach(target, approachPath);
                else GoTo(target, FightSpeed, 1.8f, 1.5);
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
            if (comp?.IsHired == true && comp.Role == CompanionRole.Harvester
                && comp.Order == CompanionOrder.Work && comp.RecollectionCloseDefense)
            {
                recollectionDefenseFleeRequested = true;
                recollectionDefenseFleeHoldTimer = Math.Max(recollectionDefenseFleeHoldTimer, 2.25f);
            }

            if (fighting)
            {
                fighting = false;
                CancelBowDraw();
                bowFiringStand = null;
                bowFiringTargetEntityId = 0;
                bowMeleeFallbackTargetEntityId = 0;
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

        bool CombatPathContextMatches(CombatPathCacheEntry cached, BlockPos guardCenter)
        {
            if (guardCenter == null) return !cached.RadiusConstrained;
            return cached.RadiusConstrained
                && cached.RadiusCenterX == guardCenter.X
                && cached.RadiusCenterY == guardCenter.Y
                && cached.RadiusCenterZ == guardCenter.Z
                && Math.Abs(cached.GuardRadius - comp.GuardianRadius) < 0.01f;
        }

        bool IsKnownUnreachableCombatTarget(Entity hostile)
        {
            if (hostile == null || !combatPathCache.TryGetValue(hostile.EntityId, out CombatPathCacheEntry cached))
                return false;
            BlockPos guardCenter = GetCombatPathGuardCenter(temporalStormSafetyActive,
                damageResponseCombatActive, IsEscortCombatProfile());
            if (!CombatPathContextMatches(cached, guardCenter)) return false;
            if (IsDistantBowMeleeFallbackDeferred(hostile, guardCenter)) return true;
            if (cached.Safe || cached.RetryAtMs <= (sapi?.World?.ElapsedMilliseconds ?? 0L)) return false;

            // Un fallo negativo pertenece al EntityId durante su enfriamiento, no a la
            // coordenada donde se produjo. Los hostiles subterráneos pueden desplazarse
            // bajo el terreno: ese movimiento no crea una ruta ni debe volver a contarlos
            // como presencia que interrumpe la patrulla. Al vencer RetryAtMs, el selector
            // vuelve a probar A* con la posición actual; una represalia sigue teniendo
            // prioridad por la excepción existente del selector/coordinador.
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
                        // La presencia bruta del hostil alrededor del dueño se conserva
                        // incluso cuando no haya un punto de tiro accesible: el Escolta no
                        // debe abandonar la protección por el aplazamiento táctico del arco.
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
                    // Igual que alrededor del dueño, la presencia local sigue contando
                    // para impedir una acción secundaria aunque el ataque esté aplazado.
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

        bool ShouldRetreatFromHostile(Entity foe, out string reason)
        {
            reason = null;
            if (foe == null || comp == null) return false;
            bool hasProfile = TryReadHostileAttackProfile(foe, out HostileAttackProfile profile);
            bool bear = (foe.Code?.Path ?? "").IndexOf("bear", StringComparison.OrdinalIgnoreCase) >= 0;

            ItemSlot weaponSlot = FindWeaponSlot();
            ItemStack weapon = weaponSlot?.Itemstack;
            float weaponPower = weapon?.Collectible == null ? 0f : CompanionCompat.AttackPower(weapon);
            int weaponTier = CompanionCompat.WeaponDamageTier(weapon);
            float averageArmorTier = comp.GetAverageArmorTier();
            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            float hp = health?.Health ?? 20f;
            float maxHp = health?.MaxHealth ?? 20f;

            if (!hasProfile)
            {
                // Respaldo deliberadamente conservador para osos si el mod de mob no
                // expone sus tasks: no asumir que un guardia sin equipo puede vencerlo.
                if (bear && (averageArmorTier < 2.5f)
                    && (weapon == null || weaponPower < 6f || weaponTier < 2))
                {
                    reason = "oso y equipo insuficiente";
                    return true;
                }
                return false;
            }

            float expectedDamage = comp.EstimateIncomingCombatDamage(
                profile.Damage, profile.DamageTier, profile.ProjectileDamage);
            bool armorBelowAttackTier = profile.DamageTier > averageArmorTier + 0.05f;
            bool severeHit = expectedDamage >= Math.Max(3f, Math.Min(hp * 0.22f, maxHp * 0.18f));
            bool weaponUnderTiered = weapon == null || weaponTier < profile.DamageTier;
            bool weaponWeak = weapon == null || weaponPower < Math.Max(4.5f, profile.Damage * 0.65f);

            if (bear && (averageArmorTier < 2.5f || severeHit) && (weaponUnderTiered || weaponWeak))
            {
                reason = "oso peligroso para el equipo actual";
                return true;
            }
            if (armorBelowAttackTier)
            {
                reason = "tier de ataque superior a la protección disponible";
                return true;
            }
            if (severeHit && (weaponUnderTiered || weaponWeak))
            {
                reason = "daño esperado elevado y arma insuficiente para responder";
                return true;
            }
            return false;
        }

        bool ShouldRetreatFromHostileGroup(Entity foe, int nearbyHostileCount, out string reason)
        {
            reason = null;
            if (foe == null || nearbyHostileCount < 2) return false;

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
            ItemStack weapon = FindWeaponSlot()?.Itemstack;
            float weaponPower = weapon?.Collectible == null ? 0f : CompanionCompat.AttackPower(weapon);
            int weaponTier = CompanionCompat.WeaponDamageTier(weapon);
            bool poorWeapon = weapon == null || (hasProfile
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

        void BeginGuardThreatRetreat(Entity foe, string reason)
        {
            if (foe == null) return;
            bool newThreat = !guardThreatRetreating || guardThreatEntityId != foe.EntityId;
            guardThreatRetreating = true;
            guardThreatEntityId = foe.EntityId;
            fighting = false;
            if (newThreat)
            {
                // Cancelar combate y trabajo solo una vez. ResetJob detiene la ruta;
                // repetirlo cada tick impediría que el NPC avanzara al huir.
                CancelBowDraw();
                bowFiringStand = null;
                bowFiringTargetEntityId = 0;
                bowMeleeFallbackTargetEntityId = 0;
                if (damageResponseCombatActive)
                {
                    // La retirada por daño hostil conserva el módulo suspendido y sus
                    // objetivos; ResetJob solo se mantiene para retiradas tácticas normales.
                    SetHeld(null);
                    StopNav();
                    Log("suspendo temporalmente el módulo de trabajo durante la retirada defensiva; conservaré su objetivo y progreso");
                }
                else
                {
                    ResetJob();
                }
                if (sleeping) WakeUp();
                SetHeld(null);
                LogCd("guard-threat-help", 180f,
                    "amenaza demasiado peligrosa (" + reason + "); Guardia se retira y pide ayuda");
            }

            // La condición se sigue evaluando cada tick para mantener la retirada,
            // pero SendThreatHelpRequest solo entrega un aviso cada 180 s reales por
            // acompañante; perder/reencontrar el objetivo no reinicia ese reloj.
            SendThreatHelpRequest(false, foe);
            // No iniciar una ruta paralela desde esta decisión. La siguiente fase de
            // supervivencia llama a TryFlee, transfiere el coordinador y calcula/ejecuta
            // la retirada con el único motor autorizado para ese estado.
            if (newThreat)
                LogCd("guard-threat-retreat-handoff", 4f,
                    "retirada táctica preparada; cedo el movimiento al motor Flee en el siguiente ciclo");
        }

        void SendThreatHelpRequest(bool escort, Entity foe)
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
            else
            {
                // Guardia conserva su frase existente; solo se acorta el intervalo.
                key = "msg-guard-need-help";
                args = new object[] { MyName(), foe?.Code?.Path ?? "enemigo" };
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
                if (!IsGuardWorkProfile() && !IsRecollectionCloseDefenseProfile()) return false;
                // Una retirada táctica del Guardia no lo convierte en un NPC ausente:
                // sigue armado y puede volver a la defensa cuando su compañero sostiene
                // el frente. La retirada médica y la huida real sí lo excluyen.
                EntityBehaviorMortallyWoundable woundable = entity.GetBehavior<EntityBehaviorMortallyWoundable>();
                if (woundable != null && woundable.HealthState != EnumEntityHealthState.Normal) return false;
                EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
                if (health != null && health.MaxHealth > 0f
                    && health.Health / health.MaxHealth <= HealthRetreatStart) return false;
                return FindWeaponSlot()?.Itemstack != null || HasCombatBowAndAmmo();
            }
        }

        bool HasNearbyCombatSupportPartner(float radius)
        {
            if ((!IsGuardWorkProfile() && !IsRecollectionCloseDefenseProfile())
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

        Entity FindNearestCombatTarget(Vec3d center, float horRange, float vertRange, float maxDistance3D,
            BlockPos guardCenter, out Vec3d approachStand, out List<PathStep> approachPath,
            bool damageResponseRange = false)
        {
            approachStand = null;
            approachPath = null;
            long nowMs = sapi.World.ElapsedMilliseconds;
            Entity[] nearby = sapi.World.GetEntitiesAround(center, horRange, vertRange, e => IsHostile(e));

            // El foco que fue interrumpido por un atacante real no se pierde. Se vuelve
            // a incluir dentro de una ventana acotada aunque haya salido del radio corto
            // usado para la búsqueda ordinaria; A* seguirá validando su acceso antes de
            // permitir que el NPC reanude el ataque.
            Entity deferredTarget = TryGetDeferredCombatTarget(center,
                Math.Max(horRange, 24f), Math.Max(vertRange, 12f), 0f, guardCenter, nowMs);

            double targetLockGrace = (IsGuardWorkProfile() || IsEscortCombatProfile()) && fighting
                && combatDiagnosticTargetEntityId != 0L ? CombatTargetLockGrace : 0d;
            nearby = IncludeTacticalLockedCombatTarget(nearby, center, horRange, vertRange,
                maxDistance3D, guardCenter, targetLockGrace);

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
                            if (sharedDefenseTarget == null && IsRecollectionCloseDefenseProfile())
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
            if (nearby == null || nearby.Length == 0) return null;

            // Solo un impacto nuevo y confirmado puede saltarse el foco actual.
            // La antigua prioridad por memoria retaliatoria se eliminó: provocaba
            // cambios repetidos aunque el objetivo no hubiera vuelto a dañar al NPC.
            Entity urgentRecentAttacker = FindNearestRecentCombatAttacker(
                nearby, center, guardCenter, lockedTargetId, damageResponseRange, maxDistance3D);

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
            if (lockedTargetId == 0L && urgentRecentAttacker == null && deferredTarget == null
                && HasDecisionLearningExperience(DecisionLearningDomain.Combat,
                    DecisionLearningAction.CombatTargetPriority))
            {
                foreach (Entity candidate in nearby)
                {
                    if (candidate == null || !IsHostile(candidate)) continue;
                    if (guardCenter != null && !InsideGuardRadius(candidate.Pos.XYZ, guardCenter)) continue;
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
                        if (guardCenter != null && !InsideGuardRadius(candidate.Pos.XYZ, guardCenter)) continue;
                        double distance = center.DistanceTo(candidate.Pos.XYZ);
                        Entity competitor = candidate.EntityId == nearestCandidate.EntityId
                            ? secondNearestCandidate : nearestCandidate;
                        double score = distance + GetCombatTargetPriorityPenalty(candidate, competitor) * 2.0d;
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
            bool quickBowChecked = false;
            bool quickBowReady = false;

            // La caché es temporal para ambos resultados. Entidades muertas y entradas
            // inactivas se retiran; nunca se conserva un descarte permanente por EntityId.
            if (combatPathCache.Count > 0)
            {
                var stale = new List<long>();
                foreach (var entry in combatPathCache)
                {
                    Entity cachedHostile = sapi.World.GetEntityById(entry.Key);
                    long latestRetry = Math.Max(entry.Value.RetryAtMs, entry.Value.BowFallbackRetryAtMs);
                    if (cachedHostile == null || !cachedHostile.Alive
                        || latestRetry < nowMs - 30000)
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
                    long latestRetry = Math.Max(entry.Value.RetryAtMs, entry.Value.BowFallbackRetryAtMs);
                    if (latestRetry < oldestTime)
                    {
                        oldestTime = latestRetry;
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
                if (guardCenter != null
                    && !(isTacticalLockedTarget
                        ? InsideGuardRadius(candidate.Pos.XYZ, guardCenter, targetLockGrace)
                        : InsideGuardRadius(candidate.Pos.XYZ, guardCenter))) continue;

                bool recentAttackerProbePending = comp?.HasPendingRecentCombatAttackerPathProbe(candidate) == true;
                bool flyingCandidate = IsFlyingCombatTarget(candidate);
                bool canMeleeFlyingCandidate = !flyingCandidate
                    || IsMeleeReachableCombatTarget(candidate, Math.Sqrt(distSq));
                if (flyingCandidate && !quickBowChecked)
                {
                    quickBowChecked = true;
                    quickBowReady = HasCombatBowAndAmmo();
                }

                bool hasCached = combatPathCache.TryGetValue(candidate.EntityId, out CombatPathCacheEntry cached);
                if (hasCached && !CombatPathContextMatches(cached, guardCenter))
                {
                    CombatPathCacheEntry previousContext = cached;
                    bool preserveBowFallback = previousContext.BowFallbackRetryAtMs > nowMs
                        && previousContext.BowFallbackTargetPosition != null
                        && previousContext.BowFallbackTargetPosition.DistanceTo(candidate.Pos.XYZ) <= 3.0d;
                    if (preserveBowFallback)
                    {
                        // La aprobación/denegación A* está ligada al radio de patrulla,
                        // pero el fallo de tiro pertenece al mismo objetivo. Cambiar de
                        // Guardia a defensa local invalida la ruta, no la espera del arco.
                        cached = new CombatPathCacheEntry
                        {
                            TargetPosition = candidate.Pos.XYZ.Clone(),
                            RadiusConstrained = guardCenter != null,
                            RadiusCenterX = guardCenter?.X ?? 0,
                            RadiusCenterY = guardCenter?.Y ?? 0,
                            RadiusCenterZ = guardCenter?.Z ?? 0,
                            GuardRadius = guardCenter != null ? comp.GuardianRadius : 0f,
                            BowFallbackRetryAtMs = previousContext.BowFallbackRetryAtMs,
                            BowFallbackTargetPosition = previousContext.BowFallbackTargetPosition,
                            BowFallbackHoldWhenLineOfSight = previousContext.BowFallbackHoldWhenLineOfSight
                        };
                        combatPathCache[candidate.EntityId] = cached;
                    }
                    else
                    {
                        combatPathCache.Remove(candidate.EntityId);
                        hasCached = false;
                        cached = default;
                    }
                }
                bool targetMoved = hasCached && cached.TargetPosition != null
                    && cached.TargetPosition.DistanceTo(candidate.Pos.XYZ) > 1.5;

                // El aplazamiento por no encontrar un punto de tiro vive separado del
                // resultado A* melee y queda asociado al EntityId. El marcador global solo
                // identifica el fallback melee que se está validando en este momento.
                bool hasBowFallbackRecord = hasCached && cached.BowFallbackRetryAtMs > 0L;
                bool bowFallbackRecordActive = hasBowFallbackRecord
                    && cached.BowFallbackRetryAtMs > nowMs
                    && cached.BowFallbackTargetPosition != null
                    && cached.BowFallbackTargetPosition.DistanceTo(candidate.Pos.XYZ) <= 3.0d;
                if (hasBowFallbackRecord && !bowFallbackRecordActive)
                {
                    // Caducó el cooldown o el objetivo cambió de sector: ya no se debe
                    // mantener una decisión tomada para una geometría anterior.
                    ClearBowMeleeFallback(candidate);
                    cached.BowFallbackRetryAtMs = 0L;
                    cached.BowFallbackTargetPosition = null;
                    cached.BowFallbackHoldWhenLineOfSight = false;
                    hasBowFallbackRecord = false;
                    if (bowMeleeFallbackTargetEntityId == candidate.EntityId)
                        bowMeleeFallbackTargetEntityId = 0L;
                }
                bool fallbackHoldWhenLineOfSight = bowFallbackRecordActive
                    && cached.BowFallbackHoldWhenLineOfSight;
                bool fallbackAlreadyConfirmed = bowMeleeFallbackTargetEntityId == candidate.EntityId
                    || bowFallbackRecordActive;
                // El centro de búsqueda puede ser el dueño (Escolta/tormenta); el
                // límite melee siempre se mide desde el cuerpo del acompañante real.
                double meleeBodyDistance = CombatMeleeBodyDistance(candidate,
                    entity.Pos.XYZ.DistanceTo(candidate.Pos.XYZ));
                if (fallbackAlreadyConfirmed && !quickBowChecked)
                {
                    quickBowChecked = true;
                    quickBowReady = HasCombatBowAndAmmo();
                }

                double shotDistance = BowShotDistance(entity.Pos.XYZ, candidate);
                double minimumCandidateBowDistance = flyingCandidate ? 1.0 : 7.0;
                bool inBowRange = shotDistance > minimumCandidateBowDistance;
                if (inBowRange && !quickBowChecked)
                {
                    quickBowChecked = true;
                    quickBowReady = HasCombatBowAndAmmo();
                }
                bool bowShouldOwnTarget = !flyingCandidate || !canMeleeFlyingCandidate;
                bool lineOfSightNow = false;
                if (inBowRange && quickBowReady && bowShouldOwnTarget)
                    lineOfSightNow = HasClearShotFrom(entity.Pos.XYZ, candidate);

                if (fallbackAlreadyConfirmed)
                {
                    if (!quickBowReady || (lineOfSightNow && !fallbackHoldWhenLineOfSight))
                    {
                        ClearBowMeleeFallback(candidate);
                        cached.BowFallbackRetryAtMs = 0L;
                        cached.BowFallbackTargetPosition = null;
                        cached.BowFallbackHoldWhenLineOfSight = false;
                        if (bowMeleeFallbackTargetEntityId == candidate.EntityId)
                            bowMeleeFallbackTargetEntityId = 0L;
                        fallbackAlreadyConfirmed = false;
                    }
                    else if (recentAttackerProbePending
                        && (meleeBodyDistance > CombatBowMeleeFallbackMaxDistance
                            || (flyingCandidate && !canMeleeFlyingCandidate)))
                    {
                        // Un nuevo impacto concede una comprobación real: vuelvo a
                        // intentar el arco en lugar de convertir otra vez el ataque en
                        // una persecución melee de larga distancia.
                        ClearBowMeleeFallback(candidate);
                        if (bowMeleeFallbackTargetEntityId == candidate.EntityId)
                            bowMeleeFallbackTargetEntityId = 0L;
                        fallbackAlreadyConfirmed = false;
                    }
                    else if (meleeBodyDistance > CombatBowMeleeFallbackMaxDistance)
                    {
                        bool terrainApproachAllowed = bowFallbackRecordActive
                            && !fallbackHoldWhenLineOfSight
                            && !flyingCandidate
                            && meleeBodyDistance <= CombatBowNoStandApproachMaxDistance;
                        if (terrainApproachAllowed)
                        {
                            // El arco no encontró un punto de tiro, pero el objetivo
                            // terrestre permanece dentro del margen táctico. Mantener el
                            // compromiso evita que la prioridad del arco lo vuelva a sacar
                            // antes de ejecutar el A* hacia un punto melee alcanzable.
                            bowMeleeFallbackTargetEntityId = candidate.EntityId;
                            LogCd("combat-bow-no-stand-astar-" + candidate.EntityId, 8f,
                                "conservo el objetivo terrestre sin línea de tiro para validar una ruta A* melee; no usaré una aproximación directa");
                        }
                        else if (IsDistantBowMeleeFallbackDeferred(candidate, guardCenter))
                        {
                            if (IsCurrentCombatTarget(candidate))
                                TraceCombatTargetLost("sin punto de tiro accesible y fuera del límite de aproximación A*; aplazo el objetivo hasta el reintento táctico");
                            continue;
                        }
                        else
                        {
                            // Caducó el aplazamiento o el enemigo se desplazó: habilitar
                            // una nueva búsqueda de tiro, no una ruta melee antigua.
                            ClearBowMeleeFallback(candidate);
                            if (bowMeleeFallbackTargetEntityId == candidate.EntityId)
                                bowMeleeFallbackTargetEntityId = 0L;
                            fallbackAlreadyConfirmed = false;
                        }
                    }
                    else
                    {
                        // Si se acercó desde un aplazamiento por falta de punto de tiro,
                        // descartar el A* negativo de larga distancia y validar el tramo
                        // corto. Una imposibilidad balística (hold=true) se conserva para
                        // impedir que la línea de visión reactive el mismo disparo.
                        if (bowFallbackRecordActive && !fallbackHoldWhenLineOfSight)
                        {
                            ClearBowMeleeFallback(candidate);
                            cached.BowFallbackRetryAtMs = 0L;
                            cached.BowFallbackTargetPosition = null;
                            cached.BowFallbackHoldWhenLineOfSight = false;
                            if (hasCached && !cached.Safe)
                            {
                                combatPathCache.Remove(candidate.EntityId);
                                hasCached = false;
                                cached = default;
                            }
                        }
                        bowMeleeFallbackTargetEntityId = candidate.EntityId;
                    }
                }

                // Una línea de tiro real permite decidir el disparo en este mismo ciclo:
                // no se gasta tiempo en buscar una casilla cuerpo a cuerpo cuando el arco
                // ya puede resolver la amenaza desde la posición actual.
                if (inBowRange && quickBowReady && bowShouldOwnTarget
                    && !fallbackAlreadyConfirmed)
                {
                    if (recentAttackerProbePending)
                        comp?.ConsumeRecentCombatAttackerPathProbe(candidate);
                    ClearCombatTargetPathFailure(candidate);
                    NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                    if (!lineOfSightNow)
                    {
                        LogCd("combat-bow-priority-target-" + candidate.EntityId, 6f,
                            "priorizo el objetivo a distancia con arco equipado; la línea está bloqueada, buscaré un punto de tiro antes de calcular aproximación melee");
                    }
                    return candidate;
                }

                // Un movimiento pequeño no borra un A* negativo. Solo un impacto nuevo
                // permite una única revalidación; la memoria de represalia, por sí sola,
                // no debe saltarse el backoff durante sus 45 segundos.
                if (targetMoved && cached.Safe)
                    ClearCombatTargetPathFailure(candidate);
                if (hasCached && !cached.Safe && nowMs < cached.RetryAtMs
                    && !recentAttackerProbePending)
                {
                    // El mismo EntityId ya tiene una búsqueda negativa vigente. No repetir
                    // A* mientras dure el backoff, aunque el enemigo se desplace. Si era el
                    // objetivo del Guardia, liberar el foco permite probar otras amenazas;
                    // la caché evita volver a engancharlo hasta el reintento programado.
                    long retryInMs = Math.Max(0L, cached.RetryAtMs - nowMs);
                    LogCd("combat-path-cache-skip-" + candidate.EntityId, 10f,
                        "omito A* para el objetivo ya comprobado como inaccesible; id="
                        + candidate.EntityId + "; fallo=" + cached.FailureCount
                        + "; próximo intento en=" + retryInMs + " ms");
                    if (IsGuardWorkProfile() && IsCurrentCombatTarget(candidate))
                    {
                        // Solo una búsqueda incompleta conserva los 6 s de gracia: aún
                        // puede quedar otra posición de ataque sin probar. Si la búsqueda
                        // ya agotó sus candidatos, no hay ruta confirmable desde el puesto;
                        // liberar ahora evita que un mob bajo tierra monopolice Combat.
                        if (!cached.AStarSearchComplete
                            && HoldCurrentCombatTargetAfterPathFailure(candidate, nowMs))
                        {
                            combatTargetValidationPending = true;
                            LogCd("combat-target-lock-wait-" + candidate.EntityId, 3f,
                                "mantengo el objetivo actual durante la gracia existente de revalidación; el fallo no fue un A* agotado");
                            return null;
                        }
                        TraceCombatTargetLost(cached.AStarSearchComplete
                            ? "A* agotó las posiciones de ataque sin hallar una ruta; descarto temporalmente el hostil y libero el foco"
                            : "terminó la gracia de revalidación; el objetivo sigue sin acceso confirmado y libero el foco");
                    }
                    else if (HoldCurrentCombatTargetAfterPathFailure(candidate, nowMs))
                    {
                        // Los demás perfiles y los fallos de navegación mantienen la gracia
                        // original; solo un A* agotado del Guardia cede el objetivo de inmediato.
                        combatTargetValidationPending = true;
                        LogCd("combat-target-lock-wait-" + candidate.EntityId, 3f,
                            "mantengo el objetivo actual durante el margen original de revalidación");
                        return null;
                    }
                    continue;
                }
                bool canApproachFlyingMeleeCandidate = flyingCandidate
                    && IsFlyingMeleeApproachable(candidate, Math.Sqrt(distSq));
                if (flyingCandidate && !canMeleeFlyingCandidate
                    && !canApproachFlyingMeleeCandidate && !quickBowReady)
                {
                    if (recentAttackerProbePending)
                        comp?.ConsumeRecentCombatAttackerPathProbe(candidate);
                    CacheTemporarilyUnengageableCombatTarget(candidate, 7000L, guardCenter);
                    LogCd("combat-flying-no-bow-" + candidate.EntityId, 20f,
                        "no puedo alcanzar cuerpo a cuerpo a " + candidate.Code
                        + " porque está volando y no tengo arco con flechas; lo aplazo para evitar perseguirlo en vano");
                    continue;
                }
                if (flyingCandidate && !canMeleeFlyingCandidate && quickBowReady)
                {
                    if (fallbackAlreadyConfirmed && fallbackHoldWhenLineOfSight)
                    {
                        // El arco ya falló por geometría/acceso en esta posición. No
                        // devolverlo al principio del selector cada tick: conserva la
                        // espera, salvo que el objetivo vuelva a dañar al compañero.
                        if (IsCurrentCombatTarget(candidate))
                            TraceCombatTargetLost("volador fuera del alcance melee y sin tiro accesible; aplazo el objetivo hasta revalidar el arco");
                        continue;
                    }
                    // El enemigo sí es combatible a distancia, pero no se inicia una ruta
                    // de aproximación melee: TryFight decidirá posición de tiro y arco.
                    ClearCombatTargetPathFailure(candidate);
                    NoteNeuralCombatTargetSelection(candidate, nearestTargetId, neuralPreferredTargetId);
                    return candidate;
                }

                double cachedStandDistance = cached.Stand == null
                    ? double.MaxValue : cached.Stand.DistanceTo(candidate.Pos.XYZ);
                double cachedStandBodyDistance = cached.Stand == null ? double.MaxValue
                    : CombatMeleeBodyDistanceFrom(cached.Stand, candidate, cachedStandDistance);
                bool cachedStandStillUsable = cached.Safe && cached.Stand != null
                    && cachedStandBodyDistance >= 0.30d && cachedStandBodyDistance <= 2.4d;
                if (cachedStandStillUsable && bowMeleeFallbackTargetEntityId == candidate.EntityId)
                {
                    // El recorrido se mide desde su origen original, no desde la posición
                    // instantánea del NPC. Avanzar más de 1,5 bloques no invalida una ruta
                    // corta ya aprobada; solo impide reutilizar directamente sus waypoints.
                    // Aun así, una ruta antigua generada antes de activar el fallback debe
                    // pasar el mismo límite antes de conservar su stand.
                    double cachedFallbackRouteLength = GetCombatRouteLength(
                        cached.RouteOrigin, cached.Route);
                    double cachedFallbackRouteLimit = bowFallbackRecordActive
                        && !fallbackHoldWhenLineOfSight
                        ? CombatBowNoStandApproachMaxRouteLength
                        : CombatBowMeleeFallbackMaxRouteLength;
                    if (cached.RouteOrigin == null || cached.Route == null
                        || cachedFallbackRouteLength > cachedFallbackRouteLimit)
                    {
                        LogCd("combat-bow-fallback-cached-route-recheck-" + candidate.EntityId, 8f,
                            "no reutilizo una ruta melee guardada fuera del límite táctico o sin origen verificable; revalidaré A* desde la posición actual");
                        // Invalidar solo la ruta positiva; conservar los metadatos de
                        // aplazamiento del arco para que la búsqueda A* siguiente no
                        // vuelva a lanzar el mismo intento de disparo.
                        cached.Safe = false;
                        cached.AStarSearchComplete = false;
                        cached.Stand = null;
                        cached.TargetPosition = candidate.Pos.XYZ.Clone();
                        cached.RouteOrigin = null;
                        cached.Route = null;
                        cached.LearningFeatures = null;
                        cached.FailureCount = 0;
                        cached.RetryAtMs = 0L;
                        combatPathCache[candidate.EntityId] = cached;
                        hasCached = true;
                        cachedStandStillUsable = false;
                    }
                }
                bool keepGuardCombatStand = IsGuardWorkProfile()
                    && IsCurrentCombatTarget(candidate) && cachedStandStillUsable;
                if (hasCached && cachedStandStillUsable
                    && (nowMs < cached.RetryAtMs || keepGuardCombatStand))
                {
                    ClearCombatTargetPathFailure(candidate);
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
                if (testedCombatPaths++ >= 1 || (combatPathScanCd > 0f && !recentAttackerProbePending))
                {
                    combatTargetValidationPending = true;
                    // La espera normal entre escaneos no se considera un fallo de ruta
                    // y no debe hacer cambiar de objetivo.
                    if (IsCurrentCombatTarget(candidate)) return null;
                    continue;
                }
                combatPathScanCd = 0.75f;
                if (recentAttackerProbePending)
                    comp?.ConsumeRecentCombatAttackerPathProbe(candidate);
                bool searchIncomplete;
                int previousUnreachableFailures = hasCached && !cached.Safe
                    ? Math.Max(0, cached.FailureCount) : 0;
                // Primer intento barato; los reintentos elevan gradualmente el presupuesto
                // para no convertir una ruta compleja en un descarte permanente. Un límite
                // alcanzado se registra como búsqueda incompleta y conserva su backoff.
                bool noStandTerrainApproach = bowFallbackRecordActive
                    && !fallbackHoldWhenLineOfSight
                    && !flyingCandidate
                    && meleeBodyDistance > CombatBowMeleeFallbackMaxDistance
                    && meleeBodyDistance <= CombatBowNoStandApproachMaxDistance
                    && bowMeleeFallbackTargetEntityId == candidate.EntityId;
                int combatExpansionBudget = Math.Min(MaxExpand,
                    (noStandTerrainApproach ? 3200 : 2200)
                    + previousUnreachableFailures * (noStandTerrainApproach ? 1600 : 1200));
                int combatPathChecks = Math.Min(4,
                    (noStandTerrainApproach ? 3 : 2) + previousUnreachableFailures / 2);
                Vec3d stand = FindAccessibleCombatStandNear(candidate.Pos.AsBlockPos, candidate, 2,
                    combatPathChecks, combatExpansionBudget, guardCenter,
                    out List<PathStep> route, out searchIncomplete, out float[] approachLearningFeatures);
                if (stand != null && CombatMeleeBodyDistanceFrom(stand, candidate,
                    stand.DistanceTo(candidate.Pos.XYZ)) > 2.4) stand = null;
                if (stand != null && bowMeleeFallbackTargetEntityId == candidate.EntityId)
                {
                    double routeLength = GetCombatRouteLength(entity.Pos.XYZ, route);
                    double fallbackRouteLimit = bowFallbackRecordActive
                        && !fallbackHoldWhenLineOfSight
                        ? CombatBowNoStandApproachMaxRouteLength
                        : CombatBowMeleeFallbackMaxRouteLength;
                    if (routeLength > fallbackRouteLimit)
                    {
                        LogCd("combat-bow-melee-fallback-route-cap-" + candidate.EntityId, 8f,
                            "rechazo el fallback melee contra " + candidate.Code
                            + ": la ruta A* confirmada mediría " + routeLength.ToString("0.0")
                            + " bloques y supera el límite táctico de esta causa "
                            + fallbackRouteLimit.ToString("0.0"));
                        stand = null;
                    }
                }

                int failureCount = stand != null ? 0
                    : (hasCached && !cached.Safe ? cached.FailureCount + 1 : 1);
                long retryDelay = searchIncomplete
                    ? Math.Min(8000L, 2000L * failureCount)
                    : Math.Min(15000L, 5000L * failureCount);
                combatPathCache[candidate.EntityId] = new CombatPathCacheEntry
                {
                    Safe = stand != null,
                    AStarSearchComplete = stand == null && !searchIncomplete,
                    Stand = stand,
                    TargetPosition = candidate.Pos.XYZ.Clone(),
                    RouteOrigin = stand != null ? entity.Pos.XYZ.Clone() : null,
                    Route = route,
                    LearningFeatures = approachLearningFeatures,
                    RadiusConstrained = guardCenter != null,
                    RadiusCenterX = guardCenter?.X ?? 0,
                    RadiusCenterY = guardCenter?.Y ?? 0,
                    RadiusCenterZ = guardCenter?.Z ?? 0,
                    GuardRadius = guardCenter != null ? comp.GuardianRadius : 0f,
                    FailureCount = failureCount,
                    // Conservar el flanco confirmado algo más de tiempo: la ruta
                    // positiva no debe caducar en mitad del acercamiento y volver a
                    // seleccionar otro lado por pequeñas variaciones de posición.
                    RetryAtMs = stand != null ? nowMs + 6000L : nowMs + retryDelay,
                    BowFallbackRetryAtMs = hasCached ? cached.BowFallbackRetryAtMs : 0L,
                    BowFallbackTargetPosition = hasCached ? cached.BowFallbackTargetPosition : null,
                    BowFallbackHoldWhenLineOfSight = hasCached && cached.BowFallbackHoldWhenLineOfSight
                };
                if (stand == null)
                {
                    LogCd("combat-path-unreachable-" + candidate.EntityId, 8f,
                        "todavía no confirmé una ruta hacia " + candidate.Code
                        + "; id=" + candidate.EntityId + "; fallo=" + failureCount
                        + "; reintento=" + retryDelay + " ms"
                        + (searchIncomplete ? "; la búsqueda quedó limitada" : "; búsqueda de acceso agotada"));
                    if (IsGuardWorkProfile() && IsCurrentCombatTarget(candidate) && !searchIncomplete)
                    {
                        // Búsqueda agotada: no hay una posición con línea de ataque y ruta
                        // confirmada. No consumir la gracia completa contra un objetivo
                        // inaccesible; HasGuardHostilePresenceInZone también lo excluirá
                        // por EntityId durante el enfriamiento, y la patrulla podrá seguir.
                        TraceCombatTargetLost("A* agotó las posiciones de ataque sin ruta accesible; cedo el objetivo y continúo la patrulla");
                    }
                    else if (HoldCurrentCombatTargetAfterPathFailure(candidate, nowMs))
                    {
                        combatTargetValidationPending = true;
                        LogCd("combat-target-lock-wait-" + candidate.EntityId, 3f,
                            "conservo el objetivo actual solo mientras la búsqueda de acceso siga incompleta; después podré cederlo");
                        return null;
                    }
                    continue;
                }

                ClearCombatTargetPathFailure(candidate);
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

        void GoToCombatApproach(Vec3d stand, List<PathStep> confirmedRoute, float stopDistance = 0.9f)
        {
            if (stand == null || entity?.Pos == null) return;
            double arrivalTolerance = Math.Max(0.15, stopDistance);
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
                GoToWithPreparedPath(stand, FightSpeed, stopDistance, confirmedRoute);
            else
                GoTo(stand, FightSpeed, stopDistance, 1.5);
        }

        /// <summary>
        /// Busca posiciones de aproximación al enemigo y devuelve también la misma ruta
        /// A* que validó el acceso. Evita calcular primero para validar y luego otra vez
        /// para caminar. Todos los waypoints respetan el radio del puesto si se proporciona.
        /// </summary>
        Vec3d FindAccessibleCombatStandNear(BlockPos target, Entity targetEntity, int radius,
            int maxPathChecks, int maxPathExpansions, BlockPos requiredRadiusCenter,
            out List<PathStep> confirmedRoute, out bool searchIncomplete,
            out float[] confirmedLearningFeatures)
        {
            confirmedRoute = null;
            confirmedLearningFeatures = null;
            searchIncomplete = false;
            if (targetEntity == null || !targetEntity.Alive) return null;
            PrepNav();
            Vec3d me = entity.Pos.XYZ;

            // El origen de una criatura no representa necesariamente su huella. En mobs
            // grandes o alargados, buscar solo en target.X/Z ± radius genera puntos dentro
            // de su volumen o todos en una misma cara. Construimos una corona alrededor
            // del SelectionBox real para probar flancos accesibles.
            Cuboidf body = targetEntity.SelectionBox;
            double bodyMinX = targetEntity.Pos.X + body.X1;
            double bodyMaxX = targetEntity.Pos.X + body.X2;
            double bodyMinZ = targetEntity.Pos.Z + body.Z1;
            double bodyMaxZ = targetEntity.Pos.Z + body.Z2;
            double bodyMinY = targetEntity.Pos.Y + body.Y1;
            double bodyMaxY = targetEntity.Pos.Y + body.Y2;
            double bodyHalfX = Math.Max(Math.Abs(body.X1), Math.Abs(body.X2));
            double bodyHalfZ = Math.Max(Math.Abs(body.Z1), Math.Abs(body.Z2));
            int bodyRadius = (int)Math.Ceiling(Math.Max(bodyHalfX, bodyHalfZ) + 1.0);
            int searchRadius = Math.Max(2, Math.Min(7, Math.Max(radius, bodyRadius)));
            int minStandY = Math.Max(target.Y - 4, (int)Math.Floor(bodyMinY) - 1);
            int maxStandY = Math.Min(target.Y + 6, (int)Math.Ceiling(bodyMaxY) + 1);
            const double minBodyGap = 0.30;
            const double maxBodyGap = 2.40;

            var candidates = new List<(Vec3d stand, double score, double bodyGap)>();
            for (int dx = -searchRadius; dx <= searchRadius; dx++)
            for (int dz = -searchRadius; dz <= searchRadius; dz++)
            {
                if (dx == 0 && dz == 0) continue;
                int x = target.X + dx, z = target.Z + dz;
                for (int y = minStandY; y <= maxStandY; y++)
                {
                    if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)) continue;
                    if (door != null || ladder) continue;
                    Vec3d stand = new Vec3d(x + 0.5, surface, z + 0.5);
                    if (requiredRadiusCenter != null && !InsideGuardRadius(stand, requiredRadiusCenter)) continue;

                    double nearestX = Math.Max(bodyMinX, Math.Min(stand.X, bodyMaxX));
                    double nearestZ = Math.Max(bodyMinZ, Math.Min(stand.Z, bodyMaxZ));
                    double edgeDx = stand.X - nearestX;
                    double edgeDz = stand.Z - nearestZ;
                    double bodyGap = Math.Sqrt(edgeDx * edgeDx + edgeDz * edgeDz);
                    // No aceptar celdas que pisan la huella de la criatura ni puntos tan
                    // alejados que obliguen al melee a intentar golpear desde fuera de rango.
                    if (bodyGap < minBodyGap || bodyGap > maxBodyGap) continue;

                    double moveDistanceSq = me.SquareDistanceTo(stand.X, stand.Y, stand.Z);
                    double verticalOffset = Math.Abs(surface - targetEntity.Pos.Y);
                    // No elegir siempre la casilla con menor hueco corporal aunque esté
                    // al otro lado del enemigo. Un margen cercano a un bloque permite
                    // golpear sin invadir su volumen; la distancia desde el compañero
                    // decide entre flancos con calidad de ataque parecida.
                    const double preferredMeleeBodyGap = 0.95d;
                    double bodyGapPenalty = Math.Abs(bodyGap - preferredMeleeBodyGap) * 18d;
                    double score = moveDistanceSq + bodyGapPenalty + verticalOffset * 8.0d;
                    candidates.Add((stand, score, bodyGap));
                }
            }
            candidates.Sort((a, b) => a.score.CompareTo(b.score));
            bool useNeuralSelection = HasDecisionLearningExperience(
                DecisionLearningDomain.Combat, DecisionLearningAction.Melee);

            System.Func<Vec3d, bool> radiusFilter = requiredRadiusCenter == null
                ? null
                : new System.Func<Vec3d, bool>(point => InsideGuardRadius(point, requiredRadiusCenter));
            int tested = 0;
            int lineChecks = 0;
            Vec3d bestStand = null;
            List<PathStep> bestRoute = null;
            float[] bestFeatures = null;
            double bestCombinedScore = double.MaxValue;
            double bestLearnedRisk = 0d;

            foreach (var candidate in candidates)
            {
                // La red no evalúa una candidata antes de comprobar visibilidad y ruta.
                // Así aprende exactamente sobre posiciones que A* sí puede ejecutar.
                if (lineChecks++ >= 32)
                {
                    if (bestStand == null) searchIncomplete = true;
                    break;
                }
                if (!HasMeleeLineOfSightFrom(candidate.stand, targetEntity)) continue;
                if (tested >= Math.Max(1, maxPathChecks))
                {
                    if (bestStand == null) searchIncomplete = true;
                    break;
                }
                tested++;
                blockedCells.Clear();
                NavSearchStats stats = new NavSearchStats();
                List<PathStep> route = FindPath(me, candidate.stand, 0.8,
                    Math.Max(1, Math.Min(MaxExpand, maxPathExpansions)), stats,
                    true, radiusFilter);
                if (route != null && route.Count > 0)
                {
                    float[] features = BuildMeleeApproachLearningFeatures(targetEntity,
                        candidate.stand, candidate.bodyGap, route, true);
                    double learnedRisk = useNeuralSelection && features != null
                        ? GetLearnedRiskPenalty(features, 8d) : 0d;
                    double combinedScore = candidate.score + learnedRisk * 2d;
                    if (combinedScore < bestCombinedScore)
                    {
                        bestCombinedScore = combinedScore;
                        bestStand = candidate.stand;
                        bestRoute = route;
                        bestFeatures = features;
                        bestLearnedRisk = learnedRisk;
                    }

                    // Sin muestras suficientes, conservar exactamente el comportamiento
                    // previo: elegir la primera ruta geométricamente válida y no hacer A* extra.
                    if (!useNeuralSelection || tested >= Math.Max(1, maxPathChecks)) break;
                }
                else
                {
                    if (stats.Outcome == "limite-expansiones" || stats.Outcome == "sin-nodo-inicial")
                        searchIncomplete = true;
                    LogCd("combat-route-check-" + target + "-" + tested, 4f,
                        "candidata de aproximación no validada; " + stats.Summary());
                    if (tested >= Math.Max(1, maxPathChecks))
                    {
                        if (bestStand == null) searchIncomplete = true;
                        break;
                    }
                }
            }

            if (bestStand != null)
            {
                confirmedRoute = bestRoute;
                confirmedLearningFeatures = bestFeatures;
                double routeDistance = MeasureMeleeApproachRouteDistance(me, bestStand, bestRoute);
                double directDistance = me.DistanceTo(bestStand);
                double detourRatio = routeDistance / Math.Max(0.75d, directDistance);
                LogCd("combat-route-found-" + target, 4f,
                    "trayectoria A* confirmada hasta " + bestStand
                    + "; distancia al volumen=" + CombatMeleeBodyDistanceFrom(bestStand, targetEntity,
                        bestStand.DistanceTo(targetEntity.Pos.XYZ)).ToString("0.0")
                    + "; ruta=" + routeDistance.ToString("0.0")
                    + "; desvío=" + detourRatio.ToString("0.00")
                    + "; riesgo neuronal=" + bestLearnedRisk.ToString("0.00")
                    + "; " + DescribeExplorationPath(bestRoute));
                return bestStand;
            }
            return null;
        }

        /// <summary>
        /// Comprueba acceso melee contra varios puntos de la caja de selección del enemigo.
        /// El arco conserva HasClearShotFrom (punto central); este muestreo se usa solo para
        /// escoger una posición corporal de combate y para validar el golpe melee.
        /// </summary>
        bool HasMeleeLineOfSightFrom(Vec3d shooterFeet, Entity target)
        {
            if (shooterFeet == null || target == null || !target.Alive) return false;
            Cuboidf box = target.SelectionBox;
            bool moddedTarget = !string.Equals(target.Code?.Domain, "game", StringComparison.OrdinalIgnoreCase);
            bool nonStandardBody = moddedTarget || IsFlyingCombatTarget(target)
                || box.X2 - box.X1 > 0.95f || box.Z2 - box.Z1 > 0.95f
                || box.Y2 - box.Y1 > 2.2f;
            if (!nonStandardBody)
            {
                // Mantener el rayo central barato para los golpes despejados. Si una
                // baranda, escalón o bloque tapa solo el torso, probar dos puntos
                // alternativos de la misma hitbox antes de declarar inaccesible al mob.
                if (HasClearShotFrom(shooterFeet, target)) return true;
                Vec3d standardOrigin = new Vec3d(shooterFeet.X,
                    shooterFeet.Y + entity.LocalEyePos.Y, shooterFeet.Z);
                double standardCenterX = (box.X1 + box.X2) * 0.5d;
                double standardCenterZ = (box.Z1 + box.Z2) * 0.5d;
                double standardHeight = Math.Max(0.05d, box.Y2 - box.Y1);
                Vec3d lowerAimPoint = target.Pos.XYZ.Add(standardCenterX,
                    box.Y1 + standardHeight * 0.28d, standardCenterZ);
                BlockSelection lowerBlockHit = null;
                EntitySelection lowerEntityHit = null;
                sapi.World.RayTraceForSelection(standardOrigin, lowerAimPoint,
                    ref lowerBlockHit, ref lowerEntityHit, null, hitEntity => hitEntity != entity);
                if (lowerBlockHit == null && lowerEntityHit?.Entity == target) return true;

                Vec3d upperAimPoint = target.Pos.XYZ.Add(standardCenterX,
                    box.Y1 + standardHeight * 0.72d, standardCenterZ);
                BlockSelection upperBlockHit = null;
                EntitySelection upperEntityHit = null;
                sapi.World.RayTraceForSelection(standardOrigin, upperAimPoint,
                    ref upperBlockHit, ref upperEntityHit, null, hitEntity => hitEntity != entity);
                return upperBlockHit == null && upperEntityHit?.Entity == target;
            }

            double centerY = (box.Y1 + box.Y2) * 0.5;
            var aimOffsets = new List<Vec3d>
            {
                new Vec3d((box.X1 + box.X2) * 0.5, centerY, (box.Z1 + box.Z2) * 0.5),
                new Vec3d((box.X1 + box.X2) * 0.5, box.Y1 + (box.Y2 - box.Y1) * 0.28, (box.Z1 + box.Z2) * 0.5),
                new Vec3d((box.X1 + box.X2) * 0.5, box.Y1 + (box.Y2 - box.Y1) * 0.72, (box.Z1 + box.Z2) * 0.5)
            };
            if (box.X2 - box.X1 > 1.0f)
            {
                aimOffsets.Add(new Vec3d(box.X1 * 0.75 + box.X2 * 0.25, centerY, (box.Z1 + box.Z2) * 0.5));
                aimOffsets.Add(new Vec3d(box.X1 * 0.25 + box.X2 * 0.75, centerY, (box.Z1 + box.Z2) * 0.5));
            }
            if (box.Z2 - box.Z1 > 1.0f)
            {
                aimOffsets.Add(new Vec3d((box.X1 + box.X2) * 0.5, centerY, box.Z1 * 0.75 + box.Z2 * 0.25));
                aimOffsets.Add(new Vec3d((box.X1 + box.X2) * 0.5, centerY, box.Z1 * 0.25 + box.Z2 * 0.75));
            }

            Vec3d origin = new Vec3d(shooterFeet.X, shooterFeet.Y + entity.LocalEyePos.Y, shooterFeet.Z);
            foreach (Vec3d offset in aimOffsets)
            {
                Vec3d aimPoint = target.Pos.XYZ.Add(offset.X, offset.Y, offset.Z);
                BlockSelection blockHit = null;
                EntitySelection entityHit = null;
                sapi.World.RayTraceForSelection(origin, aimPoint, ref blockHit, ref entityHit,
                    null, hitEntity => hitEntity != entity);
                if (blockHit == null && entityHit?.Entity == target) return true;
            }
            return false;
        }

        /// <summary>
        /// Comprueba la línea de visión real desde la posición de ataque hasta el torso
        /// del objetivo. Solo se considera limpia si el primer impacto es precisamente
        /// el enemigo; bloques y otras entidades bloquean tanto el tiro como el golpe melee.
        /// </summary>
        bool HasClearShotFrom(Vec3d shooterFeet, Entity target)
        {
            if (shooterFeet == null || target == null || !target.Alive) return false;

            Vec3d origin = new Vec3d(shooterFeet.X, shooterFeet.Y + entity.LocalEyePos.Y, shooterFeet.Z);
            Vec3d aimPoint = target.Pos.XYZ.Add(0, target.SelectionBox.Y2 * 0.55, 0);
            BlockSelection blockHit = null;
            EntitySelection entityHit = null;
            sapi.World.RayTraceForSelection(origin, aimPoint, ref blockHit, ref entityHit,
                null, hitEntity => hitEntity != entity);

            return blockHit == null && entityHit?.Entity == target;
        }

        /// <summary>
        /// Busca una superficie de suelo con línea de tiro limpia. Las candidatas se puntúan
        /// por distancia de disparo y coste de movimiento; solo se prueban unas pocas rutas A*
        /// para mantener acotado el coste cuando hay muchos hostiles.
        /// </summary>
        Vec3d FindBowFiringPosition(Entity target, BlockPos requiredRadiusCenter,
            float meleeSwitchDistance, out List<PathStep> firingRoute, bool flyingTarget = false)
        {
            firingRoute = null;
            if (target == null || !target.Alive) return null;

            PrepNav();
            BlockPos targetBlock = target.Pos.AsBlockPos;
            Vec3d current = entity.Pos.XYZ;
            double idealRange = 11.0;
            double minRange = flyingTarget ? 1.5 : meleeSwitchDistance + 1.0;
            // Estas distancias solo describen anillos de búsqueda de posiciones; no son
            // un límite al alcance del proyectil.
            // Reutilizar exactamente el contexto que seleccionó al objetivo. No reconstruir
            // el radio aquí: una respuesta a daño, una tormenta o Escolta deben poder buscar
            // una posición de tiro fuera del WorkAnchor del Guardia.
            BlockPos guardCenter = requiredRadiusCenter;
            var candidates = new List<(Vec3d stand, double score, double baseScore,
                double environmentPenalty, double learnedPenalty, bool environmentScored)>();
            var sampledCells = new HashSet<(int x, int y, int z)>();

            // Muestreo radial acotado: 16 direcciones y tres distancias (hasta 240
            // pruebas de superficie), solo cuando el disparo desde la posición actual falla.
            double facingAngle = Math.Atan2(current.Z - target.Pos.Z, current.X - target.Pos.X);
            double[] ranges = flyingTarget
                ? new[] { 5.0, 8.0, 11.0 }
                : new[]
                {
                    idealRange,
                    idealRange + 3.0,
                    Math.Max(minRange + 1.25, idealRange - 2.5)
                };

            for (int direction = 0; direction < 16; direction++)
            {
                double angle = facingAngle + direction * (Math.PI * 2.0 / 16.0);
                for (int ring = 0; ring < ranges.Length; ring++)
                {
                    int x = targetBlock.X + (int)Math.Round(Math.Cos(angle) * ranges[ring]);
                    int z = targetBlock.Z + (int)Math.Round(Math.Sin(angle) * ranges[ring]);
                    int[] heightBases;
                    // La altura del terreno se consulta en la columna de cada candidata:
                    // el relieve bajo el objetivo puede diferir del suelo donde está el tirador.
                    // Se prueban ambas cotas (sin duplicar) tanto para voladores como para
                    // objetivos terrestres, y solo se acepta una posición validada por A*.
                    int terrainSurface = sapi.World.BlockAccessor.GetTerrainMapheightAt(
                        new BlockPos(x, targetBlock.Y, z));
                    heightBases = terrainSurface == targetBlock.Y
                        ? new[] { targetBlock.Y }
                        : new[] { targetBlock.Y, terrainSurface };

                    foreach (int heightBase in heightBases)
                    {
                        for (int dy = -2; dy <= 2; dy++)
                        {
                            int y = heightBase + dy;
                            if (!sampledCells.Add((x, y, z))) continue;
                            if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)) continue;
                            if (door != null || ladder) continue;

                            Vec3d stand = new Vec3d(x + 0.5, surface, z + 0.5);
                            if (guardCenter != null && !InsideGuardRadius(stand, guardCenter)) continue;
                            // El rango del arco es tridimensional y parte de los ojos del
                            // tirador. Para voladores se prueban también las superficies
                            // del terreno bajo la criatura, no solo su altura de vuelo.
                            double range = BowShotDistance(stand, target);
                            if (range <= minRange) continue;
                            double moveDistance = current.DistanceTo(stand);
                            if (moveDistance > 28.0) continue;
                            double score = Math.Abs(range - idealRange) * 6.0
                                + moveDistance
                                + Math.Abs(stand.Y - current.Y) * 2.5;
                            candidates.Add((stand, score, score, 0d, 0d, false));
                        }
                    }
                }
            }

            candidates.Sort((a, b) => a.baseScore.CompareTo(b.baseScore));

            // Primero se incorpora una preferencia táctica geométrica limitada: evita
            // posiciones de tiro excesivamente encajonadas y considera el entorno del
            // objetivo. Se evalúan como máximo 24 puntos; no se añade otro buscador.
            int environmentEvaluate = Math.Min(24, candidates.Count);
            for (int i = 0; i < environmentEvaluate; i++)
            {
                var candidate = candidates[i];
                double environmentPenalty = GetCombatBowStandEnvironmentPenalty(candidate.stand, target);
                candidates[i] = (candidate.stand, candidate.baseScore + environmentPenalty,
                    candidate.baseScore, environmentPenalty, 0d, true);
            }
            // Los puntos sin evaluación ambiental no reciben una penalización cero
            // ficticia. Primero se ordena el lote puntuado; el resto queda como fallback
            // geométrico y solo se prueba cuando los mejores no tienen tiro/ruta A*.
            candidates.Sort((a, b) =>
            {
                if (a.environmentScored != b.environmentScored)
                    return a.environmentScored ? -1 : 1;
                return a.score.CompareTo(b.score);
            });

            // El mejor punto previo al aprendizaje ya incluye validez geométrica y
            // adecuación ambiental. La red solo puede cambiarlo si su riesgo aprendido
            // compensa esa diferencia, y el A* final sigue siendo obligatorio.
            Vec3d tacticalBestFiringStand = candidates.Count > 0 ? candidates[0].stand : null;
            double tacticalBestFiringBaseScore = candidates.Count > 0 ? candidates[0].score : double.MaxValue;
            double tacticalBestFiringLearnedPenalty = 0d;
            if (HasDecisionLearningExperience(DecisionLearningDomain.Combat, DecisionLearningAction.Bow))
            {
                int evaluate = Math.Min(24, candidates.Count);
                for (int i = 0; i < evaluate; i++)
                {
                    var candidate = candidates[i];
                    float[] features = BuildCombatPositionLearningFeatures(target,
                        DecisionLearningAction.Bow, candidate.stand,
                        BowShotDistance(candidate.stand, target), false);
                    double learnedRisk = GetLearnedRiskPenalty(features, 2.5d);
                    if (tacticalBestFiringStand != null
                        && candidate.stand.DistanceTo(tacticalBestFiringStand) <= 0.1d)
                        tacticalBestFiringLearnedPenalty = learnedRisk;
                    candidates[i] = (candidate.stand,
                        candidate.baseScore + candidate.environmentPenalty + learnedRisk,
                        candidate.baseScore, candidate.environmentPenalty, learnedRisk,
                        candidate.environmentScored);
                }
                candidates.Sort((a, b) =>
                {
                    if (a.environmentScored != b.environmentScored)
                        return a.environmentScored ? -1 : 1;
                    return a.score.CompareTo(b.score);
                });
            }
            int sightlineChecks = 0;
            int pathChecks = 0;
            foreach (var candidate in candidates)
            {
                // Limitar raycasts y rutas A*: primero las posiciones mejor puntuadas.
                if (!HasClearShotFrom(candidate.stand, target))
                {
                    if (++sightlineChecks >= 192) break;
                    continue;
                }

                blockedCells.Clear();
                System.Func<Vec3d, bool> radiusFilter = guardCenter == null
                    ? null
                    : new System.Func<Vec3d, bool>(point => InsideGuardRadius(point, guardCenter));
                NavSearchStats stats = new NavSearchStats();
                List<PathStep> route = FindPath(current, candidate.stand, 0.9, MaxExpand, stats,
                    true, radiusFilter);
                if (route != null && route.Count > 0)
                {
                    firingRoute = route;
                    bool neuralChangedFiringStand = tacticalBestFiringStand != null
                        && candidate.stand.DistanceTo(tacticalBestFiringStand) > 0.75d
                        && tacticalBestFiringBaseScore + tacticalBestFiringLearnedPenalty
                            > candidate.baseScore + candidate.environmentPenalty + candidate.learnedPenalty + 0.01d;
                    if (neuralChangedFiringStand
                        && HasClearShotFrom(tacticalBestFiringStand, target))
                    {
                        // Confirmar que la alternativa geométrica/ambiental también tenía
                        // una ruta A* válida. Si no, el cambio fue por acceso físico y no
                        // por la puntuación neuronal.
                        blockedCells.Clear();
                        List<PathStep> tacticalRoute = FindPath(current, tacticalBestFiringStand,
                            0.9, MaxExpand, new NavSearchStats(), true, radiusFilter);
                        if (tacticalRoute != null && tacticalRoute.Count > 0)
                        {
                            GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Combat);
                            LogCd("neural-bow-position-" + target.EntityId, 8f,
                                "Decision Learning cambió la posición de tiro: la alternativa geométrica y ambiental también era transitable, pero tenía mayor riesgo aprendido");
                        }
                    }
                    LogCd("combat-bow-route-" + target.EntityId, 4f,
                        "posición de tiro accesible " + candidate.stand
                        + "; rango 3D=" + BowShotDistance(candidate.stand, target).ToString("0.0")
                        + "; penalización ambiental=" + candidate.environmentPenalty.ToString("0.00")
                        + "; riesgo neuronal=" + candidate.learnedPenalty.ToString("0.00")
                        + "; " + stats.Summary() + "; " + DescribeExplorationPath(route));
                    return candidate.stand;
                }
                LogCd("combat-bow-route-check-" + target.EntityId, 4f,
                    "posición de tiro sin ruta; " + stats.Summary());
                // Tres rutas no bastaban en terrenos irregulares: podían descartarse el
                // arco y pasar a melee aunque aún hubiera posiciones de tiro reales por
                // probar. Se amplía el presupuesto de forma acotada a cinco rutas A*.
                if (++pathChecks >= 5) break;
            }

            return null;
        }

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
            velocity = null;
            solvedFlightTicks = 0d;
            if (origin == null || targetPoint == null || launchSpeed <= 0.001) return false;

            // Reproduce la física pasiva de la flecha vanilla: primero arrastre y después
            // gravedad en cada paso. Resolver sin arrastre provoca que incluso los tiros
            // con precisión del 100% caigan cortos a distancias medias/largas.
            double gravityFactor = 0.75;
            double airDragFactor = 0.25;
            JsonObject[] behaviors = arrowType?.Server?.BehaviorsAsJsonObj;
            if (behaviors != null)
            {
                foreach (JsonObject behavior in behaviors)
                {
                    if (behavior["code"].AsString() != "passivephysics") continue;
                    gravityFactor = behavior["gravityFactor"].AsDouble(1.0);
                    JsonObject airDrag = behavior["airDragFactor"];
                    airDragFactor = airDrag.Exists
                        ? airDrag.AsDouble(1.0)
                        : behavior["airDragFallingFactor"].AsDouble(1.0);
                    break;
                }
            }

            double airDragValue = 1.0 - (1.0 - GlobalConstants.AirDragAlways) * airDragFactor;
            airDragValue = Math.Max(0.01, Math.Min(1.0, airDragValue));
            const double step = 0.1; // décimas de tick para resolver el tiempo de vuelo con precisión
            double dragStep = Math.Pow(airDragValue, 33.0 * step / 60.0);
            double gravityStep = GlobalConstants.GravityPerSecond * gravityFactor / 60.0 * step;

            double unitVelocity = 1.0;
            double gravityVelocity = 0.0;
            double distanceCoefficient = 0.0;
            double gravityOffset = 0.0;
            double previousError = double.NaN;
            double previousCoefficient = 0.0;
            double previousGravityOffset = 0.0;
            double previousTicks = 0.0;

            // Ventana amplia de simulación (30 s); no impone un radio de combate.
            // La viabilidad la determina la velocidad real del arco y la gravedad/arrastre
            // definidos por el proyectil, no una distancia fija en bloques.
            const int maxFlightSteps = 18000; // 0.1 tick por paso = 1800 ticks de juego
            for (int i = 1; i <= maxFlightSteps; i++)
            {
                unitVelocity *= dragStep;
                distanceCoefficient += unitVelocity * step;
                gravityVelocity = gravityVelocity * dragStep - gravityStep;
                gravityOffset += gravityVelocity * step;

                double ticks = i * step;
                double dx = targetPoint.X + targetMotion.X * ticks - origin.X;
                double dy = targetPoint.Y + targetMotion.Y * ticks - origin.Y;
                double dz = targetPoint.Z + targetMotion.Z * ticks - origin.Z;
                double horizontal = Math.Sqrt(dx * dx + dz * dz);
                if (horizontal < 0.0001 || distanceCoefficient < 0.0001) continue;

                double requiredHorizontalSpeed = horizontal / distanceCoefficient;
                double requiredVerticalSpeed = (dy - gravityOffset) / distanceCoefficient;
                double requiredSpeed = Math.Sqrt(requiredHorizontalSpeed * requiredHorizontalSpeed
                    + requiredVerticalSpeed * requiredVerticalSpeed);
                double error = requiredSpeed - launchSpeed;

                if (!double.IsNaN(previousError) && previousError > 0.0 && error <= 0.0)
                {
                    // Interpolar entre los dos pasos que encierran la velocidad de lanzamiento.
                    double denom = previousError - error;
                    double blend = denom <= 0.000001 ? 1.0 : previousError / denom;
                    blend = Math.Max(0.0, Math.Min(1.0, blend));
                    double solvedTicks = previousTicks + (ticks - previousTicks) * blend;
                    double solvedCoefficient = previousCoefficient
                        + (distanceCoefficient - previousCoefficient) * blend;
                    double solvedGravityOffset = previousGravityOffset
                        + (gravityOffset - previousGravityOffset) * blend;

                    dx = targetPoint.X + targetMotion.X * solvedTicks - origin.X;
                    dy = targetPoint.Y + targetMotion.Y * solvedTicks - origin.Y;
                    dz = targetPoint.Z + targetMotion.Z * solvedTicks - origin.Z;
                    horizontal = Math.Sqrt(dx * dx + dz * dz);
                    if (horizontal < 0.0001 || solvedCoefficient < 0.0001) return false;

                    double vx = dx / solvedCoefficient;
                    double vy = (dy - solvedGravityOffset) / solvedCoefficient;
                    double vz = dz / solvedCoefficient;
                    double actualSpeed = Math.Sqrt(vx * vx + vy * vy + vz * vz);
                    if (actualSpeed < 0.0001) return false;

                    // Normalizar el pequeño error de interpolación conservando el atributo
                    // bowDrawingStrength que usa ItemBow vanilla como velocidad inicial.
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

        double NextGaussian()
        {
            double u1 = Math.Max(1e-12, rand.NextDouble());
            double u2 = rand.NextDouble();
            return Math.Sqrt(-2d * Math.Log(u1)) * Math.Cos(2d * Math.PI * u2);
        }

        void FireArrow(ItemSlot bowSlot, ItemSlot arrowSlot, Entity target, double distance,
            BlockPos combatPathGuardCenter)
        {
            if (bowSlot?.Itemstack == null || arrowSlot?.Itemstack == null
                || target == null || !target.Alive)
            {
                CancelBowDraw();
                return;
            }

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
                RecordCombatLearningOutcome(DecisionLearningOutcome.PathUnavailable, target);
                CacheUnusableBowShot(target, combatPathGuardCenter,
                    "no existe la entidad de proyectil " + arrowEntityCode);
                CancelBowDraw();
                bowReloadTimer = BowReleaseCooldown;
                return;
            }

            Vec3d origin = entity.Pos.XYZ.Add(0, entity.LocalEyePos.Y, 0);
            Vec3d targetPoint = target.Pos.XYZ.Add(0, target.SelectionBox.Y2 * 0.55, 0);
            double launchSpeed = entity.Stats.GetBlended("bowDrawingStrength");
            if (launchSpeed <= 0.001) launchSpeed = 0.8;

            // Resolver la trayectoria con el arrastre y la gravedad del proyectil real.
            // No se aplica distancia máxima: si no existe solución física, no se consume
            // munición ni se fabrica un vector que ignore la caída vanilla.
            if (!TrySolveArrowVelocity(origin, targetPoint, target.Pos.Motion, launchSpeed,
                arrowType, out Vec3d velocity, out double solvedFlightTicks))
            {
                RecordCombatLearningOutcome(DecisionLearningOutcome.PathUnavailable, target);
                bool flying = IsFlyingCombatTarget(target);
                bool flyingMeleeReachable = !flying
                    || IsMeleeReachableCombatTarget(target, entity.Pos.XYZ.DistanceTo(target.Pos.XYZ));
                if (flying && !flyingMeleeReachable)
                {
                    CacheTemporarilyUnengageableCombatTarget(target, 6000L,
                        combatPathGuardCenter);
                    bowMeleeFallbackTargetEntityId = 0L;
                    CacheBowMeleeFallback(target, 6500L, combatPathGuardCenter,
                        holdWhenLineOfSight: true);
                    if (IsCurrentCombatTarget(target))
                        TraceCombatTargetLost("volador fuera del alcance melee y sin solución balística; aplazo el objetivo");
                    LogCd("combat-bow-ballistic-unavailable-" + target.EntityId, 8f,
                        "no existe una trayectoria balística viable con la física del proyectil contra el objetivo volador; no repetiré el disparo ni intentaré melee hasta revalidar");
                }
                else
                {
                    double bodyDistance = CombatMeleeBodyDistance(target,
                        entity.Pos.XYZ.DistanceTo(target.Pos.XYZ));
                    if (bodyDistance > CombatBowMeleeFallbackMaxDistance)
                    {
                        // Una trayectoria balística imposible no equivale a una ruta melee
                        // válida. La línea puede estar despejada y aun así no existir una
                        // solución física; aplazar por EntityId evita tensar el mismo arco
                        // cada ciclo y evita perseguir a un enemigo lejano con espada.
                        bowMeleeFallbackTargetEntityId = 0L;
                        CacheBowMeleeFallback(target, 6500L, combatPathGuardCenter, true);
                        if (IsCurrentCombatTarget(target))
                            TraceCombatTargetLost("sin solución balística y fuera del alcance melee razonable; aplazo el objetivo");
                        LogCd("combat-bow-ballistic-deferred-" + target.EntityId, 8f,
                            "no existe una trayectoria balística viable contra " + target.Code
                            + "; distancia corporal=" + bodyDistance.ToString("0.0")
                            + "; no lo perseguiré con melee ni repetiré el mismo tensado hasta reintentar");
                    }
                    else
                    {
                        bowMeleeFallbackTargetEntityId = target.EntityId;
                        CacheBowMeleeFallback(target, 6500L, combatPathGuardCenter, true);
                        LogCd("combat-bow-ballistic-melee-fallback-" + target.EntityId, 6f,
                            "el arco no puede alcanzar físicamente al objetivo cercano con su velocidad, caída y arrastre; mantengo melee mientras revalido A* y no repetiré el mismo tensado");
                    }
                }
                CancelBowDraw();
                bowReloadTimer = 0.35f;
                return;
            }

            Entity arrowEntity = sapi.World.ClassRegistry.CreateEntity(arrowType);
            IProjectile projectile = arrowEntity as IProjectile;
            if (arrowEntity == null || projectile == null)
            {
                RecordCombatLearningOutcome(DecisionLearningOutcome.PathUnavailable, target);
                CacheUnusableBowShot(target, combatPathGuardCenter,
                    "no se pudo crear el proyectil " + arrowEntityCode);
                CancelBowDraw();
                bowReloadTimer = BowReleaseCooldown;
                return;
            }

            // Captura el contexto exacto de este disparo antes de consumir la flecha.
            // La red ajusta solo la dispersión angular; no modifica la fuerza ni la física.
            bool clearShotAtLaunch = HasClearShotFrom(entity.Pos.XYZ, target);
            float[] aimFeatures = BuildBowAimLearningFeatures(target, entity.Pos.XYZ,
                origin.DistanceTo(targetPoint), clearShotAtLaunch, bowStack, arrowPreview);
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
            RegisterPendingBowAimShot(arrowEntity, target, aimFeatures,
                solvedFlightTicks, clearShotAtLaunch);
            // El arma sí ejecutó la acción táctica Bow; Aim queda pendiente hasta atribuir
            // el impacto de este proyectil exacto.
            RecordCombatLearningOutcome(DecisionLearningOutcome.Success, target);
            bowMeleeFallbackTargetEntityId = 0L;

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
                Log("disparo a " + target.Code + "; dispersión="
                    + (angularSpread * 57.2957795d).ToString("0.00") + "°; confianza de puntería="
                    + aimConfidence.ToString("0.00") + "; riesgo estimado=" + expectedAimRisk.ToString("0.00"));
            }
        }

        bool IsHostile(Entity e)
        {
            if (e == null || !e.Alive || e is EntityPlayer || e.Code == null) return false;

            // No clasificar entidades inanimadas como amenazas. Los proyectiles del
            // Bowtorn comparten el prefijo "bowtorn" con la criatura viva, por lo que
            // el filtro anterior los aceptaba como enemigos y podía dejar al guardia
            // persiguiendo/golpeando una flecha clavada en una pared. IsCreature es la
            // clasificación de la API (los proyectiles son inanimados); IProjectile
            // actúa además como exclusión explícita para cualquier implementación.
            if (!e.IsCreature || e is IProjectile) return false;

            // Lista unificada: reglas JSON (config/companionsmod-hostiles) + respaldo vanilla.
            return CompanionHostiles.IsHostileCode(e.Code)
                || comp?.IsRetaliatoryHostile(e) == true;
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
            bool recollectionDefense = comp?.IsHired == true
                && comp.Role == CompanionRole.Harvester
                && comp.Order == CompanionOrder.Work
                && comp.RecollectionCloseDefense;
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
            if (temporalStormSafetyActive && foe != null
                && foe.Pos.XYZ.DistanceTo(entity.Pos.XYZ) > stormLocalThreatDistance)
                foe = null;

            if (foe == null && temporalStormSafetyActive)
            {
                Entity owner = (sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer)?.Entity;
                if (owner != null && owner.Pos.Dimension == entity.Pos.Dimension
                    && entity.Pos.XYZ.DistanceTo(owner.Pos.XYZ) <= 30d)
                {
                    Entity ownerThreat = sapi.World.GetNearestEntity(owner.Pos.XYZ, 12f, 6f,
                        e => IsHostile(e) && (temporalStormSafetyActive || !ShouldIgnoreUndergroundHostileForWork(e)));
                    if (ownerThreat != null
                        && ownerThreat.Pos.XYZ.DistanceTo(entity.Pos.XYZ) <= stormLocalThreatDistance)
                        foe = ownerThreat;
                }
            }
            if (foe == null)
            {
                foe = sapi.World.GetNearestEntity(entity.Pos.XYZ, fleeDetectionRadius,
                    recollectionDefense ? 5f : 6f,
                    e => IsHostile(e) && (temporalStormSafetyActive || !ShouldIgnoreUndergroundHostileForWork(e)));
                if (temporalStormSafetyActive && foe != null
                    && foe.Pos.XYZ.DistanceTo(entity.Pos.XYZ) > stormLocalThreatDistance)
                    foe = null;
            }

            // Una vez interrumpido el trabajo por daño, no reanudarlo solo porque el
            // atacante original haya dejado de golpear o salido del radio genérico de huida.
            // Mantener defensa/retirada mientras quede cualquier hostil dentro del alcance.
            if (foe == null && (preserveWorkState || damageResponseFleeActive))
                foe = FindNearestHostileForDamageDefense();

            // El aprendizaje solo puede adelantar la detección de huida unos cuatro
            // bloques. Nunca reduce los radios originales ni altera la defensa cercana.
            if (foe == null && !recollectionDefense && !temporalStormSafetyActive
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
            if (temporalStormSafetyActive) temporalStormFleeThreat = foe;

            // Si la única amenaza registrada está lejos de nosotros, cancelar la huida
            // genérica y devolver el control al protocolo de tormenta para continuar
            // la ruta hacia el dueño. No conservar el destino de superficie anterior.
            if (temporalStormSafetyActive && foe == null)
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
                        "amenaza fuera del radio inmediato; reanudo el regreso al dueño durante la tormenta");
                return false;
            }
            bool localRetreatUnavailable = recollectionDefense && !temporalStormSafetyActive
                && recollectionDefenseRetreatUnavailableUntilMs > (sapi?.World?.ElapsedMilliseconds ?? 0L);
            if (recollectionDefense && !temporalStormSafetyActive
                && !recollectionDefenseFleeRequested && fleeTimer <= 0f
                && !localRetreatUnavailable && ShouldFleeRecollectionDefenseThreat(foe))
            {
                recollectionDefenseFleeRequested = true;
                recollectionDefenseFleeHoldTimer = Math.Max(recollectionDefenseFleeHoldTimer, 2.25f);
            }
            if (recollectionDefense && !temporalStormSafetyActive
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
                    if (temporalStormSafetyActive) temporalStormFleeThreat = null;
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
                // Ya no hay hostiles en el alcance efectivo: cerrar también cualquier
                // respuesta Combat que haya quedado pendiente y liberar la marca de
                // retirada táctica. Evita que el siguiente Tick vuelva a entrar en TryFight.
                damageResponseCombatActive = false;
                if (guardThreatRetreating)
                {
                    guardThreatRetreating = false;
                    guardThreatEntityId = 0L;
                    guardThreatEvaluationTargetEntityId = 0L;
                    guardThreatEvaluationCooldown = 0f;
                    cachedGuardThreatOutmatches = false;
                    cachedGuardThreatReason = null;
                }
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
                // Un Guardia puede retirarse por una decisión táctica sin que el
                // último evento haya sido daño. Combat y Flee comparten prioridad, así
                // que ambos casos necesitan la transferencia explícita del propietario.
                bool guardTacticalRetreat = comp.Role == CompanionRole.Guardian && guardThreatRetreating;
                bool transferred = (damageTriggeredResponse || guardTacticalRetreat)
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
                else
                {
                    CaptureGrassWorkReturnAfterFlee();
                    ResetJob();
                }
                fleeing = true;
                BeginSurvivalLearningObservation(DecisionLearningAction.Flee, foe);
                if (sleeping) WakeUp();
                SetHeld(null);
                Log("hostil detectado; huyo");
            }

            if (foe != null && (!navigating || foe.Pos.XYZ.DistanceTo(entity.Pos.XYZ) < 7))
            {
                if (recollectionDefense && !temporalStormSafetyActive)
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
                                // Sin una salida navegable, el Recolector vuelve a su defensa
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
            bool learnedSeparateSelection = HasDecisionLearningExperience(
                DecisionLearningDomain.Combat, DecisionLearningAction.Separate);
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

                    // Prefer the candidate that opens distance from the enemy without
                    // forcing a long detour or a change of floor. Antes de tener muestras
                    // balanceadas no construir vectores ni consultar el mapa por cada stand.
                    float[] learningFeatures = learnedSeparateSelection
                        ? BuildCombatPositionLearningFeatures(foe, DecisionLearningAction.Separate,
                            stand, threatDistance, true)
                        : null;
                    double baseScore = travelDistance * 0.65
                        - (threatDistance - currentThreatDistance) * 2.2
                        + Math.Abs(surface - position.Y) * 1.5;
                    double learnedPenalty = learnedSeparateSelection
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
                    foe, DecisionLearningAction.Separate, candidate.stand,
                    candidate.stand.DistanceTo(foe.Pos.XYZ), true);
                if (route == null || route.Count == 0)
                {
                    RecordDecisionOutcome(learningFeatures, DecisionLearningOutcome.PathUnavailable);
                    continue;
                }

                bool neuralReversedSeparationRanking = learnedSeparateSelection
                    && bestUnlearnedStand != null
                    && candidate.stand.DistanceTo(bestUnlearnedStand) > 0.75d
                    && bestUnlearnedPenalty - candidate.learnedPenalty
                        > candidate.baseScore - bestUnlearnedScore + 0.01d;
                if (neuralReversedSeparationRanking)
                {
                    // Confirmar que la alternativa geométrica original también tenía
                    // una ruta válida. Si no, el cambio fue consecuencia de A* y no de
                    // la puntuación neuronal.
                    List<PathStep> geometricRoute = FindPath(position, bestUnlearnedStand, 0.8, 1800);
                    if (geometricRoute != null && geometricRoute.Count > 0)
                    {
                        GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Combat);
                        LogCd("neural-separate-choice-" + foe.EntityId, 8f,
                            "Decision Learning cambió el punto de separación: descartó una alternativa geométrica también transitable por su mayor riesgo aprendido");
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
            Vec3d p = entity.Pos.XYZ;

            if (temporalStormSafetyActive)
            {
                IServerPlayer ownerPlayer = sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer;
                Entity owner = ownerPlayer?.Entity;
                if (owner != null && owner.Pos.Dimension == entity.Pos.Dimension)
                {
                    // Durante una tormenta, una retirada no puede enviar al NPC a la
                    // superficie. Si aún está lejos, la dirección segura es volver al
                    // propietario por la navegación compartida (incluidas escaleras).
                    double ownerDistance = p.DistanceTo(owner.Pos.XYZ);
                    if (ownerDistance > TemporalStormOwnerStopDistance + 0.35)
                    {
                        GoTo(owner.Pos.XYZ, RunSpeed, TemporalStormOwnerStopDistance, 0.65);
                        LogCd("storm-flee-return-owner", 8f,
                            "la amenaza me supera, pero durante la tormenta regreso al refugio del dueño en vez de huir hacia la superficie");
                        return;
                    }

                    // Si ya está junto al dueño, realiza solo una evasión corta dentro
                    // de su entorno. Conserva la altura del refugio: no usa el mapa de
                    // altura exterior ni crea un destino a 16 bloques de distancia.
                    double dx = p.X - foe.Pos.X;
                    double dz = p.Z - foe.Pos.Z;
                    double len = Math.Sqrt(dx * dx + dz * dz);
                    if (len < 0.1) { dx = 1; dz = 0; len = 1; }
                    const double localRetreatRadius = 2.5;
                    double targetX = owner.Pos.X + dx / len * localRetreatRadius;
                    double targetZ = owner.Pos.Z + dz / len * localRetreatRadius;
                    GoTo(new Vec3d(targetX, owner.Pos.Y, targetZ), FleeSpeed, 0.9f, 2.0);
                    LogCd("storm-flee-local-owner", 8f,
                        "me aparto unos pasos de la amenaza, pero permanezco dentro del refugio y cerca del dueño");
                    return;
                }

                // Sin dueño conectado en esta dimensión, intenta refugiarse en el hogar
                // o cama asignados, no en una altura exterior calculada desde la superficie.
                BlockPos fallback = comp.HomePos ?? comp.BedPos;
                if (fallback != null)
                {
                    if (temporalStormHomeStand == null && temporalStormHomeStandRetry <= 0f)
                    {
                        temporalStormHomeStand = FindStandNear(fallback, 4, true);
                        if (temporalStormHomeStand == null) temporalStormHomeStandRetry = 5f;
                    }
                    if (temporalStormHomeStand != null)
                    {
                        GoTo(temporalStormHomeStand, RunSpeed, 1.5f, 0.75);
                        LogCd("storm-flee-return-home", 10f,
                            "sin acceso al dueño; durante la tormenta regreso al punto de hogar asignado");
                    }
                    else
                    {
                        StopNav();
                        LogCd("storm-flee-home-no-access", 15f,
                            "no encuentro una ruta al hogar; permanezco aquí en vez de huir hacia la superficie");
                    }
                }
                else
                {
                    StopNav();
                    LogCd("storm-flee-no-safe-anchor", 15f,
                        "no tengo dueño ni hogar accesible; permanezco aquí y me defiendo de amenazas inmediatas");
                }
                return;
            }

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

        void TryHeal()
        {
            healedItemThisTick = false;
            var hb = entity.GetBehavior<EntityBehaviorHealth>();
            if (hb == null) return;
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
            if (hasHeal && comp?.IsHired == true && ownHealthFraction > HealthRetreatStart)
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
                if (comp?.IsHired == true
                    && coordinatedTaskOwner != AutonomyIntent.HealthRetreat
                    && coordinatedTaskOwner != AutonomyIntent.Sleep)
                {
                    // La curación puntual no desplaza combate/huida ni emergencias, pero
                    // obtiene permiso antes de consumir el objeto o modificar la salud.
                    if (!TaskCoordinatorTryClaim(AutonomyIntent.MedicalCare, "usar medicina disponible")) return;
                    claimedMedicalCare = true;
                }

                float before = hb.Health;
                string code = c.Code?.ToString();
                ApplyHeal(hb, amount);
                sl.TakeOut(1);
                sl.MarkDirty();
                if (isRescueMedicine) rescueMedicineUnits--;
                PlayOnce("eat", 1.0f);
                healCd = 2f; // sigue usando curaciones hasta llegar al 100 %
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
                if (np.Health > 0 && hb != null) ApplyHeal(hb, np.Health);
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
            float threshold = EntityBehaviorCompanion.MaxSaturation * 0.80f;
            if (!eating || satLocal < 0 || satLocal >= threshold || !HasFood()) return false;

            if (job != Job.None) ResetJob();
            else StopNav();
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
            if (job != Job.None) ResetJob();
            else StopNav();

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
                // La retirada médica interrumpe el combate como una transición real:
                // cancelar también el tensado/animación del arco, no solo el flag fighting.
                CancelBowDraw();
                fighting = false;
                fleeing = false;
                fleeTimer = 0;
                fleeThreatEntityId = 0;
                if (sleeping) WakeUp();
                bedTrip = false;
                bedFor = null;
                bedStand = null;
                bedPreparedPath = null;
                bedRetryTimer = 0;
                if (depositing)
                {
                    AbortDeposit();
                    depositing = false;
                    depSkipped.Clear();
                }
                if (job != Job.None) ResetJob();
                else StopNav();
                CompleteGuardInterest(false);
                guardWaypoint = null;
                guardWaypointInterest = null;
                guardWaypointPause = 0;
                guardReturning = false;
                healthRetreatFor = null;
                healthRetreatStand = null;
                healthRetreatRetry = 0;
                healthAwaitingMedicine = !healedItemThisTick && !HasHealingItem();
                Log("estoy herido (" + (fraction * 100f).ToString("0") + "%); interrumpo mi trabajo y regreso a descansar");
                if (healthAwaitingMedicine) Say("msg-hurt-stop-work", 90f);
            }

            if (!retreating) return false;
            // Una retirada que continúa después de un fallo de ruta vuelve a abrir una
            // observación; el resultado anterior ya quedó etiquetado por HandleStuck.
            BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalHealthRetreat);

            // Incluso durante una retirada médica, una amenaza cercana requiere
            // escapar antes de esperar comida o intentar llegar al refugio.
            Entity nearbyThreat = sapi.World.GetNearestEntity(entity.Pos.XYZ, 8f, 5f, e => IsHostile(e));
            if (nearbyThreat != null)
            {
                RunAwayFrom(nearbyThreat);
                return true;
            }

            if (hungerBlocked)
            {
                TickFoodBlocked();
                return true;
            }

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
                scanTimer = 0;
                idleCd = 0;
                roamCd = 0;
                Log("me he recuperado; vuelvo a mi trabajo o patrulla");
                if (comp?.IsHired == true && coordinatedTaskOwner == AutonomyIntent.HealthRetreat)
                    TaskCoordinatorComplete(AutonomyIntent.HealthRetreat, "recuperación médica completada");
                return false;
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

            // empieza a comer por debajo del 80 % y sigue hasta llenarse (no en pleno combate)
            if (!eating && satLocal < max * 0.80f) eating = true;
            if (eating && satLocal >= max * 0.80f) eating = false;

            // sin comida: cuanto más hambre, más insiste
            float hf = satLocal / max;
            if (!hungerBlocked && hf < 0.80f && !HasFood())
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

            // Sleep se puede volver a solicitar después del margen de defensa, pero
            // no debe quedar apilado para reanudarse justo al liberar Combat.
            coordinatedSuspendedTasks.Remove(AutonomyIntent.Sleep);
            if (coordinatedTaskOwner == AutonomyIntent.Sleep)
                TaskCoordinatorComplete(AutonomyIntent.Sleep, "combate o validación defensiva interrumpió el descanso");

            if (hadSleepState)
                LogCd("sleep-interrupted-by-combat", 8f,
                    "interrumpo el descanso y cancelo el viaje a la cama por una amenaza; volveré a evaluar el sueño cuando termine la defensa");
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
            sleepRestoredFromSave = true;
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
                return false;
            }

            BlockPos bed = comp.BedPos;
            if (bed == null)
            {
                if (sleeping) WakeUp();
                return false;
            }
            // La posición y la cama ya estaban guardadas juntas en el cierre anterior.
            // Mientras restauramos ese descanso no consultamos un chunk que puede estar
            // terminando de cargarse: GetBlock podría devolver un vacío temporal y borrar
            // erróneamente la asignación persistida.
            if (sleeping && sleepRestoredFromSave) return true;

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
                if (sleeping) WakeUp();
                comp.ClearBed();
                bedFor = null;
                bedStand = null;
                bedPreparedPath = null;
                bedTrip = false;
                bedRetryTimer = 0;
                Log("la posición asignada ya no contiene una cama válida; elimino la asignación");
                return false;
            }

            if (sleeping) return true;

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
                sleepRestoredFromSave = false;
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
            sleepRestoredFromSave = false;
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
            return comp.StoragePos != null && depositBlockedUntil <= 0
                && !storageNeedsAlternativeSearch;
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
            InventoryGeneric inv = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(inv);
            for (int i = 0; i < cap; i++)
            {
                ItemStack st = inv[CompanionGear.StorageStart + i].Itemstack;
                if (st != null && !CompanionGear.IsEquipmentLike(st)) return true;
            }
            return false;
        }

        /// <summary>
        /// Busca contenedores dentro de 40 bloques, independientemente del radio de tala/corte.
        /// No asigna por proximidad: comprueba permisos, capacidad potencial y una ruta A*
        /// hasta una cara cardinal que el NPC pueda ocupar e interactuar realmente.
        /// </summary>
        bool TrySelectNearbyStorageChest(bool forceDifferent, bool retainApproachRoute = true)
        {
            BlockPos current = comp.StoragePos;
            if (!forceDifferent && current != null) return false;
            if (sapi?.World == null || entity?.Pos == null) return false;

            long now = sapi.World.ElapsedMilliseconds;
            EnsureStorageCandidateCache(now);
            if (storageCandidateCache == null) return false;

            IBlockAccessor ba = sapi.World.BlockAccessor;
            Vec3d here = entity.Pos.XYZ;
            int currentBlockY = (int)Math.Floor(here.Y);
            const int maxRouteCandidates = 6;
            const int maxFaceChecksPerCandidate = 12;
            int checkedContainers = 0;
            int checkedPositions = 0;
            int rejectedAccess = 0;
            int rejectedPermissions = 0;
            bool selected = false;
            (BlockPos pos, bool empty, bool locked, int fitStacks, double distanceSq, string blockCode, int slots) bestCandidate = default;
            Vec3d bestStand = null;
            List<PathStep> bestRoute = null;
            double bestRouteCost = double.PositiveInfinity;

            // El escaneo espacial costoso ya se realizó al construir la caché. Aquí solo
            // avanzamos por candidatos físicos y volvemos a validar inventario/permisos.
            // Se conservan hasta seis comprobaciones A* por selección como en 0.12.51.
            while (storageCandidateCursor < storageCandidateCache.Count
                && checkedContainers < maxRouteCandidates)
            {
                var candidate = storageCandidateCache[storageCandidateCursor++];
                BlockPos pos = candidate.pos;
                checkedPositions++;
                if (pos == null || (current != null && current.Equals(pos))) continue;
                var positionKey = (pos.X, pos.Y, pos.Z);
                if (storageCandidateUsedThisScan.Contains(positionKey)
                    || IsStorageTemporarilyRejected(pos, now)) continue;
                double currentDx = (pos.X + 0.5) - here.X;
                double currentDy = (pos.Y + 0.5) - here.Y;
                double currentDz = (pos.Z + 0.5) - here.Z;
                if (currentDx * currentDx + currentDy * currentDy + currentDz * currentDz
                    > StorageSearchRadius * StorageSearchRadius
                    || Math.Abs(pos.Y - currentBlockY) > StorageSearchVerticalRange)
                    continue;

                if (!(ba.GetBlockEntity(pos) is IBlockEntityContainer container)
                    || container.Inventory == null)
                    continue;

                Block block = ba.GetBlock(pos);
                if (block == null || block.Id == 0) continue;

                if (!CanOwnerUseStorageClaim(pos, out _, out string permissionReason))
                {
                    rejectedPermissions++;
                    LogCd("storage-candidate-permission-" + pos, 30f,
                        "descarto el contenedor porque el propietario ya no tiene permiso de uso confirmado; pos="
                        + pos + "; motivo=" + (permissionReason ?? "permiso denegado"));
                    continue;
                }

                if (!ChestCanAcceptLoot(container.Inventory, out bool empty,
                    out int fitStacks, allowLockedPreview: true))
                    continue;

                // El inventario puede haber cambiado desde el barrido: los campos que
                // afectan a la prioridad se refrescan antes de decidir entre rutas.
                var refreshed = (pos: pos, empty: empty, locked: container.Inventory.PutLocked,
                    fitStacks: fitStacks, distanceSq: here.SquareDistanceTo(
                        pos.X + 0.5, pos.Y + 0.5, pos.Z + 0.5),
                    blockCode: block.Code?.ToString() ?? "bloque-desconocido",
                    slots: container.Inventory.Count);

                checkedContainers++;
                Vec3d stand = FindAccessibleChestStand(pos, maxFaceChecksPerCandidate,
                    out List<PathStep> confirmedRoute, out string accessReason);
                if (stand == null || confirmedRoute == null)
                {
                    rejectedAccess++;
                    RejectStoragePosition(pos,
                        "no confirmé una cara accesible mediante A*: " + (accessReason ?? "sin ruta"));
                    LogCd("storage-candidate-route-" + pos, 20f,
                        "descarto el contenedor detectado porque no confirmé una cara accesible con A*; pos="
                        + pos + "; bloque=" + refreshed.blockCode + "; motivo="
                        + (accessReason ?? "sin ruta") + "; origen=" + entity.Pos.XYZ);
                    continue;
                }

                double routeCost = ChestRouteCost(here, confirmedRoute);
                bool better = !selected;
                if (selected)
                {
                    if (refreshed.locked != bestCandidate.locked)
                        better = !refreshed.locked;
                    else if (refreshed.fitStacks != bestCandidate.fitStacks)
                        better = refreshed.fitStacks > bestCandidate.fitStacks;
                    else if (refreshed.empty != bestCandidate.empty)
                        better = refreshed.empty;
                    else if (routeCost < bestRouteCost - 0.01)
                        better = true;
                    else if (Math.Abs(routeCost - bestRouteCost) <= 0.01
                        && refreshed.distanceSq < bestCandidate.distanceSq)
                        better = true;
                }

                if (better)
                {
                    selected = true;
                    bestCandidate = refreshed;
                    bestStand = stand;
                    bestRoute = confirmedRoute;
                    bestRouteCost = routeCost;
                }
            }

            if (!selected)
            {
                if (storageCandidateCursor >= storageCandidateCache.Count)
                {
                    // La lista se agotó. Esperamos 30 s antes de volver a hacer el barrido
                    // volumétrico, sin perder la caché ni repetirlo cada tick.
                    storageCandidateNextRescanMs = now + 30000;
                    storageSearchTimer = Math.Max(storageSearchTimer, 30f);
                }
                else if (checkedContainers >= maxRouteCandidates)
                {
                    // Hay más candidatos físicos; avanzamos por el siguiente lote pronto,
                    // manteniendo el coste de A* acotado por llamada.
                    storageSearchTimer = storageSearchTimer > 0f
                        ? Math.Min(storageSearchTimer, 2f) : 2f;
                }

                if (checkedPositions > 0 || rejectedPermissions > 0 || rejectedAccess > 0)
                    LogCd("storage-no-accessible-candidate", 20f,
                        "caché de almacenamiento: posiciones revisadas=" + checkedPositions
                        + "; permisos rechazados=" + rejectedPermissions
                        + "; rutas rechazadas=" + rejectedAccess
                        + "; rutas probadas=" + checkedContainers
                        + "; cursor=" + storageCandidateCursor + "/" + storageCandidateCache.Count
                        + "; conservaré el botín y continuaré la búsqueda cuando corresponda");
                return false;
            }

            // El cofre elegido queda marcado como usado durante esta generación de caché.
            // Así la siguiente búsqueda puede volver al principio para recuperar las otras
            // posiciones físicas del lote sin volver a seleccionar el destino anterior.
            storageCandidateUsedThisScan.Add((bestCandidate.pos.X, bestCandidate.pos.Y, bestCandidate.pos.Z));
            storageCandidateCursor = 0;

            comp.SetStorage(bestCandidate.pos);
            lastStorageFor = bestCandidate.pos.Copy();
            rejectedStorageUntilMs.Remove((bestCandidate.pos.X, bestCandidate.pos.Y, bestCandidate.pos.Z));
            if (plantWorkCompletionDepositPending) plantWorkCompletionNeedsDifferentChest = false;
            autoDepositTimer = 0f;
            depositBlockedUntil = 0;
            depositFails = 0;
            // Una ruta calculada durante una preselección puede quedar obsoleta mientras
            // el NPC sigue trabajando. Solo conservarla si el depósito empieza ahora.
            if (retainApproachRoute)
            {
                depositFor = bestCandidate.pos.Copy();
                depositStand = bestStand;
                depositApproachPath = bestRoute;
                depositApproachOrigin = entity.Pos.XYZ.Clone();
            }
            else
            {
                depositFor = null;
                depositStand = null;
                depositApproachPath = null;
                depositApproachOrigin = null;
            }
            depositStandFailStreak = 0;
            storageNeedsAlternativeSearch = false;
            storageSearchTimer = 0f;
            depPhase = DepPhase.Approach;
            Log("cofre " + (bestCandidate.empty ? "vacío" : "con espacio")
                + " detectado y validado por ruta A*: " + bestCandidate.pos
                + "; bloque=" + bestCandidate.blockCode
                + "; ranuras=" + bestCandidate.slots
                + "; pilasCompatibles=" + bestCandidate.fitStacks
                + "; distancia=" + Math.Sqrt(bestCandidate.distanceSq).ToString("0.0")
                + "; cara=" + ChestFaceName(bestCandidate.pos, bestStand) + " " + bestStand
                + "; costeRuta=" + bestRouteCost.ToString("0.00")
                + "; pasos=" + bestRoute.Count
                + "; candidatosRuta=" + checkedContainers
                + "; cursorCache=" + storageCandidateCursor + "/" + storageCandidateCache.Count
                + "; cacheEdad=" + Math.Max(0, now - storageCandidateScanAtMs) + "ms"
                + "; rutaConservada=" + retainApproachRoute
                + "; PutLockedInicial=" + bestCandidate.locked);
            return true;
        }

        void EnsureStorageCandidateCache(long now)
        {
            int dimension = entity.Pos.Dimension;
            if (storageCandidateScanDimension != dimension)
            {
                rejectedStorageUntilMs.Clear();
                storageCandidateUsedThisScan.Clear();
                storageCandidateCache = null;
                storageCandidateScanOrigin = null;
                storageCandidateCursor = 0;
                storageCandidateScanDimension = dimension;
            }

            PruneRejectedStorage(now);
            bool moved = storageCandidateScanOrigin != null
                && (HorizontalDistanceSquared(entity.Pos.XYZ, storageCandidateScanOrigin) > 625.0
                    || Math.Abs((int)Math.Floor(entity.Pos.Y) - storageCandidateScanOrigin.Y) > StorageSearchVerticalRange);
            if (moved)
            {
                // Un fallo de ruta depende del punto de partida. Tras desplazar al NPC
                // más allá de la ventana cacheada, volvemos a probar las mismas posiciones
                // desde la nueva ubicación en vez de arrastrar rechazos del recorrido viejo.
                List<(int x, int y, int z)> routeRejects = null;
                foreach (var entry in rejectedStorageUntilMs)
                {
                    if (!entry.Value.routeDependent) continue;
                    if (routeRejects == null) routeRejects = new List<(int x, int y, int z)>();
                    routeRejects.Add(entry.Key);
                }
                if (routeRejects != null)
                    foreach (var key in routeRejects) rejectedStorageUntilMs.Remove(key);
            }
            bool expired = storageCandidateScanAtMs <= 0 || now - storageCandidateScanAtMs >= 60000;
            bool exhaustedAndReady = storageCandidateCache != null
                && storageCandidateCursor >= storageCandidateCache.Count
                && now >= storageCandidateNextRescanMs;
            bool needScan = storageCandidateCache == null || storageCandidateScanOrigin == null
                || moved || expired || exhaustedAndReady;
            if (needScan) BuildNearbyStorageCandidates(now);
        }

        void BuildNearbyStorageCandidates(long now)
        {
            IBlockAccessor ba = sapi.World.BlockAccessor;
            BlockPos origin = entity.Pos.AsBlockPos;
            Vec3d here = entity.Pos.XYZ;
            BlockPos probe = origin.Copy();
            var candidates = new List<(BlockPos pos, bool empty, bool locked, int fitStacks, double distanceSq, string blockCode, int slots)>();
            int permissionRejected = 0;

            PruneRejectedStorage(now);
            for (int dx = -StorageSearchRadius; dx <= StorageSearchRadius; dx++)
            for (int dz = -StorageSearchRadius; dz <= StorageSearchRadius; dz++)
            {
                int horizontalSq = dx * dx + dz * dz;
                if (horizontalSq > StorageSearchRadius * StorageSearchRadius) continue;
                for (int dy = -StorageSearchVerticalRange; dy <= StorageSearchVerticalRange; dy++)
                {
                    if (horizontalSq + dy * dy > StorageSearchRadius * StorageSearchRadius) continue;
                    BlockPos pos = probe;
                    pos.Set(origin.X + dx, origin.Y + dy, origin.Z + dz);
                    if (IsStorageTemporarilyRejected(pos, now)) continue;
                    if (!(ba.GetBlockEntity(pos) is IBlockEntityContainer container)
                        || container.Inventory == null) continue;
                    Block block = ba.GetBlock(pos);
                    if (block == null || block.Id == 0) continue;
                    if (!CanOwnerUseStorageClaim(pos, out _, out string permissionReason))
                    {
                        permissionRejected++;
                        LogCd("storage-candidate-permission-" + pos, 30f,
                            "descarto el contenedor porque el propietario no tiene permiso de uso confirmado; pos="
                            + pos + "; motivo=" + (permissionReason ?? "permiso denegado"));
                        continue;
                    }
                    if (!ChestCanAcceptLoot(container.Inventory, out bool empty,
                        out int fitStacks, allowLockedPreview: true)) continue;
                    double distanceSq = here.SquareDistanceTo(pos.X + 0.5, pos.Y + 0.5, pos.Z + 0.5);
                    candidates.Add((pos.Copy(), empty, container.Inventory.PutLocked, fitStacks,
                        distanceSq, block.Code?.ToString() ?? "bloque-desconocido", container.Inventory.Count));
                }
            }

            // Primero los inventarios con más capacidad potencial y no bloqueados; después
            // los vacíos y la distancia. No se agrupan por referencia de inventario: cada
            // bloque conserva su posición física y puede ofrecer una cara de acceso distinta.
            candidates.Sort((a, b) =>
            {
                if (a.locked != b.locked) return a.locked ? 1 : -1;
                if (a.fitStacks != b.fitStacks) return b.fitStacks.CompareTo(a.fitStacks);
                if (a.empty != b.empty) return a.empty ? -1 : 1;
                return a.distanceSq.CompareTo(b.distanceSq);
            });

            storageCandidateCache = candidates;
            storageCandidateCursor = 0;
            storageCandidateUsedThisScan.Clear();
            storageCandidateScanOrigin = origin.Copy();
            storageCandidateScanAtMs = now;
            storageCandidateNextRescanMs = now + 30000;
            storageCandidateScanDimension = entity.Pos.Dimension;
            LogCd("storage-cache-built", 30f,
                "actualicé la caché de almacenamiento: candidatos=" + candidates.Count
                + "; permisos rechazados=" + permissionRejected
                + "; origen=" + origin
                + "; radio=" + StorageSearchRadius
                + "; vertical=±" + StorageSearchVerticalRange
                + "; próxima exploración completa en 30 s si se agota (60 s por caducidad, o al moverse más de 25 bloques)");
        }

        // Los fallos de ruta se pueden volver a evaluar tras mover al NPC; los rechazos
        // de permiso/capacidad conservan su cooldown aunque cambie el punto de partida.
        void RejectStoragePosition(BlockPos pos, string reason, bool routeDependent = true)
        {
            if (pos == null || sapi?.World == null) return;
            long now = sapi.World.ElapsedMilliseconds;
            rejectedStorageUntilMs[(pos.X, pos.Y, pos.Z)] = (now + 120000, routeDependent);
            BlockPos assigned = comp?.StoragePos;
            if (assigned != null && assigned.Equals(pos))
                storageNeedsAlternativeSearch = true;
            LogCd("storage-reject-" + pos.X + "-" + pos.Y + "-" + pos.Z, 20f,
                "pospongo el cofre " + pos + " durante 120 s: " + (reason ?? "acceso no válido"));
        }

        bool IsStorageTemporarilyRejected(BlockPos pos, long now)
        {
            if (pos == null) return false;
            var key = (pos.X, pos.Y, pos.Z);
            if (!rejectedStorageUntilMs.TryGetValue(key, out var rejection)) return false;
            if (rejection.untilMs > now) return true;
            rejectedStorageUntilMs.Remove(key);
            return false;
        }

        void PruneRejectedStorage(long now)
        {
            if (rejectedStorageUntilMs.Count == 0) return;
            List<(int x, int y, int z)> expired = null;
            foreach (var entry in rejectedStorageUntilMs)
            {
                if (entry.Value.untilMs > now) continue;
                if (expired == null) expired = new List<(int x, int y, int z)>();
                expired.Add(entry.Key);
            }
            if (expired == null) return;
            foreach (var key in expired) rejectedStorageUntilMs.Remove(key);
        }

        static double HorizontalDistanceSquared(Vec3d point, BlockPos block)
        {
            if (point == null || block == null) return double.MaxValue;
            double dx = point.X - (block.X + 0.5);
            double dz = point.Z - (block.Z + 0.5);
            return dx * dx + dz * dz;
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
                    // No insistir cada cinco segundos en una posición que no podemos
                    // observar. Conservamos las coordenadas asignadas como respaldo,
                    // pero bloqueamos el depósito en ellas mientras buscamos otra opción.
                    storageNeedsAlternativeSearch = true;
                    depositBlockedUntil = 0f;
                    storageSearchTimer = 0f;
                    depositing = false;
                    LogCd("deposit-storage-unobserved", 15f,
                        "no puedo observar el cofre asignado; conservaré su posición como respaldo y buscaré otro contenedor cargado: "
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
                storageNeedsAlternativeSearch = false;
                depositing = false;
                depositBlockedUntil = 0f;
                if (TrySelectNearbyStorageChest(false))
                {
                    depositing = true;
                    return;
                }
                depositBlockedUntil = 15f;
                Say("msg-no-storage-chest-nearby", 120);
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
                    if (depositStand != null) depositStandFailStreak = 0;
                    else LogCd("deposit-stand-rejected", 10f,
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
                        "no encuentro una cara adyacente con ruta confirmada; probaré otro contenedor");
                    depositStandFailStreak++;
                    if (depositStandFailStreak <= 2 && TrySelectNearbyStorageChest(true))
                    {
                        depositing = true;
                        return;
                    }
                    depositStandFailStreak = 0;
                    depositBlockedUntil = 45f;
                    autoDepositTimer = 0f;
                    if (plantWorkCompletionDepositPending) plantWorkCompletionNeedsDifferentChest = true;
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
                                "la ruta anterior no terminó en la cara del contenedor y no pude validar otra; motivo="
                                + (retryReason ?? "sin motivo") + "; probaré otro candidato físico");
                            if (TrySelectNearbyStorageChest(true))
                            {
                                depositing = true;
                                return;
                            }
                            depositBlockedUntil = Math.Max(depositBlockedUntil, 20f);
                            depositing = false;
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
                        "el acceso real fue rechazado al llegar: " + (accessReason ?? "acceso denegado"),
                        routeDependent: false);
                    LogCd("deposit-final-access-rejected", 10f,
                        "la cara parecía válida durante la planificación, pero el acceso real fue rechazado al llegar; "
                        + "motivo=" + (accessReason ?? "acceso denegado")
                        + "; posición=" + entity.Pos.XYZ + "; cofre=" + chest);
                    if (TrySelectNearbyStorageChest(true))
                    {
                        depositing = true;
                        return;
                    }
                    depositBlockedUntil = Math.Max(depositBlockedUntil, 20f);
                    depositing = false;
                    return;
                }
                PlayOnce("placeblock", 0.9f);
                OpenLid(assignedContainer, chest);

                // La capacidad y los permisos se revisan otra vez después de abrir el
                // inventario (algunos contenedores actualizan PutLocked/retrieveOnly al
                // recibir Open). No iniciar una fase de transferencia si ningún objeto
                // puede entrar: buscar otro contenedor y conservar toda la carga.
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
                        "el inventario no aceptó los objetos después de abrir y volver a comprobar permisos/capacidad",
                        routeDependent: false);
                    LogCd("deposit-container-rejects-loot", 10f,
                        "el contenedor está físicamente accesible, pero no superó la validación final después de abrirlo; "
                        + "motivo=" + (modifyReason ?? "ningún slot acepta los objetos actuales")
                        + "; PutLocked=" + assignedContainer.Inventory.PutLocked
                        + "; TakeLocked=" + assignedContainer.Inventory.TakeLocked
                        + "; slots=" + assignedContainer.Inventory.Count
                        + "; propietarioConectado=" + (storageOwner != null)
                        + "; bloque=" + (sapi.World.BlockAccessor.GetBlock(chest)?.Code?.ToString() ?? "desconocido"));
                    if (TrySelectNearbyStorageChest(true))
                    {
                        depositing = true;
                        return;
                    }
                    depositBlockedUntil = Math.Max(depositBlockedUntil, 20f);
                    depositing = false;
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
            if (remainingLoot <= 0 && plantWorkCompletionDepositPending)
            {
                CompletePlantWorkCompletionAfterDeposit();
            }
            if (remainingLoot > 0)
            {
                // Si el contenedor no admite alguno de los objetos o se llenó, busca
                // otro contenedor. Los objetos nunca se eliminan ni se dejan en el suelo.
                if (TrySelectNearbyStorageChest(true))
                {
                    depositing = true;
                    autoDepositTimer = 0f;
                    return;
                }
                scanTimer = 10f;
                depositBlockedUntil = Math.Max(depositBlockedUntil, 20f);
                autoDepositTimer = 0f;
                if (plantWorkCompletionDepositPending) plantWorkCompletionNeedsDifferentChest = true;
                LogCd("deposit-leftovers", 20f,
                    "no encontré otro contenedor que acepte los objetos restantes; los conservo y volveré a buscar uno diferente");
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

        bool InsideGuardRadius(Vec3d pos, BlockPos center, double retentionGrace = 0d)
        {
            // El radio de Guardia es una esfera real: la distancia vertical también
            // cuenta, evitando que el puesto controle indefinidamente todos los pisos.
            // retentionGrace solo se usa para el enemigo que YA tiene Target Lock; nunca
            // amplía la adquisición de objetivos nuevos ni el alcance de trabajo/patrulla.
            double dx = pos.X - (center.X + 0.5);
            double dy = pos.Y - (center.Y + 0.5);
            double dz = pos.Z - (center.Z + 0.5);
            double radius = Math.Max(0d, comp.GuardianRadius) + Math.Max(0d, retentionGrace);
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

            // Excepción temporal específica del desollado: solo conserva esta tarea
            // después de validar cadáver y ruta. Al completarse, invalidarse o fallar,
            // ResetJob limpia el indicador y este retorno vuelve a ejecutarse.
            if (IsGuardSkinExcursionActive()
                && IsLootableCorpse(skinTarget)
                && entity.Pos.XYZ.DistanceTo(skinTarget.Pos.XYZ) <= 20.0)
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
            if (job == Job.Skin) { ResetJob(); SetHeld(null); }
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
        int FreeStorageSlots()
        {
            InventoryGeneric bag = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(bag), n = 0;
            for (int i = 0; i < cap; i++)
                if (bag[CompanionGear.StorageStart + i].Itemstack == null) n++;
            return n;
        }

        /// <summary>Guarda en la mochila (fusiona con pilas iguales) y devuelve lo que NO cupo.</summary>
        int AddToBag(ItemStack stack)
        {
            if (stack == null || stack.StackSize <= 0) return 0;
            InventoryGeneric bag = comp.GearInventory;
            int cap = CompanionGear.StorageCapacity(bag);
            ItemStack rest = stack.Clone();

            for (int i = 0; i < cap && rest.StackSize > 0; i++)
            {
                ItemSlot slot = bag[CompanionGear.StorageStart + i];
                if (slot.Itemstack == null || !slot.Itemstack.Equals(sapi.World, rest, GlobalConstants.IgnoredStackAttributes)) continue;
                int room = slot.Itemstack.Collectible.MaxStackSize - slot.Itemstack.StackSize;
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
                int n = Math.Min(rest.Collectible.MaxStackSize, rest.StackSize);
                slot.Itemstack = rest.Clone();
                slot.Itemstack.StackSize = n;
                rest.StackSize -= n;
                slot.MarkDirty();
            }
            return rest.StackSize;
        }

        /// <summary>
        /// Añade producción agrícola solo si la pila completa cabe en la mochila.
        /// A diferencia de AddCarry, nunca genera entidades de ítem en el suelo.
        /// </summary>

        /// <summary>Botín nuevo: lo que no cabe se deja en el suelo junto a él (nunca se vacía lo que ya lleva).</summary>
        void AddCarry(ItemStack stack)
        {
            int left = AddToBag(stack);
            if (left <= 0) return;
            ItemStack rest = stack.Clone();
            rest.StackSize = left;
            sapi.World.SpawnItemEntity(rest, entity.Pos.XYZ);
            Say("msg-bag-full", 120);
        }

        // =====================================================================
        // Objeto en la mano (se ve en el modelo) y orientación
        // =====================================================================
        void SetHeld(ItemStack stack)
        {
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

            return comp.Role == CompanionRole.Harvester
                && comp.Order == CompanionOrder.Work
                && comp.RecollectionCloseDefense;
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
            if (!comp.IsHired)
            {
                RestoreTemporaryCombatShield();
                combatShieldMissingWarned = false;
                SetOffhand(null, "acompañante no contratado");
                return;
            }

            bool shieldMode = fighting && !fleeing && !guardThreatRetreating
                && UsesCombatShieldMode();
            ItemSlot combatShield = shieldMode ? FindCombatShieldSlot() : null;
            if (shieldMode && combatShield == null && !combatShieldMissingWarned)
            {
                Say("msg-no-shield", 900f);
                combatShieldMissingWarned = true;
                Log("combate defensivo sin escudo: continúo con el arma normal; el escudo es opcional");
            }
            else if (!shieldMode)
            {
                combatShieldMissingWarned = false;
            }

            // El arco utiliza ambas manos durante el tensado y durante toda la
            // animación de retroceso bowhit. FireArrow inicia bowReloadTimer con la
            // misma duración que bowhit; mantener el offhand vacío durante ese margen
            // evita que la luz/escudo vuelva a mezclarse con la pose del disparo.
            if (bowDrawing || bowReloadTimer > 0f)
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
            double? goalHeightToleranceOverride = null, int pathExpansionLimit = 0)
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
                List<PathStep> route = FindPath(me, candidate.stand, pathTolerance,
                    pathExpansionLimit > 0 ? pathExpansionLimit : MaxExpand, null,
                    requireDifferentStartNodeAsGoal, null, goalHeightToleranceOverride);
                if (route != null)
                {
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
                // HandleStuck es el punto común de recuperación para los fallos de ruta
                // de todos los perfiles (incluidos los casos en que GoTo no pudo iniciar
                // A* y no llamó directamente a OnNavFail). Asociar el fallo al vector
                // Combat/Melee que eligió el stand; un objetivo desaparecido es solo
                // invalidación, nunca una etiqueta negativa de aprendizaje.
                if (combatLearningPendingFeatures != null
                    && combatLearningPendingAction == DecisionLearningAction.Melee
                    && !retreating && !fleeing && !guardThreatRetreating
                    && combatDiagnosticTargetEntityId != 0L
                    && combatLearningPendingTargetId == combatDiagnosticTargetEntityId)
                {
                    Entity failedCombatTarget = sapi?.World?.GetEntityById(combatDiagnosticTargetEntityId);
                    RecordCombatLearningOutcome(failedCombatTarget != null && failedCombatTarget.Alive
                        ? DecisionLearningOutcome.DecisionFailure
                        : DecisionLearningOutcome.TargetInvalidated, failedCombatTarget);
                    LogCd("combat-melee-approach-learning-failure-" + combatDiagnosticTargetEntityId,
                        10f, failedCombatTarget != null && failedCombatTarget.Alive
                            ? "el acercamiento melee no pudo completar su ruta; registro un fallo para la posición seleccionada"
                            : "el objetivo melee dejó de estar disponible durante el acercamiento; no lo entreno como fallo");
                }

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
            if (job == Job.Chop)
            {
                foreach (BlockPos p in logs) bad[p] = until;
            }
            else if (job == Job.Skin && skinTarget != null) RegisterCorpseAccessFailure(skinTarget);
            else if (retreating)
            {
                CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalHealthRetreat,
                    DecisionLearningOutcome.ExecutionFailure, 0.65f);
                healthRetreatStand = null;
                healthRetreatRetry = 4f;
                LogCd("health-route", 30f, "no pude llegar al refugio; buscaré otro acceso seguro");
            }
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
                    Log("no llego al cofre asignado; busco otro cofre cercano");
                    if (TrySelectNearbyStorageChest(true))
                    {
                        depositing = true;
                        depositFails = 0;
                        return;
                    }
                    depositBlockedUntil = 90f;
                    autoDepositTimer = 0f; // marca el reintento; la capacidad se revalida antes de iniciar
                    depositing = false;
                    depositFails = 0;
                    Say("msg-chest-unreachable", 120);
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
            ResetJob();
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
            // Si otra interrupción legítima cancela el recorrido acuático, limpiar sus
            // metadatos junto con la ruta compartida. WaterEscape permanece activo y
            // el coordinador puede solicitar una ruta nueva desde la posición real.
            if (waterEscapeRouteActive || waterExitSearchActive)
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
            ReleaseRescueClaim();
            ResetPlantWorkCompletionState();
            ClearGrassWorkReturnAfterFlee();
            recollectionDefenseFleeRequested = false;
            recollectionDefenseFleeHoldTimer = 0f;
            recollectionDefenseRetreatCooldown = 0f;
            recollectionDefenseRetreatUnavailableUntilMs = 0L;
            CancelBowDraw();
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
            guardCombatZoneNoPathGraceActive = false;
            guardCombatZoneNoPathSinceMs = 0L;
            guardCombatZoneRetryAtMs = 0L;
            combatSleepHoldTimer = 0f;
            retreating = false;
            healthRetreatFor = null;
            healthRetreatStand = null;
            healthRetreatRetry = 0;
            hungerBlocked = false;
            healthAwaitingMedicine = false;
            healedItemThisTick = false;
            fleeTimer = 0;
            CancelGuardVisit(false);
            guardVisitResumePatrol = false;
            guardVisitTimer = -1f;
            guardThreatRetreating = false;
            guardThreatEntityId = 0;
            bowMeleeFallbackTargetEntityId = 0;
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
