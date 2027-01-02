using System;
using System.Collections.Generic;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Navegación compartida del acompañante: A* sobre superficies observables, con validación de colisiones,
    /// espacio corporal, límites de chunks cargados, desniveles, escaleras, rampas, líquidos y accesos.
    /// Reevalúa el terreno en vivo y nunca interpreta una zona desconocida como aire transitable.
    /// </summary>
    public partial class CompanionWorker
    {
        enum BKind : byte { Normal, Ladder, Door, Trapdoor, Liquid, Stairs, Ramp }
        enum StepKind : byte { Walk, Door, ClimbUp, ClimbDown, Leap }
        enum NavLeapPhase : byte { None, AlignTakeoff, Airborne }

        public enum WaterRouteKind : byte { None, Wade, Swim, Exit, Mixed }

        // Percepción local: una muestra describe lo que el NPC puede pisar y atravesar
        // en una celda concreta. No representa el mundo entero; se vuelve a consultar
        // alrededor de cada ruta para reaccionar a puertas y bloques que cambian.
        struct TerrainSample
        {
            public bool Standable;
            public bool Ladder;
            public bool Door;
            public bool Liquid;
            public bool Supported;
            public bool Stairs;
            public bool Ramp;
            public double Surface;
            public double EdgeRisk;
            public BlockPos DoorPos;
        }

        struct WaterColumnSample
        {
            public bool Valid;
            public int TopY, Depth;
            public double FeetY;
        }

        struct PathStep
        {
            public Vec3d Target;
            public StepKind Kind;
            public BlockPos Door;
            // Los puntos de una curva necesitan precisión: el umbral normal de 0.7 bloques
            // haría que el seguidor los saltase sin recorrer realmente el giro.
            public bool Precise;
            // Los pasos acuáticos usan el mismo seguidor A*; el indicador solo ajusta
            // animación/ascenso y nunca crea un controlador de movimiento independiente.
            public bool Water;
            public int WaterDepth;
            public bool WaterAscend;
            // Cada waypoint de la salida registra la transición que lo produjo,
            // incluso el último paso agua->tierra, para atribuir resultados a la red.
            public bool WaterTransition;
            public int WaterFromDepth;
            public Vec3d WaterFromPosition;
            public bool WaterShoreExit;
            // Metadatos de salto producidos por la arista A*: punto exacto de despegue
            // y geometría observada del hueco.
            public Vec3d LeapFrom;
            public int LeapDirectionX, LeapDirectionZ, LeapGapCells;
        }

        struct Edge
        {
            public int X, Y, Z;
            public double Surface, Cost;
            public StepKind Kind;
            public BlockPos Door;
            public bool Ladder;
            public bool SurfaceConnector;
            // Metadatos de la misma arista para transiciones tierra/agua.
            // No cambia el ejecutor: solo acompaña el nodo dentro del A* compartido.
            public bool Water, WaterAscend;
            public int WaterDepth;
        }

        sealed class NodeRec
        {
            public int X, Y, Z;
            public double G, F, Surface;
            public NodeRec Parent;
            public StepKind Kind;
            public BlockPos Door;
            public bool Ladder, SurfaceConnector, Closed;
            public bool Water, WaterAscend;
            public int WaterDepth;
        }

        sealed class NavSearchStats
        {
            public int StartChecked, StartValid, StartUnstandable, StartUnsupported, StartLiquid;
            public int Expanded, PeakOpen, Neighbors, WalkEdges, BlockedEdges, ClimbProbes, ClimbUpEdges, ClimbDownEdges;
            public int RejectUnstandable, RejectUnsupported, RejectLiquid, RejectStepUp, RejectDrop;
            public int RejectHeadroom, RejectDropColumn, RejectDiagonalBody, RejectDiagonalSupport;
            public int ClimbRejectUnloaded, ClimbRejectNoConnector, ClimbRejectLiquid, ClimbRejectBlocked;
            public int LadderNodesExpanded, StartGoalRejected;
            public int LeapGapColumns, LeapEdges, LeapRejectTrajectory, LeapRejectLanding,
                LeapRejectUnloaded, LeapRejectBlocked, LeapRejectWall;
            public string StartNode = "-", GoalNode = "-", ClosestNode = "-", Outcome = "pending";
            public double ClosestHeuristic = double.MaxValue;

            public string Summary()
            {
                return "resultado=" + Outcome
                    + "; inicio=" + StartNode
                    + "; nodosInicio=" + StartChecked + "/validos:" + StartValid
                    + "; inicioRechazado[sinApoyo=" + StartUnstandable + ",sinSoporte=" + StartUnsupported + ",liquido=" + StartLiquid + "]"
                    + "; expandidos=" + Expanded + "; picoAbiertos=" + PeakOpen
                    + "; cercanos=" + ClosestNode + "; h=" + (ClosestHeuristic == double.MaxValue ? "-" : ClosestHeuristic.ToString("0.00"))
                    + "; aristas[caminar=" + WalkEdges + ",bloqueadas=" + BlockedEdges + ",escaleraArriba=" + ClimbUpEdges + ",escaleraAbajo=" + ClimbDownEdges + ",nodosEscalera=" + LadderNodesExpanded + ",sondas=" + ClimbProbes + "]"
                    + "; rechazos[sinApoyo=" + RejectUnstandable + ",sinSoporte=" + RejectUnsupported + ",liquido=" + RejectLiquid
                    + ",subida=" + RejectStepUp + ",caida=" + RejectDrop + ",altura=" + RejectHeadroom
                    + ",columna=" + RejectDropColumn + ",diagonalCuerpo=" + RejectDiagonalBody + ",diagonalSoporte=" + RejectDiagonalSupport + "]"
                    + "; escaleraRechazada[sinChunk=" + ClimbRejectUnloaded + ",sinConector=" + ClimbRejectNoConnector
                    + ",liquido=" + ClimbRejectLiquid + ",bloqueo=" + ClimbRejectBlocked + "]"
                    + "; salto[columnasHueco=" + LeapGapColumns + ",aristas=" + LeapEdges
                    + ",rechazo[trayectoria=" + LeapRejectTrajectory
                    + ",aterrizaje=" + LeapRejectLanding + ",sinChunk=" + LeapRejectUnloaded
                    + ",muro=" + LeapRejectWall + ",bloqueado=" + LeapRejectBlocked + "]]"
                    + "; inicioRechazadoComoDestino=" + StartGoalRejected
                    + "; destino=" + GoalNode;
            }
        }

        // Estado A* compartido por módulos que deben repartir el trabajo entre ticks.
        // Se usa tanto en corte vegetal como en retirada táctica/médica del Guardia; las rutas
        // resultantes se ejecutan con el mismo FollowPath/DoWalkStep que el A* síncrono.
        sealed class IncrementalPathSearchState
        {
            public readonly Dictionary<(int x, int y, int z), NodeRec> All =
                new Dictionary<(int x, int y, int z), NodeRec>();
            public readonly PriorityQueue<NodeRec, double> Open =
                new PriorityQueue<NodeRec, double>();
            public readonly List<Edge> Edges = new List<Edge>(32);
            public Vec3d Destination;
            public double Tolerance;
            public double GoalHeightTolerance = 1.25d;
            public double LearningPenalty = 0.35d;
            public bool RespectBlockedCells;
            public System.Func<Vec3d, bool> NodeFilter;
            public bool RequireDifferentStartNodeAsGoal;
            // Para una emergencia de salida, cualquier nodo terrestre puede ser meta.
            // Se usa el mismo A*, su misma cola y su presupuesto global; h=0 es la
            // heurística admisible para el objetivo múltiple "primera orilla segura".
            public System.Func<NodeRec, bool> GoalPredicate;
            public bool UseZeroHeuristic;
            public bool DestinationIsWater;
            public HashSet<(int, int, int)> BlockedCellsSnapshot;
            public int Expanded;
            // Incluye entradas obsoletas extraídas de Open: también consumen CPU y deben
            // descontarse del presupuesto del tick aunque no lleguen a expandirse.
            public int LastDequeued;
            public bool Completed;
            public NavigationLearningSearchCache Learning = new NavigationLearningSearchCache();
        }

        sealed class LocalThreatRetreatCandidate
        {
            public Vec3d Stand;
            public float[] Features;
            public double BaseScore;
            public double LearnedPenalty;
            public double Score;
            public double Angle;
        }

        enum CombatPositionSearchMode : byte
        {
            Melee,
            Bow,
            Stone
        }

        enum CombatPositionSearchStatus : byte
        {
            Pending,
            Found,
            Failed
        }

        sealed class CombatPositionSearchCandidate
        {
            public Vec3d Stand;
            public double Score;
            public double BodyGap;
            public double BaseScore;
            public double LearnedPenalty;
        }

        sealed class CombatPositionSearchState
        {
            public long TargetEntityId;
            public int TargetDimension;
            public CombatPositionSearchMode Mode;
            public bool FlyingTarget;
            public Vec3d TargetPosition;
            public Vec3d Origin;
            public bool RadiusConstrained;
            public int RadiusX, RadiusY, RadiusZ;
            public float GuardRadius;
            public Vec3d LocalCenter;
            public double LocalRadius;
            public readonly List<CombatPositionSearchCandidate> Candidates =
                new List<CombatPositionSearchCandidate>();
            public int CandidateIndex;
            public int TotalExpanded;
            public int CandidateExpansionLimit;
            public int TotalExpansionLimit;
            public bool SearchIncomplete;
            public IncrementalPathSearchState ActivePath;
            // La elección neuronal de arco conserva la comparación geométrica, pero
            // valida esa alternativa con el mismo A* incremental antes de registrar
            // NoteDecisionChanged. Nunca inicia un segundo A* síncrono.
            public Vec3d GeometricBestBowStand;
            public double GeometricBestBowBaseScore = double.MaxValue;
            public double GeometricBestBowPenalty;
            public double MinimumBowShotRange;
            public bool HasBowDecisionLearning;
            public bool ValidatingGeometricBowAlternative;
            public int PendingBowCandidateIndex = -1;
            public Vec3d PendingBowStand;
            public List<PathStep> PendingBowRoute;
            public long StartedAtMs;
        }

        sealed class LocalThreatRetreatSearchState
        {
            public long ThreatEntityId;
            public Vec3d ThreatPosition;
            public readonly List<LocalThreatRetreatCandidate> Candidates =
                new List<LocalThreatRetreatCandidate>(3);
            public int CandidateIndex;
            public int TotalExpanded;
            public IncrementalPathSearchState ActivePath;
            public long StartedAtMs;
            public Vec3d Origin;
            public bool LearnedSelection;
        }

        const int LocalThreatRetreatExpansionsPerTick = 250;
        // Hasta tres destinos direccionales comparten el mismo techo total; 10k no
        // se concede por candidato. El presupuesto por tick permanece separado.
        const int LocalThreatRetreatCandidateMaxExpansions = 3300;
        const int LocalThreatRetreatTotalMaxExpansions = 10000;
        const int LocalThreatRetreatMaxCandidates = 3;

        // Los A* síncronos conservan su techo histórico; el motor incremental puede
        // continuar hasta 10.000 expansiones distribuidas entre varios ticks.
        const int MaxExpand = 7000;
        const int MaxIncrementalPathExpansions = 10000;
        const int IncrementalPathExpansionsPerTickShared = 250;
        long incrementalPathBudgetTickMs = long.MinValue;
        int incrementalPathBudgetRemaining;
        CombatPositionSearchState combatPositionSearch;
        const int WaterTraversalSearchRadius = 48;
        const float WaterExitRetrySeconds = 2.5f;
        const float WaterExitRetryMaxSeconds = 15f;
        const double CompanionBodyHeight = 1.85;

        bool waterEscapeRouteActive;
        bool waterEscapeSearchActive;
        long waterWaypointValidationAtMs;
        // Un destino explícitamente acuático es una intención válida incluso después
        // de completar el último waypoint; no debe convertirse en WaterEscape por estar mojado.
        bool plannedWaterDestinationActive;
        float waterEscapeRetryTimer;
        float waterAscendPulseCooldown;
        int waterExitFailureStreak;
        Vec3d waterExitLastFailurePos;
        // WaterEscape no mantiene un segundo buscador: esta instancia usa el mismo
        // Expand(), NodeRec, cola incremental, caché neuronal y presupuesto 250/tick.
        readonly IncrementalPathSearchState waterEscapePathSearch = new IncrementalPathSearchState();
        // Pequeña gracia para completar físicamente la salida de una ruta mixta antes
        // de que los flags vanilla de líquido terminen de actualizarse.
        long plannedWaterTraversalGraceUntilMs;
        WaterRouteKind waterRouteKind;

        public WaterRouteKind CurrentWaterRoute => waterRouteKind;
        // Las bajadas de dos y tres bloques son aristas normales solo cuando toda la
        // columna de caída está cargada y libre y el destino tiene apoyo sólido.
        static readonly int[] DyOrder = { 0, 1, -1, -2, -3 };
        const double WalkMaxSafeDrop = 3.0;
        static readonly (int X, int Z)[] WaterTraversalDirections =
            { (1, 0), (-1, 0), (0, 1), (0, -1) };

        // ---- estado de la ruta ----
        List<PathStep> path;
        int pathIdx, replans, pathFailStreak;
        bool stepStarted, stepStuck, stepJumpTriggered, stepWalkJumpRetried, lastPlanNoStart;
        // Estado de la transición de salto físico 3D (StepKind.Leap) en ejecución.
        bool leapJumped, leapLeftGround, leapAlignCommanded;
        NavLeapPhase leapPhase;
        float leapTimer;
        // Velocidad calculada para que el movimiento físico siga el arco que A* validó.
        // Pos.Motion usa unidades de bloques por 1/60 s; se mantiene X/Z durante el vuelo
        // porque el control direccional aéreo de las entidades es deliberadamente débil.
        double leapDirectionUnitX, leapDirectionUnitZ, leapLaunchSpeed, leapFlightSeconds;
        double leapPhysicsFrameTime, leapAirDragRetention, leapGroundDragRetention;
        // Follow no persigue la coordenada vertical instantánea del dueño (que cambia
        // mientras salta o cae): resuelve una superficie transitable cercana y la
        // actualiza con una cadencia corta para no recalcular A* por cada fotograma.
        long followGroundTargetSampleMs;
        Vec3d followGroundTarget, followGroundOwnerSample;
        readonly HashSet<(int, int, int, int, int, int)> blockedLeapEdges = new HashSet<(int, int, int, int, int, int)>();
        // Si el Guardia ya inició una secuencia de escalera durante el combate,
        // se conserva hasta alcanzar el siguiente paso horizontal de salida.
        // No se comparte con Escolta, otros roles ni navegación fuera de Guardia.
        bool guardCombatClimbTransition;
        LocalThreatRetreatSearchState guardThreatRetreatSearch;
        // La retirada médica conserva su propio A* local para que no se mezcle con
        // la maniobra táctica de Guardian ni con la ruta hacia cama/hogar.
        LocalThreatRetreatSearchState healthThreatRetreatSearch;
        float doorWait, stepProg, stepNoProgress;
        double stepProgDistance = double.PositiveInfinity;
        Vec3d stepProgPos;
        // StartNode puede fallar temporalmente si el NPC queda entre apoyos, en un
        // desnivel o durante una transición de salto/escalera. No dejar el trabajo
        // activo indefinidamente: espaciar intentos y acabar notificando un fallo.
        int navStartFailCount;
        float navStartRetryTimer;
        Vec3d navStartFailedTarget;
        Vec3d noPathTarget;
        long noPathUntilMs;
        int guardNavDiagPathIdx = -1;
        float guardNavDiagElapsed;
        readonly HashSet<(int, int, int)> blockedCells = new HashSet<(int, int, int)>();

        // ---- lectura rápida del mundo ----
        readonly Dictionary<int, BKind> kindCache = new Dictionary<int, BKind>();
        readonly Dictionary<(int, int, int), double> topAtCache = new Dictionary<(int, int, int), double>();
        readonly Dictionary<(int, int, int), TerrainSample> terrainCache = new Dictionary<(int, int, int), TerrainSample>();
        readonly Dictionary<(int, int, int), bool> loadedCellCache = new Dictionary<(int, int, int), bool>();
        // Cachés de agua válidas durante la preparación/búsqueda del tick. Evitan
        // consultar repetidamente ambas capas de bloques para cada vecino A*.
        readonly Dictionary<(int, int, int), Block> liquidCellCache = new Dictionary<(int, int, int), Block>();
        readonly Dictionary<(int, int, int), bool> safeWaterCellCache = new Dictionary<(int, int, int), bool>();
        readonly Dictionary<(int, int, int, int), WaterColumnSample> waterColumnCache =
            new Dictionary<(int, int, int, int), WaterColumnSample>();
        // Caché local, válida solo durante el cálculo A* actual, de caídas profundas
        // cuya superficie de aterrizaje conserva una salida terrestre próxima.
        readonly Dictionary<(int, int, int, int), bool> safeDropExitCache =
            new Dictionary<(int, int, int, int), bool>();
        readonly BlockPos tmp = new BlockPos(0, 0, 0);
        int navDimension;
        IBlockAccessor navBa;
        readonly Dictionary<(int, int, int), bool> multiDoorCache = new Dictionary<(int, int, int), bool>();
        float doorCloseCd;
        bool doorOpenCommandSent;
        // Reintentos de cierre: no retirar una puerta de la lista solo porque
        // la API aceptó la orden; se conserva hasta observar el estado cerrado.
        readonly Dictionary<(int, int, int), long> doorCloseLastAttempt = new Dictionary<(int, int, int), long>();
        readonly List<(BlockPos pos, long time)> openedNormalDoors = new List<(BlockPos pos, long time)>();
        readonly Dictionary<(int, int, int), long> normalDoorCloseLastAttempt = new Dictionary<(int, int, int), long>();

        bool IsGuardExplorationNavigation()
        {
            // La exploración conserva guardWaypoint mientras otras tareas del
            // coordinador la suspenden. No clasificar esas rutas como exploración:
            // CorpseSalvage usa su propia comprobación de llegada al punto de apoyo;
            // si el Guardia todavía está fuera del margen físico, IsGuardSkinNavigation
            // aplica por separado la protección contra aceptar el nodo inicial como meta.
            bool guardOwnsNavigation = coordinatedTaskOwner == AutonomyIntent.GuardPatrol
                || coordinatedTaskOwner == AutonomyIntent.GuardVisit
                || coordinatedTaskOwner == AutonomyIntent.GuardReturn;

            return comp != null
                && comp.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Guard
                && comp.Order == CompanionOrder.Work
                && guardExploreActive
                && guardWaypoint != null
                && guardOwnsNavigation;
        }

        bool IsGuardCombatNavigation()
        {
            return fighting && comp != null
                && comp.Role == CompanionRole.Guardian
                && comp.GuardianMode == CompanionGuardianMode.Guard
                && comp.Order == CompanionOrder.Work;
        }

        // El desollado del Guardia tiene navegación propia hacia un punto de apoyo
        // previamente validado. Debe usar las mismas garantías contra rutas vacías
        // que patrulla/combate, sin convertir CorpseSalvage en navegación de combate.
        bool IsGuardSkinNavigation()
        {
            return IsGuardWorkProfile() && job == Job.Skin && skinStand != null;
        }

        bool IsGuardNavigationDiagnostic()
        {
            return IsGuardExplorationNavigation() || IsGuardCombatNavigation() || IsGuardSkinNavigation();
        }

        System.Func<Vec3d, bool> GetGuardCombatPathFilter()
        {
            // Combinar los límites espaciales reales del combate actual. Guardia puede
            // tener un radio fijo de patrulla; tormenta y Escolta añaden una burbuja local
            // alrededor del dueño. Un filtro debe respetar ambos cuando coexisten.
            BlockPos guardCenter = IsGuardCombatNavigation() && !IsGuardSkinExcursionActive()
                ? (combatNavigationGuardContextKnown ? combatNavigationGuardCenter : PatrolCenter())
                : null;
            Vec3d localCenter = combatNavigationLocalContextKnown
                ? combatNavigationLocalCenter : null;
            double localRadius = combatNavigationLocalContextKnown
                ? combatNavigationLocalRadius : 0d;
            if (guardCenter == null && (localCenter == null || localRadius <= 0d)) return null;
            return point => (guardCenter == null || InsideGuardRadius(point, guardCenter))
                && (localCenter == null || localRadius <= 0d
                    || point.DistanceTo(localCenter) <= localRadius);
        }

        static string DescribePathStep(PathStep step)
        {
            if (step.Kind == StepKind.Leap)
                return "Leap(hueco=" + step.LeapGapCells + ",distancia=" + (step.LeapGapCells + 1)
                    + ",desde=" + step.LeapFrom + ",hasta=" + step.Target + ")";
            return step.Kind + "@" + step.Target;
        }

        string DescribeExplorationPath(List<PathStep> steps)
        {
            if (steps == null) return "sin-pasos";
            int walk = 0, doors = 0, up = 0, down = 0, leaps = 0;
            for (int i = 0; i < steps.Count; i++)
            {
                switch (steps[i].Kind)
                {
                    case StepKind.Walk: walk++; break;
                    case StepKind.Door: doors++; break;
                    case StepKind.ClimbUp: up++; break;
                    case StepKind.ClimbDown: down++; break;
                    case StepKind.Leap: leaps++; break;
                }
            }
            var sample = new List<string>(Math.Min(8, steps.Count));
            for (int i = 0; i < steps.Count && i < 8; i++) sample.Add(i + ":" + DescribePathStep(steps[i]));
            return "pasos=" + steps.Count + "[caminar=" + walk + ",puertas=" + doors + ",subir=" + up + ",bajar=" + down + ",saltos=" + leaps
                + "]; primeros=" + (sample.Count == 0 ? "-" : string.Join(" | ", sample));
        }

        void PrepNav()
        {
            navBa = sapi.World.BlockAccessor;
            navDimension = entity?.Pos?.Dimension ?? 0;
            tmp.dimension = navDimension;
            topAtCache.Clear();
            terrainCache.Clear();
            loadedCellCache.Clear();
            liquidCellCache.Clear();
            safeWaterCellCache.Clear();
            waterColumnCache.Clear();
            safeDropExitCache.Clear();
            multiDoorCache.Clear();
        }

        // =====================================================================
        // API usada por el resto del worker
        // =====================================================================
        void GoTo(Vec3d target, float speed, float stopDist, double retarget = 1.0, bool keepMode = false, bool combatPrecision = false)
        {
            guardThreatRetreatSearch = null;
            healthThreatRetreatSearch = null;
            if (ShouldPreserveGuardCombatClimbTransition())
            {
                LogCd("guard-combat-climb-retarget-deferred", 2f,
                    "conservo la secuencia de escalera del Guardia; aplazo el nuevo destino hasta salir a la plataforma");
                return;
            }

            // Si cambió el destino, los fallos de apoyo del objetivo anterior ya no aplican.
            if (navStartFailedTarget != null && navStartFailedTarget.DistanceTo(target) >= Math.Max(0.5, retarget))
                ClearStartNodeRetry();

            if (navigating && navTarget != null && navTarget.DistanceTo(target) < retarget)
            {
                // Una aproximación de combate puede conservar el mismo destino, pero
                // necesitar un margen final menor tras revalidar la línea de golpe.
                if (combatPrecision)
                {
                    navCombatPrecision = true;
                    navStop = Math.Min(navStop, stopDist);
                }
                return;
            }

            // Un destino distinto reemplaza la retirada anterior; repetir la misma orden
            // durante el seguimiento no debe borrar su muestra pendiente.
            ClearCombatRetreatLearningPending();
            if (navStartFailedTarget != null && navStartFailedTarget.DistanceTo(target) < Math.Max(0.5, retarget)
                && navStartRetryTimer > 0f) return;

            // En los trabajos vegetales y en Follow, los objetivos cambian mientras
            // el NPC busca un rodeo. Un bloqueo cercano no debe congelar la orden ni
            // suprimir los nuevos destinos que pueden conducir a otra entrada.
            bool followOrder = comp != null && comp.IsHired
                && comp.Order == CompanionOrder.Follow && !directMode;
            double noPathSuppressionRadius = job == Job.HarvestGrass || followOrder ? 0.75 : 3.0;
            if (!directMode && noPathTarget != null && noPathTarget.DistanceTo(target) < noPathSuppressionRadius
                && sapi.World.ElapsedMilliseconds < noPathUntilMs)
            {
                navigating = false;
                return;
            }

            tai.PathTraverser.Stop();
            if (!keepMode) directMode = false;
            stuck = false;
            failRequested = false;
            navTarget = target.Clone();
            navSpeed = speed;
            navStop = stopDist;
            navigating = true;
            navAge = 0; progTimer = 0; noProgress = 0;
            progPos = entity.Pos.XYZ;
            ClearPathState();
            navCombatPrecision = combatPrecision;
            replans = 0;
            blockedCells.Clear();
            blockedLeapEdges.Clear();

            if (directMode)
            {
                plannedWaterDestinationActive = false;
                plannedWaterTraversalGraceUntilMs = 0L;
                Action reached = () =>
                {
                    navigating = false;
                    RecordCombatRetreatLearningOutcome(DecisionLearningOutcome.Success);
                    StopWalkAnim();
                };
                Action fail = () =>
                {
                    failRequested = true;
                    RecordCombatRetreatLearningOutcome(DecisionLearningOutcome.ExecutionFailure);
                };
                tai.PathTraverser.WalkTowards(target, speed, stopDist, reached, fail);
                StartWalkAnim(speed >= 0.045f ? "sprint" : "walk");
                return;
            }

            if (!PlanPath("inicio"))
            {
                plannedWaterDestinationActive = false;
                navigating = false;
                if (lastPlanNoStart)
                {
                    // Antes esta rama dejaba stuck=false y no registraba el motivo.
                    // El trabajo conservaba job/objetivo, pero nav permanecía false sin
                    // límite de reintentos. Eso coincide con el bloqueo observado en 16w.
                    if (navStartFailedTarget == null
                        || navStartFailedTarget.DistanceTo(target) >= Math.Max(0.5, retarget))
                    {
                        navStartFailedTarget = target.Clone();
                        navStartFailCount = 0;
                    }

                    navStartFailCount++;
                    if (navStartFailCount >= 3)
                    {
                        Log("no encuentro una superficie de apoyo para iniciar la ruta hacia "
                            + target + " tras " + navStartFailCount + " intentos; libero el objetivo para buscar otro");
                        ClearStartNodeRetry();
                        if (IsGuardCombatNavigation())
                        {
                            OnNavFail("sin superficie inicial tras tres intentos");
                            return;
                        }
                        stuck = true; // HandleStuck descarta temporalmente el objetivo actual
                    }
                    else
                    {
                        navStartRetryTimer = 0.55f;
                        LogCd("nav-start-node", 5f, "no encuentro apoyo válido bajo mis pies para iniciar la ruta; reintentaré ("
                            + navStartFailCount + "/3)");
                    }
                }
                else
                {
                    ClearStartNodeRetry();
                    if (IsGuardCombatNavigation())
                    {
                        OnNavFail("A* no encontró una ruta inicial");
                        return;
                    }
                    stuck = true; // sin ruta: se descarta el objetivo
                }
                return;
            }
            UpdatePlannedWaterDestination(target);
            ClearStartNodeRetry();
            StartWalkAnim(speed >= 0.045f ? "sprint" : "walk");
        }

        /// <summary>
        /// Inicia una ruta ya confirmada por FindPath. Se reutiliza en tareas que
        /// prevalidan un punto de interacción para no calcular A* una segunda vez.
        /// </summary>
        void GoToWithPreparedPath(Vec3d target, float speed, float stopDist, List<PathStep> preparedPath,
            bool combatPrecision = false)
        {
            guardThreatRetreatSearch = null;
            healthThreatRetreatSearch = null;
            if (target == null || preparedPath == null) return;
            if (ShouldPreserveGuardCombatClimbTransition())
            {
                LogCd("guard-combat-climb-prepared-route-deferred", 2f,
                    "aplazo la ruta de combate recién calculada para terminar primero la secuencia de escalera actual");
                return;
            }
            if (tai == null || tai.PathTraverser == null) return;

            if (navigating && navTarget != null && navTarget.DistanceTo(target) < 0.45)
            {
                // Si la misma ruta de combate sigue activa pero necesita una llegada
                // más precisa, reducir el margen sin reiniciar el A*.
                if (combatPrecision)
                {
                    navCombatPrecision = true;
                    navStop = Math.Min(navStop, stopDist);
                }
                return;
            }
            ClearCombatRetreatLearningPending();

            tai.PathTraverser.Stop();
            directMode = false;
            stuck = false;
            failRequested = false;
            navTarget = target.Clone();
            navSpeed = speed;
            navStop = stopDist;
            navigating = true;
            navAge = 0f;
            progTimer = 0f;
            noProgress = 0f;
            progPos = entity.Pos.XYZ.Clone();
            ClearPathState();
            navCombatPrecision = combatPrecision;
            path = preparedPath;
            pathIdx = 0;
            UpdatePlannedWaterDestination(target);
            SetNavigationLearningRoute(path);
            replans = 0;
            blockedCells.Clear();
            blockedLeapEdges.Clear();
            noPathTarget = null;
            noPathUntilMs = 0;
            pathFailStreak = 0;
            ClearStartNodeRetry();

            if (path.Count == 0)
            {
                // Una ruta preparada vacía solo significa llegada si el Guardia ya
                // está dentro del mismo margen físico que TrySkin. De lo contrario,
                // recalcular con la regla que obliga a A* a salir del nodo inicial.
                if (IsGuardSkinNavigation() && !Reached(target, 0.8, 1.25))
                {
                    LogCd("guard-skin-prepared-path-empty", 5f,
                        "la ruta prevalidada al cadáver no contiene pasos y sigo fuera del punto de interacción; recalculo"
                        + "; pos=" + entity.Pos.XYZ + "; destino=" + target
                        + "; distancia=" + entity.Pos.XYZ.DistanceTo(target).ToString("0.00"));
                    if (!PlanPath("ruta prevalidada vacía para desollado") || path == null || path.Count == 0)
                    {
                        OnNavFail("la ruta al punto de desollado quedó vacía antes de alcanzar la posición validada");
                        return;
                    }
                    Log("guard-skin A* recuperó la aproximación con " + path.Count
                        + " paso(s); pos=" + entity.Pos.XYZ + "; destino=" + target);
                }
                else
                {
                    FinishNav();
                    return;
                }
            }

            StartWalkAnim(speed >= 0.045f ? "sprint" : "walk");
        }

        /// <summary>
        /// WaterEscape es solo una solicitud de emergencia al A* unificado. La búsqueda
        /// comienza en la columna real del NPC y termina en cualquier nodo terrestre
        /// validado; comparte Expand(), NodeRec, aprendizaje y el presupuesto global.
        /// Las travesías acuáticas planificadas por otras tareas nunca llaman este método.
        /// </summary>
        void TickWaterEscapeNavigation(float dt)
        {
            swimming = true;
            waterEscapeRetryTimer = Math.Max(0f, waterEscapeRetryTimer - Math.Max(0f, dt));
            if (waterEscapeRouteActive && navigating) return;
            if (waterEscapeRetryTimer > 0f) return;

            if (!waterEscapeSearchActive)
            {
                if (!BeginWaterEscapeSearch(out string beginReason))
                {
                    waterRouteKind = WaterRouteKind.None;
                    waterEscapeRetryTimer = ScheduleWaterExitRetry();
                    LogCd("astar-water-exit-no-start", 4f,
                        "A* mixto no encuentra una columna de agua segura bajo el acompañante"
                        + "; motivo=" + beginReason + "; pos=" + entity.Pos.XYZ);
                    return;
                }
            }

            bool completed = AdvanceIncrementalPathSearch(waterEscapePathSearch,
                IncrementalPathExpansionsPerTickShared, MaxIncrementalPathExpansions,
                out List<PathStep> route);
            if (!completed) return;

            int expanded = waterEscapePathSearch.Expanded;
            waterEscapeSearchActive = false;
            if (route == null || route.Count == 0 || !route[route.Count - 1].WaterShoreExit)
            {
                ResetWaterExitSearch();
                waterRouteKind = WaterRouteKind.None;
                waterEscapeRetryTimer = ScheduleWaterExitRetry();
                LogCd("astar-water-exit-no-route", 4f,
                    "A* mixto no encontró una orilla segura alcanzable; conservaré la emergencia y reintentaré"
                    + "; expansiones=" + expanded + "; pos=" + entity.Pos.XYZ);
                return;
            }

            PathStep finalStep = route[route.Count - 1];
            Vec3d shoreTarget = finalStep.Target?.Clone();
            if (shoreTarget == null)
            {
                ResetWaterExitSearch();
                waterEscapeRetryTimer = ScheduleWaterExitRetry();
                return;
            }

            ResetWaterExitSearch();
            waterAscendPulseCooldown = 0f;
            waterEscapeRouteActive = true;
            swimming = true;
            if (!swimAnimOn) StartWalkAnim("swim");
            Log("A* unificado encontró salida de emergencia " + waterRouteKind
                + "; pasos=" + route.Count + "; expansiones=" + expanded + "; destino=" + shoreTarget);
            GoToWithPreparedPath(shoreTarget, 0.04f, 0.35f, route);
            if (!navigating)
            {
                waterEscapeRouteActive = false;
                waterEscapeRetryTimer = ScheduleWaterExitRetry();
            }
            // La racha se conserva hasta que el seguidor confirma la salida física.
        }

        bool BeginWaterEscapeSearch(out string reason)
        {
            ResetWaterExitSearch();
            waterRouteKind = WaterRouteKind.None;
            PrepNav();
            if (!TryFindWaterStartNode(entity?.Pos?.XYZ, out NodeRec start))
            {
                reason = "sin-columna-de-agua-segura-en-la-posicion-real";
                return false;
            }

            IncrementalPathSearchState state = waterEscapePathSearch;
            state.All.Clear();
            state.Open.Clear();
            state.Edges.Clear();
            state.Destination = entity.Pos.XYZ.Clone();
            state.Tolerance = 0d;
            state.GoalHeightTolerance = 1.25d;
            state.LearningPenalty = 0.75d;
            state.RespectBlockedCells = false;
            int waterOriginX = start.X, waterOriginZ = start.Z;
            state.NodeFilter = point =>
            {
                int x = (int)Math.Floor(point.X);
                int y = (int)Math.Floor(point.Y + 0.001d);
                int z = (int)Math.Floor(point.Z);
                // El límite histórico se aplica solo a las celdas de agua de esta
                // emergencia; la orilla seca alcanzable puede quedar fuera del radio.
                if (!IsSafeWaterCell(x, y, z)) return true;
                return Math.Abs(x - waterOriginX) <= WaterTraversalSearchRadius
                    && Math.Abs(z - waterOriginZ) <= WaterTraversalSearchRadius;
            };
            state.RequireDifferentStartNodeAsGoal = true;
            state.GoalPredicate = node => node != null && !node.Water;
            state.UseZeroHeuristic = true;
            state.DestinationIsWater = false;
            state.BlockedCellsSnapshot = null;
            state.Expanded = 0;
            state.LastDequeued = 0;
            state.Completed = false;
            state.Learning = new NavigationLearningSearchCache();
            start.G = 0d;
            start.F = 0d;
            state.All[(start.X, start.Y, start.Z)] = start;
            state.Open.Enqueue(start, start.F);
            waterEscapeSearchActive = true;
            reason = "A*-mixto-emergencia-iniciado";
            return true;
        }

        // Backoff del escape integrado: evita recalcular una orilla cada pocos ticks
        // si la geometría no cambió. Se conserva el escalado 2,5 → 5 → 10 → 15 s.
        float ScheduleWaterExitRetry()
        {
            Vec3d current = entity.Pos.XYZ;
            if (waterExitLastFailurePos == null
                || HorizontalDistanceSquared(current, waterExitLastFailurePos) >= 2.25d
                || Math.Abs(current.Y - waterExitLastFailurePos.Y) >= 1.0d)
                waterExitFailureStreak = 0;

            waterExitFailureStreak = Math.Min(4, waterExitFailureStreak + 1);
            waterExitLastFailurePos = current.Clone();
            int exponent = Math.Min(3, waterExitFailureStreak - 1);
            return Math.Min(WaterExitRetryMaxSeconds,
                WaterExitRetrySeconds * (1 << exponent));
        }

        void ResetWaterExitRetryState()
        {
            waterExitFailureStreak = 0;
            waterExitLastFailurePos = null;
        }

        void CancelNavigationForWaterEscape()
        {
            // Una emergencia real sustituye la ruta previa, pero no crea un segundo
            // motor: la nueva salida se solicita después al A* compartido.
            CancelStoneCharge();
            plannedWaterDestinationActive = false;
            plannedWaterTraversalGraceUntilMs = 0L;
            waterEscapeRouteActive = false;
            waterRouteKind = WaterRouteKind.None;
            tai?.PathTraverser?.Stop();
            navigating = false;
            directMode = false;
            stuck = false;
            failRequested = false;
            navTarget = null;
            guardCombatClimbTransition = false;
            ClearPathState();
            StopWalkAnim();
            if (jumpTimer > 0f)
            {
                jumpTimer = 0f;
                SetJump(false);
            }
            waterAscendPulseCooldown = 0f;
            ResetWaterExitSearch();
        }

        void ResetWaterExitSearch()
        {
            waterEscapeSearchActive = false;
            waterEscapePathSearch.All.Clear();
            waterEscapePathSearch.Open.Clear();
            waterEscapePathSearch.Edges.Clear();
            waterEscapePathSearch.Completed = false;
            waterEscapePathSearch.GoalPredicate = null;
            waterEscapePathSearch.NodeFilter = null;
            waterEscapePathSearch.UseZeroHeuristic = false;
            waterEscapePathSearch.DestinationIsWater = false;
            waterEscapePathSearch.Expanded = 0;
            waterEscapePathSearch.LastDequeued = 0;
        }

        bool TryFindWaterStartNode(Vec3d position, out NodeRec start)
        {
            // La ruta debe nacer en la misma columna ocupada por el NPC. Elegir una
            // columna vecina cercana sin arista de conexión crearía un salto geométrico.
            start = null;
            if (position == null) return false;
            int x = (int)Math.Floor(position.X);
            int z = (int)Math.Floor(position.Z);
            if (!TryGetWaterColumn(x, z, position.Y, 18,
                out int topY, out int depth, out double waterFeetY)) return false;

            start = new NodeRec
            {
                X = x, Y = topY, Z = z,
                Surface = waterFeetY, Water = true, WaterDepth = depth,
                WaterAscend = waterFeetY > position.Y + 0.45,
                Kind = StepKind.Walk
            };
            return true;
        }

        bool IsWaterDestination(Vec3d target)
        {
            if (target == null) return false;
            int x = (int)Math.Floor(target.X);
            int y = (int)Math.Floor(target.Y + 0.001d);
            int z = (int)Math.Floor(target.Z);
            // Si la posición de destino está realmente dentro de una celda de agua
            // reconocida, tiene prioridad la semántica acuática.
            if (IsSafeWaterCell(x, y, z)) return true;

            // No confundir un puente, muelle o plataforma sobre el agua con un objetivo
            // acuático. Si el mismo punto tiene apoyo terrestre válido a la altura del
            // destino, el NPC debe llegar a esa superficie firme.
            TerrainSample landTarget = InspectTerrain(x, y, z);
            if (landTarget.Standable && landTarget.Supported && !landTarget.Liquid
                && Math.Abs(landTarget.Surface - target.Y) <= 1.25d)
                return false;

            // Los objetivos de entidades nadando suelen estar a la altura de la
            // superficie, en la celda de aire inmediatamente sobre el fluido. Solo
            // tratarlos como acuáticos cuando no existe apoyo terrestre en ese punto.
            return TryGetWaterColumn(x, z, target.Y, 3,
                out _, out _, out double waterFeetY)
                && Math.Abs(waterFeetY - target.Y) <= 1.15d;
        }

        void UpdatePlannedWaterDestination(Vec3d target)
        {
            plannedWaterDestinationActive = false;
            if (target == null || waterEscapeActive) return;
            PrepNav();
            plannedWaterDestinationActive = IsWaterDestination(target);
        }

        bool HasPlannedWaterTraversal()
        {
            if (navigating && !directMode && path != null)
            {
                for (int i = Math.Max(0, pathIdx); i < path.Count; i++)
                    if (path[i].WaterTransition || path[i].Water) return true;
                // El último waypoint de salida puede ya estar bajo el NPC mientras los
                // flags Swimming/FeetInLiquid se actualizan en el tick siguiente.
                if (pathIdx > 0 && pathIdx - 1 < path.Count
                    && path[pathIdx - 1].WaterTransition
                    && (entity.Swimming || entity.FeetInLiquid)) return true;
            }

            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (now <= plannedWaterTraversalGraceUntilMs
                && (entity.Swimming || entity.FeetInLiquid)) return true;

            // Si la orden terminó deliberadamente en agua, mantener su intención
            // mientras el cuerpo siga dentro de una columna acuática reconocida.
            // Un líquido distinto/dañino no queda protegido por esta excepción.
            if (plannedWaterDestinationActive && (entity.Swimming || entity.FeetInLiquid))
            {
                PrepNav();
                if (TryGetWaterColumn((int)Math.Floor(entity.Pos.X),
                    (int)Math.Floor(entity.Pos.Z), entity.Pos.Y, 3,
                    out _, out _, out _)) return true;
                plannedWaterDestinationActive = false;
            }
            return false;
        }

        void UpdateWaterRouteKind(List<PathStep> steps)
        {
            bool shallow = false, deep = false, transition = false;
            if (steps != null)
            {
                for (int i = 0; i < steps.Count; i++)
                {
                    PathStep step = steps[i];
                    if (!step.WaterTransition && !step.Water) continue;
                    transition = true;
                    if (!step.Water) continue;
                    if (step.WaterDepth <= 1) shallow = true;
                    else deep = true;
                }
            }
            waterRouteKind = !transition ? WaterRouteKind.None
                : shallow && deep ? WaterRouteKind.Mixed
                : deep ? WaterRouteKind.Swim
                : shallow ? WaterRouteKind.Wade : WaterRouteKind.Exit;
        }

        bool TryFindWaterShoreStand(int x, int z, double referenceSurface, out double surface)
        {
            surface = 0d;
            int baseY = (int)Math.Floor(referenceSurface + 0.05);
            double best = double.MaxValue;
            for (int oy = -2; oy <= 2; oy++)
            {
                int y = baseY + oy;
                if (!TryStand(x, y, z, out double candidateSurface, out BlockPos door, out bool ladder)
                    || door != null || ladder
                    || !IsDryBodyVolumeClearAt(x + 0.5d, candidateSurface, z + 0.5d)) continue;
                double vertical = Math.Abs(candidateSurface - referenceSurface);
                if (vertical > 1.15 || vertical >= best) continue;
                best = vertical;
                surface = candidateSurface;
            }
            return best < double.MaxValue;
        }

        bool IsDryBodyVolumeClearAt(double centerX, double feetY, double centerZ)
        {
            Cuboidf body = entity?.OriginCollisionBox;
            double bodyX1 = body != null ? body.X1 : -0.30d;
            double bodyX2 = body != null ? body.X2 : 0.30d;
            double bodyY1 = body != null ? body.Y1 : 0d;
            double bodyY2 = body != null ? body.Y2 : CompanionBodyHeight;
            double bodyZ1 = body != null ? body.Z1 : -0.30d;
            double bodyZ2 = body != null ? body.Z2 : 0.30d;
            if (bodyX2 <= bodyX1 || bodyY2 <= bodyY1 || bodyZ2 <= bodyZ1) return false;

            int minX = (int)Math.Floor(centerX + bodyX1 + 0.001d);
            int maxX = (int)Math.Floor(centerX + bodyX2 - 0.001d);
            int minZ = (int)Math.Floor(centerZ + bodyZ1 + 0.001d);
            int maxZ = (int)Math.Floor(centerZ + bodyZ2 - 0.001d);
            int minY = (int)Math.Floor(feetY + bodyY1 + 0.001d);
            int maxY = (int)Math.Floor(feetY + bodyY2 - 0.001d);
            for (int bx = minX; bx <= maxX; bx++)
            for (int bz = minZ; bz <= maxZ; bz++)
            for (int by = minY; by <= maxY; by++)
            {
                if (!IsCellLoaded(bx, by, bz) || GetLiquidBlockAt(bx, by, bz) != null)
                    return false;
                Block solid = Bk(bx, by, bz);
                if (solid != null && solid.Id != 0 && !solid.IsLiquid())
                {
                    BlockPos door = null;
                    if (!BodyFree(solid, bx, by, bz, ref door) || door != null)
                        return false;
                }
            }
            return true;
        }

        Block GetLiquidBlockAt(int x, int y, int z)
        {
            var key = (x, y, z);
            if (liquidCellCache.TryGetValue(key, out Block cached)) return cached;
            if (!IsCellLoaded(x, y, z))
            {
                liquidCellCache[key] = null;
                return null;
            }
            Block solid = Bk(x, y, z);
            if (solid != null && solid.Id != 0 && solid.IsLiquid())
            {
                liquidCellCache[key] = solid;
                return solid;
            }

            // En Vintage Story muchos líquidos residen en BlockLayersAccess.Fluid y
            // el bloque sólido de la misma celda devuelve aire. Consultar ambas capas
            // evita que el A* confunda una celda de agua real con una celda vacía.
            tmp.Set(x, y, z);
            tmp.dimension = navDimension;
            Block fluid = navBa?.GetBlock(tmp, BlockLayersAccess.Fluid);
            Block result = fluid != null && fluid.Id != 0 && fluid.IsLiquid() ? fluid : null;
            liquidCellCache[key] = result;
            return result;
        }

        bool IsRecognizedWater(Block block)
        {
            if (block == null || !block.IsLiquid()) return false;
            string path = (block.Code?.Path ?? string.Empty).ToLowerInvariant();
            string liquidCode = (block.LiquidCode ?? string.Empty).ToLowerInvariant();
            if (path.Contains("lava") || liquidCode.Contains("lava")) return false;
            // Igual que World Awareness: permitir agua dulce/salada identificable;
            // otros líquidos o códigos desconocidos se mantienen fuera del grafo.
            return path.Contains("water") || path.Contains("seawater")
                || path.Contains("saltwater") || liquidCode == "water"
                || liquidCode.Contains("salt");
        }

        bool IsSafeWaterCell(int x, int y, int z)
        {
            var key = (x, y, z);
            if (safeWaterCellCache.TryGetValue(key, out bool cached)) return cached;
            Block liquid = GetLiquidBlockAt(x, y, z);
            if (!IsRecognizedWater(liquid))
            {
                safeWaterCellCache[key] = false;
                return false;
            }
            Block solid = Bk(x, y, z);
            if (solid != null && solid.Id != 0 && !solid.IsLiquid())
            {
                BlockPos door = null;
                if (!BodyFree(solid, x, y, z, ref door) || door != null)
                {
                    safeWaterCellCache[key] = false;
                    return false;
                }
            }
            safeWaterCellCache[key] = true;
            return true;
        }

        bool TryGetWaterColumn(int x, int z, double referenceSurface, int verticalSearch,
            out int topY, out int depth, out double feetY)
        {
            topY = 0;
            depth = 0;
            feetY = 0d;
            int centerY = (int)Math.Floor(referenceSurface);
            int range = Math.Max(2, verticalSearch);
            var cacheKey = (x, z, (int)Math.Round(referenceSurface * 4d), range);
            if (waterColumnCache.TryGetValue(cacheKey, out WaterColumnSample cachedColumn))
            {
                topY = cachedColumn.TopY;
                depth = cachedColumn.Depth;
                feetY = cachedColumn.FeetY;
                return cachedColumn.Valid;
            }
            double best = double.MaxValue;
            // Buscar por encima y por debajo: el NPC puede estar sumergido varios
            // bloques bajo la lámina superior. Solo cuentan columnas de agua conocida.
            for (int y = centerY + range; y >= centerY - range; y--)
            {
                if (!IsCellLoaded(x, y, z) || !IsCellLoaded(x, y + 1, z)) continue;
                if (!IsSafeWaterCell(x, y, z) || GetLiquidBlockAt(x, y + 1, z) != null) continue;

                int columnDepth = 0;
                for (int down = 0; down < 16 && y - down > 0; down++)
                {
                    if (!IsSafeWaterCell(x, y - down, z)) break;
                    columnDepth++;
                }
                if (columnDepth <= 0) continue;
                // Una columna de un solo bloque se trata como vadeo, no como
                // natación suspendida. Exigir un lecho sólido real evita que una
                // lámina superficial sobre un hueco se convierta en un apoyo falso.
                if (columnDepth == 1)
                {
                    int bedY = y - 1;
                    if (!IsCellLoaded(x, bedY, z) || GetLiquidBlockAt(x, bedY, z) != null)
                        continue;
                    Block bed = Bk(x, bedY, z);
                    if (TopAt(bed, x, bedY, z) <= 0.2d) continue;
                }
                double candidateFeet = y + 0.05;
                if (!WaterBodyClearAt(x, candidateFeet, z)) continue;
                double score = Math.Abs(candidateFeet - referenceSurface);
                if (score >= best) continue;
                best = score;
                topY = y;
                depth = columnDepth;
                feetY = candidateFeet;
            }
            bool valid = best < double.MaxValue;
            waterColumnCache[cacheKey] = new WaterColumnSample
            {
                Valid = valid, TopY = topY, Depth = depth, FeetY = feetY
            };
            return valid;
        }

        bool IsWaterEscapeOnSafeShore()
        {
            if (entity?.Pos == null) return false;
            PrepNav();
            Vec3d position = entity.Pos.XYZ;
            int x = (int)Math.Floor(position.X);
            int y = (int)Math.Floor(position.Y + 0.001d);
            int z = (int)Math.Floor(position.Z);
            if (!TryStand(x, y, z, out double surface,
                out BlockPos door, out bool ladder)
                || door != null || ladder || Math.Abs(surface - position.Y) > 0.45d)
                return false;

            // Los flags de nado no bastan: comprobar el AABB completo en ambas capas.
            // No liberar WaterEscape si el cuerpo todavía intersecta agua u otro líquido.
            return IsDryBodyVolumeClearAt(position.X, position.Y, position.Z);
        }

        bool WaterBodyClearAt(int x, double feetY, int z)
        {
            // Comprobar el volumen corporal real, no solo la columna central. Las
            // paredes de una zanja/canal estrecho y las piezas parciales de la orilla
            // deben bloquear una celda de nado si intersectan hombros/cabeza.
            Cuboidf body = entity?.OriginCollisionBox;
            double bodyX1 = body != null ? body.X1 : -0.30d;
            double bodyX2 = body != null ? body.X2 : 0.30d;
            double bodyY1 = body != null ? body.Y1 : 0d;
            double bodyY2 = body != null ? body.Y2 : CompanionBodyHeight;
            double bodyZ1 = body != null ? body.Z1 : -0.30d;
            double bodyZ2 = body != null ? body.Z2 : 0.30d;
            if (bodyX2 <= bodyX1 || bodyY2 <= bodyY1 || bodyZ2 <= bodyZ1)
            {
                bodyX1 = -0.30d; bodyX2 = 0.30d;
                bodyY1 = 0d; bodyY2 = CompanionBodyHeight;
                bodyZ1 = -0.30d; bodyZ2 = 0.30d;
            }

            double centerX = x + 0.5d;
            double centerZ = z + 0.5d;
            int minX = (int)Math.Floor(centerX + bodyX1 + 0.001d);
            int maxX = (int)Math.Floor(centerX + bodyX2 - 0.001d);
            int minZ = (int)Math.Floor(centerZ + bodyZ1 + 0.001d);
            int maxZ = (int)Math.Floor(centerZ + bodyZ2 - 0.001d);
            int firstY = (int)Math.Floor(feetY + bodyY1 + 0.001d);
            int lastY = (int)Math.Floor(feetY + bodyY2 - 0.001d);

            for (int bx = minX; bx <= maxX; bx++)
            for (int bz = minZ; bz <= maxZ; bz++)
            for (int by = firstY; by <= lastY; by++)
            {
                if (!IsCellLoaded(bx, by, bz)) return false;
                Block solid = Bk(bx, by, bz);
                Block liquid = GetLiquidBlockAt(bx, by, bz);
                if (liquid != null && !IsRecognizedWater(liquid)) return false;
                if (solid != null && solid.Id != 0 && !solid.IsLiquid())
                {
                    BlockPos blockedDoor = null;
                    if (!BodyFree(solid, bx, by, bz, ref blockedDoor) || blockedDoor != null)
                        return false;
                }
            }
            return true;
        }

        void WatchNavigation(float dt)
        {
            doorCloseCd -= dt;
            if (doorCloseCd <= 0) { doorCloseCd = 0.4f; CloseDoorsBehind(); }
            if (!navigating) return;
            if (directMode) { WatchDirect(dt); return; }
            FollowPath(dt);
        }

        /// <summary>Vigila tareas que usan el modo de desplazamiento directo, sin ruta A*.</summary>
        void WatchDirect(float dt)
        {
            if (failRequested) { failRequested = false; OnNavFail("no llega"); return; }

            navAge += dt; progTimer += dt;
            if (progTimer >= 1.5f)
            {
                Vec3d now = entity.Pos.XYZ;
                if (progPos != null && now.DistanceTo(progPos) < 0.2) noProgress += progTimer; else noProgress = 0;
                progPos = now;
                progTimer = 0;
                if (noProgress >= 1.5f) { SetJump(true); jumpTimer = 0.45f; }
                if (noProgress >= 4.5f) { OnNavFail("sin avanzar"); return; }
            }
            if (navAge > 45f) OnNavFail("tiempo agotado");
        }

        void OnNavFail(string why)
        {
            if (waterEscapeRouteActive)
            {
                ReportNavigationLearningFailure(pathIdx,
                    IsDecisionLearningPathContextLoaded(pathIdx)
                        ? DecisionLearningOutcome.ExecutionFailure
                        : DecisionLearningOutcome.PathUnavailable);
                LogCd("astar-water-exit-step-failed", 2f,
                    "A* mixto no pudo ejecutar el paso de emergencia; conservaré WaterEscape y recalcularé desde la posición física"
                    + "; causa=" + why + "; pos=" + entity.Pos.XYZ);
                waterEscapeRouteActive = false;
                waterEscapeRetryTimer = ScheduleWaterExitRetry();
                waterRouteKind = WaterRouteKind.None;
                waterAscendPulseCooldown = 0f;
                ResetWaterExitSearch();
                tai?.PathTraverser?.Stop();
                navigating = false;
                directMode = false;
                stuck = false;
                failRequested = false;
                navTarget = null;
                ClearPathState();
                StopWalkAnim();
                if (jumpTimer > 0f) { jumpTimer = 0f; SetJump(false); }
                return;
            }
            plannedWaterDestinationActive = false;
            plannedWaterTraversalGraceUntilMs = 0L;
            waterWaypointValidationAtMs = 0L;
            ReportNavigationLearningFailure(pathIdx);
            RecordCombatRetreatLearningOutcome(IsDecisionLearningPathContextLoaded(pathIdx)
                ? DecisionLearningOutcome.ExecutionFailure : DecisionLearningOutcome.PathUnavailable);
            Log("navegación falló (" + why + "); abandono el objetivo");
            if (fighting && combatDiagnosticTargetEntityId != 0)
            {
                // Una ruta que se atasca invalida también su aprobación anterior. Se
                // pone en espera breve al objetivo para que otro hostil pueda ser elegido;
                // nunca se lo marca inaccesible de por vida.
                long targetId = combatDiagnosticTargetEntityId;
                Entity failedTarget = sapi?.World?.GetEntityById(targetId);
                BlockPos guardCenter = IsGuardCombatNavigation() && !IsGuardSkinExcursionActive()
                    ? (combatNavigationGuardContextKnown
                        ? combatNavigationGuardCenter?.Copy() : PatrolCenter())
                    : null;
                Vec3d localCenter = combatNavigationLocalContextKnown
                    ? combatNavigationLocalCenter?.Clone() : null;
                double localRadius = localCenter != null ? combatNavigationLocalRadius : 0d;
                bool hasPreviousFailure = combatPathCache.TryGetValue(targetId,
                    out CombatPathCacheEntry previousFailure);
                bool sameFailureContext = hasPreviousFailure && !previousFailure.Safe
                    && CombatPathContextMatches(previousFailure, guardCenter, localCenter, localRadius);
                bool preserveRejectedStands = hasPreviousFailure && failedTarget != null
                    && HasReusableRejectedCombatMeleeStands(previousFailure, failedTarget,
                        guardCenter, localCenter, localRadius,
                        sapi?.World?.ElapsedMilliseconds ?? 0L);
                int failureCount = sameFailureContext
                    ? Math.Max(1, previousFailure.FailureCount + 1) : 1;
                combatPathCache[targetId] = new CombatPathCacheEntry
                {
                    Safe = false,
                    AStarSearchAttempted = false,
                    AStarSearchComplete = false,
                    NavigationExecutionFailed = true,
                    MeleeRangeRecheckPending = failedTarget != null
                        && IsGroundCombatTargetOutsideMeleeSwitchRange(failedTarget),
                    TargetPosition = failedTarget == null ? null : failedTarget.Pos.XYZ.Clone(),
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
                    FailureCount = failureCount,
                    RetryAtMs = (sapi?.World?.ElapsedMilliseconds ?? 0L) + Math.Min(10000L, 1800L * failureCount),
                    RejectedMeleeStands = preserveRejectedStands
                        ? new List<Vec3d>(previousFailure.RejectedMeleeStands) : null,
                    RejectedMeleeStandsUntilMs = preserveRejectedStands
                        ? previousFailure.RejectedMeleeStandsUntilMs : 0L
                };
                bowFiringStand = null;
                bowFiringTargetEntityId = 0;
                bowPositionScanCd = 0.25f;
                LogCd("combat-nav-recovery-" + targetId, 8f,
                    "la trayectoria dejó de avanzar; suspendo brevemente este objetivo y buscaré otra amenaza accesible");
            }
            navigating = false;
            ClearPathState();
            tai.PathTraverser.Stop();
            StopWalkAnim();
            stuck = true;
        }

        void ClearStartNodeRetry()
        {
            navStartFailCount = 0;
            navStartRetryTimer = 0f;
            navStartFailedTarget = null;
        }

        void ClearPathState()
        {
            // Una orden nueva o una cancelación puede abandonar pasos que A* ya
            // había propuesto. Se conservan como interrumpidos/no ejecutados, nunca
            // como fallos de la acción. Los pasos ya reportados no se duplican.
            DiscardNavigationLearningRoute(DecisionLearningOutcome.Interrupted);
            if (leapPhase != NavLeapPhase.None || leapJumped)
            {
                SetLeapMovementControls(false);
                SetJump(false);
                jumpTimer = 0f;
            }
            // Si otra tarea toma el control durante el vuelo, no cancelar el vector
            // físico a mitad del hueco: dejar que la inercia lleve al NPC a una superficie.
            leapJumped = false;
            leapLeftGround = false;
            leapAlignCommanded = false;
            leapPhase = NavLeapPhase.None;
            leapTimer = 0f;
            leapDirectionUnitX = leapDirectionUnitZ = leapLaunchSpeed = leapFlightSeconds = 0.0;
            leapPhysicsFrameTime = leapAirDragRetention = leapGroundDragRetention = 0.0;
            path = null;
            pathIdx = 0;
            navigationLearningRoute = null;
            navigationLearningReported = null;
            navCombatPrecision = false;
            stepStarted = false;
            waterWaypointValidationAtMs = 0L;
            stepStuck = false;
            stepJumpTriggered = false;
            stepWalkJumpRetried = false;
            guardCombatClimbTransition = false;
            doorWait = 0;
            doorOpenCommandSent = false;
            stepProg = 0;
            stepNoProgress = 0;
            stepProgDistance = double.PositiveInfinity;
            stepProgPos = null;
            guardNavDiagPathIdx = -1;
            guardNavDiagElapsed = 0f;
        }

        void FinishNav()
        {
            // Una ruta puede acabar en el nodo A* más cercano sin que ese nodo sea
            // realmente el waypoint de exploración. No liberar la tarea ni volver a
            // escanear conexiones hasta confirmar el destino continuo; recalcular con
            // la tolerancia estricta de exploración antes de declarar finalización.
            if (!waterEscapeRouteActive && IsGuardSkinNavigation() && navTarget != null
                && !Reached(navTarget, 0.8, 1.25))
            {
                double remaining = entity.Pos.XYZ.DistanceTo(navTarget);
                double horizontalDx = navTarget.X - entity.Pos.X;
                double horizontalDz = navTarget.Z - entity.Pos.Z;
                double horizontal = Math.Sqrt(horizontalDx * horizontalDx + horizontalDz * horizontalDz);
                LogCd("guard-skin-nav-final-destination-pending", 4f,
                    "A* terminó los pasos del desollado, pero todavía no alcancé el punto físico validado; revalido el último tramo"
                    + "; pos=" + entity.Pos.XYZ + "; destino=" + navTarget
                    + "; distancia=" + remaining.ToString("0.00")
                    + "; distanciaHorizontal=" + horizontal.ToString("0.00"));
                Replan("el último paso no alcanzó el punto validado de desollado");
                return;
            }

            if (!waterEscapeRouteActive && IsGuardExplorationNavigation() && navTarget != null
                && !Reached(navTarget, 0.65, 0.85))
            {
                double remaining = entity.Pos.XYZ.DistanceTo(navTarget);
                LogCd("guard-nav-final-destination-pending", 4f,
                    "A* terminó sus pasos, pero todavía no alcancé el waypoint real; revalido el último tramo"
                    + "; pos=" + entity.Pos.XYZ + "; destino=" + navTarget
                    + "; distancia=" + remaining.ToString("0.00"));
                Replan("el último paso no alcanzó el waypoint real de exploración");
                return;
            }

            if (IsGuardNavigationDiagnostic() && !waterEscapeRouteActive)
                Log("guard-nav ruta finalizada por el seguidor; pos=" + entity.Pos.XYZ
                    + "; destinoRuta=" + navTarget + "; waypointExploracion=" + guardWaypoint);
            ReportNavigationLearningSuccess();
            if (!waterEscapeRouteActive)
                RecordCombatRetreatLearningOutcome(DecisionLearningOutcome.Success);
            if (waterEscapeRouteActive)
            {
                waterEscapeRouteActive = false;
                waterEscapeRetryTimer = Math.Max(waterEscapeRetryTimer, 0.75f);
                ResetWaterExitRetryState();
                waterAscendPulseCooldown = 0f;
                ResetWaterExitSearch();
                if (jumpTimer > 0f)
                {
                    jumpTimer = 0f;
                    SetJump(false);
                }
                LogCd("astar-water-exit-path-complete", 2f,
                    "A* alcanzó la orilla planificada; verifico que el cuerpo quede realmente fuera del agua");
            }
            if (!waterEscapeRouteActive && path != null)
            {
                bool completedWaterPath = false;
                for (int i = 0; i < path.Count; i++)
                    if (path[i].WaterTransition || path[i].Water) { completedWaterPath = true; break; }
                if (completedWaterPath)
                    plannedWaterTraversalGraceUntilMs = (sapi?.World?.ElapsedMilliseconds ?? 0L) + 1200L;
            }
            navigating = false;
            ClearStartNodeRetry();
            ClearPathState();
            tai.PathTraverser.Stop();
            StopWalkAnim();
        }

        // =====================================================================
        // Seguir la ruta paso a paso
        // =====================================================================
        bool PlanPath(string why)
        {
            lastPlanNoStart = false;
            // El seguimiento es una de las pruebas principales de la navegación compartida:
            // conserva estadísticas A* para distinguir falta de apoyo, hueco no reconocido,
            // aterrizaje rechazado o agotamiento de la frontera. El registro está limitado.
            bool followDiagnostic = comp != null && comp.IsHired
                && comp.Order == CompanionOrder.Follow && !directMode;
            bool diagnose = IsGuardNavigationDiagnostic() || followDiagnostic;
            NavSearchStats stats = diagnose ? new NavSearchStats() : null;
            System.Func<Vec3d, bool> combatRadiusFilter = GetGuardCombatPathFilter();
            // En exploración, combate y aproximación de desollado del Guardia, FindPath
            // no puede aceptar el nodo inicial como destino cuando la comprobación física
            // todavía considera que falta llegar. A* trabaja con centros de celda y podría
            // cerrar una ruta vacía antes de que el seguidor alcance el punto validado.
            // El resto de trabajos conserva la tolerancia histórica.
            double goalTolerance = IsGuardExplorationNavigation()
                ? 0.55
                : (job == Job.Skin && skinStand != null
                    ? 0.3
                    : Math.Max(navStop, 0.5f) + 0.3f);
            List<PathStep> steps = FindPath(entity.Pos.XYZ, navTarget,
                goalTolerance, MaxExpand, stats,
                requireDifferentStartNodeAsGoal: IsGuardExplorationNavigation()
                    || IsGuardCombatNavigation() || IsGuardSkinNavigation() || followDiagnostic,
                nodeFilter: combatRadiusFilter);
            if (steps == null)
            {
                // También se aprende de una búsqueda A* que agotó la frontera antes
                // de producir una ruta; no existe una arista concreta que etiquetar,
                // así que guardamos el contexto del objetivo inaccesible como fallo Walk.
                RecordNavigationPlanFailure(navTarget);
                if (IsGuardNavigationDiagnostic())
                    Log("guard-nav A* sin ruta: " + stats.Summary() + "; desde=" + entity.Pos.XYZ + "; hacia=" + navTarget + "; causa=" + why);
                else if (followDiagnostic)
                    LogCd("follow-astar-no-route", 3f,
                        "A* seguimiento sin ruta: " + stats.Summary()
                        + "; desde=" + entity.Pos.XYZ + "; hacia=" + navTarget + "; causa=" + why);
                if (!lastPlanNoStart)
                {
                    pathFailStreak++;
                    noPathTarget = navTarget.Clone();
                    noPathUntilMs = sapi.World.ElapsedMilliseconds + 2500;
                    Log("sin ruta hacia " + navTarget + " (" + why + ")");
                }
                return false;
            }

            if (diagnose && steps.Count == 0)
            {
                // Defensa adicional: una ruta de cero pasos no es progreso cuando el
                // supervisor aún no reconoce la llegada. Rechazarla para que GoTo
                // aplique el enfriamiento normal de fallo, en vez de ciclar por tick.
                if (stats != null) stats.Outcome = "ruta-vacia-sin-avance-rechazada";
                RecordNavigationPlanFailure(navTarget);
                string emptyRouteMessage = "A* rechazó una ruta vacía mientras el waypoint sigue sin alcanzarse; pos="
                    + entity.Pos.XYZ + "; destino=" + navTarget + "; causa=" + why;
                if (IsGuardNavigationDiagnostic()) Log("guard-nav " + emptyRouteMessage);
                else if (followDiagnostic) LogCd("follow-astar-empty", 3f, "A* seguimiento " + emptyRouteMessage);
                noPathTarget = navTarget.Clone();
                noPathUntilMs = sapi.World.ElapsedMilliseconds + 2500;
                return false;
            }

            if (IsGuardNavigationDiagnostic())
                Log("guard-nav A* ruta confirmada: " + stats.Summary() + "; " + DescribeExplorationPath(steps)
                    + "; desde=" + entity.Pos.XYZ + "; hacia=" + navTarget);
            else if (followDiagnostic)
                LogCd("follow-astar-route", 5f,
                    "A* seguimiento encontró ruta: " + stats.Summary()
                    + "; pasos=" + steps.Count + "; ruta=" + DescribeExplorationPath(steps)
                    + "; desde=" + entity.Pos.XYZ + "; hacia=" + navTarget);
            pathFailStreak = 0;
            noPathTarget = null;
            ClearStartNodeRetry();
            path = steps;
            pathIdx = 0;
            SetNavigationLearningRoute(path);
            stepStarted = false;
            stepNoProgress = 0;
            stepProgDistance = double.PositiveInfinity;
            stepProgPos = null;
            guardNavDiagPathIdx = -1;
            guardNavDiagElapsed = 0f;
            return true;
        }

        void Replan(string why, bool blockFailedStep = true,
            DecisionLearningOutcome failedOutcome = DecisionLearningOutcome.ExecutionFailure)
        {
            if (waterEscapeRouteActive)
            {
                OnNavFail(why);
                return;
            }

            // El watchdog puede dispararse justo después de que el movimiento físico
            // ya haya entrado en el margen de llegada del waypoint. Recalcular desde
            // el mismo bloque fuerza a FindPath() a rechazar el nodo inicial y explorar
            // miles de nodos buscando otra celda dentro de una tolerancia que ya se
            // cumplió. Finalizar aquí usa exactamente el mismo margen que el seguidor
            // y evita contabilizar como fallo un paso que sí llegó.
            if (IsGuardExplorationNavigation() && navTarget != null
                && Reached(navTarget, 0.65d, 0.85d))
            {
                LogCd("guard-nav-replan-already-arrived", 3f,
                    "el watchdog pidió recalcular, pero ya estoy dentro del margen físico del waypoint; finalizo el tramo sin repetir A*");
                FinishNav();
                return;
            }

            replans++;
            // Para pasos normales se descarta la celda que no pudo alcanzarse. Un salto
            // fallido descarta su transición dirigida concreta, no el suelo de aterrizaje:
            // esa plataforma puede seguir siendo accesible caminando o por otra ruta.
            if (path != null && pathIdx < path.Count)
                ReportNavigationLearningFailure(pathIdx, failedOutcome);
            if (blockFailedStep && path != null && pathIdx < path.Count
                && !path[pathIdx].WaterTransition)
            {
                // Un fallo de transición acuática no debe contaminar blockedCells:
                // esa caché representa celdas terrestres temporalmente inaccesibles.
                // El siguiente A* vuelve a comprobar en vivo agua, profundidad y cuerpo.
                Vec3d t = path[pathIdx].Target;
                blockedCells.Add(((int)Math.Floor(t.X), (int)Math.Floor(t.Y + 0.01), (int)Math.Floor(t.Z)));
            }
            if (replans > 3) { OnNavFail(why + "; demasiados reintentos"); return; }

            Log("recalculo la ruta (" + why + ")");
            tai.PathTraverser.Stop();
            bool preserveCombatPrecision = navCombatPrecision;
            ClearPathState();
            navCombatPrecision = preserveCombatPrecision;
            if (!PlanPath(why)) OnNavFail("sin ruta tras recalcular");
        }

        void FollowPath(float dt)
        {
            if (path == null || pathIdx >= path.Count) { FinishNav(); return; }
            PathStep st = path[pathIdx];
            if (IsGuardNavigationDiagnostic())
            {
                if (guardNavDiagPathIdx != pathIdx)
                {
                    guardNavDiagPathIdx = pathIdx;
                    guardNavDiagElapsed = 0f;
                    Log("guard-nav ejecuta paso " + pathIdx + "/" + path.Count + ": " + DescribePathStep(st)
                        + "; pos=" + entity.Pos.XYZ + "; navTarget=" + navTarget);
                }
                guardNavDiagElapsed += dt;
                if (guardNavDiagElapsed >= 3f)
                {
                    guardNavDiagElapsed = 0f;
                    Log("guard-nav progreso paso " + pathIdx + "/" + path.Count + ": tipo=" + st.Kind
                        + "; distanciaPaso=" + GuardNavStepDistance(st).ToString("0.00")
                        + "; pos=" + entity.Pos.XYZ + "; destinoPaso=" + st.Target);
                }
            }

            if (st.Kind == StepKind.ClimbUp || st.Kind == StepKind.ClimbDown) DoClimb(st, dt);
            else if (st.Kind == StepKind.Leap) DoLeapStep(st, dt);
            else DoWalkStep(st, dt);
        }

        double GuardNavStepDistance(PathStep st)
        {
            Vec3d p = entity.Pos.XYZ;
            double targetY = st.Target.Y;
            if (st.Kind == StepKind.ClimbUp && path != null && pathIdx + 1 < path.Count)
            {
                PathStep next = path[pathIdx + 1];
                if (next.Kind != StepKind.ClimbUp && next.Kind != StepKind.ClimbDown && next.Target.Y > targetY)
                    targetY = next.Target.Y + 0.02;
            }
            double dx = st.Target.X - p.X, dy = targetY - p.Y, dz = st.Target.Z - p.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        bool NextPathStepIsLeap()
        {
            return path != null && pathIdx + 1 < path.Count && path[pathIdx + 1].Kind == StepKind.Leap;
        }

        void IssueWalk(PathStep st)
        {
            // Si el siguiente paso es Leap, el nodo actual es el punto de despegue.
            // No usar el margen habitual: quedar a 0.7 bloques del centro cambia
            // físicamente el lado desde el que se inicia el salto.
            bool descending = st.Target.Y < entity.Pos.Y - 0.3;
            // WalkTowards usa distancia horizontal. Con el margen normal (0.25), el NPC
            // podía detenerse antes del borde aunque DoWalkStep todavía exigiera tocar la
            // superficie inferior (tolerancia vertical 0.35); eso dejaba la ruta suspendida
            // a centímetros del destino. En descensos se aproxima al centro para permitir
            // que la física complete la caída y entonces se avanza al siguiente waypoint.
            float stopDistance = descending ? 0.02f
                : (st.Kind == StepKind.Door || st.Precise || NextPathStepIsLeap() ? 0.06f : 0.25f);
            if (!descending && navCombatPrecision && path != null && pathIdx == path.Count - 1)
                stopDistance = Math.Min(stopDistance, Math.Max(0.05f, navStop));
            tai.PathTraverser.WalkTowards(st.Target, navSpeed, stopDistance,
                () => { }, () => { stepStuck = true; });
        }

        bool ValidateWaterPathStep(ref PathStep step, out string reason)
        {
            reason = null;
            if (!step.WaterTransition) return true;
            PrepNav();
            int x = (int)Math.Floor(step.Target.X);
            int z = (int)Math.Floor(step.Target.Z);
            if (step.Water)
            {
                if (!TryGetWaterColumn(x, z, step.Target.Y, 3,
                    out _, out int liveDepth, out double liveSurface)
                    || Math.Abs(liveSurface - step.Target.Y) > 0.35d
                    || !WaterBodyClearAt(x, liveSurface, z))
                {
                    reason = "la columna acuática dejó de ser segura o cambió de superficie";
                    return false;
                }
                if (liveDepth != step.WaterDepth)
                {
                    reason = "cambió la profundidad de la columna acuática (" + step.WaterDepth
                        + "→" + liveDepth + ")";
                    return false;
                }
                return true;
            }

            if (step.WaterShoreExit)
            {
                int y = (int)Math.Floor(step.Target.Y + 0.001d);
                if (!TryStand(x, y, z, out double liveSurface,
                    out BlockPos door, out bool ladder)
                    || door != null || ladder || Math.Abs(liveSurface - step.Target.Y) > 0.30d)
                {
                    reason = "la plataforma de salida ya no es suelo firme y despejado";
                    return false;
                }
            }
            return true;
        }

        void DoWalkStep(PathStep st, float dt)
        {
            Vec3d p = entity.Pos.XYZ;
            // Profundidad describe la columna, no la orden de ascenso. Solo el
            // cambio vertical observado por la ruta puede activar los pulsos de Jump.
            bool waterAscentStep = st.WaterAscend;

            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (st.WaterTransition && (!stepStarted || waterWaypointValidationAtMs == 0L
                || nowMs - waterWaypointValidationAtMs >= 500L))
            {
                if (!ValidateWaterPathStep(ref st, out string waterStepReason))
                {
                    LogCd("astar-water-waypoint-invalid", 2f,
                        "A* mixto replanifica desde la posición física: " + waterStepReason
                        + "; paso=" + pathIdx + "; destino=" + st.Target);
                    Replan(waterStepReason, failedOutcome: DecisionLearningOutcome.WorldBlocked);
                    return;
                }
                waterWaypointValidationAtMs = nowMs;
                if (path != null && pathIdx >= 0 && pathIdx < path.Count) path[pathIdx] = st;
            }

            if (!stepStarted)
            {
                waterWaypointValidationAtMs = st.WaterTransition ? nowMs : 0L;
                stepStarted = true;
                stepStuck = false;
                stepJumpTriggered = false;
                stepWalkJumpRetried = false;
                stepNoProgress = 0;
                stepProg = 0;
                bool aquaticWaypoint = st.WaterTransition || st.Water;
                stepProgDistance = aquaticWaypoint
                    ? Math.Sqrt(Math.Pow(st.Target.X - p.X, 2) + Math.Pow(st.Target.Z - p.Z, 2))
                    : GuardNavStepDistance(st);
                stepProgPos = p;
                bool physicallyWet = entity.Swimming || entity.FeetInLiquid;
                bool wantsSwim = entity.Swimming || (physicallyWet
                    && ((st.Water && st.WaterDepth >= 2) || st.WaterShoreExit || waterEscapeActive));
                if (wantsSwim)
                {
                    swimming = true;
                    if (!swimAnimOn) StartWalkAnim("swim");
                }
                else
                {
                    // Agua de profundidad 1 es vadeo: caminar sin forzar nado. Si el
                    // waypoint entra en agua profunda, la animación comienza al tocarla.
                    swimming = false;
                    if (swimAnimOn) { swimAnimOn = false; StopAnim("swim"); }
                    StartWalkAnim(navSpeed >= 0.045f ? "sprint" : "walk");
                }

                if (st.Kind == StepKind.Door && st.Door != null)
                {
                    // Primero interactúa con la puerta/portón y confirma la apertura.
                    tai.PathTraverser.Stop();
                    bool stateKnown = TryGetDoorState(st.Door, out bool alreadyOpen);
                    doorOpenCommandSent = stateKnown && alreadyOpen;
                    if (doorOpenCommandSent && !IsFenceGate(sapi.World.BlockAccessor.GetBlock(st.Door)))
                        TrackDoorForClose(st.Door);
                    if (!doorOpenCommandSent && SetDoorState(st.Door, true))
                    {
                        TrackDoorForClose(st.Door);
                        doorOpenCommandSent = true;
                    }
                    doorWait = 0.45f;
                }
                else IssueWalk(st);
            }

            if (st.WaterTransition)
            {
                bool physicallyWetNow = entity.Swimming || entity.FeetInLiquid;
                bool wantsSwimNow = entity.Swimming || (physicallyWetNow
                    && ((st.Water && st.WaterDepth >= 2) || st.WaterShoreExit || waterEscapeActive));
                if (wantsSwimNow)
                {
                    swimming = true;
                    if (!swimAnimOn) StartWalkAnim("swim");
                }
                else if (!entity.Swimming)
                {
                    swimming = false;
                    if (swimAnimOn) { swimAnimOn = false; StopAnim("swim"); }
                }
            }

            if (st.WaterTransition && waterAscentStep)
            {
                waterAscendPulseCooldown = Math.Max(0f, waterAscendPulseCooldown - Math.Max(0f, dt));
                if (st.Target.Y > entity.Pos.Y + 0.50
                    && waterAscendPulseCooldown <= 0f && jumpTimer <= 0f)
                {
                    SetJump(true);
                    jumpTimer = 0.24f;
                    waterAscendPulseCooldown = 0.72f;
                }
                else if (st.Target.Y <= entity.Pos.Y + 0.35)
                {
                    waterAscendPulseCooldown = 0f;
                }
            }

            if (doorWait > 0)
            {
                doorWait -= dt;
                if (doorWait > 0) return;

                if (st.Kind == StepKind.Door && st.Door != null)
                {
                    // Si el bloque expone su estado, exigimos confirmación real de apertura.
                    // Si no lo expone, solo avanzamos cuando la interacción fue aceptada.
                    bool stateKnown = TryGetDoorState(st.Door, out bool isOpen);
                    if ((stateKnown && !isOpen) || (!stateKnown && !doorOpenCommandSent))
                    {
                        Replan("la puerta o el portón no confirmó la apertura",
                            failedOutcome: DecisionLearningOutcome.WorldBlocked);
                        return;
                    }
                }
                IssueWalk(st);
            }

            double dx = st.Target.X - p.X, dz = st.Target.Z - p.Z;
            double d = Math.Sqrt(dx * dx + dz * dz);
            bool last = pathIdx == path.Count - 1;
            // Una puerta no puede darse por atravesada con los márgenes amplios de
            // un paso normal: en una ruta de un solo paso eso cerraba la navegación
            // desde el lado de entrada sin mover al compañero. Exigir proximidad al
            // centro de la celda para que el WalkTowards anterior llegue a ejecutarse.
            // Las aproximaciones de combate marcadas como precisas deben respetar
            // el margen final solicitado; antes solo el Guardia aplicaba navStop y
            // Escolta/defensa cercana podían quedar a medio bloque del punto validado.
            double lastReach = navCombatPrecision ? Math.Min(0.5, Math.Max(0.05, navStop)) : 0.5;
            double reach = st.Kind == StepKind.Door || NextPathStepIsLeap()
                ? 0.12 : (st.Precise ? 0.10 : (last ? lastReach : 0.7));
            if (last && navCombatPrecision && st.Kind != StepKind.Door && !NextPathStepIsLeap())
                reach = Math.Min(reach, lastReach);
            // No avanzar un waypoint de descenso hasta tocar la superficie inferior:
            // de lo contrario el siguiente tramo puede comenzar mientras el NPC sigue
            // cayendo. En subidas se conserva la tolerancia específica de combate,
            // exploración y navegación normal.
            double stepHeightTolerance = st.Target.Y < p.Y - 0.3
                ? 0.35 // no avanzar al siguiente waypoint hasta aterrizar en la superficie inferior
                : (st.WaterTransition && (!st.Water || (waterAscentStep && st.Target.Y > p.Y + 0.35))
                    ? 0.35
                    : (fighting ? 0.5 : (IsGuardExplorationNavigation() ? 0.85 : 1.6)));
            if (d <= reach && Math.Abs(st.Target.Y - p.Y) <= stepHeightTolerance)
            {
                if (IsGuardExplorationNavigation() || IsGuardCombatNavigation())
                    Log("guard-nav paso completado: " + pathIdx + "; tipo=" + st.Kind + "; pos=" + p + "; destino=" + st.Target);
                ReportNavigationLearningStepSuccess(pathIdx);
                pathIdx++;
                stepStarted = false;
                waterWaypointValidationAtMs = 0L;
                stepJumpTriggered = false;
                stepWalkJumpRetried = false;
                if (pathIdx >= path.Count) FinishNav();
                return;
            }

            // A* treats a one-block surface rise as a normal walk edge. WalkTowards
            // cannot climb a full block by itself, so issue one short jump as the
            // combat follower reaches the edge. TryStand rechecks headroom and excludes
            // doors/ladders; this applies only while an active fight owns navigation.
            if (fighting && !st.Water && !stepJumpTriggered && st.Kind == StepKind.Walk
                && d <= 1.35)
            {
                if (TryStand((int)Math.Floor(st.Target.X), (int)Math.Floor(st.Target.Y + 0.05),
                    (int)Math.Floor(st.Target.Z), out double targetSurface,
                    out BlockPos stepDoor, out bool stepLadder)
                    && stepDoor == null && !stepLadder
                    && targetSurface > p.Y + 0.55 && targetSurface <= p.Y + 1.15)
                {
                    SetJump(true);
                    jumpTimer = Math.Max(jumpTimer, 0.28f);
                    stepJumpTriggered = true;
                    LogCd("combat-step-up-jump", 3f,
                        "salto la subida de un bloque indicada por la ruta de combate; destino=" + st.Target);
                }
            }

            // En combate del Guardia, medir el progreso hacia el waypoint y no el
            // movimiento físico genérico: moverse en dirección equivocada no debe
            // reiniciar el contador. Patrulla normal, exploración y otros trabajos
            // conservan el criterio histórico para no cambiar su comportamiento.
            stepProg += dt;
            if (stepProg >= 0.8f)
            {
                bool guardCombatTracking = IsGuardCombatNavigation();
                bool waterRouteTracking = st.WaterTransition || st.Water;
                bool physicallyStationary = stepProgPos != null && (waterRouteTracking
                    ? HorizontalDistanceSquared(p, stepProgPos) < (0.12d * 0.12d)
                    : p.DistanceTo(stepProgPos) < 0.12d);
                double currentStepDistance = 0;
                if (waterRouteTracking)
                {
                    // El NPC puede ganar altura por flotación/superficie sin avanzar
                    // hacia la orilla. El progreso acuático se mide solo en X/Z.
                    currentStepDistance = Math.Sqrt(
                        (st.Target.X - p.X) * (st.Target.X - p.X)
                        + (st.Target.Z - p.Z) * (st.Target.Z - p.Z));
                    bool advancedTowardWaypoint = !double.IsNaN(stepProgDistance)
                        && !double.IsInfinity(stepProgDistance)
                        && currentStepDistance <= stepProgDistance - 0.05d;
                    if (advancedTowardWaypoint) stepNoProgress = 0;
                    else stepNoProgress += stepProg;
                    stepProgDistance = currentStepDistance;
                }
                else if (guardCombatTracking)
                {
                    currentStepDistance = GuardNavStepDistance(st);
                    bool advancedTowardWaypoint = !double.IsNaN(stepProgDistance)
                        && !double.IsInfinity(stepProgDistance)
                        && currentStepDistance <= stepProgDistance - 0.05d;
                    if (advancedTowardWaypoint) stepNoProgress = 0;
                    else stepNoProgress += stepProg;
                    stepProgDistance = currentStepDistance;
                }
                else
                {
                    // Mantener sin cambios el detector de inmovilidad para rutas que
                    // no pertenecen al combate del Guardia ni a la salida acuática.
                    if (stepProgPos != null && p.DistanceTo(stepProgPos) < 0.12d)
                        stepNoProgress += stepProg;
                    else
                        stepNoProgress = 0;
                }
                stepProgPos = p;
                stepProg = 0;
                if (physicallyStationary && stepNoProgress >= 0.8f
                    && !waterRouteTracking
                    && st.Kind == StepKind.Walk && !stepWalkJumpRetried)
                {
                    // Un solo impulso de recuperación por waypoint plano. Si no funciona,
                    // el límite normal fuerza una replanificación en vez de saltar en bucle.
                    if (TryStand((int)Math.Floor(st.Target.X), (int)Math.Floor(st.Target.Y + 0.05),
                        (int)Math.Floor(st.Target.Z), out double targetSurface, out BlockPos obstacleDoor, out bool obstacleLadder)
                        && obstacleDoor == null && !obstacleLadder
                        && targetSurface >= p.Y - 0.20 && targetSurface <= p.Y + 0.50)
                    {
                        stepWalkJumpRetried = true;
                        SetJump(true);
                        jumpTimer = 0.25f;
                    }
                }

                double ddx = st.Target.X - p.X, ddz = st.Target.Z - p.Z;
                double dist = Math.Sqrt(ddx * ddx + ddz * ddz);

                float noProgressLimit = IsGuardCombatNavigation() ? 1.8f : 2.4f;
                if (stepNoProgress >= noProgressLimit || stepStuck)
                {
                    if (st.Kind == StepKind.Door && st.Door != null && SetDoorState(st.Door, true))
                        TrackDoorForClose(st.Door); // por si la puerta no se había abierto
                    string reason = stepStuck ? "el recorrido se atascó" : "sin progreso hacia el waypoint";
                    if (guardCombatTracking)
                        Log("guard-nav detectó falta de avance hacia el paso " + pathIdx
                            + "; distancia actual=" + currentStepDistance.ToString("0.00")
                            + "; tiempo sin acercamiento=" + stepNoProgress.ToString("0.0") + "s");
                    Replan(reason);
                }
            }
        }

        /// <summary>
        /// Ejecuta una transición Leap del A* compartido. Primero se coloca físicamente
        /// en el nodo de despegue exacto; después valida el corredor real y aplica el
        /// impulso físico 3D. No depende de una celda auxiliar de carrerilla, que podía
        /// quedar detrás de una pared o resultar inaccesible desde la ruta actual.
        /// </summary>
        void DoLeapStep(PathStep st, float dt)
        {
            Vec3d p = entity.Pos.XYZ;

            if (!stepStarted)
            {
                if (!TryValidateLeapStep(st, out string invalidReason))
                {
                    RejectLeapAndReplan(st, "A* invalidó la transición antes de acercarse: " + invalidReason);
                    return;
                }

                stepStarted = true;
                stepStuck = false;
                leapJumped = false;
                leapLeftGround = false;
                leapAlignCommanded = false;
                leapTimer = 0f;
                tai.PathTraverser.Stop();

                if (!entity.OnGround || HorizontalDistanceSquared(p, st.LeapFrom) > 0.12 * 0.12
                    || Math.Abs(p.Y - st.LeapFrom.Y) > 0.18)
                {
                    leapPhase = NavLeapPhase.AlignTakeoff;
                    if (entity.OnGround)
                    {
                        FaceTowards(st.LeapFrom.X, st.LeapFrom.Z);
                        StartWalkAnim("walk");
                        tai.PathTraverser.WalkTowards(st.LeapFrom, navSpeed, 0.05f,
                            () => { }, () => { stepStuck = true; });
                        leapAlignCommanded = true;
                    }
                    Log("A* alcanza el punto exacto de despegue antes de saltar: " + st.LeapFrom
                        + "; posición actual=" + p);
                    return;
                }

                StartLeapFlight(st, "desde plataforma validada");
                return;
            }

            leapTimer += dt;

            if (leapPhase == NavLeapPhase.AlignTakeoff)
            {
                p = entity.Pos.XYZ;
                if (entity.OnGround && HorizontalDistanceSquared(p, st.LeapFrom) <= 0.12 * 0.12
                    && Math.Abs(p.Y - st.LeapFrom.Y) <= 0.18)
                {
                    tai.PathTraverser.Stop();
                    stepStuck = false;
                    if (!TryValidateLeapStep(st, out string alignedReason))
                    {
                        RejectLeapAndReplan(st, "el terreno cambió al llegar al despegue: " + alignedReason);
                        return;
                    }
                    StartLeapFlight(st, "desde punto de despegue alineado");
                    return;
                }

                if (!entity.OnGround)
                {
                    // Si todavía está terminando una caída anterior, esperar a que la
                    // física confirme apoyo. No iniciar otro salto en el aire.
                    SetLeapMovementControls(false);
                    if (leapTimer > 0.75f)
                        RejectLeapAndReplan(st, "no recuperé apoyo físico antes del despegue");
                    return;
                }

                if (stepStuck || leapTimer > 2.5f)
                {
                    tai.PathTraverser.Stop();
                    RejectLeapAndReplan(st, "no pude alcanzar el centro seguro de despegue");
                    return;
                }

                FaceTowards(st.LeapFrom.X, st.LeapFrom.Z);
                if (!leapAlignCommanded)
                {
                    tai.PathTraverser.WalkTowards(st.LeapFrom, navSpeed, 0.05f,
                        () => { }, () => { stepStuck = true; });
                    leapAlignCommanded = true;
                }
                return;
            }

            if (leapPhase == NavLeapPhase.Airborne)
            {
                FaceLeapTowards(st.Target.X, st.Target.Z);

                if (!entity.OnGround)
                {
                    if (!leapLeftGround)
                    {
                        leapLeftGround = true;
                        SetJump(false);
                        jumpTimer = 0f;
                    }
                    MaintainLeapHorizontalVelocity(st, p);
                }

                if (leapLeftGround && entity.OnGround && leapTimer >= 0.08f)
                {
                    StopLeapHorizontalMotion();
                    SetJump(false);
                    jumpTimer = 0f;
                    if (TryConfirmLeapLanding(st))
                    {
                        SetLeapMovementControls(false);
                        tai.PathTraverser.Stop();
                        Log("A* confirmó aterrizaje en superficie segura; continúo la ruta en " + st.Target);
                        ReportNavigationLearningStepSuccess(pathIdx);
                        pathIdx++;
                        stepStarted = false;
                        stepStuck = false;
                        stepJumpTriggered = false;
                        leapJumped = false;
                        leapLeftGround = false;
                        leapAlignCommanded = false;
                        leapPhase = NavLeapPhase.None;
                        leapTimer = 0f;
                        leapDirectionUnitX = leapDirectionUnitZ = leapLaunchSpeed = leapFlightSeconds = 0.0;
                        leapPhysicsFrameTime = leapAirDragRetention = leapGroundDragRetention = 0.0;
                        if (pathIdx >= path.Count) FinishNav();
                    }
                    else
                    {
                        RejectLeapAndReplan(st, "aterricé fuera de la plataforma de destino; pos=" + entity.Pos.XYZ);
                    }
                    return;
                }

                if (leapTimer > 2.2f)
                    RejectLeapAndReplan(st, "no confirmé aterrizaje físico dentro del tiempo previsto; pos=" + entity.Pos.XYZ);
            }
        }

        void FaceLeapTowards(double x, double z)
        {
            float yaw = (float)Math.Atan2(x - entity.Pos.X, z - entity.Pos.Z);
            entity.Pos.Yaw = yaw;
            if (entity is EntityAgent agent) agent.BodyYaw = yaw;
        }

        bool ApplyLeap3DImpulse(PathStep st, Vec3d actualStart, out string reason)
        {
            reason = null;
            if (st.Target == null || actualStart == null)
            {
                reason = "faltan las posiciones físicas del salto";
                return false;
            }

            double dx = st.Target.X - actualStart.X;
            double dz = st.Target.Z - actualStart.Z;
            double distance = Math.Sqrt(dx * dx + dz * dz);
            double heightDiff = st.Target.Y - actualStart.Y;
            if (distance < 1.5 || distance > LeapMaxDistanceBlocks + 0.15)
            {
                reason = "la distancia horizontal real está fuera del alcance validado";
                return false;
            }

            // El servidor simula controlledphysics a 30 Hz, mientras Pos.Motion usa
            // bloques por 1/60 s. Replicamos el orden real de sus módulos: gravedad
            // (incluida la aceleración extra al caer) y después arrastre aéreo. Así el
            // impulso vertical llega a la plataforma según la misma curva que validó A*.
            const double motionUnitsPerSecond = 60.0;
            double physicsDt = GlobalConstants.PhysicsFrameTime > 0.001f
                ? GlobalConstants.PhysicsFrameTime : 1.0 / 30.0;
            double dtFactor = physicsDt * motionUnitsPerSecond;
            double gravityPerSecond = GlobalConstants.GravityPerSecond;
            double airDrag = GlobalConstants.AirDragAlways;
            JsonObject physicsAttributes = entity.Properties?.Attributes?["physics"];
            if (physicsAttributes != null)
            {
                gravityPerSecond *= physicsAttributes["gravityFactor"].AsDouble(1.0);
                double airDragFactor = physicsAttributes["airDragFallingFactor"].AsDouble(1.0);
                airDrag = 1.0 - (1.0 - airDrag) * airDragFactor;
            }

            double arcHeight = LeapArcHeight(distance, heightDiff);
            double nominalFlightSeconds = Math.Sqrt(8.0 * arcHeight
                / Math.Max(0.001, gravityPerSecond * motionUnitsPerSecond));
            if (nominalFlightSeconds < 0.10 || double.IsNaN(nominalFlightSeconds)
                || double.IsInfinity(nominalFlightSeconds))
            {
                reason = "no pude calcular un tiempo físico de vuelo válido";
                return false;
            }

            double dragPerFrame = Math.Pow(Math.Max(0.01, Math.Min(1.0, airDrag)), physicsDt * 33.0);
            int nominalFrames = Math.Max(6, (int)Math.Round(nominalFlightSeconds / physicsDt));
            int bestFrames = 0;
            double bestVerticalVelocity = 0.0;
            double bestFlightError = double.MaxValue;

            // Elegimos el tiempo discreto cuyo vuelo físico reproduce mejor la parábola
            // y(t)=dy*t+4*h*t*(1-t) comprobada por A*. Cada prueba integra el mismo
            // orden de módulos que Vintage Story; una bisección encuentra el impulso Y
            // que llega a la altura exacta de la plataforma, no una altura aproximada.
            for (int frames = Math.Max(6, nominalFrames - 3); frames <= nominalFrames + 3; frames++)
            {
                double lowVelocity = 0.0;
                double highVelocity = 0.35;
                if (SimulateLeapVerticalFlight(highVelocity, frames, physicsDt, dtFactor,
                    dragPerFrame, gravityPerSecond) < heightDiff)
                    continue;

                for (int iteration = 0; iteration < 36; iteration++)
                {
                    double midVelocity = (lowVelocity + highVelocity) * 0.5;
                    double endHeight = SimulateLeapVerticalFlight(midVelocity, frames, physicsDt,
                        dtFactor, dragPerFrame, gravityPerSecond);
                    if (endHeight > heightDiff) highVelocity = midVelocity;
                    else lowVelocity = midVelocity;
                }

                double candidateVelocity = (lowVelocity + highVelocity) * 0.5;
                double error = MeasureLeapVerticalArcError(candidateVelocity, frames, physicsDt,
                    dtFactor, dragPerFrame, gravityPerSecond, heightDiff, arcHeight);
                // Desempate muy leve hacia la duración nominal para evitar vuelos largos
                // cuando dos discretizaciones siguen la curva prácticamente igual.
                error += Math.Abs(frames - nominalFrames) * 0.00015;
                if (error < bestFlightError)
                {
                    bestFlightError = error;
                    bestFrames = frames;
                    bestVerticalVelocity = candidateVelocity;
                }
            }

            if (bestFrames <= 0 || bestVerticalVelocity <= 0.0
                || double.IsNaN(bestVerticalVelocity) || double.IsInfinity(bestVerticalVelocity))
            {
                reason = "la física vanilla no encontró un impulso vertical que alcance la plataforma";
                return false;
            }

            double flightSeconds = bestFrames * physicsDt;
            double verticalVelocity = bestVerticalVelocity;
            double horizontalVelocity = distance / (flightSeconds * motionUnitsPerSecond) * 1.04;
            double dirX = dx / distance;
            double dirZ = dz / distance;
            double vx = dirX * horizontalVelocity;
            double vz = dirZ * horizontalVelocity;

            if (double.IsNaN(vx) || double.IsInfinity(vx)
                || double.IsNaN(verticalVelocity) || double.IsInfinity(verticalVelocity)
                || double.IsNaN(vz) || double.IsInfinity(vz)
                || verticalVelocity <= 0.0 || horizontalVelocity <= 0.0)
            {
                reason = "el vector de impulso tridimensional no es válido";
                return false;
            }

            leapDirectionUnitX = dirX;
            leapDirectionUnitZ = dirZ;
            leapLaunchSpeed = horizontalVelocity;
            leapFlightSeconds = flightSeconds;
            leapPhysicsFrameTime = physicsDt;
            leapAirDragRetention = dragPerFrame;
            // PModuleOnGround keeps a 0.15 s coyote timer after leaving the
            // platform and applies 0.7 horizontal ground drag during that window.
            // PModuleMotionDrag still applies air drag afterwards in the same tick.
            // This does not cancel Y motion, but it strongly reduces X/Z.
            leapGroundDragRetention = Math.Pow(0.7, physicsDt * motionUnitsPerSecond) * dragPerFrame;
            // Sustituir la inercia previa evita que un giro o una caída anterior
            // desvíe el salto. La física del servidor aplica después gravedad y colisiones.
            entity.Pos.Motion.Set(vx, verticalVelocity, vz);
            return true;
        }

        static double SimulateLeapVerticalFlight(double initialVelocity, int frames,
            double physicsDt, double dtFactor, double dragPerFrame, double gravityPerSecond)
        {
            double y = 0.0;
            double motionY = initialVelocity;
            for (int frame = 0; frame < frames; frame++)
            {
                double gravity = (gravityPerSecond + Math.Max(0.0, -0.015 * motionY)) * physicsDt;
                motionY -= gravity;
                motionY *= dragPerFrame;
                y += motionY * dtFactor;
            }
            return y;
        }

        static double MeasureLeapVerticalArcError(double initialVelocity, int frames,
            double physicsDt, double dtFactor, double dragPerFrame, double gravityPerSecond,
            double heightDiff, double arcHeight)
        {
            double y = 0.0;
            double motionY = initialVelocity;
            double errorSquared = 0.0;
            for (int frame = 0; frame <= frames; frame++)
            {
                if (frame > 0)
                {
                    double gravity = (gravityPerSecond + Math.Max(0.0, -0.015 * motionY)) * physicsDt;
                    motionY -= gravity;
                    motionY *= dragPerFrame;
                    y += motionY * dtFactor;
                }

                if (frame == 0 || frame == frames) continue;
                double t = frame / (double)frames;
                double expectedY = heightDiff * t + 4.0 * arcHeight * t * (1.0 - t);
                double difference = y - expectedY;
                errorSquared += difference * difference;
            }
            return errorSquared / Math.Max(1, frames - 1);
        }

        void MaintainLeapHorizontalVelocity(PathStep st, Vec3d currentPosition)
        {
            if (st.Target == null || currentPosition == null || leapLaunchSpeed <= 0.0)
                return;

            double remainingAlong = (st.Target.X - currentPosition.X) * leapDirectionUnitX
                + (st.Target.Z - currentPosition.Z) * leapDirectionUnitZ;
            Vec3d motion = entity.Pos.Motion;
            if (remainingAlong <= 0.10)
            {
                motion.Set(0.0, motion.Y, 0.0);
                SetLeapMovementControls(false);
                return;
            }

            // PModuleOnGround conserva su coyote timer durante 0.15 s tras
            // dejar la plataforma. En ese intervalo aplica su fricción
            // horizontal de 0.7 por cada 1/60 s; después entra el arrastre aéreo.
            // Calcular la retención media de los ticks físicos restantes evita que
            // la velocidad horizontal desaparezca antes de cruzar el hueco.
            double remainingTime = Math.Max(0.08, leapFlightSeconds - leapTimer);
            double frameTime = leapPhysicsFrameTime > 0.001 ? leapPhysicsFrameTime : 1.0 / 30.0;
            double remainingTicks = Math.Max(1.0, remainingTime / frameTime);
            double coyoteSecondsRemaining = Math.Max(0.0, 0.15 - leapTimer);
            double groundTicks = Math.Min(remainingTicks, coyoteSecondsRemaining / frameTime);
            double airTicks = Math.Max(0.0, remainingTicks - groundTicks);
            double averageRetention = (groundTicks * leapGroundDragRetention
                + airTicks * leapAirDragRetention) / remainingTicks;
            averageRetention = Math.Max(0.05, Math.Min(1.0, averageRetention));
            double requiredSpeed = remainingAlong / (remainingTime * 60.0 * averageRetention);
            double commandedSpeed = Math.Min(0.18, Math.Max(0.0, requiredSpeed * 1.03));
            motion.Set(leapDirectionUnitX * commandedSpeed, motion.Y,
                leapDirectionUnitZ * commandedSpeed);
            SetLeapMovementControls(false);
            SetJump(false);
            jumpTimer = 0f;
        }

        void StopLeapHorizontalMotion()
        {
            if (entity == null) return;
            Vec3d motion = entity.Pos.Motion;
            motion.Set(0.0, motion.Y, 0.0);
            SetLeapMovementControls(false);
        }

        void StartLeapFlight(PathStep st, string launchMode)
        {
            if (leapPhase == NavLeapPhase.Airborne) return;
            if (!entity.OnGround)
            {
                RejectLeapAndReplan(st, "la física no confirmó apoyo al iniciar el salto");
                return;
            }

            PrepNav();
            Vec3d actualStart = entity.Pos.XYZ.Clone();
            if (!IsLeapTrajectoryClear(actualStart, st.Target, out string trajectoryReason))
            {
                RejectLeapAndReplan(st, "la trayectoria real quedó obstruida antes del impulso: " + trajectoryReason);
                return;
            }

            FaceLeapTowards(st.Target.X, st.Target.Z);
            SetLeapMovementControls(false);
            SetJump(false);
            jumpTimer = 0f;
            if (!ApplyLeap3DImpulse(st, actualStart, out string impulseReason))
            {
                RejectLeapAndReplan(st, "no pude aplicar el impulso tridimensional: " + impulseReason);
                return;
            }

            leapJumped = true;
            leapLeftGround = false;
            leapPhase = NavLeapPhase.Airborne;
            leapTimer = 0f;
            Vec3d launchMotion = entity.Pos.Motion;
            Log("A* ejecuta Leap con impulso físico 3D: distancia="
                + Math.Sqrt((st.Target.X - actualStart.X) * (st.Target.X - actualStart.X)
                    + (st.Target.Z - actualStart.Z) * (st.Target.Z - actualStart.Z)).ToString("0.00")
                + "; velocidadXYZ=(" + launchMotion.X.ToString("0.000") + ","
                + launchMotion.Y.ToString("0.000") + "," + launchMotion.Z.ToString("0.000") + ")"
                + "; vuelo=" + leapFlightSeconds.ToString("0.000") + "s"
                + "; inicio=" + launchMode
                + "; salida=" + actualStart + "; aterrizaje=" + st.Target);
        }

        void SetLeapMovementControls(bool moving)
        {
            if (entity is EntityAgent agent)
            {
                agent.Controls.Forward = moving;
                agent.Controls.Sprint = moving;
                agent.ServerControls.Forward = moving;
                agent.ServerControls.Sprint = moving;
            }
        }

        static double HorizontalDistanceSquared(Vec3d a, Vec3d b)
        {
            double dx = a.X - b.X, dz = a.Z - b.Z;
            return dx * dx + dz * dz;
        }

        bool TryConfirmLeapLanding(PathStep st)
        {
            if (!entity.OnGround || st.Target == null) return false;
            PrepNav();

            Vec3d p = entity.Pos.XYZ;
            int targetCellX = (int)Math.Floor(st.Target.X);
            int targetCellZ = (int)Math.Floor(st.Target.Z);
            if ((int)Math.Floor(p.X) != targetCellX || (int)Math.Floor(p.Z) != targetCellZ
                || Math.Abs(p.Y - st.Target.Y) > 0.48) return false;

            int x = (int)Math.Floor(p.X);
            int y = (int)Math.Floor(p.Y + 0.05);
            int z = (int)Math.Floor(p.Z);
            TerrainSample underNpc = InspectTerrain(x, y, z);
            if (!underNpc.Standable || !underNpc.Supported || underNpc.Liquid
                || underNpc.Ladder || underNpc.Door
                || Math.Abs(underNpc.Surface - st.Target.Y) > 0.45) return false;

            int tx = (int)Math.Floor(st.Target.X);
            int ty = (int)Math.Floor(st.Target.Y + 0.001);
            int tz = (int)Math.Floor(st.Target.Z);
            TerrainSample landing = InspectTerrain(tx, ty, tz);
            if (!landing.Standable || !landing.Supported || landing.Liquid
                || landing.Ladder || landing.Door
                || Math.Abs(landing.Surface - st.Target.Y) > 0.15) return false;

            return true;
        }

        void RejectLeapAndReplan(PathStep st, string reason)
        {
            bool leapWasLaunched = leapJumped || leapLeftGround;
            DecisionLearningOutcome failureOutcome = leapWasLaunched
                ? DecisionLearningOutcome.ExecutionFailure : DecisionLearningOutcome.WorldBlocked;
            ReportNavigationLearningFailure(pathIdx, failureOutcome);
            SetLeapMovementControls(false);
            SetJump(false);
            jumpTimer = 0f;
            if (st.LeapFrom != null && st.Target != null)
            {
                int fromX = (int)Math.Floor(st.LeapFrom.X);
                int fromZ = (int)Math.Floor(st.LeapFrom.Z);
                int fromY = (int)Math.Floor(st.LeapFrom.Y + 0.001);
                int toX = (int)Math.Floor(st.Target.X);
                int toY = (int)Math.Floor(st.Target.Y + 0.001);
                int toZ = (int)Math.Floor(st.Target.Z);
                blockedLeapEdges.Add((fromX, fromY, fromZ, toX, toY, toZ));
            }
            Log("A* descarta esta transición de salto y busca otra ruta: " + reason
                + "; despegue=" + st.LeapFrom + "; aterrizaje=" + st.Target);
            StopLeapHorizontalMotion();
            leapJumped = false;
            leapLeftGround = false;
            leapAlignCommanded = false;
            leapPhase = NavLeapPhase.None;
            leapTimer = 0f;
            leapDirectionUnitX = leapDirectionUnitZ = leapLaunchSpeed = leapFlightSeconds = 0.0;
            leapPhysicsFrameTime = leapAirDragRetention = leapGroundDragRetention = 0.0;
            Replan(reason, blockFailedStep: false, failedOutcome: failureOutcome);
        }

        bool TryValidateLeapStep(PathStep st, out string reason)
        {
            reason = null;
            if (st.LeapFrom == null || st.Target == null
                || st.LeapGapCells < 1 || st.LeapGapCells > LeapMaxGapCells
                || (st.LeapDirectionX == 0 && st.LeapDirectionZ == 0)
                || Math.Abs(st.LeapDirectionX) > 1 || Math.Abs(st.LeapDirectionZ) > 1)
            {
                reason = "metadatos de salto incompletos";
                return false;
            }

            int travelCells = st.LeapGapCells + 1;
            int expectedDx = st.LeapDirectionX * travelCells;
            int expectedDz = st.LeapDirectionZ * travelCells;
            int actualDx = (int)Math.Floor(st.Target.X) - (int)Math.Floor(st.LeapFrom.X);
            int actualDz = (int)Math.Floor(st.Target.Z) - (int)Math.Floor(st.LeapFrom.Z);
            double horizontalDistance = Math.Sqrt(actualDx * actualDx + actualDz * actualDz);
            if (actualDx != expectedDx || actualDz != expectedDz
                || horizontalDistance > LeapMaxDistanceBlocks + 0.001)
            {
                reason = "la distancia o dirección del salto supera el alcance permitido";
                return false;
            }

            PrepNav();
            int sx = (int)Math.Floor(st.LeapFrom.X);
            int sy = (int)Math.Floor(st.LeapFrom.Y + 0.001);
            int sz = (int)Math.Floor(st.LeapFrom.Z);
            TerrainSample takeoff = InspectTerrain(sx, sy, sz);
            if (!takeoff.Standable || !takeoff.Supported || takeoff.Liquid
                || takeoff.Ladder || takeoff.Door
                || Math.Abs(takeoff.Surface - st.LeapFrom.Y) > 0.15)
            {
                reason = "la plataforma de despegue ya no es segura";
                return false;
            }

            for (int i = 1; i <= st.LeapGapCells; i++)
            {
                if (!TryInspectLeapGapColumn(sx + st.LeapDirectionX * i, sy,
                    sz + st.LeapDirectionZ * i, st.LeapFrom.Y, out string gapReason))
                {
                    reason = "celda " + i + " del hueco: " + gapReason;
                    return false;
                }
            }

            int lx = (int)Math.Floor(st.Target.X);
            int ly = (int)Math.Floor(st.Target.Y + 0.001);
            int lz = (int)Math.Floor(st.Target.Z);
            TerrainSample landing = InspectTerrain(lx, ly, lz);
            if (!landing.Standable || !landing.Supported || landing.Liquid
                || landing.Ladder || landing.Door
                || Math.Abs(landing.Surface - st.Target.Y) > 0.15)
            {
                reason = "la plataforma de aterrizaje ya no es transitable";
                return false;
            }

            double heightDiff = landing.Surface - takeoff.Surface;
            if (heightDiff < -LeapMaxDrop || heightDiff > LeapMaxRise)
            {
                reason = "la diferencia de altura supera el límite seguro";
                return false;
            }

            // Revalidar el arco con la posición física actual cuando ya estamos
            // alineados; durante la búsqueda se usa el centro del nodo de despegue.
            Vec3d trajectoryStart = st.LeapFrom;
            Vec3d current = entity.Pos.XYZ;
            if (entity.OnGround && HorizontalDistanceSquared(current, st.LeapFrom) <= 0.12 * 0.12
                && Math.Abs(current.Y - st.LeapFrom.Y) <= 0.18)
                trajectoryStart = current;

            if (!IsLeapTrajectoryClear(trajectoryStart, st.Target, out string trajectoryReason))
            {
                reason = trajectoryReason;
                return false;
            }
            return true;
        }

        /// <summary>Escalera de mano / trampilla: sube o baja centrado en la escalera.</summary>
        void DoClimb(PathStep st, float dt)
        {
            Vec3d p = entity.Pos.XYZ;
            if (IsGuardCombatNavigation()) guardCombatClimbTransition = true;

            if (!stepStarted)
            {
                stepStarted = true;
                stepProg = 0;
                tai.PathTraverser.Stop();
                StartWalkAnim("climbup");
                if (st.Door != null)
                {
                    bool opened = SetDoorState(st.Door, true);
                    if (opened || (!IsFenceGate(sapi.World.BlockAccessor.GetBlock(st.Door))
                        && DoorStateMatches(st.Door, true))) TrackDoorForClose(st.Door);
                    doorWait = 0.6f;
                }
            }

            if (doorWait > 0) { doorWait -= dt; return; }

            // si lo siguiente es salir a una plataforma más alta, sigue subiendo hasta su altura
            double goalY = st.Target.Y;
            if (st.Kind == StepKind.ClimbUp && pathIdx + 1 < path.Count)
            {
                PathStep next = path[pathIdx + 1];
                if (next.Kind != StepKind.ClimbUp && next.Kind != StepKind.ClimbDown && next.Target.Y > goalY) goalY = next.Target.Y + 0.02;
            }
            double dy = goalY - p.Y;
            double move = Math.Sign(dy) * Math.Min(Math.Abs(dy), 2.3 * dt);
            double k = Math.Min(1.0, dt * 10);
            entity.TeleportToDouble(p.X + (st.Target.X - p.X) * k, p.Y + move, p.Z + (st.Target.Z - p.Z) * k);
            entity.Pos.Motion.Set(0, 0, 0);

            if (Math.Abs(dy) <= 0.1)
            {
                if (IsGuardExplorationNavigation() || IsGuardCombatNavigation())
                    Log("guard-nav escalera completada: " + st.Kind + "; pos=" + entity.Pos.XYZ + "; nivelObjetivo=" + goalY.ToString("0.00"));
                ReportNavigationLearningStepSuccess(pathIdx);
                pathIdx++;
                stepStarted = false;
                // Una ruta vertical puede contener varios pasos consecutivos de escalera.
                // Mantener la protección entre ellos y liberarla solo al llegar al primer
                // paso no vertical, que representa la salida hacia la plataforma.
                bool nextStepContinuesClimb = pathIdx < path.Count
                    && (path[pathIdx].Kind == StepKind.ClimbUp || path[pathIdx].Kind == StepKind.ClimbDown);
                if (!nextStepContinuesClimb) guardCombatClimbTransition = false;
                StopWalkAnim();
                if (pathIdx >= path.Count) FinishNav();
                return;
            }

            stepProg += dt;
            float climbTimeout = IsGuardCombatNavigation() ? 7f : 12f;
            if (stepProg > climbTimeout) Replan("escalera sin terminar");
        }

        // =====================================================================
        // A*
        // =====================================================================
        bool IsAStarGoalNode(NodeRec node, Vec3d destination, double horizontalTolerance,
            double heightTolerance, bool destinationWater)
        {
            if (node == null || destination == null) return false;
            double dx = node.X + 0.5d - destination.X;
            double dz = node.Z + 0.5d - destination.Z;
            if (Math.Sqrt(dx * dx + dz * dz) > horizontalTolerance) return false;
            int destinationX = (int)Math.Floor(destination.X);
            int destinationZ = (int)Math.Floor(destination.Z);
            if (node.Water)
            {
                // Un destino acuático puede estar sumergido por debajo de la superficie;
                // basta con llegar a esa columna segura. No aceptar una orilla como meta.
                return destinationWater && destinationX == node.X && destinationZ == node.Z;
            }
            if (destinationWater) return false;
            return Math.Abs(node.Surface - destination.Y) <= heightTolerance;
        }

        const double LeapTravelCostFactor = 0.90;

        static double Heur(int x, int y, int z, Vec3d to, bool destinationWater = false)
        {
            double dx = x + 0.5 - to.X, dz = z + 0.5 - to.Z;
            // A* admite aristas Leap con un coste horizontal mínimo del 90 % de
            // su recorrido físico. Escalar la heurística por el mismo factor la
            // mantiene admisible. Para un destino sumergido la llegada es por columna,
            // no por altura exacta, por lo que se omite el término vertical.
            return LeapTravelCostFactor * Math.Sqrt(dx * dx + dz * dz)
                + (destinationWater ? 0d : 0.05 * Math.Abs(y - to.Y));
        }

        bool BeginIncrementalPathSearch(IncrementalPathSearchState state, Vec3d from, Vec3d to,
            double tol, double goalHeightTolerance = 1.25d, double learningPenalty = 0.35d,
            bool respectBlockedCells = false, System.Func<Vec3d, bool> nodeFilter = null,
            bool requireDifferentStartNodeAsGoal = false, bool snapshotBlockedCells = false)
        {
            if (state == null || from == null || to == null) return false;
            PrepNav();
            NodeRec start = StartNode(from, null, nodeFilter);
            if (start == null)
            {
                lastPlanNoStart = true;
                return false;
            }

            state.All.Clear();
            state.Open.Clear();
            state.Edges.Clear();
            state.Destination = to.Clone();
            state.DestinationIsWater = IsWaterDestination(to);
            state.Tolerance = tol;
            state.GoalHeightTolerance = Math.Max(0.1d, Math.Min(1.25d, goalHeightTolerance));
            state.LearningPenalty = Math.Max(0d, Math.Min(2.5d, learningPenalty));
            state.RespectBlockedCells = respectBlockedCells;
            state.NodeFilter = nodeFilter;
            state.RequireDifferentStartNodeAsGoal = requireDifferentStartNodeAsGoal;
            state.GoalPredicate = null;
            state.UseZeroHeuristic = false;
            state.BlockedCellsSnapshot = snapshotBlockedCells
                ? new HashSet<(int, int, int)>(blockedCells) : null;
            state.Expanded = 0;
            state.LastDequeued = 0;
            state.Completed = false;
            state.Learning = new NavigationLearningSearchCache();
            start.G = 0;
            start.F = Heur(start.X, start.Y, start.Z, to, state.DestinationIsWater);
            state.All[(start.X, start.Y, start.Z)] = start;
            state.Open.Enqueue(start, start.F);
            lastPlanNoStart = false;
            return true;
        }

        /// <summary>
        /// Avanza una búsqueda A* compartida sin bloquear un tick con todo el recorrido.
        /// Devuelve true cuando terminó (con ruta o sin ella), false si debe continuar.
        /// </summary>
        bool AdvanceIncrementalPathSearch(IncrementalPathSearchState state, int expansionsPerTick,
            int maxTotalExpansions, out List<PathStep> foundPath)
        {
            foundPath = null;
            if (state == null || state.Completed) return true;
            state.LastDequeued = 0;
            PrepNav();
            long budgetTick = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (incrementalPathBudgetTickMs != budgetTick)
            {
                incrementalPathBudgetTickMs = budgetTick;
                incrementalPathBudgetRemaining = IncrementalPathExpansionsPerTickShared;
            }
            int requestedBudget = Math.Max(1, Math.Min(1000, expansionsPerTick));
            int budget = Math.Min(requestedBudget, Math.Max(0, incrementalPathBudgetRemaining));
            int totalLimit = Math.Max(1, Math.Min(MaxIncrementalPathExpansions, maxTotalExpansions));
            int dequeuedThisTick = 0;
            if (budget <= 0) return false;

            while (state.Open.Count > 0 && dequeuedThisTick < budget
                && state.Expanded < totalLimit)
            {
                NodeRec current = state.Open.Dequeue();
                dequeuedThisTick++;
                if (current.Closed) continue;
                current.Closed = true;
                state.Expanded++;

                double dx = current.X + 0.5 - state.Destination.X;
                double dz = current.Z + 0.5 - state.Destination.Z;
                bool reachedGoal = state.GoalPredicate != null
                    ? state.GoalPredicate(current)
                    : IsAStarGoalNode(current, state.Destination, state.Tolerance, state.GoalHeightTolerance, state.DestinationIsWater);
                if ((!state.RequireDifferentStartNodeAsGoal || current.Parent != null) && reachedGoal)
                {
                    var nodes = new List<NodeRec>();
                    for (NodeRec node = current; node != null; node = node.Parent) nodes.Add(node);
                    nodes.Reverse();
                    foundPath = BuildSteps(nodes, state.NodeFilter);
                    state.LastDequeued = dequeuedThisTick;
                    state.Completed = true;
                    incrementalPathBudgetRemaining = Math.Max(0,
                        incrementalPathBudgetRemaining - dequeuedThisTick);
                    return true;
                }

                state.Edges.Clear();
                Expand(current, state.Edges);
                foreach (Edge edge in state.Edges)
                {
                    var key = (edge.X, edge.Y, edge.Z);
                    Vec3d edgePosition = new Vec3d(edge.X + 0.5, edge.Surface, edge.Z + 0.5);
                    if (state.NodeFilter != null && !state.NodeFilter(edgePosition)) continue;
                    HashSet<(int, int, int)> blockedSnapshot = state.BlockedCellsSnapshot;
                    if (state.RespectBlockedCells
                        && (blockedSnapshot != null ? blockedSnapshot.Contains(key) : blockedCells.Contains(key))) continue;
                    bool waterTransition = current.Water || edge.Water;
                    double learnedPenalty = waterTransition
                        ? GetWaterTransitionSearchPenalty(state.Learning, current, edge, 0.75d)
                        : GetNavigationSearchRiskPenalty(state.Learning, current, edge, state.LearningPenalty);
                    double baseG = current.G + edge.Cost;
                    // Las aristas acuáticas llevan su coste físico/riesgo propio y la
                    // predicción WaterTransition; no sumar otra vez el riesgo líquido terrestre.
                    double terrainPenalty = waterTransition ? 0d : TerrainEdgePenalty(current, edge);
                    double g = baseG + learnedPenalty + terrainPenalty;
                    if (state.All.TryGetValue(key, out NodeRec next))
                    {
                        if (next.Closed) continue;
                        if (g >= next.G)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        next = new NodeRec { X = edge.X, Y = edge.Y, Z = edge.Z };
                        state.All[key] = next;
                    }
                    next.G = g;
                    next.F = g + (state.UseZeroHeuristic ? 0d
                        : Heur(edge.X, edge.Y, edge.Z, state.Destination, state.DestinationIsWater));
                    next.Parent = current;
                    next.Surface = edge.Surface;
                    next.Kind = edge.Kind;
                    next.Door = edge.Door;
                    next.Ladder = edge.Ladder;
                    next.SurfaceConnector = edge.SurfaceConnector;
                    next.Water = edge.Water;
                    next.WaterDepth = edge.Water ? edge.WaterDepth : 0;
                    next.WaterAscend = edge.WaterAscend;
                    state.Open.Enqueue(next, next.F);
                }
            }

            state.LastDequeued = dequeuedThisTick;
            incrementalPathBudgetRemaining = Math.Max(0,
                incrementalPathBudgetRemaining - dequeuedThisTick);
            if (state.Open.Count == 0 || state.Expanded >= totalLimit)
            {
                state.Completed = true;
                return true;
            }
            return false;
        }

        List<PathStep> FindPath(Vec3d from, Vec3d to, double tol)
        {
            return FindPath(from, to, tol, MaxExpand, null);
        }

        List<PathStep> FindPath(Vec3d from, Vec3d to, double tol, int expansionLimit)
        {
            return FindPath(from, to, tol, expansionLimit, null);
        }

        List<PathStep> FindPath(Vec3d from, Vec3d to, double tol, int expansionLimit, NavSearchStats stats,
            bool requireDifferentStartNodeAsGoal = false, System.Func<Vec3d, bool> nodeFilter = null,
            double? goalHeightToleranceOverride = null, bool requireStartNodeSameHorizontalCell = false)
        {
            PrepNav();
            if (stats != null) stats.Outcome = "buscando";
            bool destinationIsWater = IsWaterDestination(to);
            NodeRec start = StartNode(from, stats, nodeFilter, requireStartNodeSameHorizontalCell);
            if (start == null)
            {
                lastPlanNoStart = true;
                if (stats != null) stats.Outcome = "sin-nodo-inicial";
                return null;
            }
            if (stats != null) stats.StartNode = "(" + start.X + "," + start.Y + "," + start.Z + ") superficie="
                + start.Surface.ToString("0.00") + " escalera=" + start.Ladder + " conector=" + start.SurfaceConnector;
            var all = new Dictionary<(int, int, int), NodeRec>();
            var open = new PriorityQueue<NodeRec, double>();
            start.G = 0;
            start.F = Heur(start.X, start.Y, start.Z, to, destinationIsWater);
            all[(start.X, start.Y, start.Z)] = start;
            open.Enqueue(start, start.F);

            var edges = new List<Edge>(32);
            var learningSearch = new NavigationLearningSearchCache();
            NodeRec goal = null;
            int expanded = 0;

            int safeExpansionLimit = Math.Max(1, Math.Min(MaxExpand, expansionLimit));
            double goalHeightTolerance = goalHeightToleranceOverride.HasValue
                ? Math.Max(0.1, Math.Min(1.25, goalHeightToleranceOverride.Value))
                : (IsGuardExplorationNavigation() ? 0.75 : 1.25);
            while (open.Count > 0 && expanded < safeExpansionLimit)
            {
                NodeRec cur = open.Dequeue();
                if (cur.Closed) continue;
                cur.Closed = true;
                expanded++;
                if (stats != null)
                {
                    stats.Expanded++;
                    stats.PeakOpen = Math.Max(stats.PeakOpen, open.Count);
                    double chx = cur.X + 0.5 - to.X, chz = cur.Z + 0.5 - to.Z;
                    double ch = Math.Sqrt(chx * chx + chz * chz) + 0.6 * Math.Abs(cur.Surface - to.Y);
                    if (ch < stats.ClosestHeuristic)
                    {
                        stats.ClosestHeuristic = ch;
                        stats.ClosestNode = "(" + cur.X + "," + cur.Y + "," + cur.Z + ") sup=" + cur.Surface.ToString("0.00");
                    }
                }

                double hx = cur.X + 0.5 - to.X, hz = cur.Z + 0.5 - to.Z;
                // No considerar llegado al jugador si está cerca en horizontal pero
                // permanece en otro nivel (por ejemplo, arriba de una cueva o agujero).
                bool withinGoalTolerance = IsAStarGoalNode(cur, to, tol, goalHeightTolerance, destinationIsWater);
                bool isStartNode = cur.Parent == null;
                if (withinGoalTolerance && requireDifferentStartNodeAsGoal && isStartNode)
                {
                    // La posición continua aún no ha llegado al waypoint, pero el centro
                    // de la celda inicial cae dentro de la tolerancia geométrica de A*.
                    // En exploración y combate del Guardia se exige otro nodo alcanzable;
                    // el resto de trabajos conserva el criterio preexistente.
                    if (stats != null) stats.StartGoalRejected++;
                }
                else if (withinGoalTolerance)
                {
                    goal = cur;
                    if (stats != null) stats.GoalNode = "(" + cur.X + "," + cur.Y + "," + cur.Z + ") sup=" + cur.Surface.ToString("0.00");
                    break;
                }

                edges.Clear();
                Expand(cur, edges, stats);
                foreach (Edge e in edges)
                {
                    if (nodeFilter != null
                        && !nodeFilter(new Vec3d(e.X + 0.5, e.Surface, e.Z + 0.5)))
                        continue;
                    var key = (e.X, e.Y, e.Z);
                    if (blockedCells.Contains(key))
                    {
                        if (stats != null) stats.BlockedEdges++;
                        continue;
                    }

                    bool waterTransition = cur.Water || e.Water;
                    double learnedPenalty = waterTransition
                        ? GetWaterTransitionSearchPenalty(learningSearch, cur, e, 0.75d)
                        : GetNavigationSearchRiskPenalty(learningSearch, cur, e, 0.40d);
                    double baseG = cur.G + e.Cost;
                    double terrainPenalty = waterTransition ? 0d : TerrainEdgePenalty(cur, e);
                    double g = baseG + learnedPenalty + terrainPenalty;
                    if (all.TryGetValue(key, out NodeRec nn))
                    {
                        if (nn.Closed) continue;
                        if (g >= nn.G)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        nn = new NodeRec { X = e.X, Y = e.Y, Z = e.Z };
                        all[key] = nn;
                    }
                    nn.G = g;
                    nn.F = g + Heur(e.X, e.Y, e.Z, to, destinationIsWater);
                    nn.Parent = cur;
                    nn.Surface = e.Surface;
                    nn.Kind = e.Kind;
                    nn.Door = e.Door;
                    nn.Ladder = e.Ladder;
                    nn.SurfaceConnector = e.SurfaceConnector;
                    nn.Water = e.Water;
                    nn.WaterDepth = e.Water ? e.WaterDepth : 0;
                    nn.WaterAscend = e.WaterAscend;
                    open.Enqueue(nn, nn.F);
                }
            }

            if (goal == null)
            {
                if (stats != null) stats.Outcome = expanded >= safeExpansionLimit ? "limite-expansiones" : "frontera-agotada";
                return null;
            }
            if (stats != null) stats.Outcome = "ruta-encontrada";

            var nodes = new List<NodeRec>();
            for (NodeRec n = goal; n != null; n = n.Parent) nodes.Add(n);
            nodes.Reverse();
            return BuildSteps(nodes, nodeFilter);
        }

        static PathStep StepOf(NodeRec n)
        {
            StepKind k = n.Kind;
            if (k == StepKind.Walk && n.Door != null) k = StepKind.Door;
            var step = new PathStep
            {
                Target = new Vec3d(n.X + 0.5, n.Surface, n.Z + 0.5),
                Kind = k,
                Door = n.Door,
                Precise = n.SurfaceConnector,
                Water = n.Water,
                WaterDepth = n.WaterDepth,
                WaterAscend = n.WaterAscend,
                WaterTransition = n.Water || (n.Parent != null && n.Parent.Water),
                WaterFromDepth = n.Parent != null && n.Parent.Water ? n.Parent.WaterDepth : 0,
                WaterFromPosition = n.Parent != null && n.Parent.Water
                    ? new Vec3d(n.Parent.X + 0.5d, n.Parent.Surface, n.Parent.Z + 0.5d) : null,
                WaterShoreExit = !n.Water && n.Parent != null && n.Parent.Water
            };

            if (k == StepKind.Leap && n.Parent != null)
            {
                int dx = Math.Sign(n.X - n.Parent.X);
                int dz = Math.Sign(n.Z - n.Parent.Z);
                int distance = Math.Max(Math.Abs(n.X - n.Parent.X), Math.Abs(n.Z - n.Parent.Z));
                step.LeapFrom = new Vec3d(n.Parent.X + 0.5, n.Parent.Surface, n.Parent.Z + 0.5);
                step.LeapDirectionX = dx;
                step.LeapDirectionZ = dz;
                step.LeapGapCells = Math.Max(1, distance - 1);
            }
            return step;
        }

        static bool Plain(NodeRec n, NodeRec anchor)
        {
            // No comprimir segmentos acuáticos: cada arista agua-agua/agua-tierra
            // debe conservar su propio origen, profundidad y resultado de ejecución.
            if (n.Water || anchor.Water) return false;
            return n.Kind == StepKind.Walk && n.Door == null && !n.Ladder && !anchor.Ladder
                && !n.SurfaceConnector && !anchor.SurfaceConnector
                && Math.Abs(n.Surface - anchor.Surface) <= 0.05;
        }

        /// <summary>
        /// Convierte los nodos en pasos. Comprime solo tramos rectos y redondea giros de 90 grados
        /// únicamente cuando el volumen completo del compañero queda libre durante todo el barrido.
        /// Si no hay espacio suficiente, conserva el waypoint original.
        /// </summary>
        List<PathStep> BuildSteps(List<NodeRec> nodes, System.Func<Vec3d, bool> nodeFilter = null)
        {
            var raw = new List<PathStep>();
            NodeRec anchor = nodes[0];
            int idx = 1;
            while (idx < nodes.Count)
            {
                NodeRec n = nodes[idx];
                if (!Plain(n, anchor))
                {
                    PathStep step = StepOf(n);
                    // El nodo inicial acuático representa la columna/superficie segura,
                    // no la profundidad instantánea del cuerpo. Si el NPC empieza
                    // sumergido, el primer waypoint debe conservar la orden de ascenso
                    // aunque la superficie de ambas columnas sea prácticamente igual.
                    if (idx == 1 && nodes[0].Water && step.WaterTransition
                        && entity?.Pos != null && step.Target.Y > entity.Pos.Y + 0.45d)
                        step.WaterAscend = true;
                    raw.Add(step);
                    anchor = n;
                    idx++;
                    continue;
                }

                int dirX = Math.Sign(n.X - anchor.X);
                int dirZ = Math.Sign(n.Z - anchor.Z);
                int far = idx;
                for (int k = idx + 1; k < nodes.Count; k++)
                {
                    NodeRec prev = nodes[k - 1];
                    NodeRec m = nodes[k];
                    if (!Plain(m, anchor)) break;
                    int stepX = Math.Sign(m.X - prev.X);
                    int stepZ = Math.Sign(m.Z - prev.Z);
                    if (stepX != dirX || stepZ != dirZ) break;
                    bool lineClear = anchor.Water ? WaterLineClear(anchor, m) : LineClear(anchor, m);
                    if (!lineClear) break;
                    far = k;
                }
                raw.Add(StepOf(nodes[far]));
                anchor = nodes[far];
                idx = far + 1;
            }

            if (raw.Count == 0) return raw;

            var result = new List<PathStep>(raw.Count + 8);
            Vec3d routeStart = new Vec3d(nodes[0].X + 0.5, nodes[0].Surface, nodes[0].Z + 0.5);
            for (int i = 0; i < raw.Count; i++)
            {
                if (i < raw.Count - 1)
                {
                    Vec3d incoming = i == 0 ? routeStart : raw[i - 1].Target;
                    PathStep corner = raw[i];
                    PathStep next = raw[i + 1];
                    if (!corner.Water && !next.Water
                        && corner.Kind == StepKind.Walk && next.Kind == StepKind.Walk
                        && !corner.Precise && !next.Precise
                        && Math.Abs(incoming.Y - corner.Target.Y) <= 0.05
                        && Math.Abs(next.Target.Y - corner.Target.Y) <= 0.05
                        && TryBuildRoundedCorner(incoming, corner.Target, next.Target, out List<Vec3d> curve))
                    {
                        bool curveInsideFilter = true;
                        if (nodeFilter != null)
                        {
                            foreach (Vec3d point in curve)
                            {
                                if (nodeFilter(point)) continue;
                                curveInsideFilter = false;
                                break;
                            }
                        }
                        if (curveInsideFilter)
                        {
                            foreach (Vec3d point in curve)
                                result.Add(new PathStep { Target = point, Kind = StepKind.Walk, Door = null, Precise = true });
                            continue;
                        }
                    }
                }
                result.Add(raw[i]);
            }
            return result;
        }

        bool WaterLineClear(NodeRec a, NodeRec b)
        {
            if (a == null || b == null || !a.Water || !b.Water) return false;
            int dx = b.X - a.X;
            int dz = b.Z - a.Z;
            if (dx != 0 && dz != 0) return false;
            int count = Math.Max(Math.Abs(dx), Math.Abs(dz));
            if (count <= 1) return true;
            int sx = Math.Sign(dx), sz = Math.Sign(dz);
            for (int i = 1; i < count; i++)
            {
                int x = a.X + sx * i;
                int z = a.Z + sz * i;
                if (!TryGetWaterColumn(x, z, a.Surface, 3,
                    out int topY, out int depth, out double feetY)
                    || depth != a.WaterDepth || Math.Abs(feetY - a.Surface) > 0.05
                    || !WaterBodyClearAt(x, feetY, z)) return false;
            }
            return true;
        }

        bool TryBuildRoundedCorner(Vec3d a, Vec3d c, Vec3d b, out List<Vec3d> curve)
        {
            curve = null;
            double inX = c.X - a.X, inZ = c.Z - a.Z;
            double outX = b.X - c.X, outZ = b.Z - c.Z;
            double inLen = Math.Sqrt(inX * inX + inZ * inZ);
            double outLen = Math.Sqrt(outX * outX + outZ * outZ);
            if (inLen < 0.9 || outLen < 0.9) return false;
            inX /= inLen; inZ /= inLen; outX /= outLen; outZ /= outLen;
            if (Math.Abs(inX * outX + inZ * outZ) > 0.15) return false;

            // La curva empieza y termina sobre los tramos rectos originales.
            // El radio es moderado para no invadir el pasillo en giros estrechos.
            double cut = Math.Min(0.40, Math.Min(inLen * 0.36, outLen * 0.36));
            if (cut < 0.22) return false;
            Vec3d start = new Vec3d(c.X - inX * cut, c.Y, c.Z - inZ * cut);
            Vec3d end = new Vec3d(c.X + outX * cut, c.Y, c.Z + outZ * cut);

            var candidate = new List<Vec3d>(4) { start };
            Vec3d previous = start;
            // Tres tramos curvos suficientemente separados: los puntos no quedan tan juntos
            // como para que la tolerancia de llegada salte varios waypoints de una vez.
            for (int j = 1; j <= 2; j++)
            {
                double t = j / 3.0, u = 1.0 - t;
                Vec3d q = new Vec3d(
                    u * u * start.X + 2 * u * t * c.X + t * t * end.X,
                    c.Y,
                    u * u * start.Z + 2 * u * t * c.Z + t * t * end.Z);
                if (!SafeRoundedSegment(previous, q, c.Y)) return false;
                candidate.Add(q);
                previous = q;
            }
            if (!SafeRoundedSegment(previous, end, c.Y)) return false;
            candidate.Add(end);

            // Comprobar también las transiciones rectas hasta la entrada y desde la salida.
            if (!SafeRoundedSegment(a, start, c.Y) || !SafeRoundedSegment(end, b, c.Y)) return false;
            curve = candidate;
            return true;
        }

        /// <summary>
        /// Comprueba el barrido continuo de una curva con el ancho real del hitbox (0.6)
        /// y toda su altura (1.85). No basta con comprobar el centro de unos pocos puntos:
        /// las esquinas de los bloques sólidos pueden quedar dentro del hombro del NPC.
        /// </summary>
        bool SafeRoundedSegment(Vec3d from, Vec3d to, double surface)
        {
            double dx = to.X - from.X, dz = to.Z - from.Z;
            double len = Math.Sqrt(dx * dx + dz * dz);
            int samples = Math.Max(1, (int)Math.Ceiling(len / 0.10));
            int y = (int)Math.Floor(surface + 0.001);
            double[] offsets = { -0.32, -0.16, 0.0, 0.16, 0.32 };
            var checkedCells = new HashSet<(int x, int z)>();

            for (int s = 0; s <= samples; s++)
            {
                double t = (double)s / samples;
                double cx = from.X + dx * t;
                double cz = from.Z + dz * t;
                foreach (double ox in offsets)
                foreach (double oz in offsets)
                {
                    int x = (int)Math.Floor(cx + ox);
                    int z = (int)Math.Floor(cz + oz);
                    if (!checkedCells.Add((x, z))) continue;

                    if (!TryStand(x, y, z, out double standingSurface, out BlockPos door, out bool ladder)) return false;
                    if (door != null || ladder || Math.Abs(standingSurface - surface) > 0.06) return false;
                }
            }
            return true;
        }

        /// <summary>¿Se puede ir en línea recta (con margen lateral) entre dos casillas llanas sin salirse del suelo?</summary>
        bool LineClear(NodeRec a, NodeRec b)
        {
            double ax = a.X + 0.5, az = a.Z + 0.5, bx = b.X + 0.5, bz = b.Z + 0.5;
            double dx = bx - ax, dz = bz - az;
            double len = Math.Sqrt(dx * dx + dz * dz);
            if (len < 1e-6) return true;
            double px = -dz / len, pz = dx / len; // perpendicular
            int samples = (int)Math.Ceiling(len / 0.35);
            int y = (int)Math.Floor(a.Surface + 0.001);

            for (int s = 1; s <= samples; s++)
            {
                double t = (double)s / samples;
                double cx = ax + dx * t, cz = az + dz * t;
                foreach (double off in new[] { 0.0, 0.32, -0.32 })
                {
                    int x = (int)Math.Floor(cx + px * off), z = (int)Math.Floor(cz + pz * off);
                    TerrainSample sensed = InspectTerrain(x, y, z);
                    if (!sensed.Standable || !sensed.Supported || sensed.Liquid) return false;
                    if (sensed.Ladder || sensed.Door || Math.Abs(sensed.Surface - a.Surface) > 0.05) return false;
                }
            }
            return true;
        }

        Vec3d ResolveFollowGroundTarget(Entity owner)
        {
            if (owner?.Pos == null) return null;
            Vec3d ownerPos = owner.Pos.XYZ.Clone();
            if (owner.Pos.Dimension != entity.Pos.Dimension) return ownerPos;

            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            bool ownerMoved = followGroundOwnerSample == null
                || HorizontalDistanceSquared(ownerPos, followGroundOwnerSample) >= 1.0
                || Math.Abs(ownerPos.Y - followGroundOwnerSample.Y) >= 0.75;
            bool refresh = followGroundTarget == null || ownerMoved
                || now - followGroundTargetSampleMs >= 300L;
            if (!refresh) return followGroundTarget.Clone();

            PrepNav();
            NodeRec support = null;
            // En agua se conserva el seguimiento directo. Fuera del agua, buscar el
            // suelo bajo el dueño evita pedirle a A* que alcance una coordenada aérea.
            if (!(owner is EntityAgent ownerAgent) || (!ownerAgent.Swimming && !ownerAgent.FeetInLiquid))
                support = StartNode(ownerPos);

            followGroundTarget = support != null
                ? new Vec3d(support.X + 0.5, support.Surface, support.Z + 0.5)
                : ownerPos.Clone();
            followGroundOwnerSample = ownerPos;
            followGroundTargetSampleMs = now;
            return followGroundTarget.Clone();
        }

        NodeRec StartNode(Vec3d pos, NavSearchStats stats = null, System.Func<Vec3d, bool> nodeFilter = null,
            bool requireSameHorizontalCell = false)
        {
            // Si el origen del A* es la posición física del NPC y está dentro de agua,
            // iniciar en su columna acuática validada. Las búsquedas de stands/objetivos
            // ajenos siguen usando exclusivamente StartNode terrestre.
            if (pos != null && entity?.Pos != null
                && (entity.Swimming || entity.FeetInLiquid)
                && Math.Abs(pos.X - entity.Pos.X) <= 0.20
                && Math.Abs(pos.Y - entity.Pos.Y) <= 0.35
                && Math.Abs(pos.Z - entity.Pos.Z) <= 0.20
                && TryFindWaterStartNode(pos, out NodeRec waterStart))
            {
                Vec3d waterPosition = new Vec3d(waterStart.X + 0.5d, waterStart.Surface, waterStart.Z + 0.5d);
                if (nodeFilter == null || nodeFilter(waterPosition))
                {
                    if (stats != null) { stats.StartChecked++; stats.StartValid++; }
                    return waterStart;
                }
            }

            int x = (int)Math.Floor(pos.X), z = (int)Math.Floor(pos.Z);
            int y0 = (int)Math.Floor(pos.Y + 0.05);
            NodeRec best = null;
            double bestScore = double.MaxValue;

            // Busca un apoyo real alrededor del cuerpo, también en el nivel vecino
            // cuando el NPC está saliendo de una escalera o de un desnivel.
            for (int oy = -3; oy <= 2; oy++)
            for (int ox = -1; ox <= 1; ox++)
            for (int oz = -1; oz <= 1; oz++)
            {
                // La aproximación estricta a cofres no puede iniciar A* desde una
                // celda vecina que el sensor eligió como apoyo aproximado: ese nodo
                // podría coincidir con el destino y crear una ruta vacía falsa.
                if (requireSameHorizontalCell && (ox != 0 || oz != 0)) continue;
                TerrainSample sensed = InspectTerrain(x + ox, y0 + oy, z + oz);
                if (stats != null) stats.StartChecked++;
                if (!sensed.Standable)
                {
                    if (stats != null) stats.StartUnstandable++;
                    continue;
                }
                if (!sensed.Supported)
                {
                    if (stats != null) stats.StartUnsupported++;
                    continue;
                }
                if (sensed.Liquid)
                {
                    if (stats != null) stats.StartLiquid++;
                    continue;
                }
                Vec3d startCandidate = new Vec3d(x + ox + 0.5, sensed.Surface, z + oz + 0.5);
                if (nodeFilter != null && !nodeFilter(startCandidate)) continue;
                if (stats != null) stats.StartValid++;

                double dx = (x + ox + 0.5) - pos.X;
                double dz = (z + oz + 0.5) - pos.Z;
                double vertical = Math.Abs(sensed.Surface - pos.Y);
                double score = dx * dx + dz * dz + vertical * 2.2 + sensed.EdgeRisk;
                if (sensed.Ladder) score += 0.15;
                if (sensed.Door) score += 0.35;
                if (score >= bestScore) continue;

                bestScore = score;
                best = new NodeRec
                {
                    X = x + ox, Y = y0 + oy, Z = z + oz,
                    Surface = sensed.Surface, Ladder = sensed.Ladder,
                    SurfaceConnector = sensed.Stairs || sensed.Ramp || sensed.Ladder,
                    Door = sensed.DoorPos, Kind = sensed.Door ? StepKind.Door : StepKind.Walk
                };
            }
            return best;
        }

        // =====================================================================
        // Vecinos de una casilla
        // =====================================================================
        bool HasSafeDiagonalSupport(int x, int y, int z, double fromSurface, double toSurface)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                TerrainSample side = InspectTerrain(x, y + dy, z);
                if (!side.Standable || !side.Supported || side.Liquid || side.Ladder || side.Door) continue;
                double fromDiff = Math.Abs(side.Surface - fromSurface);
                double toDiff = Math.Abs(side.Surface - toSurface);
                if (Math.Min(fromDiff, toDiff) <= 0.75) return true;
            }
            return false;
        }

        bool HasLocalSafeDropExit(int startX, int startY, int startZ,
            double landingSurface, double sourceSurface)
        {
            int sourceHeightKey = (int)Math.Round(sourceSurface * 4d);
            var cacheKey = (startX, startY, startZ, sourceHeightKey);
            if (safeDropExitCache.TryGetValue(cacheKey, out bool cached)) return cached;

            // No buscar muy lejos: una caída solo es aceptable si el compañero puede
            // recuperar terreno equivalente por una rampa/escalón cercano. El límite
            // evita convertir cada arista en una segunda búsqueda A* completa.
            const int MaxSteps = 5;
            const int MaxVisited = 72;
            var queue = new Queue<(int X, int Y, int Z, double Surface, int Steps)>();
            var visited = new HashSet<(int X, int Y, int Z)>();
            queue.Enqueue((startX, startY, startZ, landingSurface, 0));
            visited.Add((startX, startY, startZ));

            // Cardinal only: diagonales no deben servir para declarar una salida que
            // en el movimiento real cortaría esquinas o bordes de un agujero.
            (int X, int Z)[] directions = { (1, 0), (-1, 0), (0, 1), (0, -1) };
            int examined = 0;
            while (queue.Count > 0 && examined < MaxVisited)
            {
                var current = queue.Dequeue();
                examined++;
                if (current.Steps >= MaxSteps) continue;

                foreach (var dir in directions)
                {
                    int nx = current.X + dir.X;
                    int nz = current.Z + dir.Z;
                    // Explorar las tres alturas de suelo candidatas alrededor de la
                    // celda vecina. InspectTerrain descarta chunks no cargados y apoyo
                    // inválido, por lo que lo desconocido nunca cuenta como salida.
                    for (int ny = current.Y - 1; ny <= current.Y + 1; ny++)
                    {
                        var key = (nx, ny, nz);
                        if (visited.Contains(key)) continue;
                        TerrainSample next = InspectTerrain(nx, ny, nz);
                        if (!next.Standable || !next.Supported || next.Liquid || next.Ladder) continue;

                        double stepHeight = next.Surface - current.Surface;
                        if (stepHeight > 1.15 || stepHeight < -1.15) continue;

                        if (stepHeight > 0.35
                            && !FreeBody(current.X, current.Y + 2, current.Z)) continue;

                        if (stepHeight < -0.35)
                        {
                            bool clearColumn = true;
                            int fromY = (int)Math.Floor(next.Surface + 0.001d) + 1;
                            int toY = (int)Math.Floor(current.Surface + 0.001d) + 1;
                            for (int yy = fromY; yy <= toY; yy++)
                            {
                                if (!FreeBody(nx, yy, nz)) { clearColumn = false; break; }
                            }
                            if (!clearColumn) continue;
                        }

                        visited.Add(key);
                        double deltaToOrigin = Math.Abs(next.Surface - sourceSurface);
                        if (deltaToOrigin <= 1.15)
                        {
                            safeDropExitCache[cacheKey] = true;
                            return true;
                        }
                        queue.Enqueue((nx, ny, nz, next.Surface, current.Steps + 1));
                    }
                }
            }

            safeDropExitCache[cacheKey] = false;
            return false;
        }

        void Expand(NodeRec n, List<Edge> outEdges, NavSearchStats stats = null)
        {
            int x = n.X, y = n.Y, z = n.Z;

            // Los nodos acuáticos solo generan vecinos cardinales dentro de agua segura
            // o una transición a suelo firme. No se aplican escaleras/Leaps terrestres
            // desde el interior de la columna líquida.
            if (n.Water)
            {
                ExpandWaterNeighbors(n, outEdges, stats);
                return;
            }

            // ---- movimientos horizontales (8 direcciones) evaluados con percepción local ----
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (dx == 0 && dz == 0) continue;
                bool diag = dx != 0 && dz != 0;

                foreach (int dy in DyOrder)
                {
                    TerrainSample sensed = InspectTerrain(x + dx, y + dy, z + dz);
                    if (stats != null) stats.Neighbors++;
                    // El agua en BlockLayersAccess.Fluid puede parecer aire para
                    // InspectTerrain/TryStand. No insertar la misma celda shallow-water
                    // como nodo terrestre y acuático con una sola clave (x,y,z): el
                    // nodo acuático conserva profundidad y experiencia neuronal.
                    if (IsSafeWaterCell(x + dx, y + dy, z + dz)) continue;
                    if (!sensed.Standable)
                    {
                        if (stats != null) stats.RejectUnstandable++;
                        continue;
                    }
                    if (!sensed.Supported)
                    {
                        if (stats != null) stats.RejectUnsupported++;
                        continue;
                    }
                    if (sensed.Liquid)
                    {
                        if (stats != null) stats.RejectLiquid++;
                        continue;
                    }
                    double s2 = sensed.Surface;
                    BlockPos door2 = sensed.DoorPos;
                    bool lad2 = sensed.Ladder;
                    double diff = s2 - n.Surface;
                    if (diff > 1.15)
                    {
                        if (stats != null) stats.RejectStepUp++;
                        continue;
                    }
                    // Límite físico anterior: ninguna caída caminable supera tres bloques.
                    // Aplicarlo antes de la búsqueda de salida evita gastar el BFS local
                    // en destinos que de todos modos serían rechazados.
                    if (diff < -WalkMaxSafeDrop - 0.05 && !lad2 && !n.Ladder)
                    {
                        if (stats != null) stats.RejectDrop++;
                        continue;
                    }

                    // Una caída de dos o tres bloques no basta con que el suelo de
                    // aterrizaje exista: antes de aceptarla se exige que una búsqueda
                    // terrestre local encuentre una salida a la altura de origen.
                    // Los saltos Leap y las transiciones acuáticas usan otras rutas y
                    // no se modifican aquí.
                    if (diff < -1.15 && !lad2 && !n.Ladder
                        && !HasLocalSafeDropExit(x + dx, y + dy, z + dz, s2, n.Surface))
                    {
                        if (stats != null) stats.RejectDrop++;
                        continue;
                    }

                    // espacio libre para subir (cabeza) o para caer (columna libre)
                    if (dy > 0 && !n.Ladder && !FreeBody(x, y + 2, z))
                    {
                        if (stats != null) stats.RejectHeadroom++;
                        continue;
                    }
                    if (dy < 0)
                    {
                        bool column = true;
                        for (int yy = y + dy + 1; yy <= y + 1; yy++)
                            if (!FreeBody(x + dx, yy, z + dz)) { column = false; break; }
                        if (!column)
                        {
                            if (stats != null) stats.RejectDropColumn++;
                            continue;
                        }
                    }

                    // no cortar esquinas en diagonal
                    if (diag)
                    {
                        int L = y + Math.Max(dy, 0);
                        if (!FreeBody(x + dx, L, z) || !FreeBody(x + dx, L + 1, z)
                            || !FreeBody(x, L, z + dz) || !FreeBody(x, L + 1, z + dz))
                        {
                            if (stats != null) stats.RejectDiagonalBody++;
                            continue;
                        }

                        // No permitir que una diagonal corte la esquina de un agujero.
                        // Los dos laterales deben tener apoyo propio y una altura compatible.
                        if (!HasSafeDiagonalSupport(x + dx, y, z, n.Surface, s2)
                            || !HasSafeDiagonalSupport(x, y, z + dz, n.Surface, s2))
                        {
                            if (stats != null) stats.RejectDiagonalSupport++;
                            continue;
                        }
                    }

                    double cost = diag ? 1.414 : 1.0;
                    if (diff > 0.3) cost += 0.6 * diff;
                    else if (diff < -0.3)
                    {
                        double drop = -diff;
                        // Preferir una rampa/escalón y penalizar cada bloque adicional
                        // de caída para evitar atajos peligrosos cuando hay otra ruta.
                        cost += 0.25 * drop + 0.65 * Math.Max(0d, drop - 1d) * Math.Max(0d, drop - 1d);
                    }
                    if (lad2) cost += 0.4;
                    if (door2 != null) cost += 3.5;
                    cost += sensed.EdgeRisk;

                    outEdges.Add(new Edge
                    {
                        X = x + dx, Y = y + dy, Z = z + dz, Surface = s2, Cost = cost,
                        Kind = door2 != null ? StepKind.Door : StepKind.Walk, Door = door2, Ladder = lad2,
                        SurfaceConnector = sensed.Stairs || sensed.Ramp || lad2
                    });
                    if (stats != null) stats.WalkEdges++;
                    break; // la primera altura válida
                }
            }

            // ---- salto universal sobre grietas observadas: hasta 3 bloques entre centros ----
            AddLeapEdges(n, outEdges, stats);

            // ---- escaleras de mano / trampillas: subir y bajar por la misma columna ----
            if (n.Ladder)
            {
                if (stats != null) stats.LadderNodesExpanded++;
                if (TryClimbCell(x, y + 1, z, out BlockPos doorUp, stats))
                {
                    outEdges.Add(new Edge { X = x, Y = y + 1, Z = z, Surface = y + 1, Cost = 1.3 + (doorUp != null ? 3.0 : 0), Kind = StepKind.ClimbUp, Door = doorUp, Ladder = true });
                    if (stats != null) stats.ClimbUpEdges++;
                }
                if (TryClimbCell(x, y - 1, z, out BlockPos doorDown, stats))
                {
                    outEdges.Add(new Edge { X = x, Y = y - 1, Z = z, Surface = y - 1, Cost = 1.0 + (doorDown != null ? 3.0 : 0), Kind = StepKind.ClimbDown, Door = doorDown, Ladder = true });
                    if (stats != null) stats.ClimbDownEdges++;
                }
            }

            // Tierra->agua se añade al mismo conjunto de aristas que el movimiento
            // terrestre. La salida agua->tierra se genera al expandir el nodo acuático.
            ExpandWaterNeighbors(n, outEdges, stats);
        }

        void ExpandWaterNeighbors(NodeRec from, List<Edge> outEdges, NavSearchStats stats = null)
        {
            if (from == null || outEdges == null) return;
            for (int d = 0; d < WaterTraversalDirections.Length; d++)
            {
                int x = from.X + WaterTraversalDirections[d].X;
                int z = from.Z + WaterTraversalDirections[d].Z;
                bool hasWaterColumn = TryGetWaterColumn(x, z, from.Surface, 3,
                    out int topY, out int depth, out double waterFeetY);
                if (hasWaterColumn)
                {
                    double vertical = Math.Abs(waterFeetY - from.Surface);
                    if (vertical <= (from.Water ? 1.05d : 1.15d))
                    {
                        double cost = depth <= 1 ? 1.0d : 1.25d;
                        cost += vertical * 0.35d;
                        if (from.Water && from.WaterDepth <= 1 && depth >= 2) cost += 0.25d;
                        // Preferir el firme cuando ofrece una alternativa razonable, pero
                        // nunca prohibir la travesía acuática necesaria para llegar al destino.
                        if (!from.Water) cost += depth <= 1 ? 0.35d : 0.65d;
                        outEdges.Add(new Edge
                        {
                            X = x, Y = topY, Z = z, Surface = waterFeetY, Cost = cost,
                            Kind = StepKind.Walk, Water = true, WaterDepth = depth,
                            WaterAscend = waterFeetY > from.Surface + 0.45d
                        });
                    }
                }

                // Aunque la columna vecina sea agua a otra altura no conectable, se
                // sigue comprobando si existe una salida seca válida en esa dirección.
                if (from.Water && TryFindWaterShoreStand(x, z, from.Surface, out double landSurface))
                {
                    TerrainSample shore = InspectTerrain(x, (int)Math.Floor(landSurface + 0.001d), z);
                    double vertical = Math.Abs(landSurface - from.Surface);
                    outEdges.Add(new Edge
                    {
                        X = x, Y = (int)Math.Floor(landSurface + 0.001d), Z = z,
                        Surface = landSurface,
                        Cost = 1.0d + vertical * 0.45d + Math.Max(0d, shore.EdgeRisk),
                        Kind = StepKind.Walk, Water = false, WaterDepth = 0,
                        WaterAscend = landSurface > from.Surface + 0.45d
                    });
                }
            }
        }

        // A* representa los huecos como transiciones físicas. El NPC observa el
        // apoyo, la plataforma opuesta y el volumen corporal que recorrerá durante
        // el arco. El mismo sistema se usa en cualquier tarea/orden que invoque A*.
        const int LeapMaxDistanceBlocks = 3;
        const int LeapMaxGapCells = LeapMaxDistanceBlocks - 1;
        const double LeapMaxDrop = 1.0;
        const double LeapMaxRise = 0.5;
        static readonly int[] LeapDirectionX = { 1, -1, 0, 0, 1, 1, -1, -1 };
        static readonly int[] LeapDirectionZ = { 0, 0, 1, -1, 1, -1, 1, -1 };

        double LeapArcHeight(double horizontalDistance, double heightDiff)
        {
            // Aproximación conservadora del arco de un salto corto: el ápice
            // crece suavemente con la distancia y con una plataforma ligeramente alta.
            return Math.Max(0.58, Math.Min(0.95,
                0.62 + Math.Max(0.0, horizontalDistance - 2.0) * 0.18
                + Math.Max(0.0, heightDiff) * 0.20));
        }

        bool IsLeapTrajectoryClear(Vec3d fromFeet, Vec3d toFeet, out string reason)
        {
            reason = null;
            if (fromFeet == null || toFeet == null)
            {
                reason = "origen o destino de trayectoria desconocido";
                return false;
            }

            double dx = toFeet.X - fromFeet.X;
            double dz = toFeet.Z - fromFeet.Z;
            double distance = Math.Sqrt(dx * dx + dz * dz);
            if (distance < 1.5 || distance > LeapMaxDistanceBlocks + 0.15)
            {
                reason = "distancia física fuera del alcance de salto";
                return false;
            }

            // Obtener el AABB original del agente (sin offsets de animación). Este
            // volumen acompaña la posición de los pies y evita usar una caja genérica
            // o un prisma vertical que bloquee paredes que el arco no toca.
            Cuboidf body = entity.OriginCollisionBox;
            double bodyX1 = body != null ? body.X1 : -0.30;
            double bodyX2 = body != null ? body.X2 : 0.30;
            double bodyY1 = body != null ? body.Y1 : 0.0;
            double bodyY2 = body != null ? body.Y2 : CompanionBodyHeight;
            double bodyZ1 = body != null ? body.Z1 : -0.30;
            double bodyZ2 = body != null ? body.Z2 : 0.30;
            if (bodyX2 <= bodyX1 || bodyY2 <= bodyY1 || bodyZ2 <= bodyZ1)
            {
                bodyX1 = -0.30; bodyX2 = 0.30;
                bodyY1 = 0.0; bodyY2 = CompanionBodyHeight;
                bodyZ1 = -0.30; bodyZ2 = 0.30;
            }

            double heightDiff = toFeet.Y - fromFeet.Y;
            double arcHeight = LeapArcHeight(distance, heightDiff);
            int samples = Math.Max(12, (int)Math.Ceiling(distance / 0.10));
            const double eps = 0.001;

            for (int sample = 0; sample <= samples; sample++)
            {
                double t = sample / (double)samples;
                double x = fromFeet.X + dx * t;
                double z = fromFeet.Z + dz * t;
                double footY = fromFeet.Y + heightDiff * t + arcHeight * 4.0 * t * (1.0 - t);

                double minX = x + bodyX1;
                double maxX = x + bodyX2;
                double minY = footY + bodyY1;
                double maxY = footY + bodyY2;
                double minZ = z + bodyZ1;
                double maxZ = z + bodyZ2;

                int minCellX = (int)Math.Floor(minX + eps);
                int maxCellX = (int)Math.Floor(maxX - eps);
                int minCellY = (int)Math.Floor(minY + eps);
                int maxCellY = (int)Math.Floor(maxY - eps);
                int minCellZ = (int)Math.Floor(minZ + eps);
                int maxCellZ = (int)Math.Floor(maxZ - eps);

                for (int bx = minCellX; bx <= maxCellX; bx++)
                for (int by = minCellY; by <= maxCellY; by++)
                for (int bz = minCellZ; bz <= maxCellZ; bz++)
                {
                    if (!IsCellLoaded(bx, by, bz))
                    {
                        reason = "trayectoria entra en chunk no cargado en " + bx + "," + by + "," + bz;
                        return false;
                    }

                    Block block = Bk(bx, by, bz);
                    if (block == null || block.Id == 0) continue;
                    if (KindAt(block, bx, by, bz) == BKind.Liquid)
                    {
                        reason = "líquido dentro del volumen corporal en " + bx + "," + by + "," + bz;
                        return false;
                    }

                    Cuboidf[] boxes;
                    try
                    {
                        tmp.Set(bx, by, bz);
                        tmp.dimension = navDimension;
                        boxes = block.GetCollisionBoxes(navBa, tmp);
                    }
                    catch
                    {
                        boxes = block.CollisionBoxes;
                    }
                    if (boxes == null || boxes.Length == 0) continue;

                    for (int i = 0; i < boxes.Length; i++)
                    {
                        Cuboidf box = boxes[i];
                        double boxMinX = bx + box.X1;
                        double boxMaxX = bx + box.X2;
                        double boxMinY = by + box.Y1;
                        double boxMaxY = by + box.Y2;
                        double boxMinZ = bz + box.Z1;
                        double boxMaxZ = bz + box.Z2;
                        if (minX < boxMaxX - eps && maxX > boxMinX + eps
                            && minY < boxMaxY - eps && maxY > boxMinY + eps
                            && minZ < boxMaxZ - eps && maxZ > boxMinZ + eps)
                        {
                            reason = "colisión real con bloque " + (block.Code?.ToString() ?? block.Id.ToString())
                                + " en " + bx + "," + by + "," + bz + " durante t=" + t.ToString("0.00");
                            return false;
                        }
                    }
                }
            }

            return true;
        }

        bool TryInspectLeapGapColumn(int x, int feetY, int z, double takeoffSurface, out string reason)
        {
            reason = null;
            if (!IsCellLoaded(x, feetY, z) || !IsCellLoaded(x, feetY + 1, z))
            {
                reason = "hueco fuera del terreno cargado o no observable";
                return false;
            }

            // Una superficie al mismo nivel significa que no existe hueco en esa
            // celda; un fondo inferior no invalida el salto y se evalúa en la parábola.
            for (int dy = -1; dy <= 1; dy++)
            {
                TerrainSample nearby = InspectTerrain(x, feetY + dy, z);
                if (nearby.Standable && nearby.Supported && !nearby.Liquid
                    && Math.Abs(nearby.Surface - takeoffSurface) <= 0.30)
                {
                    reason = "hay apoyo transitable a la altura del despegue";
                    return false;
                }
            }

            Block feetBlock = Bk(x, feetY, z);
            if (KindAt(feetBlock, x, feetY, z) == BKind.Liquid)
            {
                reason = "líquido dentro del hueco";
                return false;
            }
            // Los bloques parciales y las paredes laterales no se descartan aquí con
            // una columna artificial: IsLeapTrajectoryClear comprueba sus cajas reales
            // contra el cuerpo en cada muestra del arco.
            return true;
        }

        bool TryFindLeapLanding(NodeRec takeoff, int dirX, int dirZ, int gapCells,
            out Edge edge, NavSearchStats stats = null)
        {
            edge = default(Edge);
            int travelCells = gapCells + 1;
            int lx = takeoff.X + dirX * travelCells;
            int lz = takeoff.Z + dirZ * travelCells;
            double distance = Math.Sqrt((lx - takeoff.X) * (lx - takeoff.X)
                + (lz - takeoff.Z) * (lz - takeoff.Z));
            if (distance > LeapMaxDistanceBlocks + 0.001
                || !IsCellLoaded(lx, takeoff.Y - 1, lz)
                || !IsCellLoaded(lx, takeoff.Y + 1, lz))
            {
                if (stats != null) stats.LeapRejectUnloaded++;
                return false;
            }

            for (int dy = -1; dy <= 1; dy++)
            {
                TerrainSample landing = InspectTerrain(lx, takeoff.Y + dy, lz);
                if (!landing.Standable || !landing.Supported || landing.Liquid
                    || landing.Ladder || landing.Door) continue;

                double heightDiff = landing.Surface - takeoff.Surface;
                if (heightDiff < -LeapMaxDrop || heightDiff > LeapMaxRise) continue;

                int landingFeetCellY = (int)Math.Floor(landing.Surface + 0.001) + 1;
                int landingHeadY = (int)Math.Floor(landing.Surface + CompanionBodyHeight - 0.001);
                bool headroom = true;
                for (int by = landingFeetCellY; by <= landingHeadY; by++)
                    if (!IsCellLoaded(lx, by, lz) || !FreeBody(lx, by, lz)) { headroom = false; break; }
                if (!headroom) continue;

                Vec3d from = new Vec3d(takeoff.X + 0.5, takeoff.Surface, takeoff.Z + 0.5);
                Vec3d to = new Vec3d(lx + 0.5, landing.Surface, lz + 0.5);
                if (!IsLeapTrajectoryClear(from, to, out string trajectoryReason))
                {
                    if (stats != null)
                    {
                        if (trajectoryReason != null && trajectoryReason.Contains("chunk")) stats.LeapRejectUnloaded++;
                        else
                        {
                            stats.LeapRejectTrajectory++;
                            if (trajectoryReason != null && trajectoryReason.Contains("colisión real")) stats.LeapRejectWall++;
                        }
                    }
                    continue;
                }

                double landingRiskBeyondGap = Math.Max(0.0, landing.EdgeRisk - 1.85);
                edge = new Edge
                {
                    X = lx, Y = takeoff.Y + dy, Z = lz, Surface = landing.Surface,
                    Cost = LeapTravelCostFactor * distance
                        + 0.6 * Math.Abs(heightDiff) + landingRiskBeyondGap,
                    Kind = StepKind.Leap, Door = null, Ladder = false, SurfaceConnector = false
                };
                return true;
            }

            if (stats != null) stats.LeapRejectLanding++;
            return false;
        }

        void AddLeapEdges(NodeRec n, List<Edge> outEdges, NavSearchStats stats = null)
        {
            if (n.Ladder || n.Door != null) return;

            for (int dir = 0; dir < LeapDirectionX.Length; dir++)
            {
                int dx = LeapDirectionX[dir];
                int dz = LeapDirectionZ[dir];
                double unitDistance = Math.Sqrt(dx * dx + dz * dz);
                int maxGapForDirection = Math.Min(LeapMaxGapCells,
                    (int)Math.Floor((LeapMaxDistanceBlocks + 0.001) / unitDistance) - 1);
                if (maxGapForDirection < 1) continue;

                bool continuousGap = true;
                for (int gap = 1; gap <= maxGapForDirection && continuousGap; gap++)
                {
                    int gx = n.X + dx * gap;
                    int gz = n.Z + dz * gap;
                    if (!TryInspectLeapGapColumn(gx, n.Y, gz, n.Surface, out string gapReason))
                    {
                        if (stats != null)
                        {
                            if (gapReason != null && gapReason.Contains("cargado")) stats.LeapRejectUnloaded++;
                            else stats.LeapRejectTrajectory++;
                        }
                        continuousGap = false;
                        break;
                    }
                    if (stats != null) stats.LeapGapColumns++;

                    if (!TryFindLeapLanding(n, dx, dz, gap, out Edge leap, stats)) continue;

                    var key = (n.X, (int)Math.Floor(n.Surface + 0.001), n.Z,
                        leap.X, (int)Math.Floor(leap.Surface + 0.001), leap.Z);
                    if (blockedLeapEdges.Contains(key))
                    {
                        if (stats != null) stats.LeapRejectBlocked++;
                        continue;
                    }

                    outEdges.Add(leap);
                    if (stats != null) stats.LeapEdges++;
                    // Si ya existe el aterrizaje más cercano aceptado en esta dirección,
                    // no generar otro salto que sobrevuela una plataforma alcanzable.
                    break;
                }
            }
        }

        /// <summary>Casilla de escalera (o trampilla sobre escalera) por la que se puede subir/bajar.</summary>
        bool TryClimbCell(int x, int y, int z, out BlockPos door, NavSearchStats stats = null)
        {
            door = null;
            if (stats != null) stats.ClimbProbes++;
            if (!IsCellLoaded(x, y, z))
            {
                if (stats != null) stats.ClimbRejectUnloaded++;
                return false;
            }
            Block b = Bk(x, y, z);
            BKind k = KindAt(b, x, y, z);
            if (k != BKind.Ladder && k != BKind.Trapdoor)
            {
                if (stats != null) stats.ClimbRejectNoConnector++;
                return false;
            }
            if (k == BKind.Trapdoor) door = new BlockPos(x, y, z, navDimension);

            // Verifica todo el volumen corporal que ocupa el NPC durante la transición,
            // no solo el bloque inmediatamente encima de la escalera.
            int lastBodyY = (int)Math.Floor(y + CompanionBodyHeight - 0.001);
            for (int bodyY = y + 1; bodyY <= lastBodyY; bodyY++)
            {
                if (!IsCellLoaded(x, bodyY, z))
                {
                    if (stats != null) stats.ClimbRejectUnloaded++;
                    return false;
                }
                Block body = Bk(x, bodyY, z);
                BKind bodyKind = KindAt(body, x, bodyY, z);
                if (bodyKind == BKind.Liquid)
                {
                    if (stats != null) stats.ClimbRejectLiquid++;
                    return false;
                }
                if ((bodyKind == BKind.Normal || bodyKind == BKind.Stairs || bodyKind == BKind.Ramp)
                    && TopAt(body, x, bodyY, z) > 0.001)
                {
                    if (stats != null) stats.ClimbRejectBlocked++;
                    return false;
                }
                if ((bodyKind == BKind.Door || bodyKind == BKind.Trapdoor) && door == null)
                    door = new BlockPos(x, bodyY, z, navDimension);
            }
            return true;
        }

        // =====================================================================
        // Mundo: ¿puede estar de pie aquí? ¿está libre este hueco?
        // =====================================================================
        bool IsCellLoaded(int x, int y, int z)
        {
            var key = (x, y, z);
            if (loadedCellCache.TryGetValue(key, out bool loaded)) return loaded;
            if (navBa == null || y < 0 || y >= navBa.MapSizeY)
            {
                loadedCellCache[key] = false;
                return false;
            }

            tmp.Set(x, y, z);
            tmp.dimension = navDimension;
            loaded = navBa.GetChunkAtBlockPos(tmp) != null;
            loadedCellCache[key] = loaded;
            return loaded;
        }

        Block Bk(int x, int y, int z)
        {
            tmp.Set(x, y, z);
            tmp.dimension = navDimension;
            return navBa.GetBlock(tmp);
        }

        /// <summary>Tipo de bloque por su código. Las variantes open/closed de los portones conservan el tipo Door.</summary>
        BKind KindOf(Block b)
        {
            if (b == null || b.Id == 0) return BKind.Normal;
            if (kindCache.TryGetValue(b.Id, out BKind k)) return k;

            string p = (b.Code?.Path ?? "").ToLowerInvariant();
            k = b.IsLiquid() ? BKind.Liquid
              : p.Contains("ladder") ? BKind.Ladder
              : p.Contains("trapdoor") ? BKind.Trapdoor
              : (p.Contains("door") || p.Contains("gate")) ? BKind.Door
              : p.Contains("stair") ? BKind.Stairs
              : (p.Contains("ramp") || p.Contains("slope")) ? BKind.Ramp
              : BKind.Normal;
            kindCache[b.Id] = k;
            return k;
        }

        /// <summary>La parte superior de una puerta puede estar representada como multiblock.</summary>
        BKind KindAt(Block b, int x, int y, int z)
        {
            BKind k = KindOf(b);
            if (k != BKind.Normal || b == null || b.Id == 0) return k;

            string path = b.Code?.Path ?? "";
            if (path.StartsWith("multiblock", StringComparison.OrdinalIgnoreCase))
            {
                var key = (x, y, z);
                if (!multiDoorCache.TryGetValue(key, out bool isDoor))
                {
                    // Las piezas de una puerta multiblock pueden estar desplazadas en X/Z
                    // y superar dos bloques de altura. El helper vanilla resuelve OffsetInv.
                    isDoor = NativeDoorAt(new BlockPos(x, y, z, navDimension)) != null;
                    for (int dy = -8; dy <= 8 && !isDoor; dy++)
                    {
                        if (dy == 0) continue;
                        if (KindOf(Bk(x, y + dy, z)) == BKind.Door) isDoor = true;
                    }
                    multiDoorCache[key] = isDoor;
                }
                if (isDoor) return BKind.Door;
            }
            return k;
        }

        /// <summary>Altura máxima de colisión del bloque en esa posición (usa las cajas reales: vallas, losas, peldaños).</summary>
        double TopAt(Block b, int x, int y, int z)
        {
            if (b == null || b.Id == 0) return 0;
            var key = (x, y, z);
            if (topAtCache.TryGetValue(key, out double t)) return t;

            Cuboidf[] boxes;
            try
            {
                tmp.Set(x, y, z);
                tmp.dimension = navDimension;
                boxes = b.GetCollisionBoxes(navBa, tmp);
            }
            catch { boxes = b.CollisionBoxes; }

            double top = 0;
            if (boxes != null)
            {
                foreach (Cuboidf cb in boxes)
                {
                    // El volumen del NPC ocupa la zona central de la celda. Una caja
                    // lateral no debe fingir que existe suelo bajo sus pies ni bloquear
                    // una columna por completo.
                    if (cb.X2 <= 0.20f || cb.X1 >= 0.80f || cb.Z2 <= 0.20f || cb.Z1 >= 0.80f) continue;
                    top = Math.Max(top, cb.Y2);
                }
            }
            topAtCache[key] = top;
            return top;
        }

        /// <summary>Hueco que el cuerpo puede atravesar (aire, plantas, escalera o puerta que se puede abrir).</summary>
        bool FreeBody(int x, int y, int z)
        {
            if (!IsCellLoaded(x, y, z)) return false;
            Block b = Bk(x, y, z);
            switch (KindAt(b, x, y, z))
            {
                case BKind.Normal:
                case BKind.Stairs:
                case BKind.Ramp: return TopAt(b, x, y, z) <= 0.001;
                case BKind.Ladder: return true;
                case BKind.Door: return true;
                default: return false;
            }
        }

        bool BodyFree(Block b, int x, int y, int z, ref BlockPos door)
        {
            if (!IsCellLoaded(x, y, z)) return false;
            switch (KindAt(b, x, y, z))
            {
                case BKind.Normal:
                case BKind.Stairs:
                case BKind.Ramp: return TopAt(b, x, y, z) <= 0.001;
                case BKind.Ladder: return true;
                case BKind.Door:
                    if (door == null) door = new BlockPos(x, y, z, navDimension);
                    return true;
                default: return false;
            }
        }

        /// <summary>Superficie donde apoyan los pies en la casilla (y), o false si no se puede estar ahí.</summary>
        bool TryStand(int x, int y, int z, out double surface, out BlockPos door, out bool ladder)
        {
            surface = y;
            door = null;
            ladder = false;

            // Nunca interpretar un chunk no cargado como aire o suelo libre.
            // El navegador conserva la incertidumbre y espera a que la zona sea observable.
            if (!IsCellLoaded(x, y, z) || !IsCellLoaded(x, y + 1, z) || !IsCellLoaded(x, y - 1, z)) return false;

            Block feet = Bk(x, y, z), head = Bk(x, y + 1, z), below = Bk(x, y - 1, z);
            BKind kf = KindAt(feet, x, y, z), kh = KindAt(head, x, y + 1, z), kb = KindAt(below, x, y - 1, z);
            if (kf == BKind.Liquid || kh == BKind.Liquid || kb == BKind.Liquid) return false;
            if (kf == BKind.Trapdoor) return false;

            double hb;
            if (kf == BKind.Ladder) { ladder = true; hb = 0; }
            else if (kf == BKind.Door) { door = new BlockPos(x, y, z, navDimension); hb = 0; }
            else hb = TopAt(feet, x, y, z);
            if (hb >= 0.99) return false; // dentro de un bloque sólido (o una valla)

            if (hb <= 0.001)
            {
                if (!ladder)
                {
                    if (kb == BKind.Door || kb == BKind.Trapdoor) return false;
                    double supportTop = TopAt(below, x, y - 1, z);
                    if (supportTop <= 0.2) return false;
                    // La superficie real puede estar a media altura (losa/escalón)
                    // o por encima del bloque (valla); no asumir siempre un cubo de 1x1x1.
                    surface = y - 1 + supportTop;
                }
                // En una escalera no hace falta suelo, pero sí espacio para el cuerpo.
            }
            else surface = y + hb; // losa o primer peldaño dentro de la casilla

            // Comprobar todas las celdas que intersecta el cuerpo desde la altura real
            // de los pies hasta su altura de colisión, no solo una cabeza fija a y+1.
            int firstBodyY = (int)Math.Floor(surface + 0.001) + 1;
            int lastBodyY = (int)Math.Floor(surface + CompanionBodyHeight - 0.001);
            for (int bodyY = firstBodyY; bodyY <= lastBodyY; bodyY++)
            {
                if (!IsCellLoaded(x, bodyY, z)) return false;
                if (!BodyFree(Bk(x, bodyY, z), x, bodyY, z, ref door)) return false;
            }
            return true;
        }

        /// <summary>
        /// Inspecciona una celda desde la perspectiva del cuerpo del compañero:
        /// suelo de apoyo, espacio corporal, líquido, escalera, puerta y riesgo de borde.
        /// Esta muestra se usa tanto para planificar como para validar tramos rectos.
        /// </summary>
        TerrainSample InspectTerrain(int x, int y, int z)
        {
            var key = (x, y, z);
            if (terrainCache.TryGetValue(key, out TerrainSample cached)) return cached;

            TerrainSample sample = new TerrainSample();
            if (!IsCellLoaded(x, y, z) || !IsCellLoaded(x, y + 1, z) || !IsCellLoaded(x, y - 1, z))
            {
                terrainCache[key] = sample;
                return sample;
            }

            Block feet = Bk(x, y, z);
            Block head = Bk(x, y + 1, z);
            Block below = Bk(x, y - 1, z);
            BKind feetKind = KindAt(feet, x, y, z);
            BKind belowKind = KindAt(below, x, y - 1, z);
            sample.Liquid = feetKind == BKind.Liquid || KindAt(head, x, y + 1, z) == BKind.Liquid;
            sample.Stairs = feetKind == BKind.Stairs || belowKind == BKind.Stairs;
            sample.Ramp = feetKind == BKind.Ramp || belowKind == BKind.Ramp;

            // La memoria compartida aporta semántica de superficies ya observadas en esta
            // sesión. Solo se usa si está verificada y únicamente para conservar waypoints
            // en conectores; colisión, apoyo y peligro siempre se vuelven a leer en vivo.
            long awarenessNow = sapi?.World?.ElapsedMilliseconds ?? 0;
            if (worldAwareness != null
                && worldAwareness.TryGetCell(x, y, z, awarenessNow, out WorldAwarenessCell remembered, 15000)
                && remembered.IsVerified)
            {
                sample.Stairs |= remembered.Kind == WorldAwarenessKind.Stairs;
                sample.Ramp |= remembered.Kind == WorldAwarenessKind.Ramp;
            }
            if (worldAwareness != null
                && worldAwareness.TryGetCell(x, y - 1, z, awarenessNow, out WorldAwarenessCell rememberedBelow, 15000)
                && rememberedBelow.IsVerified)
            {
                sample.Stairs |= rememberedBelow.Kind == WorldAwarenessKind.Stairs;
                sample.Ramp |= rememberedBelow.Kind == WorldAwarenessKind.Ramp;
            }

            sample.Standable = TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder);
            sample.Surface = surface;
            sample.DoorPos = door;
            sample.Door = door != null;
            sample.Ladder = ladder;
            sample.Supported = sample.Standable && (ladder
                || TopAt(feet, x, y, z) > 0.2
                || TopAt(Bk(x, y - 1, z), x, y - 1, z) > 0.2);
            if (sample.Standable && !ladder) sample.EdgeRisk = CliffPenalty(x, y, z);
            terrainCache[key] = sample;
            return sample;
        }

        /// <summary>Analiza el soporte alrededor de una superficie, no solo un bloque aislado.</summary>
        double CliffPenalty(int x, int y, int z)
        {
            int unsupported = 0;
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (dx == 0 && dz == 0) continue;
                bool support = false;
                for (int drop = 0; drop <= 1; drop++)
                {
                    int sy = y - drop;
                    Block b = Bk(x + dx, sy, z + dz);
                    BKind kind = KindAt(b, x + dx, sy, z + dz);
                    if (kind == BKind.Liquid) break;
                    if (kind == BKind.Ladder) { support = true; break; }
                    if (TopAt(b, x + dx, sy, z + dz) > 0.2) { support = true; break; }
                }
                if (!support) unsupported++;
            }

            if (unsupported == 0) return 0;
            // Un borde expuesto no es automáticamente una pared, pero la ruta debe
            // preferir una superficie interior y nunca aceptar una caída profunda.
            return 1.2 + unsupported * 0.65;
        }

        // =====================================================================
        // Puertas, puertas de valla y trampillas
        // =====================================================================
        bool IsFenceGate(Block block)
        {
            string path = (block?.Code?.Path ?? string.Empty).ToLowerInvariant();
            return path.Contains("gate");
        }

        BEBehaviorDoor NativeDoorAt(BlockPos pos)
        {
            if (pos == null || sapi?.World == null) return null;
            try { return BlockBehaviorDoor.getDoorAt(sapi.World, pos); }
            catch { return null; }
        }

        bool TryReadDoorState(Block b, out bool isOpen)
        {
            isOpen = false;
            if (b == null || b.Code == null) return false;

            string state = null;
            if (b.Variant != null)
            {
                foreach (var kv in b.Variant)
                {
                    string key = (kv.Key ?? "").ToLowerInvariant();
                    if (key == "state" || key == "open" || key == "opened" || key == "doorstate")
                    {
                        state = kv.Value;
                        break;
                    }
                }
            }

            string path = b.Code.Path.ToLowerInvariant();
            if (state == null)
            {
                if (path.Contains("-opened-") || path.EndsWith("-opened") || path.Contains("_opened_")
                    || path.EndsWith("_opened") || path.Contains("-open-") || path.EndsWith("-open")) state = "opened";
                else if (path.Contains("-closed-") || path.EndsWith("-closed") || path.Contains("_closed_")
                    || path.EndsWith("_closed")) state = "closed";
            }

            if (state == null) return false;
            string normalized = state.ToLowerInvariant();
            if (normalized == "opened" || normalized == "open" || normalized == "true" || normalized == "1")
            { isOpen = true; return true; }
            if (normalized == "closed" || normalized == "close" || normalized == "false" || normalized == "0")
            { isOpen = false; return true; }
            return false;
        }

        BlockPos ResolveDoorBase(BlockPos pos)
        {
            if (pos == null) return null;
            navBa = sapi.World.BlockAccessor;
            if (!IsFenceGate(navBa.GetBlock(pos)))
            {
                BEBehaviorDoor nativeDoor = NativeDoorAt(pos);
                if (nativeDoor != null) return nativeDoor.Pos.Copy();
            }
            BlockPos best = pos.Copy();
            int bestDist = 99;
            for (int dy = -2; dy <= 2; dy++)
            {
                BlockPos candidate = pos.AddCopy(0, dy, 0);
                BKind candidateKind = KindOf(sapi.World.BlockAccessor.GetBlock(candidate));
                if (candidateKind != BKind.Door && candidateKind != BKind.Trapdoor) continue;
                if (Math.Abs(dy) < bestDist) { best = candidate; bestDist = Math.Abs(dy); }
            }
            return best;
        }

        bool TryGetDoorState(BlockPos pos, out bool isOpen)
        {
            isOpen = false;
            BlockPos basePos = ResolveDoorBase(pos);
            if (basePos == null) return false;
            IBlockAccessor ba = sapi.World.BlockAccessor;

            if (!IsFenceGate(ba.GetBlock(pos)))
            {
                BEBehaviorDoor nativeDoor = NativeDoorAt(pos);
                if (nativeDoor != null) { isOpen = nativeDoor.Opened; return true; }
            }

            for (int dy = 0; dy <= 2; dy++)
            {
                Block b = ba.GetBlock(basePos.AddCopy(0, dy, 0));
                if (TryReadDoorState(b, out isOpen)) return true;
            }

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (int dy = 0; dy <= 2; dy++)
            {
                BlockEntity be = ba.GetBlockEntity(basePos.AddCopy(0, dy, 0));
                if (be?.Behaviors == null) continue;
                foreach (BlockEntityBehavior behavior in be.Behaviors)
                {
                    Type type = behavior.GetType();
                    if (!type.Name.Contains("Door") && !type.Name.Contains("Gate")) continue;
                    try
                    {
                        object value = type.GetProperty("Opened", flags)?.GetValue(behavior)
                            ?? type.GetField("opened", flags)?.GetValue(behavior);
                        if (value is bool state) { isOpen = state; return true; }
                    }
                    catch { /* algunos comportamientos no exponen el estado por reflexión */ }
                }
            }
            return false;
        }

        bool DoorStateMatches(BlockPos pos, bool open)
        {
            return TryGetDoorState(pos, out bool state) && state == open;
        }

        bool TrySetGateVariant(BlockPos pos, bool open)
        {
            IBlockAccessor ba = sapi.World.BlockAccessor;
            Block block = ba.GetBlock(pos);
            if (block == null) return false;

            // Versiones de Vintage Story usan portones cuyo estado está codificado
            // en el propio path: woodenfencegate-oak-n-closed-left-free.
            string path = block.Code?.Path ?? "";
            string replacement = null;
            if (open)
            {
                if (path.Contains("-closed-")) replacement = path.Replace("-closed-", "-opened-");
                else if (path.EndsWith("-closed")) replacement = path.Substring(0, path.Length - 7) + "-opened";
                else if (path.Contains("_closed_")) replacement = path.Replace("_closed_", "_opened_");
                else if (path.Contains("-close-")) replacement = path.Replace("-close-", "-open-");
            }
            else
            {
                if (path.Contains("-opened-")) replacement = path.Replace("-opened-", "-closed-");
                else if (path.EndsWith("-opened")) replacement = path.Substring(0, path.Length - 7) + "-closed";
                else if (path.Contains("_opened_")) replacement = path.Replace("_opened_", "_closed_");
                else if (path.Contains("-open-")) replacement = path.Replace("-open-", "-close-");
            }

            Block next = null;
            if (!string.IsNullOrEmpty(replacement))
            {
                try { next = sapi.World.GetBlock(new AssetLocation(block.Code.Domain, replacement)); }
                catch { next = null; }
            }

            if (next == null && block.Variant != null)
            {
                foreach (var kv in block.Variant)
                {
                    string key = (kv.Key ?? "").ToLowerInvariant();
                    if (key != "state" && key != "open" && key != "opened" && key != "doorstate") continue;
                    try { next = sapi.World.GetBlock(block.CodeWithVariant(kv.Key, open ? "opened" : "closed")); }
                    catch { next = null; }
                    if (next != null) break;
                }
            }

            if (next == null || next.Id == block.Id) return false;
            ba.SetBlock(next.Id, pos);
            if (!doorLogged) { doorLogged = true; Log("portón: " + block.Code + " -> " + next.Code); }
            return true;
        }

        /// <summary>Abre/cierra una puerta o portón utilizando primero su BE y luego su variante de bloque.</summary>
        bool SetDoorState(BlockPos pos, bool open)
        {
            if (pos == null) return false;
            if (DoorStateMatches(pos, open)) return false;

            IBlockAccessor ba = sapi.World.BlockAccessor;
            Block clickedBlock = ba.GetBlock(pos);
            bool fenceGate = IsFenceGate(clickedBlock);

            if (!fenceGate)
            {
                BEBehaviorDoor nativeDoor = NativeDoorAt(pos);
                if (nativeDoor != null)
                {
                    // No usar Toggle si ya estaba en el estado solicitado. El método vanilla
                    // sincroniza también la hoja enlazada de una puerta doble y marca dirty.
                    if (nativeDoor.Opened == open) return false;
                    try
                    {
                        IPlayer doorUser = sapi.World.PlayerByUid(comp.OwnerUid);
                        if (doorUser == null)
                        {
                            LogCd("door-no-player", 30f, "no puedo interactuar con la puerta normal hasta que el propietario vuelva a estar disponible");
                            return false;
                        }
                        nativeDoor.ToggleDoorState(doorUser, open);
                        bool changed = nativeDoor.Opened == open;
                        if (changed && !doorLogged)
                        {
                            doorLogged = true;
                            Log("puerta normal/multiblock: " + (open ? "abierta" : "cerrada") + " en " + nativeDoor.Pos);
                        }
                        return changed;
                    }
                    catch (Exception ex)
                    {
                        if (!doorLogged) { doorLogged = true; Log("no pude cambiar el estado de una puerta normal: " + ex.Message); }
                        return false;
                    }
                }
            }

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            BlockPos basePos = ResolveDoorBase(pos) ?? pos.Copy();
            var candidates = new List<BlockPos> { basePos, basePos.UpCopy(), basePos.DownCopy() };
            bool invokedWithoutReadableState = false;

            foreach (BlockPos bp in candidates)
            {
                if (invokedWithoutReadableState) break;
                BlockEntity be = ba.GetBlockEntity(bp);
                if (be?.Behaviors == null) continue;
                foreach (BlockEntityBehavior behavior in be.Behaviors)
                {
                    Type type = behavior.GetType();
                    if (!type.Name.Contains("Door") && !type.Name.Contains("Gate")) continue;
                    MethodInfo method = type.GetMethod("ToggleDoorState", flags);
                    if (method == null) continue;

                    ParameterInfo[] parameters = method.GetParameters();
                    object[] args = new object[parameters.Length];
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        if (parameters[i].ParameterType == typeof(bool)) args[i] = open;
                        else if (parameters[i].ParameterType.IsValueType) args[i] = Activator.CreateInstance(parameters[i].ParameterType);
                        else args[i] = null;
                    }

                    try
                    {
                        method.Invoke(behavior, args);
                        // Solo damos por aplicada la orden si el estado legible coincide.
                        // Si no es legible, todavía probamos el cambio de variante antes
                        // de aceptar la llamada sin confirmación.
                        if (TryGetDoorState(pos, out bool currentState))
                        {
                            if (currentState != open) continue;
                            if (!doorLogged) { doorLogged = true; Log("interacción de puerta/portón: " + type.Name + "." + method.Name); }
                            return true;
                        }
                        invokedWithoutReadableState = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (!doorLogged) { doorLogged = true; Log("no pude abrir puerta/portón (" + type.Name + "): " + ex.Message); }
                    }
                }
            }

            // La sustitución directa de variantes se reserva a portones de valla/gates.
            // Las puertas normales se gestionan por su BE nativo para cubrir multiblocks.
            bool variantChanged = fenceGate && (TrySetGateVariant(basePos, open) || TrySetGateVariant(pos, open));
            return variantChanged || invokedWithoutReadableState;
        }

        void TrackDoorForClose(BlockPos doorPos)
        {
            if (doorPos == null) return;
            Block baseBlock = sapi.World.BlockAccessor.GetBlock(doorPos);
            BlockPos baseDoor = ResolveDoorBase(doorPos) ?? doorPos.Copy();
            if (!IsFenceGate(baseBlock))
            {
                for (int i = 0; i < openedNormalDoors.Count; i++)
                    if (openedNormalDoors[i].pos.Equals(baseDoor)) return;
                openedNormalDoors.Add((baseDoor, sapi.World.ElapsedMilliseconds));
                return;
            }

            // El camino de los portones de valla se conserva en la lista y lógica originales.
            for (int i = 0; i < openedDoors.Count; i++)
                if (openedDoors[i].pos.Equals(baseDoor)) return;
            openedDoors.Add((baseDoor, sapi.World.ElapsedMilliseconds));
        }

        /// <summary>
        /// Cierre independiente de puertas normales y multibloque. Los portones de valla
        /// no entran aquí: conservan íntegra la lógica que ya funcionaba.
        /// </summary>
        void CloseNormalDoorsBehind()
        {
            if (openedNormalDoors.Count == 0) return;
            long now = sapi.World.ElapsedMilliseconds;
            Vec3d p = entity.Pos.XYZ;
            IPlayer doorUser = sapi.World.PlayerByUid(comp.OwnerUid);

            for (int i = openedNormalDoors.Count - 1; i >= 0; i--)
            {
                var (pos, time) = openedNormalDoors[i];
                var key = (pos.X, pos.Y, pos.Z);
                if (now - time < 1500) continue;
                if (p.DistanceTo(new Vec3d(pos.X + 0.5, pos.Y, pos.Z + 0.5)) < 2.2) continue;

                bool stillNeeded = false;
                if (navigating && path != null)
                {
                    for (int k = pathIdx; k < path.Count && k < pathIdx + 4; k++)
                    {
                        if (path[k].Door == null) continue;
                        BlockPos pathDoor = ResolveDoorBase(path[k].Door) ?? path[k].Door;
                        if (pathDoor.Equals(pos)) { stillNeeded = true; break; }
                    }
                }
                if (stillNeeded) continue;

                if (TryGetDoorState(pos, out bool isOpen) && !isOpen)
                {
                    openedNormalDoors.RemoveAt(i);
                    normalDoorCloseLastAttempt.Remove(key);
                    continue;
                }
                if (normalDoorCloseLastAttempt.TryGetValue(key, out long lastAttempt)
                    && now - lastAttempt < 1000) continue;
                normalDoorCloseLastAttempt[key] = now;

                try
                {
                    BEBehaviorDoor nativeDoor = NativeDoorAt(pos);
                    if (nativeDoor != null)
                    {
                        // ToggleDoorState es el cierre nativo: actualiza animación, vecinos,
                        // estado persistido y la hoja enlazada de puertas dobles.
                        if (doorUser != null && nativeDoor.Opened)
                            nativeDoor.ToggleDoorState(doorUser, false);
                    }
                    else
                    {
                        // Compatibilidad con puertas de otros mods que exponen un BE distinto.
                        SetDoorState(pos, false);
                    }
                }
                catch (Exception ex)
                {
                    LogCd("normal-door-close-" + pos.X + "-" + pos.Y + "-" + pos.Z, 30f,
                        "falló el cierre nativo de la puerta " + pos + ": " + ex.Message);
                }

                if (DoorStateMatches(pos, false))
                {
                    openedNormalDoors.RemoveAt(i);
                    normalDoorCloseLastAttempt.Remove(key);
                    LogCd("normal-door-closed", 2f, "puerta normal cerrada detrás de mí en " + pos);
                }
                else if (doorUser == null)
                {
                    LogCd("normal-door-owner-missing", 30f, "la puerta sigue abierta; reintentaré el cierre cuando el propietario esté conectado");
                }
                else
                {
                    LogCd("normal-door-close-pending", 20f, "el cierre de una puerta normal/multibloque sigue pendiente; volveré a comprobarlo");
                }
            }
        }

        /// <summary>
        /// Cierra las puertas abiertas por el compañero cuando ya se alejó.
        /// La orden de cierre no equivale a un cierre confirmado: la entrada se
        /// conserva y se reintenta mientras el estado siga indicando "abierta".
        /// </summary>
        void CloseDoorsBehind()
        {
            CloseNormalDoorsBehind();
            if (openedDoors.Count == 0) return;
            long now = sapi.World.ElapsedMilliseconds;
            Vec3d p = entity.Pos.XYZ;
            for (int i = openedDoors.Count - 1; i >= 0; i--)
            {
                var (pos, time) = openedDoors[i];
                var key = (pos.X, pos.Y, pos.Z);
                if (now - time < 1500) continue;
                if (p.DistanceTo(new Vec3d(pos.X + 0.5, pos.Y, pos.Z + 0.5)) < 2.2) continue;

                // Si la ruta todavía pasa por esa puerta, se deja abierta.
                bool stillNeeded = false;
                if (navigating && path != null)
                {
                    for (int k = pathIdx; k < path.Count && k < pathIdx + 4; k++)
                    {
                        if (path[k].Door == null) continue;
                        BlockPos pathDoor = ResolveDoorBase(path[k].Door) ?? path[k].Door;
                        if (pathDoor.Equals(pos)) { stillNeeded = true; break; }
                    }
                }
                if (stillNeeded) continue;

                // Nunca retirar la puerta porque SetDoorState aceptó la llamada:
                // puede haber fallado silenciosamente o la actualización puede tardar.
                if (TryGetDoorState(pos, out bool isOpen))
                {
                    if (!isOpen)
                    {
                        openedDoors.RemoveAt(i);
                        doorCloseLastAttempt.Remove(key);
                        continue;
                    }

                    // Si sigue abierta, reintentar con intervalo para no llamar a la API cada tick.
                    if (doorCloseLastAttempt.TryGetValue(key, out long lastAttempt)
                        && now - lastAttempt < 1200) continue;

                    doorCloseLastAttempt[key] = now;
                    SetDoorState(pos, false);

                    // La lectura posterior manda; no damos por cerrado un portón solo por enviar la orden.
                    if (DoorStateMatches(pos, false))
                    {
                        openedDoors.RemoveAt(i);
                        doorCloseLastAttempt.Remove(key);
                    }
                    else if (!doorCloseWarned)
                    {
                        doorCloseWarned = true;
                        Log("el cierre de puerta/portón sigue pendiente de confirmación; se reintentará");
                    }
                }
                else
                {
                    // Estado no expuesto por este bloque/mod: mandar un único cierre y
                    // conservar el registro sin repetir una posible operación tipo toggle.
                    if (doorCloseLastAttempt.ContainsKey(key)) continue;
                    doorCloseLastAttempt[key] = now;
                    SetDoorState(pos, false);
                    if (!doorCloseWarned)
                    {
                        doorCloseWarned = true;
                        Log("se solicitó cerrar una puerta/portón, pero el bloque no expone un estado verificable");
                    }
                }
            }
        }

    }
}
