using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Server;

namespace CompanionsMod
{
    /// <summary>Sonidos del acompañante: armadura (carpeta sounds/wearable de survival) y voz del seraph.</summary>
    public static class CompanionSounds
    {
        static List<string> wearable;
        static readonly Random rand = new Random();
        static bool talkLogged;

        /// <summary>Lista una sola vez los sonidos de sounds/wearable (se escribe en el log para poder ajustar).</summary>
        public static void Load(ICoreServerAPI api)
        {
            if (wearable != null) return;
            wearable = new List<string>();
            try
            {
                var assets = api.Assets.GetManyInCategory("sounds", "wearable/", "survival", false);
                foreach (IAsset a in assets)
                {
                    string p = a.Location.Path;
                    if (p.EndsWith(".ogg")) p = p.Substring(0, p.Length - 4);
                    wearable.Add(p);
                }
                api.Logger.Notification("[Companions] sonidos 'wearable' encontrados (" + wearable.Count + "): " + string.Join(", ", wearable));
            }
            catch (Exception e)
            {
                api.Logger.Notification("[Companions] no pude listar los sonidos wearable: " + e.Message);
            }
        }

        /// <summary>
        /// Elige un sonido de armadura cuyo nombre contenga alguna palabra clave y, si se puede,
        /// alguna parte del código de la armadura (material). Devuelve null si no hay candidato.
        /// </summary>
        public static AssetLocation PickWearable(string armorCode, params string[] keywords)
        {
            if (wearable == null || wearable.Count == 0) return null;

            var byKeyword = new List<string>();
            foreach (string w in wearable)
                foreach (string k in keywords)
                    if (w.Contains(k)) { byKeyword.Add(w); break; }
            if (byKeyword.Count == 0) return null;

            var byMaterial = new List<string>();
            if (!string.IsNullOrEmpty(armorCode))
            {
                foreach (string token in armorCode.Split('-'))
                {
                    if (token.Length < 4 || token == "armor" || token == "body" || token == "head" || token == "legs") continue;
                    foreach (string w in byKeyword) if (w.Contains(token) && !byMaterial.Contains(w)) byMaterial.Add(w);
                }
            }
            List<string> pool = byMaterial.Count > 0 ? byMaterial : byKeyword;
            return new AssetLocation("survival", pool[rand.Next(pool.Count)]);
        }

        /// <summary>Solicita una vocalización seraph sincronizada con los clientes cercanos.</summary>
        public static void Talk(Entity entity, string talkType)
        {
            if (entity == null || string.IsNullOrWhiteSpace(talkType)) return;
            if (!Enum.TryParse(talkType, true, out Vintagestory.API.Util.EnumTalkType parsed)) return;
            try
            {
                entity.Api?.ModLoader?.GetModSystem<CompanionsModSystem>()?.BroadcastCompanionTalk(entity, (int)parsed);
            }
            catch (Exception ex)
            {
                // Un fallo de audio/red nunca debe interrumpir navegación o trabajo.
                if (talkLogged) return;
                talkLogged = true;
                (entity.Api as ICoreServerAPI)?.Logger.Warning("[Companions] no pude enviar la vocalización del NPC: " + ex.Message);
            }
        }

    }
}
