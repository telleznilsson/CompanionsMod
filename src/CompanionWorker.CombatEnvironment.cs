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

            int roofSamples = 0, roofBlocked = 0;
            int wallSamples = 0, wallBlocked = 0;
            int natural = 0, constructed = 0, solid = 0;
            int maneuverSamples = 0, maneuverBlocked = 0;

            // Techo: nueve columnas alrededor del acompañante, a dos y cuatro bloques.
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                Block low = accessor.GetBlock(new BlockPos(x0 + dx, y0 + 2, z0 + dz));
                Block high = accessor.GetBlock(new BlockPos(x0 + dx, y0 + 4, z0 + dz));
                roofSamples++;
                if (IsCombatSolidBlock(low) || IsCombatSolidBlock(high)) roofBlocked++;
            }

            // Espacio inmediato: volumen horizontal 5x5 a la altura del cuerpo.
            for (int dx = -2; dx <= 2; dx++)
            for (int dz = -2; dz <= 2; dz++)
            {
                if (dx == 0 && dz == 0) continue;
                Block block = accessor.GetBlock(new BlockPos(x0 + dx, y0 + 1, z0 + dz));
                maneuverSamples++;
                if (IsCombatSolidBlock(block)) maneuverBlocked++;
                if (IsCombatSolidBlock(block))
                {
                    solid++;
                    if (IsLikelyNaturalCombatBlock(block)) natural++;
                    else if (IsLikelyConstructedCombatBlock(block)) constructed++;
                }
            }

            // Enclosure: paredes cardinales a uno y dos bloques.
            int[,] directions = { { 1, 0 }, { -1, 0 }, { 0, 1 }, { 0, -1 } };
            for (int i = 0; i < 4; i++)
            for (int distance = 1; distance <= 2; distance++)
            {
                Block block = accessor.GetBlock(new BlockPos(
                    x0 + directions[i, 0] * distance, y0 + 1, z0 + directions[i, 1] * distance));
                wallSamples++;
                if (IsCombatSolidBlock(block)) wallBlocked++;
                if (IsCombatSolidBlock(block))
                {
                    solid++;
                    if (IsLikelyNaturalCombatBlock(block)) natural++;
                    else if (IsLikelyConstructedCombatBlock(block)) constructed++;
                }
            }

            float roofRatio = roofSamples > 0 ? (float)roofBlocked / roofSamples : 0f;
            float wallRatio = wallSamples > 0 ? (float)wallBlocked / wallSamples : 0f;
            float blockedRatio = maneuverSamples > 0 ? (float)maneuverBlocked / maneuverSamples : 0f;
            float naturalRatio = solid > 0 ? (float)natural / solid : 0f;
            float constructedRatio = solid > 0 ? (float)constructed / solid : 0f;

            CombatEnvironmentKind kind = CombatEnvironmentKind.Exterior;
            if (roofRatio >= 0.45f || (roofRatio >= 0.22f && wallRatio >= 0.50f))
            {
                // No clasificamos toda cubierta como cueva: la composición local
                // distingue roca/suelo natural de materiales típicos de construcción.
                kind = naturalRatio >= 0.48f && naturalRatio >= constructedRatio * 1.25f
                    ? CombatEnvironmentKind.Cave : CombatEnvironmentKind.BuiltInterior;
            }
            else if (wallRatio >= 0.75f && constructedRatio > naturalRatio)
            {
                kind = CombatEnvironmentKind.BuiltInterior;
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
                + "; paredes=" + wallRatio.ToString("0.00"));
            return combatEnvironmentCache;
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
                || action == DecisionLearningAction.CombatBowAim) && !lineOfSight)
                actionQuality *= 0.25f;
            actionQuality *= 0.70f + environment.ManeuverSpace * 0.30f;
            features[44] = NormalizeLearning(actionQuality);
        }
    }
}
