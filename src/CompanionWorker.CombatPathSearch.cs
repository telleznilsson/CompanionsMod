using System;
using System.Collections.Generic;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        bool CombatPositionSearchContextMatches(CombatPositionSearchState state, Entity target,
            CombatPositionSearchMode mode, float meleeSwitchDistance, bool flyingTarget,
            BlockPos guardCenter, Vec3d localCenter, double localRadius)
        {
            if (state == null || target == null || state.TargetEntityId != target.EntityId
                || state.TargetDimension != target.Pos.Dimension
                || state.Mode != mode || state.FlyingTarget != flyingTarget
                || ((mode == CombatPositionSearchMode.Bow || mode == CombatPositionSearchMode.Stone)
                    && Math.Abs(state.MinimumBowShotRange
                        - (mode == CombatPositionSearchMode.Stone
                            ? Math.Max(5.5d, meleeSwitchDistance + 1.0d)
                            : (flyingTarget ? 1.5d : Math.Max(0d, meleeSwitchDistance + 1.0d)))) > 0.05d)
                || state.TargetPosition == null
                || state.TargetPosition.DistanceTo(target.Pos.XYZ) > 1.5d)
                return false;

            bool radiusConstrained = guardCenter != null;
            if (state.RadiusConstrained != radiusConstrained) return false;
            if (radiusConstrained && (state.RadiusX != guardCenter.X
                || state.RadiusY != guardCenter.Y || state.RadiusZ != guardCenter.Z
                || Math.Abs(state.GuardRadius - (comp?.GuardianRadius ?? 0f)) > 0.05f))
                return false;

            bool localConstrained = localCenter != null && localRadius > 0d;
            bool stateLocalConstrained = state.LocalCenter != null && state.LocalRadius > 0d;
            if (localConstrained != stateLocalConstrained) return false;
            if (localConstrained && (state.LocalCenter.DistanceTo(localCenter) > 1.0d
                || Math.Abs(state.LocalRadius - localRadius) > 0.25d)) return false;
            return true;
        }

        System.Func<Vec3d, bool> CreateCombatPositionNodeFilter(BlockPos guardCenter,
            Vec3d localCenter, double localRadius)
        {
            if (guardCenter == null && (localCenter == null || localRadius <= 0d)) return null;
            BlockPos guardCopy = guardCenter?.Copy();
            Vec3d localCopy = localCenter?.Clone();
            double localLimit = localRadius;
            return point => (guardCopy == null || InsideGuardRadius(point, guardCopy))
                && (localCopy == null || localLimit <= 0d
                    || point.DistanceTo(localCopy) <= localLimit);
        }

        List<CombatPositionSearchCandidate> BuildIncrementalMeleeCandidates(Entity target,
            int radius, int maxPathChecks, BlockPos guardCenter, Vec3d localCenter,
            double localRadius, IList<Vec3d> rejectedMeleeStands, out bool incomplete)
        {
            incomplete = false;
            var result = new List<CombatPositionSearchCandidate>();
            if (target == null || !target.Alive || entity?.Pos == null) return result;
            PrepNav();

            BlockPos targetBlock = target.Pos.AsBlockPos;
            Vec3d me = entity.Pos.XYZ;
            Cuboidf body = target.SelectionBox;
            double bodyMinX = target.Pos.X + body.X1;
            double bodyMaxX = target.Pos.X + body.X2;
            double bodyMinZ = target.Pos.Z + body.Z1;
            double bodyMaxZ = target.Pos.Z + body.Z2;
            double bodyMinY = target.Pos.Y + body.Y1;
            double bodyMaxY = target.Pos.Y + body.Y2;
            double bodyHalfX = Math.Max(Math.Abs(body.X1), Math.Abs(body.X2));
            double bodyHalfZ = Math.Max(Math.Abs(body.Z1), Math.Abs(body.Z2));
            int bodyRadius = (int)Math.Ceiling(Math.Max(bodyHalfX, bodyHalfZ) + 1.0);
            int searchRadius = Math.Max(2, Math.Min(7, Math.Max(radius, bodyRadius)));
            int minStandY = Math.Max(targetBlock.Y - 4, (int)Math.Floor(bodyMinY) - 1);
            int maxStandY = Math.Min(targetBlock.Y + 6, (int)Math.Ceiling(bodyMaxY) + 1);
            const double minBodyGap = 0.30;
            const double maxBodyGap = 2.40;

            var candidates = new List<CombatPositionSearchCandidate>();
            for (int dx = -searchRadius; dx <= searchRadius; dx++)
            for (int dz = -searchRadius; dz <= searchRadius; dz++)
            {
                if (dx == 0 && dz == 0) continue;
                int x = targetBlock.X + dx;
                int z = targetBlock.Z + dz;
                for (int y = minStandY; y <= maxStandY; y++)
                {
                    if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)) continue;
                    if (door != null || ladder) continue;
                    Vec3d stand = new Vec3d(x + 0.5, surface, z + 0.5);
                    if (IsRejectedCombatMeleeStand(stand, rejectedMeleeStands)) continue;
                    if (guardCenter != null && !InsideGuardRadius(stand, guardCenter)) continue;
                    if (localCenter != null && localRadius > 0d
                        && stand.DistanceTo(localCenter) > localRadius) continue;

                    double nearestX = Math.Max(bodyMinX, Math.Min(stand.X, bodyMaxX));
                    double nearestZ = Math.Max(bodyMinZ, Math.Min(stand.Z, bodyMaxZ));
                    double edgeDx = stand.X - nearestX;
                    double edgeDz = stand.Z - nearestZ;
                    double bodyGap = Math.Sqrt(edgeDx * edgeDx + edgeDz * edgeDz);
                    if (bodyGap < minBodyGap || bodyGap > maxBodyGap) continue;

                    double moveDistanceSq = me.SquareDistanceTo(stand.X, stand.Y, stand.Z);
                    double verticalOffset = Math.Abs(surface - target.Pos.Y);
                    double score = bodyGap * 1000.0 + moveDistanceSq + verticalOffset * 8.0;
                    candidates.Add(new CombatPositionSearchCandidate
                    {
                        Stand = stand, Score = score, BaseScore = score, BodyGap = bodyGap
                    });
                }
            }
            candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
            if (HasDecisionLearningExperience(DecisionLearningDomain.Combat, DecisionLearningAction.Melee))
            {
                int evaluate = Math.Min(24, candidates.Count);
                for (int i = 0; i < evaluate; i++)
                {
                    CombatPositionSearchCandidate candidate = candidates[i];
                    float[] features = BuildCombatPositionLearningFeatures(target,
                        DecisionLearningAction.Melee, candidate.Stand, candidate.BodyGap, false);
                    double learnedRisk = GetLearnedRiskPenalty(features, 8d);
                    candidate.LearnedPenalty = learnedRisk * 2d;
                    candidate.Score = candidate.BaseScore + candidate.LearnedPenalty;
                }
                candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
            }

            int lineChecks = 0;
            int maxChecks = Math.Max(1, maxPathChecks);
            foreach (CombatPositionSearchCandidate candidate in candidates)
            {
                if (lineChecks++ >= 32)
                {
                    incomplete = true;
                    break;
                }
                if (!HasMeleeLineOfSightFrom(candidate.Stand, target)) continue;
                if (result.Count >= maxChecks)
                {
                    incomplete = true;
                    break;
                }
                result.Add(candidate);
            }
            return result;
        }

        List<CombatPositionSearchCandidate> BuildIncrementalBowCandidates(Entity target,
            float meleeSwitchDistance, bool flyingTarget, BlockPos guardCenter,
            Vec3d localCenter, double localRadius, int maxPathChecks, out bool incomplete,
            out Vec3d geometricBestStand, out double geometricBestBaseScore,
            out double geometricBestLearnedPenalty)
        {
            incomplete = false;
            geometricBestStand = null;
            geometricBestBaseScore = double.MaxValue;
            geometricBestLearnedPenalty = 0d;
            var result = new List<CombatPositionSearchCandidate>();
            if (target == null || !target.Alive || entity?.Pos == null) return result;
            PrepNav();
            BlockPos targetBlock = target.Pos.AsBlockPos;
            Vec3d current = entity.Pos.XYZ;
            const double idealRange = 11.0;
            double minRange = flyingTarget ? 1.5 : meleeSwitchDistance + 1.0;
            var candidates = new List<CombatPositionSearchCandidate>();
            var sampledCells = new HashSet<(int x, int y, int z)>();
            double facingAngle = Math.Atan2(current.Z - target.Pos.Z, current.X - target.Pos.X);
            double[] ranges = flyingTarget
                ? new[] { 5.0, 8.0, 11.0 }
                : new[] { idealRange, idealRange + 3.0,
                    Math.Max(minRange + 1.25, idealRange - 2.5) };

            for (int direction = 0; direction < 16; direction++)
            {
                double angle = facingAngle + direction * (Math.PI * 2.0 / 16.0);
                for (int ring = 0; ring < ranges.Length; ring++)
                {
                    int x = targetBlock.X + (int)Math.Round(Math.Cos(angle) * ranges[ring]);
                    int z = targetBlock.Z + (int)Math.Round(Math.Sin(angle) * ranges[ring]);
                    int terrainSurface = sapi.World.BlockAccessor.GetTerrainMapheightAt(
                        new BlockPos(x, targetBlock.Y, z, targetBlock.dimension));
                    int[] heightBases = terrainSurface == targetBlock.Y
                        ? new[] { targetBlock.Y } : new[] { targetBlock.Y, terrainSurface };
                    foreach (int heightBase in heightBases)
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        int y = heightBase + dy;
                        if (!sampledCells.Add((x, y, z))) continue;
                        if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)) continue;
                        if (door != null || ladder) continue;
                        Vec3d stand = new Vec3d(x + 0.5, surface, z + 0.5);
                        if (guardCenter != null && !InsideGuardRadius(stand, guardCenter)) continue;
                        if (localCenter != null && localRadius > 0d
                            && stand.DistanceTo(localCenter) > localRadius) continue;
                        double range = BowShotDistance(stand, target);
                        if (range <= minRange) continue;
                        double moveDistance = current.DistanceTo(stand);
                        if (moveDistance > 28.0) continue;
                        double score = Math.Abs(range - idealRange) * 6.0
                            + moveDistance + Math.Abs(stand.Y - current.Y) * 2.5;
                        candidates.Add(new CombatPositionSearchCandidate
                        {
                            Stand = stand, Score = score, BaseScore = score, BodyGap = range
                        });
                    }
                }
            }

            candidates.Sort((a, b) => a.BaseScore.CompareTo(b.BaseScore));
            if (candidates.Count > 0)
            {
                geometricBestStand = candidates[0].Stand.Clone();
                geometricBestBaseScore = candidates[0].BaseScore;
            }
            if (HasDecisionLearningExperience(DecisionLearningDomain.Combat, DecisionLearningAction.Bow))
            {
                int evaluate = Math.Min(24, candidates.Count);
                for (int i = 0; i < evaluate; i++)
                {
                    CombatPositionSearchCandidate candidate = candidates[i];
                    float[] features = BuildCombatPositionLearningFeatures(target,
                        DecisionLearningAction.Bow, candidate.Stand, BowShotDistance(candidate.Stand, target), false);
                    double learnedRisk = GetLearnedRiskPenalty(features, 2.5d);
                    candidate.LearnedPenalty = learnedRisk;
                    if (geometricBestStand != null
                        && candidate.Stand.DistanceTo(geometricBestStand) <= 0.1d)
                        geometricBestLearnedPenalty = learnedRisk;
                    candidate.Score = candidate.BaseScore + learnedRisk;
                }
                candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
            }

            int sightlineChecks = 0;
            int maxChecks = Math.Max(1, maxPathChecks);
            foreach (CombatPositionSearchCandidate candidate in candidates)
            {
                if (!HasClearShotFrom(candidate.Stand, target))
                {
                    if (++sightlineChecks >= 192)
                    {
                        incomplete = true;
                        break;
                    }
                    continue;
                }
                if (result.Count >= maxChecks)
                {
                    incomplete = true;
                    break;
                }
                result.Add(candidate);
            }
            return result;
        }

        List<CombatPositionSearchCandidate> BuildIncrementalStoneCandidates(Entity target,
            float meleeSwitchDistance, bool flyingTarget, BlockPos guardCenter, Vec3d localCenter,
            double localRadius, int maxPathChecks, out bool incomplete)
        {
            incomplete = false;
            var result = new List<CombatPositionSearchCandidate>();
            if (target == null || !target.Alive || entity?.Pos == null) return result;
            PrepNav();
            BlockPos targetBlock = target.Pos.AsBlockPos;
            Vec3d current = entity.Pos.XYZ;
            const double idealRange = 11.0d;
            double minRange = Math.Max(5.5d, meleeSwitchDistance + 1.0d);
            var candidates = new List<CombatPositionSearchCandidate>();
            var sampledCells = new HashSet<(int x, int y, int z)>();
            double facingAngle = Math.Atan2(current.Z - target.Pos.Z, current.X - target.Pos.X);
            // Las posiciones candidatas se limitan al mismo alcance táctico de 15 bloques
            // que la validación directa, sin modificar las muestras ni el alcance del arco.
            double[] ranges = flyingTarget
                ? new[] { 5.0d, 8.0d, 11.0d }
                : new[] { idealRange, idealRange + 3.0d, Math.Max(minRange + 1.25d, idealRange - 2.5d) };

            for (int direction = 0; direction < 16; direction++)
            {
                double angle = facingAngle + direction * (Math.PI * 2.0d / 16.0d);
                for (int ring = 0; ring < ranges.Length; ring++)
                {
                    int x = targetBlock.X + (int)Math.Round(Math.Cos(angle) * ranges[ring]);
                    int z = targetBlock.Z + (int)Math.Round(Math.Sin(angle) * ranges[ring]);
                    int terrainSurface = sapi.World.BlockAccessor.GetTerrainMapheightAt(
                        new BlockPos(x, targetBlock.Y, z, targetBlock.dimension));
                    int[] heightBases = terrainSurface == targetBlock.Y
                        ? new[] { targetBlock.Y } : new[] { targetBlock.Y, terrainSurface };
                    foreach (int heightBase in heightBases)
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        int y = heightBase + dy;
                        if (!sampledCells.Add((x, y, z))) continue;
                        if (!TryStand(x, y, z, out double surface, out BlockPos door, out bool ladder)) continue;
                        if (door != null || ladder) continue;
                        Vec3d stand = new Vec3d(x + 0.5d, surface, z + 0.5d);
                        if (guardCenter != null && !InsideGuardRadius(stand, guardCenter)) continue;
                        if (localCenter != null && localRadius > 0d
                            && stand.DistanceTo(localCenter) > localRadius) continue;
                        double range = StoneShotDistance(stand, target);
                        if (!IsCombatShotRangeValid(range, true, flyingTarget, meleeSwitchDistance)) continue;
                        double moveDistance = current.DistanceTo(stand);
                        // Mantener el mismo radio de desplazamiento A* que la búsqueda
                        // del arco; esto limita la ruta, no el alcance del proyectil.
                        if (moveDistance > 28.0d) continue;
                        double score = Math.Abs(range - idealRange) * 6.0d
                            + moveDistance + Math.Abs(stand.Y - current.Y) * 2.5d;
                        candidates.Add(new CombatPositionSearchCandidate
                        {
                            Stand = stand, Score = score, BaseScore = score, BodyGap = range
                        });
                    }
                }
            }

            candidates.Sort((a, b) => a.BaseScore.CompareTo(b.BaseScore));
            int sightlineChecks = 0;
            int maxChecks = Math.Max(1, maxPathChecks);
            foreach (CombatPositionSearchCandidate candidate in candidates)
            {
                if (!HasClearShotFrom(candidate.Stand, target))
                {
                    if (++sightlineChecks >= 192)
                    {
                        incomplete = true;
                        break;
                    }
                    continue;
                }
                if (result.Count >= maxChecks)
                {
                    incomplete = true;
                    break;
                }
                result.Add(candidate);
            }
            return result;
        }

        bool IsPendingBowChoiceStillValid(Entity target, CombatPositionSearchState search)
        {
            return target != null && target.Alive && search != null
                && search.PendingBowStand != null
                && search.PendingBowRoute != null && search.PendingBowRoute.Count > 0
                && BowShotDistance(search.PendingBowStand, target) > search.MinimumBowShotRange
                && HasClearShotFrom(search.PendingBowStand, target);
        }

        CombatPositionSearchStatus SearchCombatPositionIncremental(Entity target,
            CombatPositionSearchMode mode, float meleeSwitchDistance, bool flyingTarget,
            int maxPathChecks, int maxPathExpansions, BlockPos guardCenter,
            Vec3d localCenter, double localRadius, IList<Vec3d> rejectedMeleeStands,
            out Vec3d foundStand, out List<PathStep> foundRoute, out bool searchIncomplete)
        {
            foundStand = null;
            foundRoute = null;
            searchIncomplete = false;
            if (target == null || !target.Alive || entity?.Pos == null) return CombatPositionSearchStatus.Failed;

            if (!CombatPositionSearchContextMatches(combatPositionSearch, target, mode,
                meleeSwitchDistance, flyingTarget, guardCenter, localCenter, localRadius))
            {
                var state = new CombatPositionSearchState
                {
                    TargetEntityId = target.EntityId,
                    TargetDimension = target.Pos.Dimension,
                    Mode = mode,
                    FlyingTarget = flyingTarget,
                    TargetPosition = target.Pos.XYZ.Clone(),
                    Origin = entity.Pos.XYZ.Clone(),
                    RadiusConstrained = guardCenter != null,
                    RadiusX = guardCenter?.X ?? 0,
                    RadiusY = guardCenter?.Y ?? 0,
                    RadiusZ = guardCenter?.Z ?? 0,
                    GuardRadius = guardCenter != null ? comp?.GuardianRadius ?? 0f : 0f,
                    LocalCenter = localCenter?.Clone(),
                    LocalRadius = localCenter != null && localRadius > 0d ? localRadius : 0d,
                    CandidateExpansionLimit = Math.Max(1, Math.Min(MaxExpand, maxPathExpansions)),
                    TotalExpansionLimit = MaxIncrementalPathExpansions,
                    StartedAtMs = sapi?.World?.ElapsedMilliseconds ?? 0L,
                    MinimumBowShotRange = mode == CombatPositionSearchMode.Stone
                        ? Math.Max(5.5d, meleeSwitchDistance + 1.0d)
                        : (flyingTarget ? 1.5d : Math.Max(0d, meleeSwitchDistance + 1.0d))
                };
                if (mode == CombatPositionSearchMode.Bow)
                {
                    state.HasBowDecisionLearning = HasDecisionLearningExperience(
                        DecisionLearningDomain.Combat, DecisionLearningAction.Bow);
                    state.Candidates.AddRange(BuildIncrementalBowCandidates(target,
                        meleeSwitchDistance, flyingTarget, guardCenter, localCenter,
                        localRadius, maxPathChecks, out bool incomplete,
                        out state.GeometricBestBowStand, out state.GeometricBestBowBaseScore,
                        out state.GeometricBestBowPenalty));
                    state.SearchIncomplete = incomplete;
                }
                else if (mode == CombatPositionSearchMode.Stone)
                {
                    state.Candidates.AddRange(BuildIncrementalStoneCandidates(target,
                        meleeSwitchDistance, flyingTarget, guardCenter, localCenter, localRadius,
                        maxPathChecks, out bool incomplete));
                    state.SearchIncomplete = incomplete;
                }
                else
                {
                    state.Candidates.AddRange(BuildIncrementalMeleeCandidates(target,
                        2, maxPathChecks, guardCenter, localCenter, localRadius,
                        rejectedMeleeStands, out bool incomplete));
                    state.SearchIncomplete = incomplete;
                }
                combatPositionSearch = state;
                LogCd("combat-incremental-search-start-" + target.EntityId + "-" + mode, 3f,
                    "inicio búsqueda incremental de posiciones " + mode
                    + "; candidatas con línea válida=" + state.Candidates.Count
                    + "; presupuesto compartido por tick=" + IncrementalPathExpansionsPerTickShared
                    + "; máximo total=" + state.TotalExpansionLimit);
            }

            CombatPositionSearchState search = combatPositionSearch;
            if (search == null) return CombatPositionSearchStatus.Failed;
            // Si el mismo objetivo entra en contacto cercano mientras la búsqueda sigue
            // viva, elevar el límite por candidato al presupuesto actual sin reiniciar
            // el A* ya avanzado ni duplicar candidatos consumidos.
            search.CandidateExpansionLimit = Math.Max(search.CandidateExpansionLimit,
                Math.Max(1, Math.Min(MaxExpand, maxPathExpansions)));
            long searchNowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (searchNowMs >= search.StartedAtMs && searchNowMs - search.StartedAtMs > 6000L)
            {
                combatPositionSearch = null;
                searchIncomplete = true;
                LogCd("combat-incremental-search-timeout-" + target.EntityId, 6f,
                    "la búsqueda incremental superó el margen de validación del coordinador; la cancelo y dejo que la caché de acceso/backoff gobierne el siguiente intento");
                return CombatPositionSearchStatus.Failed;
            }
            // Si el NPC se desplazó mientras el planificador trabajaba, no ejecutar una ruta
            // calculada desde una posición antigua. Rehacer el candidato actual desde la
            // posición real, conservando el presupuesto total ya consumido.
            if (search.Origin != null && search.Origin.DistanceTo(entity.Pos.XYZ) > 1.25d)
            {
                search.ActivePath = null;
                search.Origin = entity.Pos.XYZ.Clone();
                if (search.ValidatingGeometricBowAlternative && search.PendingBowCandidateIndex >= 0)
                {
                    search.ValidatingGeometricBowAlternative = false;
                    search.CandidateIndex = search.PendingBowCandidateIndex;
                    search.PendingBowCandidateIndex = -1;
                    search.PendingBowStand = null;
                    search.PendingBowRoute = null;
                }
                LogCd("combat-incremental-search-rebase-" + target.EntityId, 4f,
                    "el compañero se movió durante la búsqueda; invalido las rutas ligadas al origen antiguo y recalculo desde su posición real sin reiniciar el presupuesto acumulado");
            }

            while (search.CandidateIndex < search.Candidates.Count
                && search.TotalExpanded < search.TotalExpansionLimit)
            {
                bool validatingGeometricBow = search.ValidatingGeometricBowAlternative;
                CombatPositionSearchCandidate candidate = validatingGeometricBow
                    ? new CombatPositionSearchCandidate
                    {
                        Stand = search.GeometricBestBowStand,
                        BaseScore = search.GeometricBestBowBaseScore,
                        LearnedPenalty = search.GeometricBestBowPenalty
                    }
                    : search.Candidates[search.CandidateIndex];
                if (candidate?.Stand == null)
                {
                    if (validatingGeometricBow)
                    {
                        search.ValidatingGeometricBowAlternative = false;
                        validatingGeometricBow = false;
                        continue;
                    }
                    search.CandidateIndex++;
                    continue;
                }
                if (search.ActivePath == null)
                {
                    blockedCells.Clear();
                    search.ActivePath = new IncrementalPathSearchState();
                    BlockPos filterCenter = search.RadiusConstrained
                        ? new BlockPos(search.RadiusX, search.RadiusY, search.RadiusZ) : null;
                    System.Func<Vec3d, bool> filter = CreateCombatPositionNodeFilter(
                        filterCenter, search.LocalCenter, search.LocalRadius);
                    bool started = BeginIncrementalPathSearch(search.ActivePath,
                        entity.Pos.XYZ, candidate.Stand,
                        (mode == CombatPositionSearchMode.Bow || mode == CombatPositionSearchMode.Stone) ? 0.9d : 0.8d,
                        1.25d, 0.40d, true, filter,
                        requireDifferentStartNodeAsGoal: true, snapshotBlockedCells: true);
                    if (!started)
                    {
                        LogCd("combat-incremental-no-start-" + target.EntityId + "-" + search.CandidateIndex, 4f,
                            "A* incremental no encontró nodo inicial válido para la candidata " + candidate.Stand);
                        search.SearchIncomplete = true;
                        search.ActivePath = null;
                        if (validatingGeometricBow)
                        {
                            bool pendingChoiceValid = IsPendingBowChoiceStillValid(target, search);
                            foundStand = pendingChoiceValid ? search.PendingBowStand : null;
                            foundRoute = pendingChoiceValid ? search.PendingBowRoute : null;
                            combatPositionSearch = null;
                            LogCd("combat-incremental-neural-alternative-no-start-" + target.EntityId, 6f,
                                pendingChoiceValid
                                    ? "no fue posible iniciar la validación de la alternativa geométrica; conservo la posición elegida por aprendizaje, cuya línea y rango siguen válidos"
                                    : "no fue posible iniciar la alternativa geométrica y la posición elegida por aprendizaje ya no conserva línea/rango; descarto ambas rutas");
                            return pendingChoiceValid ? CombatPositionSearchStatus.Found : CombatPositionSearchStatus.Failed;
                        }
                        search.CandidateIndex++;
                        continue;
                    }
                }

                int beforeExpanded = search.ActivePath.Expanded;
                int candidateLimitForThisPath = Math.Min(search.CandidateExpansionLimit,
                    Math.Max(1, search.TotalExpansionLimit - search.TotalExpanded));
                bool completed = AdvanceIncrementalPathSearch(search.ActivePath,
                    IncrementalPathExpansionsPerTickShared, candidateLimitForThisPath,
                    out List<PathStep> route);
                search.TotalExpanded += Math.Max(0, search.ActivePath.Expanded - beforeExpanded);
                if (!completed)
                {
                    searchIncomplete = true;
                    LogCd("combat-incremental-search-progress-" + target.EntityId, 2.5f,
                        "búsqueda de posición " + mode + " sigue en curso; candidata="
                        + (search.CandidateIndex + 1) + "/" + search.Candidates.Count
                        + "; expansiones totales=" + search.TotalExpanded + "/" + search.TotalExpansionLimit
                        + "; presupuesto compartido=" + IncrementalPathExpansionsPerTickShared + "/tick");
                    return CombatPositionSearchStatus.Pending;
                }

                bool lineStillValid = mode == CombatPositionSearchMode.Bow
                    ? BowShotDistance(candidate.Stand, target) > (flyingTarget ? 1.5d : meleeSwitchDistance + 1.0d)
                        && HasClearShotFrom(candidate.Stand, target)
                    : mode == CombatPositionSearchMode.Stone
                        ? IsCombatShotRangeValid(StoneShotDistance(candidate.Stand, target), true,
                            flyingTarget, meleeSwitchDistance)
                            && HasClearShotFrom(candidate.Stand, target)
                            && CanStoneTrajectoryReachFrom(candidate.Stand, target)
                    : HasMeleeLineOfSightFrom(candidate.Stand, target)
                        && CombatMeleeBodyDistanceFrom(candidate.Stand, target,
                            candidate.Stand.DistanceTo(target.Pos.XYZ)) <= 2.4d;
                if (route != null && route.Count > 0 && lineStillValid)
                {
                    if (validatingGeometricBow)
                    {
                        GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Combat);
                        LogCd("neural-bow-position-" + target.EntityId, 8f,
                            "Decision Learning cambió la posición de tiro: la opción geométrica también tenía ruta A* válida, pero fue penalizada por el riesgo aprendido");
                        Vec3d selectedStand = search.PendingBowStand;
                        List<PathStep> selectedRoute = search.PendingBowRoute;
                        int validatedTotalExpanded = search.TotalExpanded;
                        combatPositionSearch = null;
                        foundStand = selectedStand;
                        foundRoute = selectedRoute;
                        LogCd("combat-incremental-route-found-" + target.EntityId, 4f,
                            "ruta de tiro aprendida confirmada; alternativa geométrica validada incrementalmente; expansiones compartidas=" + validatedTotalExpanded);
                        return CombatPositionSearchStatus.Found;
                    }
                    if (mode == CombatPositionSearchMode.Bow && search.HasBowDecisionLearning
                        && search.GeometricBestBowStand != null
                        && candidate.Stand.DistanceTo(search.GeometricBestBowStand) > 0.75d
                        && search.GeometricBestBowBaseScore + search.GeometricBestBowPenalty
                            > candidate.BaseScore + candidate.LearnedPenalty + 0.01d
                        && HasClearShotFrom(search.GeometricBestBowStand, target))
                    {
                        search.PendingBowStand = candidate.Stand.Clone();
                        search.PendingBowRoute = route;
                        search.PendingBowCandidateIndex = search.CandidateIndex;
                        search.ValidatingGeometricBowAlternative = true;
                        search.ActivePath = null;
                        LogCd("neural-bow-position-check-" + target.EntityId, 8f,
                            "la red eligió una posición de tiro distinta de la geométrica; valido esta última incrementalmente antes de registrar el cambio de decisión");
                        return CombatPositionSearchStatus.Pending;
                    }
                    if (search.Origin.DistanceTo(entity.Pos.XYZ) > 1.25d)
                    {
                        search.ActivePath = null;
                        search.Origin = entity.Pos.XYZ.Clone();
                        searchIncomplete = true;
                        return CombatPositionSearchStatus.Pending;
                    }
                    foundStand = candidate.Stand;
                    foundRoute = route;
                    int totalExpanded = search.TotalExpanded;
                    combatPositionSearch = null;
                    LogCd("combat-incremental-route-found-" + target.EntityId, 4f,
                        "ruta incremental " + mode + " confirmada hasta " + foundStand
                        + "; expansiones acumuladas=" + totalExpanded);
                    if (mode == CombatPositionSearchMode.Bow || mode == CombatPositionSearchMode.Stone)
                    {
                        LogCd("combat-bow-route-incremental-" + target.EntityId, 4f,
                            "posición de tiro accesible validada por A* incremental; rango 3D="
                            + BowShotDistance(foundStand, target).ToString("0.0")
                            + (mode == CombatPositionSearchMode.Stone ? "; modo=lanzamiento de piedra" : "; modo=arco"));
                    }
                    else
                    {
                        LogCd("combat-route-found-incremental-" + target.EntityId, 4f,
                            "aproximación melee confirmada por A* incremental; distancia al volumen="
                            + candidate.BodyGap.ToString("0.0"));
                    }
                    return CombatPositionSearchStatus.Found;
                }

                if (validatingGeometricBow)
                {
                    bool pendingChoiceValid = IsPendingBowChoiceStillValid(target, search);
                    Vec3d selectedStand = pendingChoiceValid ? search.PendingBowStand : null;
                    List<PathStep> selectedRoute = pendingChoiceValid ? search.PendingBowRoute : null;
                    combatPositionSearch = null;
                    foundStand = selectedStand;
                    foundRoute = selectedRoute;
                    LogCd("combat-incremental-neural-alternative-unreachable-" + target.EntityId, 6f,
                        pendingChoiceValid
                            ? "la posición geométrica preferida no tenía ruta A*; conservo la posición neuronal porque su línea y rango siguen válidos"
                            : "la posición geométrica no tenía ruta y la alternativa neuronal perdió línea/rango; descarto la ruta guardada");
                    return pendingChoiceValid ? CombatPositionSearchStatus.Found : CombatPositionSearchStatus.Failed;
                }

                if (route == null && search.ActivePath.Open.Count > 0
                    && search.ActivePath.Expanded >= candidateLimitForThisPath)
                    search.SearchIncomplete = true;
                LogCd("combat-incremental-candidate-failed-" + target.EntityId + "-" + search.CandidateIndex, 4f,
                    "candidata " + mode + " sin ruta A* incremental; expansiones de esta búsqueda="
                    + search.ActivePath.Expanded + "; resultado="
                    + (route == null ? "sin ruta" : "línea física cambió durante la búsqueda"));
                search.ActivePath = null;
                search.CandidateIndex++;
            }

            if (search.ValidatingGeometricBowAlternative && search.PendingBowStand != null
                && search.PendingBowRoute != null && search.PendingBowRoute.Count > 0)
            {
                bool pendingChoiceValid = IsPendingBowChoiceStillValid(target, search);
                foundStand = pendingChoiceValid ? search.PendingBowStand : null;
                foundRoute = pendingChoiceValid ? search.PendingBowRoute : null;
                int totalExpanded = search.TotalExpanded;
                combatPositionSearch = null;
                searchIncomplete = true;
                LogCd("combat-incremental-neural-alternative-budget-" + target.EntityId, 6f,
                    (pendingChoiceValid
                        ? "presupuesto A* agotado al verificar la alternativa geométrica; conservo la ruta neuronal aún válida sin registrar aprendizaje adicional; expansiones="
                        : "presupuesto A* agotado y la ruta neuronal guardada perdió línea/rango; descarto la ruta; expansiones=") + totalExpanded);
                return pendingChoiceValid ? CombatPositionSearchStatus.Found : CombatPositionSearchStatus.Failed;
            }

            searchIncomplete = search.SearchIncomplete || search.TotalExpanded >= search.TotalExpansionLimit;
            int attempted = search.CandidateIndex;
            int expandedTotal = search.TotalExpanded;
            CombatPositionSearchMode finishedMode = search.Mode;
            combatPositionSearch = null;
            LogCd("combat-incremental-search-failed-" + target.EntityId + "-" + finishedMode, 6f,
                "búsqueda incremental de posiciones agotada; candidatas probadas=" + attempted
                + "; expansiones totales=" + expandedTotal
                + (searchIncomplete ? "; quedaron candidatas/presupuesto por revisar" : "; frontera y candidatas agotadas"));
            return CombatPositionSearchStatus.Failed;
        }

        bool TryFindValidatedCombatMeleeApproach(Entity target, BlockPos guardCenter,
            out Vec3d stand, out List<PathStep> route, out bool searchIncomplete,
            out long retryMs, out bool searchPending, Vec3d localCenter = null, double localRadius = 0d)
        {
            stand = null;
            route = null;
            searchIncomplete = false;
            searchPending = false;
            retryMs = 6000L;
            if (target == null || !target.Alive || entity?.Pos == null) return false;

            int previousFailures = combatPathCache.TryGetValue(target.EntityId,
                out CombatPathCacheEntry previous) && !previous.Safe
                && CombatPathContextMatches(previous, guardCenter, localCenter, localRadius)
                ? Math.Max(0, previous.FailureCount) : 0;
            double targetDistance = entity.Pos.XYZ.DistanceTo(target.Pos.XYZ);
            bool closeCombatValidation = targetDistance <= 6d;
            bool priorityCombatValidation = target.EntityId == combatDiagnosticTargetEntityId;
            int initialBudget = closeCombatValidation ? 3600
                : priorityCombatValidation ? 3000 : 2200;
            int expansionBudget = Math.Min(MaxExpand, initialBudget + previousFailures * 1200);
            int pathChecks = Math.Min(4, 2 + previousFailures / 2);
            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            List<Vec3d> rejectedMeleeStands = combatPathCache.TryGetValue(target.EntityId,
                out CombatPathCacheEntry previousStandState)
                && HasReusableRejectedCombatMeleeStands(previousStandState, target,
                    guardCenter, localCenter, localRadius, nowMs)
                    ? new List<Vec3d>(previousStandState.RejectedMeleeStands) : null;

            CombatPositionSearchStatus status = SearchCombatPositionIncremental(target,
                CombatPositionSearchMode.Melee, 0f, false, pathChecks, expansionBudget,
                guardCenter, localCenter, localRadius, rejectedMeleeStands,
                out stand, out route, out searchIncomplete);
            if (status == CombatPositionSearchStatus.Pending)
            {
                searchPending = true;
                searchIncomplete = true;
                retryMs = 250L;
                return false;
            }
            if (status == CombatPositionSearchStatus.Found)
            {
                if (CombatMeleeBodyDistanceFrom(stand, target, stand.DistanceTo(target.Pos.XYZ)) <= 2.4d)
                    return true;
                stand = null;
                route = null;
            }

            int failureCount = Math.Max(1, previousFailures + 1);
            retryMs = GetCombatTargetRetryDelayMs(target, failureCount,
                searchIncomplete, closeCombatValidation);
            CacheTemporarilyUnengageableCombatTarget(target, retryMs, guardCenter,
                searchComplete: !searchIncomplete, localCenter: localCenter, localRadius: localRadius,
                searchAttempted: true);
            return false;
        }
    }
}
