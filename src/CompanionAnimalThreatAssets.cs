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
            if (api == null || api.World == null) return;

            // Registrar la pose en las tablas de entidad del servidor y de cada cliente.
            // Así, el servidor puede solicitarla al montar y el cliente también dispone
            // del mismo metadato al resolver la animación replicada.
            EnsureBoatPassengerAnimation(api);

            // La selección de objetivos de criaturas es lógica de servidor. Aplicar
            // los cambios aquí, antes del spawn, evita tener que reconstruir tareas
            // de animales que ya se encuentren vivas.
            if (api.Side != EnumAppSide.Server) return;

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


        static void EnsureBoatPassengerAnimation(ICoreAPI api)
        {
            const string animationCode = "sitboatidle";

            EntityProperties playerType = api.World.GetEntityType(new AssetLocation("game:player"));
            AnimationMetaData source = null;
            foreach (AnimationMetaData candidate in playerType?.Client?.Animations ?? Array.Empty<AnimationMetaData>())
            {
                if (candidate == null
                    || !string.Equals(candidate.Code, animationCode, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(candidate.Animation, animationCode, StringComparison.OrdinalIgnoreCase)
                    || candidate.TriggeredBy != null)
                    continue;

                source = candidate;
                break;
            }

            if (source == null)
            {
                api.Logger.Warning(
                    "[Companions] postura de pasajero: game:player no declara la animación libre sitboatidle; "
                    + "se registrarán dinámicamente las animaciones sugeridas por otros asientos.");
                return;
            }

            if (EnsurePassengerAnimation(api, source, "AssetsFinalize/sitboatidle"))
                api.Logger.Notification(
                    "[Companions] postura de pasajero registrada: sitboatidle copiada de game:player "
                    + "a companionsmod:helper; no se modificó helper.json.");
        }

        /// <summary>
        /// Registra en el helper la metadata exacta que entrega IMountableSeat.SuggestedAnimation.
        /// La llamada se realiza en el prefijo de EntityAgent.doMount para que el cliente tenga
        /// la animación disponible antes de que el motor vanilla intente iniciarla.
        /// </summary>
        internal static bool EnsurePassengerAnimation(ICoreAPI api, AnimationMetaData source, string context)
        {
            if (api == null || api.World == null || source == null) return false;

            string code = source.Code?.Trim();
            string animation = source.Animation?.Trim();
            if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(animation))
            {
                api.Logger.Warning(
                    "[Companions] postura de pasajero: SuggestedAnimation incompleta; contexto="
                    + (context ?? "desconocido") + "; no se registró metadata sin Code/Animation.");
                return false;
            }

            EntityProperties helperType = api.World.GetEntityType(new AssetLocation("companionsmod:helper"));
            var helperClient = helperType?.Client;
            if (helperClient == null || helperClient.AnimationsByMetaCode == null
                || helperClient.AnimationsByCrc32 == null)
            {
                api.Logger.Warning(
                    "[Companions] postura de pasajero: no pude acceder al registro de animaciones del helper; "
                    + "animación=" + code + "/" + animation + "; contexto=" + (context ?? "desconocido"));
                return false;
            }

            AnimationMetaData existing = null;
            foreach (KeyValuePair<string, AnimationMetaData> pair in helperClient.AnimationsByMetaCode)
            {
                if (string.Equals(pair.Key, code, StringComparison.OrdinalIgnoreCase))
                {
                    existing = pair.Value;
                    break;
                }
            }

            if (existing != null)
            {
                if (string.Equals(existing.Animation, animation, StringComparison.OrdinalIgnoreCase)) return true;

                api.Logger.Warning(
                    "[Companions] postura de pasajero: conflicto de Code; helper ya registra "
                    + code + "/" + existing.Animation + " y el asiento solicita " + code + "/" + animation
                    + "; se conserva la definición existente. contexto=" + (context ?? "desconocido"));
                return false;
            }

            AnimationMetaData copy = source.Clone();
            copy.ClientSide = false;
            uint animationCrc = copy.CodeCrc32 != 0u
                ? copy.CodeCrc32
                : AnimationMetaData.GetCrc32(copy.Code);

            AnimationMetaData crcCollision;
            if (helperClient.AnimationsByCrc32.TryGetValue(animationCrc, out crcCollision)
                && crcCollision != null
                && !string.Equals(crcCollision.Code, copy.Code, StringComparison.OrdinalIgnoreCase))
            {
                api.Logger.Warning(
                    "[Companions] postura de pasajero: colisión CodeCrc32 para " + code
                    + "; no se modificó el registro del helper. contexto=" + (context ?? "desconocido"));
                return false;
            }

            var animations = new List<AnimationMetaData>(
                helperClient.Animations ?? Array.Empty<AnimationMetaData>());
            animations.Add(copy);
            helperClient.AnimationsByMetaCode[copy.Code] = copy;
            helperClient.AnimationsByCrc32[animationCrc] = copy;
            helperClient.Animations = animations.ToArray();
            return true;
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
