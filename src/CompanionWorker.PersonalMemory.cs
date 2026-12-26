using System;
using System.Collections.Generic;
using System.Globalization;
using Vintagestory.API.Server;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        enum CompanionPersonalMemoryType : byte
        {
            KnockoutRecovered = 1,
            TemporalStormSurvived = 2,
            CombatAdaptedToMelee = 3,
            WaterEscapeCompleted = 4,
            HarvestCompleted = 5
        }

        sealed class CompanionPersonalMemoryEntry
        {
            public CompanionPersonalMemoryType Type;
            public double EventDay;
            public double AvailableAfterDay;
            public double DurationDays;
            public bool Mentioned;
        }

        const string PersonalMemoryAttribute = "companionsmod:personalMemory:v1";
        const string KnockoutMemoryPendingAttribute = "companionsmod:personalMemory:knockoutPending";
        const string StormMemoryPendingAttribute = "companionsmod:personalMemory:stormPending";
        const string StormMemoryStartDayAttribute = "companionsmod:personalMemory:stormStartDay";
        const int MaxPersonalMemories = 12;
        const double PersonalMemoryMinimumDelayDays = 0.04d;

        readonly List<CompanionPersonalMemoryEntry> personalMemories = new List<CompanionPersonalMemoryEntry>();
        bool personalMemoriesLoaded;

        void MarkKnockoutMemoryPending()
        {
            if (entity?.Attributes == null || !comp.IsHired) return;
            entity.Attributes.SetBool(KnockoutMemoryPendingAttribute, true);
        }

        void CompleteKnockoutPersonalMemory()
        {
            if (entity?.Attributes == null
                || !entity.Attributes.GetBool(KnockoutMemoryPendingAttribute, false)) return;
            // No borrar el marcador hasta que el recuerdo haya quedado escrito.
            // Si el calendario no está disponible durante la transición, se reintentará.
            if (RecordPersonalMemory(CompanionPersonalMemoryType.KnockoutRecovered, 0d))
                entity.Attributes.RemoveAttribute(KnockoutMemoryPendingAttribute);
        }

        void MarkTemporalStormMemoryPending(double startDay)
        {
            if (entity?.Attributes == null || !comp.IsHired) return;
            if (entity.Attributes.GetBool(StormMemoryPendingAttribute, false)) return;
            entity.Attributes.SetDouble(StormMemoryStartDayAttribute, startDay);
            entity.Attributes.SetBool(StormMemoryPendingAttribute, true);
        }

        void CompleteTemporalStormPersonalMemory(double endDay)
        {
            if (entity?.Attributes == null
                || !entity.Attributes.GetBool(StormMemoryPendingAttribute, false)) return;
            double startDay = entity.Attributes.GetDouble(StormMemoryStartDayAttribute, endDay);
            double duration = Math.Max(0d, Math.Min(2d, endDay - startDay));
            // Mantener ambos marcadores si todavía no es posible persistir el evento.
            if (RecordPersonalMemory(CompanionPersonalMemoryType.TemporalStormSurvived, duration))
            {
                entity.Attributes.RemoveAttribute(StormMemoryPendingAttribute);
                entity.Attributes.RemoveAttribute(StormMemoryStartDayAttribute);
            }
        }

        bool RecordPersonalMemory(CompanionPersonalMemoryType type, double durationDays)
        {
            // El acontecimiento fue marcado mientras estaba contratado. Aunque el
            // contrato termine antes de recuperarse/acabar la tormenta, no debe perderse.
            if (entity?.Attributes == null || sapi?.World?.Calendar == null) return false;
            EnsurePersonalMemoriesLoaded();

            double day = sapi.World.Calendar.TotalDays;
            long dayBucket = (long)Math.Floor(day);
            // Un mismo acontecimiento puede notificarse desde varios callbacks del
            // mismo ciclo. Conservar una sola experiencia por tipo y día evita spam.
            foreach (CompanionPersonalMemoryEntry existing in personalMemories)
                if (existing.Type == type && (long)Math.Floor(existing.EventDay) == dayBucket)
                    return true;

            personalMemories.Add(new CompanionPersonalMemoryEntry
            {
                Type = type,
                EventDay = day,
                AvailableAfterDay = day + PersonalMemoryMinimumDelayDays,
                DurationDays = Math.Max(0d, Math.Min(2d, durationDays)),
                Mentioned = false
            });

            while (personalMemories.Count > MaxPersonalMemories)
            {
                int removeIndex = personalMemories.FindIndex(entry => entry.Mentioned);
                if (removeIndex < 0) removeIndex = 0;
                personalMemories.RemoveAt(removeIndex);
            }

            SavePersonalMemories();
            string description;
            switch (type)
            {
                case CompanionPersonalMemoryType.KnockoutRecovered:
                    description = "me recuperé después de quedar en agonía";
                    break;
                case CompanionPersonalMemoryType.TemporalStormSurvived:
                    description = "sobreviví a una tormenta temporal confirmada";
                    break;
                case CompanionPersonalMemoryType.CombatAdaptedToMelee:
                    description = "cambié a melee después de fallos de arco confirmados y una ruta A* válida";
                    break;
                case CompanionPersonalMemoryType.WaterEscapeCompleted:
                    description = "salí del agua después de confirmar tierra firme";
                    break;
                case CompanionPersonalMemoryType.HarvestCompleted:
                    description = "terminé una recolección y confirmé la descarga del botín";
                    break;
                default:
                    description = "viví una experiencia personal confirmada";
                    break;
            }
            Log("memoria personal registrada: " + description);
            return true;
        }

        void EnsurePersonalMemoriesLoaded()
        {
            if (personalMemoriesLoaded) return;
            personalMemoriesLoaded = true;
            personalMemories.Clear();
            string raw = entity?.Attributes?.GetString(PersonalMemoryAttribute, "") ?? "";
            if (string.IsNullOrWhiteSpace(raw)) return;

            string[] sections = raw.Split('|');
            if (sections.Length != 2 || sections[0] != "1") return;
            string[] records = sections[1].Split(';');
            foreach (string record in records)
            {
                if (string.IsNullOrWhiteSpace(record)) continue;
                string[] fields = record.Split(',');
                if (fields.Length != 5
                    || !byte.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte typeValue)
                    || !Enum.IsDefined(typeof(CompanionPersonalMemoryType), typeValue)
                    || !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double eventDay)
                    || !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double availableDay)
                    || !double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double duration)
                    || (fields[4] != "0" && fields[4] != "1")) continue;
                if (double.IsNaN(eventDay) || double.IsInfinity(eventDay)
                    || double.IsNaN(availableDay) || double.IsInfinity(availableDay)
                    || double.IsNaN(duration) || double.IsInfinity(duration)) continue;

                personalMemories.Add(new CompanionPersonalMemoryEntry
                {
                    Type = (CompanionPersonalMemoryType)typeValue,
                    EventDay = Math.Max(0d, eventDay),
                    AvailableAfterDay = Math.Max(eventDay, availableDay),
                    DurationDays = Math.Max(0d, Math.Min(2d, duration)),
                    Mentioned = fields[4] == "1"
                });
            }

            if (personalMemories.Count > MaxPersonalMemories)
                personalMemories.RemoveRange(0, personalMemories.Count - MaxPersonalMemories);
        }

        void SavePersonalMemories()
        {
            if (entity?.Attributes == null) return;
            var records = new List<string>(personalMemories.Count);
            foreach (CompanionPersonalMemoryEntry entry in personalMemories)
            {
                records.Add(((byte)entry.Type).ToString(CultureInfo.InvariantCulture) + ","
                    + entry.EventDay.ToString("R", CultureInfo.InvariantCulture) + ","
                    + entry.AvailableAfterDay.ToString("R", CultureInfo.InvariantCulture) + ","
                    + entry.DurationDays.ToString("R", CultureInfo.InvariantCulture) + ","
                    + (entry.Mentioned ? "1" : "0"));
            }
            entity.Attributes.SetString(PersonalMemoryAttribute, "1|" + string.Join(";", records));
        }

        bool TryChoosePersonalMemory(IServerPlayer owner, out CompanionPersonalMemoryEntry selected,
            out DecisionLearningAction selectedAction, out float[] selectedFeatures, out double eventAgeDays)
        {
            selected = null;
            selectedAction = DecisionLearningAction.DialogueNearDeath;
            selectedFeatures = null;
            eventAgeDays = 0d;
            if (owner?.Entity == null || sapi?.World?.Calendar == null) return false;
            EnsurePersonalMemoriesLoaded();

            double currentDay = sapi.World.Calendar.TotalDays;
            double bestPredictedFailure = double.MaxValue;
            bool hasPredictedCandidate = false;
            double oldestDay = double.MaxValue;
            CompanionPersonalMemoryEntry fallback = null;
            DecisionLearningAction fallbackAction = DecisionLearningAction.DialogueNearDeath;
            float[] fallbackFeatures = null;

            foreach (CompanionPersonalMemoryEntry entry in personalMemories)
            {
                if (entry.Mentioned || currentDay < entry.AvailableAfterDay) continue;
                DecisionLearningAction action;
                switch (entry.Type)
                {
                    case CompanionPersonalMemoryType.KnockoutRecovered:
                        action = DecisionLearningAction.DialogueNearDeath;
                        break;
                    case CompanionPersonalMemoryType.TemporalStormSurvived:
                        action = DecisionLearningAction.DialogueTemporalStorm;
                        break;
                    case CompanionPersonalMemoryType.CombatAdaptedToMelee:
                    case CompanionPersonalMemoryType.WaterEscapeCompleted:
                    case CompanionPersonalMemoryType.HarvestCompleted:
                        action = DecisionLearningAction.DialogueContext;
                        break;
                    default:
                        continue;
                }

                double ageDays = Math.Max(0d, currentDay - entry.EventDay);
                float[] features = BuildDialogueDecisionFeatures(action, owner, ageDays, personalMemories.Count, entry.DurationDays);
                if (fallback == null || entry.EventDay < oldestDay)
                {
                    fallback = entry;
                    fallbackAction = action;
                    fallbackFeatures = features;
                    oldestDay = entry.EventDay;
                }

                if (TryPredictDialogueFailure(features, out float failureProbability, out float confidence)
                    && confidence >= 0.30f)
                {
                    if (!hasPredictedCandidate || failureProbability < bestPredictedFailure)
                    {
                        hasPredictedCandidate = true;
                        bestPredictedFailure = failureProbability;
                        selected = entry;
                        selectedAction = action;
                        selectedFeatures = features;
                        eventAgeDays = ageDays;
                    }
                }
            }

            if (hasPredictedCandidate) return true;
            if (fallback == null) return false;
            selected = fallback;
            selectedAction = fallbackAction;
            selectedFeatures = fallbackFeatures;
            eventAgeDays = Math.Max(0d, currentDay - fallback.EventDay);
            return true;
        }

        void MarkPersonalMemoryMentioned(CompanionPersonalMemoryEntry entry)
        {
            if (entry == null) return;
            EnsurePersonalMemoriesLoaded();
            entry.Mentioned = true;
            SavePersonalMemories();
        }

        int CountUnmentionedPersonalMemories()
        {
            EnsurePersonalMemoriesLoaded();
            int count = 0;
            foreach (CompanionPersonalMemoryEntry entry in personalMemories)
                if (!entry.Mentioned) count++;
            return count;
        }
    }
}
