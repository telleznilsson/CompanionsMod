using System;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        enum CombatEnvironmentKind : byte
        {
            Exterior = 0,
            BuiltInterior = 1,
            Cave = 2
        }

        struct CombatEnvironmentContext
        {
            public CombatEnvironmentKind Kind;
            public float ManeuverSpace;
            public float OverheadCover;
            public bool Valid;
        }

        CombatEnvironmentContext combatEnvironmentCache;
        long combatEnvironmentRefreshAtMs;
        Vec3d combatEnvironmentCacheOrigin;
        int combatEnvironmentDimension = int.MinValue;
        const long CombatEnvironmentRefreshMs = 1200L;

        static bool IsCombatSolidBlock(Block block)
        {
            return block != null && block.Id != 0 && !block.IsLiquid()
                && block.BlockMaterial.ToString() != "Air";
        }

        static bool IsLikelyNaturalCombatBlock(Block block)
        {
            if (!IsCombatSolidBlock(block)) return false;
            string path = block.Code?.Path?.ToLowerInvariant() ?? "";
            string material = block.BlockMaterial.ToString().ToLowerInvariant();
            if (material == "stone" || material == "soil" || material == "sand"
                || material == "gravel" || material == "ore" || material == "rock") return true;
            return path.Contains("rock") || path.Contains("stone") || path.Contains("soil")
                || path.Contains("gravel") || path.Contains("ore-") || path.Contains("limestone")
                || path.Contains("granite") || path.Contains("basalt") || path.Contains("slate")
                || path.Contains("clay") || path.Contains("peat");
        }

        static bool IsLikelyConstructedCombatBlock(Block block)
        {
            if (!IsCombatSolidBlock(block)) return false;
            string path = block.Code?.Path?.ToLowerInvariant() ?? "";
            string material = block.BlockMaterial.ToString().ToLowerInvariant();
            if (material == "wood" || material == "metal" || material == "glass"
                || material == "ceramic") return true;
            return path.Contains("plank") || path.Contains("brick") || path.Contains("cobble")
                || path.Contains("door") || path.Contains("window") || path.Contains("glass")
                || path.Contains("beam") || path.Contains("roof") || path.Contains("tile")
                || path.Contains("plaster") || path.Contains("thatch") || path.Contains("fence");
        }

        CombatEnvironmentContext GetCombatEnvironmentContext(Vec3d position, bool forceRefresh = false)
        {
            CombatEnvironmentContext unknown = new CombatEnvironmentContext
            {
                Kind = CombatEnvironmentKind.Exterior,
                ManeuverSpace = 0.5f,
                OverheadCover = 0f,
                Valid = false
            };
            if (position == null || sapi?.World?.BlockAccessor == null) return unknown;

            int dimension = entity?.Pos?.Dimension ?? 0;
            long now = sapi.World.ElapsedMilliseconds;
            if (!forceRefresh && combatEnvironmentCache.Valid
                && dimension == combatEnvironmentDimension
                && combatEnvironmentCacheOrigin != null
                && combatEnvironmentCacheOrigin.DistanceTo(position) <= 2d
                && now < combatEnvironmentRefreshAtMs)
                return combatEnvironmentCache;

            IBlockAccessor accessor = sapi.World.BlockAccessor;
            int x0 = (int)Math.Floor(position.X);
            int y0 = (int)Math.Floor(position.Y);
            int z0 = (int)Math.Floor(position.Z);
            BlockPos center = new BlockPos(x0, y0, z0);
            if (accessor.GetMapChunkAtBlockPos(center) == null) return unknown;

            // No basta con mirar y+2/y+4: una habitación excavada en una montaña
            // puede tener el techo natural bastante más alto. Cada columna registra
            // el primer sólido encontrado hasta 48 bloques sobre el cuerpo.
            int roofSamples = 0, roofBlocked = 0, naturalRoofBlocked = 0, constructedRoofBlocked = 0;
            int nearestRoofDistance = int.MaxValue;
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                BlockPos columnBase = new BlockPos(x0 + dx, y0 + 2, z0 + dz);
                if (accessor.GetMapChunkAtBlockPos(columnBase) == null) continue;
                roofSamples++;
                for (int dy = 2; dy <= 48; dy++)
                {
                    BlockPos samplePos = new BlockPos(x0 + dx, y0 + dy, z0 + dz);
                    Block block = accessor.GetBlock(samplePos);
                    if (!IsCombatSolidBlock(block)) continue;
                    roofBlocked++;
                    nearestRoofDistance = Math.Min(nearestRoofDistance, dy);
                    if (IsLikelyNaturalCombatBlock(block)) naturalRoofBlocked++;
                    else if (IsLikelyConstructedCombatBlock(block)) constructedRoofBlocked++;
                    break;
                }
            }

            // El volumen de maniobra inmediato sigue siendo 5x5 y conserva su
            // significado anterior; no se infiere que haya paredes solo por falta
            // de espacio para moverse.
            int maneuverSamples = 0, maneuverBlocked = 0;
            int natural = 0, constructed = 0, solid = 0;
            for (int dx = -2; dx <= 2; dx++)
            for (int dz = -2; dz <= 2; dz++)
            {
                if (dx == 0 && dz == 0) continue;
                BlockPos samplePos = new BlockPos(x0 + dx, y0 + 1, z0 + dz);
                if (accessor.GetMapChunkAtBlockPos(samplePos) == null) continue;
                Block block = accessor.GetBlock(samplePos);
                maneuverSamples++;
                if (IsCombatSolidBlock(block)) maneuverBlocked++;
                if (IsCombatSolidBlock(block))
                {
                    solid++;
                    if (IsLikelyNaturalCombatBlock(block)) natural++;
                    else if (IsLikelyConstructedCombatBlock(block)) constructed++;
                }
            }

            // Para cuevas amplias, las paredes pueden quedar fuera del anillo inmediato.
            // Se muestrean ocho direcciones a varias distancias y a dos alturas, usando
            // roca/suelo natural como evidencia de cavidad, no solo bloques colocados.
            int wallSamples = 0, wallBlocked = 0, naturalWallBlocked = 0, constructedWallBlocked = 0;
            int naturalWallDirections = 0, constructedWallDirections = 0;
            int[,] directions =
            {
                { 1, 0 }, { -1, 0 }, { 0, 1 }, { 0, -1 },
                { 1, 1 }, { 1, -1 }, { -1, 1 }, { -1, -1 }
            };
            int[] wallDistances = { 1, 2, 4, 6, 8, 12 };
            int[] wallHeights = { 1, 3 };
            var sampledWallCells = new System.Collections.Generic.HashSet<(int x, int y, int z)>();
            for (int d = 0; d < 8; d++)
            {
                bool directionHasNaturalWall = false;
                bool directionHasConstructedWall = false;
                foreach (int distance in wallDistances)
                foreach (int height in wallHeights)
                {
                    // Normalizar diagonales para conservar aproximadamente la misma
                    // distancia radial que en las cuatro direcciones cardinales.
                    double diagonalScale = directions[d, 0] != 0 && directions[d, 1] != 0
                        ? 0.70710678118d : 1d;
                    int sx = x0 + (int)Math.Round(directions[d, 0] * distance * diagonalScale);
                    int sz = z0 + (int)Math.Round(directions[d, 1] * distance * diagonalScale);
                    BlockPos samplePos = new BlockPos(sx, y0 + height, sz);
                    if (!sampledWallCells.Add((sx, y0 + height, sz))) continue;
                    if (accessor.GetMapChunkAtBlockPos(samplePos) == null) continue;
                    Block block = accessor.GetBlock(samplePos);
                    wallSamples++;
                    if (!IsCombatSolidBlock(block)) continue;
                    wallBlocked++;
                    solid++;
                    if (IsLikelyNaturalCombatBlock(block))
                    {
                        natural++;
                        naturalWallBlocked++;
                        directionHasNaturalWall = true;
                    }
                    else if (IsLikelyConstructedCombatBlock(block))
                    {
                        constructed++;
                        constructedWallBlocked++;
                        directionHasConstructedWall = true;
                    }
                    }
                if (directionHasNaturalWall) naturalWallDirections++;
                if (directionHasConstructedWall) constructedWallDirections++;
            }

            float roofRatio = roofSamples > 0 ? (float)roofBlocked / roofSamples : 0f;
            float naturalRoofRatio = roofSamples > 0 ? (float)naturalRoofBlocked / roofSamples : 0f;
            float constructedRoofRatio = roofSamples > 0 ? (float)constructedRoofBlocked / roofSamples : 0f;
            float wallRatio = wallSamples > 0 ? (float)wallBlocked / wallSamples : 0f;
            float naturalWallRatio = wallSamples > 0 ? (float)naturalWallBlocked / wallSamples : 0f;
            // Una pared natural puede estar presente en una dirección completa, pero
            // ocupar solo una de las doce distancias/alturas muestreadas. Mantener
            // también la cobertura por sector evita diluir una cueva entre muestras
            // vacías de una entrada amplia o de un recinto excavado irregular.
            float naturalWallSectorRatio = naturalWallDirections / 8f;
            float constructedWallSectorRatio = constructedWallDirections / 8f;
            float blockedRatio = maneuverSamples > 0 ? (float)maneuverBlocked / maneuverSamples : 0f;
            float naturalRatio = solid > 0 ? (float)natural / solid : 0f;
            float constructedRatio = solid > 0 ? (float)constructed / solid : 0f;

            // Una cavidad excavada puede tener solo una fracción de las muestras
            // cubiertas si está cerca de una ladera o tiene una entrada amplia. La
            // evidencia debe ser terreno natural y combinación de techo/pared, no
            // exigir una habitación construida ni un techo bajo en todas las columnas.
            bool naturalCavity = naturalRoofRatio >= 0.20f
                && ((roofRatio >= 0.22f && naturalWallSectorRatio >= 0.25f)
                    || (naturalRoofRatio >= 0.65f)
                    || (naturalRoofRatio >= 0.38f && naturalWallSectorRatio >= 0.25f));
            CombatEnvironmentKind kind;
            if (naturalCavity)
            {
                kind = CombatEnvironmentKind.Cave;
            }
            else if (roofRatio >= 0.45f || (roofRatio >= 0.22f && wallRatio >= 0.50f))
            {
                kind = constructedRoofRatio + (constructedWallBlocked / (float)Math.Max(1, wallSamples))
                    > naturalRoofRatio + naturalWallRatio * 0.5f
                    ? CombatEnvironmentKind.BuiltInterior
                    : (naturalRatio >= 0.48f && naturalRatio >= constructedRatio * 1.25f
                        ? CombatEnvironmentKind.Cave : CombatEnvironmentKind.BuiltInterior);
            }
            else if (wallRatio >= 0.62f && constructedRatio > naturalRatio)
            {
                kind = CombatEnvironmentKind.BuiltInterior;
            }
            else
            {
                kind = CombatEnvironmentKind.Exterior;
            }

            combatEnvironmentCache = new CombatEnvironmentContext
            {
                Kind = kind,
                ManeuverSpace = 1f - blockedRatio,
                OverheadCover = roofRatio,
                Valid = true
            };
            combatEnvironmentDimension = dimension;
            combatEnvironmentCacheOrigin = position.Clone();
            combatEnvironmentRefreshAtMs = now + CombatEnvironmentRefreshMs;
            LogCd("combat-environment-context", 8f,
                "contexto ambiental de combate=" + kind
                + "; espacio=" + combatEnvironmentCache.ManeuverSpace.ToString("0.00")
                + "; techo=" + roofRatio.ToString("0.00")
                + "; techo natural=" + naturalRoofRatio.ToString("0.00")
                + "; paredes=" + wallRatio.ToString("0.00")
                + "; paredes naturales=" + naturalWallRatio.ToString("0.00")
                + "; sectores naturales=" + naturalWallSectorRatio.ToString("0.00")
                + "; sectores construidos=" + constructedWallSectorRatio.ToString("0.00")
                + "; distancia techo=" + (nearestRoofDistance == int.MaxValue ? "sin detectar" : nearestRoofDistance.ToString()));
            return combatEnvironmentCache;
        }


        double GetCombatRetreatExitPenalty(Vec3d origin, Vec3d candidate,
            CombatEnvironmentContext environment)
        {
            if (!environment.Valid
                || (environment.Kind != CombatEnvironmentKind.Cave
                    && environment.Kind != CombatEnvironmentKind.BuiltInterior)
                || origin == null || candidate == null || sapi?.World?.BlockAccessor == null)
                return 0d;

            double dx = candidate.X - origin.X;
            double dz = candidate.Z - origin.Z;
            double length = Math.Sqrt(dx * dx + dz * dz);
            if (length < 0.5d) return 0d;
            dx /= length;
            dz /= length;
            double sideX = -dz;
            double sideZ = dx;
            IBlockAccessor accessor = sapi.World.BlockAccessor;
            double penalty = 0d;
            int knownSamples = 0;
            int blockedCenter = 0;

            // Mirar el corredor que continúa más allá de cada destino de retirada.
            // Se mide el paso central y ambos hombros a 2/4/6 bloques; la roca natural
            // cuenta igual que cualquier otro sólido, porque precisamente puede formar
            // las paredes de una cueva excavada. Los chunks no cargados son desconocidos,
            // no paredes ni salidas supuestas.
            double[] forwardDistances = { 2d, 4d, 6d };
            double[] lateralOffsets = { -0.85d, 0d, 0.85d };
            foreach (double forward in forwardDistances)
            foreach (double lateral in lateralOffsets)
            {
                int sx = (int)Math.Floor(candidate.X + dx * forward + sideX * lateral);
                int sz = (int)Math.Floor(candidate.Z + dz * forward + sideZ * lateral);
                for (int height = 1; height <= 2; height++)
                {
                    BlockPos samplePos = new BlockPos(sx, (int)Math.Floor(candidate.Y) + height, sz);
                    if (accessor.GetMapChunkAtBlockPos(samplePos) == null) continue;
                    knownSamples++;
                    Block block = accessor.GetBlock(samplePos);
                    if (!IsCombatSolidBlock(block)) continue;
                    if (Math.Abs(lateral) < 0.01d)
                    {
                        penalty += height == 1 ? 1.35d : 0.95d;
                        if (height == 1) blockedCenter++;
                    }
                    else
                    {
                        penalty += height == 1 ? 0.38d : 0.22d;
                    }
                }
            }

            if (knownSamples < 6) return 0d;
            // Un túnel estrecho puede ser la única salida real: se penaliza más el
            // bloqueo del eje que las paredes laterales y se limita el peso total para
            // que nunca supere la prioridad de alejarse del atacante.
            penalty += blockedCenter * 0.45d;
            return Math.Min(8d, penalty);
        }

        void ApplyCombatEnvironmentLearningFeatures(float[] features, Vec3d position,
            DecisionLearningAction action, bool lineOfSight)
        {
            if (features == null || features.Length < DecisionLearningFeatureCount) return;
            CombatEnvironmentContext environment = GetCombatEnvironmentContext(position);
            // El quinto dominio añadió una entrada al comienzo del vector: el contexto
            // ambiental conserva sus canales, desplazados una posición. Las muestras
            // antiguas se migran al nuevo índice y mantienen sus pesos y etiquetas.
            float environmentRisk = environment.Kind == CombatEnvironmentKind.Exterior ? 0.05f
                : environment.Kind == CombatEnvironmentKind.BuiltInterior ? 0.28f : 0.38f;
            environmentRisk += (1f - environment.ManeuverSpace) * 0.32f
                + environment.OverheadCover * 0.12f;
            features[23] = Math.Max(features[23], NormalizeLearning(environmentRisk));
            float confinementRisk = (1f - environment.ManeuverSpace) * 0.65f
                + environment.OverheadCover * 0.20f;
            features[38] = Math.Max(features[38], NormalizeLearning(confinementRisk));
            float actionQuality = features[44];
            if ((action == DecisionLearningAction.Bow
                || action == DecisionLearningAction.CombatBowAim
                || action == DecisionLearningAction.CombatStoneAim) && !lineOfSight)
                actionQuality *= 0.25f;
            actionQuality *= 0.70f + environment.ManeuverSpace * 0.30f;
            features[44] = NormalizeLearning(actionQuality);
        }
    }
}
