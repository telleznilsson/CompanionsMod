using System;
using System.Collections.Generic;

namespace CompanionsMod
{
    /// <summary>Mensajes funcionales de desgaste; se agrupan en un único aviso diario.</summary>
    internal static class CompanionGearConditionDialogue
    {
        internal static string BuildLine(string languageCode, IList<string> categories)
        {
            bool spanish = !string.IsNullOrEmpty(languageCode)
                && languageCode.StartsWith("es", StringComparison.OrdinalIgnoreCase);

            if (categories == null || categories.Count == 0)
                return spanish
                    ? "Mi equipo necesita una revisión."
                    : "My equipment needs to be checked.";

            if (categories.Count == 1)
            {
                switch (categories[0])
                {
                    case "weapon":
                        return spanish
                            ? "Mi arma está a punto de romperse. ¿Podrías darme otra o reparar esta?"
                            : "My weapon is close to breaking. Could you give me another one or repair this one?";
                    case "bow":
                        return spanish
                            ? "Mi arco está a punto de romperse. ¿Podrías darme otro o reparar este?"
                            : "My bow is close to breaking. Could you give me another one or repair this one?";
                    case "shield":
                        return spanish
                            ? "Mi escudo está a punto de romperse. ¿Podrías darme otro o reparar este?"
                            : "My shield is close to breaking. Could you give me another one or repair this one?";
                    case "armor":
                        return spanish
                            ? "Una pieza de mi armadura está a punto de romperse. ¿Podrías repararla o darme una nueva?"
                            : "One piece of my armor is close to breaking. Could you repair it or give me a replacement?";
                }
            }

            var labels = new List<string>(categories.Count);
            foreach (string category in categories)
            {
                if (spanish)
                {
                    switch (category)
                    {
                        case "weapon": labels.Add("arma"); break;
                        case "bow": labels.Add("arco"); break;
                        case "shield": labels.Add("escudo"); break;
                        case "armor": labels.Add("armadura"); break;
                    }
                }
                else
                {
                    switch (category)
                    {
                        case "weapon": labels.Add("weapon"); break;
                        case "bow": labels.Add("bow"); break;
                        case "shield": labels.Add("shield"); break;
                        case "armor": labels.Add("armor"); break;
                    }
                }
            }

            string equipmentList = string.Join(spanish ? ", " : ", ", labels);
            return spanish
                ? "Varias piezas de mi equipo están a punto de romperse (" + equipmentList
                    + "). ¿Podrías repararlas o darme repuestos?"
                : "Several pieces of my equipment are close to breaking (" + equipmentList
                    + "). Could you repair them or give me replacements?";
        }
    }
}
