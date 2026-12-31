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
        const int DecisionLearningFeatureCount = 80;
        const int DecisionLearningWorldContextStart = 59;
        const int DecisionLearningWorldContextCount = 21;
        const long DecisionLearningWorldContextCacheMs = 500L;

        sealed class CachedWorldLearningContext
        {
            public long ExpiresAtMs;
            public float[] Features;
        }

        readonly Dictionary<(int dimension, int x, int y, int z), CachedWorldLearningContext> worldLearningContextCache =
            new Dictionary<(int dimension, int x, int y, int z), CachedWorldLearningContext>();
        const int DecisionLearningAgentContextStart = 45;
        const int DecisionLearningAgentContextCount = 10;
        const long DecisionLearningAgentContextRefreshMs = 2000L;
        CompanionDecisionLearning decisionLearning;
        readonly float[] decisionLearningAgentContext = new float[DecisionLearningAgentContextCount];
        long decisionLearningAgentContextRefreshAtMs;
        bool decisionLearningAgentContextReady;
        readonly float[] navigationDecisionScratchFeatures = new float[DecisionLearningFeatureCount];
        readonly float[] harvestDecisionScratchFeatures = new float[DecisionLearningFeatureCount];
        List<float[]> navigationLearningRoute;
        bool[] navigationLearningReported;
        float[] combatLearningPendingFeatures;
        long combatLearningPendingTargetId;
        DecisionLearningAction combatLearningPendingAction = DecisionLearningAction.Other;
        long lastCombatLearningOutcomeMs;
        long lastCombatLearningOutcomeTargetId;
        DecisionLearningAction lastCombatLearningOutcomeAction = DecisionLearningAction.Other;
        DecisionLearningOutcome lastCombatLearningOutcome = DecisionLearningOutcome.Unresolved;

        // Supervisor contextual: solo usa resultados atribuibles a disparos reales contra
        // el mismo objetivo. El cambio a melee permanece sticky durante ese encuentro.
        long combatSupervisorTargetId;
        long combatSupervisorEngagementGeneration;
        long combatSupervisorLastTargetSeenMs = -1L;
        int combatSupervisorConsecutiveBowMisses;
        long combatSupervisorLastBowMissMs = -1L;
        long combatSupervisorLastProcessedBowShotMs = -1L;
        long combatSupervisorEquipmentRefreshAtMs = -1L;
        float combatSupervisorArrowStockFeature;
        float combatSupervisorBowDurabilityFeature;
        float combatSupervisorMeleeDurabilityFeature;

        sealed class PendingBowAimShot
        {
            public Entity Projectile;
            public Entity Target;
            public long TargetEntityId;
            public long DeadlineMs;
            public long LaunchedAtMs;
            public long SupervisorGeneration;
            public bool IsBow;
            public float[] Features;
        }
        readonly Dictionary<long, PendingBowAimShot> pendingBowAimShots =
            new Dictionary<long, PendingBowAimShot>();
        float[] combatRetreatLearningPendingFeatures;
        float[] harvestLearningPendingFeatures;
        BlockPos harvestLearningPendingTarget;
        Vec3d lastNavigationPlanFailureTarget;
        long lastNavigationPlanFailureSampleMs;

        CompanionDecisionLearning GetDecisionLearning()
        {
            if (decisionLearning != null) return decisionLearning;
            sapi ??= entity?.Api as Vintagestory.API.Server.ICoreServerAPI;
            try { decisionLearning = sapi?.ModLoader?.GetModSystem<CompanionsModSystem>()?.DecisionLearning; }
            catch { decisionLearning = null; }
            return decisionLearning;
        }

        float[] BuildDecisionFeatures(DecisionLearningDomain domain, DecisionLearningAction action,
            double distance, double verticalDelta, double terrainRisk, double gapWidth,
            int threatCount, double threatDistance, bool lineOfSight, double allySpacing,
            double heightGain, bool pathConfirmed, double supportConfidence,
            int recentFailures, double targetKind,
            double targetClosingSpeed = 0d, double targetVerticalSpeed = 0d,
            double targetStrafeSpeed = 0d, double awarenessCoverage = 0.5d,
            double hazardDensity = 0d, double liquidDensity = 0d,
            double ownHealth = 1d, double targetHealth = 0.5d,
            double ownSpeed = 0d, double targetSpeed = 0d,
            double actionQuality = 0.5d, Vec3d worldContextPosition = null)
        {
            var features = new float[DecisionLearningFeatureCount];
            FillDecisionFeatures(features, domain, action, distance, verticalDelta, terrainRisk,
                gapWidth, threatCount, threatDistance, lineOfSight, allySpacing, heightGain,
                pathConfirmed, supportConfidence, recentFailures, targetKind,
                targetClosingSpeed, targetVerticalSpeed, targetStrafeSpeed,
                awarenessCoverage, hazardDensity, liquidDensity, ownHealth,
                targetHealth, ownSpeed, targetSpeed, actionQuality, worldContextPosition);
            return features;
        }

        void FillDecisionFeatures(float[] features, DecisionLearningDomain domain, DecisionLearningAction action,
            double distance, double verticalDelta, double terrainRisk, double gapWidth,
            int threatCount, double threatDistance, bool lineOfSight, double allySpacing,
            double heightGain, bool pathConfirmed, double supportConfidence,
            int recentFailures, double targetKind,
            double targetClosingSpeed = 0d, double targetVerticalSpeed = 0d,
            double targetStrafeSpeed = 0d, double awarenessCoverage = 0.5d,
            double hazardDensity = 0d, double liquidDensity = 0d,
            double ownHealth = 1d, double targetHealth = 0.5d,
            double ownSpeed = 0d, double targetSpeed = 0d,
            double actionQuality = 0.5d, Vec3d worldContextPosition = null)
        {
            if (features == null || features.Length < DecisionLearningFeatureCount) return;
            Array.Clear(features, 0, features.Length);
            int domainIndex = (int)domain;
            if (domainIndex >= 0 && domainIndex < 5) features[domainIndex] = 1f;
            int actionIndex = 5 + (int)action;
            if (actionIndex >= 5 && actionIndex < 21) features[actionIndex] = 1f;

            features[21] = NormalizeLearning(distance / 32d);
            features[22] = NormalizeLearning(0.5d + verticalDelta / 12d);
            features[23] = NormalizeLearning(terrainRisk);
            features[24] = NormalizeLearning(gapWidth / 4d);
            features[25] = NormalizeLearning(threatCount / 8d);
            features[26] = NormalizeLearning(threatDistance / 24d);
            features[27] = lineOfSight ? 1f : 0f;
            features[28] = NormalizeLearning(allySpacing / 16d);
            features[29] = NormalizeLearning(heightGain / 10d);
            features[30] = pathConfirmed ? 1f : 0f;
            features[31] = NormalizeLearning(supportConfidence);
            features[32] = NormalizeLearning(recentFailures / 8d);
            features[33] = NormalizeLearning(targetKind / 16d);
            // Dinámica observable del enemigo: acercamiento/retirada, movimiento vertical
            // y desplazamiento lateral. Motion está expresado por tick de 1/60 s.
            features[34] = NormalizeLearning(0.5d + targetClosingSpeed / 16d);
            features[35] = NormalizeLearning(0.5d + targetVerticalSpeed / 16d);
            features[36] = NormalizeLearning(targetStrafeSpeed / 16d);
            // Percepción y condición física ampliadas: valores compactos que describen
            // cobertura local, densidad de peligros/líquidos y calidad del combatiente.
            features[37] = NormalizeLearning(awarenessCoverage);
            features[38] = NormalizeLearning(hazardDensity);
            features[39] = NormalizeLearning(liquidDensity);
            features[40] = NormalizeLearning(ownHealth);
            features[41] = NormalizeLearning(targetHealth);
            features[42] = NormalizeLearning(ownSpeed / 8d);
            features[43] = NormalizeLearning(targetSpeed / 8d);
            features[44] = NormalizeLearning(actionQuality);

            // Contexto compartido por el modelo, pero observado por cada NPC.
            // El caché evita recorrer inventarios durante cada expansión de A*.
            RefreshDecisionLearningAgentContext();
            for (int i = 0; i < DecisionLearningAgentContextCount; i++)
                features[DecisionLearningAgentContextStart + i] = decisionLearningAgentContext[i];

            // La percepción semántica es común a todos los dominios: trabajo, navegación,
            // combate, supervivencia y diálogo observan el mismo mundo verificado.
            ApplyWorldAwarenessLearningFeatures(features, worldContextPosition ?? entity?.Pos?.XYZ);
        }

        float[] GetWorldAwarenessLearningFeatures(Vec3d position)
        {
            if (position == null || entity?.Pos == null || sapi?.World == null
                || worldAwareness == null || !worldAwarenessLoaded)
                return null;

            long now = sapi.World.ElapsedMilliseconds;
            int x0 = (int)Math.Floor(position.X);
            int y0 = (int)Math.Floor(position.Y);
            int z0 = (int)Math.Floor(position.Z);
            var key = (entity.Pos.Dimension, x0, y0, z0);
            if (worldLearningContextCache.TryGetValue(key, out CachedWorldLearningContext cached)
                && cached.Features != null && now < cached.ExpiresAtMs)
                return cached.Features;

            const int radius = 2;
            const int sampleCount = (radius * 2 + 1) * (radius * 2 + 1);
            int observed = 0;
            double fresh = 0d, salt = 0d, lakes = 0d, depth = 0d, hazard = 0d;
            double vegetation = 0d, trees = 0d, grass = 0d, constructed = 0d;
            double walls = 0d, obstruction = 0d, holes = 0d, uphill = 0d, downhill = 0d;
            double cliffs = 0d, mountains = 0d, connectors = 0d, support = 0d;
            double overhead = 0d, roughness = 0d;
            double minRegionalSurface = double.MaxValue, maxRegionalSurface = double.MinValue;
            int regionalSurfaceCount = 0, steepRegionalColumns = 0;
            for (int dx = -radius; dx <= radius; dx++)
            for (int dz = -radius; dz <= radius; dz++)
            {
                TerrainColumn column = ReadTerrainColumn(x0 + dx, y0, z0 + dz);
                if (!column.Observed) continue;
                observed++;
                if (column.FreshWater) fresh++;
                if (column.SaltWater || column.Shape == TerrainShape.Sea) salt++;
                if (column.Shape == TerrainShape.Lake) lakes++;
                depth += Math.Min(1d, column.WaterDepth / 6d);
                if (column.Hazard) hazard++;
                if (column.Vegetation) vegetation++;
                if (column.Tree) trees++;
                if (column.Grass) grass++;
                if (column.Constructed) constructed++;
                if (column.Wall) walls++;
                if (column.SolidObstruction) obstruction++;
                if (column.Shape == TerrainShape.Hole) holes++;
                uphill += column.Uphill;
                downhill += column.Downhill;
                if (column.Shape == TerrainShape.Cliff) cliffs++;
                if (column.Shape == TerrainShape.Mountain) mountains++;
                if (column.Connector) connectors++;
                if (column.HasSurface)
                {
                    support++;
                    regionalSurfaceCount++;
                    minRegionalSurface = Math.Min(minRegionalSurface, column.SurfaceY);
                    maxRegionalSurface = Math.Max(maxRegionalSurface, column.SurfaceY);
                }
                if (column.Shape == TerrainShape.Cliff || column.Shape == TerrainShape.Mountain
                    || column.Uphill + column.Downhill >= 0.65d) steepRegionalColumns++;
                if (column.OverheadBlocked) overhead++;
                roughness += column.Roughness;
            }

            float[] semantic = new float[DecisionLearningWorldContextCount];
            // La primera entrada mide cobertura verificada; las restantes son densidades
            // condicionadas a columnas observadas. Desconocido nunca equivale a vacío.
            semantic[0] = observed / (float)sampleCount;
            if (observed > 0)
            {
                double inverse = 1d / observed;
                semantic[1] = NormalizeLearning(fresh * inverse);
                semantic[2] = NormalizeLearning(salt * inverse);
                semantic[3] = NormalizeLearning(lakes * inverse);
                semantic[4] = NormalizeLearning(depth * inverse);
                semantic[5] = NormalizeLearning(hazard * inverse);
                semantic[6] = NormalizeLearning(vegetation * inverse);
                semantic[7] = NormalizeLearning(trees * inverse);
                semantic[8] = NormalizeLearning(grass * inverse);
                semantic[9] = NormalizeLearning(constructed * inverse);
                semantic[10] = NormalizeLearning(walls * inverse);
                semantic[11] = NormalizeLearning(obstruction * inverse);
                semantic[12] = NormalizeLearning(holes * inverse);
                semantic[13] = NormalizeLearning(uphill * inverse);
                semantic[14] = NormalizeLearning(downhill * inverse);
                semantic[15] = NormalizeLearning(cliffs * inverse);
                double regionalRelief = regionalSurfaceCount > 1
                    ? Math.Max(0d, maxRegionalSurface - minRegionalSurface) : 0d;
                // La señal regional complementa la clasificación local para reconocer
                // una zona montañosa aunque la columna del NPC esté en una ladera suave.
                double regionalMountain = NormalizeLearning((regionalRelief - 3.5d) / 8d)
                    * NormalizeLearning(steepRegionalColumns / 8d);
                semantic[16] = NormalizeLearning(Math.Max(mountains * inverse, regionalMountain));
                semantic[17] = NormalizeLearning(connectors * inverse);
                semantic[18] = NormalizeLearning(support * inverse);
                semantic[19] = NormalizeLearning(overhead * inverse);
                semantic[20] = NormalizeLearning(Math.Max(roughness * inverse, regionalRelief / 12d));
            }
            if (worldLearningContextCache.Count >= 512) worldLearningContextCache.Clear();
            worldLearningContextCache[key] = new CachedWorldLearningContext
            {
                Features = semantic,
                ExpiresAtMs = now + DecisionLearningWorldContextCacheMs
            };
            return semantic;
        }

        void ApplyWorldAwarenessLearningFeatures(float[] features, Vec3d position)
        {
            if (features == null || features.Length < DecisionLearningFeatureCount) return;
            int start = DecisionLearningWorldContextStart;
            Array.Clear(features, start, DecisionLearningWorldContextCount);
            float[] semantic = GetWorldAwarenessLearningFeatures(position);
            if (semantic != null)
                Array.Copy(semantic, 0, features, start, DecisionLearningWorldContextCount);
        }

        float[] BuildDialogueDecisionFeatures(DecisionLearningAction action, IServerPlayer owner,
            double eventAgeDays, int pendingMemoryCount, double eventDurationDays)
        {
            var features = new float[DecisionLearningFeatureCount];
            features[(int)DecisionLearningDomain.Dialogue] = 1f;
            int actionIndex = 5 + (int)action;
            if (actionIndex >= 5 && actionIndex < 21) features[actionIndex] = 1f;

            double distance = owner?.Entity != null
                ? owner.Entity.Pos.XYZ.DistanceTo(entity.Pos.XYZ) : 24d;
            double hour = sapi?.World?.Calendar?.HourOfDay ?? 12d;
            double health = GetOwnHealthFraction();
            features[21] = NormalizeLearning(distance / 40d);
            features[22] = NormalizeLearning(hour / 24d);
            features[23] = NormalizeLearning(Math.Max(0d, eventAgeDays) / 30d);
            features[24] = NormalizeLearning(pendingMemoryCount / 12d);
            features[25] = NormalizeLearning(health);
            double saturation = comp != null
                ? comp.Saturation / (double)EntityBehaviorCompanion.MaxSaturation : 0.5d;
            features[26] = NormalizeLearning(saturation);
            features[27] = fighting || fleeing || retreating ? 0f : 1f;
            features[28] = owner?.Entity != null && owner.Entity.Pos.Dimension == entity.Pos.Dimension ? 1f : 0f;
            features[29] = NormalizeLearning((int)(comp?.Role ?? CompanionRole.None) / 3d);
            features[30] = NormalizeLearning(comp?.GuardianMode == CompanionGuardianMode.Escort ? 1d : 0d);
            features[31] = NormalizeLearning(comp?.Order == CompanionOrder.Follow ? 1d : 0d);
            features[32] = NormalizeLearning(comp?.Order == CompanionOrder.Work ? 1d : 0d);
            features[33] = NormalizeLearning(owner?.Entity != null
                ? owner.Entity.Pos.Motion.Length() / 0.15d : 0d);
            features[34] = NormalizeLearning(entity.Pos.Motion.Length() / 0.15d);
            features[35] = NormalizeLearning((sapi?.World?.Calendar?.TotalDays ?? 0d) % 1d);
            features[36] = NormalizeLearning((sapi?.World?.Calendar?.DayOfYear ?? 0) / 365d);
            features[37] = NormalizeLearning((sapi?.World?.Calendar?.Year ?? 0) / 100d);
            features[38] = NormalizeLearning(Math.Max(0d, eventDurationDays) / 2d);
            RefreshDecisionLearningAgentContext();
            for (int i = 0; i < DecisionLearningAgentContextCount; i++)
                features[DecisionLearningAgentContextStart + i] = decisionLearningAgentContext[i];
            ApplyWorldAwarenessLearningFeatures(features, entity?.Pos?.XYZ);
            return features;
        }

        bool TryPredictDialogueFailure(float[] features, out float failureProbability, out float confidence)
        {
            failureProbability = 0.5f;
            confidence = 0f;
            CompanionDecisionLearning learning = GetDecisionLearning();
            if (learning == null || !learning.TryPredictFailure(features, out failureProbability,
                out _, out confidence)) return false;
            learning.NotePrediction(features, 0d);
            return true;
        }

        void RefreshDecisionLearningAgentContext()
        {
            sapi ??= entity?.Api as Vintagestory.API.Server.ICoreServerAPI;
            if (sapi?.World == null || comp == null) return;
            long now = sapi.World.ElapsedMilliseconds;
            if (decisionLearningAgentContextReady && now < decisionLearningAgentContextRefreshAtMs) return;
            decisionLearningAgentContextReady = true;
            decisionLearningAgentContextRefreshAtMs = now + DecisionLearningAgentContextRefreshMs;
            Array.Clear(decisionLearningAgentContext, 0, decisionLearningAgentContext.Length);

            CompanionRole role = comp.Role;
            if (role == CompanionRole.Harvester) decisionLearningAgentContext[0] = 1f;
            else if (role == CompanionRole.Lumberjack) decisionLearningAgentContext[1] = 1f;
            else if (role == CompanionRole.Guardian && comp.GuardianMode == CompanionGuardianMode.Guard)
                decisionLearningAgentContext[2] = 1f;
            else if (role == CompanionRole.Guardian && comp.GuardianMode == CompanionGuardianMode.Escort)
                decisionLearningAgentContext[3] = 1f;

            InventoryGeneric inventory = comp.GearInventory;
            if (inventory == null) return;

            decisionLearningAgentContext[4] = NormalizeLearning(comp.GetAverageArmorTier() / 4d);
            int bestWeaponTier = 0;
            float bestWeaponPower = 0f;
            int bestWorkToolTier = 0;
            bool hasShield = false;

            // Inventario entero: las piezas de equipo/escudo pueden estar en la ranura
            // específica, hotbar o almacenamiento. La lectura es solo cada 2 segundos.
            for (int i = 0; i < inventory.Count; i++)
            {
                ItemSlot slot = inventory[i];
                ItemStack stack = slot?.Itemstack;
                CollectibleObject collectible = stack?.Collectible;
                if (collectible == null || IsBrokenEquipment(stack)) continue;

                if (!hasShield && CompanionGear.IsShieldItem(collectible)) hasShield = true;

                if (!CompanionGear.IsBowItem(collectible) && !CompanionGear.IsArrowItem(stack)
                    && !CompanionGear.IsThrowingStoneItem(stack)
                    && !CompanionGear.IsShieldItem(collectible))
                {
                    float attackPower = CompanionCompat.AttackPower(stack);
                    if (attackPower > bestWeaponPower && attackPower > 0.5f)
                    {
                        bestWeaponPower = attackPower;
                        bestWeaponTier = CompanionCompat.WeaponDamageTier(stack);
                    }
                }

                EnumTool? tool = CompanionCompat.ToolOf(collectible, slot);
                if (!tool.HasValue) continue;
                bool roleTool = false;
                if (role == CompanionRole.Lumberjack)
                    roleTool = tool.Value == EnumTool.Axe;
                else if (role == CompanionRole.Harvester)
                {
                    roleTool = tool.Value == EnumTool.Knife || tool.Value == EnumTool.Scythe;
                }
                if (roleTool) bestWorkToolTier = Math.Max(bestWorkToolTier, CompanionCompat.ToolTier(collectible, slot));
            }

            decisionLearningAgentContext[5] = NormalizeLearning(bestWeaponTier / 4d);
            decisionLearningAgentContext[6] = NormalizeLearning(bestWeaponPower / 12d);
            decisionLearningAgentContext[7] = NormalizeLearning(bestWorkToolTier / 4d);
            decisionLearningAgentContext[8] = hasShield ? 1f : 0f;
            decisionLearningAgentContext[9] = GetRangedEquipmentLearningType(inventory);
        }

        float GetRangedEquipmentLearningType(InventoryGeneric inventory)
        {
            if (inventory == null) return 0f;
            ItemStack bow = null;
            ItemSlot assignedBow = inventory[CompanionGear.BowSlot];
            if (CompanionGear.IsBowItem(assignedBow?.Itemstack?.Collectible)
                && !IsBrokenEquipment(assignedBow.Itemstack)) bow = assignedBow.Itemstack;
            if (bow == null)
            {
                foreach (ItemSlot slot in ToolCandidates())
                {
                    ItemStack candidate = slot?.Itemstack;
                    if (!CompanionGear.IsBowItem(candidate?.Collectible) || IsBrokenEquipment(candidate)) continue;
                    bow = candidate;
                    break;
                }
            }

            if (bow != null)
            {
                for (int i = 0; i < CompanionGear.ArrowCount; i++)
                {
                    ItemStack arrow = inventory[CompanionGear.ArrowStart + i]?.Itemstack;
                    if (CompanionGear.IsArrowItem(arrow) && arrow.StackSize > 0
                        && CompanionGear.AmmoFits(bow, arrow)) return 1f;
                }
                foreach (ItemSlot slot in ToolCandidates())
                {
                    ItemStack arrow = slot?.Itemstack;
                    if (CompanionGear.IsArrowItem(arrow) && arrow.StackSize > 0
                        && CompanionGear.AmmoFits(bow, arrow)) return 1f;
                }
            }

            // El canal ya existía como indicador binario de equipo a distancia. El valor
            // intermedio diferencia piedras de arco sin desplazar índices ni invalidar pesos.
            for (int i = 0; i < CompanionGear.ArrowCount; i++)
            {
                ItemStack assignedProjectile = inventory[CompanionGear.ArrowStart + i]?.Itemstack;
                if (CompanionGear.IsThrowingStoneItem(assignedProjectile)) return 0.5f;
            }
            return 0f;
        }

        static float NormalizeLearning(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0f;
            if (value < 0d) return 0f;
            if (value > 1d) return 1f;
            return (float)value;
        }

        bool HasDecisionLearningExperience(DecisionLearningDomain domain, DecisionLearningAction action)
        {
            return GetDecisionLearning()?.HasEnoughExperience(domain, action) == true;
        }

        bool HasNavigationLearningForEdge(StepKind kind, double verticalDelta)
        {
            DecisionLearningAction action = kind == StepKind.Leap ? DecisionLearningAction.Leap
                : kind == StepKind.ClimbUp || kind == StepKind.ClimbDown ? DecisionLearningAction.Climb
                : kind == StepKind.Door ? DecisionLearningAction.Door
                : DecisionLearningAction.Walk;
            return HasDecisionLearningExperience(DecisionLearningDomain.Navigation, action);
        }

        bool TryPredictDecisionFailure(float[] features, out float probability)
        {
            probability = 0.5f;
            return GetDecisionLearning()?.TryPredictFailure(features, out probability) == true;
        }

        bool TryPredictDecisionRisk(float[] features, out float expectedRisk, out float confidence)
        {
            expectedRisk = 0.5f;
            confidence = 0f;
            CompanionDecisionLearning learning = GetDecisionLearning();
            if (learning == null || !learning.TryPredictFailure(features,
                out float failureProbability, out float severity, out confidence)) return false;
            // Expected loss combines how likely a failure is and how damaging it is.
            expectedRisk = NormalizeLearning(failureProbability * (0.20d + 0.80d * severity));
            return true;
        }

        // A* mantiene un máximo de 48 inferencias distintas por búsqueda. La clave
        // incluye el vector completo de entrada, no solo la etiqueta del terreno: distancia,
        // pendiente, apoyo, riesgo, estado del NPC, dominio/acción y las 21 señales semánticas.
        // La cuantización solo agrupa variaciones numéricas pequeñas dentro de un mismo cubo.
        sealed class NavigationLearningSearchCache
        {
            public readonly Dictionary<ulong, double> Penalties = new Dictionary<ulong, double>();
            public const int MaxEvaluations = 48;
        }

        static ulong GetDecisionLearningFeatureCacheKey(float[] features)
        {
            unchecked
            {
                const ulong offsetBasis = 14695981039346656037UL;
                const ulong prime = 1099511628211UL;
                ulong hash = offsetBasis;
                int count = Math.Min(DecisionLearningFeatureCount, features?.Length ?? 0);
                for (int i = 0; i < count; i++)
                {
                    // Los vectores de decisión están normalizados a [0,1]. Seis bits
                    // reducen alias entre valores distintos y aún agrupan ruido mínimo.
                    byte quantized = (byte)Math.Round(NormalizeLearning(features[i]) * 63d);
                    hash ^= quantized;
                    hash *= prime;
                }
                hash ^= (byte)count;
                hash *= prime;
                return hash;
            }
        }

        double GetNavigationSearchRiskPenalty(NavigationLearningSearchCache cache,
            NodeRec from, Edge edge, double maximumPenalty)
        {
            if (cache == null || !HasNavigationLearningForEdge(edge.Kind,
                edge.Surface - from.Surface)) return 0d;

            TerrainColumn observedContext = ReadTerrainColumn(edge.X, edge.Y, edge.Z);
            // A* nunca interpreta una columna desconocida como despejada ni usa una
            // predicción generada con ausencia total de observaciones.
            if (!observedContext.Observed) return 0d;
            Vec3d destination = new Vec3d(edge.X + 0.5d, edge.Y, edge.Z + 0.5d);
            if (GetWorldAwarenessLearningFeatures(destination) == null) return 0d;
            float[] features = BuildNavigationEdgeLearningFeatures(from, edge);
            if (features == null) return 0d;
            ulong key = GetDecisionLearningFeatureCacheKey(features);
            if (cache.Penalties.TryGetValue(key, out double cachedPenalty)) return cachedPenalty;
            if (cache.Penalties.Count >= NavigationLearningSearchCache.MaxEvaluations) return 0d;

            double penalty = GetLearnedRiskPenalty(features, maximumPenalty);
            cache.Penalties[key] = penalty;
            return penalty;
        }

        double GetLearnedRiskPenalty(float[] features, double maximumPenalty)
        {
            if (!TryPredictDecisionRisk(features, out float expectedRisk, out float confidence)) return 0d;
            // Riesgo esperado calibrado por confianza. La penalización influye realmente
            // en G de A* y en puntuaciones tácticas, pero nunca invalida una acción legal.
            double penalty = Math.Max(0d, (expectedRisk - 0.28f)
                * maximumPenalty * 1.75d * confidence);
            CompanionDecisionLearning learning = GetDecisionLearning();
            learning?.NotePrediction(features, penalty);
            return Math.Min(maximumPenalty, penalty);
        }

        void RecordDecisionOutcome(float[] features, DecisionLearningOutcome outcome, float severity = 0.55f)
        {
            if (features == null) return;
            GetDecisionLearning()?.RecordOutcome(features, outcome, severity);
        }

        void GetDecisionWorldContext(Vec3d position, out int hostiles, out double nearestHostile,
            out double nearestAlly, out double terrainRisk, out double supportConfidence)
        {
            GetDecisionWorldContext(position, out hostiles, out nearestHostile,
                out nearestAlly, out terrainRisk, out supportConfidence,
                out _, out _, out _);
        }

        void GetDecisionWorldContext(Vec3d position, out int hostiles, out double nearestHostile,
            out double nearestAlly, out double terrainRisk, out double supportConfidence,
            out float awarenessCoverage, out float hazardDensity, out float liquidDensity)
        {
            hostiles = 0;
            nearestHostile = 24d;
            nearestAlly = 16d;
            terrainRisk = 0.35d;
            supportConfidence = 0.5d;
            awarenessCoverage = 0.5f;
            hazardDensity = 0f;
            liquidDensity = 0f;
            if (position == null || sapi?.World == null || worldAwareness == null) return;

            long now = sapi.World.ElapsedMilliseconds;
            int x0 = (int)Math.Floor(position.X);
            int y0 = (int)Math.Floor(position.Y);
            int z0 = (int)Math.Floor(position.Z);
            int known = 0, hazards = 0, supports = 0, liquids = 0;
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            for (int dy = -1; dy <= 1; dy++)
            {
                if (!worldAwareness.TryGetCell(x0 + dx, y0 + dy, z0 + dz,
                    now, out WorldAwarenessCell cell, 30000) || !cell.IsVerified) continue;
                known++;
                if ((cell.Flags & WorldAwarenessFlags.Hazard) != 0) hazards++;
                if ((cell.Flags & WorldAwarenessFlags.Liquid) != 0
                    || cell.Kind == WorldAwarenessKind.Water
                    || cell.Kind == WorldAwarenessKind.Lava
                    || cell.Kind == WorldAwarenessKind.OtherLiquid) liquids++;
                if ((cell.Flags & WorldAwarenessFlags.SolidTop) != 0
                    || cell.Kind == WorldAwarenessKind.GroundSupport) supports++;
            }
            awarenessCoverage = known / 27f;
            if (known > 0)
            {
                terrainRisk = Math.Min(1d, hazards * 0.18d + liquids * 0.12d
                    + Math.Max(0, 12 - known) * 0.025d);
                supportConfidence = (double)supports / known;
                hazardDensity = hazards / (float)known;
                liquidDensity = liquids / (float)known;
            }

            foreach (WorldAwarenessEntity candidate in worldAwareness.GetLiveEntities())
            {
                if (!candidate.Alive) continue;
                double dx = candidate.X + 0.5 - position.X;
                double dy = candidate.Y + 0.5 - position.Y;
                double dz = candidate.Z + 0.5 - position.Z;
                double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (distance > 24d) continue;
                if (candidate.Kind == WorldAwarenessEntityKind.Hostile)
                {
                    hostiles++;
                    if (distance < nearestHostile) nearestHostile = distance;
                }
                else if (candidate.Kind == WorldAwarenessEntityKind.Companion
                    || candidate.Kind == WorldAwarenessEntityKind.Player)
                {
                    if (candidate.EntityId != entity?.EntityId && distance < nearestAlly)
                        nearestAlly = distance;
                }
            }
        }

        float[] BuildNavigationEdgeLearningFeatures(NodeRec from, Edge edge)
        {
            double dx = edge.X - from.X;
            double dz = edge.Z - from.Z;
            double horizontal = Math.Sqrt(dx * dx + dz * dz);
            double vertical = edge.Surface - from.Surface;
            DecisionLearningAction action = edge.Kind == StepKind.Leap ? DecisionLearningAction.Leap
                : edge.Kind == StepKind.ClimbUp || edge.Kind == StepKind.ClimbDown
                    ? DecisionLearningAction.Climb
                    : edge.Kind == StepKind.Door ? DecisionLearningAction.Door
                    : DecisionLearningAction.Walk;
            TerrainSample terrain = InspectTerrain(edge.X, edge.Y, edge.Z);
            double risk = terrain.EdgeRisk;
            if (terrain.Liquid) risk += 0.55d;
            if (!terrain.Supported) risk += 0.35d;
            // Mantener el vector ligero y estable: A* también usa este extractor
            // durante la expansión, por lo que no debe iterar el mapa de entidades
            // en cada arista examinada.
            double gap = edge.Kind == StepKind.Leap ? Math.Max(0d, horizontal - 1d) : 0d;
            FillDecisionFeatures(navigationDecisionScratchFeatures, DecisionLearningDomain.Navigation, action,
                horizontal, vertical, risk, gap, 0, 24d, false, 16d,
                Math.Max(0d, vertical), terrain.Standable && terrain.Supported,
                terrain.Supported ? 0.85d : 0.15d,
                pathFailStreak, 0d, worldContextPosition: new Vec3d(edge.X + 0.5d, edge.Y, edge.Z + 0.5d));
            GetDecisionEdgeAwareness(edge.X, edge.Y, edge.Z,
                out float awarenessCoverage, out float hazardDensity, out float liquidDensity);
            navigationDecisionScratchFeatures[37] = awarenessCoverage;
            navigationDecisionScratchFeatures[38] = hazardDensity;
            navigationDecisionScratchFeatures[39] = liquidDensity;
            navigationDecisionScratchFeatures[40] = GetOwnHealthFraction();
            navigationDecisionScratchFeatures[42] = NormalizeLearning(GetOwnHorizontalSpeedFeature() / 8d);
            navigationDecisionScratchFeatures[44] = action == DecisionLearningAction.Leap
                ? NormalizeLearning(1d - Math.Abs(vertical) / 4d) : 0.65f;
            return navigationDecisionScratchFeatures;
        }

        void GetDecisionEdgeAwareness(int x, int y, int z,
            out float coverage, out float hazardDensity, out float liquidDensity)
        {
            coverage = 0.5f;
            hazardDensity = 0f;
            liquidDensity = 0f;
            if (worldAwareness == null || sapi?.World == null) return;

            long now = sapi.World.ElapsedMilliseconds;
            int known = 0, hazards = 0, liquids = 0;
            // Reutilizar el mapa 3D ya observado: nueve celdas horizontales en dos
            // niveles cubren suelo y volumen corporal sin lanzar un nuevo escáner.
            for (int dy = 0; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!worldAwareness.TryGetCell(x + dx, y + dy, z + dz,
                    now, out WorldAwarenessCell cell, 30000) || !cell.IsVerified) continue;
                known++;
                if ((cell.Flags & WorldAwarenessFlags.Hazard) != 0) hazards++;
                if ((cell.Flags & WorldAwarenessFlags.Liquid) != 0
                    || cell.Kind == WorldAwarenessKind.Water
                    || cell.Kind == WorldAwarenessKind.Lava
                    || cell.Kind == WorldAwarenessKind.OtherLiquid) liquids++;
            }
            if (known <= 0) return;
            coverage = known / 18f;
            hazardDensity = hazards / (float)known;
            liquidDensity = liquids / (float)known;
        }

        void RecordNavigationPlanFailure(Vec3d target)
        {
            if (target == null || entity?.Pos == null) return;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (lastNavigationPlanFailureTarget != null
                && lastNavigationPlanFailureTarget.DistanceTo(target) < 0.75d
                && now - lastNavigationPlanFailureSampleMs < 1750L) return;
            lastNavigationPlanFailureTarget = target.Clone();
            lastNavigationPlanFailureSampleMs = now;
            Vec3d origin = entity.Pos.XYZ;
            GetDecisionWorldContext(origin, out int threats, out double nearestThreat,
                out double nearestAlly, out double terrainRisk, out double support);
            PrepNav();
            TerrainSample destination = InspectTerrain((int)Math.Floor(target.X),
                (int)Math.Floor(target.Y), (int)Math.Floor(target.Z));
            if (destination.Liquid) terrainRisk += 0.55d;
            if (!destination.Supported) terrainRisk += 0.35d;
            float[] features = BuildDecisionFeatures(DecisionLearningDomain.Navigation,
                DecisionLearningAction.Walk, origin.DistanceTo(target), target.Y - origin.Y,
                terrainRisk, 0d, threats, nearestThreat, false, nearestAlly,
                Math.Max(0d, target.Y - origin.Y), false,
                destination.Supported ? Math.Max(support, 0.75d) : Math.Min(support, 0.2d),
                pathFailStreak, 0d, worldContextPosition: target);
            GetDecisionEdgeAwareness((int)Math.Floor(target.X), (int)Math.Floor(target.Y),
                (int)Math.Floor(target.Z), out float coverage, out float hazards, out float liquids);
            features[37] = coverage;
            features[38] = hazards;
            features[39] = liquids;
            features[40] = GetOwnHealthFraction();
            features[42] = NormalizeLearning(GetOwnHorizontalSpeedFeature() / 8d);
            features[44] = 0.65f;
            // Una búsqueda que no produjo ruta no demuestra que la decisión Walk
            // fuera mala: puede faltar terreno, apoyo, presupuesto o conectividad.
            RecordDecisionOutcome(features, DecisionLearningOutcome.PathUnavailable);
        }

        float[] BuildWaterTransitionLearningFeatures(Vec3d fromPosition, int fromDepth,
            Vec3d destination, int toDepth, bool destinationWater,
            bool shoreExit, int recentFailures)
        {
            if (fromPosition == null || destination == null || entity?.Pos == null) return null;

            double dx = destination.X - fromPosition.X;
            double dz = destination.Z - fromPosition.Z;
            double horizontal = Math.Sqrt(dx * dx + dz * dz);
            double rawVertical = destination.Y - fromPosition.Y;
            // La transición conserva sus tres bandas de profundidad/desnivel; la caché
            // añade además la clase semántica verificada de la celda destino.
            double vertical = rawVertical > 0.35d ? 1d : rawVertical < -0.35d ? -1d : 0d;
            // Conservar exactamente la codificación histórica del formato 10:
            // origen terrestre y agua poco profunda comparten su banda heredada.
            // No desplazar las entradas que ya aprendió la red ni exigir migración.
            double sourceDepth = fromDepth <= 1 ? 1d : 2d;
            double destinationDepth = !destinationWater ? 0d : toDepth <= 1 ? 1d : 2d;
            // La transición se evalúa sobre la celda de destino, igual que las demás
            // aristas de A*. El contexto debe describir el lugar al que se intenta entrar,
            // tanto durante la búsqueda como al registrar el resultado ejecutado.
            int x = (int)Math.Floor(destination.X);
            int y = (int)Math.Floor(destination.Y + 0.001d);
            int z = (int)Math.Floor(destination.Z);
            GetDecisionEdgeAwareness(x, y, z,
                out float coverage, out float hazards, out float liquids);
            double transitionRisk = (sourceDepth >= 2 ? 0.12d : 0.04d)
                + (destinationWater && destinationDepth >= 2 ? 0.10d : 0d)
                + (vertical > 0d ? 0.12d : 0d)
                + (shoreExit ? 0.08d : 0d);
            double depthChange = Math.Abs(destinationDepth - sourceDepth);
            double quality = shoreExit ? 0.90d
                : destinationDepth <= 1 ? 0.72d : 0.55d;

            float[] features = BuildDecisionFeatures(
                DecisionLearningDomain.Navigation,
                DecisionLearningAction.NavigationWaterTransition,
                horizontal, vertical, transitionRisk, depthChange / 2d,
                0, 24d, destinationWater,
                sourceDepth * 2d, Math.Max(0d, vertical), true,
                shoreExit ? 0.95d : 0.55d, Math.Max(0, recentFailures),
                destinationDepth * 8d,
                0d, 0d, 0d, coverage, hazards, liquids,
                GetOwnHealthFraction(), 0.5d, GetOwnHorizontalSpeedFeature(), 0d,
                quality, destination);
            return features;
        }

        double GetWaterTransitionSearchPenalty(NavigationLearningSearchCache cache,
            NodeRec from, Edge edge, double maximumPenalty)
        {
            if (cache == null || from == null || !(from.Water || edge.Water)
                || !HasDecisionLearningExperience(DecisionLearningDomain.Navigation,
                    DecisionLearningAction.NavigationWaterTransition)) return 0d;

            int toDepth = edge.Water ? edge.WaterDepth : 0;
            Vec3d fromPosition = new Vec3d(from.X + 0.5d, from.Surface, from.Z + 0.5d);
            Vec3d destination = new Vec3d(edge.X + 0.5d, edge.Surface, edge.Z + 0.5d);
            TerrainColumn destinationContext = ReadTerrainColumn(edge.X, edge.Y, edge.Z);
            // Sin cobertura verificada, la red no altera el coste físico del grafo.
            if (!destinationContext.Observed) return 0d;
            if (GetWorldAwarenessLearningFeatures(destination) == null) return 0d;
            float[] features = BuildWaterTransitionLearningFeatures(fromPosition,
                from.Water ? from.WaterDepth : 0, destination, toDepth, edge.Water,
                from.Water && !edge.Water, waterExitFailureStreak);
            if (features == null) return 0d;
            ulong cacheKey = GetDecisionLearningFeatureCacheKey(features);
            if (cache.Penalties.TryGetValue(cacheKey, out double cachedPenalty))
                return cachedPenalty;
            if (cache.Penalties.Count >= NavigationLearningSearchCache.MaxEvaluations)
                return 0d;

            // Misma caché acotada por ruta que el aprendizaje terrestre: máximo 48
            // inferencias por búsqueda y sin doble evaluación en ambos motores.
            double penalty = GetLearnedRiskPenalty(features,
                Math.Max(0d, Math.Min(0.75d, maximumPenalty)));
            cache.Penalties[cacheKey] = penalty;
            return penalty;
        }

        void SetNavigationLearningRoute(List<PathStep> steps)
        {
            // Al reemplazar una ruta, conservar como no ejecutados sus pasos pendientes.
            // En un replan, los pasos ya reportados se mantienen intactos.
            DiscardNavigationLearningRoute(DecisionLearningOutcome.NotExecuted);
            navigationLearningRoute = null;
            navigationLearningReported = null;
            if (steps == null || steps.Count == 0 || entity?.Pos == null)
            {
                UpdateWaterRouteKind(null);
                return;
            }
            UpdateWaterRouteKind(steps);
            navigationLearningRoute = new List<float[]>(steps.Count);
            navigationLearningReported = new bool[steps.Count];
            Vec3d previous = entity.Pos.XYZ.Clone();
            for (int i = 0; i < steps.Count; i++)
            {
                PathStep step = steps[i];
                if (step.WaterTransition)
                {
                    float[] waterFeatures = BuildWaterTransitionLearningFeatures(
                        step.WaterFromPosition ?? previous, step.WaterFromDepth,
                        step.Target, step.WaterDepth, step.Water,
                        step.WaterShoreExit || !step.Water, waterExitFailureStreak);
                    if (waterFeatures == null)
                        waterFeatures = BuildDecisionFeatures(DecisionLearningDomain.Navigation,
                            DecisionLearningAction.NavigationWaterTransition, 0d, 0d,
                            0.5d, 0d, 0, 24d, false, 1d, 0d, false,
                            0.5d, waterExitFailureStreak, 0d, worldContextPosition: step.Target);
                    navigationLearningRoute.Add(waterFeatures);
                    previous = step.Target;
                    continue;
                }

                double dx = step.Target.X - previous.X;
                double dz = step.Target.Z - previous.Z;
                double horizontal = Math.Sqrt(dx * dx + dz * dz);
                double vertical = step.Target.Y - previous.Y;
                DecisionLearningAction action = step.Kind == StepKind.Leap ? DecisionLearningAction.Leap
                    : step.Kind == StepKind.ClimbUp || step.Kind == StepKind.ClimbDown
                        ? DecisionLearningAction.Climb
                        : step.Kind == StepKind.Door ? DecisionLearningAction.Door
                        : DecisionLearningAction.Walk;
                int x = (int)Math.Floor(step.Target.X);
                int y = (int)Math.Floor(step.Target.Y + 0.001);
                int z = (int)Math.Floor(step.Target.Z);
                TerrainSample terrain = InspectTerrain(x, y, z);
                double risk = terrain.EdgeRisk + (terrain.Liquid ? 0.55d : 0d)
                    + (!terrain.Supported ? 0.35d : 0d);
                double gap = step.Kind == StepKind.Leap ? Math.Max(0d, horizontal - 1d) : 0d;
                float[] features = BuildDecisionFeatures(DecisionLearningDomain.Navigation,
                    action, horizontal, vertical, risk, gap, 0, 24d, false,
                    16d, Math.Max(0d, vertical), terrain.Standable && terrain.Supported,
                    terrain.Supported ? 0.85d : 0.15d,
                    pathFailStreak, 0d, worldContextPosition: step.Target);
                GetDecisionEdgeAwareness(x, y, z,
                    out float coverage, out float hazards, out float liquids);
                features[37] = coverage;
                features[38] = hazards;
                features[39] = liquids;
                features[40] = GetOwnHealthFraction();
                features[42] = NormalizeLearning(GetOwnHorizontalSpeedFeature() / 8d);
                features[44] = action == DecisionLearningAction.Leap
                    ? NormalizeLearning(1d - Math.Abs(vertical) / 4d) : 0.65f;
                navigationLearningRoute.Add(features);
                previous = step.Target;
            }
        }

        bool IsDecisionLearningPathContextLoaded(int failedIndex)
        {
            // A* ya no debe etiquetar como fallo ejecutado un paso cuyo terreno dejó
            // de estar cargado. Consultar de nuevo el BlockAccessor evita reutilizar
            // el caché de planificación que pudo observar el chunk antes de descargarse.
            if (entity?.Pos == null || sapi?.World == null) return false;
            Vec3d destination = path != null && failedIndex >= 0 && failedIndex < path.Count
                ? path[failedIndex].Target
                : directMode ? navTarget : null;
            if (destination == null) return false;
            PrepNav();
            return IsDecisionLearningPointLoaded(entity.Pos.XYZ)
                && IsDecisionLearningPointLoaded(destination);
        }

        bool IsDecisionLearningPointLoaded(Vec3d point)
        {
            if (point == null) return false;
            int x = (int)Math.Floor(point.X);
            int y = (int)Math.Floor(point.Y + 0.001d);
            int z = (int)Math.Floor(point.Z);
            return IsCellLoaded(x, y - 1, z)
                && IsCellLoaded(x, y, z)
                && IsCellLoaded(x, y + 1, z);
        }

        void ReportNavigationLearningFailure(int failedIndex,
            DecisionLearningOutcome failedOutcome = DecisionLearningOutcome.ExecutionFailure)
        {
            if (navigationLearningRoute == null || navigationLearningReported == null) return;
            int stop = Math.Max(0, Math.Min(failedIndex, navigationLearningRoute.Count - 1));
            if (failedOutcome == DecisionLearningOutcome.ExecutionFailure
                && !IsDecisionLearningPathContextLoaded(stop))
                failedOutcome = DecisionLearningOutcome.PathUnavailable;
            for (int i = 0; i <= stop; i++)
            {
                if (navigationLearningReported[i]) continue;
                bool failedStep = i == stop && (failedOutcome == DecisionLearningOutcome.ExecutionFailure
                    || failedOutcome == DecisionLearningOutcome.WorldBlocked);
                if (i < stop || failedStep) NoteNavTerrainForPathStep(i, failedStep);
                RecordDecisionOutcome(navigationLearningRoute[i], i == stop
                    ? failedOutcome : DecisionLearningOutcome.Success);
                navigationLearningReported[i] = true;
            }
            for (int i = stop + 1; i < navigationLearningRoute.Count; i++)
            {
                if (navigationLearningReported[i]) continue;
                RecordDecisionOutcome(navigationLearningRoute[i], DecisionLearningOutcome.NotExecuted);
                navigationLearningReported[i] = true;
            }
        }


        void ReportNavigationLearningStepSuccess(int stepIndex)
        {
            if (navigationLearningRoute == null || navigationLearningReported == null
                || stepIndex < 0 || stepIndex >= navigationLearningRoute.Count
                || stepIndex >= navigationLearningReported.Length
                || navigationLearningReported[stepIndex]) return;
            // Registrar el éxito al confirmar físicamente cada paso. Si una orden
            // interrumpe la ruta después, no se pierde el progreso ya observado.
            NoteNavTerrainForPathStep(stepIndex, false);
            RecordDecisionOutcome(navigationLearningRoute[stepIndex], DecisionLearningOutcome.Success);
            navigationLearningReported[stepIndex] = true;
        }

        void NoteNavTerrainForPathStep(int stepIndex, bool failed)
        {
            if (path == null || stepIndex < 0 || stepIndex >= path.Count) return;
            PathStep step = path[stepIndex];
            if (step.Target == null || step.WaterTransition) return;
            double fromY = stepIndex > 0 && path[stepIndex - 1].Target != null
                ? path[stepIndex - 1].Target.Y : (entity?.Pos?.Y ?? step.Target.Y);
            NoteNavTerrainOutcome((int)Math.Floor(step.Target.X),
                (int)Math.Floor(step.Target.Y + 0.001d),
                (int)Math.Floor(step.Target.Z), step.Target.Y - fromY, failed);
        }

        void DiscardNavigationLearningRoute(DecisionLearningOutcome outcome)
        {
            if (navigationLearningRoute == null || navigationLearningReported == null) return;
            for (int i = 0; i < navigationLearningRoute.Count; i++)
            {
                if (navigationLearningReported[i]) continue;
                RecordDecisionOutcome(navigationLearningRoute[i], outcome);
                navigationLearningReported[i] = true;
            }
            navigationLearningRoute = null;
            navigationLearningReported = null;
        }

        void DiscardPendingDecisionLearning()
        {
            DiscardNavigationLearningRoute(DecisionLearningOutcome.Interrupted);
            if (combatLearningPendingFeatures != null)
                RecordDecisionOutcome(combatLearningPendingFeatures, DecisionLearningOutcome.NotExecuted);
            combatLearningPendingFeatures = null;
            combatLearningPendingTargetId = 0L;
            combatLearningPendingAction = DecisionLearningAction.Other;
            foreach (PendingBowAimShot pendingShot in pendingBowAimShots.Values)
                RecordDecisionOutcome(pendingShot.Features, DecisionLearningOutcome.Interrupted);
            pendingBowAimShots.Clear();
            if (combatRetreatLearningPendingFeatures != null)
                RecordDecisionOutcome(combatRetreatLearningPendingFeatures,
                    DecisionLearningOutcome.Interrupted);
            combatRetreatLearningPendingFeatures = null;
            lastCombatLearningOutcomeMs = 0L;
            lastCombatLearningOutcomeTargetId = 0L;
            lastCombatLearningOutcomeAction = DecisionLearningAction.Other;
            lastCombatLearningOutcome = DecisionLearningOutcome.Unresolved;
            if (harvestLearningPendingFeatures != null)
                RecordDecisionOutcome(harvestLearningPendingFeatures,
                    DecisionLearningOutcome.NotExecuted);
            harvestLearningPendingFeatures = null;
            harvestLearningPendingTarget = null;

            // ResetAll, despido o cambio de sesión no convierten una decisión de
            // supervivencia incompleta en éxito/fallo. Las muestras se conservan solo
            // como interrupciones, evitando observaciones colgadas o etiquetas falsas.
            if (survivalLearningObservations != null)
            {
                foreach (var pending in survivalLearningObservations)
                    RecordDecisionOutcome(pending.Value.Features, DecisionLearningOutcome.Interrupted);
                survivalLearningObservations.Clear();
            }
        }

        void ReportNavigationLearningSuccess()
        {
            if (navigationLearningRoute == null || navigationLearningReported == null) return;
            for (int i = 0; i < navigationLearningRoute.Count; i++)
            {
                if (navigationLearningReported[i]) continue;
                RecordDecisionOutcome(navigationLearningRoute[i], DecisionLearningOutcome.Success);
                navigationLearningReported[i] = true;
            }
        }

        float[] BuildCombatLearningFeatures(Entity foe, DecisionLearningAction action,
            double distance, bool lineOfSight)
        {
            GetDecisionWorldContext(entity?.Pos?.XYZ, out int threats, out double nearestThreat,
                out double nearestAlly, out double terrainRisk, out double support,
                out float awarenessCoverage, out float hazardDensity, out float liquidDensity);
            double vertical = foe?.Pos != null && entity?.Pos != null
                ? foe.Pos.Y - entity.Pos.Y : 0d;
            double targetKind = GetLearningEnemyArchetype(foe);
            double closingSpeed = 0d, verticalSpeed = 0d, strafeSpeed = 0d;
            if (foe?.Pos != null && entity?.Pos != null)
            {
                double dx = foe.Pos.X - entity.Pos.X;
                double dz = foe.Pos.Z - entity.Pos.Z;
                double horizontalLength = Math.Sqrt(dx * dx + dz * dz);
                if (horizontalLength > 0.001d)
                {
                    dx /= horizontalLength;
                    dz /= horizontalLength;
                    // Pos.Motion está expresado por frame de 1/60 s; pasar a bloques/s.
                    closingSpeed = -(foe.Pos.Motion.X * dx + foe.Pos.Motion.Z * dz) * 60d;
                    strafeSpeed = Math.Abs(foe.Pos.Motion.X * dz - foe.Pos.Motion.Z * dx) * 60d;
                }
                verticalSpeed = foe.Pos.Motion.Y * 60d;
            }
            float[] features = BuildDecisionFeatures(DecisionLearningDomain.Combat, action,
                distance, vertical, terrainRisk, 0d, threats, nearestThreat,
                lineOfSight, nearestAlly, Math.Max(0d, vertical),
                lineOfSight, support, combatPathCache.Count, targetKind,
                closingSpeed, verticalSpeed, strafeSpeed,
                awarenessCoverage, hazardDensity, liquidDensity, GetOwnHealthFraction(),
                GetTargetHealthFraction(foe), GetOwnHorizontalSpeedFeature(),
                GetTargetSpeedFeature(foe), lineOfSight ? 0.85d : 0.15d);
            ApplyCombatEnvironmentLearningFeatures(features, entity?.Pos?.XYZ, action, lineOfSight);
            ApplyCombatSupervisorLearningFeatures(features);
            return features;
        }

        float[] BuildCombatTargetPriorityFeatures(Entity candidate, Entity competingTarget,
            bool candidateRecentlyAttacked)
        {
            if (candidate?.Pos == null || entity?.Pos == null) return null;
            double distance = entity.Pos.XYZ.DistanceTo(candidate.Pos.XYZ);
            float[] features = BuildCombatLearningFeatures(candidate,
                DecisionLearningAction.CombatTargetPriority, distance,
                HasMeleeLineOfSightFrom(entity.Pos.XYZ, candidate));
            if (features == null) return null;

            double competingDistance = competingTarget?.Pos != null
                ? entity.Pos.XYZ.DistanceTo(competingTarget.Pos.XYZ) : 32d;
            float impactDamage = candidateRecentlyAttacked
                ? (comp?.GetRecentCombatAttackerDamage(candidate) ?? 0f)
                : (comp?.GetRecentCombatAttackerDamage(competingTarget) ?? 0f);
            // Para esta acción, los slots que en la plantilla general describen hueco
            // y fallos de ruta codifican el contexto de selección: separación respecto
            // al rival y daño reciente observado. El resto conserva salud, altura,
            // densidad de amenazas, arquetipo y movimiento del enemigo.
            features[24] = NormalizeLearning(competingDistance / 32d);
            features[32] = NormalizeLearning(impactDamage / 40d);
            features[44] = candidateRecentlyAttacked ? 1f : 0.20f;
            return features;
        }

        void RecordCombatTargetPriorityOutcome(Entity selectedAttacker, Entity previousFocus)
        {
            if (selectedAttacker == null || previousFocus == null
                || selectedAttacker.EntityId == previousFocus.EntityId) return;
            bool selectedWasRecentAttacker = comp?.IsRecentCombatAttacker(selectedAttacker) == true;
            bool previousWasRecentAttacker = comp?.IsRecentCombatAttacker(previousFocus) == true;
            float[] attackerFeatures = BuildCombatTargetPriorityFeatures(
                selectedAttacker, previousFocus, selectedWasRecentAttacker);
            float[] previousFeatures = BuildCombatTargetPriorityFeatures(
                previousFocus, selectedAttacker, previousWasRecentAttacker);

            // Este método solo se invoca cuando el selector rompe el foco para atender
            // a un atacante que acaba de causar daño y está dentro del radio inmediato.
            // Es una decisión de prioridad defensiva observada, no una predicción de
            // muerte/daño: el atacante reciente es la elección preferida y el foco que
            // se pospone es la alternativa de menor urgencia en el mismo contexto.
            // Antes ambos ejemplos se guardaban como Unresolved/NotExecuted; por ello
            // la acción Target acumulaba historial, pero jamás alcanzaba muestras para
            // que la red pudiera evaluar la prioridad entre atacantes.
            RecordDecisionOutcome(attackerFeatures, DecisionLearningOutcome.Success);
            RecordDecisionOutcome(previousFeatures, DecisionLearningOutcome.DecisionFailure, 0.30f);
        }

        void RecordCombatTargetPriorityOutcomeOnce(Entity selectedAttacker, Entity previousFocus)
        {
            if (selectedAttacker == null || previousFocus == null
                || selectedAttacker.EntityId == previousFocus.EntityId) return;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (lastCombatPriorityOutcomeAttackerId == selectedAttacker.EntityId
                && lastCombatPriorityOutcomeCompetitorId == previousFocus.EntityId
                && now - lastCombatPriorityOutcomeMs < 10000L) return;
            lastCombatPriorityOutcomeAttackerId = selectedAttacker.EntityId;
            lastCombatPriorityOutcomeCompetitorId = previousFocus.EntityId;
            lastCombatPriorityOutcomeMs = now;
            RecordCombatTargetPriorityOutcome(selectedAttacker, previousFocus);
        }

        double GetCombatTargetPriorityPenalty(Entity candidate, Entity competingTarget)
        {
            if (candidate == null || !HasDecisionLearningExperience(
                DecisionLearningDomain.Combat, DecisionLearningAction.CombatTargetPriority)) return 0d;
            bool candidateRecentlyAttacked = comp?.IsRecentCombatAttacker(candidate) == true;
            bool competitorRecentlyAttacked = comp?.IsRecentCombatAttacker(competingTarget) == true;
            // El modelo se entrenó con pares donde al menos un rival produjo daño
            // reciente. No extrapolar esa etiqueta a dos enemigos sin ese contexto:
            // ante amenazas ordinarias conserva el selector táctico determinista.
            if (!candidateRecentlyAttacked && !competitorRecentlyAttacked) return 0d;
            float[] features = BuildCombatTargetPriorityFeatures(candidate, competingTarget,
                candidateRecentlyAttacked);
            // La red solo desempata entre atacantes ya validados como hostiles recientes;
            // su influencia está acotada para no desplazar una amenaza claramente más urgente.
            return features == null ? 0d : GetLearnedRiskPenalty(features, 1.25d);
        }

        float[] BuildCombatPositionLearningFeatures(Entity foe, DecisionLearningAction action,
            Vec3d position, double distance, bool lineOfSight)
        {
            if (foe?.Pos == null || position == null) return null;
            GetDecisionWorldContext(position, out int threats, out double nearestThreat,
                out double nearestAlly, out double terrainRisk, out double support,
                out float awarenessCoverage, out float hazardDensity, out float liquidDensity);
            double vertical = foe.Pos.Y - position.Y;
            if (action == DecisionLearningAction.Bow
                || action == DecisionLearningAction.CombatBowAim
                || action == DecisionLearningAction.CombatStoneAim)
                lineOfSight = HasClearShotFrom(position, foe);
            double targetKind = GetLearningEnemyArchetype(foe);
            double closingSpeed = 0d, verticalSpeed = 0d, strafeSpeed = 0d;
            double dx = foe.Pos.X - position.X;
            double dz = foe.Pos.Z - position.Z;
            double horizontalLength = Math.Sqrt(dx * dx + dz * dz);
            if (horizontalLength > 0.001d)
            {
                dx /= horizontalLength;
                dz /= horizontalLength;
                closingSpeed = -(foe.Pos.Motion.X * dx + foe.Pos.Motion.Z * dz) * 60d;
                strafeSpeed = Math.Abs(foe.Pos.Motion.X * dz - foe.Pos.Motion.Z * dx) * 60d;
            }
            verticalSpeed = foe.Pos.Motion.Y * 60d;
            float[] features = BuildDecisionFeatures(DecisionLearningDomain.Combat, action,
                distance, vertical, terrainRisk, 0d, threats, nearestThreat,
                lineOfSight, nearestAlly, Math.Max(0d, position.Y - entity.Pos.Y),
                false, support, combatPathCache.Count, targetKind,
                closingSpeed, verticalSpeed, strafeSpeed,
                awarenessCoverage, hazardDensity, liquidDensity, GetOwnHealthFraction(),
                GetTargetHealthFraction(foe), GetOwnHorizontalSpeedFeature(),
                GetTargetSpeedFeature(foe),
                (action == DecisionLearningAction.Bow || action == DecisionLearningAction.CombatBowAim
                    || action == DecisionLearningAction.CombatStoneAim)
                    ? (lineOfSight ? 0.95d : 0.05d)
                    : (lineOfSight ? 0.85d : 0.15d), position);
            ApplyCombatEnvironmentLearningFeatures(features, position, action, lineOfSight);
            ApplyCombatSupervisorLearningFeatures(features);
            return features;
        }

        void ApplyCombatSupervisorLearningFeatures(float[] features)
        {
            if (features == null || features.Length < DecisionLearningFeatureCount) return;

            // Los inventarios no se recorren por cada posición candidata de A*. El estado
            // de equipo se refresca como máximo una vez por segundo; la racha de flechas,
            // que sí cambia por proyectil, permanece actual en cada vector de combate.
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (combatSupervisorConsecutiveBowMisses > 0
                && combatSupervisorLastBowMissMs >= 0L
                && (now < combatSupervisorLastBowMissMs
                    || now - combatSupervisorLastBowMissMs > 45000L))
            {
                combatSupervisorConsecutiveBowMisses = 0;
                combatSupervisorLastBowMissMs = -1L;
            }
            if (combatSupervisorEquipmentRefreshAtMs < 0L
                || now >= combatSupervisorEquipmentRefreshAtMs)
            {
                ItemStack bow = FindBowSlot()?.Itemstack;
                ItemStack melee = FindWeaponSlot()?.Itemstack;
                InventoryGeneric inventory = comp?.GearInventory;
                int compatibleArrows = 0;
                if (bow != null && inventory != null)
                {
                    for (int i = 0; i < inventory.Count; i++)
                    {
                        ItemStack stack = inventory[i]?.Itemstack;
                        if (stack == null || stack.StackSize <= 0
                            || !CompanionGear.IsArrowItem(stack)
                            || !CompanionGear.AmmoFits(bow, stack)) continue;
                        compatibleArrows = Math.Min(256, compatibleArrows + stack.StackSize);
                    }
                }
                combatSupervisorArrowStockFeature = NormalizeLearning(compatibleArrows / 64d);
                combatSupervisorBowDurabilityFeature = GetLearningDurabilityFraction(bow);
                combatSupervisorMeleeDurabilityFeature = GetLearningDurabilityFraction(melee);
                combatSupervisorEquipmentRefreshAtMs = now + 1000L;
            }

            features[55] = combatSupervisorArrowStockFeature;
            features[56] = combatSupervisorBowDurabilityFeature;
            features[57] = combatSupervisorMeleeDurabilityFeature;
            features[58] = NormalizeLearning(combatSupervisorConsecutiveBowMisses / 5d);
        }

        float GetLearningDurabilityFraction(ItemStack stack)
        {
            if (stack?.Collectible == null) return 0f;
            try
            {
                int maximum = stack.Collectible.GetMaxDurability(stack);
                if (maximum <= 0) return 1f;
                int remaining = Math.Max(0, stack.Collectible.GetRemainingDurability(stack));
                return NormalizeLearning(remaining / (double)maximum);
            }
            catch
            {
                // Un objeto modificado que no expone durabilidad no se declara roto.
                return 1f;
            }
        }

        void RememberCombatSupervisorTarget(Entity target)
        {
            long targetId = target?.EntityId ?? 0L;
            if (targetId == 0L) return;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            bool newTarget = targetId != combatSupervisorTargetId;
            bool staleEngagement = !newTarget && combatSupervisorLastTargetSeenMs >= 0L
                && (now < combatSupervisorLastTargetSeenMs
                    || now - combatSupervisorLastTargetSeenMs > 45000L);
            if (newTarget || staleEngagement)
            {
                combatSupervisorEngagementGeneration++;
                combatSupervisorConsecutiveBowMisses = 0;
                combatSupervisorLastBowMissMs = -1L;
                combatSupervisorLastProcessedBowShotMs = -1L;
                combatSupervisorTargetId = targetId;
            }
            combatSupervisorLastTargetSeenMs = now;
        }

        void ResetCombatSupervisorState()
        {
            if (combatSupervisorTargetId != 0L)
                combatSupervisorEngagementGeneration++;
            combatSupervisorTargetId = 0L;
            combatSupervisorLastTargetSeenMs = -1L;
            combatSupervisorConsecutiveBowMisses = 0;
            combatSupervisorLastBowMissMs = -1L;
            combatSupervisorLastProcessedBowShotMs = -1L;
        }


        void RecordCombatSupervisorBowAimOutcome(long targetId, long launchedAtMs,
            long supervisorGeneration, DecisionLearningOutcome outcome)
        {
            if (targetId == 0L || targetId != combatSupervisorTargetId
                || supervisorGeneration != combatSupervisorEngagementGeneration) return;
            // Los proyectiles pueden terminar fuera de orden. Procesar cada resultado en
            // orden de lanzamiento evita que una flecha antigua que impacte tarde borre o
            // aumente una racha que ya fue actualizada por un disparo posterior.
            if (launchedAtMs < combatSupervisorLastProcessedBowShotMs) return;
            if (outcome != DecisionLearningOutcome.Success
                && outcome != DecisionLearningOutcome.ExecutionFailure
                && outcome != DecisionLearningOutcome.WorldBlocked) return;
            combatSupervisorLastProcessedBowShotMs = launchedAtMs;

            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            // Una flecha que termina mucho después de perder el encuentro puede seguir
            // entrenando BowAim, pero ya no debe modificar la decisión táctica actual.
            if (now < launchedAtMs || now - launchedAtMs > 45000L) return;
            if (outcome == DecisionLearningOutcome.Success)
            {
                combatSupervisorConsecutiveBowMisses = 0;
                combatSupervisorLastBowMissMs = -1L;
                return;
            }

            if (combatSupervisorLastBowMissMs >= 0L
                && now >= combatSupervisorLastBowMissMs
                && now - combatSupervisorLastBowMissMs > 45000L)
                combatSupervisorConsecutiveBowMisses = 0;
            combatSupervisorConsecutiveBowMisses = Math.Min(6,
                combatSupervisorConsecutiveBowMisses + 1);
            combatSupervisorLastBowMissMs = now;
            LogCd("combat-supervisor-bow-ineffective-" + targetId, 5f,
                "supervisor: resultado de flecha confirmado sin impacto útil; fallos consecutivos atribuibles="
                + combatSupervisorConsecutiveBowMisses);
        }

        float GetOwnHealthFraction()
        {
            EntityBehaviorHealth health = entity?.GetBehavior<EntityBehaviorHealth>();
            return health != null && health.MaxHealth > 0f
                ? NormalizeLearning(health.Health / health.MaxHealth) : 1f;
        }

        float GetTargetHealthFraction(Entity target)
        {
            EntityBehaviorHealth health = target?.GetBehavior<EntityBehaviorHealth>();
            return health != null && health.MaxHealth > 0f
                ? NormalizeLearning(health.Health / health.MaxHealth) : 0.5f;
        }

        float GetOwnHorizontalSpeedFeature()
        {
            if (entity?.Pos == null) return 0f;
            return (float)(Math.Sqrt(entity.Pos.Motion.X * entity.Pos.Motion.X
                + entity.Pos.Motion.Z * entity.Pos.Motion.Z) * 60d);
        }

        float GetTargetSpeedFeature(Entity target)
        {
            if (target?.Pos == null) return 0f;
            return (float)(Math.Sqrt(target.Pos.Motion.X * target.Pos.Motion.X
                + target.Pos.Motion.Z * target.Pos.Motion.Z) * 60d);
        }

        double GetLearningEnemyArchetype(Entity foe)
        {
            string code = foe?.Code?.Path?.ToLowerInvariant() ?? string.Empty;
            if (foe == null) return 0d;
            if (IsFlyingCombatTarget(foe)) return 3d;
            if (code.Contains("bow") || code.Contains("archer")) return 4d;
            if (code.Contains("drifter")) return 1d;
            if (code.Contains("locust")) return 5d;
            if (code.Contains("spider")) return 6d;
            if (code.Contains("shiver")) return 7d;
            if (code.Contains("wolf") || code.Contains("bear")) return 8d;
            if (code.Contains("humanoid")) return 2d;
            return 9d;
        }

        void SetCombatLearningPending(Entity foe, DecisionLearningAction action,
            double distance, bool lineOfSight)
        {
            long nextTargetId = foe?.EntityId ?? 0L;
            // Si la evaluación anterior se reemplaza antes de ejecutar el ataque, se
            // conserva como no ejecutada; no se convierte en un falso fallo.
            if (combatLearningPendingFeatures != null
                && (combatLearningPendingTargetId != nextTargetId
                    || combatLearningPendingAction != action))
                RecordDecisionOutcome(combatLearningPendingFeatures, DecisionLearningOutcome.NotExecuted);
            combatLearningPendingFeatures = BuildCombatLearningFeatures(foe, action, distance, lineOfSight);
            combatLearningPendingTargetId = nextTargetId;
            combatLearningPendingAction = action;
        }

        void RecordCombatLearningOutcome(DecisionLearningOutcome outcome, Entity target = null)
        {
            if (combatLearningPendingFeatures == null) return;
            if (target != null && combatLearningPendingTargetId != 0L
                && target.EntityId != combatLearningPendingTargetId) return;

            long targetId = combatLearningPendingTargetId;
            DecisionLearningAction action = combatLearningPendingAction;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            // Un obstáculo puede mantener al NPC intentando atacar durante cientos de
            // ticks. No convertir cada tick bloqueado en una nueva experiencia idéntica:
            // exigir una ventana entre fallos del mismo objetivo y acción.
            // El vector común sitúa lineOfSight en el índice 27; el 26 describe
            // distancia a la amenaza más cercana. Usar el índice correcto evita que
            // los bloqueos geométricos entren con una ventana de deduplicación corta.
            bool blockedByLineOfSight = combatLearningPendingFeatures.Length > 27
                && combatLearningPendingFeatures[27] < 0.5f;
            long duplicateWindowMs = blockedByLineOfSight ? 6000L : 1500L;
            // Repetir el mismo resultado de una misma acción/objetivo dentro de la
            // ventana no añade evidencia nueva. Los bloqueos y rutas ausentes se
            // deduplican por categoría; solo las causas ambientales de acciones de
            // combate se entrenan de forma contextual (el resto sigue siendo telemetría).
            // Un resultado distinto rompe la secuencia de duplicados.
            bool deduplicableOutcome = outcome == DecisionLearningOutcome.DecisionFailure
                || outcome == DecisionLearningOutcome.ExecutionFailure
                || outcome == DecisionLearningOutcome.WorldBlocked
                || outcome == DecisionLearningOutcome.PathUnavailable
                || outcome == DecisionLearningOutcome.LegacyFailure;
            bool duplicateOutcome = deduplicableOutcome && outcome == lastCombatLearningOutcome
                && targetId != 0L && targetId == lastCombatLearningOutcomeTargetId
                && action == lastCombatLearningOutcomeAction
                && now >= lastCombatLearningOutcomeMs
                && now - lastCombatLearningOutcomeMs < duplicateWindowMs;
            if (!duplicateOutcome)
            {
                RecordDecisionOutcome(combatLearningPendingFeatures, outcome,
                    outcome == DecisionLearningOutcome.DecisionFailure ? 0.55f : 0.35f);
                lastCombatLearningOutcomeMs = now;
                lastCombatLearningOutcomeTargetId = targetId;
                lastCombatLearningOutcomeAction = action;
                lastCombatLearningOutcome = outcome;
            }
            combatLearningPendingFeatures = null;
            combatLearningPendingTargetId = 0L;
            combatLearningPendingAction = DecisionLearningAction.Other;
        }

        float[] BuildBowAimLearningFeatures(Entity target, Vec3d origin, double distance,
            bool lineOfSight, ItemStack bowStack, ItemStack arrowStack, bool stoneProjectile = false)
        {
            DecisionLearningAction aimAction = stoneProjectile
                ? DecisionLearningAction.CombatStoneAim
                : DecisionLearningAction.CombatBowAim;
            float[] features = BuildCombatPositionLearningFeatures(target,
                aimAction, origin, distance, lineOfSight);
            if (features == null) return null;

            // Distancia logísticamente acotada, sin un alcance máximo artificial.
            // Conserva resolución a corta/media distancia y diferencia contextos lejanos.
            double safeDistance = Math.Max(0d, distance);
            features[21] = NormalizeLearning(safeDistance / (safeDistance + 24d));
            features[24] = stoneProjectile ? 0f
                : NormalizeLearning(CompanionCompat.BowDamageTier(bowStack?.Collectible) / 4d);
            // La roca vanilla recibe su daño contundente desde CollectibleBehaviorThrowable,
            // no necesariamente desde atributos del collectible. Codificar el punto
            // documentado para que el modelo no la confunda con un proyectil sin daño.
            features[28] = stoneProjectile ? NormalizeLearning(1d / 12d)
                : NormalizeLearning(CompanionCompat.ProjectileDamage(arrowStack?.Collectible) / 12d);
            features[31] = stoneProjectile ? 1f
                : NormalizeLearning(1d - CompanionCompat.ArrowBreakChance(arrowStack));
            if (stoneProjectile)
            {
                // La racha de fallos del supervisor solo describe el comportamiento del arco;
                // no debe degradar ni sesgar la puntería de piedras.
                features[58] = 0f;
            }
            // BuildCombatPositionLearningFeatures ya codifica línea de tiro y modula
            // la calidad por el espacio de maniobra; no sobrescribir ese contexto aquí.
            return features;
        }

        double GetLearnedBowAngularSpread(float[] features, out float confidence, out float expectedRisk,
            double initialSpread = 0.035d)
        {
            confidence = 0f;
            expectedRisk = 0.5f;
            // Arco y piedra comparten el aprendizaje de puntería, pero la piedra comienza
            // con un cono más amplio y nunca hereda precisión de flechas por defecto.
            initialSpread = Math.Max(0.008d, Math.Min(0.20d, initialSpread));
            if (features == null
                || !TryPredictDecisionRisk(features, out expectedRisk, out confidence))
                return initialSpread;

            confidence = Math.Max(0f, Math.Min(1f, confidence));
            double risk = Math.Max(0d, Math.Min(1d, expectedRisk));
            // El aprendizaje solo puede mejorar la precisión: una predicción de riesgo
            // alto mantiene la dispersión inicial, nunca la aumenta por encima de ella.
            // Más impactos atribuibles y una predicción de menor riesgo reducen el cono.
            double learnedReliability = (1d - risk) * confidence;
            double spread = initialSpread * (1d - 0.75d * learnedReliability);
            spread = Math.Max(0.008d, Math.Min(initialSpread, spread));
            // La predicción BowAim se aplicaba a la dispersión, pero no se reflejaba en
            // los contadores del dominio Combat. Eso dejaba d1[pred=0] aunque la red sí
            // estuviera influyendo en el tiro. Contabilizar aquí solo la inferencia usada.
            GetDecisionLearning()?.NotePrediction(features,
                Math.Max(0d, initialSpread - spread));
            return spread;
        }

        void RegisterPendingBowAimShot(Entity projectile, Entity target, float[] features, double flightTicks,
            bool isBow = true)
        {
            if (projectile == null || target == null || features == null || sapi?.World == null) return;
            long id = projectile.EntityId;
            if (id == 0L) return;

            // La observación permanece abierta hasta el tiempo de vuelo calculado + margen.
            // No se convierte una demora de un tiro lejano en un fallo prematuro.
            double flightMs = Math.Max(0d, flightTicks) / 60d * 1000d;
            long timeoutMs = Math.Max(5000L, (long)Math.Ceiling(flightMs + 2500d));

            if (pendingBowAimShots.Count >= 32)
            {
                long oldestId = 0L;
                long oldestDeadline = long.MaxValue;
                foreach (KeyValuePair<long, PendingBowAimShot> entry in pendingBowAimShots)
                    if (entry.Value.DeadlineMs < oldestDeadline)
                    { oldestDeadline = entry.Value.DeadlineMs; oldestId = entry.Key; }
                if (oldestId != 0L
                    && pendingBowAimShots.TryGetValue(oldestId, out PendingBowAimShot oldest))
                {
                    RecordDecisionOutcome(oldest.Features, DecisionLearningOutcome.Unresolved);
                    pendingBowAimShots.Remove(oldestId);
                }
            }

            long launchedAtMs = sapi.World.ElapsedMilliseconds;
            pendingBowAimShots[id] = new PendingBowAimShot
            {
                Projectile = projectile,
                Target = target,
                TargetEntityId = target.EntityId,
                DeadlineMs = launchedAtMs + timeoutMs,
                LaunchedAtMs = launchedAtMs,
                SupervisorGeneration = combatSupervisorEngagementGeneration,
                IsBow = isBow,
                Features = (float[])features.Clone()
            };
        }

        internal void RegisterRangedProjectileImpact(Entity projectile, Entity hitTarget)
        {
            if (projectile == null || hitTarget == null || sapi?.World == null) return;
            if (!pendingBowAimShots.TryGetValue(projectile.EntityId, out PendingBowAimShot observation)) return;

            DecisionLearningOutcome outcome = hitTarget.EntityId == observation.TargetEntityId
                ? DecisionLearningOutcome.Success : DecisionLearningOutcome.ExecutionFailure;
            RecordDecisionOutcome(observation.Features, outcome,
                outcome == DecisionLearningOutcome.Success ? 0f : 0.45f);
            if (observation.IsBow)
                RecordCombatSupervisorBowAimOutcome(observation.TargetEntityId,
                    observation.LaunchedAtMs, observation.SupervisorGeneration, outcome);
            pendingBowAimShots.Remove(projectile.EntityId);
            LogCd("ranged-aim-attributed-" + projectile.EntityId, 1f,
                outcome == DecisionLearningOutcome.Success
                    ? "puntería: impacto confirmado de mi proyectil contra el objetivo previsto"
                    : "puntería: mi proyectil impactó otra entidad; fallo atribuible al contexto de tiro");
        }

        void TickPendingBowAimShots()
        {
            if (pendingBowAimShots.Count == 0 || sapi?.World == null) return;
            long now = sapi.World.ElapsedMilliseconds;
            List<long> completed = null;
            foreach (KeyValuePair<long, PendingBowAimShot> entry in pendingBowAimShots)
            {
                PendingBowAimShot observation = entry.Value;
                Entity target = observation.Target;
                IProjectile projectile = observation.Projectile as IProjectile;
                DecisionLearningOutcome? outcome = null;

                if (target == null || !target.Alive)
                    outcome = DecisionLearningOutcome.TargetInvalidated;
                else if (projectile != null && projectile.Stuck && !projectile.EntityHit)
                    outcome = DecisionLearningOutcome.WorldBlocked;
                else if (now >= observation.DeadlineMs)
                {
                    // EntityHit sin callback OnHurt, o la desaparición de la referencia
                    // del proyectil, no permiten atribuir con certeza un fallo de puntería.
                    // Solo un proyectil todavía observable que agotó su tiempo sin impacto
                    // de entidad cuenta como fallo ejecutado.
                    outcome = projectile == null || projectile.EntityHit
                        ? DecisionLearningOutcome.Unresolved
                        : DecisionLearningOutcome.ExecutionFailure;
                }

                if (!outcome.HasValue) continue;
                RecordDecisionOutcome(observation.Features, outcome.Value,
                    outcome.Value == DecisionLearningOutcome.ExecutionFailure ? 0.45f : 0.35f);
                if (observation.IsBow)
                    RecordCombatSupervisorBowAimOutcome(observation.TargetEntityId,
                        observation.LaunchedAtMs, observation.SupervisorGeneration, outcome.Value);
                if (completed == null) completed = new List<long>();
                completed.Add(entry.Key);
            }
            if (completed != null)
                foreach (long id in completed) pendingBowAimShots.Remove(id);
        }

        float[] BuildFleeLearningFeatures(Entity foe, Vec3d destination, bool navigationPrepared = false)
        {
            if (foe == null || entity?.Pos == null || destination == null) return null;
            if (!navigationPrepared) PrepNav();
            float[] features = BuildCombatLearningFeatures(foe, DecisionLearningAction.Flee,
                entity.Pos.XYZ.DistanceTo(foe.Pos.XYZ), HasMeleeLineOfSightFrom(entity.Pos.XYZ, foe));
            double destinationDistance = entity.Pos.XYZ.DistanceTo(destination);
            features[24] = NormalizeLearning(destinationDistance / 32d);
            features[29] = NormalizeLearning(Math.Max(0d, destination.Y - entity.Pos.Y) / 10d);
            TerrainSample destinationTerrain = InspectTerrain((int)Math.Floor(destination.X),
                (int)Math.Floor(destination.Y), (int)Math.Floor(destination.Z));
            features[23] = NormalizeLearning(destinationTerrain.EdgeRisk
                + (destinationTerrain.Liquid ? 0.55d : 0d)
                + (!destinationTerrain.Supported ? 0.35d : 0d));
            features[31] = destinationTerrain.Supported ? 0.85f : 0.15f;
            GetDecisionEdgeAwareness((int)Math.Floor(destination.X),
                (int)Math.Floor(destination.Y), (int)Math.Floor(destination.Z),
                out float destinationCoverage, out float destinationHazards,
                out float destinationLiquids);
            features[37] = destinationCoverage;
            features[38] = destinationHazards;
            features[39] = destinationLiquids;
            // Todas las señales del vector describen el destino evaluado, no mezclan
            // la seguridad del lugar de llegada con la percepción del punto de partida.
            ApplyWorldAwarenessLearningFeatures(features, destination);
            return features;
        }

        void SetCombatRetreatLearningPending(float[] features)
        {
            if (combatRetreatLearningPendingFeatures != null)
            {
                // Una nueva ruta sustituye la anterior antes de verificar su llegada.
                RecordDecisionOutcome(combatRetreatLearningPendingFeatures,
                    DecisionLearningOutcome.Interrupted);
            }
            combatRetreatLearningPendingFeatures = features;
        }

        void RecordCombatRetreatLearningOutcome(DecisionLearningOutcome outcome)
        {
            if (combatRetreatLearningPendingFeatures == null) return;
            RecordDecisionOutcome(combatRetreatLearningPendingFeatures, outcome);
            combatRetreatLearningPendingFeatures = null;
        }

        void ClearCombatRetreatLearningPending()
        {
            if (combatRetreatLearningPendingFeatures != null)
                RecordDecisionOutcome(combatRetreatLearningPendingFeatures,
                    DecisionLearningOutcome.Interrupted);
            combatRetreatLearningPendingFeatures = null;
        }

        float[] BuildHarvestLearningFeatures(PlantWorkKind kind, BlockPos target,
            bool navigationPrepared = false)
        {
            if (target == null || entity?.Pos == null) return null;
            Vec3d targetPos = new Vec3d(target.X + 0.5, target.Y + 0.5, target.Z + 0.5);
            GetDecisionWorldContext(targetPos, out int threats, out double nearestThreat,
                out double nearestAlly, out double terrainRisk, out double support,
                out float awarenessCoverage, out float hazardDensity, out float liquidDensity);
            DecisionLearningAction action = DecisionLearningAction.HarvestGrass;
            double targetKind = 5d;
            double vertical = targetPos.Y - entity.Pos.Y;
            if (!navigationPrepared) PrepNav();
            TerrainSample sample = InspectTerrain(target.X, target.Y, target.Z);
            terrainRisk = Math.Min(1d, terrainRisk * 0.6d + sample.EdgeRisk * 0.4d
                + (sample.Liquid ? 0.35d : 0d) + (!sample.Supported ? 0.20d : 0d));
            support = sample.Supported ? Math.Max(support, 0.8d) : Math.Min(support, 0.25d);
            FillDecisionFeatures(harvestDecisionScratchFeatures, DecisionLearningDomain.Harvest, action,
                entity.Pos.XYZ.DistanceTo(targetPos), vertical, terrainRisk,
                0d, threats, nearestThreat, false, nearestAlly, Math.Max(0d, vertical),
                false, support,
                plantWorkRetries, targetKind,
                0d, 0d, 0d, awarenessCoverage, hazardDensity,
                liquidDensity, GetOwnHealthFraction(), 0.5d,
                GetOwnHorizontalSpeedFeature(), 0d,
                sample.Supported ? 0.85d : 0.15d, targetPos);
            return harvestDecisionScratchFeatures;
        }

        double ScoreHarvestTarget(PlantWorkKind kind, BlockPos target, bool navigationPrepared = false)
        {
            if (target == null || entity?.Pos == null) return double.MaxValue;
            Vec3d center = new Vec3d(target.X + 0.5, target.Y + 0.5, target.Z + 0.5);
            double baseCost = entity.Pos.XYZ.SquareDistanceTo(center.X, center.Y, center.Z);
            DecisionLearningAction action = DecisionLearningAction.HarvestGrass;
            if (!HasDecisionLearningExperience(DecisionLearningDomain.Harvest, action)) return baseCost;
            float[] features = BuildHarvestLearningFeatures(kind, target, navigationPrepared);
            // El aprendizaje solo desempata candidatos ya validados por World Awareness;
            // no permite seleccionar bloques desconocidos o no aptos.
            return baseCost + GetLearnedRiskPenalty(features, 5d) * 4d;
        }

        void SetHarvestLearningTarget(PlantWorkKind kind, BlockPos target)
        {
            if (harvestLearningPendingFeatures != null)
                RecordDecisionOutcome(harvestLearningPendingFeatures,
                    harvestLearningPendingTarget != null && target != null
                        && !harvestLearningPendingTarget.Equals(target)
                        ? DecisionLearningOutcome.TargetInvalidated : DecisionLearningOutcome.NotExecuted);
            harvestLearningPendingTarget = target?.Copy();
            float[] features = BuildHarvestLearningFeatures(kind, target);
            harvestLearningPendingFeatures = features == null ? null : (float[])features.Clone();
        }

        void RecordHarvestLearningOutcome(BlockPos target, DecisionLearningOutcome outcome)
        {
            if (harvestLearningPendingFeatures == null) return;
            if (target != null && harvestLearningPendingTarget != null
                && !harvestLearningPendingTarget.Equals(target))
            {
                RecordDecisionOutcome(harvestLearningPendingFeatures, DecisionLearningOutcome.TargetInvalidated);
                harvestLearningPendingFeatures = null;
                harvestLearningPendingTarget = null;
                return;
            }
            RecordDecisionOutcome(harvestLearningPendingFeatures, outcome,
                outcome == DecisionLearningOutcome.DecisionFailure ? 0.55f : 0.35f);
            if (outcome == DecisionLearningOutcome.Success)
                NoteCoordinatorTerrainOutcome(true, target);
            else if (outcome == DecisionLearningOutcome.DecisionFailure
                || outcome == DecisionLearningOutcome.ExecutionFailure)
                NoteCoordinatorTerrainOutcome(false, target);
            harvestLearningPendingFeatures = null;
            harvestLearningPendingTarget = null;
        }
    }
}
