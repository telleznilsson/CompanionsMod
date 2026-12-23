using System;
using System.Collections.Generic;
using System.Globalization;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        const string GuardExplorationMemoryAttribute = "companion:guardExplorationReturnPath";
        const int GuardExplorationMaxDepth = 10;

        // La exploración vertical usa una pila de posiciones seguras. Cada vez que el
        // guardia entra en una habitación nueva conserva el punto desde el que llegó;
        // cuando agota las conexiones de esa habitación, vuelve al último punto guardado.
        readonly List<Vec3d> guardExploreReturnStack = new List<Vec3d>();
        bool guardExploreMemoryLoaded;
        bool guardExploreActive;
        bool guardExploreReturning;
        float guardExploreReturnRetry;
        int guardExploreReturnFailures;
        // Si A* no llega a iniciar un tramo, navigating permanece false y el ciclo
        // antiguo volvía a llamar GoTo indefinidamente sin convertirlo en fallo.
        // Este reloj detecta esa ruta que nunca arranca y devuelve el control a la
        // máquina de exploración para regresar al último anclaje seguro.
        float guardExploreNoNavElapsed;
        float guardExploreProgressElapsed;
        double guardExploreBestStepDistance = double.MaxValue;
        int guardExploreProgressPathIdx = -1;
        const float GuardExplorationNoNavTimeout = 8f;
        // Una ruta puede permanecer marcada como activa aunque el compañero haya
        // dejado de avanzar (por ejemplo, al terminar una bajada o al quedar mal
        // resuelto el último paso de una escalera). Este reloj observa movimiento
        // real en XYZ y no depende de que PathTraverser informe un fallo.
        const float GuardExplorationStallTimeout = 10f;
        const double GuardExplorationProgressDistance = 0.16;

        void EnsureGuardExplorationMemoryLoaded()
        {
            if (guardExploreMemoryLoaded || entity?.WatchedAttributes == null) return;
            guardExploreMemoryLoaded = true;

            string raw = entity.WatchedAttributes.GetString(GuardExplorationMemoryAttribute, "");
            if (string.IsNullOrWhiteSpace(raw)) return;

            string[] entries = raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string entry in entries)
            {
                string[] fields = entry.Split(',');
                if (fields.Length != 3
                    || !double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                    || !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                    || !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
                    continue;

                guardExploreReturnStack.Add(new Vec3d(x, y, z));
                if (guardExploreReturnStack.Count >= GuardExplorationMaxDepth) break;
            }

            if (guardExploreReturnStack.Count > 0)
            {
                // Si el servidor o el mundo se recargó durante una exploración, no
                // reanuda una excursión sin conocer el objetivo pendiente: regresa por
                // los anclajes persistidos y después vuelve a patrullar con normalidad.
                guardExploreActive = true;
                guardExploreReturning = true;
                LogCd("guard-explore-recover-memory", 30f,
                    "recupero mi memoria de exploración; volveré por los puntos seguros que guardé antes de continuar la patrulla");
            }
        }

        void SaveGuardExplorationMemory()
        {
            if (entity?.WatchedAttributes == null) return;
            var parts = new List<string>(guardExploreReturnStack.Count);
            foreach (Vec3d point in guardExploreReturnStack)
            {
                if (point == null) continue;
                parts.Add(point.X.ToString("R", CultureInfo.InvariantCulture) + ","
                    + point.Y.ToString("R", CultureInfo.InvariantCulture) + ","
                    + point.Z.ToString("R", CultureInfo.InvariantCulture));
            }

            entity.WatchedAttributes.SetString(GuardExplorationMemoryAttribute, string.Join(";", parts));
            entity.WatchedAttributes.MarkPathDirty(GuardExplorationMemoryAttribute);
        }

        void ResetGuardExploration(bool clearVisited)
        {
            guardExploreReturnStack.Clear();
            guardExploreActive = false;
            guardExploreReturning = false;
            guardExploreReturnRetry = 0f;
            guardExploreReturnFailures = 0;
            guardExploreNoNavElapsed = 0f;
            guardExploreProgressElapsed = 0f;
            guardExploreBestStepDistance = double.MaxValue;
            guardExploreProgressPathIdx = -1;
            guardExploreMemoryLoaded = true;
            SaveGuardExplorationMemory();
            if (clearVisited) guardInterestVisited.Clear();
        }

        bool TryPushGuardExplorationAnchor()
        {
            EnsureGuardExplorationMemoryLoaded();
            if (guardExploreReturnStack.Count >= GuardExplorationMaxDepth) return false;

            PrepNav();
            NodeRec safeNode = StartNode(entity.Pos.XYZ);
            if (safeNode == null) return false;
            Vec3d anchor;
            if (safeNode.Ladder || safeNode.Door != null)
            {
                // Nunca guardar como punto seguro un peldaño, una escalera de mano
                // o el vano de una puerta: el retorno debe anclarse en suelo estable.
                anchor = FindStandNear(entity.Pos.AsBlockPos, 2, true);
                if (anchor == null || FindPath(entity.Pos.XYZ, anchor, 0.8) == null) return false;
            }
            else
            {
                anchor = new Vec3d(safeNode.X + 0.5, safeNode.Surface, safeNode.Z + 0.5);
            }

            if (guardExploreReturnStack.Count > 0
                && guardExploreReturnStack[guardExploreReturnStack.Count - 1].DistanceTo(anchor) < 1.0)
            {
                guardExploreActive = true;
                guardExploreReturning = false;
                guardExploreNoNavElapsed = 0f;
                return true;
            }

            guardExploreReturnStack.Add(anchor);
            guardExploreActive = true;
            guardExploreReturning = false;
            guardExploreReturnFailures = 0;
            guardExploreNoNavElapsed = 0f;
            SaveGuardExplorationMemory();
            return true;
        }

        bool HasGuardExplorationRoundTrip(Vec3d destination)
        {
            if (destination == null) return false;
            PrepNav();
            BlockPos center = PatrolCenter();
            var savedBlocked = new HashSet<(int, int, int)>(blockedCells);
            try
            {
                blockedCells.Clear();
                List<PathStep> outbound = FindPath(entity.Pos.XYZ, destination, 0.9);
                if (outbound == null || !GuardExplorationPathInsideRadius(outbound, center)) return false;

                // Se exige también la ruta inversa antes de abandonar la habitación actual.
                // No basta con poder bajar por una escalera si después no se puede regresar.
                // Los dos tramos deben permanecer dentro de la esfera de Guardia: así una
                // conexión no puede expulsar la excursión del radio configurado.
                blockedCells.Clear();
                List<PathStep> homeward = FindPath(destination, entity.Pos.XYZ, 0.9);
                return homeward != null && GuardExplorationPathInsideRadius(homeward, center);
            }
            finally
            {
                blockedCells.Clear();
                foreach (var cell in savedBlocked) blockedCells.Add(cell);
            }
        }

        bool GuardExplorationPathInsideRadius(List<PathStep> steps, BlockPos center)
        {
            if (steps == null || center == null) return false;
            foreach (PathStep step in steps)
            {
                if (step.Target == null || !InsideGuardRadius(step.Target, center)) return false;
            }
            return true;
        }

        bool HasGuardExplorationReturnPath()
        {
            EnsureGuardExplorationMemoryLoaded();
            if (!guardExploreActive || guardExploreReturnStack.Count == 0) return false;

            Vec3d destination = guardExploreReturnStack[guardExploreReturnStack.Count - 1];
            PrepNav();
            var savedBlocked = new HashSet<(int, int, int)>(blockedCells);
            try
            {
                blockedCells.Clear();
                return FindPath(entity.Pos.XYZ, destination, 0.9, 7000, null,
                    allowWaterTraversal: GuardExplorationNeedsWaterTraversal()) != null;
            }
            finally
            {
                blockedCells.Clear();
                foreach (var cell in savedBlocked) blockedCells.Add(cell);
            }
        }

        bool GuardExplorationNeedsWaterTraversal()
        {
            // El regreso desde una habitación puede comenzar en agua somera. Test6 ya
            // permite que StartNode acepte el contacto Wade cuando el A* mixto está
            // habilitado; estos tramos de exploración deben pasar ese mismo indicador
            // al ejecutor, no iniciar por error una búsqueda terrestre incompatible.
            return entity != null && (IsEntityInSwimmableWater(entity)
                || IsCachedShallowWadingContact());
        }

        Vec3d RefreshGuardExplorationAnchor(Vec3d savedAnchor)
        {
            if (savedAnchor == null) return null;
            PrepNav();
            int anchorX = (int)Math.Floor(savedAnchor.X);
            int anchorY = (int)Math.Floor(savedAnchor.Y);
            int anchorZ = (int)Math.Floor(savedAnchor.Z);
            BlockPos guardCenter = PatrolCenter();
            Vec3d best = null;
            double bestScore = double.MaxValue;

            // Las posiciones persistidas pueden quedar ligeramente obsoletas si cambió
            // el soporte (losa, escalón o bloque retirado). Solo se corrige cerca del
            // ancla y manteniendo prácticamente su misma cota; no se aplana una conexión
            // ni se sustituye una habitación elevada por el suelo exterior.
            for (int dx = -2; dx <= 2; dx++)
            for (int dz = -2; dz <= 2; dz++)
            for (int dy = -2; dy <= 2; dy++)
            {
                int x = anchorX + dx;
                int y = anchorY + dy;
                int z = anchorZ + dz;
                if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)
                    || door != null || ladder || Math.Abs(surface - savedAnchor.Y) > 2.25d) continue;

                Vec3d stand = new Vec3d(x + 0.5d, surface, z + 0.5d);
                if (guardCenter != null && !InsideGuardRadius(stand, guardCenter)) continue;
                double horizontalSq = (stand.X - savedAnchor.X) * (stand.X - savedAnchor.X)
                    + (stand.Z - savedAnchor.Z) * (stand.Z - savedAnchor.Z);
                double vertical = Math.Abs(stand.Y - savedAnchor.Y);
                double score = horizontalSq * 1.5d + vertical * 2.5d;
                if (score >= bestScore) continue;
                best = stand;
                bestScore = score;
            }

            return best;
        }

        bool StartGuardExplorationReturn()
        {
            EnsureGuardExplorationMemoryLoaded();
            if (guardExploreReturnStack.Count == 0)
            {
                ResetGuardExploration(false);
                return false;
            }
            if (comp?.IsHired == true)
            {
                if (!TaskCoordinatorTryClaim(AutonomyIntent.GuardReturn,
                    "exploración del Guardia: regresar al último ancla segura")) return true;
                RecordAutonomyIntent(AutonomyIntent.GuardReturn);
            }
            if (guardExploreReturnRetry > 0f) return true;

            Vec3d returnTarget = guardExploreReturnStack[guardExploreReturnStack.Count - 1];
            if (guardWaypoint == null || guardWaypoint.DistanceTo(returnTarget) > 0.25d)
            {
                Vec3d refreshedAnchor = RefreshGuardExplorationAnchor(returnTarget);
                if (refreshedAnchor != null && refreshedAnchor.DistanceTo(returnTarget) > 0.25d)
                {
                    guardExploreReturnStack[guardExploreReturnStack.Count - 1] = refreshedAnchor.Clone();
                    returnTarget = refreshedAnchor;
                    SaveGuardExplorationMemory();
                    LogCd("guard-explore-anchor-refresh", 20f,
                        "actualicé el punto de regreso porque cambió el apoyo del ancla guardada; conservo su nivel y la ruta seguirá validándose con A*");
                }
            }
            guardExploreActive = true;
            guardExploreReturning = true;
            guardExploreNoNavElapsed = 0f;
            ResetGuardExplorationProgressWatch();
            guardWaypointInterest = null;
            guardWaypoint = returnTarget.Clone();
            guardWaypointPause = 0f;
            GoTo(guardWaypoint, WalkSpeed, 0.9f, 0.8,
                allowWaterTraversal: GuardExplorationNeedsWaterTraversal());
            LogCd("guard-explore-return", 18f,
                "ya inspeccioné las conexiones cercanas; regreso por la ruta que memoricé hacia la habitación anterior");
            return true;
        }

        void CompleteGuardExplorationReturn()
        {
            if (guardExploreReturnStack.Count > 0)
                guardExploreReturnStack.RemoveAt(guardExploreReturnStack.Count - 1);
            SaveGuardExplorationMemory();
            guardExploreReturning = false;
            guardExploreReturnRetry = 0f;
            guardExploreReturnFailures = 0;
            guardExploreNoNavElapsed = 0f;
            guardExploreProgressElapsed = 0f;
            guardExploreBestStepDistance = double.MaxValue;
            guardExploreProgressPathIdx = -1;
            guardWaypoint = null;
            guardWaypointInterest = null;

            if (guardExploreReturnStack.Count == 0)
            {
                ResetGuardExploration(false);
                guardWaypointPause = 2f;
                LogCd("guard-explore-home", 30f,
                    "regresé al punto seguro de inicio; terminé esta exploración y retomo la patrulla");
            }
            else
            {
                guardWaypointPause = 1.25f;
                LogCd("guard-explore-return-anchor", 6f,
                    "regresé a la habitación anterior; revisaré sus conexiones restantes antes de continuar");
            }
        }

        void RegisterGuardExplorationReturnFailure()
        {
            guardWaypoint = null;
            guardWaypointInterest = null;
            guardExploreNoNavElapsed = 0f;
            guardExploreProgressElapsed = 0f;
            guardExploreBestStepDistance = double.MaxValue;
            guardExploreProgressPathIdx = -1;
            guardExploreReturnRetry = 4f;
            guardExploreReturnFailures++;
            if (guardExploreReturnFailures < 3) return;

            guardExploreReturnFailures = 0;

            // Si cambió el terreno y el ancla inmediata quedó inaccesible, se omite
            // solo ese nivel y se intenta regresar al ancla anterior. No se borra toda
            // la memoria: las habitaciones previas todavía pueden ofrecer una salida.
            if (guardExploreReturnStack.Count > 1)
            {
                guardExploreReturnStack.RemoveAt(guardExploreReturnStack.Count - 1);
                SaveGuardExplorationMemory();
                guardExploreReturnRetry = 4f;
                LogCd("guard-explore-return-skip", 30f,
                    "la conexión inmediata cambió o quedó bloqueada; descarto solo ese anclaje y pruebo regresar al nivel seguro anterior");
                return;
            }

            // En el último anclaje, intenta una salida alternativa hacia el punto de
            // encuentro. La búsqueda usa el mismo A* y no fuerza teletransporte ni
            // relaja las restricciones de caída del navegador.
            BlockPos center = PatrolCenter();
            Vec3d home = center == null ? null
                : FindGuardAnchorStand(center, 3, Math.Min(60, comp.GuardianRadius));
            if (home != null && InsideGuardRadius(home, center))
            {
                guardExploreReturnStack.Clear();
                guardExploreReturnStack.Add(home.Clone());
                SaveGuardExplorationMemory();
                guardExploreReturnRetry = 0f;
                LogCd("guard-explore-return-home-fallback", 30f,
                    "la ruta memorizada ya no está disponible; encontré un acceso alternativo transitable hacia el hogar");
                StartGuardExplorationReturn();
                return;
            }

            // Si tampoco existe una ruta alternativa comprobable, conserva el ancla
            // persistida y espera antes de reintentar; nunca se olvida silenciosamente
            // de dónde intentaba regresar el Guardia.
            guardExploreReturnRetry = 15f;
            guardReturnRetry = 0f;
            LogCd("guard-explore-return-still-blocked", 45f,
                "no encuentro una ruta alternativa segura todavía; conservo la memoria de regreso y volveré a comprobar el acceso antes de abandonar la exploración");
        }

        void ResetGuardExplorationProgressWatch()
        {
            guardExploreProgressElapsed = 0f;
            guardExploreBestStepDistance = double.MaxValue;
            guardExploreProgressPathIdx = -1;
        }

        void AbandonGuardExplorationOutbound(string message)
        {
            StopNav();
            ClearStartNodeRetry();
            noPathTarget = null;
            noPathUntilMs = 0;
            guardExploreProgressElapsed = 0f;
            guardExploreBestStepDistance = double.MaxValue;
            guardExploreProgressPathIdx = -1;
            guardExploreNoNavElapsed = 0f;

            // Enfriar solo la conexión fallida y mantener el ancla desde la que
            // comenzó la excursión. El siguiente ciclo debe iniciar el regreso.
            CompleteGuardInterest(false);
            guardWaypoint = null;
            guardWaypointInterest = null;
            guardExploreReturnFailures = 0;
            guardExploreReturnRetry = 0f;
            guardExploreReturning = guardExploreReturnStack.Count > 0;
            guardWaypointPause = 0.5f;
            LogCd("guard-explore-outbound-stalled", 20f, message);

            if (!guardExploreReturning) ResetGuardExploration(false);
        }

        bool HasReachedGuardExplorationWaypoint()
        {
            if (guardWaypoint == null) return false;

            // Un waypoint de exploración representa el centro/superficie del extremo
            // que se inspeccionará. La tolerancia antigua de 1.25-1.5 bloques permitía
            // terminar un tramo a una celda de distancia; luego A* devolvía el mismo
            // último paso y el seguidor repetía FinishNav indefinidamente.
            // Los puntos de patrulla ordinarios fuera de esta máquina conservan su
            // tolerancia histórica en DoIdle().
            return Reached(guardWaypoint, 0.65, 0.85);
        }

        bool TickGuardExplorationWaypoint(float minCd, float maxCd)
        {
            if (!guardExploreActive || guardWaypoint == null) return false;

            if (HasReachedGuardExplorationWaypoint())
            {
                StopNav();
                if (guardExploreReturning)
                {
                    CompleteGuardExplorationReturn();
                }
                else
                {
                    bool wasExploration = guardWaypointInterest != null;
                    CompleteGuardInterest(true);
                    guardExploreNoNavElapsed = 0f;
                    ResetGuardExplorationProgressWatch();
                    if (wasExploration)
                        LogCd("guard-explore-endpoint", 6f,
                            "llegué al otro extremo de la conexión; ahora inspeccionaré esta habitación y sus siguientes accesos");
                    guardWaypoint = null;
                    guardWaypointPause = wasExploration
                        ? 1.5f
                        : minCd + (float)rand.NextDouble() * Math.Max(0.1f, maxCd - minCd);
                    if (wasExploration) guardInterestScan = 0f;
                }
                return true;
            }

            ContinueGuardExplorationWaypoint();
            return true;
        }

        /// <summary>
        /// Vigila rutas que no consiguen arrancar y rutas activas que dejan de
        /// acercarse al paso asignado. El supervisor se llama desde Tick(), después
        /// de las prioridades legítimas y no exclusivamente desde DoIdle().
        /// </summary>
        void ContinueGuardExplorationWaypoint()
        {
            if (guardWaypoint == null) return;

            if (navigating)
            {
                Vec3d current = entity?.Pos?.XYZ;
                double stepDistance = current == null || path == null || pathIdx >= path.Count
                    ? (current == null ? double.MaxValue : current.DistanceTo(guardWaypoint))
                    : GuardNavStepDistance(path[pathIdx]);

                // Solo cuenta como avance acercarse al paso activo. Un pequeño vaivén,
                // movimiento lateral o teletransporte oscilante ya no reinicia el reloj.
                bool newStep = guardExploreProgressPathIdx != pathIdx;
                bool meaningfulProgress = guardExploreBestStepDistance == double.MaxValue
                    || stepDistance <= guardExploreBestStepDistance - GuardExplorationProgressDistance;
                if (newStep || meaningfulProgress)
                {
                    guardExploreProgressPathIdx = pathIdx;
                    guardExploreBestStepDistance = stepDistance;
                    guardExploreProgressElapsed = 0f;
                }
                else
                {
                    guardExploreProgressElapsed += Math.Max(0.01f, dtNow);
                }

                if (guardExploreProgressElapsed < GuardExplorationStallTimeout) return;

                guardExploreProgressElapsed = 0f;
                if (guardExploreReturning)
                {
                    LogCd("guard-explore-return-stalled", 20f,
                        "la ruta de regreso sigue activa pero dejé de avanzar en " + entity.Pos.AsBlockPos
                        + " hacia " + guardWaypoint + "; paso=" + pathIdx + "/" + (path?.Count ?? 0)
                        + "; distanciaPaso=" + stepDistance.ToString("0.00")
                        + "; detengo ese intento y buscaré otro acceso seguro");
                    StopNav();
                    ClearStartNodeRetry();
                    noPathTarget = null;
                    noPathUntilMs = 0;
                    guardExploreBestStepDistance = double.MaxValue;
                    guardExploreProgressPathIdx = -1;
                    RegisterGuardExplorationReturnFailure();
                    return;
                }

                AbandonGuardExplorationOutbound(
                    "la ruta hacia " + guardWaypoint + " dejó de acercarse al paso activo en " + entity.Pos.AsBlockPos
                    + "; paso=" + pathIdx + "/" + (path?.Count ?? 0)
                    + "; distanciaPaso=" + stepDistance.ToString("0.00")
                    + "; la cancelo y regreso al último punto seguro memorizado");
                return;
            }

            // Reanudar un tramo que fue interrumpido por una prioridad legítima
            // o que terminó sin alcanzar todavía el radio de llegada del waypoint.
            GoTo(guardWaypoint, WalkSpeed, 0.9f, 0.8,
                allowWaterTraversal: guardExploreReturning && GuardExplorationNeedsWaterTraversal());
            if (navigating)
            {
                guardExploreNoNavElapsed = 0f;
                ResetGuardExplorationProgressWatch();
                return;
            }

            guardExploreProgressElapsed = 0f;
            guardExploreBestStepDistance = double.MaxValue;
            guardExploreProgressPathIdx = -1;
            guardExploreNoNavElapsed += Math.Max(0.01f, dtNow);
            if (guardExploreNoNavElapsed < GuardExplorationNoNavTimeout) return;

            guardExploreNoNavElapsed = 0f;
            if (guardExploreReturning)
            {
                LogCd("guard-explore-return-no-start", 20f,
                    "la ruta de regreso no consigue iniciarse; conservaré el anclaje y probaré otro acceso");
                ClearStartNodeRetry();
                noPathTarget = null;
                noPathUntilMs = 0;
                RegisterGuardExplorationReturnFailure();
                return;
            }

            AbandonGuardExplorationOutbound(
                "la ruta hacia " + guardWaypoint + " no consigue iniciarse desde " + entity.Pos.AsBlockPos
                + "; abandono esta conexión y regreso al último punto seguro");
        }
    }
}
