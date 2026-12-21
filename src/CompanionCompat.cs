using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    // Compatibilidad de equipo externo declarativa. Solo se aplican reglas a objetos
    // fuera de los dominios vanilla y únicamente cuando falta el dato nativo.
    public sealed class CompatProtection
    {
        [JsonProperty("relative")] public float Relative = 0.55f;
        [JsonProperty("flat")] public float Flat = 0.5f;
        [JsonProperty("tier")] public int Tier = 1;
        [JsonProperty("highResist")] public bool HighResist;
    }

    public sealed class CompatRule
    {
        [JsonProperty("match")] public List<string> Match = new List<string>();
        [JsonProperty("exclude")] public List<string> Exclude = new List<string>();
        [JsonProperty("priority")] public int Priority;

        // Arcos y munición.
        [JsonProperty("ammo")] public string Ammo;
        [JsonProperty("entityCode")] public string EntityCode;
        [JsonProperty("damage")] public float? Damage;
        [JsonProperty("damageTier")] public int? DamageTier;
        [JsonProperty("breakChance")] public float? BreakChance;

        // Armaduras.
        [JsonProperty("slot")] public string Slot;
        [JsonProperty("protection")] public CompatProtection Protection;

        // Herramientas y armas.
        [JsonProperty("tool")] public string Tool;
        [JsonProperty("toolTier")] public int? ToolTier;
        [JsonProperty("attackPower")] public float? AttackPower;

        // Mochilas: ranuras que aporta cuando el objeto no declara backpack.quantitySlots.
        [JsonProperty("slots")] public int? Slots;

        internal EnumCharacterDressType? DressType;
        internal EnumTool? ToolValue;
        internal string SourceKey;
        internal int SourceIndex;
    }

    public sealed class CompatFile
    {
        [JsonProperty("enabled")] public bool Enabled = true;
        [JsonProperty("bows")] public List<CompatRule> Bows = new List<CompatRule>();
        [JsonProperty("arrows")] public List<CompatRule> Arrows = new List<CompatRule>();
        [JsonProperty("armor")] public List<CompatRule> Armor = new List<CompatRule>();
        [JsonProperty("tools")] public List<CompatRule> Tools = new List<CompatRule>();
        [JsonProperty("weapons")] public List<CompatRule> Weapons = new List<CompatRule>();
        [JsonProperty("bags")] public List<CompatRule> Bags = new List<CompatRule>();
    }

    public static class CompanionCompat
    {
        public const string DefaultAmmo = "arrow";
        const string AssetPath = "config/companionsmod-compat/";
        const int MaxRulePriority = 1000;
        const int MaxTier = 10;
        const float MaxDamage = 1000f;
        const float MaxArmorFlat = 100f;

        sealed class Resolved
        {
            public CompatRule Bow, Arrow, Armor, Tool, Weapon, Bag;
        }

        sealed class Snapshot
        {
            public readonly List<CompatRule> Bows = new List<CompatRule>();
            public readonly List<CompatRule> Arrows = new List<CompatRule>();
            public readonly List<CompatRule> Armor = new List<CompatRule>();
            public readonly List<CompatRule> Tools = new List<CompatRule>();
            public readonly List<CompatRule> Weapons = new List<CompatRule>();
            public readonly List<CompatRule> Bags = new List<CompatRule>();
            public readonly List<string> Files = new List<string>();
            public readonly ConcurrentDictionary<string, Resolved> Cache = new ConcurrentDictionary<string, Resolved>(StringComparer.Ordinal);
        }

        static readonly Resolved Empty = new Resolved();
        static Snapshot snap = new Snapshot();

        public static void Load(ICoreAPI api)
        {
            var next = new Snapshot();
            try
            {
                List<IAsset> assets = api.Assets.GetMany(AssetPath);
                if (assets != null)
                {
                    // GetMany no garantiza el orden entre dominios. Ordenamos por ubicación
                    // para que la resolución sea reproducible en cliente y servidor.
                    foreach (IAsset asset in assets
                        .Where(a => a?.Location != null && a.Location.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(a => a.Location.ToString(), StringComparer.OrdinalIgnoreCase))
                    {
                        string source = asset.Location.ToString();
                        try
                        {
                            CompatFile file = JsonConvert.DeserializeObject<CompatFile>(asset.ToText());
                            if (file == null) continue;
                            if (!file.Enabled)
                            {
                                next.Files.Add(source + " (desactivado)");
                                continue;
                            }
                            AddRules(api, next.Bows, file.Bows, "bows", source);
                            AddRules(api, next.Arrows, file.Arrows, "arrows", source);
                            AddRules(api, next.Armor, file.Armor, "armor", source);
                            AddRules(api, next.Tools, file.Tools, "tools", source);
                            AddRules(api, next.Weapons, file.Weapons, "weapons", source);
                            AddRules(api, next.Bags, file.Bags, "bags", source);
                            next.Files.Add(source);
                        }
                        catch (Exception ex)
                        {
                            api.Logger.Warning("[Companions] compat: no pude leer " + source + ": " + ex.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                api.Logger.Warning("[Companions] compat: error al buscar archivos de compatibilidad: " + ex.Message);
            }

            Volatile.Write(ref snap, next);
            api.Logger.Notification("[Companions] compat de equipo: " + next.Files.Count + " archivo(s); reglas -> arcos "
                + next.Bows.Count + ", flechas " + next.Arrows.Count + ", armaduras " + next.Armor.Count
                + ", herramientas " + next.Tools.Count + ", armas " + next.Weapons.Count + ", mochilas " + next.Bags.Count);
        }

        static void AddRules(ICoreAPI api, List<CompatRule> target, List<CompatRule> rules, string kind, string source)
        {
            if (rules == null) return;
            int index = 0;
            foreach (CompatRule rule in rules)
            {
                int ruleIndex = index++;
                if (rule == null) continue;
                if (rule.Match == null) rule.Match = new List<string>();
                if (rule.Exclude == null) rule.Exclude = new List<string>();
                rule.Match.RemoveAll(string.IsNullOrWhiteSpace);
                rule.Exclude.RemoveAll(string.IsNullOrWhiteSpace);
                if (rule.Match.Count == 0)
                {
                    Warn(api, kind, source, "regla sin 'match'; ignorada");
                    continue;
                }
                if (rule.Priority < -MaxRulePriority || rule.Priority > MaxRulePriority)
                {
                    Warn(api, kind, source, "'priority' debe estar entre -" + MaxRulePriority + " y " + MaxRulePriority + "; regla ignorada");
                    continue;
                }

                rule.Ammo = string.IsNullOrWhiteSpace(rule.Ammo) ? null : rule.Ammo.Trim().ToLowerInvariant();
                if (rule.Ammo != null && (rule.Ammo.Length > 64
                    || rule.Ammo.Any(ch => !char.IsLetterOrDigit(ch) && ch != '-' && ch != '_')))
                {
                    Warn(api, kind, source, "'ammo' debe contener solo letras, números, guion o guion bajo (máximo 64 caracteres)");
                    continue;
                }
                rule.EntityCode = string.IsNullOrWhiteSpace(rule.EntityCode) ? null : rule.EntityCode.Trim();
                if (rule.EntityCode != null && (rule.EntityCode.Length > 256
                    || rule.EntityCode.Count(ch => ch == '{') != rule.EntityCode.Count(ch => ch == '}')))
                {
                    Warn(api, kind, source, "'entityCode' supera 256 caracteres o tiene llaves sin pareja");
                    continue;
                }
                rule.SourceKey = source;
                rule.SourceIndex = ruleIndex;

                if (!ValidOptionalFloat(rule.Damage, 0f, MaxDamage)
                    || !ValidOptionalInt(rule.DamageTier, 0, MaxTier)
                    || !ValidOptionalFloat(rule.BreakChance, 0f, 1f)
                    || !ValidOptionalFloat(rule.AttackPower, 0.5001f, MaxDamage)
                    || !ValidOptionalInt(rule.ToolTier, 0, MaxTier))
                {
                    Warn(api, kind, source, "valor numérico fuera de rango; regla ignorada");
                    continue;
                }

                if (kind == "armor")
                {
                    rule.DressType = ParseSlot(rule.Slot);
                    if (rule.DressType == null)
                    {
                        Warn(api, kind, source, "'slot' inválido ('" + rule.Slot + "'); usa head, body o legs");
                        continue;
                    }
                    if (rule.Protection != null && (!ValidFloat(rule.Protection.Relative, 0f, 1f)
                        || !ValidFloat(rule.Protection.Flat, 0f, MaxArmorFlat)
                        || rule.Protection.Tier < 0 || rule.Protection.Tier > MaxTier))
                    {
                        Warn(api, kind, source, "valores de 'protection' fuera de rango; regla ignorada");
                        continue;
                    }
                }

                if (kind == "tools" || kind == "weapons")
                {
                    if (!string.IsNullOrWhiteSpace(rule.Tool))
                    {
                        if (Enum.TryParse(rule.Tool.Trim(), true, out EnumTool parsed)
                            && Enum.IsDefined(typeof(EnumTool), parsed)) rule.ToolValue = parsed;
                        else
                        {
                            Warn(api, kind, source, "'tool' desconocido ('" + rule.Tool + "')");
                            continue;
                        }
                    }
                    if (kind == "tools" && rule.ToolValue == null)
                    {
                        Warn(api, kind, source, "regla de herramienta sin 'tool'");
                        continue;
                    }
                    if (kind == "weapons" && rule.ToolValue == null && !rule.AttackPower.HasValue)
                    {
                        Warn(api, kind, source, "regla de arma sin 'attackPower' ni 'tool'");
                        continue;
                    }
                }

                if (kind == "bags"
                    && (!rule.Slots.HasValue || rule.Slots.Value < 1 || rule.Slots.Value > CompanionGear.StorageExtraMax))
                {
                    Warn(api, kind, source, "'slots' es obligatorio y debe estar entre 1 y " + CompanionGear.StorageExtraMax + " ranuras");
                    continue;
                }

                target.Add(rule);
            }
        }

        static void Warn(ICoreAPI api, string kind, string source, string message)
        {
            api.Logger.Warning("[Companions] compat: regla de '" + kind + "' en " + source + ": " + message + "; ignorada");
        }

        static bool ValidOptionalFloat(float? value, float min, float max)
        {
            return !value.HasValue || ValidFloat(value.Value, min, max);
        }

        static bool ValidFloat(float value, float min, float max)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && value >= min && value <= max;
        }

        static bool ValidOptionalInt(int? value, int min, int max)
        {
            return !value.HasValue || (value.Value >= min && value.Value <= max);
        }

        static EnumCharacterDressType? ParseSlot(string slot)
        {
            switch ((slot ?? "").Trim().ToLowerInvariant())
            {
                case "head": case "helmet": case "armorhead": return EnumCharacterDressType.ArmorHead;
                case "body": case "chest": case "torso": case "armorbody": return EnumCharacterDressType.ArmorBody;
                case "legs": case "armorlegs": return EnumCharacterDressType.ArmorLegs;
                default: return null;
            }
        }

        static bool IsVanillaDomain(AssetLocation code)
        {
            return code == null || string.Equals(code.Domain, "game", StringComparison.OrdinalIgnoreCase)
                || string.Equals(code.Domain, "survival", StringComparison.OrdinalIgnoreCase);
        }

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

        static int PatternSpecificity(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return -1;
            int score = 0;
            bool hasWildcard = false;
            for (int i = 0; i < pattern.Length; i++)
            {
                if (pattern[i] == '*') hasWildcard = true;
                else if (pattern[i] != ':') score += 4;
            }
            if (pattern.IndexOf(':') >= 0) score += 1000;
            if (!hasWildcard) score += 10000;
            return score;
        }

        static CompatRule First(List<CompatRule> rules, AssetLocation code)
        {
            CompatRule best = null;
            int bestSpecificity = int.MinValue;
            foreach (CompatRule rule in rules)
            {
                int specificity = int.MinValue;
                foreach (string pattern in rule.Match)
                    if (MatchCode(pattern, code)) specificity = Math.Max(specificity, PatternSpecificity(pattern));
                if (specificity == int.MinValue) continue;

                bool excluded = false;
                foreach (string pattern in rule.Exclude)
                    if (MatchCode(pattern, code)) { excluded = true; break; }
                if (excluded) continue;

                int sourceCompare = best == null ? -1 : string.Compare(rule.SourceKey, best.SourceKey, StringComparison.OrdinalIgnoreCase);
                if (sourceCompare == 0) sourceCompare = string.Compare(rule.SourceKey, best.SourceKey, StringComparison.Ordinal);
                if (best == null || rule.Priority > best.Priority
                    || (rule.Priority == best.Priority && specificity > bestSpecificity)
                    || (rule.Priority == best.Priority && specificity == bestSpecificity && sourceCompare < 0)
                    || (rule.Priority == best.Priority && specificity == bestSpecificity && sourceCompare == 0
                        && rule.SourceIndex < best.SourceIndex))
                {
                    best = rule;
                    bestSpecificity = specificity;
                }
            }
            return best;
        }

        static Resolved Resolve(CollectibleObject collectible)
        {
            string key = collectible?.Code?.ToString();
            if (key == null || IsVanillaDomain(collectible.Code)) return Empty;
            Snapshot current = Volatile.Read(ref snap);
            return current.Cache.GetOrAdd(key, _ => new Resolved
            {
                Bow = First(current.Bows, collectible.Code),
                Arrow = First(current.Arrows, collectible.Code),
                Armor = First(current.Armor, collectible.Code),
                Tool = First(current.Tools, collectible.Code),
                Weapon = First(current.Weapons, collectible.Code),
                Bag = First(current.Bags, collectible.Code)
            });
        }

        // Arcos y flechas.
        public static bool IsBow(CollectibleObject collectible) => Resolve(collectible).Bow != null;

        public static bool IsArrow(CollectibleObject collectible)
        {
            if (collectible == null) return false;
            if (Resolve(collectible).Arrow != null) return true;
            JsonObject attr = collectible.Attributes?["arrowEntityCode"];
            return attr != null && attr.Exists;
        }

        public static string BowAmmo(CollectibleObject bow) => Resolve(bow).Bow?.Ammo ?? DefaultAmmo;
        public static string ArrowAmmo(CollectibleObject arrow) => Resolve(arrow).Arrow?.Ammo ?? DefaultAmmo;

        public static bool AmmoFits(CollectibleObject bow, CollectibleObject arrow)
        {
            if (bow == null || arrow == null) return true;
            return string.Equals(BowAmmo(bow), ArrowAmmo(arrow), StringComparison.OrdinalIgnoreCase);
        }

        public static string ArrowEntityCode(ItemStack arrow)
        {
            CollectibleObject collectible = arrow?.Collectible;
            if (collectible == null) return null;
            JsonObject attr = arrow.ItemAttributes?["arrowEntityCode"];
            if (attr != null && attr.Exists)
            {
                string value = attr.AsString(null);
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            // Si el atributo vive en el collectible (en vez de ItemAttributes), sigue
            // siendo un dato nativo y debe preceder a la regla JSON, también en objetos
            // registrados bajo un dominio vanilla.
            JsonObject collectibleAttr = collectible.Attributes?["arrowEntityCode"];
            if (collectibleAttr != null && collectibleAttr.Exists)
            {
                string value = collectibleAttr.AsString(null);
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            if (IsVanillaArrow(collectible.Code)) return null;
            string template = Resolve(collectible).Arrow?.EntityCode;
            if (string.IsNullOrEmpty(template)) return null;
            return ExpandTemplate(template, collectible);
        }

        static bool IsVanillaArrow(AssetLocation code)
        {
            return code != null && IsVanillaDomain(code)
                && code.Path.StartsWith("arrow-", StringComparison.OrdinalIgnoreCase);
        }

        static string ExpandTemplate(string template, CollectibleObject collectible)
        {
            string result = template.Replace("{domain}", collectible.Code.Domain).Replace("{path}", collectible.Code.Path);
            if (collectible.Variant != null)
            {
                foreach (KeyValuePair<string, string> variant in collectible.Variant)
                    result = result.Replace("{" + variant.Key + "}", variant.Value ?? "", StringComparison.OrdinalIgnoreCase);
            }
            return result.IndexOf('{') >= 0 || result.IndexOf('}') >= 0 ? null : result;
        }

        public static float ProjectileDamage(CollectibleObject collectible)
        {
            if (collectible == null) return 0f;
            JsonObject attr = collectible.Attributes?["damage"];
            if (attr != null && attr.Exists) return attr.AsFloat(0f);
            if (IsVanillaArrow(collectible.Code)) return 0f;
            Resolved resolved = Resolve(collectible);
            return resolved.Bow?.Damage ?? resolved.Arrow?.Damage ?? 0f;
        }

        public static int BowDamageTier(CollectibleObject bow)
        {
            if (bow == null) return 0;
            JsonObject attr = bow.Attributes?["damageTier"];
            if (attr != null && attr.Exists) return attr.AsInt(0);
            return Resolve(bow).Bow?.DamageTier ?? 0;
        }

        public static float ArrowBreakChance(ItemStack arrow)
        {
            if (arrow?.Collectible == null) return 0.5f;
            JsonObject attr = arrow.ItemAttributes?["breakChanceOnImpact"];
            if (attr != null && attr.Exists) return attr.AsFloat(0.5f);
            attr = arrow.Collectible.Attributes?["breakChanceOnImpact"];
            if (attr != null && attr.Exists) return attr.AsFloat(0.5f);
            if (IsVanillaArrow(arrow.Collectible.Code)) return 0.5f;
            return Resolve(arrow.Collectible).Arrow?.BreakChance ?? 0.5f;
        }

        public static bool IsUsable(ItemStack stack)
        {
            if (stack?.Collectible == null) return false;
            try
            {
                int maxDurability = stack.Collectible.GetMaxDurability(stack);
                return maxDurability <= 0 || stack.Collectible.GetRemainingDurability(stack) > 0;
            }
            catch { return true; }
        }

        // Armaduras: CompanionDress consulta estas reglas solo después de vanilla.
        public static bool TryGetArmorSlot(CollectibleObject collectible, out EnumCharacterDressType type)
        {
            type = EnumCharacterDressType.Foot;
            CompatRule rule = Resolve(collectible).Armor;
            if (rule?.DressType == null) return false;
            type = rule.DressType.Value;
            return true;
        }

        public static bool TryGetArmorStats(CollectibleObject collectible, out float relative,
            out float flat, out int tier, out bool highResist)
        {
            relative = 0f;
            flat = 0f;
            tier = 0;
            highResist = false;
            CompatProtection protection = Resolve(collectible).Armor?.Protection;
            if (protection == null) return false;
            relative = protection.Relative;
            flat = protection.Flat;
            tier = protection.Tier;
            highResist = protection.HighResist;
            return true;
        }

        // Herramientas y armas.
        public static EnumTool? ToolOf(CollectibleObject collectible, ItemSlot slot = null)
        {
            if (collectible == null) return null;
            EnumTool? nativeTool = slot != null ? collectible.GetTool(slot) : collectible.Tool;
            if (nativeTool == null) nativeTool = collectible.Tool;
            if (nativeTool != null) return nativeTool;
            Resolved resolved = Resolve(collectible);
            return resolved.Tool?.ToolValue ?? resolved.Weapon?.ToolValue;
        }

        public static int ToolTier(CollectibleObject collectible, ItemSlot slot = null)
        {
            if (collectible == null) return 0;
            EnumTool? nativeTool = slot != null ? collectible.GetTool(slot) : collectible.Tool;
            if (nativeTool == null) nativeTool = collectible.Tool;
            int nativeTier = collectible.ToolTier;
            if (slot != null && nativeTool.HasValue) nativeTier = collectible.GetToolTier(slot);
            if (nativeTier > 0) return nativeTier;
            Resolved resolved = Resolve(collectible);
            // Tool y Weapon son grupos de reglas independientes. Un match de tools
            // sin toolTier no debe ocultar el toolTier declarado en weapons.
            return resolved.Tool?.ToolTier ?? resolved.Weapon?.ToolTier ?? nativeTier;
        }

        public static float AttackPower(ItemStack stack)
        {
            if (stack?.Collectible == null) return 0f;
            float nativePower = stack.Collectible.GetAttackPower(stack);
            if (nativePower > 0.5f) return nativePower;
            return Resolve(stack.Collectible).Weapon?.AttackPower ?? nativePower;
        }

        public static int WeaponDamageTier(ItemStack stack)
        {
            if (stack?.Collectible == null) return 0;
            CollectibleObject collectible = stack.Collectible;
            JsonObject attr = collectible.Attributes?["damageTier"];
            if (attr != null && attr.Exists) return attr.AsInt(0);
            int nativeTier = collectible.ToolTier;
            if (nativeTier > 0) return nativeTier;
            CompatRule rule = Resolve(collectible).Weapon;
            return rule?.DamageTier ?? rule?.ToolTier ?? nativeTier;
        }

        public static bool IsConfiguredWeapon(CollectibleObject collectible) => Resolve(collectible).Weapon != null;

        // Mochilas. El dato nativo (backpack.quantitySlots) manda; la regla JSON solo lo completa
        // cuando el objeto no lo declara o lo declara vacío.
        public static bool IsConfiguredBag(CollectibleObject collectible) => Resolve(collectible).Bag != null;

        /// <summary>
        /// Ranuras de almacenamiento que aporta una mochila equipada. Las de los dominios vanilla conservan
        /// el límite histórico por mochila (<see cref="CompanionGear.BackpackSlotsPerItem"/>); las de otros
        /// mods pueden declarar hasta 128 ranuras por mochila, sujetas al límite combinado del acompañante.
        /// </summary>
        public static int BagSlots(CollectibleObject collectible)
        {
            if (collectible == null) return 0;
            int declared = 0;
            JsonObject backpack = collectible.Attributes?["backpack"];
            if (backpack != null && backpack.Exists) declared = backpack["quantitySlots"].AsInt(0);
            if (declared <= 0) declared = Resolve(collectible).Bag?.Slots ?? 0;
            if (declared <= 0) return 0;
            int perBagLimit = IsVanillaDomain(collectible.Code)
                ? CompanionGear.BackpackSlotsPerItem
                : CompanionGear.StorageExtraMax;
            return Math.Min(perBagLimit, declared);
        }

        // Diagnóstico: /companions compat.
        public static string Describe(ItemStack stack)
        {
            Snapshot current = Volatile.Read(ref snap);
            var sb = new StringBuilder();
            sb.AppendLine("Compatibilidad de equipo: " + current.Files.Count + " archivo(s); reglas -> arcos " + current.Bows.Count
                + ", flechas " + current.Arrows.Count + ", armaduras " + current.Armor.Count + ", herramientas " + current.Tools.Count
                + ", armas " + current.Weapons.Count + ", mochilas " + current.Bags.Count);
            foreach (string file in current.Files) sb.AppendLine("  " + file);

            CollectibleObject collectible = stack?.Collectible;
            if (collectible == null)
            {
                sb.Append("Sostén un objeto en la mano para ver cómo lo interpreta el acompañante.");
                return sb.ToString();
            }

            Resolved resolved = Resolve(collectible);
            sb.AppendLine("Objeto: " + collectible.Code + " (clase " + collectible.GetType().Name + ")");
            sb.AppendLine("- arco: " + YesNo(CompanionGear.IsBowItem(collectible))
                + (resolved.Bow != null ? " [regla, munición '" + BowAmmo(collectible) + "']" : ""));
            sb.AppendLine("- flecha: " + YesNo(CompanionGear.IsArrowItem(stack))
                + (CompanionGear.IsArrowItem(stack) ? " [munición '" + ArrowAmmo(collectible) + "', entidad '" + (ArrowEntityCode(stack) ?? "(por defecto arrow-<material>)") + "']" : ""));
            bool isBag = CompanionGear.IsBagItem(collectible);
            sb.AppendLine("- mochila: " + YesNo(isBag)
                + (isBag ? " [aporta " + BagSlots(collectible) + " ranura(s)"
                    + (resolved.Bag != null ? ", regla JSON" : "")
                    + (IsVanillaDomain(collectible.Code) ? ", límite vanilla " + CompanionGear.BackpackSlotsPerItem + " por mochila" : "")
                    + "]" : ""));
            bool hasWearableSupplier = collectible.GetCollectibleInterface<IWearableStatsSupplier>() != null;
            bool isArmor = CompanionDress.TryGetDressType(stack, out EnumCharacterDressType dress) && CompanionDress.IsArmorType(dress);
            sb.AppendLine("- armadura: " + (isArmor ? dress.ToString() : "no") + (resolved.Armor != null ? " [regla JSON]" : "")
                + (hasWearableSupplier ? " [IWearableStatsSupplier]" : "")
                + (collectible.Attributes?["protectionModifiers"] != null && collectible.Attributes["protectionModifiers"].Exists ? " [trae protectionModifiers]" : ""));
            if (hasWearableSupplier)
            {
                try
                {
                    IWearableStatsSupplier supplier = collectible.GetCollectibleInterface<IWearableStatsSupplier>();
                    ItemSlot wearableSlot = new DummySlot(stack);
                    ProtectionModifiers protection = supplier.GetProtectionModifiers(wearableSlot);
                    sb.AppendLine("  wearable API: ranura " + supplier.GetDressType(wearableSlot)
                        + "; es armadura " + YesNo(supplier.IsArmorType(wearableSlot))
                        + (protection != null ? "; protección rel=" + protection.RelativeProtection.ToString("0.##")
                            + ", plana=" + protection.FlatDamageReduction.ToString("0.##")
                            + ", tier=" + protection.ProtectionTier : "; sin ProtectionModifiers"));
                }
                catch (Exception ex) { sb.AppendLine("  wearable API: error al consultar: " + ex.GetType().Name); }
            }
            EnumTool? tool = ToolOf(collectible);
            sb.AppendLine("- herramienta: " + (tool.HasValue ? tool.Value.ToString() : "no")
                + (resolved.Tool != null || (tool.HasValue && collectible.Tool == null) ? " [regla]" : "")
                + (tool.HasValue ? " (tier " + ToolTier(collectible) + ")" : ""));
            sb.Append("- poder de ataque: " + collectible.GetAttackPower(stack).ToString("0.##") + " (efectivo " + AttackPower(stack).ToString("0.##") + ")"
                + (resolved.Weapon != null ? " [regla de arma]" : ""));
            return sb.ToString();
        }

        static string YesNo(bool value) => value ? "sí" : "no";
    }
}
