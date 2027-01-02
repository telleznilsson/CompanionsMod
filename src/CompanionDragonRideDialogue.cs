using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;

namespace CompanionsMod
{
    /// <summary>
    /// Frases ambientales para acompañantes que viajan como pasajeros en dragones adultos
    /// de Dragonology. No inspecciona el código privado del mod: usa el código de entidad
    /// público que el propio juego expone en Entity.Code.
    /// </summary>
    internal static class CompanionDragonRideDialogue
    {
        static readonly string[] SpanishLines =
        {
            "Volar en un dragón es increíble. ¡Todavía no me lo creo!",
            "Nunca pensé que viajaría sobre un dragón; parece un sueño.",
            "No voy a mentir: me da un poco de miedo mirar hacia abajo.",
            "¡Vamos rapidísimo! El viento casi no me deja pensar.",
            "Desde aquí arriba, el mundo parece diminuto.",
            "Espero que sepa adónde nos lleva... aunque confío en sus alas.",
            "Si alguien me hubiera dicho que acabaría volando en un dragón, no lo habría creído.",
            "Qué sensación tan extraña: una parte de mí está asustada y la otra no quiere aterrizar."
        };

        static readonly string[] EnglishLines =
        {
            "Flying on a dragon is incredible. I still can't believe this is happening!",
            "I never thought I'd travel on a dragon. It feels like a dream.",
            "I won't lie... I'm a little afraid to look down.",
            "Wow, we're moving fast! The wind is almost too loud to think.",
            "The world looks so tiny from up here.",
            "I hope it knows where we're going... though I trust those wings.",
            "If someone had told me I'd end up flying on a dragon, I wouldn't have believed them.",
            "What a strange feeling: part of me is scared, and the rest never wants to land."
        };

        internal static bool IsDragonologyAdult(Entity mountEntity)
        {
            string domain = mountEntity?.Code?.Domain;
            string path = mountEntity?.Code?.Path;
            return string.Equals(domain, "dragonology", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(path)
                && path.IndexOf("adult", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static int ChooseIndex(Random random, int previousIndex)
        {
            if (random == null) return 0;
            int index = random.Next(SpanishLines.Length);
            if (SpanishLines.Length > 1 && index == previousIndex)
                index = (index + 1 + random.Next(SpanishLines.Length - 1)) % SpanishLines.Length;
            return index;
        }

        internal static string GetLine(string languageCode, int index)
        {
            string[] lines = !string.IsNullOrEmpty(languageCode)
                && languageCode.StartsWith("es", StringComparison.OrdinalIgnoreCase)
                ? SpanishLines : EnglishLines;
            if (index < 0 || index >= lines.Length) return lines[0];
            return lines[index];
        }

        internal static int LineCount => SpanishLines.Length;
    }
}
