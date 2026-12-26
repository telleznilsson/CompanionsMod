using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // La Corte de hierba consulta el mapa compartido sin barridos propios del BlockAccessor.
        enum PlantWorkKind { None, Grass }
        enum PlantWorkPhase { Idle, Search, Validate, Approach, Execute, Verify }

        sealed class PlantPathSearchState
        {
            public readonly Dictionary<(int x, int y, int z), NodeRec> All =
                new Dictionary<(int x, int y, int z), NodeRec>();
            public readonly PriorityQueue<NodeRec, double> Open =
                new PriorityQueue<NodeRec, double>();
            public readonly List<Edge> Edges = new List<Edge>(32);
            public Vec3d Destination;
            public double Tolerance;
            public int Expanded;
            public bool Completed;
            public NavigationLearningSearchCache Learning = new NavigationLearningSearchCache();
        }

        sealed class PlantWorkSkippedTargetState
        {
            public int BlockId;
        }

        const int PlantWorkColumnsPerTick = 18;
        // Una columna no observada nunca equivale a una zona agotada. El trabajo
        // permanece abierto hasta que World Awareness confirme sus secciones.
        const int PlantWorkPathExpansionsPerTick = 250;
        // World Awareness performs a broad radius-50 sweep that takes several minutes.
        // Its generic 120 s freshness window can expire before that sweep reaches the
        // next region, causing the local worker to wait for the following full pass.
        // Plant candidates are still checked against the live BlockAccessor and their
        // current block ID/readiness before use, so a longer observation window only
        // keeps the semantic candidate index available; it does not authorize stale work.
        const long PlantWorkObservedMaxAgeMs = 10 * 60 * 1000L;
        const int PlantWorkPathMaxExpansions = 5000;

        PlantWorkKind plantWorkKind = PlantWorkKind.None;
        PlantWorkPhase plantWorkPhase = PlantWorkPhase.Idle;
        BlockPos plantWorkTarget;
        Vec3d plantWorkStand, plantWorkPendingStand, plantWorkLastPosition;
        readonly List<Vec3d> plantWorkRejectedStands = new List<Vec3d>();
        readonly Dictionary<(int x, int y, int z), PlantWorkSkippedTargetState> plantWorkSkippedBlockIds =
            new Dictionary<(int x, int y, int z), PlantWorkSkippedTargetState>();
        float plantWorkProbeTimer, plantWorkNoProgress, plantWorkRetryCooldown;
        // Tiempo del último corte de hierba confirmado por Verify (no movimiento/ruta).
        long plantWorkLastSuccessfulGrassHarvestMs;

        // Vigilante de tiempo por objetivo: si el mismo bloque sigue activo demasiado tiempo
        // sin completarse, se pone en cuarentena por la misma vía que la falta de ruta y se
        // busca otro. Cubre atascos en la fase Ejecutar, que no tenía ningún límite.
        const float PlantWorkExecuteBudgetSeconds = 20f;
        const float PlantWorkTargetBudgetSeconds = 120f;
        BlockPos plantWatchdogTarget;
        float plantWatchdogTotal, plantWatchdogExecute;

        // Posición desde la que se ordenaron por última vez las columnas pendientes.
        const double PlantWorkResortMinMoveSq = 36.0; // 6 bloques
        Vec3d plantWorkSearchSortPos;
        static readonly IComparer<(int x, int z, double distance)> PlantWorkColumnDistanceComparer =
            Comparer<(int x, int z, double distance)>.Create((a, b) => a.distance.CompareTo(b.distance));
        int plantWorkRetries, plantWorkStartNodeFailures;
        bool plantWorkActionSucceeded;
        string plantWorkLabel;

        // Cursor incremental sobre columnas del mapa; nunca se escanea el cubo completo
        // de trabajo en una sola actualización. El orden inicial es de cerca hacia lejos.
        List<(int x, int z, double distance)> plantWorkSearchColumns;
        // Columnas que World Awareness todavía no observó. Se difieren sin detener
        // el recorrido de columnas conocidas y se reintentan con presupuesto limitado.
        List<(int x, int z)> plantWorkDeferredColumns;
        HashSet<(int x, int z)> plantWorkDeferredSet;
        int plantWorkDeferredCursor;
        int plantWorkSearchCursor, plantWorkSearchRadius, plantWorkSearchMinY, plantWorkSearchMaxY;
        int plantWorkSearchMapCenterX, plantWorkSearchMapCenterY, plantWorkSearchMapCenterZ;
        BlockPos plantWorkSearchOrigin;
        PlantWorkKind plantWorkSearchKind;
        bool plantWorkSearchInitialized, plantWorkSearchSawValid, plantWorkSearchWorkedAny;
        bool plantWorkSearchSawSkipped;
        sealed class PlantWorkOwnerNotice
        {
            public string Key;
            public float Cooldown;
            public object[] Extra;
        }

        readonly Queue<PlantWorkOwnerNotice> plantWorkPendingOwnerNotices =
            new Queue<PlantWorkOwnerNotice>();
        long plantWorkNextOwnerNoticeAttemptAtMs;
        // El cierre de cualquier orden de corte de hierba se conserva aparte del estado
        // transitorio del buscador, para que combate/huida no borren la descarga pendiente.
        bool plantWorkCompletionDepositPending;
        bool plantWorkCompletionReported;
        bool plantWorkCompletionWasPartial;
        bool plantWorkCompletionHadLoot;
        bool plantWorkCompletionNeedsDifferentChest;
        PlantWorkKind plantWorkCompletionKind = PlantWorkKind.None;

        // Las posiciones de interacción son solo hipótesis geométricas. La ruta A* real
        // debe confirmarlas antes de que el compañero empiece a caminar.
        List<(Vec3d stand, double score)> plantWorkStandCandidates;
        int plantWorkStandCandidateCursor;
        PlantPathSearchState plantPathSearch;


        bool QueuePlantWorkOwnerNotice(string key, float cooldown, params object[] extra)
        {
            if (string.IsNullOrEmpty(key)) return false;

            // No encolamos otra copia de un aviso que ya se entregó recientemente.
            // Esto evita que un aviso de acceso temporal, todavía en cooldown,
            if (notifyCd.TryGetValue(key, out float activeCooldown) && activeCooldown > 0f)
            {
                Log("aviso de corte de hierba duplicado omitido por cooldown activo: " + key);
                return false;
            }

            // Coalesce identical pending notices. The most recent count is retained,
            // so repeated parked probes do not flood the owner's chat.
            foreach (PlantWorkOwnerNotice queued in plantWorkPendingOwnerNotices)
            {
                if (!string.Equals(queued.Key, key, StringComparison.Ordinal)) continue;
                queued.Cooldown = Math.Max(queued.Cooldown, cooldown);
                queued.Extra = extra ?? Array.Empty<object>();
                return true;
            }

            if (plantWorkPendingOwnerNotices.Count >= 24)
            {
                Log("aviso de corte de hierba retenido: cola de mensajes pendiente llena (" + key + ")");
                return false;
            }
            plantWorkPendingOwnerNotices.Enqueue(new PlantWorkOwnerNotice
            {
                Key = key,
                Cooldown = cooldown,
                Extra = extra ?? Array.Empty<object>()
            });
            return true;
        }

        void TryFlushPendingPlantWorkNotices()
        {
            if (plantWorkPendingOwnerNotices.Count == 0) return;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (now < plantWorkNextOwnerNoticeAttemptAtMs) return;

            // Recorremos la cola completa como máximo una vez. Un aviso cuyo cooldown
            // sigue activo (o cuyo dueño está desconectado) se mueve al final en vez
            // de bloquear avisos independientes que sí pueden entregarse.
            int attemptsRemaining = plantWorkPendingOwnerNotices.Count;
            while (attemptsRemaining-- > 0 && plantWorkPendingOwnerNotices.Count > 0)
            {
                PlantWorkOwnerNotice notice = plantWorkPendingOwnerNotices.Dequeue();
                if (TrySay(notice.Key, notice.Cooldown, notice.Extra ?? Array.Empty<object>()))
                {
                    plantWorkNextOwnerNoticeAttemptAtMs = now + 500L;
                    Log("aviso de corte de hierba enviado al dueño: " + notice.Key);
                    return;
                }

                plantWorkPendingOwnerNotices.Enqueue(notice);
            }

            // No se pudo entregar ninguno. Se conserva cada aviso y se reintenta
            // más tarde; los fallos de uno no impiden que otros se entreguen al volver.
            plantWorkNextOwnerNoticeAttemptAtMs = now + 3000L;
        }

        bool EnsurePlantWorkTarget(PlantWorkKind kind)
        {
            TryFlushPendingPlantWorkNotices();
            if (plantWorkCompletionDepositPending || plantWorkCompletionReported)
            {
                Hold();
                return false;
            }
            if (plantWorkPhase == PlantWorkPhase.Verify && plantWorkKind == PlantWorkKind.Grass) return false;
            BlockPos target = GetPlantWorkTarget(PlantWorkKind.Grass);
            if (target != null)
            {
                if (!IsPlantWorkTargetValid(PlantWorkKind.Grass, target))
                {
                    if (plantWorkKind == PlantWorkKind.Grass)
                        ClearPlantWorkTarget(PlantWorkKind.Grass, false, "el objetivo ya no existe o dejó de estar listo");
                    else ClearStalePlantTarget(PlantWorkKind.Grass);
                    return false;
                }
                if (plantWorkKind != PlantWorkKind.Grass || plantWorkTarget == null || !plantWorkTarget.Equals(target))
                    AdoptPlantWorkTarget(PlantWorkKind.Grass, target);
                return true;
            }

            if (plantWorkKind != PlantWorkKind.Grass || plantWorkPhase != PlantWorkPhase.Search)
            {
                if (plantWorkPhase == PlantWorkPhase.Approach) StopPlantWorkNavigation();
                ResetPlantWorkCoordinator();
                plantWorkKind = PlantWorkKind.Grass;
                plantWorkPhase = PlantWorkPhase.Search;
                plantWorkLabel = "pasto";
                LogPlantWorkTransition("consultar mapa compartido", null);
            }
            if (scanTimer > 0f) { Hold(); return false; }

            if (TryFindWorldAwarePlantTarget(PlantWorkKind.Grass, out BlockPos found, out bool searchComplete))
            {
                AdoptPlantWorkTarget(PlantWorkKind.Grass, found);
                return true;
            }

            bool pending = plantWorkSearchInitialized && plantWorkSearchKind == PlantWorkKind.Grass
                && plantWorkSearchColumns != null
                && (plantWorkSearchCursor < plantWorkSearchColumns.Count
                    || (plantWorkDeferredColumns?.Count ?? 0) > 0);
            if (!searchComplete || pending)
            {
                int deferred = plantWorkDeferredColumns?.Count ?? 0;
                LogCd("plant-awareness-wait-grass", 15f,
                    "mantengo abierta la búsqueda de pasto: " + deferred
                    + " columna(s) esperan confirmación de World Awareness; cursor="
                    + plantWorkSearchCursor + "/" + (plantWorkSearchColumns?.Count ?? 0)
                    + "; no marcaré la zona como terminada ni iniciaré el depósito final hasta verificarlas");
                job = Job.HarvestGrass;
                plantWorkPhase = PlantWorkPhase.Search;
                scanTimer = Math.Max(scanTimer, 0.25f);
                Hold();
                return false;
            }

            job = Job.None;
            bool partial = plantWorkSearchSawSkipped;
            if (!plantWorkSearchSawValid || (plantWorkSearchWorkedAny && !plantWorkSearchSawSkipped))
                LogCd("plant-no-target-grass", 60f,
                    "el mapa terminó el radio local y no encontró más objetivos válidos de pasto");
            else
                LogCd("plant-no-access-grass", 20f,
                    "el mapa encontró objetivos de pasto, pero los restantes fueron omitidos por inaccesibles");
            BeginPlantWorkCompletion(PlantWorkKind.Grass, partial);
            ResetPlantWorkSearchPass();
            Hold();
            return false;
        }



        void BeginPlantWorkCompletion(PlantWorkKind kind, bool partial)
        {
            if (plantWorkCompletionDepositPending || plantWorkCompletionReported) return;
            if (kind == PlantWorkKind.Grass && plantWorkSearchInitialized
                && plantWorkSearchKind == kind && plantWorkSearchColumns != null
                && (plantWorkSearchCursor < plantWorkSearchColumns.Count
                    || (plantWorkDeferredColumns?.Count ?? 0) > 0))
            {
                job = Job.HarvestGrass;
                plantWorkPhase = PlantWorkPhase.Search;
                scanTimer = Math.Max(scanTimer, 0.25f);
                LogCd("grass-completion-blocked-by-awareness", 15f,
                    "bloqueé el cierre del césped porque todavía hay columnas locales sin verificar: cursor="
                    + plantWorkSearchCursor + "/" + plantWorkSearchColumns.Count
                    + "; diferidas=" + (plantWorkDeferredColumns?.Count ?? 0));
                Hold();
                return;
            }
            plantWorkCompletionKind = kind;
            plantWorkCompletionWasPartial = partial;
            plantWorkCompletionHadLoot = HasLoot();
            plantWorkCompletionDepositPending = true;
            job = Job.None;
            StopPlantWorkNavigation();
            Log("cierre de corte de hierba preparado: tipo=" + kind
                + "; botín=" + CountLoot() + "; barrido parcial=" + partial
                + "; buscaré almacenamiento antes de enviar el aviso final");
            if (!HasLoot()) CompletePlantWorkCompletionAfterDeposit();
        }

        void CompletePlantWorkCompletionAfterDeposit()
        {
            if (!plantWorkCompletionDepositPending || HasLoot()) return;

            PlantWorkKind completedKind = plantWorkCompletionKind;
            string label = GetPlantWorkLabel(completedKind);
            bool sameWorkSession = comp != null && comp.IsHired
                && comp.Role == CompanionRole.Harvester
                && comp.Order == CompanionOrder.Work;
            bool partial = plantWorkCompletionWasPartial;
            bool hadLoot = plantWorkCompletionHadLoot;

            plantWorkCompletionDepositPending = false;
            plantWorkCompletionReported = sameWorkSession;
            plantWorkCompletionKind = PlantWorkKind.None;
            plantWorkCompletionWasPartial = false;
            plantWorkCompletionHadLoot = false;
            plantWorkCompletionNeedsDifferentChest = false;

            // El cierre puede ocurrir sin botín (HarvesterWork aún es propietario)
            // o después de una transferencia (Deposit es propietario y puede reanudar
            // HarvesterWork). Liberamos solo los estados que realmente sean actuales.
            if (coordinatedTaskOwner == AutonomyIntent.Deposit)
                TaskCoordinatorComplete(AutonomyIntent.Deposit, "descarga final de corte de hierba completada");
            // También elimina HarvesterWork de la pila si el coordinador reanudó otra
            // tarea (por ejemplo, un desollado) después de cerrar Deposit.
            TaskCoordinatorComplete(AutonomyIntent.HarvesterWork,
                "barrido local terminado y botín descargado");
            if (comp?.IsHired == true && sameWorkSession && hadLoot && !partial)
                RecordPersonalMemory(CompanionPersonalMemoryType.HarvestCompleted, 0d);

            string noticeKey = !hadLoot ? "msg-recollection-complete-empty"
                : partial ? "msg-recollection-complete-partial" : "msg-recollection-complete";

            // Una confirmación final pertenece a una orden de trabajo concreta. No es
            // un aviso repetido de progreso: debe enviarse aunque la misma clave haya
            // cola y TrySay siguen aplicando el cooldown normal después de entregarla.
            notifyCd.Remove(noticeKey);
            bool completionNoticeQueued = QueuePlantWorkOwnerNotice(noticeKey, 3600, label);
            Log("descarga de corte de hierba confirmada: no queda botín en la mochila; "
                + (completionNoticeQueued ? "aviso final en cola para " : "aviso final pendiente de reintento para ")
                + label);
        }

        void ResetPlantWorkCompletionState()
        {
            plantWorkCompletionDepositPending = false;
            plantWorkCompletionReported = false;
            plantWorkCompletionWasPartial = false;
            plantWorkCompletionHadLoot = false;
            plantWorkCompletionNeedsDifferentChest = false;
            plantWorkCompletionKind = PlantWorkKind.None;
        }

        /// <summary>
        /// Las columnas se ordenan una vez por pasada, de cerca a lejos del punto donde estaba el
        /// compañero al empezar. Conforme avanza, ese orden lo obliga a cruzar el área de un lado a
        /// otro. Cuando se ha desplazado unos bloques se reordena solo la parte pendiente (nunca las
        /// </summary>
        void ResortPlantWorkColumnsNearNpc(PlantWorkKind kind)
        {
            if (plantWorkSearchColumns == null || entity?.Pos == null) return;
            int start = plantWorkSearchCursor;
            int count = plantWorkSearchColumns.Count - start;
            if (start < 0 || count < 16) return;

            Vec3d pos = entity.Pos.XYZ;
            if (plantWorkSearchSortPos != null && pos.SquareDistanceTo(plantWorkSearchSortPos.X,
                plantWorkSearchSortPos.Y, plantWorkSearchSortPos.Z) < PlantWorkResortMinMoveSq) return;

            for (int i = start; i < plantWorkSearchColumns.Count; i++)
            {
                var column = plantWorkSearchColumns[i];
                plantWorkSearchColumns[i] = (column.x, column.z,
                    pos.SquareDistanceTo(column.x + 0.5, pos.Y, column.z + 0.5));
            }
            plantWorkSearchColumns.Sort(start, count, PlantWorkColumnDistanceComparer);
            plantWorkSearchSortPos = pos.Clone();
        }

        bool TryFindWorldAwarePlantTarget(PlantWorkKind kind, out BlockPos target, out bool complete)
        {
            target = null;
            complete = false;
            EnsurePlantWorkSearch(PlantWorkKind.Grass);
            if (plantWorkSearchColumns == null || plantWorkSearchColumns.Count == 0)
            {
                complete = plantWorkDeferredColumns == null || plantWorkDeferredColumns.Count == 0;
                return false;
            }

            long now = sapi.World.ElapsedMilliseconds;
            int processed = 0;
            IBlockAccessor blockAccessor = sapi.World.BlockAccessor;
            BlockPos bestLearned = null;
            BlockPos bestGeometric = null;
            double bestLearnedScore = double.MaxValue;
            double bestGeometricScore = double.MaxValue;
            bool learned = HasDecisionLearningExperience(DecisionLearningDomain.Harvest,
                DecisionLearningAction.HarvestGrass);
            if (learned) PrepNav();
            ResortPlantWorkColumnsNearNpc(PlantWorkKind.Grass);

            while (plantWorkSearchCursor < plantWorkSearchColumns.Count
                && processed < PlantWorkColumnsPerTick)
            {
                var column = plantWorkSearchColumns[plantWorkSearchCursor++];
                processed++;
                if (!worldAwareness.IsInsideCurrentMapRadius(column.x, column.z)
                    || !worldAwareness.IsRangeObserved(column.x, column.z,
                        plantWorkSearchMinY, plantWorkSearchMaxY, now, PlantWorkObservedMaxAgeMs))
                {
                    DeferPlantWorkColumn(column.x, column.z);
                    continue;
                }
                if (!TryFindPlantTargetInColumn(PlantWorkKind.Grass, column.x, column.z,
                    blockAccessor, out BlockPos candidate)) continue;
                if (!learned)
                {
                    target = candidate;
                    Log("objetivo pasto descubierto por World Awareness en " + target
                        + "; columna " + plantWorkSearchCursor + "/" + plantWorkSearchColumns.Count);
                    return true;
                }
                double geometric = entity.Pos.XYZ.SquareDistanceTo(
                    candidate.X + 0.5, candidate.Y + 0.5, candidate.Z + 0.5);
                if (geometric < bestGeometricScore)
                {
                    bestGeometricScore = geometric;
                    bestGeometric = candidate.Copy();
                }
                double score = ScoreHarvestTarget(PlantWorkKind.Grass, candidate, navigationPrepared: true);
                if (score < bestLearnedScore)
                {
                    bestLearnedScore = score;
                    bestLearned = candidate.Copy();
                }
            }

            int deferredChecks = 0;
            while (plantWorkDeferredColumns != null && plantWorkDeferredColumns.Count > 0
                && processed < PlantWorkColumnsPerTick
                && deferredChecks < plantWorkDeferredColumns.Count)
            {
                if (plantWorkDeferredCursor >= plantWorkDeferredColumns.Count) plantWorkDeferredCursor = 0;
                var column = plantWorkDeferredColumns[plantWorkDeferredCursor];
                bool observed = worldAwareness.IsInsideCurrentMapRadius(column.x, column.z)
                    && worldAwareness.IsRangeObserved(column.x, column.z,
                        plantWorkSearchMinY, plantWorkSearchMaxY, now, PlantWorkObservedMaxAgeMs);
                if (!observed)
                {
                    plantWorkDeferredCursor++;
                    deferredChecks++;
                    processed++;
                    continue;
                }
                RemoveDeferredPlantWorkColumnAtCursor();
                processed++;
                deferredChecks = 0;
                if (!TryFindPlantTargetInColumn(PlantWorkKind.Grass, column.x, column.z,
                    blockAccessor, out BlockPos candidate)) continue;
                if (!learned)
                {
                    target = candidate;
                    Log("objetivo pasto descubierto en columna diferida de World Awareness en " + target);
                    return true;
                }
                double geometric = entity.Pos.XYZ.SquareDistanceTo(
                    candidate.X + 0.5, candidate.Y + 0.5, candidate.Z + 0.5);
                if (geometric < bestGeometricScore)
                {
                    bestGeometricScore = geometric;
                    bestGeometric = candidate.Copy();
                }
                double score = ScoreHarvestTarget(PlantWorkKind.Grass, candidate, navigationPrepared: true);
                if (score < bestLearnedScore)
                {
                    bestLearnedScore = score;
                    bestLearned = candidate.Copy();
                }
            }

            if (bestLearned != null)
            {
                target = bestLearned;
                if (bestGeometric != null && !bestGeometric.Equals(bestLearned))
                    GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Harvest);
                Log("seleccioné objetivo de pasto usando la memoria de experiencias entre "
                    + processed + " columnas verificadas; coste aprendido=" + bestLearnedScore.ToString("0.00")
                    + "; destino=" + target);
                return true;
            }

            complete = plantWorkSearchCursor >= plantWorkSearchColumns.Count
                && (plantWorkDeferredColumns?.Count ?? 0) == 0;
            return false;
        }





        void DeferPlantWorkColumn(int x, int z)
        {
            if (plantWorkDeferredSet == null) plantWorkDeferredSet = new HashSet<(int x, int z)>();
            if (plantWorkDeferredColumns == null) plantWorkDeferredColumns = new List<(int x, int z)>();
            var key = (x, z);
            if (plantWorkDeferredSet.Add(key)) plantWorkDeferredColumns.Add(key);
        }

        void RemoveDeferredPlantWorkColumnAtCursor()
        {
            if (plantWorkDeferredColumns == null || plantWorkDeferredColumns.Count == 0) return;
            if (plantWorkDeferredCursor >= plantWorkDeferredColumns.Count) plantWorkDeferredCursor = 0;
            var key = plantWorkDeferredColumns[plantWorkDeferredCursor];
            plantWorkDeferredColumns.RemoveAt(plantWorkDeferredCursor);
            plantWorkDeferredSet?.Remove(key);
            if (plantWorkDeferredColumns.Count == 0) plantWorkDeferredCursor = 0;
            else if (plantWorkDeferredCursor >= plantWorkDeferredColumns.Count) plantWorkDeferredCursor = 0;
        }

        bool TryFindPlantTargetInColumn(PlantWorkKind kind, int x, int z,
            IBlockAccessor blockAccessor, out BlockPos target)
        {
            target = null;
            BlockPos nearest = null;
            double nearestDistance = double.MaxValue;
            for (int y = plantWorkSearchMinY; y <= plantWorkSearchMaxY; y++)
            {
                if (!worldAwareness.TryGetVerifiedObject(x, y, z,
                    out WorldAwarenessObject known) || known.Kind != WorldAwarenessKind.Grass) continue;
                BlockPos candidate = new BlockPos(known.X, known.Y, known.Z);
                Block current = blockAccessor.GetBlock(candidate);
                if (current == null || current.Id != known.BlockId)
                {
                    worldAwareness.InvalidateCell(candidate.X, candidate.Y, candidate.Z);
                    DeferPlantWorkColumn(x, z);
                    continue;
                }
                if (!IsPlantWorkTargetValid(PlantWorkKind.Grass, candidate)) continue;
                plantWorkSearchSawValid = true;
                var key = (candidate.X, candidate.Y, candidate.Z);
                if (plantWorkSkippedBlockIds.TryGetValue(key, out PlantWorkSkippedTargetState skipped))
                {
                    if (skipped.BlockId == current.Id) continue;
                    plantWorkSkippedBlockIds.Remove(key);
                    worldAwareness.MarkObjectAccess(candidate.X, candidate.Y, candidate.Z,
                        WorldAwarenessAccess.Unknown);
                }
                double distance = entity.Pos.XYZ.SquareDistanceTo(
                    candidate.X + 0.5, candidate.Y + 0.5, candidate.Z + 0.5);
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = candidate;
                }
            }
            target = nearest;
            return target != null;
        }











        void EnsurePlantWorkSearch(PlantWorkKind kind)
        {
            int radius = Math.Max(1, comp.HarvesterRadius);
            BlockPos origin = comp.EnsureWorkAnchor(entity.Pos.AsBlockPos);
            bool moved = plantWorkSearchOrigin == null
                || plantWorkSearchOrigin.X != origin.X || plantWorkSearchOrigin.Y != origin.Y
                || plantWorkSearchOrigin.Z != origin.Z || plantWorkSearchOrigin.dimension != origin.dimension;
            if (plantWorkSearchInitialized && plantWorkSearchKind == PlantWorkKind.Grass
                && plantWorkSearchRadius == radius && !moved) return;

            ResetPlantWorkSearchPass();
            plantWorkSearchKind = PlantWorkKind.Grass;
            plantWorkSearchRadius = radius;
            plantWorkSearchOrigin = origin.Copy();
            plantWorkSearchMapCenterX = worldAwareness.CenterX;
            plantWorkSearchMapCenterY = worldAwareness.CenterY;
            plantWorkSearchMapCenterZ = worldAwareness.CenterZ;
            plantWorkSearchMinY = Math.Max(0, origin.Y - 16);
            plantWorkSearchMaxY = Math.Min(sapi.World.BlockAccessor.MapSizeY - 1, origin.Y + 20);
            plantWorkSearchColumns = new List<(int x, int z, double distance)>();
            Vec3d current = entity.Pos.XYZ;
            for (int x = origin.X - radius; x <= origin.X + radius; x++)
            for (int z = origin.Z - radius; z <= origin.Z + radius; z++)
            {
                long dx = (long)x - origin.X;
                long dz = (long)z - origin.Z;
                if (dx * dx + dz * dz > (long)radius * radius) continue;
                plantWorkSearchColumns.Add((x, z,
                    current.SquareDistanceTo(x + 0.5, current.Y, z + 0.5)));
            }
            plantWorkSearchColumns.Sort(PlantWorkColumnDistanceComparer);
            plantWorkSearchSortPos = current.Clone();
            plantWorkSearchCursor = 0;
            plantWorkDeferredColumns = new List<(int x, int z)>();
            plantWorkDeferredSet = new HashSet<(int x, int z)>();
            plantWorkDeferredCursor = 0;
            plantWorkSearchInitialized = true;
            Log("consulta World Awareness iniciada: tipo=pasto; radio=" + radius
                + "; columnas=" + plantWorkSearchColumns.Count + "; ancla=" + origin
                + "; vertical=" + plantWorkSearchMinY + ".." + plantWorkSearchMaxY);
        }


        BlockPos GetPlantWorkTarget(PlantWorkKind kind)
        {
            return recollectionPos;
        }



        string GetPlantWorkLabel(PlantWorkKind kind) => "pasto";


        void AdoptPlantWorkTarget(PlantWorkKind kind, BlockPos target)
        {
            if (target == null) return;
            // Cada objetivo local encontrado reinicia la gracia: no cerrar la orden
            // inmediatamente después de terminar de trabajar un objetivo diferido.
            if (plantWorkKind != kind || plantWorkTarget == null || !plantWorkTarget.Equals(target))
            {
                if (plantWorkPhase == PlantWorkPhase.Approach) StopPlantWorkNavigation();
                ResetPlantWorkCoordinator();
            }
            plantWorkKind = kind;
            plantWorkTarget = target.Copy();
            recollectionPos = target.Copy();
            job = Job.HarvestGrass;
            jobStand = null;
            plantWorkLabel = GetPlantWorkLabel(kind);
            plantWorkPhase = PlantWorkPhase.Validate;
            SetHarvestLearningTarget(kind, target);
            plantWorkLastPosition = entity.Pos.XYZ.Clone();
            LogPlantWorkTransition("validar objetivo del mapa", target);
        }

        void ClearStalePlantTarget(PlantWorkKind kind)
        {
            recollectionPos = null;
            jobStand = null;
            ResetPlantWorkCoordinator();
        }

        /// <summary>
        /// VALIDAR → APROXIMAR → EJECUTAR. Cada tick comprueba como máximo una ruta A* vegetal,
        /// con límite de expansiones, y reutiliza la ruta confirmada para iniciar el movimiento.
        /// </summary>
        bool StepPlantWork(PlantWorkKind kind, BlockPos target, int searchRadius,
            double reachedHorizontal, double reachedVertical, double interactionDistance,
            double interactionVertical, float speed, float stopDistance, string label)
        {
            if (target == null) return false;
            if (plantWorkKind != kind || plantWorkTarget == null || !plantWorkTarget.Equals(target))
                AdoptPlantWorkTarget(kind, target);

            if (plantWorkRetryCooldown > 0f)
            {
                plantWorkRetryCooldown = Math.Max(0f, plantWorkRetryCooldown - dtNow);
                return false;
            }
            if (plantWorkPhase == PlantWorkPhase.Verify) return false;
            if (TickPlantWorkWatchdog(kind, target)) return false;
            if (plantWorkPhase == PlantWorkPhase.Execute) return true;

            if (!IsPlantWorkTargetValid(kind, target))
            {
                ClearPlantWorkTarget(kind, false, "el objetivo cambió antes de trabajar");
                return false;
            }

            bool safeImmediateInteraction = IsGrassWithinCurrentInteractionRange(
                target, interactionDistance, interactionVertical);
            if (safeImmediateInteraction)
            {
                plantWorkSkippedBlockIds.Remove((target.X, target.Y, target.Z));
                StopPlantWorkNavigation();
                plantWorkStand = entity.Pos.XYZ.Clone();
                jobStand = plantWorkStand.Clone();
                plantWorkLastPosition = entity.Pos.XYZ.Clone();
                plantWorkProbeTimer = plantWorkNoProgress = 0f;
                plantWorkPhase = PlantWorkPhase.Execute;
                return true;
            }

            if (plantWorkPhase == PlantWorkPhase.Validate)
            {
                if (plantPathSearch != null)
                {
                    List<PathStep> preparedPath;
                    bool pathComplete = AdvancePlantPathSearch(plantPathSearch,
                        PlantWorkPathExpansionsPerTick, PlantWorkPathMaxExpansions, out preparedPath);
                    if (!pathComplete) return false;

                    PlantPathSearchState completedSearch = plantPathSearch;
                    int completedExpansions = completedSearch?.Expanded ?? 0;
                    int remainingOpen = completedSearch?.Open.Count ?? 0;
                    bool stoppedAtBudget = completedExpansions >= PlantWorkPathMaxExpansions
                        && remainingOpen > 0;
                    Vec3d failedStand = plantWorkPendingStand?.Clone();
                    Vec3d failedDestination = completedSearch?.Destination?.Clone();
                    plantPathSearch = null;
                    if (preparedPath != null)
                    {
                        plantWorkStand = plantWorkPendingStand?.Clone();
                        jobStand = plantWorkPendingStand?.Clone();
                        plantWorkPendingStand = null;
                        plantWorkLastPosition = entity.Pos.XYZ.Clone();
                        plantWorkProbeTimer = plantWorkNoProgress = 0f;
                        plantWorkPhase = PlantWorkPhase.Approach;
                        plantWorkStartNodeFailures = 0;
                        worldAwareness.MarkObjectAccess(target.X, target.Y, target.Z,
                            WorldAwarenessAccess.Reachable);
                        plantWorkSkippedBlockIds.Remove((target.X, target.Y, target.Z));
                                LogPlantWorkTransition("aproximar por ruta incremental confirmada", target);
                        GoToWithPreparedPath(plantWorkStand, speed, 0.35f, preparedPath);
                        return false;
                    }
                    Log("ruta vegetal no confirmada para " + label + " en " + target
                        + "; resultado=" + (stoppedAtBudget ? "límite de expansiones" : "frontera abierta agotada")
                        + "; expansiones=" + completedExpansions
                        + "; nodos abiertos=" + remainingOpen
                        + "; origen=" + (entity == null || entity.Pos == null
                            ? "-" : entity.Pos.AsBlockPos.ToString())
                        + "; candidato=" + (failedStand?.ToString() ?? "-")
                        + "; destino=" + (failedDestination?.ToString() ?? "-"));
                    if (plantWorkPendingStand != null && !ContainsPlantWorkStand(plantWorkPendingStand))
                        plantWorkRejectedStands.Add(plantWorkPendingStand.Clone());
                    plantWorkPendingStand = null;
                    // Se conserva el presupuesto original; el diagnóstico distingue
                    // frontera agotada de una búsqueda detenida por el límite de 5000.
                    return false;
                }

                if (plantWorkStandCandidates == null)
                {
                    plantWorkStandCandidates = FindPlantWorkStandCandidates(target, searchRadius,
                        interactionDistance, interactionVertical);
                    plantWorkStandCandidateCursor = 0;
                    Log("accesos geométricos para " + label + ": " + plantWorkStandCandidates.Count
                        + "; las rutas se validan incrementalmente en varios ticks");
                }

                if (plantWorkStandCandidateCursor < plantWorkStandCandidates.Count)
                {
                    var candidate = plantWorkStandCandidates[plantWorkStandCandidateCursor++];
                    blockedCells.Clear();
                    lastPlanNoStart = false;
                    plantPathSearch = new PlantPathSearchState();
                    if (!BeginPlantPathSearch(plantPathSearch, entity.Pos.XYZ, candidate.stand, 0.8))
                    {
                        plantPathSearch = null;
                        if (lastPlanNoStart)
                        {
                            plantWorkStartNodeFailures++;
                            plantWorkStandCandidateCursor--;
                            plantWorkRetryCooldown = 0.35f;
                            if (plantWorkStartNodeFailures >= 3)
                                ClearPlantWorkTarget(kind, true,
                                    "no pude obtener un nodo inicial estable; descarto este objetivo y pruebo otro");
                        }
                        return false;
                    }
                    plantWorkPendingStand = candidate.stand.Clone();
                    Log("inicio validación incremental de ruta hacia " + candidate.stand
                        + "; máximo " + PlantWorkPathMaxExpansions + " expansiones, "
                        + PlantWorkPathExpansionsPerTick + " por tick");
                    return false;
                }

                ClearPlantWorkTarget(kind, true,
                    "no existe ruta confirmada hacia ninguna posición de interacción; descarto este objetivo y continúo");
                return false;
            }

            if (plantWorkPhase != PlantWorkPhase.Approach || plantWorkStand == null) return false;
            if (!IsPlantWorkTargetValid(kind, target))
            {
                ClearPlantWorkTarget(kind, false, "el objetivo cambió mientras me aproximaba");
                return false;
            }

            Vec3d center = new Vec3d(target.X + 0.5, target.Y + 0.5, target.Z + 0.5);
            if (Reached(plantWorkStand, reachedHorizontal, reachedVertical))
            {
                double distance = entity.Pos.XYZ.DistanceTo(center);
                double vertical = Math.Abs(entity.Pos.Y - center.Y);
                if (distance <= interactionDistance && vertical <= interactionVertical)
                {
                    StopNav();
                    plantWorkPhase = PlantWorkPhase.Execute;
                    plantWorkProbeTimer = plantWorkNoProgress = 0f;
                    LogPlantWorkTransition("ejecutar", target);
                    return true;
                }
                TryPlantWorkAlternative(searchRadius, interactionDistance, interactionVertical,
                    "llegué a una superficie fuera del alcance de interacción");
                return false;
            }

            if (navigating)
            {
                plantWorkProbeTimer = 0f;
                plantWorkNoProgress = 0f;
                plantWorkLastPosition = entity.Pos.XYZ.Clone();
                return false;
            }

            plantWorkProbeTimer += dtNow;
            if (plantWorkProbeTimer >= 1f)
            {
                Vec3d current = entity.Pos.XYZ;
                double moved = plantWorkLastPosition == null ? 0 : current.DistanceTo(plantWorkLastPosition);
                if (moved < 0.14) plantWorkNoProgress += plantWorkProbeTimer;
                else plantWorkNoProgress = 0f;
                plantWorkLastPosition = current.Clone();
                plantWorkProbeTimer = 0f;
            }
            if (plantWorkNoProgress >= 3.5f)
            {
                TryPlantWorkAlternative(searchRadius, interactionDistance, interactionVertical,
                    "la ruta dejó de avanzar");
                return false;
            }
            if (!navigating || navTarget == null || navTarget.DistanceTo(plantWorkStand) > 0.45)
                GoTo(plantWorkStand, speed, stopDistance, 0.45);
            return false;
        }

        /// <summary>
        /// Descarta (con cuarentena) un objetivo que lleva demasiado tiempo activo. Solo cuenta los
        /// ticks en que el coordinador trabaja con él: las esperas por mochila llena, gravedad,
        /// combate, huida o depósito no consumen el presupuesto.
        /// </summary>
        bool TickPlantWorkWatchdog(PlantWorkKind kind, BlockPos target)
        {
            if (target == null) return false;
            if (plantWatchdogTarget == null || !plantWatchdogTarget.Equals(target))
            {
                plantWatchdogTarget = target.Copy();
                plantWatchdogTotal = plantWatchdogExecute = 0f;
                return false;
            }

            plantWatchdogTotal += dtNow;
            if (plantWorkPhase == PlantWorkPhase.Execute) plantWatchdogExecute += dtNow;
            else plantWatchdogExecute = 0f;

            bool executeExpired = plantWatchdogExecute >= PlantWorkExecuteBudgetSeconds;
            bool totalExpired = plantWatchdogTotal >= PlantWorkTargetBudgetSeconds;
            if (!executeExpired && !totalExpired) return false;

            string reason = executeExpired
                ? "llevo " + PlantWorkExecuteBudgetSeconds.ToString("0") + " s ejecutando el mismo objetivo sin completarlo"
                : "llevo " + PlantWorkTargetBudgetSeconds.ToString("0") + " s con el mismo objetivo sin terminarlo";
            plantWatchdogTarget = null;
            plantWatchdogTotal = plantWatchdogExecute = 0f;
            ClearPlantWorkTarget(kind, true, "vigilante de corte de hierba: " + reason + "; lo descarto y pruebo otro");
            return true;
        }

        bool IsGrassWithinCurrentInteractionRange(BlockPos target, double interactionDistance, double interactionVertical)
        {
            if (target == null || entity?.Pos == null) return false;
            Vec3d center = new Vec3d(target.X + 0.5, target.Y + 0.5, target.Z + 0.5);
            return entity.Pos.XYZ.DistanceTo(center) <= interactionDistance
                && Math.Abs(entity.Pos.Y - center.Y) <= interactionVertical;
        }

        bool IsPlantWorkTargetValid(PlantWorkKind kind, BlockPos target)
        {
            if (target == null || sapi?.World?.BlockAccessor == null) return false;
            Block block = sapi.World.BlockAccessor.GetBlock(target);
            if (!IsCuttableTallGrass(block)) return false;
            Block eaten = sapi.World.GetBlock(block.CodeWithVariant("tallgrass", "eaten"));
            return eaten != null && eaten.Id != 0 && eaten.Id != block.Id;
        }


        List<(Vec3d stand, double score)> FindPlantWorkStandCandidates(BlockPos target, int radius,
            double interactionDistance, double interactionVertical)
        {
            PrepNav();
            Vec3d me = entity.Pos.XYZ;
            Vec3d center = new Vec3d(target.X + 0.5, target.Y + 0.5, target.Z + 0.5);
            var candidates = new List<(Vec3d stand, double score)>();
            for (int dx = -radius; dx <= radius; dx++)
            for (int dz = -radius; dz <= radius; dz++)
            for (int dy = -2; dy <= 2; dy++)
            {
                if (dx == 0 && dz == 0 && dy == 0) continue;
                int x = target.X + dx, y = target.Y + dy, z = target.Z + dz;
                if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)) continue;
                if (door != null || ladder) continue;
                Vec3d stand = new Vec3d(x + 0.5, surface, z + 0.5);
                double distanceToTarget = stand.DistanceTo(center);
                if (distanceToTarget > interactionDistance
                    || Math.Abs(stand.Y - center.Y) > interactionVertical) continue;
                if (ContainsPlantWorkStand(stand)) continue;
                double edgeRisk = CliffPenalty(x, y, z);
                double score = me.SquareDistanceTo(stand.X, stand.Y, stand.Z)
                    + distanceToTarget * distanceToTarget * 0.35 + edgeRisk * 1.25;
                candidates.Add((stand, score));
            }
            candidates.Sort((a, b) => a.score.CompareTo(b.score));
            return candidates;
        }



        void TryPlantWorkAlternative(int radius, double interactionDistance, double interactionVertical,
            string reason)
        {
            if (plantWorkStand != null && !ContainsPlantWorkStand(plantWorkStand))
                plantWorkRejectedStands.Add(plantWorkStand.Clone());
            plantWorkRetries++;
            StopPlantWorkNavigation();
            plantWorkStand = null;
            jobStand = null;
            plantWorkStandCandidates = null;
            plantWorkStandCandidateCursor = 0;
            plantPathSearch = null;
            plantWorkPhase = PlantWorkPhase.Validate;
            plantWorkLastPosition = entity.Pos.XYZ.Clone();
            plantWorkProbeTimer = plantWorkNoProgress = 0f;
            plantWorkRetryCooldown = 0.25f;
            Log("revalido otro acceso para pasto: " + reason
                + " (alternativa " + plantWorkRetries + ")");
            if (plantWorkRetries > 3)
                ClearPlantWorkTarget(PlantWorkKind.Grass, true,
                    "agoté los accesos alternativos; descarto el objetivo y buscaré otro");
        }


        bool ContainsPlantWorkStand(Vec3d stand)
        {
            if (stand == null) return false;
            foreach (Vec3d prior in plantWorkRejectedStands)
                if (prior != null && prior.DistanceTo(stand) < 0.75) return true;
            return false;
        }

        bool HandlePlantWorkNavigationFailure()
        {
            if (plantWorkPhase != PlantWorkPhase.Approach || plantWorkTarget == null
                || plantWorkKind == PlantWorkKind.None) return false;
            TryPlantWorkAlternative(2, 1.6, 2.5,
                "PathTraverser informó que la ruta falló");
            return true;
        }

        void BeginPlantWorkVerification(bool actionSucceeded)
        {
            plantWorkActionSucceeded = actionSucceeded;
            plantWorkPhase = PlantWorkPhase.Verify;
            StopNav();
            LogPlantWorkTransition("verificar resultado", plantWorkTarget);
        }

        bool TickPlantWorkVerification(PlantWorkKind kind)
        {
            if (plantWorkPhase != PlantWorkPhase.Verify || plantWorkKind != PlantWorkKind.Grass) return false;
            BlockPos target = plantWorkTarget?.Copy();
            bool stillValid = target != null && IsPlantWorkTargetValid(PlantWorkKind.Grass, target);
            if (plantWorkActionSucceeded && !stillValid)
            {
                plantWorkSearchWorkedAny = true;
                plantWorkLastSuccessfulGrassHarvestMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
                RecordHarvestLearningOutcome(target, DecisionLearningOutcome.Success);
                Log("el mapa confirma que el objetivo cambió correctamente en " + target);
            }
            else if (stillValid)
            {
                if (!plantWorkActionSucceeded)
                    RecordHarvestLearningOutcome(target, DecisionLearningOutcome.Unresolved);
                SkipPlantWorkTarget(target, WorldAwarenessAccess.Unknown,
                    plantWorkActionSucceeded
                        ? "la acción no modificó el bloque después del intento"
                        : "no pude confirmar que la acción de corte llegara a ejecutarse");
            }
            ClearPlantWorkFields(PlantWorkKind.Grass);
            ResetPlantWorkCoordinator();
            return true;
        }


        void ClearPlantWorkTarget(PlantWorkKind kind, bool quarantine, string message)
        {
            BlockPos target = plantWorkTarget?.Copy();
            if (quarantine && target != null)
                SkipPlantWorkTarget(target, WorldAwarenessAccess.Unreachable,
                    "no existe un acceso confirmado");
            Log(message + (target == null ? string.Empty : " (" + target + ")"));
            StopPlantWorkNavigation();
            ClearPlantWorkFields(kind);
            ResetPlantWorkCoordinator();
        }

        void SkipPlantWorkTarget(BlockPos target, WorldAwarenessAccess access, string reason)
        {
            if (target == null) return;
            RecordHarvestLearningOutcome(target, access == WorldAwarenessAccess.Unreachable
                ? DecisionLearningOutcome.PathUnavailable : DecisionLearningOutcome.ExecutionFailure);
            Block block = sapi?.World?.BlockAccessor?.GetBlock(target);
            int blockId = block?.Id ?? 0;
            var key = (target.X, target.Y, target.Z);
            plantWorkSkippedBlockIds[key] = new PlantWorkSkippedTargetState { BlockId = blockId };
            plantWorkSearchSawSkipped = true;
            worldAwareness.MarkObjectAccess(target.X, target.Y, target.Z, access);
            Log("objetivo de pasto omitido durante esta orden: " + reason
                + " (bloque " + blockId + ") en " + target);
        }


        void ClearPlantWorkFields(PlantWorkKind kind)
        {
            recollectionPos = null;
            jobStand = null;
            ResetGrassCut();
            job = Job.None;
            scanTimer = 0f;
        }


        void LogPlantWorkTransition(string phase, BlockPos target)
        {
            Log("ciclo de corte de hierba → " + phase + ": tipo=" + plantWorkKind
                + "; objetivo=" + (target?.ToString() ?? "-")
                + "; acceso=" + (plantWorkStand?.ToString() ?? "-")
                + "; intentos=" + plantWorkRetries);
        }

        void ResetPlantWorkSearchPass()
        {
            plantWorkSearchColumns = null;
            plantWorkSearchCursor = 0;
            plantWorkDeferredColumns?.Clear();
            plantWorkDeferredSet?.Clear();
            plantWorkDeferredCursor = 0;
            plantWorkSearchMinY = plantWorkSearchMaxY = 0;
            plantWorkSearchOrigin = null;
            plantWorkSearchKind = PlantWorkKind.None;
            plantWorkSearchRadius = 0;
            plantWorkSearchMapCenterX = plantWorkSearchMapCenterY = plantWorkSearchMapCenterZ = 0;
            plantWorkSearchInitialized = false;
            plantWorkSearchSortPos = null;
            plantWorkSearchSawValid = false;
            plantWorkSearchWorkedAny = false;
            plantWorkSearchSawSkipped = false;
        }


        /// <summary>
        /// Estos reinicios se ejecutan en cada tick de Seguirme/Pausa (DoFollow llama a
        /// 3 Queue y 2 List cada uno); ahora solo se sustituye si contiene datos.
        /// </summary>

        void ResetPlantWorkSearchCaches()
        {
            ResetPlantWorkSearchPass();
            plantWorkSkippedBlockIds.Clear();
        }
        void ResetPlantWorkCoordinator()
        {
            plantWorkKind = PlantWorkKind.None;
            plantWorkPhase = PlantWorkPhase.Idle;
            plantWorkTarget = null;
            plantWorkStand = null;
            plantWorkPendingStand = null;
            plantWorkLastPosition = null;
            plantWorkRejectedStands.Clear();
            plantWorkStandCandidates = null;
            plantWorkStandCandidateCursor = 0;
            plantPathSearch = null;
            plantWorkProbeTimer = 0f;
            plantWorkNoProgress = 0f;
            plantWorkRetryCooldown = 0f;
            plantWorkRetries = 0;
            plantWorkStartNodeFailures = 0;
            plantWorkActionSucceeded = false;
            plantWorkLabel = null;
            plantWatchdogTarget = null;
            plantWatchdogTotal = plantWatchdogExecute = 0f;
        }

    }
}
