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
        const int DecisionLearningFeatureCount = 55;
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
        bool combatLearningPendingUsesApproach;
        long combatLearningPendingTargetId;
        DecisionLearningAction combatLearningPendingAction = DecisionLearningAction.Other;
        long lastCombatLearningOutcomeMs;
        long lastCombatLearningOutcomeTargetId;
        DecisionLearningAction lastCombatLearningOutcomeAction = DecisionLearningAction.Other;
        DecisionLearningOutcome lastCombatLearningOutcome = DecisionLearningOutcome.Unresolved;

        sealed class PendingBowAimShot
        {
            public Entity Projectile;
            public Entity Target;
            public long TargetEntityId;
            public long LaunchTimeMs;
            public long ExpectedFlightMs;
            public bool ClearShotAtLaunch;
            public long DeadlineMs;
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
            double actionQuality = 0.5d)
        {
            var features = new float[DecisionLearningFeatureCount];
            FillDecisionFeatures(features, domain, action, distance, verticalDelta, terrainRisk,
                gapWidth, threatCount, threatDistance, lineOfSight, allySpacing, heightGain,
                pathConfirmed, supportConfidence, recentFailures, targetKind,
                targetClosingSpeed, targetVerticalSpeed, targetStrafeSpeed,
                awarenessCoverage, hazardDensity, liquidDensity, ownHealth,
                targetHealth, ownSpeed, targetSpeed, actionQuality);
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
            double actionQuality = 0.5d)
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
            decisionLearningAgentContext[9] = HasCompatibleBowAndAmmoForLearning(inventory) ? 1f : 0f;
        }

        bool HasCompatibleBowAndAmmoForLearning(InventoryGeneric inventory)
        {
            if (inventory == null) return false;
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
            if (bow == null) return false;

            for (int i = 0; i < CompanionGear.ArrowCount; i++)
            {
                ItemStack arrow = inventory[CompanionGear.ArrowStart + i]?.Itemstack;
                if (CompanionGear.IsArrowItem(arrow) && arrow.StackSize > 0
                    && CompanionGear.AmmoFits(bow, arrow)) return true;
            }
            foreach (ItemSlot slot in ToolCandidates())
            {
                ItemStack arrow = slot?.Itemstack;
                if (CompanionGear.IsArrowItem(arrow) && arrow.StackSize > 0
                    && CompanionGear.AmmoFits(bow, arrow)) return true;
            }
            return false;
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

        // A* puede inspeccionar miles de aristas en una sola búsqueda. La red comparte
        // parámetros con todos los dominios, pero no debe ejecutarse millones de veces
        // dentro del bucle de expansión. Esta caché limita la inferencia a una evaluación
        // representativa por acción de navegación y búsqueda (Walk, Leap, Climb, Door).
        // Los bloqueos, la legalidad, los costes geométricos y TerrainEdgePenalty siguen
        // evaluándose por arista; solo el término neuronal se amortiza por acción.
        sealed class NavigationLearningSearchCache
        {
            public readonly double[] Penalties = new double[4];
            public readonly bool[] Evaluated = new bool[4];
        }

        double GetNavigationSearchRiskPenalty(NavigationLearningSearchCache cache,
            NodeRec from, Edge edge, double maximumPenalty)
        {
            if (cache == null || !HasNavigationLearningForEdge(edge.Kind,
                edge.Surface - from.Surface)) return 0d;

            int actionIndex = edge.Kind == StepKind.Leap ? 1
                : edge.Kind == StepKind.ClimbUp || edge.Kind == StepKind.ClimbDown ? 2
                : edge.Kind == StepKind.Door ? 3 : 0;
            if (cache.Evaluated[actionIndex]) return cache.Penalties[actionIndex];

            // Marcar antes de construir el vector: incluso si la confianza contextual
            // aún no permite predecir, no repetimos el mismo trabajo en cada arista.
            cache.Evaluated[actionIndex] = true;
            float[] features = BuildNavigationEdgeLearningFeatures(from, edge);
            cache.Penalties[actionIndex] = features == null
                ? 0d : GetLearnedRiskPenalty(features, maximumPenalty);
            return cache.Penalties[actionIndex];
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
                pathFailStreak, 0d);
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
                pathFailStreak, 0d);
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
            // Las características se cuantizan igual que las 18 clases de caché:
            // así una predicción reutilizada representa exactamente la misma entrada.
            double vertical = rawVertical > 0.35d ? 1d : rawVertical < -0.35d ? -1d : 0d;
            double sourceDepth = fromDepth <= 1 ? 1d : 2d;
            double destinationDepth = !destinationWater ? 0d : toDepth <= 1 ? 1d : 2d;
            // El mismo contexto de origen se usa durante la búsqueda (antes de moverse)
            // y al preparar la ruta. Así la caché por clase de transición no reutiliza
            // una predicción calculada para una celda ajena a las demás aristas.
            int x = (int)Math.Floor(entity.Pos.X);
            int y = (int)Math.Floor(entity.Pos.Y + 0.001d);
            int z = (int)Math.Floor(entity.Pos.Z);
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
                quality);
            return features;
        }

        double GetWaterTransitionSearchPenalty(NodeRec from, NodeRec to)
        {
            if (from == null || to == null || !from.Water
                || !HasDecisionLearningExperience(DecisionLearningDomain.Navigation,
                    DecisionLearningAction.NavigationWaterTransition)) return 0d;

            int fromDepthBucket = from.WaterDepth <= 1 ? 0 : 1;
            int toDepthBucket = !to.Water ? 0 : to.WaterDepth <= 1 ? 1 : 2;
            int verticalBucket = to.Surface > from.Surface + 0.35d ? 2
                : to.Surface < from.Surface - 0.35d ? 0 : 1;
            int cacheIndex = (fromDepthBucket * 3 + toDepthBucket) * 3 + verticalBucket;
            if (cacheIndex < 0 || cacheIndex >= waterExitLearningPenaltyCache.Length) return 0d;
            if (waterExitLearningPenaltyEvaluated[cacheIndex])
                return waterExitLearningPenaltyCache[cacheIndex];

            Vec3d fromPosition = new Vec3d(from.X + 0.5d, from.Surface, from.Z + 0.5d);
            Vec3d destination = new Vec3d(to.X + 0.5d, to.Surface, to.Z + 0.5d);
            float[] features = BuildWaterTransitionLearningFeatures(fromPosition,
                from.WaterDepth, destination, to.WaterDepth, to.Water,
                !to.Water, waterExitFailureStreak);
            double penalty = features == null ? 0d : GetLearnedRiskPenalty(features, 0.75d);
            waterExitLearningPenaltyCache[cacheIndex] = penalty;
            waterExitLearningPenaltyEvaluated[cacheIndex] = true;
            return penalty;
        }

        void SetNavigationLearningRoute(List<PathStep> steps)
        {
            // Al reemplazar una ruta, conservar como no ejecutados sus pasos pendientes.
            // En un replan, los pasos ya reportados se mantienen intactos.
            DiscardNavigationLearningRoute(DecisionLearningOutcome.NotExecuted);
            navigationLearningRoute = null;
            navigationLearningReported = null;
            if (steps == null || steps.Count == 0 || entity?.Pos == null) return;
            navigationLearningRoute = new List<float[]>(steps.Count);
            navigationLearningReported = new bool[steps.Count];
            Vec3d previous = entity.Pos.XYZ.Clone();
            for (int i = 0; i < steps.Count; i++)
            {
                PathStep step = steps[i];
                if (step.WaterTransition || waterEscapeRouteActive)
                {
                    float[] waterFeatures = BuildWaterTransitionLearningFeatures(
                        step.WaterFromPosition ?? previous, step.WaterFromDepth,
                        step.Target, step.WaterDepth, step.Water,
                        step.WaterShoreExit || !step.Water, waterExitFailureStreak);
                    if (waterFeatures == null)
                        waterFeatures = BuildDecisionFeatures(DecisionLearningDomain.Navigation,
                            DecisionLearningAction.NavigationWaterTransition, 0d, 0d,
                            0.5d, 0d, 0, 24d, false, 1d, 0d, false,
                            0.5d, waterExitFailureStreak, 0d);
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
                    pathFailStreak, 0d);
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
            combatLearningPendingUsesApproach = false;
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
            ApplyCombatEnvironmentLearningFeatures(features, entity?.Pos?.XYZ, action, lineOfSight, foe);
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
            float[] attackerFeatures = BuildCombatTargetPriorityFeatures(
                selectedAttacker, previousFocus, true);
            float[] previousFeatures = BuildCombatTargetPriorityFeatures(
                previousFocus, selectedAttacker, false);
            // La selección de un atacante no confirma todavía que la elección sea buena.
            // El rival anterior ni siquiera fue ejecutado como alternativa en ese contexto.
            // Registrar la procedencia sin convertir una preferencia táctica en éxito/fallo.
            RecordDecisionOutcome(attackerFeatures, DecisionLearningOutcome.Unresolved);
            RecordDecisionOutcome(previousFeatures, DecisionLearningOutcome.NotExecuted);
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
            float[] features = BuildCombatTargetPriorityFeatures(candidate, competingTarget,
                comp?.IsRecentCombatAttacker(candidate) == true);
            return features == null ? 0d : GetLearnedRiskPenalty(features, 3.5d);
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
                || action == DecisionLearningAction.CombatBowAim)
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
                (action == DecisionLearningAction.Bow || action == DecisionLearningAction.CombatBowAim)
                    ? (lineOfSight ? 0.95d : 0.05d)
                    : (lineOfSight ? 0.85d : 0.15d));
            ApplyCombatEnvironmentLearningFeatures(features, position, action, lineOfSight, foe);
            return features;
        }

        double MeasureMeleeApproachRouteDistance(Vec3d origin, Vec3d stand, List<PathStep> route)
        {
            if (origin == null || stand == null) return 0d;
            double directDistance = origin.DistanceTo(stand);
            if (route == null || route.Count == 0) return directDistance;

            double routeDistance = 0d;
            Vec3d previous = origin;
            for (int i = 0; i < route.Count; i++)
            {
                Vec3d waypoint = route[i].Target;
                if (waypoint == null) continue;
                routeDistance += previous.DistanceTo(waypoint);
                previous = waypoint;
            }
            double finalGap = previous.DistanceTo(stand);
            if (finalGap > 0.15d) routeDistance += finalGap;
            return routeDistance > 0.001d ? routeDistance : directDistance;
        }

        float[] BuildMeleeApproachLearningFeatures(Entity foe, Vec3d stand,
            double bodyGap, List<PathStep> route, bool lineOfSight)
        {
            if (foe?.Pos == null || stand == null || entity?.Pos == null) return null;
            double directDistance = entity.Pos.XYZ.DistanceTo(stand);
            double routeDistance = MeasureMeleeApproachRouteDistance(entity.Pos.XYZ, stand, route);
            double detourRatio = routeDistance / Math.Max(0.75d, directDistance);

            // Reutiliza Combat/Melee y las mismas 55 entradas. El slot 21 conserva
            // su significado histórico (distancia stand-enemigo); el 24, que estaba
            // vacío para melee, combina coste de desplazamiento, margen corporal y
            // desvío de A*. No se desplazan slots ni se cambia el formato persistido.
            float[] features = BuildCombatPositionLearningFeatures(foe,
                DecisionLearningAction.Melee, stand, stand.DistanceTo(foe.Pos.XYZ), lineOfSight);
            if (features == null) return null;
            double travelCost = directDistance / 32d;
            double bodyGapDeviation = Math.Abs(bodyGap - 0.95d) / 1.45d;
            double routeDetourExcess = Math.Max(0d, detourRatio - 1d) / 3d;
            features[24] = NormalizeLearning(travelCost * 0.35d
                + bodyGapDeviation * 0.35d + routeDetourExcess * 0.30d);
            // Esta observación solo llega aquí después de que TryStand, LOS y A* hayan
            // confirmado la candidata. El modelo aprende sobre posiciones ejecutables.
            features[27] = lineOfSight ? 1f : 0f;
            features[30] = 1f;
            return features;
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
            double distance, bool lineOfSight, float[] preparedFeatures = null, Vec3d selectedStand = null)
        {
            long nextTargetId = foe?.EntityId ?? 0L;
            bool samePending = combatLearningPendingFeatures != null
                && combatLearningPendingTargetId == nextTargetId
                && combatLearningPendingAction == action;

            bool nextUsesApproach = action == DecisionLearningAction.Melee
                && selectedStand != null && preparedFeatures != null;

            // La caché A* conserva la evaluación exacta del stand confirmado. Mientras
            // siga siendo la misma candidata, mantener el mismo vector hasta el golpe o
            // el fallo real de navegación. No sustituirlo cada tick.
            if (samePending && action == DecisionLearningAction.Melee
                && combatLearningPendingUsesApproach && nextUsesApproach
                && object.ReferenceEquals(combatLearningPendingFeatures, preparedFeatures)) return;

            if (combatLearningPendingFeatures != null && !samePending)
                RecordDecisionOutcome(combatLearningPendingFeatures, DecisionLearningOutcome.NotExecuted);
            else if (combatLearningPendingFeatures != null && samePending
                && action == DecisionLearningAction.Melee
                && (combatLearningPendingUsesApproach || nextUsesApproach))
                RecordDecisionOutcome(combatLearningPendingFeatures, DecisionLearningOutcome.NotExecuted);

            combatLearningPendingFeatures = preparedFeatures
                ?? BuildCombatLearningFeatures(foe, action, distance, lineOfSight);
            combatLearningPendingUsesApproach = nextUsesApproach;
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
            bool blockedByLineOfSight = combatLearningPendingFeatures.Length > 27
                && combatLearningPendingFeatures[27] < 0.5f;
            long duplicateWindowMs = action == DecisionLearningAction.Melee
                && outcome == DecisionLearningOutcome.DecisionFailure ? 10000L
                : blockedByLineOfSight ? 6000L : 1500L;
            // Repetir el mismo resultado de una misma acción/objetivo dentro de la
            // ventana no añade evidencia nueva. Se deduplican también bloqueos y rutas
            // ausentes, pero por su propia categoría: nunca se convierten en fallos
            // entrenables. Un resultado distinto rompe la secuencia de duplicados.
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
            combatLearningPendingUsesApproach = false;
            combatLearningPendingTargetId = 0L;
            combatLearningPendingAction = DecisionLearningAction.Other;
        }

        float[] BuildBowAimLearningFeatures(Entity target, Vec3d shooterFeet, double distance,
            bool lineOfSight, ItemStack bowStack, ItemStack arrowStack)
        {
            // BuildCombatPositionLearningFeatures recibe la posición de los pies y
            // calcula desde allí el origen ocular del raycast. No pasarle el punto de
            // disparo ya elevado: eso sumaba LocalEyePos dos veces y falseaba el canal
            // de línea de tiro y el contexto vertical de BowAim.
            float[] features = BuildCombatPositionLearningFeatures(target,
                DecisionLearningAction.CombatBowAim, shooterFeet, distance, lineOfSight);
            if (features == null) return null;

            // Distancia logísticamente acotada, sin un alcance máximo artificial.
            // Conserva resolución a corta/media distancia y diferencia contextos lejanos.
            double safeDistance = Math.Max(0d, distance);
            features[21] = NormalizeLearning(safeDistance / (safeDistance + 24d));
            features[24] = NormalizeLearning(CompanionCompat.BowDamageTier(bowStack?.Collectible) / 4d);
            features[28] = NormalizeLearning(CompanionCompat.ProjectileDamage(arrowStack?.Collectible) / 12d);
            features[31] = NormalizeLearning(1d - CompanionCompat.ArrowBreakChance(arrowStack));
            // BuildCombatPositionLearningFeatures ya codifica línea de tiro y modula
            // la calidad por el espacio de maniobra; no sobrescribir ese contexto aquí.
            return features;
        }

        double GetLearnedBowAngularSpread(float[] features, out float confidence, out float expectedRisk)
        {
            confidence = 0f;
            expectedRisk = 0.5f;
            // Sin historial se empieza con dispersión moderada. Los impactos confirmados
            // reducen gradualmente el riesgo predicho y, por tanto, el ángulo de dispersión.
            const double initialSpread = 0.035d;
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
            return Math.Max(0.008d, Math.Min(initialSpread, spread));
        }

        void RegisterPendingBowAimShot(Entity projectile, Entity target, float[] features,
            double flightTicks, bool clearShotAtLaunch)
        {
            if (projectile == null || target == null || features == null || sapi?.World == null) return;
            long id = projectile.EntityId;
            if (id == 0L) return;

            // La observación permanece abierta hasta el tiempo de vuelo calculado + margen.
            // No se convierte una demora de un tiro lejano en un fallo prematuro.
            double flightMs = Math.Max(0d, flightTicks) / 60d * 1000d;
            long expectedFlightMs = Math.Max(1L, (long)Math.Ceiling(flightMs));
            long launchTimeMs = sapi.World.ElapsedMilliseconds;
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

            pendingBowAimShots[id] = new PendingBowAimShot
            {
                Projectile = projectile,
                Target = target,
                TargetEntityId = target.EntityId,
                LaunchTimeMs = launchTimeMs,
                ExpectedFlightMs = expectedFlightMs,
                ClearShotAtLaunch = clearShotAtLaunch,
                DeadlineMs = launchTimeMs + timeoutMs,
                Features = (float[])features.Clone()
            };
        }

        internal void RegisterBowProjectileImpact(Entity projectile, Entity hitTarget)
        {
            if (projectile == null || hitTarget == null || sapi?.World == null) return;
            if (!pendingBowAimShots.TryGetValue(projectile.EntityId, out PendingBowAimShot observation)) return;

            DecisionLearningOutcome outcome = hitTarget.EntityId == observation.TargetEntityId
                ? DecisionLearningOutcome.Success : DecisionLearningOutcome.ExecutionFailure;
            RecordDecisionOutcome(observation.Features, outcome,
                outcome == DecisionLearningOutcome.Success ? 0f : 0.45f);
            pendingBowAimShots.Remove(projectile.EntityId);
            LogCd("bow-aim-attributed-" + projectile.EntityId, 1f,
                outcome == DecisionLearningOutcome.Success
                    ? "puntería: impacto confirmado de mi flecha contra el objetivo previsto"
                    : "puntería: mi flecha impactó otra entidad; fallo atribuible al contexto de tiro");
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
                {
                    // Un impacto temprano contra el mundo es una obstrucción, no un
                    // error de puntería. Pero si el disparo tenía línea despejada al
                    // salir y el proyectil se detuvo tras recorrer al menos el 85 % del
                    // tiempo balístico previsto, ya es evidencia de que llegó a la zona
                    // de impacto sin alcanzar al objetivo: se entrena como fallo real.
                    // Así BowAim obtiene negativos observados sin convertir paredes
                    // cercanas, objetivos desaparecidos o colisiones prematuras en fallos.
                    long elapsedSinceLaunch = Math.Max(0L, now - observation.LaunchTimeMs);
                    bool lateWorldImpact = observation.ExpectedFlightMs > 0L
                        && elapsedSinceLaunch >= observation.ExpectedFlightMs * 0.85d;
                    outcome = observation.ClearShotAtLaunch && lateWorldImpact
                        ? DecisionLearningOutcome.ExecutionFailure
                        : DecisionLearningOutcome.WorldBlocked;
                    if (outcome == DecisionLearningOutcome.ExecutionFailure)
                    {
                        LogCd("bow-aim-late-world-miss-" + entry.Key, 1f,
                            "puntería: flecha con línea inicial despejada se detuvo después de la ventana balística prevista; registro un fallo de puntería"
                            + "; transcurrido=" + elapsedSinceLaunch + " ms; previsto="
                            + observation.ExpectedFlightMs + " ms");
                    }
                    else
                    {
                        LogCd("bow-aim-world-blocked-" + entry.Key, 1f,
                            "puntería: flecha bloqueada antes de completar la trayectoria prevista; conservo WorldBlocked sin entrenarlo como fallo"
                            + "; transcurrido=" + elapsedSinceLaunch + " ms; previsto="
                            + observation.ExpectedFlightMs + " ms; línea inicial=" + observation.ClearShotAtLaunch);
                    }
                }
                else if (now >= observation.DeadlineMs)
                {
                    // EntityHit sin callback OnHurt suele ser invulnerabilidad/atribución
                    // ambigua; una flecha que no golpeó ninguna entidad es fallo observable.
                    outcome = projectile != null && projectile.EntityHit
                        ? DecisionLearningOutcome.Unresolved
                        : DecisionLearningOutcome.ExecutionFailure;
                }

                if (!outcome.HasValue) continue;
                RecordDecisionOutcome(observation.Features, outcome.Value,
                    outcome.Value == DecisionLearningOutcome.ExecutionFailure ? 0.45f : 0.35f);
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
                sample.Supported ? 0.85d : 0.15d);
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
