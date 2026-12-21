using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;

namespace CompanionsMod
{
    /// <summary>
    /// Amplía las listas de objetivos de las tareas de IA vanilla que ya reaccionan
    /// a jugadores. No crea tareas nuevas ni modifica distancias, velocidades,
    /// prioridades, daño o temporizadores de los animales.
    /// </summary>
    public partial class CompanionsModSystem
    {
        const string AnimalThreatHelperPath = "helper";

        static readonly HashSet<string> PlayerReactiveAnimalTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fleeentity",
            "seekentity",
            "meleeattack",
            "seektargetingentity"
        };

        public override void AssetsFinalize(ICoreAPI api)
        {
            // La selección de objetivos de criaturas es lógica de servidor. Aplicar
            // los cambios aquí, antes del spawn, evita tener que reconstruir tareas
            // de animales que ya se encuentren vivas.
            if (api == null || api.Side != EnumAppSide.Server || api.World == null) return;

            int changedEntityTypes = 0;
            int changedTasks = 0;
            int foundTasks = 0;
            var changesByTask = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (EntityProperties entityType in api.World.EntityTypes)
            {
                JsonObject[] behaviors = entityType.Server?.BehaviorsAsJsonObj;
                if (behaviors == null) continue;

                bool changedThisType = false;
                for (int i = 0; i < behaviors.Length; i++)
                {
                    JsonObject behavior = behaviors[i];
                    if (behavior == null || !string.Equals(behavior["code"].AsString(), "taskai", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!(behavior.Token["aitasks"] is JArray tasks)) continue;

                    foreach (JToken token in tasks)
                    {
                        if (!(token is JObject task)) continue;

                        string taskCode = task["code"]?.Value<string>();
                        if (string.IsNullOrEmpty(taskCode) || !PlayerReactiveAnimalTasks.Contains(taskCode))
                            continue;

                        foundTasks++;
                        if (!AddHelperIfTargetsPlayer(task)) continue;

                        changedThisType = true;
                        changedTasks++;
                        if (!changesByTask.ContainsKey(taskCode)) changesByTask[taskCode] = 0;
                        changesByTask[taskCode]++;
                    }
                }

                if (changedThisType) changedEntityTypes++;
            }

            if (changedTasks > 0)
            {
                string detail = string.Empty;
                foreach (KeyValuePair<string, int> pair in changesByTask)
                {
                    if (detail.Length > 0) detail += ", ";
                    detail += pair.Key + "=" + pair.Value;
                }

                api.Logger.Notification(
                    "[Companions] reacción animal del helper configurada en AssetsFinalize: "
                    + changedTasks + " tarea(s) modificada(s) en " + changedEntityTypes
                    + " tipo(s) de entidad (" + detail + "). Se conservan las distancias y parámetros vanilla.");
            }
            else
            {
                api.Logger.Warning(
                    "[Companions] reacción animal del helper: no se modificó ninguna tarea. "
                    + "Tareas reactivas encontradas=" + foundTasks
                    + "; comprobar los datos de IA de las entidades de esta versión del juego.");
            }
        }

        static bool AddHelperIfTargetsPlayer(JObject task)
        {
            JToken entityCodesToken = task["entityCodes"];

            // En las tareas vanilla sin entityCodes, el valor predeterminado es player.
            // Especificamos ambos códigos para no reemplazar ese comportamiento.
            if (entityCodesToken == null || entityCodesToken.Type == JTokenType.Null)
            {
                task["entityCodes"] = new JArray("player", AnimalThreatHelperPath);
                return true;
            }

            // La configuración vanilla utiliza una matriz. Si un mod proporciona
            // otro formato, lo dejamos intacto en lugar de sobrescribirlo.
            if (!(entityCodesToken is JArray codes)) return false;

            bool targetsPlayer = false;
            bool alreadyTargetsHelper = false;

            for (int i = 0; i < codes.Count; i++)
            {
                string code = codes[i]?.Type == JTokenType.String ? codes[i].Value<string>() : null;
                if (string.IsNullOrWhiteSpace(code)) continue;

                code = code.Trim();
                if (string.Equals(code, "player", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(code, "player*", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(code, "game:player", StringComparison.OrdinalIgnoreCase))
                {
                    targetsPlayer = true;
                }

                if (string.Equals(code, AnimalThreatHelperPath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(code, "companionsmod:" + AnimalThreatHelperPath, StringComparison.OrdinalIgnoreCase))
                {
                    alreadyTargetsHelper = true;
                }
            }

            if (!targetsPlayer || alreadyTargetsHelper) return false;

            // EntityProperties.Code.Path del acompañante es "helper". El dominio
            // companionsmod no forma parte de la cadena que consultan entityCodes.
            codes.Add(AnimalThreatHelperPath);
            return true;
        }
    }
}
