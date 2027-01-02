using System;

namespace CompanionsMod
{
    /// <summary>Seis comentarios breves para el compañero mientras viaja como pasajero en un barco.</summary>
    internal static class CompanionBoatRideDialogue
    {
        static readonly string[] SpanishLines =
        {
            "Desde el agua, hasta los lugares conocidos parecen nuevos. Me gusta este viaje.",
            "El agua parece tranquila desde aquí, pero prefiero no comprobar qué tan fría está.",
            "No pensé que acabaría viajando en barco. ¡Esto sí que cambia el camino!",
            "Mientras navegamos, echaré un vistazo a la orilla. Nunca se sabe qué puede aparecer.",
            "Espero que este bote aguante todo el trayecto; no tengo muchas ganas de volver a nadar.",
            "Es agradable avanzar sin tener que esquivar cada piedra del camino."
        };

        static readonly string[] EnglishLines =
        {
            "The world looks different from the water. I rather like this journey.",
            "The water looks calm from here, but I would rather not test how cold it is.",
            "I never expected to travel by boat. This makes the journey feel completely different!",
            "I will keep an eye on the shore while we sail. You never know what might appear.",
            "I hope this boat holds together for the whole trip. I am not eager to start swimming again.",
            "It is nice to make progress without having to dodge every stone along the path."
        };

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
