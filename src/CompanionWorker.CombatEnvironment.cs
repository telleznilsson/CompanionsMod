using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        enum CombatEnvironmentKind : byte
        {
            Exterior = 0,
            BuiltInterior = 1,
            Cave = 2,
            CoveredUnknown = 3
        }

        struct CombatEnvironmentContext
        {
            public CombatEnvironmentKind Kind;
            public float ManeuverSpace;
            public float OverheadCover;
            public float WallEnclosure;
            public float NaturalMaterialRatio;
            public float ConstructedMaterialRatio;
            public bool Valid;
        }

        // Una caché espacial para el tirador/las candidatas y otra para el objetivo.
        // Son consultas del mismo clasificador, no dos motores ni dos heurísticas.
        CombatEnvironmentContext combatEnvironmentCache;
        long combatEnvironmentRefreshAtMs;
        Vec3d combatEnvironmentCacheOrigin;
        int combatEnvironmentDimension = int.MinValue;
        CombatEnvironmentContext combatTargetEnvironmentCache;
        long combatTargetEnvironmentRefreshAtMs;
        Vec3d combatTargetEnvironmentCacheOrigin;
        int combatTargetEnvironmentDimension = int.MinValue;
        const long CombatEnvironmentRefreshMs = 700L;

        static bool IsCombatSolidBlock(Block block)
        {
            return block != null && block.Id != 0 && !block.IsLiquid()
                && block.BlockMaterial.ToString() != "Air";
        }

        static bool IsLikelyNaturalCombatBlock(Block block)
        {
            if (!IsCombatSolidBlock(block) || IsLikelyConstructedCombatBlock(block)) return false;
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

        static void CountCombatMaterial(Block block, (int x, int y, int z) cell,
            HashSet<(int x, int y, int z)> sampledCells, ref int natural, ref int constructed)
        {
            if (!IsCombatSolidBlock(block) || !sampledCells.Add(cell)) return;
            if (IsLikelyNaturalCombatBlock(block)) natural++;
            else if (IsLikelyConstructedCombatBlock(block)) constructed++;
        }

        CombatEnvironmentContext GetCombatEnvironmentContext(Vec3d position, bool forceRefresh = false,
            bool targetContext = false)
        {
            CombatEnvironmentContext unknown = new CombatEnvironmentContext
            {
                Kind = CombatEnvironmentKind.CoveredUnknown,
                ManeuverSpace = 0.5f,
                OverheadCover = 0f,
                WallEnclosure = 0f,
                NaturalMaterialRatio = 0f,
                ConstructedMaterialRatio = 0f,
                Valid = false
            };
            if (position == null || sapi?.World?.BlockAccessor == null) return unknown;

            int dimension = entity?.Pos?.Dimension ?? 0;
            long now = sapi.World.ElapsedMilliseconds;
            bool cacheValid = targetContext
                ? combatTargetEnvironmentCache.Valid : combatEnvironmentCache.Valid;
            int cacheDimension = targetContext
                ? combatTargetEnvironmentDimension : combatEnvironmentDimension;
            Vec3d cacheOrigin = targetContext
                ? combatTargetEnvironmentCacheOrigin : combatEnvironmentCacheOrigin;
            long cacheRefreshAt = targetContext
                ? combatTargetEnvironmentRefreshAtMs : combatEnvironmentRefreshAtMs;
            CombatEnvironmentContext cached = targetContext
                ? combatTargetEnvironmentCache : combatEnvironmentCache;

            // No reutilizar una muestra de otro lado de una puerta/pared solo porque
            // esté a menos de dos bloques. El margen corto reduce clasificaciones viejas.
            if (!forceRefresh && cacheValid && dimension == cacheDimension
                && cacheOrigin != null && cacheOrigin.DistanceTo(position) <= 0.75d
                && now < cacheRefreshAt)
                return cached;

            IBlockAccessor accessor = sapi.World.BlockAccessor;
            int x0 = (int)Math.Floor(position.X);
            int y0 = (int)Math.Floor(position.Y);
            int z0 = (int)Math.Floor(position.Z);
            BlockPos center = new BlockPos(x0, y0, z0);
            if (accessor.GetMapChunkAtBlockPos(center) == null) return unknown;

            int roofSamples = 0, roofBlocked = 0;
            int wallSamples = 0, wallBlocked = 0;
            int maneuverSamples = 0, maneuverBlocked = 0;
            int natural = 0, constructed = 0;
            var sampledMaterialCells = new HashSet<(int x, int y, int z)>();

            // El techo se evalúa en dos alturas y sus materiales también cuentan para
            // distinguir una cueva de una habitación cuyo techo queda sobre paredes abiertas.
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                int lowY = y0 + 2;
                int highY = y0 + 4;
                Block low = accessor.GetBlock(new BlockPos(x0 + dx, lowY, z0 + dz));
                Block high = accessor.GetBlock(new BlockPos(x0 + dx, highY, z0 + dz));
                roofSamples++;
                if (IsCombatSolidBlock(low) || IsCombatSolidBlock(high)) roofBlocked++;
                CountCombatMaterial(low, (x0 + dx, lowY, z0 + dz),
                    sampledMaterialCells, ref natural, ref constructed);
                CountCombatMaterial(high, (x0 + dx, highY, z0 + dz),
                    sampledMaterialCells, ref natural, ref constructed);
            }

            // Espacio horizontal 5x5 a la altura del cuerpo. Se excluye la celda ocupada.
            for (int dx = -2; dx <= 2; dx++)
            for (int dz = -2; dz <= 2; dz++)
            {
                if (dx == 0 && dz == 0) continue;
                int sampleX = x0 + dx;
                int sampleY = y0 + 1;
                int sampleZ = z0 + dz;
                Block block = accessor.GetBlock(new BlockPos(sampleX, sampleY, sampleZ));
                maneuverSamples++;
                if (IsCombatSolidBlock(block)) maneuverBlocked++;
                CountCombatMaterial(block, (sampleX, sampleY, sampleZ),
                    sampledMaterialCells, ref natural, ref constructed);
            }

            // Enclosure cardinal a uno y dos bloques; las celdas compartidas con 5x5
            // no duplican el peso de sus materiales en el clasificador.
            int[,] directions = { { 1, 0 }, { -1, 0 }, { 0, 1 }, { 0, -1 } };
            for (int i = 0; i < 4; i++)
            for (int distance = 1; distance <= 2; distance++)
            {
                int sampleX = x0 + directions[i, 0] * distance;
                int sampleY = y0 + 1;
                int sampleZ = z0 + directions[i, 1] * distance;
                Block block = accessor.GetBlock(new BlockPos(sampleX, sampleY, sampleZ));
                wallSamples++;
                if (IsCombatSolidBlock(block)) wallBlocked++;
                CountCombatMaterial(block, (sampleX, sampleY, sampleZ),
                    sampledMaterialCells, ref natural, ref constructed);
            }

            float roofRatio = roofSamples > 0 ? (float)roofBlocked / roofSamples : 0f;
            float wallRatio = wallSamples > 0 ? (float)wallBlocked / wallSamples : 0f;
            float blockedRatio = maneuverSamples > 0 ? (float)maneuverBlocked / maneuverSamples : 0f;
            int classifiedMaterials = natural + constructed;
            float naturalRatio = classifiedMaterials > 0 ? (float)natural / classifiedMaterials : 0f;
            float constructedRatio = classifiedMaterials > 0 ? (float)constructed / classifiedMaterials : 0f;

            bool roofed = roofRatio >= 0.45f || (roofRatio >= 0.22f && wallRatio >= 0.50f);
            bool enoughMaterialEvidence = classifiedMaterials >= 3;
            bool naturalDominant = enoughMaterialEvidence && naturalRatio >= 0.52f
                && natural >= constructed * 1.20f;
            bool constructedDominant = enoughMaterialEvidence && constructedRatio >= 0.35f
                && constructed >= natural * 1.10f;

            CombatEnvironmentKind kind = CombatEnvironmentKind.Exterior;
            if (roofed)
            {
                if (naturalDominant) kind = CombatEnvironmentKind.Cave;
                else if (constructedDominant) kind = CombatEnvironmentKind.BuiltInterior;
                else kind = CombatEnvironmentKind.CoveredUnknown;
            }
            else if (wallRatio >= 0.75f && constructedDominant)
            {
                kind = CombatEnvironmentKind.BuiltInterior;
            }

            CombatEnvironmentContext result = new CombatEnvironmentContext
            {
                Kind = kind,
                ManeuverSpace = 1f - blockedRatio,
                OverheadCover = roofRatio,
                WallEnclosure = wallRatio,
                NaturalMaterialRatio = naturalRatio,
                ConstructedMaterialRatio = constructedRatio,
                Valid = true
            };

            if (targetContext)
            {
                combatTargetEnvironmentCache = result;
                combatTargetEnvironmentDimension = dimension;
                combatTargetEnvironmentCacheOrigin = position.Clone();
                combatTargetEnvironmentRefreshAtMs = now + CombatEnvironmentRefreshMs;
            }
            else
            {
                combatEnvironmentCache = result;
                combatEnvironmentDimension = dimension;
                combatEnvironmentCacheOrigin = position.Clone();
                combatEnvironmentRefreshAtMs = now + CombatEnvironmentRefreshMs;
            }

            LogCd("combat-environment-context-" + (targetContext ? "target" : "local"), 8f,
                "contexto ambiental " + (targetContext ? "del objetivo" : "del compañero")
                + "=" + kind
                + "; espacio=" + result.ManeuverSpace.ToString("0.00")
                + "; techo=" + roofRatio.ToString("0.00")
                + "; paredes=" + wallRatio.ToString("0.00")
                + "; natural=" + naturalRatio.ToString("0.00")
                + "; construido=" + constructedRatio.ToString("0.00")
                + "; muestras-material=" + classifiedMaterials);
            return result;
        }

        float ResolveCombatBowStandOff(CombatEnvironmentContext shooter,
            CombatEnvironmentContext target)
        {
            float shooterSpace = shooter.Valid ? GameMath.Clamp(shooter.ManeuverSpace, 0f, 1f) : 0.5f;
            float targetSpace = target.Valid ? GameMath.Clamp(target.ManeuverSpace, 0f, 1f) : shooterSpace;
            float blendedSpace = shooterSpace * 0.70f + targetSpace * 0.30f;

            // Separación continua: el espacio del tirador pesa más, mientras el del
            // objetivo modula ligeramente la distancia. No hay saltos de 0.04 en espacio.
            float openness = 1f;
            if (shooter.Valid && shooter.Kind != CombatEnvironmentKind.Exterior) openness *= 0.45f;
            if (target.Valid && target.Kind != CombatEnvironmentKind.Exterior) openness *= 0.65f;
            float standOff = 3.8f + blendedSpace * 2.0f + blendedSpace * 0.7f * openness;
            return GameMath.Clamp(standOff, 3.8f, 6.5f);
        }

        double GetCombatBowStandEnvironmentPenalty(Vec3d stand, Entity target)
        {
            if (stand == null || target?.Pos == null) return 0d;
            CombatEnvironmentContext shooterEnvironment = GetCombatEnvironmentContext(stand);
            CombatEnvironmentContext targetEnvironment = GetCombatEnvironmentContext(
                target.Pos.XYZ, false, true);
            if (!shooterEnvironment.Valid) return 0d;

            double space = GameMath.Clamp(shooterEnvironment.ManeuverSpace, 0f, 1f);
            double penalty = Math.Max(0d, 0.45d - space) * 3.0d;
            if (space < 0.65d && shooterEnvironment.WallEnclosure >= 0.75f)
                penalty += 0.35d;
            if (shooterEnvironment.Kind == CombatEnvironmentKind.Cave && space < 0.50d)
                penalty += 0.25d;

            // Si ambos extremos están dentro del mismo recinto estrecho, preferir un
            // punto de tiro menos encajonado. No penalizar al tirador exterior por disparar
            // hacia una cueva: esa posición puede ser precisamente la salida táctica segura.
            if (targetEnvironment.Valid && targetEnvironment.Kind != CombatEnvironmentKind.Exterior
                && shooterEnvironment.Kind == targetEnvironment.Kind
                && space < 0.70d && shooterEnvironment.WallEnclosure >= 0.50f)
                penalty += 0.20d;
            if (targetEnvironment.Valid && targetEnvironment.Kind == CombatEnvironmentKind.CoveredUnknown
                && shooterEnvironment.Kind == CombatEnvironmentKind.CoveredUnknown
                && shooterEnvironment.OverheadCover >= 0.45f && space < 0.60d)
                penalty += 0.10d;
            return Math.Min(2.5d, penalty);
        }

        static float CombatEnvironmentKindRisk(CombatEnvironmentContext environment)
        {
            if (!environment.Valid) return 0.16f;
            switch (environment.Kind)
            {
                case CombatEnvironmentKind.Exterior: return 0.05f;
                case CombatEnvironmentKind.BuiltInterior: return 0.28f;
                case CombatEnvironmentKind.Cave: return 0.38f;
                default: return 0.20f;
            }
        }

        void ApplyCombatEnvironmentLearningFeatures(float[] features, Vec3d position,
            DecisionLearningAction action, bool lineOfSight, Entity foe = null)
        {
            if (features == null || features.Length < DecisionLearningFeatureCount) return;
            CombatEnvironmentContext shooter = GetCombatEnvironmentContext(position);
            CombatEnvironmentContext target = foe?.Pos != null
                ? GetCombatEnvironmentContext(foe.Pos.XYZ, false, true)
                : new CombatEnvironmentContext { Kind = CombatEnvironmentKind.CoveredUnknown, Valid = false };

            float shooterSpace = shooter.Valid ? shooter.ManeuverSpace : 0.5f;
            float targetSpace = target.Valid ? target.ManeuverSpace : shooterSpace;
            float shooterCover = shooter.Valid ? shooter.OverheadCover : 0f;
            float targetCover = target.Valid ? target.OverheadCover : shooterCover;
            float shooterWalls = shooter.Valid ? shooter.WallEnclosure : 0f;
            float targetWalls = target.Valid ? target.WallEnclosure : shooterWalls;
            float shooterRisk = CombatEnvironmentKindRisk(shooter);
            float targetRisk = CombatEnvironmentKindRisk(target);

            float environmentRisk = Math.Max(shooterRisk, targetRisk)
                + (1f - shooterSpace) * 0.26f
                + (1f - targetSpace) * 0.12f
                + Math.Max(shooterCover, targetCover) * 0.12f
                + Math.Max(shooterWalls, targetWalls) * 0.08f;
            if (shooter.Valid && target.Valid && shooter.Kind != target.Kind)
                environmentRisk += 0.04f;
            features[23] = Math.Max(features[23], NormalizeLearning(environmentRisk));

            float confinementRisk = (1f - shooterSpace) * 0.58f
                + (1f - targetSpace) * 0.10f
                + Math.Max(shooterCover, targetCover) * 0.20f
                + Math.Max(shooterWalls, targetWalls) * 0.12f;
            features[38] = Math.Max(features[38], NormalizeLearning(confinementRisk));

            float actionQuality = features[44];
            if ((action == DecisionLearningAction.Bow
                || action == DecisionLearningAction.CombatBowAim) && !lineOfSight)
                actionQuality *= 0.25f;
            // La calidad de ejecución depende del espacio del propio tirador; el sector
            // del objetivo afecta al riesgo contextual, no penaliza artificialmente su maniobra.
            actionQuality *= 0.62f + shooterSpace * 0.38f;
            features[44] = NormalizeLearning(actionQuality);
        }
    }
}
