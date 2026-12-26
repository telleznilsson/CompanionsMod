using System;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        /// <summary>
        /// Generador composicional acotado: el modelo elige qué recuerdo real mencionar;
        /// este módulo combina fragmentos traducidos ligados al tipo de experiencia.
        /// No inventa entidades, lugares, resultados ni contenido de lore.
        /// </summary>
        bool TryBuildGeneratedExperiencePhrase(IServerPlayer owner,
            CompanionPersonalMemoryEntry memory, out string phrase)
        {
            phrase = null;
            if (owner == null || memory == null) return false;

            string bodySlug;
            switch (memory.Type)
            {
                case CompanionPersonalMemoryType.KnockoutRecovered:
                    bodySlug = "knockout";
                    break;
                case CompanionPersonalMemoryType.TemporalStormSurvived:
                    bodySlug = "storm";
                    break;
                case CompanionPersonalMemoryType.CombatAdaptedToMelee:
                    bodySlug = "combat-melee";
                    break;
                case CompanionPersonalMemoryType.WaterEscapeCompleted:
                    bodySlug = "water";
                    break;
                case CompanionPersonalMemoryType.HarvestCompleted:
                    bodySlug = "harvest";
                    break;
                default:
                    return false;
            }

            // Variación reproducible por recuerdo: evita repetir la misma combinación
            // para siempre sin depender de hashes de ejecución ni datos no persistidos.
            long daySeed = (long)Math.Max(0d, Math.Floor(memory.EventDay * 1000d));
            long seed = daySeed + (long)memory.Type * 7919L
                + (long)Math.Round(memory.DurationDays * 10000d)
                + personalMemories.Count * 104729L;
            int prefixIndex = (int)(seed % 4L) + 1;
            int bodyIndex = (int)((seed / 4L) % 3L) + 1;
            int endingIndex = (int)((seed / 12L) % 3L) + 1;

            string prefixKey = "dialogue-generated-prefix-" + prefixIndex.ToString("00");
            string bodyKey = "dialogue-generated-body-" + bodySlug + "-" + bodyIndex.ToString("00");
            string endingKey = "dialogue-generated-ending-" + endingIndex.ToString("00");
            string prefix = Lang.GetL(owner.LanguageCode, "companionsmod:" + prefixKey);
            string body = Lang.GetL(owner.LanguageCode, "companionsmod:" + bodyKey);
            string ending = Lang.GetL(owner.LanguageCode, "companionsmod:" + endingKey);

            if (IsMissingGeneratedPhrasePart(prefix, prefixKey)
                || IsMissingGeneratedPhrasePart(body, bodyKey)
                || IsMissingGeneratedPhrasePart(ending, endingKey))
            {
                sapi?.Logger?.Warning("[Companions] faltan fragmentos localizados para el generador de experiencias; se conserva el diálogo base");
                return false;
            }

            phrase = prefix.Trim().TrimEnd('.', '!', '?', ':') + " "
                + body.Trim().TrimEnd('.', '!', '?') + ". " + ending.Trim();
            return !string.IsNullOrWhiteSpace(phrase);
        }

        static bool IsMissingGeneratedPhrasePart(string value, string key)
        {
            return string.IsNullOrWhiteSpace(value)
                || value == "companionsmod:" + key
                || value.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        bool TrySendGeneratedExperiencePhrase(IServerPlayer owner,
            CompanionPersonalMemoryEntry memory)
        {
            if (!TryBuildGeneratedExperiencePhrase(owner, memory, out string phrase)) return false;
            owner.SendMessage(GlobalConstants.GeneralChatGroup,
                MyName() + ": «" + phrase + "»", EnumChatType.OthersMessage);
            QueueDialogueLearning(owner, "dialogue-generated-experience-" + ((byte)memory.Type).ToString("00"));
            Log("frase generada a partir de una experiencia confirmada: " + memory.Type);
            CompanionSounds.Talk(entity, "Idle");
            return true;
        }
    }
}
