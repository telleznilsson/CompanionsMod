using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace CompanionsMod
{
    internal enum DecisionLearningDomain : byte
    {
        Navigation = 0,
        Combat = 1,
        Survival = 2,
        Harvest = 3,
        Dialogue = 4
    }

    internal enum DecisionLearningAction : byte
    {
        Walk = 0,
        Leap,
        Climb,
        Door,
        Melee,
        Bow,
        Ranged = Bow,
        Flee,
        Separate,
        SurvivalHealthRetreat = 8,
        SurvivalMedicalCare = 9,
        SurvivalWaterEscape = 10,
        HarvestGrass = 11,
        SurvivalStormSafety = 12,
        // Índice 13 se comparte entre dominios: Rescue en Survival y StoneAim en Combat.
        // El one-hot de dominio mantiene ambos aprendizajes completamente separados.
        SurvivalRescue = 13,
        CombatStoneAim = 13,
        SurvivalRecovery = 14,
        // El índice 14 conserva la puntería de arco histórica dentro del dominio Combat.
        CombatRangedAim = 14,
        CombatBowAim = CombatRangedAim,
        Other = 15,
        CombatTargetPriority = Other,
        DialogueDaily = Walk,
        DialogueNearDeath = Leap,
        DialogueTemporalStorm = Climb,
        DialogueContext = Door,
        DialogueLore = Melee,
        // El slot 15 se interpreta por dominio: Target en Combat,
        // WaterTransition en Navigation y DamageResponse en Survival.
        // El one-hot de dominio mantiene separadas las tres tareas sin ampliar ActionCount.
        SurvivalDamageResponse = 15,
        NavigationWaterTransition = 15
    }

    /// <summary>
    /// Motivo observado al resolver una acción. Success, DecisionFailure y
    /// ExecutionFailure pueden entrenar el riesgo de una acción que sí se intentó.
    /// Las causas externas o no ejecutadas se conservan solo como telemetría.
    /// </summary>
    internal enum DecisionLearningOutcome : byte
    {
        LegacySuccess = 0,
        LegacyFailure = 1,
        Success = 2,
        DecisionFailure = 3,
        PathUnavailable = 4,
        WorldBlocked = 5,
        ExecutionFailure = 6,
        TargetInvalidated = 7,
        Interrupted = 8,
        NotExecuted = 9,
        Unresolved = 10,
        ResourceUnavailable = 11
    }

    /// <summary>
    /// Una sola red neuronal multitarea, persistida por mundo y compartida por todos los NPC.
    /// El dominio y la acción se codifican en la entrada; los contadores, el replay y la
    /// confianza permanecen segmentados para evitar que una tarea frecuente monopolice
    /// el aprendizaje o que una predicción actúe sobre una alternativa no validada.
    /// </summary>
    internal sealed class CompanionDecisionLearning
    {
        const int Magic = 0x43444C4E; // CDLN
        const int FormatVersion = 11;
        const int Version10FormatVersion = 10;
        const int Version9FormatVersion = 9;
        const int Version8FormatVersion = 8;
        const int Version7FormatVersion = 7;
        const int Version6FormatVersion = 6;
        const int Version5FormatVersion = 5;
        const int Version4FormatVersion = 4;
        const int Version3FormatVersion = 3;
        const int PreviousFormatVersion = 2;
        const int LegacyFormatVersion = 1;
        const int OutcomeCount = 12;
        const int InputCount = 80;
        const int Version10InputCount = 80;
        const int Version9InputCount = 59;
        const int Version8InputCount = 55;
        const int Version7InputCount = 54;
        const int PreviousInputCount = 44;
        const int LegacyInputCount = 36;
        const int Hidden1Count = 64;
        const int Hidden2Count = 32;
        const int LegacyHiddenCount = 16;
        const int OutputCount = 2; // probabilidad de fallo y gravedad condicional
        const int DomainCount = 5;
        const int LegacyDomainCount = 4;
        // Capacidad de los saves v8-v10, antes de ampliar 10 muestras por dominio.
        const int Version10ExperienceCapacity = 150000;
        const int Version10DomainExperienceCapacity = Version10ExperienceCapacity / DomainCount;
        const int ActionCount = 16;
        const int ActionFeatureStart = DomainCount;
        const int ContextFeatureStart = DomainCount + ActionCount;
        // +50 espacios totales: diez adicionales en cada uno de los cinco dominios.
        const int DomainExperienceCapacity = 30010;
        const int ExperienceCapacity = DomainCount * DomainExperienceCapacity;
        // v7 guardaba 100.000 experiencias en cuatro dominios; v6 y anteriores,
        // 65.536. Las cuotas se conservan al migrar y se amplían al nuevo anillo.
        const int Version7ExperienceCapacity = 100000;
        const int Version7DomainExperienceCapacity = Version7ExperienceCapacity / LegacyDomainCount;
        const int LegacyExperienceCapacity = 65536;
        const int LegacyDomainExperienceCapacity = LegacyExperienceCapacity / LegacyDomainCount;
        const int MinSamplesPerAction = 10;
        const int MinFailuresPerAction = 3;
        const int MinSuccessesPerAction = 3;
        const int ReplayCandidates = 20;
        const int ReplaySamplesPerRecord = 4;
        const int ConfidencePrototypeCount = 8;
        const int ContextFeatureCount = InputCount - ContextFeatureStart;
        const float LearningRate = 0.0018f;
        const float WeightDecay = 0.00001f;
        const float AdamBeta1 = 0.9f;
        const float AdamBeta2 = 0.999f;
        const float AdamEpsilon = 0.000001f;
        const int MigrationReplayPerDomain = 384;
        const int MigrationReplayEpochs = 3;

        // Una sola red multitarea compartida por todos los dominios y todos los NPC.
        // Diálogo usa una partición y contadores propios dentro de la red multitarea;
        // el replay balanceado conserva ejemplos de los demás dominios. Aprende una señal
        // limitada de continuidad de proximidad, no genera texto ni cambia sus etiquetas.
        sealed class SharedModel
        {
            public readonly float[] W1 = new float[InputCount * Hidden1Count];
            public readonly float[] B1 = new float[Hidden1Count];
            public readonly float[] W2 = new float[Hidden1Count * Hidden2Count];
            public readonly float[] B2 = new float[Hidden2Count];
            public readonly float[] W3 = new float[Hidden2Count * OutputCount];
            public readonly float[] B3 = new float[OutputCount];
            public readonly float[] M1 = new float[InputCount * Hidden1Count];
            public readonly float[] V1 = new float[InputCount * Hidden1Count];
            public readonly float[] MB1 = new float[Hidden1Count];
            public readonly float[] VB1 = new float[Hidden1Count];
            public readonly float[] M2 = new float[Hidden1Count * Hidden2Count];
            public readonly float[] V2 = new float[Hidden1Count * Hidden2Count];
            public readonly float[] MB2 = new float[Hidden2Count];
            public readonly float[] VB2 = new float[Hidden2Count];
            public readonly float[] M3 = new float[Hidden2Count * OutputCount];
            public readonly float[] V3 = new float[Hidden2Count * OutputCount];
            public readonly float[] MB3 = new float[OutputCount];
            public readonly float[] VB3 = new float[OutputCount];
            public readonly float[] Hidden1 = new float[Hidden1Count];
            public readonly float[] Hidden2 = new float[Hidden2Count];
            public readonly float[] Delta1 = new float[Hidden1Count];
            public readonly float[] Delta2 = new float[Hidden2Count];
            public long Step;
        }

        readonly SharedModel model = new SharedModel();
        // 150.050 experiencias, segmentadas en cinco memorias equilibradas de 30.010.
        readonly byte[] experiences = new byte[ExperienceCapacity * InputCount];
        readonly bool[] experienceFailed = new bool[ExperienceCapacity];
        readonly byte[] experienceSeverity = new byte[ExperienceCapacity];
        // Contadores por dominio/acción/motivo. Incluyen sucesos no entrenables,
        // que se diagnostican pero no consumen espacio del replay ni alteran pesos.
        readonly long[,,] outcomeCounts = new long[DomainCount, ActionCount, OutcomeCount];
        readonly int[] domainSamples = new int[DomainCount];
        readonly int[] domainFailures = new int[DomainCount];
        readonly int[] domainSuccesses = new int[DomainCount];
        readonly int[] nextDomainIndex = new int[DomainCount];
        readonly int[,] actionSamples = new int[DomainCount, ActionCount];
        readonly int[,] actionFailures = new int[DomainCount, ActionCount];
        readonly int[,] actionSuccesses = new int[DomainCount, ActionCount];
        readonly long[] trainingSteps = new long[DomainCount];
        readonly long[] predictionCalls = new long[DomainCount];
        readonly long[] costAdjustments = new long[DomainCount];
        readonly long[] decisionChanges = new long[DomainCount];
        readonly double[] brierSum = new double[DomainCount];
        readonly long[] brierCount = new long[DomainCount];
        // Ocho prototipos por dominio/acción permiten estimar si una predicción está
        // respaldada por contextos parecidos sin escanear las 150.050 experiencias en A*.
        readonly float[] actionPrototypes = new float[DomainCount * ActionCount
            * ConfidencePrototypeCount * ContextFeatureCount];
        readonly int[,] actionPrototypeCounts = new int[DomainCount, ActionCount];
        readonly Random random = new Random(0x43CD1);
        readonly float[] trainingInput = new float[InputCount];
        readonly float[] gradW1 = new float[InputCount * Hidden1Count];
        readonly float[] gradB1 = new float[Hidden1Count];
        readonly float[] gradW2 = new float[Hidden1Count * Hidden2Count];
        readonly float[] gradB2 = new float[Hidden2Count];
        readonly float[] gradW3 = new float[Hidden2Count * OutputCount];
        readonly float[] gradB3 = new float[OutputCount];

        int totalExperienceCount;
        bool dirty;
        bool migratedFromLegacy;

        public bool IsDirty => dirty;
        public bool WasMigrated => migratedFromLegacy;

        public CompanionDecisionLearning()
        {
            InitializeWeights();
        }

        public void MarkSaved()
        {
            dirty = false;
            migratedFromLegacy = false;
        }

        public void Reset()
        {
            ResetExperienceMemory();
            ResetMetrics();
            InitializeWeights();
            dirty = false;
            migratedFromLegacy = false;
        }

        void ResetMetrics()
        {
            Array.Clear(trainingSteps, 0, trainingSteps.Length);
            Array.Clear(predictionCalls, 0, predictionCalls.Length);
            Array.Clear(costAdjustments, 0, costAdjustments.Length);
            Array.Clear(decisionChanges, 0, decisionChanges.Length);
            Array.Clear(brierSum, 0, brierSum.Length);
            Array.Clear(brierCount, 0, brierCount.Length);
        }

        void InitializeWeights()
        {
            Array.Clear(model.B1, 0, model.B1.Length);
            Array.Clear(model.B2, 0, model.B2.Length);
            Array.Clear(model.B3, 0, model.B3.Length);
            Array.Clear(model.M1, 0, model.M1.Length); Array.Clear(model.V1, 0, model.V1.Length);
            Array.Clear(model.MB1, 0, model.MB1.Length); Array.Clear(model.VB1, 0, model.VB1.Length);
            Array.Clear(model.M2, 0, model.M2.Length); Array.Clear(model.V2, 0, model.V2.Length);
            Array.Clear(model.MB2, 0, model.MB2.Length); Array.Clear(model.VB2, 0, model.VB2.Length);
            Array.Clear(model.M3, 0, model.M3.Length); Array.Clear(model.V3, 0, model.V3.Length);
            Array.Clear(model.MB3, 0, model.MB3.Length); Array.Clear(model.VB3, 0, model.VB3.Length);
            Array.Clear(model.Hidden1, 0, model.Hidden1.Length);
            Array.Clear(model.Hidden2, 0, model.Hidden2.Length);
            model.Step = 0L;

            // Inicialización Xavier/Glorot para tanh en las dos capas compartidas.
            double scale1 = Math.Sqrt(6d / (InputCount + Hidden1Count));
            double scale2 = Math.Sqrt(6d / (Hidden1Count + Hidden2Count));
            double scale3 = Math.Sqrt(6d / (Hidden2Count + OutputCount));
            for (int i = 0; i < model.W1.Length; i++)
                model.W1[i] = (float)((random.NextDouble() * 2d - 1d) * scale1);
            for (int i = 0; i < model.W2.Length; i++)
                model.W2[i] = (float)((random.NextDouble() * 2d - 1d) * scale2);
            for (int i = 0; i < model.W3.Length; i++)
                model.W3[i] = (float)((random.NextDouble() * 2d - 1d) * scale3);
            model.B3[0] = 0f;
            model.B3[1] = -0.25f;
        }

        static bool IsSurvivalAction(int action)
        {
            return action == (int)DecisionLearningAction.Flee
                || action == (int)DecisionLearningAction.SurvivalHealthRetreat
                || action == (int)DecisionLearningAction.SurvivalMedicalCare
                || action == (int)DecisionLearningAction.SurvivalWaterEscape
                || action == (int)DecisionLearningAction.SurvivalStormSafety
                || action == (int)DecisionLearningAction.SurvivalRescue
                || action == (int)DecisionLearningAction.SurvivalRecovery
                || action == (int)DecisionLearningAction.SurvivalDamageResponse;
        }

        static bool IsRetiredLearningPair(int domain, int action)
        {
            if (domain < 0 || domain >= DomainCount || action < 0 || action >= ActionCount)
                return true;
            if (domain == (int)DecisionLearningDomain.Dialogue)
                return action < (int)DecisionLearningAction.DialogueDaily
                    || action > (int)DecisionLearningAction.DialogueLore;
            if (domain == (int)DecisionLearningDomain.Survival)
                return !IsSurvivalAction(action);
            if (action >= (int)DecisionLearningAction.SurvivalHealthRetreat
                && action <= (int)DecisionLearningAction.SurvivalWaterEscape) return true;
            // Los slots 13 y 14 se usan en Combat para punterías diferenciadas.
            // En Survival mantienen sus significados Rescue y Recovery.
            if (domain == (int)DecisionLearningDomain.Combat
                && (action == (int)DecisionLearningAction.CombatStoneAim
                    || action == (int)DecisionLearningAction.CombatRangedAim)) return false;
            if (domain == (int)DecisionLearningDomain.Navigation
                && action == (int)DecisionLearningAction.NavigationWaterTransition) return false;
            if (action >= (int)DecisionLearningAction.SurvivalStormSafety
                && action <= (int)DecisionLearningAction.SurvivalRecovery) return true;
            // El dominio Harvester ya solo produce experiencias de corte de césped.
            return domain == (int)DecisionLearningDomain.Harvest
                && action != (int)DecisionLearningAction.HarvestGrass;
        }

        void SanitizeRetiredLearningState(bool preserveSurvivalDomain = false)
        {
            int survivalDomain = (int)DecisionLearningDomain.Survival;
            int harvestDomain = (int)DecisionLearningDomain.Harvest;

            if (!preserveSurvivalDomain)
            {
                totalExperienceCount = Math.Max(0, totalExperienceCount - domainSamples[survivalDomain]);
                ClearDomainMemory(survivalDomain);
            }

            // El formato anterior guardaba contadores incluso para acciones retiradas.
            // Se limpian las etiquetas sin consumidor; las muestras cargadas ya fueron
            // filtradas por InsertLoadedExperience antes de llegar al replay.
            for (int d = 0; d < DomainCount; d++)
            {
                for (int a = 0; a < ActionCount; a++)
                {
                    bool keep = !IsRetiredLearningPair(d, a);
                    if (d == harvestDomain) keep = a == (int)DecisionLearningAction.HarvestGrass;
                    if (d == survivalDomain && preserveSurvivalDomain) keep = IsSurvivalAction(a);
                    if (keep) continue;
                    Array.Clear(outcomeCounts, (d * ActionCount + a) * OutcomeCount, OutcomeCount);
                    actionSamples[d, a] = 0;
                    actionFailures[d, a] = 0;
                    actionSuccesses[d, a] = 0;
                    Array.Clear(actionPrototypes,
                        ((d * ActionCount + a) * ConfidencePrototypeCount) * ContextFeatureCount,
                        ConfidencePrototypeCount * ContextFeatureCount);
                    actionPrototypeCounts[d, a] = 0;
                }
            }
        }

        void ClearDomainMemory(int domain)
        {
            if (domain < 0 || domain >= DomainCount) return;
            int start = domain * DomainExperienceCapacity;
            Array.Clear(experiences, start * InputCount, DomainExperienceCapacity * InputCount);
            Array.Clear(experienceFailed, start, DomainExperienceCapacity);
            Array.Clear(experienceSeverity, start, DomainExperienceCapacity);
            Array.Clear(outcomeCounts, domain * ActionCount * OutcomeCount, ActionCount * OutcomeCount);
            Array.Clear(actionSamples, domain * ActionCount, ActionCount);
            Array.Clear(actionFailures, domain * ActionCount, ActionCount);
            Array.Clear(actionSuccesses, domain * ActionCount, ActionCount);
            Array.Clear(actionPrototypes,
                domain * ActionCount * ConfidencePrototypeCount * ContextFeatureCount,
                ActionCount * ConfidencePrototypeCount * ContextFeatureCount);
            Array.Clear(actionPrototypeCounts, domain * ActionCount, ActionCount);
            domainSamples[domain] = 0;
            domainFailures[domain] = 0;
            domainSuccesses[domain] = 0;
            nextDomainIndex[domain] = 0;
            trainingSteps[domain] = 0L;
            brierSum[domain] = 0d;
            brierCount[domain] = 0L;
            predictionCalls[domain] = 0L;
            costAdjustments[domain] = 0L;
            decisionChanges[domain] = 0L;
        }

        void RebuildSharedNetworkFromReplay()
        {
            InitializeWeights();
            Array.Clear(trainingSteps, 0, trainingSteps.Length);
            Array.Clear(predictionCalls, 0, predictionCalls.Length);
            Array.Clear(costAdjustments, 0, costAdjustments.Length);
            Array.Clear(decisionChanges, 0, decisionChanges.Length);
            Array.Clear(brierSum, 0, brierSum.Length);
            Array.Clear(brierCount, 0, brierCount.Length);
            int[] replayCounts = new int[DomainCount];
            int maxReplay = 0;
            for (int d = 0; d < DomainCount; d++)
            {
                replayCounts[d] = Math.Min(MigrationReplayPerDomain, domainSamples[d]);
                if (replayCounts[d] > maxReplay) maxReplay = replayCounts[d];
            }

            // Replay balanceado y entrelazado: navegación, combate, supervivencia,
            // trabajo y diálogo actualizan el mismo tronco sin que un dominio frecuente
            // monopolice la reconstrucción durante una migración.
            for (int epoch = 0; epoch < MigrationReplayEpochs; epoch++)
            {
                for (int i = 0; i < maxReplay; i++)
                for (int d = 0; d < DomainCount; d++)
                {
                    int count = replayCounts[d];
                    if (i >= count || count <= 0) continue;
                    int sampleCount = domainSamples[d];
                    int first = (nextDomainIndex[d] - sampleCount + DomainExperienceCapacity)
                        % DomainExperienceCapacity;
                    int slot = (first + (int)((long)i * sampleCount / count)) % DomainExperienceCapacity;
                    TrainSample(d, d * DomainExperienceCapacity + slot);
                }
            }
        }

        public bool HasEnoughExperience(DecisionLearningDomain domain)
        {
            int d = (int)domain;
            return d >= 0 && d < DomainCount && domainSamples[d] >= 20
                && domainFailures[d] >= 5 && domainSuccesses[d] >= 5;
        }

        public bool HasEnoughExperience(DecisionLearningDomain domain, DecisionLearningAction action)
        {
            int d = (int)domain, a = (int)action;
            return d >= 0 && d < DomainCount && a >= 0 && a < ActionCount
                && actionSamples[d, a] >= MinSamplesPerAction
                && actionFailures[d, a] >= MinFailuresPerAction
                && actionSuccesses[d, a] >= MinSuccessesPerAction;
        }

        public bool TryPredictFailure(float[] input, out float probability)
        {
            return TryPredictFailure(input, out probability, out _, out _);
        }

        public bool TryPredictFailure(float[] input, out float probability,
            out float severity, out float confidence)
        {
            probability = 0.5f;
            severity = 0.5f;
            confidence = 0f;
            if (input == null || input.Length < InputCount) return false;
            int domain = ReadDomain(input);
            int action = ReadAction(input);
            if (IsRetiredLearningPair(domain, action)
                || !HasEnoughExperience((DecisionLearningDomain)domain, (DecisionLearningAction)action))
                return false;

            PredictRaw(domain, input, out probability, out severity);
            confidence = GetConfidence(domain, action, input);
            return confidence >= 0.10f;
        }

        void PredictRaw(int domain, float[] input, out float failureProbability, out float severity)
        {
            float[] h1 = model.Hidden1;
            float[] h2 = model.Hidden2;
            for (int h = 0; h < Hidden1Count; h++)
            {
                float sum = model.B1[h];
                int row = h;
                for (int i = 0; i < InputCount; i++)
                    sum += model.W1[i * Hidden1Count + row] * Clamp01(input[i]);
                h1[h] = (float)Math.Tanh(sum);
            }
            for (int h = 0; h < Hidden2Count; h++)
            {
                float sum = model.B2[h];
                for (int i = 0; i < Hidden1Count; i++)
                    sum += model.W2[i * Hidden2Count + h] * h1[i];
                h2[h] = (float)Math.Tanh(sum);
            }
            float failureOutput = model.B3[0];
            float severityOutput = model.B3[1];
            for (int h = 0; h < Hidden2Count; h++)
            {
                failureOutput += model.W3[h * OutputCount] * h2[h];
                severityOutput += model.W3[h * OutputCount + 1] * h2[h];
            }
            failureProbability = Sigmoid(failureOutput);
            severity = Sigmoid(severityOutput);
        }

        float GetConfidence(int domain, int action)
        {
            int samples = actionSamples[domain, action];
            int failures = actionFailures[domain, action];
            int successes = actionSuccesses[domain, action];
            int total = failures + successes;
            if (samples <= 0 || total <= 0) return 0f;
            float balance = (2f * Math.Min(failures, successes)) / total;
            float volume = (float)samples / (samples + 24f);
            return Clamp01(volume * (0.35f + 0.65f * balance));
        }

        float GetConfidence(int domain, int action, float[] input)
        {
            float globalConfidence = GetConfidence(domain, action);
            int prototypes = actionPrototypeCounts[domain, action];
            if (globalConfidence <= 0f || input == null || prototypes <= 0) return 0f;

            // Comparar contra un pequeño reservoir específico de esta acción. No se
            // recorre el replay buffer durante las búsquedas A*: el coste es siempre
            // como máximo 8 x 24 comparaciones por predicción.
            double nearestMeanSquaredDistance = double.MaxValue;
            int prototypeBase = (domain * ActionCount + action)
                * ConfidencePrototypeCount * ContextFeatureCount;
            for (int p = 0; p < prototypes; p++)
            {
                int offset = prototypeBase + p * ContextFeatureCount;
                double squaredDistance = 0d;
                for (int f = 0; f < ContextFeatureCount; f++)
                {
                    double difference = input[ContextFeatureStart + f]
                        - actionPrototypes[offset + f];
                    squaredDistance += difference * difference;
                }
                double meanSquaredDistance = squaredDistance / ContextFeatureCount;
                if (meanSquaredDistance < nearestMeanSquaredDistance)
                    nearestMeanSquaredDistance = meanSquaredDistance;
            }

            if (nearestMeanSquaredDistance == double.MaxValue) return 0f;
            double meanDistance = Math.Sqrt(nearestMeanSquaredDistance);
            float localSimilarity = (float)(1d / (1d + 3.5d * meanDistance));
            return Clamp01(globalConfidence * (0.20f + 0.80f * localSimilarity));
        }

        void UpdateActionPrototype(int domain, int action, float[] input)
        {
            if (domain < 0 || domain >= DomainCount || action < 0 || action >= ActionCount
                || input == null || input.Length < InputCount) return;
            int samples = actionSamples[domain, action];
            int prototypeCount = actionPrototypeCounts[domain, action];
            int selected;
            if (prototypeCount < ConfidencePrototypeCount)
            {
                selected = prototypeCount;
                actionPrototypeCounts[domain, action] = prototypeCount + 1;
            }
            else
            {
                int replacement = random.Next(Math.Max(1, samples));
                if (replacement >= ConfidencePrototypeCount) return;
                selected = replacement;
            }

            int offset = ((domain * ActionCount + action) * ConfidencePrototypeCount + selected)
                * ContextFeatureCount;
            for (int f = 0; f < ContextFeatureCount; f++)
                actionPrototypes[offset + f] = Clamp01(input[ContextFeatureStart + f]);
        }

        void RebuildActionPrototypes()
        {
            Array.Clear(actionPrototypes, 0, actionPrototypes.Length);
            Array.Clear(actionPrototypeCounts, 0, actionPrototypeCounts.Length);
            for (int d = 0; d < DomainCount; d++)
            {
                int count = domainSamples[d];
                int first = (nextDomainIndex[d] - count + DomainExperienceCapacity)
                    % DomainExperienceCapacity;
                int domainBase = d * DomainExperienceCapacity;
                for (int i = 0; i < count; i++)
                {
                    int globalIndex = domainBase + ((first + i) % DomainExperienceCapacity);
                    int sampleOffset = globalIndex * InputCount;
                    int action = ReadAction(experiences, sampleOffset);
                    if (action < 0 || action >= ActionCount) continue;
                    int actionCount = actionSamples[d, action];
                    int prototypeCount = actionPrototypeCounts[d, action];
                    int selected;
                    if (prototypeCount < ConfidencePrototypeCount)
                    {
                        selected = prototypeCount;
                        actionPrototypeCounts[d, action] = prototypeCount + 1;
                    }
                    else
                    {
                        int replacement = random.Next(Math.Max(1, actionCount));
                        if (replacement >= ConfidencePrototypeCount) continue;
                        selected = replacement;
                    }
                    int offset = ((d * ActionCount + action) * ConfidencePrototypeCount + selected)
                        * ContextFeatureCount;
                    for (int f = 0; f < ContextFeatureCount; f++)
                        actionPrototypes[offset + f] = experiences[sampleOffset + ContextFeatureStart + f] / 255f;
                }
            }
        }

        public float GetConfidence(DecisionLearningDomain domain, DecisionLearningAction action)
        {
            int d = (int)domain, a = (int)action;
            return d >= 0 && d < DomainCount && a >= 0 && a < ActionCount
                ? GetConfidence(d, a) : 0f;
        }

        public void RecordOutcome(float[] input, DecisionLearningOutcome outcome, float severity = 0.55f)
        {
            if (input == null || input.Length < InputCount) return;
            int domain = ReadDomain(input);
            int action = ReadAction(input);
            int outcomeIndex = (int)outcome;
            if (IsRetiredLearningPair(domain, action)
                || outcomeIndex < 0 || outcomeIndex >= OutcomeCount) return;

            outcomeCounts[domain, action, outcomeIndex]++;
            dirty = true;

            // Los sucesos ambiguos o externos se conservan como telemetría. En combate,
            // sin embargo, una ruta de tiro confirmada como imposible (PathUnavailable)
            // o un golpe/proyectil bloqueado por geometría (WorldBlocked) sí describen
            // un riesgo contextual de la acción Bow/Melee/Aim/Separate. Se entrenan solo
            // en esas acciones y solo en el dominio Combat; Navigation y Survival siguen
            // excluyendo las mismas causas para no confundir fallos del mundo con malas
            // decisiones del acompañante.
            if (!IsTrainableOutcome(domain, action, outcome)) return;

            bool failed = IsFailureOutcome(domain, action, outcome);
            if (IsCombatEnvironmentalFailure(domain, action, outcome))
                severity = outcome == DecisionLearningOutcome.PathUnavailable ? 0.28f : 0.34f;
            severity = failed ? Clamp01(severity) : 0f;
            if (HasEnoughExperience((DecisionLearningDomain)domain, (DecisionLearningAction)action))
            {
                PredictRaw(domain, input, out float oldProbability, out _);
                float error = oldProbability - (failed ? 1f : 0f);
                brierSum[domain] += error * error;
                brierCount[domain]++;
            }

            int localIndex = nextDomainIndex[domain];
            int globalIndex = domain * DomainExperienceCapacity + localIndex;
            int offset = globalIndex * InputCount;
            if (domainSamples[domain] >= DomainExperienceCapacity)
            {
                int oldAction = ReadAction(experiences, offset);
                if (oldAction >= 0 && oldAction < ActionCount)
                {
                    actionSamples[domain, oldAction] = Math.Max(0, actionSamples[domain, oldAction] - 1);
                    if (experienceFailed[globalIndex])
                        actionFailures[domain, oldAction] = Math.Max(0, actionFailures[domain, oldAction] - 1);
                    else
                        actionSuccesses[domain, oldAction] = Math.Max(0, actionSuccesses[domain, oldAction] - 1);
                }
                if (experienceFailed[globalIndex]) domainFailures[domain] = Math.Max(0, domainFailures[domain] - 1);
                else domainSuccesses[domain] = Math.Max(0, domainSuccesses[domain] - 1);
                totalExperienceCount = Math.Max(0, totalExperienceCount - 1);
            }
            else
            {
                domainSamples[domain]++;
                totalExperienceCount++;
            }

            for (int i = 0; i < InputCount; i++)
                experiences[offset + i] = (byte)Math.Max(0,
                    Math.Min(255, (int)Math.Round(Clamp01(input[i]) * 255f)));
            experienceFailed[globalIndex] = failed;
            experienceSeverity[globalIndex] = (byte)Math.Max(0,
                Math.Min(255, (int)Math.Round(severity * 255f)));
            nextDomainIndex[domain] = (localIndex + 1) % DomainExperienceCapacity;

            if (failed) domainFailures[domain]++;
            else domainSuccesses[domain]++;
            actionSamples[domain, action]++;
            if (failed) actionFailures[domain, action]++;
            else actionSuccesses[domain, action]++;
            UpdateActionPrototype(domain, action, input);

            TrainSample(domain, globalIndex);
            for (int i = 0; i < ReplaySamplesPerRecord; i++)
            {
                int replayIndex = SelectPriorityReplaySample(domain, action);
                if (replayIndex >= 0) TrainSample(replayIndex / DomainExperienceCapacity, replayIndex);
            }
        }

        static bool IsTrainableOutcome(DecisionLearningOutcome outcome)
        {
            return outcome == DecisionLearningOutcome.LegacySuccess
                || outcome == DecisionLearningOutcome.LegacyFailure
                || outcome == DecisionLearningOutcome.Success
                || outcome == DecisionLearningOutcome.DecisionFailure
                // La acción llegó a ejecutarse y su resultado fue observado como fallido.
                // Se entrena el riesgo de esa acción, sin confundirlo con ruta no disponible,
                // bloqueo del mundo, objetivo invalidado o interrupción.
                || outcome == DecisionLearningOutcome.ExecutionFailure;
        }

        static bool IsFailureOutcome(DecisionLearningOutcome outcome)
        {
            return outcome == DecisionLearningOutcome.LegacyFailure
                || outcome == DecisionLearningOutcome.DecisionFailure
                || outcome == DecisionLearningOutcome.ExecutionFailure;
        }

        static bool IsCombatEnvironmentalFailure(int domain, int action,
            DecisionLearningOutcome outcome)
        {
            if (domain != (int)DecisionLearningDomain.Combat) return false;

            bool combatAction = action == (int)DecisionLearningAction.Melee
                || action == (int)DecisionLearningAction.Bow
                || action == (int)DecisionLearningAction.Separate
                || action == (int)DecisionLearningAction.CombatRangedAim
                || action == (int)DecisionLearningAction.CombatStoneAim
                || action == (int)DecisionLearningAction.CombatTargetPriority;
            if (!combatAction) return false;

            // NoPath es útil para aprender que ese estilo/maniobra no resultó accesible
            // en el contexto evaluado. WorldBlocked aporta evidencia para melee, tiro y
            // puntería, pero no se usa para la prioridad de objetivos.
            if (outcome == DecisionLearningOutcome.PathUnavailable)
                return action == (int)DecisionLearningAction.Bow
                    || action == (int)DecisionLearningAction.Melee
                    || action == (int)DecisionLearningAction.Separate
                    || action == (int)DecisionLearningAction.CombatRangedAim
                    || action == (int)DecisionLearningAction.CombatStoneAim;
            if (outcome == DecisionLearningOutcome.WorldBlocked)
                return action == (int)DecisionLearningAction.Melee
                    || action == (int)DecisionLearningAction.Separate
                    || action == (int)DecisionLearningAction.CombatRangedAim
                    || action == (int)DecisionLearningAction.CombatStoneAim;
            return false;
        }

        static bool IsTrainableOutcome(int domain, int action, DecisionLearningOutcome outcome)
        {
            return IsTrainableOutcome(outcome)
                || IsCombatEnvironmentalFailure(domain, action, outcome);
        }

        static bool IsFailureOutcome(int domain, int action, DecisionLearningOutcome outcome)
        {
            return IsFailureOutcome(outcome)
                || IsCombatEnvironmentalFailure(domain, action, outcome);
        }

        int SelectPriorityReplaySample(int preferredDomain, int preferredAction)
        {
            int bestIndex = -1;
            double bestPriority = double.MinValue;
            // La mitad de replay conserva el mismo dominio para especializar el caso;
            // la otra mitad consulta dominios distintos y protege el tronco compartido
            // contra el olvido catastrófico de tareas menos frecuentes.
            for (int candidate = 0; candidate < ReplayCandidates; candidate++)
            {
                int domain = preferredDomain;
                if (candidate >= ReplayCandidates / 2)
                {
                    int offset = random.Next(DomainCount - 1);
                    domain = offset >= preferredDomain ? offset + 1 : offset;
                    if (domain < 0 || domain >= DomainCount || domainSamples[domain] <= 0) continue;
                }
                int count = domainSamples[domain];
                if (count <= 1) continue;
                int slot = random.Next(count);
                int first = (nextDomainIndex[domain] - count + DomainExperienceCapacity)
                    % DomainExperienceCapacity;
                int globalIndex = domain * DomainExperienceCapacity
                    + ((first + slot) % DomainExperienceCapacity);
                int action = ReadAction(experiences, globalIndex * InputCount);
                if (action < 0 || action >= ActionCount || IsRetiredLearningPair(domain, action)) continue;
                bool failed = experienceFailed[globalIndex];
                int severity = experienceSeverity[globalIndex];
                int actionCount = Math.Max(1, actionSamples[domain, action]);
                double domainBalance = domain == preferredDomain ? 0.10d
                    : Math.Min(0.80d, Math.Sqrt((double)Math.Max(1, domainSamples[preferredDomain])
                        / Math.Max(1, domainSamples[domain])) * 0.30d);
                double priority = 1d + domainBalance
                    + (action == preferredAction ? 0.35d : 0d)
                    + Math.Min(0.65d, 2d / Math.Sqrt(actionCount));
                if (failed) priority += 0.65d + severity / 255d * 1.35d;
                // Sesgo temporal moderado: los casos recientes adaptan la red a cambios
                // del mundo/mod, pero las muestras antiguas siguen siendo elegibles y
                // conservan prioridad por rareza, acción y gravedad. slot=0 es la más vieja.
                double recency = (slot + 1d) / Math.Max(1, count);
                priority *= 0.90d + 0.20d * recency;
                priority += random.NextDouble() * 0.55d;
                if (priority > bestPriority)
                {
                    bestPriority = priority;
                    bestIndex = globalIndex;
                }
            }
            return bestIndex;
        }

        void TrainSample(int expectedDomain, int globalIndex)
        {
            if (globalIndex < 0 || globalIndex >= ExperienceCapacity) return;
            int domain = globalIndex / DomainExperienceCapacity;
            if (domain < 0 || domain >= DomainCount || domain != expectedDomain) return;
            int offset = globalIndex * InputCount;
            if (offset + InputCount > experiences.Length) return;
            int action = ReadAction(experiences, offset);
            if (IsRetiredLearningPair(domain, action)) return;

            for (int i = 0; i < InputCount; i++)
                trainingInput[i] = experiences[offset + i] / 255f;

            bool failed = experienceFailed[globalIndex];
            float targetFailure = failed ? 1f : 0f;
            float targetSeverity = failed ? experienceSeverity[globalIndex] / 255f : 0f;

            // Forward pass: tronco compartido 80 -> 64 -> 32 y dos salidas comunes.
            for (int h = 0; h < Hidden1Count; h++)
            {
                float sum = model.B1[h];
                for (int i = 0; i < InputCount; i++)
                    sum += model.W1[i * Hidden1Count + h] * trainingInput[i];
                model.Hidden1[h] = (float)Math.Tanh(sum);
            }
            for (int h = 0; h < Hidden2Count; h++)
            {
                float sum = model.B2[h];
                for (int i = 0; i < Hidden1Count; i++)
                    sum += model.W2[i * Hidden2Count + h] * model.Hidden1[i];
                model.Hidden2[h] = (float)Math.Tanh(sum);
            }
            float failureOutput = model.B3[0];
            float severityOutput = model.B3[1];
            for (int h = 0; h < Hidden2Count; h++)
            {
                failureOutput += model.W3[h * OutputCount] * model.Hidden2[h];
                severityOutput += model.W3[h * OutputCount + 1] * model.Hidden2[h];
            }
            float failurePrediction = Sigmoid(failureOutput);
            float severityPrediction = Sigmoid(severityOutput);

            // Ponderación de clase moderada para que los éxitos frecuentes no borren
            // señales de fallo, pero sin exagerar dominios con pocas observaciones.
            int failures = Math.Max(1, actionFailures[domain, action]);
            int successes = Math.Max(1, actionSuccesses[domain, action]);
            float sampleWeight = failed
                ? ClampRange((float)Math.Sqrt((double)successes / failures), 0.70f, 1.65f)
                : ClampRange((float)Math.Sqrt((double)failures / successes), 0.70f, 1.65f);
            float failureDelta = (failurePrediction - targetFailure) * sampleWeight;
            float severityDelta = failed
                ? (severityPrediction - targetSeverity) * severityPrediction
                    * (1f - severityPrediction) * 0.45f * sampleWeight
                : 0f;

            Array.Clear(gradW1, 0, gradW1.Length);
            Array.Clear(gradB1, 0, gradB1.Length);
            Array.Clear(gradW2, 0, gradW2.Length);
            Array.Clear(gradB2, 0, gradB2.Length);
            Array.Clear(gradW3, 0, gradW3.Length);
            Array.Clear(gradB3, 0, gradB3.Length);

            for (int h = 0; h < Hidden2Count; h++)
            {
                float hidden = model.Hidden2[h];
                gradW3[h * OutputCount] = failureDelta * hidden;
                gradW3[h * OutputCount + 1] = severityDelta * hidden;
                model.Delta2[h] = (failureDelta * model.W3[h * OutputCount]
                    + severityDelta * model.W3[h * OutputCount + 1]) * (1f - hidden * hidden);
            }
            gradB3[0] = failureDelta;
            gradB3[1] = severityDelta;

            for (int h = 0; h < Hidden1Count; h++)
            {
                float propagated = 0f;
                for (int j = 0; j < Hidden2Count; j++)
                {
                    gradW2[h * Hidden2Count + j] = model.Hidden1[h] * model.Delta2[j];
                    propagated += model.W2[h * Hidden2Count + j] * model.Delta2[j];
                }
                model.Delta1[h] = propagated * (1f - model.Hidden1[h] * model.Hidden1[h]);
            }
            for (int h = 0; h < Hidden2Count; h++) gradB2[h] = model.Delta2[h];
            for (int i = 0; i < InputCount; i++)
            for (int h = 0; h < Hidden1Count; h++)
                gradW1[i * Hidden1Count + h] = trainingInput[i] * model.Delta1[h];
            for (int h = 0; h < Hidden1Count; h++) gradB1[h] = model.Delta1[h];

            // Recorte global de gradiente: evita que un resultado extremo o corrupto
            // desestabilice las matrices compartidas.
            ClipGradient(gradW1); ClipGradient(gradB1);
            ClipGradient(gradW2); ClipGradient(gradB2);
            ClipGradient(gradW3); ClipGradient(gradB3);
            model.Step++;
            double correction1 = 1d - Math.Pow(AdamBeta1, model.Step);
            double correction2 = 1d - Math.Pow(AdamBeta2, model.Step);
            ApplyAdam(model.W1, model.M1, model.V1, gradW1, correction1, correction2, true);
            ApplyAdam(model.B1, model.MB1, model.VB1, gradB1, correction1, correction2, false);
            ApplyAdam(model.W2, model.M2, model.V2, gradW2, correction1, correction2, true);
            ApplyAdam(model.B2, model.MB2, model.VB2, gradB2, correction1, correction2, false);
            ApplyAdam(model.W3, model.M3, model.V3, gradW3, correction1, correction2, true);
            ApplyAdam(model.B3, model.MB3, model.VB3, gradB3, correction1, correction2, false);
            trainingSteps[domain]++;
        }

        static float ClampRange(float value, float min, float max)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return 1f;
            return value < min ? min : value > max ? max : value;
        }

        static void ClipGradient(float[] gradient)
        {
            if (gradient == null) return;
            for (int i = 0; i < gradient.Length; i++)
            {
                if (float.IsNaN(gradient[i]) || float.IsInfinity(gradient[i])) gradient[i] = 0f;
                else if (gradient[i] > 4f) gradient[i] = 4f;
                else if (gradient[i] < -4f) gradient[i] = -4f;
            }
        }

        void ApplyAdam(float[] parameters, float[] firstMoment, float[] secondMoment,
            float[] gradient, double correction1, double correction2, bool decay)
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                float g = gradient[i];
                if (decay) g += WeightDecay * parameters[i];
                firstMoment[i] = AdamBeta1 * firstMoment[i] + (1f - AdamBeta1) * g;
                secondMoment[i] = AdamBeta2 * secondMoment[i] + (1f - AdamBeta2) * g * g;
                double mHat = firstMoment[i] / correction1;
                double vHat = secondMoment[i] / correction2;
                parameters[i] -= LearningRate * (float)(mHat / (Math.Sqrt(vHat) + AdamEpsilon));
                if (float.IsNaN(parameters[i]) || float.IsInfinity(parameters[i])) parameters[i] = 0f;
            }
        }

        public void NotePrediction(float[] input, double penalty)
        {
            int domain = ReadDomain(input);
            if (domain < 0 || domain >= DomainCount
                || IsRetiredLearningPair(domain, ReadAction(input))) return;
            predictionCalls[domain]++;
            if (penalty > 0.01d) costAdjustments[domain]++;
        }

        public void NoteDecisionChanged(DecisionLearningDomain domain)
        {
            int d = (int)domain;
            if (d >= 0 && d < DomainCount) decisionChanges[d]++;
        }

        public string GetSummary()
        {
            return "experiencias=" + totalExperienceCount
                + "; navegación=" + FormatDomain(DecisionLearningDomain.Navigation)
                + "; combate=" + FormatDomain(DecisionLearningDomain.Combat)
                + "; supervivencia=" + FormatDomain(DecisionLearningDomain.Survival)
                + "; corte de hierba=" + FormatDomain(DecisionLearningDomain.Harvest)
                + "; diálogo=" + FormatDomain(DecisionLearningDomain.Dialogue);
        }

        public string GetDetailedSummary()
        {
            StringBuilder text = new StringBuilder(288);
            // Una sola matriz neuronal compartida por mundo y por todos los NPC;
            // domain/action one-hot mantiene diferenciadas las tareas y las métricas.
            text.Append("modelo=una-red-compartida;arquitectura=").Append(InputCount).Append("-64-32-2;formato=").Append(FormatVersion)
                .Append(";entradas=").Append(InputCount)
                .Append(";capacidad=").Append(ExperienceCapacity)
                .Append(";cuotaDominio=").Append(DomainExperienceCapacity).Append(';');
            text.Append(GetSummary());
            for (int d = 0; d < DomainCount; d++)
            {
                text.Append("; d").Append(d)
                    .Append("[train=").Append(trainingSteps[d])
                    .Append(",pred=").Append(predictionCalls[d])
                    .Append(",cost=").Append(costAdjustments[d])
                    .Append(",cambio=").Append(decisionChanges[d])
                    .Append(",brier=");
                text.Append(brierCount[d] > 0 ? (brierSum[d] / brierCount[d]).ToString("0.000") : "n/a");
                text.Append(']');
                AppendOutcomeSummary(text, d);
            }
            return text.ToString();
        }

        void AppendOutcomeSummary(StringBuilder text, int domain)
        {
            // Mostrar también el reparto por acción: un total agregado por dominio
            // ocultaría, por ejemplo, si los bloqueos se concentran en Walk o Leap.
            text.Append(";labels{");
            bool firstAction = true;
            for (int action = 0; action < ActionCount; action++)
            {
                bool hasOutcomes = false;
                for (int outcome = 0; outcome < OutcomeCount; outcome++)
                    if (outcomeCounts[domain, action, outcome] > 0)
                    {
                        hasOutcomes = true;
                        break;
                    }
                if (!hasOutcomes) continue;
                if (!firstAction) text.Append(';');
                firstAction = false;
                text.Append(ActionName(domain, action)).Append('(');
                bool firstOutcome = true;
                for (int outcome = 0; outcome < OutcomeCount; outcome++)
                {
                    long count = outcomeCounts[domain, action, outcome];
                    if (count <= 0) continue;
                    if (!firstOutcome) text.Append(',');
                    firstOutcome = false;
                    text.Append(OutcomeName(outcome)).Append('=').Append(count);
                }
                text.Append(')');
            }
            text.Append('}');
        }

        static string OutcomeName(int outcome)
        {
            switch ((DecisionLearningOutcome)outcome)
            {
                case DecisionLearningOutcome.LegacySuccess: return "legacyOk";
                case DecisionLearningOutcome.LegacyFailure: return "legacyFail";
                case DecisionLearningOutcome.Success: return "ok";
                case DecisionLearningOutcome.DecisionFailure: return "decisionFail";
                case DecisionLearningOutcome.PathUnavailable: return "noPath";
                case DecisionLearningOutcome.WorldBlocked: return "worldBlocked";
                case DecisionLearningOutcome.ExecutionFailure: return "executionFail";
                case DecisionLearningOutcome.TargetInvalidated: return "targetGone";
                case DecisionLearningOutcome.Interrupted: return "interrupted";
                case DecisionLearningOutcome.NotExecuted: return "notRun";
                case DecisionLearningOutcome.Unresolved: return "unresolved";
                case DecisionLearningOutcome.ResourceUnavailable: return "resourceMissing";
                default: return "unknown";
            }
        }

        string FormatDomain(DecisionLearningDomain domain)
        {
            int d = (int)domain;
            StringBuilder actions = new StringBuilder(128);
            for (int a = 0; a < ActionCount; a++)
            {
                int samples = actionSamples[d, a];
                if (samples <= 0) continue;
                if (actions.Length > 0) actions.Append(',');
                actions.Append(ActionName(d, a)).Append(':').Append(samples)
                    .Append('/').Append(actionFailures[d, a]).Append('F');
                if (samples >= MinSamplesPerAction
                    && actionFailures[d, a] >= MinFailuresPerAction
                    && actionSuccesses[d, a] >= MinSuccessesPerAction)
                    actions.Append('*');
            }
            return domainSamples[d] + " (fallos=" + domainFailures[d]
                + ",listas=" + CountReadyActions(d) + ",decisiones=" + decisionChanges[d]
                + ",acciones=" + actions.ToString() + ")";
        }

        static string ActionName(int domain, int action)
        {
            if (domain == (int)DecisionLearningDomain.Dialogue)
            {
                switch (action)
                {
                    case (int)DecisionLearningAction.DialogueDaily: return "Daily";
                    case (int)DecisionLearningAction.DialogueNearDeath: return "NearDeath";
                    case (int)DecisionLearningAction.DialogueTemporalStorm: return "TemporalStorm";
                    case (int)DecisionLearningAction.DialogueContext: return "Context";
                    case (int)DecisionLearningAction.DialogueLore: return "Lore";
                    default: return "Other";
                }
            }
            if (domain == (int)DecisionLearningDomain.Survival
                && action == (int)DecisionLearningAction.SurvivalDamageResponse) return "DamageResponse";
            if (domain == (int)DecisionLearningDomain.Combat
                && action == (int)DecisionLearningAction.CombatStoneAim) return "StoneAim";
            if (domain == (int)DecisionLearningDomain.Combat
                && action == (int)DecisionLearningAction.CombatRangedAim) return "RangedAim";
            if (domain == (int)DecisionLearningDomain.Navigation
                && action == (int)DecisionLearningAction.NavigationWaterTransition) return "WaterTransition";
            switch ((DecisionLearningAction)action)
            {
                case DecisionLearningAction.Walk: return "Walk";
                case DecisionLearningAction.Leap: return "Leap";
                case DecisionLearningAction.Climb: return "Climb";
                case DecisionLearningAction.Door: return "Door";
                case DecisionLearningAction.Melee: return "Melee";
                case DecisionLearningAction.Bow: return "Bow";
                case DecisionLearningAction.Flee: return "Flee";
                case DecisionLearningAction.Separate: return "Separate";
                case DecisionLearningAction.SurvivalHealthRetreat: return "HealthRetreat";
                case DecisionLearningAction.SurvivalMedicalCare: return "MedicalCare";
                case DecisionLearningAction.SurvivalWaterEscape: return "WaterEscape";
                case DecisionLearningAction.SurvivalStormSafety: return "StormSafety";
                case DecisionLearningAction.SurvivalRescue: return "Rescue";
                case DecisionLearningAction.SurvivalRecovery: return "Recovery";
                case DecisionLearningAction.HarvestGrass: return "Grass";
                case DecisionLearningAction.CombatTargetPriority: return "Target";
                default: return "Other";
            }
        }

        int CountReadyActions(int domain)
        {
            int count = 0;
            for (int a = 0; a < ActionCount; a++)
                if (actionSamples[domain, a] >= MinSamplesPerAction
                    && actionFailures[domain, a] >= MinFailuresPerAction
                    && actionSuccesses[domain, a] >= MinSuccessesPerAction) count++;
            return count;
        }

        public byte[] Serialize()
        {
            using (var raw = new MemoryStream())
            {
                using (var writer = new BinaryWriter(raw, Encoding.UTF8, true))
                {
                    writer.Write(Magic);
                    writer.Write(FormatVersion);
                    writer.Write(model.Step);
                    WriteFloatArray(writer, model.W1); WriteFloatArray(writer, model.B1);
                    WriteFloatArray(writer, model.W2); WriteFloatArray(writer, model.B2);
                    WriteFloatArray(writer, model.W3); WriteFloatArray(writer, model.B3);
                    WriteFloatArray(writer, model.M1); WriteFloatArray(writer, model.V1);
                    WriteFloatArray(writer, model.MB1); WriteFloatArray(writer, model.VB1);
                    WriteFloatArray(writer, model.M2); WriteFloatArray(writer, model.V2);
                    WriteFloatArray(writer, model.MB2); WriteFloatArray(writer, model.VB2);
                    WriteFloatArray(writer, model.M3); WriteFloatArray(writer, model.V3);
                    WriteFloatArray(writer, model.MB3); WriteFloatArray(writer, model.VB3);
                    WriteMetricsAndExperiences(writer);
                }
                using (var compressed = new MemoryStream())
                {
                    using (var deflate = new DeflateStream(compressed, CompressionLevel.Optimal, true))
                    {
                        byte[] bytes = raw.ToArray();
                        deflate.Write(bytes, 0, bytes.Length);
                    }
                    return compressed.ToArray();
                }
            }
        }

        static void WriteFloatArray(BinaryWriter writer, float[] values)
        {
            for (int i = 0; i < values.Length; i++) writer.Write(values[i]);
        }

        static void ReadFloatArray(BinaryReader reader, float[] values)
        {
            for (int i = 0; i < values.Length; i++) values[i] = ReadFinite(reader);
        }

        void WriteMetricsAndExperiences(BinaryWriter writer)
        {
            for (int d = 0; d < DomainCount; d++)
            {
                writer.Write(trainingSteps[d]);
                writer.Write(brierSum[d]);
                writer.Write(brierCount[d]);
                writer.Write(predictionCalls[d]);
                writer.Write(costAdjustments[d]);
                writer.Write(decisionChanges[d]);
            }
            for (int d = 0; d < DomainCount; d++)
            for (int a = 0; a < ActionCount; a++)
            for (int o = 0; o < OutcomeCount; o++) writer.Write(outcomeCounts[d, a, o]);
            for (int d = 0; d < DomainCount; d++)
            {
                int count = domainSamples[d];
                writer.Write(count);
                int first = (nextDomainIndex[d] - count + DomainExperienceCapacity)
                    % DomainExperienceCapacity;
                int domainBase = d * DomainExperienceCapacity;
                for (int i = 0; i < count; i++)
                {
                    int globalIndex = domainBase + ((first + i) % DomainExperienceCapacity);
                    writer.Write(experiences, globalIndex * InputCount, InputCount);
                    writer.Write(experienceFailed[globalIndex]);
                    writer.Write(experienceSeverity[globalIndex]);
                }
            }
        }

        public bool Deserialize(byte[] data)
        {
            Reset();
            if (data == null || data.Length == 0) return false;
            try
            {
                byte[] rawBytes;
                int deserializedVersion = 0;
                using (var input = new MemoryStream(data))
                using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    byte[] buffer = new byte[8192];
                    int read;
                    // 150.050 muestras x 80 entradas, más etiquetas y estado Adam,
                    // permanecen dentro del límite acotado de 16 MiB.
                    while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (output.Length + read > 16 * 1024 * 1024) return FailDeserialize();
                        output.Write(buffer, 0, read);
                    }
                    rawBytes = output.ToArray();
                }

                using (var raw = new MemoryStream(rawBytes))
                using (var reader = new BinaryReader(raw, Encoding.UTF8, true))
                {
                    if (reader.ReadInt32() != Magic) return FailDeserialize();
                    int version = reader.ReadInt32();
                    deserializedVersion = version;
                    if (version == LegacyFormatVersion) return DeserializeLegacy(reader, raw);
                    if (version == PreviousFormatVersion) return DeserializePreviousV2(reader, raw);
                    if (version == Version3FormatVersion) return DeserializeVersion3(reader, raw);
                    if (version != Version4FormatVersion && version != Version5FormatVersion
                        && version != Version6FormatVersion && version != Version7FormatVersion
                        && version != Version8FormatVersion && version != Version9FormatVersion
                        && version != Version10FormatVersion && version != FormatVersion)
                        return FailDeserialize();

                    bool currentInputLayout = version == FormatVersion;
                    bool version10InputLayout = version == Version10FormatVersion;
                    bool version9InputLayout = version == Version9FormatVersion;
                    bool version8InputLayout = version == Version8FormatVersion;
                    if (version >= Version6FormatVersion)
                    {
                        model.Step = Math.Max(0L, reader.ReadInt64());
                        if (currentInputLayout || version10InputLayout) ReadFloatArray(reader, model.W1);
                        else if (version9InputLayout) ReadExpandedVersion9InputMatrix(reader, model.W1);
                        else if (version8InputLayout) ReadExpandedVersion8InputMatrix(reader, model.W1);
                        else ReadExpandedInputMatrix(reader, model.W1);
                        ReadFloatArray(reader, model.B1);
                        ReadFloatArray(reader, model.W2); ReadFloatArray(reader, model.B2);
                        ReadFloatArray(reader, model.W3); ReadFloatArray(reader, model.B3);
                        if (currentInputLayout || version10InputLayout) ReadFloatArray(reader, model.M1);
                        else if (version9InputLayout) ReadExpandedVersion9InputMatrix(reader, model.M1);
                        else if (version8InputLayout) ReadExpandedVersion8InputMatrix(reader, model.M1);
                        else ReadExpandedInputMatrix(reader, model.M1);
                        if (currentInputLayout || version10InputLayout) ReadFloatArray(reader, model.V1);
                        else if (version9InputLayout) ReadExpandedVersion9InputMatrix(reader, model.V1);
                        else if (version8InputLayout) ReadExpandedVersion8InputMatrix(reader, model.V1);
                        else ReadExpandedInputMatrix(reader, model.V1);
                        ReadFloatArray(reader, model.MB1); ReadFloatArray(reader, model.VB1);
                        ReadFloatArray(reader, model.M2); ReadFloatArray(reader, model.V2);
                        ReadFloatArray(reader, model.MB2); ReadFloatArray(reader, model.VB2);
                        ReadFloatArray(reader, model.M3); ReadFloatArray(reader, model.V3);
                        ReadFloatArray(reader, model.MB3); ReadFloatArray(reader, model.VB3);
                    }
                    else
                    {
                        // v4/v5 tenían cuatro redes separadas. Se consumen y validan sus
                        // matrices antiguas; no se promedian pesos incompatibles.
                        DiscardLegacyDomainModels(reader, Version7InputCount, 32, LegacyDomainCount);
                    }

                    bool typedOutcomes = version >= Version5FormatVersion
                        && version < Version7FormatVersion;
                    int storedDomainCount = (currentInputLayout || version10InputLayout
                        || version9InputLayout || version8InputLayout)
                        ? DomainCount : LegacyDomainCount;
                    int maxDomainSamples = currentInputLayout ? DomainExperienceCapacity
                        : (version10InputLayout || version9InputLayout || version8InputLayout)
                            ? Version10DomainExperienceCapacity
                        : version == Version7FormatVersion ? Version7DomainExperienceCapacity
                        : LegacyDomainExperienceCapacity;
                    int storedInputCount = currentInputLayout ? InputCount
                        : version10InputLayout ? Version10InputCount
                        : version9InputLayout ? Version9InputCount
                        : version8InputLayout ? Version8InputCount : Version7InputCount;
                    ReadMetricsAndExperiences(reader, raw, typedOutcomes, maxDomainSamples,
                        storedDomainCount, storedInputCount);
                    if (raw.Position != raw.Length) return FailDeserialize();
                }

                bool preserveSurvival = deserializedVersion >= Version5FormatVersion;
                SanitizeRetiredLearningState(preserveSurvival);
                RebuildActionPrototypes();
                if (deserializedVersion < Version6FormatVersion) RebuildSharedNetworkFromReplay();
                // v6-v11 conservan pesos y Adam. La migración v10 -> v11 cambia
                // únicamente el límite del replay, sin reiniciar matrices ni optimizador.
                // Las migraciones antiguas amplían solo las
                // entradas semánticas nuevas con valores neutrales, preservando lo aprendido.
                migratedFromLegacy = deserializedVersion < FormatVersion;
                dirty = migratedFromLegacy;
                return true;
            }
            catch
            {
                Reset();
                return false;
            }
        }

        void ReadExpandedInputMatrix(BinaryReader reader, float[] destination)
        {
            Array.Clear(destination, 0, destination.Length);
            for (int oldInput = 0; oldInput < Version7InputCount; oldInput++)
            {
                int newInput = oldInput < LegacyDomainCount ? oldInput : oldInput + 1;
                for (int h = 0; h < Hidden1Count; h++)
                    destination[newInput * Hidden1Count + h] = ReadFinite(reader);
            }
        }

        void ReadExpandedVersion9InputMatrix(BinaryReader reader, float[] destination)
        {
            Array.Clear(destination, 0, destination.Length);
            for (int oldInput = 0; oldInput < Version9InputCount; oldInput++)
            for (int h = 0; h < Hidden1Count; h++)
                destination[oldInput * Hidden1Count + h] = ReadFinite(reader);
        }

        void ReadExpandedVersion8InputMatrix(BinaryReader reader, float[] destination)
        {
            Array.Clear(destination, 0, destination.Length);
            for (int oldInput = 0; oldInput < Version8InputCount; oldInput++)
            for (int h = 0; h < Hidden1Count; h++)
                destination[oldInput * Hidden1Count + h] = ReadFinite(reader);
        }

        static byte[] ExpandVersion9Sample(byte[] previous)
        {
            if (previous == null || previous.Length != Version9InputCount)
                throw new InvalidDataException("Invalid v9 input vector");
            byte[] expanded = new byte[InputCount];
            Array.Copy(previous, expanded, previous.Length);
            return expanded;
        }

        static byte[] ExpandVersion8Sample(byte[] previous)
        {
            if (previous == null || previous.Length != Version8InputCount)
                throw new InvalidDataException("Invalid v8 input vector");
            byte[] expanded = new byte[InputCount];
            Array.Copy(previous, expanded, previous.Length);
            return expanded;
        }

        static byte[] ExpandVersion7Sample(byte[] previous)
        {
            if (previous == null || previous.Length != Version7InputCount)
                throw new InvalidDataException("Invalid v7 input vector");
            byte[] expanded = new byte[InputCount];
            Array.Copy(previous, 0, expanded, 0, LegacyDomainCount);
            // El índice 4 es el nuevo one-hot del dominio Dialogue y comienza neutral.
            Array.Copy(previous, LegacyDomainCount, expanded, LegacyDomainCount + 1,
                previous.Length - LegacyDomainCount);
            return expanded;
        }

        void DiscardLegacyDomainModels(BinaryReader reader, int oldInputCount, int oldHidden,
            int oldDomainCount)
        {
            for (int d = 0; d < oldDomainCount; d++)
            {
                for (int i = 0; i < oldInputCount; i++)
                for (int h = 0; h < oldHidden; h++) ReadFinite(reader);
                for (int h = 0; h < oldHidden; h++) ReadFinite(reader);
                for (int h = 0; h < oldHidden; h++)
                for (int o = 0; o < OutputCount; o++) ReadFinite(reader);
                for (int o = 0; o < OutputCount; o++) ReadFinite(reader);
            }
        }

        void ReadMetricsAndExperiences(BinaryReader reader, MemoryStream raw, bool typedOutcomes,
            int maxDomainSamples, int storedDomainCount, int storedInputCount)
        {
            for (int d = 0; d < storedDomainCount; d++)
            {
                trainingSteps[d] = Math.Max(0L, reader.ReadInt64());
                brierSum[d] = Math.Max(0d, ReadFiniteDouble(reader));
                brierCount[d] = Math.Max(0L, reader.ReadInt64());
                predictionCalls[d] = Math.Max(0L, reader.ReadInt64());
                costAdjustments[d] = Math.Max(0L, reader.ReadInt64());
                decisionChanges[d] = Math.Max(0L, reader.ReadInt64());
            }
            for (int d = 0; d < storedDomainCount; d++)
            for (int a = 0; a < ActionCount; a++)
            for (int o = 0; o < OutcomeCount; o++)
            {
                long count = reader.ReadInt64();
                if (count < 0) throw new InvalidDataException("Negative outcome counter");
                outcomeCounts[d, a, o] = count;
            }
            for (int d = 0; d < storedDomainCount; d++)
            {
                int count = reader.ReadInt32();
                if (count < 0 || count > maxDomainSamples) throw new InvalidDataException("Invalid replay count");
                for (int i = 0; i < count; i++)
                {
                    byte[] sample = reader.ReadBytes(storedInputCount);
                    int trailing = typedOutcomes ? 3 : 2;
                    if (sample.Length != storedInputCount || raw.Position + trailing > raw.Length)
                        throw new InvalidDataException("Truncated replay sample");
                    bool failed = reader.ReadBoolean();
                    byte severity = reader.ReadByte();
                    DecisionLearningOutcome outcome = typedOutcomes
                        ? (DecisionLearningOutcome)reader.ReadByte()
                        : failed ? DecisionLearningOutcome.LegacyFailure : DecisionLearningOutcome.LegacySuccess;
                    // v5-v7 almacenaban cuatro dominios y el bloque de acciones
                    // comenzaba en el índice 4. Leer con la plantilla actual de cinco
                    // dominios antes de ExpandVersion7Sample desplazaría la acción una
                    // posición y podría rechazar replay histórico válido.
                    int sampleDomain = storedInputCount == Version7InputCount
                        ? ReadLegacyDomain(sample, 0) : ReadDomain(sample, 0);
                    int sampleAction = storedInputCount == Version7InputCount
                        ? ReadLegacyAction(sample, 0) : ReadAction(sample, 0);
                    if ((int)outcome < 0 || (int)outcome >= OutcomeCount
                        || sampleDomain != d
                        || !IsTrainableOutcome(sampleDomain, sampleAction, outcome)
                        || IsFailureOutcome(sampleDomain, sampleAction, outcome) != failed)
                        throw new InvalidDataException("Invalid replay outcome");
                    if (storedInputCount == Version7InputCount)
                        sample = ExpandVersion7Sample(sample);
                    else if (storedInputCount == Version8InputCount)
                        sample = ExpandVersion8Sample(sample);
                    else if (storedInputCount == Version9InputCount)
                        sample = ExpandVersion9Sample(sample);
                    InsertLoadedExperience(sample, failed, severity, d, outcome, false);
                }
            }
        }

        bool DeserializeVersion3(BinaryReader reader, MemoryStream raw)
        {
            try
            {
                DiscardLegacyDomainModels(reader, Version7InputCount, 32, LegacyDomainCount);
                for (int d = 0; d < LegacyDomainCount; d++)
                {
                    trainingSteps[d] = Math.Max(0L, reader.ReadInt64());
                    brierSum[d] = Math.Max(0d, ReadFiniteDouble(reader));
                    brierCount[d] = Math.Max(0L, reader.ReadInt64());
                    predictionCalls[d] = Math.Max(0L, reader.ReadInt64());
                    costAdjustments[d] = Math.Max(0L, reader.ReadInt64());
                    decisionChanges[d] = Math.Max(0L, reader.ReadInt64());
                }
                for (int d = 0; d < LegacyDomainCount; d++)
                {
                    int count = reader.ReadInt32();
                    if (count < 0 || count > LegacyDomainExperienceCapacity) return FailDeserialize();
                    for (int i = 0; i < count; i++)
                    {
                        byte[] sample = reader.ReadBytes(Version7InputCount);
                        if (sample.Length != Version7InputCount || raw.Position + 2 > raw.Length)
                            return FailDeserialize();
                        bool failed = reader.ReadBoolean();
                        byte severity = reader.ReadByte();
                        DecisionLearningOutcome legacyOutcome = failed
                            ? DecisionLearningOutcome.LegacyFailure : DecisionLearningOutcome.LegacySuccess;
                        sample = ExpandVersion7Sample(sample);
                        InsertLoadedExperience(sample, failed, severity, d, legacyOutcome, true);
                    }
                }
                if (raw.Position != raw.Length) return FailDeserialize();
                SanitizeRetiredLearningState(false);
                RebuildActionPrototypes();
                RebuildSharedNetworkFromReplay();
                migratedFromLegacy = true;
                dirty = true;
                return true;
            }
            catch
            {
                Reset();
                return false;
            }
        }

        /// <summary>
        /// Migra el formato v2 (44 entradas) al contexto histórico de 55 entradas.
        /// Las matrices antiguas por dominio se consumen y validan, y la red compartida
        /// se reconstruye desde el replay conservado; las diez entradas nuevas comienzan
        /// como desconocidas/neutral en las muestras históricas.
        /// </summary>
        bool DeserializePreviousV2(BinaryReader reader, MemoryStream raw)
        {
            try
            {
                DiscardLegacyDomainModels(reader, PreviousInputCount, 32, LegacyDomainCount);

                for (int d = 0; d < LegacyDomainCount; d++)
                {
                    trainingSteps[d] = Math.Max(0L, reader.ReadInt64());
                    brierSum[d] = Math.Max(0d, ReadFiniteDouble(reader));
                    brierCount[d] = Math.Max(0L, reader.ReadInt64());
                    predictionCalls[d] = Math.Max(0L, reader.ReadInt64());
                    costAdjustments[d] = Math.Max(0L, reader.ReadInt64());
                    decisionChanges[d] = Math.Max(0L, reader.ReadInt64());
                }

                for (int d = 0; d < LegacyDomainCount; d++)
                {
                    int count = reader.ReadInt32();
                    if (count < 0 || count > LegacyDomainExperienceCapacity) return FailDeserialize();
                    for (int i = 0; i < count; i++)
                    {
                        byte[] previous = reader.ReadBytes(PreviousInputCount);
                        if (previous.Length != PreviousInputCount || raw.Position + 2 > raw.Length)
                            return FailDeserialize();
                        bool failed = reader.ReadBoolean();
                        byte severity = reader.ReadByte();
                        var expanded = new byte[Version7InputCount];
                        Array.Copy(previous, expanded, PreviousInputCount);
                        // Contexto desconocido de los NPC anteriores: no inventar
                        // profesión ni equipo; las nuevas muestras enseñarán esas variables.
                        InsertLoadedExperience(ExpandVersion7Sample(expanded), failed, severity, d, failed ? DecisionLearningOutcome.LegacyFailure : DecisionLearningOutcome.LegacySuccess, true);
                    }
                }
                if (raw.Position != raw.Length) return FailDeserialize();

                SanitizeRetiredLearningState(false);
                RebuildActionPrototypes();
                RebuildSharedNetworkFromReplay();
                migratedFromLegacy = true;
                dirty = true;
                return true;
            }
            catch
            {
                Reset();
                return false;
            }
        }

        bool DeserializeLegacy(BinaryReader reader, MemoryStream raw)
        {
            try
            {
                int count = reader.ReadInt32();
                if (count < 0 || count > LegacyExperienceCapacity) return FailDeserialize();
                // El modelo histórico compartido de 36x16 se descarta después de validar su
                // longitud; la nueva red 59-64-32 se reconstruye desde las experiencias.
                for (int i = 0; i < LegacyInputCount; i++)
                for (int h = 0; h < LegacyHiddenCount; h++) ReadFinite(reader);
                for (int h = 0; h < LegacyHiddenCount; h++) ReadFinite(reader);
                for (int h = 0; h < LegacyHiddenCount; h++) ReadFinite(reader);
                ReadFinite(reader);

                byte[] expanded = new byte[Version7InputCount];
                for (int i = 0; i < count; i++)
                {
                    byte[] legacy = reader.ReadBytes(LegacyInputCount);
                    if (legacy.Length != LegacyInputCount || raw.Position >= raw.Length)
                        return FailDeserialize();
                    bool failed = reader.ReadBoolean();
                    int domain = ReadLegacyDomain(legacy, 0);
                    int action = ReadLegacyAction(legacy, 0);
                    // Algunas etiquetas históricas no representan acciones activas en esta
                    // versión. Se descartan durante la migración para que no entrenen modelos
                    // que ya no tienen un consumidor.
                    // Se mantienen reservados los índices antiguos para no desplazar los
                    // vectores persistidos, pero no se vuelven a cargar muestras de esos
                    // dominios/acciones retirados.
                    if (domain < 0 || domain >= LegacyDomainCount || action < 0 || action >= ActionCount
                        || domain == (int)DecisionLearningDomain.Survival
                        // En los formatos legacy, los slots 8-10 y 12-14
                        // pertenecían a experimentos retirados. No deben migrarse
                        // como experiencias del nuevo motor Survival.
                        || (action >= 8 && action <= 10)
                        || (action >= 12 && action <= 14)
                        || (domain == (int)DecisionLearningDomain.Combat && action == (int)DecisionLearningAction.Bow)) continue;

                    // Primero reconstruir el vector v7 antiguo sin desplazarlo: dominio
                    // 0-3, acciones 4-19 y contexto desde 20. Después ExpandVersion7Sample
                    // inserta exactamente una nueva entrada de dominio en el índice 4.
                    Array.Copy(legacy, expanded, LegacyInputCount);
                    // Los contextos añadidos después del formato v1 usan valores neutrales
                    // solo cuando no existía una lectura equivalente en la muestra original.
                    expanded[36] = 128; // cobertura de percepción desconocida/neutral
                    expanded[37] = 0;   // densidad de peligros no observada
                    expanded[38] = 0;   // densidad de líquidos no observada
                    expanded[39] = 255; // salud propia por defecto
                    expanded[40] = 128; // salud objetivo desconocida
                    expanded[41] = 0;   // velocidad propia no medida
                    expanded[42] = 0;   // velocidad objetivo no medida
                    expanded[43] = 128; // calidad de acción neutral
                    InsertLoadedExperience(ExpandVersion7Sample(expanded), failed, failed ? (byte)140 : (byte)0, domain, failed ? DecisionLearningOutcome.LegacyFailure : DecisionLearningOutcome.LegacySuccess, true);
                }
                if (raw.Position != raw.Length) return FailDeserialize();

                SanitizeRetiredLearningState(false);
                RebuildActionPrototypes();
                RebuildSharedNetworkFromReplay();
                migratedFromLegacy = true;
                dirty = true;
                return true;
            }
            catch
            {
                Reset();
                return false;
            }
        }

        bool FailDeserialize()
        {
            Reset();
            return false;
        }

        static float ReadFinite(BinaryReader reader)
        {
            float value = reader.ReadSingle();
            if (float.IsNaN(value) || float.IsInfinity(value) || Math.Abs(value) > 100f)
                throw new InvalidDataException("Invalid neural weight");
            return value;
        }

        static double ReadFiniteDouble(BinaryReader reader)
        {
            double value = reader.ReadDouble();
            if (double.IsNaN(value) || double.IsInfinity(value) || Math.Abs(value) > 1e12d)
                throw new InvalidDataException("Invalid neural metric");
            return value;
        }

        void InsertLoadedExperience(byte[] sample, bool failed, byte severity, int expectedDomain,
            DecisionLearningOutcome outcome, bool countOutcome)
        {
            int domain = ReadDomain(sample, 0);
            int action = ReadAction(sample, 0);
            if (domain != expectedDomain || IsRetiredLearningPair(domain, action)
                || !IsTrainableOutcome(domain, action, outcome)
                || IsFailureOutcome(domain, action, outcome) != failed) return;
            if (countOutcome) outcomeCounts[domain, action, (int)outcome]++;
            int localIndex = nextDomainIndex[domain];
            int globalIndex = domain * DomainExperienceCapacity + localIndex;
            if (domainSamples[domain] >= DomainExperienceCapacity)
            {
                // El formato v1 guardaba el anillo cronológicamente. Si una acción/dominio
                // supera su nueva cuota, reemplazar la muestra más antigua y conservar las
                // experiencias más recientes, no las primeras que aparezcan en el archivo.
                int oldAction = ReadAction(experiences, globalIndex * InputCount);
                if (oldAction >= 0 && oldAction < ActionCount)
                {
                    actionSamples[domain, oldAction] = Math.Max(0, actionSamples[domain, oldAction] - 1);
                    if (experienceFailed[globalIndex])
                        actionFailures[domain, oldAction] = Math.Max(0, actionFailures[domain, oldAction] - 1);
                    else
                        actionSuccesses[domain, oldAction] = Math.Max(0, actionSuccesses[domain, oldAction] - 1);
                }
                if (experienceFailed[globalIndex]) domainFailures[domain] = Math.Max(0, domainFailures[domain] - 1);
                else domainSuccesses[domain] = Math.Max(0, domainSuccesses[domain] - 1);
                totalExperienceCount = Math.Max(0, totalExperienceCount - 1);
            }
            else domainSamples[domain]++;

            Array.Copy(sample, 0, experiences, globalIndex * InputCount, InputCount);
            experienceFailed[globalIndex] = failed;
            experienceSeverity[globalIndex] = failed ? severity : (byte)0;
            nextDomainIndex[domain] = (localIndex + 1) % DomainExperienceCapacity;
            totalExperienceCount++;
            if (failed) domainFailures[domain]++;
            else domainSuccesses[domain]++;
            actionSamples[domain, action]++;
            if (failed) actionFailures[domain, action]++;
            else actionSuccesses[domain, action]++;
        }

        void ResetExperienceMemory()
        {
            Array.Clear(experiences, 0, experiences.Length);
            Array.Clear(experienceFailed, 0, experienceFailed.Length);
            Array.Clear(experienceSeverity, 0, experienceSeverity.Length);
            Array.Clear(outcomeCounts, 0, outcomeCounts.Length);
            Array.Clear(domainSamples, 0, domainSamples.Length);
            Array.Clear(domainFailures, 0, domainFailures.Length);
            Array.Clear(domainSuccesses, 0, domainSuccesses.Length);
            Array.Clear(nextDomainIndex, 0, nextDomainIndex.Length);
            Array.Clear(actionSamples, 0, actionSamples.Length);
            Array.Clear(actionFailures, 0, actionFailures.Length);
            Array.Clear(actionSuccesses, 0, actionSuccesses.Length);
            Array.Clear(actionPrototypes, 0, actionPrototypes.Length);
            Array.Clear(actionPrototypeCounts, 0, actionPrototypeCounts.Length);
            totalExperienceCount = 0;
        }

        static int ReadDomain(float[] input)
        {
            if (input == null || input.Length < DomainCount) return -1;
            int best = 0;
            for (int i = 1; i < DomainCount; i++)
                if (input[i] > input[best]) best = i;
            return input[best] > 0f ? best : -1;
        }

        static int ReadDomain(byte[] input, int offset)
        {
            if (input == null || offset < 0 || offset + DomainCount > input.Length) return -1;
            int best = 0;
            for (int i = 1; i < DomainCount; i++)
                if (input[offset + i] > input[offset + best]) best = i;
            return input[offset + best] > 0 ? best : -1;
        }

        static int ReadAction(float[] input)
        {
            if (input == null || input.Length < ActionFeatureStart + ActionCount) return -1;
            int best = 0;
            for (int i = 1; i < ActionCount; i++)
                if (input[ActionFeatureStart + i] > input[ActionFeatureStart + best]) best = i;
            return input[ActionFeatureStart + best] > 0f ? best : -1;
        }

        static int ReadAction(byte[] input, int offset)
        {
            if (input == null || offset < 0 || offset + ActionFeatureStart + ActionCount > input.Length) return -1;
            int best = 0;
            for (int i = 1; i < ActionCount; i++)
                if (input[offset + ActionFeatureStart + i] > input[offset + ActionFeatureStart + best]) best = i;
            return input[offset + ActionFeatureStart + best] > 0 ? best : -1;
        }

        static int ReadLegacyDomain(byte[] input, int offset)
        {
            if (input == null || offset < 0 || offset + LegacyDomainCount > input.Length) return -1;
            int best = 0;
            for (int i = 1; i < LegacyDomainCount; i++)
                if (input[offset + i] > input[offset + best]) best = i;
            return input[offset + best] > 0 ? best : -1;
        }

        static int ReadLegacyAction(byte[] input, int offset)
        {
            if (input == null || offset < 0 || offset + LegacyDomainCount + ActionCount > input.Length) return -1;
            int best = 0;
            for (int i = 1; i < ActionCount; i++)
                if (input[offset + LegacyDomainCount + i] > input[offset + LegacyDomainCount + best]) best = i;
            return input[offset + LegacyDomainCount + best] > 0 ? best : -1;
        }

        static float Clamp01(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return 0f;
            return value < 0f ? 0f : value > 1f ? 1f : value;
        }

        static float Sigmoid(float value)
        {
            value = Math.Max(-20f, Math.Min(20f, value));
            return 1f / (1f + (float)Math.Exp(-value));
        }
    }
}
