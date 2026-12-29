using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;

namespace CompanionsMod
{
    // =========================================================================
    // Enemigos de otros mods, definidos en JSON (no en el núcleo).
    //
    // Los archivos se leen de TODOS los dominios, en la ruta:
    //     assets/<dominio>/config/companionsmod-hostiles/*.json
    // El archivo propio del mod es companionsmod:config/companionsmod-hostiles/hostiles.json.
    // Cualquier otro mod puede añadir el suyo sin tocar este código.
    //
    // Este registro es la única fuente de verdad para tres consumidores que antes
    // tenían cada uno su copia de la lista vanilla:
    //   - CompanionWorker.IsHostile (a quién ataca o de quién huye el acompañante),
    //   - CompanionWorldAwareness.ClassifyEntity (qué entidades marca como amenaza),
    //   - CompanionHostileTargetPatches (qué criaturas pueden elegir al acompañante
    //     como objetivo).
    // =========================================================================

    public sealed class HostileRule
    {
        /// <summary>Códigos de entidad; "*" es comodín. Con "dominio:" se limita a ese mod.</summary>
        [JsonProperty("match")] public List<string> Match = new List<string>();
        /// <summary>Códigos que, aun coincidiendo con "match", quedan fuera de la regla.</summary>
        [JsonProperty("exclude")] public List<string> Exclude = new List<string>();
    }

    public sealed class HostileFile
    {
        [JsonProperty("enabled")] public bool Enabled = true;
        [JsonProperty("hostile")] public List<HostileRule> Hostile = new List<HostileRule>();
        /// <summary>Nunca se tratan como hostiles, aunque otra regla o la lista vanilla los incluya.</summary>
        [JsonProperty("neverHostile")] public List<string> NeverHostile = new List<string>();
        /// <summary>Entidades neutrales que solo pasan a ser hostiles para quien recibio su ataque.</summary>
        [JsonProperty("retaliatoryWhenAttacked")] public List<string> RetaliatoryWhenAttacked = new List<string>();
    }

    public static class CompanionHostiles
    {
        const string AssetPath = "config/companionsmod-hostiles/";

        // Lista vanilla que existía antes en el código; se conserva como respaldo
        // y se aplica a cualquier dominio, igual que antes.
        static readonly string[] VanillaPrefixes =
            { "drifter", "locust", "bowtorn", "shiver", "wolf", "hyena", "bear" };

        sealed class Snapshot
        {
            public readonly List<HostileRule> Rules = new List<HostileRule>();
            public readonly List<string> NeverHostile = new List<string>();
            public readonly List<string> RetaliatoryWhenAttacked = new List<string>();
            public readonly List<string> Files = new List<string>();
            public readonly ConcurrentDictionary<string, bool> Cache = new ConcurrentDictionary<string, bool>();
            public readonly ConcurrentDictionary<string, bool> ExplicitCache = new ConcurrentDictionary<string, bool>();
            public readonly ConcurrentDictionary<string, bool> RetaliatoryCache = new ConcurrentDictionary<string, bool>();
        }

        static volatile Snapshot snap = new Snapshot();

        // ------------------------------------------------------------------
        // Carga
        // ------------------------------------------------------------------
        public static void Load(ICoreAPI api)
        {
            var s = new Snapshot();
            try
            {
                List<IAsset> assets = api.Assets.GetMany(AssetPath);
                if (assets != null)
                {
                    foreach (IAsset asset in assets)
                    {
                        if (asset?.Location == null) continue;
                        if (!asset.Location.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                        string source = asset.Location.ToString();
                        try
                        {
                            HostileFile file = JsonConvert.DeserializeObject<HostileFile>(asset.ToText());
                            if (file == null) continue;
                            if (!file.Enabled)
                            {
                                s.Files.Add(source + " (desactivado)");
                                continue;
                            }

                            if (file.Hostile != null)
                            {
                                foreach (HostileRule rule in file.Hostile)
                                {
                                    if (rule == null) continue;
                                    if (rule.Match == null) rule.Match = new List<string>();
                                    if (rule.Exclude == null) rule.Exclude = new List<string>();
                                    rule.Match.RemoveAll(string.IsNullOrWhiteSpace);
                                    rule.Exclude.RemoveAll(string.IsNullOrWhiteSpace);
                                    if (rule.Match.Count == 0)
                                    {
                                        api.Logger.Warning("[Companions] enemigos: regla sin 'match' en " + source + "; ignorada");
                                        continue;
                                    }
                                    s.Rules.Add(rule);
                                }
                            }

                            if (file.NeverHostile != null)
                            {
                                foreach (string pattern in file.NeverHostile)
                                    if (!string.IsNullOrWhiteSpace(pattern)) s.NeverHostile.Add(pattern.Trim());
                            }

                            if (file.RetaliatoryWhenAttacked != null)
                            {
                                foreach (string pattern in file.RetaliatoryWhenAttacked)
                                    if (!string.IsNullOrWhiteSpace(pattern))
                                        s.RetaliatoryWhenAttacked.Add(pattern.Trim());
                            }

                            s.Files.Add(source);
                        }
                        catch (Exception ex)
                        {
                            api.Logger.Warning("[Companions] enemigos: no pude leer " + source + ": " + ex.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                api.Logger.Warning("[Companions] enemigos: error al buscar archivos de reglas: " + ex.Message);
            }

            snap = s;
            api.Logger.Notification("[Companions] enemigos de otros mods: " + s.Files.Count + " archivo(s); reglas hostiles "
                + s.Rules.Count + ", excepciones " + s.NeverHostile.Count
                + ", reglas retaliatorias " + s.RetaliatoryWhenAttacked.Count);
        }

        // ------------------------------------------------------------------
        // Consulta
        // ------------------------------------------------------------------
        /// <summary>
        /// Indica si un tipo de entidad cuenta como hostil. El orden es: excepciones
        /// (neverHostile), reglas JSON y, por último, la lista vanilla de respaldo.
        /// </summary>
        public static bool IsHostileCode(AssetLocation code)
        {
            if (code == null || string.IsNullOrEmpty(code.Path)) return false;
            Snapshot s = snap;
            return s.Cache.GetOrAdd(code.ToString(), _ => Evaluate(s, code));
        }

        /// <summary>
        /// Hostilidad definida expresamente por archivos JSON, sin los prefijos vanilla.
        /// Sirve para NPC/agentes de mods que no activan Entity.IsCreature, sin reabrir
        /// el filtro a proyectiles vanilla como bowtorn:* que comparten esos prefijos.
        /// </summary>
        public static bool IsExplicitHostileCode(AssetLocation code)
        {
            if (code == null || string.IsNullOrEmpty(code.Path)) return false;
            Snapshot s = snap;
            return s.ExplicitCache.GetOrAdd(code.ToString(), _ => EvaluateExplicit(s, code));
        }

        static bool EvaluateExplicit(Snapshot s, AssetLocation code)
        {
            foreach (string pattern in s.NeverHostile)
                if (MatchCode(pattern, code)) return false;
            foreach (string pattern in s.RetaliatoryWhenAttacked)
                if (MatchCode(pattern, code)) return false;

            foreach (HostileRule rule in s.Rules)
            {
                bool hit = false;
                foreach (string pattern in rule.Match)
                {
                    if (MatchCode(pattern, code)) { hit = true; break; }
                }
                if (!hit) continue;

                bool excluded = false;
                foreach (string pattern in rule.Exclude)
                {
                    if (MatchCode(pattern, code)) { excluded = true; break; }
                }
                if (!excluded) return true;
            }
            return false;
        }

        static bool Evaluate(Snapshot s, AssetLocation code)
        {
            foreach (string pattern in s.NeverHostile)
                if (MatchCode(pattern, code)) return false;

            // Una regla retaliatoria siempre es neutral por defecto, aunque otro
            // archivo haya incluido accidentalmente el mismo codigo como permanente.
            foreach (string pattern in s.RetaliatoryWhenAttacked)
                if (MatchCode(pattern, code)) return false;

            foreach (HostileRule rule in s.Rules)
            {
                bool hit = false;
                foreach (string pattern in rule.Match) { if (MatchCode(pattern, code)) { hit = true; break; } }
                if (!hit) continue;

                bool excluded = false;
                foreach (string pattern in rule.Exclude) { if (MatchCode(pattern, code)) { excluded = true; break; } }
                if (!excluded) return true;
            }

            foreach (string prefix in VanillaPrefixes)
                if (code.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }


        /// <summary>
        /// Comprueba si el codigo pertenece a una faccion que debe reaccionar solo
        /// despues de infligir dano a un companero. No la vuelve hostil por si misma.
        /// </summary>
        public static bool IsRetaliatoryCode(AssetLocation code)
        {
            if (code == null || string.IsNullOrEmpty(code.Path)) return false;
            Snapshot s = snap;
            return s.RetaliatoryCache.GetOrAdd(code.ToString(), _ =>
            {
                foreach (string pattern in s.NeverHostile)
                    if (MatchCode(pattern, code)) return false;
                foreach (string pattern in s.RetaliatoryWhenAttacked)
                    if (MatchCode(pattern, code)) return true;
                return false;
            });
        }

        // Criaturas neutrales (animales, etc.) que acaban de dañar a algún compañero contratado.
        // La reclasificación a hostil vive en cada compañero (IsRetaliatoryHostile); este registro
        // compartido solo permite que los parches de IA de los mobs lo consulten sin escanear
        // entidades en cada tick.
        static readonly ConcurrentDictionary<long, long> flaggedRetaliators = new ConcurrentDictionary<long, long>();

        public static void FlagRetaliator(long entityId, long untilMs, long nowMs)
        {
            flaggedRetaliators[entityId] = untilMs;
            if (flaggedRetaliators.Count <= 256) return;
            foreach (var pair in flaggedRetaliators)
                if (pair.Value <= nowMs) flaggedRetaliators.TryRemove(pair.Key, out _);
        }

        public static bool IsFlaggedRetaliator(long entityId, long nowMs)
        {
            return flaggedRetaliators.TryGetValue(entityId, out long untilMs) && untilMs > nowMs;
        }

        /// <summary>
        /// Cualquier criatura viva que no sea jugador, otro compañero, proyectil ni una entidad de la lista
        /// "neverHostile" puede volverse hostil para el compañero al que acaba de dañar (animales neutrales
        /// incluidos). Las que ya son hostiles por regla no necesitan esta vía.
        /// </summary>
        public static bool CanRetaliateAsNeutral(Entity e)
        {
            if (e == null || e.Code == null || !e.Alive || !e.IsCreature) return false;
            if (e is EntityPlayer || e is IProjectile) return false;
            if (e.GetBehavior<EntityBehaviorCompanion>() != null) return false;
            // Esta vía es solo para criaturas que todavía no son hostiles por ninguna regla.
            // Los hostiles vanilla/configurados y RetaliatoryWhenAttacked conservan sus
            // mecanismos propios; no se registran otra vez como si fueran animales neutrales.
            if (IsHostileCode(e.Code) || IsRetaliatoryCode(e.Code)) return false;
            Snapshot s = snap;
            foreach (string pattern in s.NeverHostile)
                if (MatchCode(pattern, e.Code)) return false;
            return true;
        }

        /// <summary>Comodín "*" sin distinguir mayúsculas.</summary>
        static bool Wild(string pattern, string text)
        {
            if (pattern == null || text == null) return false;
            int p = 0, t = 0, star = -1, mark = 0;
            while (t < text.Length)
            {
                if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
                else if (p < pattern.Length && char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t])) { p++; t++; }
                else if (star >= 0) { p = star + 1; t = ++mark; }
                else return false;
            }
            while (p < pattern.Length && pattern[p] == '*') p++;
            return p == pattern.Length;
        }

        static bool MatchCode(string pattern, AssetLocation code)
        {
            if (string.IsNullOrWhiteSpace(pattern) || code == null) return false;
            pattern = pattern.Trim();
            int colon = pattern.IndexOf(':');
            if (colon < 0) return Wild(pattern, code.Path);
            return Wild(pattern.Substring(0, colon), code.Domain) && Wild(pattern.Substring(colon + 1), code.Path);
        }

        // ------------------------------------------------------------------
        // Diagnóstico: /companions hostiles [filtro]
        // ------------------------------------------------------------------
        public static string Describe(ICoreAPI api, string filter)
        {
            Snapshot s = snap;
            var sb = new StringBuilder();
            sb.AppendLine("Enemigos de otros mods: " + s.Files.Count + " archivo(s); reglas hostiles " + s.Rules.Count
                + ", excepciones " + s.NeverHostile.Count
                + ", reglas retaliatorias " + s.RetaliatoryWhenAttacked.Count);
            foreach (string f in s.Files) sb.AppendLine("  " + f);

            List<EntityProperties> types = api?.World?.EntityTypes;
            if (types == null)
            {
                sb.Append("No pude leer los tipos de entidad cargados.");
                return sb.ToString();
            }

            bool hasFilter = !string.IsNullOrWhiteSpace(filter);
            var perDomain = new SortedDictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
            var listed = new List<string>();

            foreach (EntityProperties type in types)
            {
                if (type?.Code == null) continue;
                string full = type.Code.ToString();
                if (hasFilter && full.IndexOf(filter.Trim(), StringComparison.OrdinalIgnoreCase) < 0) continue;

                bool hostile = IsHostileCode(type.Code);
                bool retaliatory = IsRetaliatoryCode(type.Code);
                string domain = type.Code.Domain ?? "";
                if (!perDomain.TryGetValue(domain, out int[] counts)) perDomain[domain] = counts = new int[3];
                counts[0]++;
                if (hostile) counts[1]++;
                if (retaliatory) counts[2]++;
                if (hasFilter && (hostile || retaliatory))
                    listed.Add(full + (hostile ? " [hostil]" : " [neutral; represalia al ser atacado]"));
            }

            foreach (KeyValuePair<string, int[]> pair in perDomain)
            {
                sb.Append("- " + pair.Key + ": " + pair.Value[1] + " de " + pair.Value[0]
                    + " tipos se tratan como hostiles");
                if (pair.Value[2] > 0) sb.Append("; " + pair.Value[2] + " tipos neutrales con represalia");
                sb.AppendLine();
            }

            if (hasFilter)
            {
                listed.Sort(StringComparer.OrdinalIgnoreCase);
                int shown = Math.Min(listed.Count, 40);
                for (int i = 0; i < shown; i++) sb.AppendLine("    " + listed[i]);
                if (listed.Count > shown) sb.AppendLine("    ... y " + (listed.Count - shown) + " más");
            }
            else
            {
                sb.Append("Usa /companions hostiles <texto> para listar los códigos que coinciden (p. ej. un dominio).");
            }

            return sb.ToString().TrimEnd();
        }
    }
}
