using System;
using System.Collections.Generic;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Personalización cosmética única para cada acompañante. La selección se valida
    /// de nuevo en servidor contra las partes y variantes que realmente tiene el NPC.
    /// </summary>
    public static class CompanionAppearance
    {
        public const string LockedKey = "companion:appearanceLocked";
        public const string StoredKey = "companion:appearance";
        public const string NameKey = "companion:givenName";
        const int MaxPartsPerRequest = 64;
        const int MaxPartCodeLength = 48;
        const int MaxVariantCodeLength = 64;
        const int MaxNameLength = 24;

        public sealed class Choice
        {
            public string Code;
            public string Label;
            public string[] Variants;
            public int[] Colors;
            public bool UseColorPicker;
            public int Index;
        }

        public static bool IsLocked(Entity entity)
        {
            return entity?.WatchedAttributes?.GetBool(LockedKey, false) == true;
        }

        public static List<Choice> Collect(Entity entity, ICoreAPI api)
        {
            var choices = new List<Choice>();
            if (entity == null) return choices;

            EntityBehaviorExtraSkinnable skin = entity.GetBehavior<EntityBehaviorExtraSkinnable>();
            MergeModVariants(api, skin);
            EnsureShapePartsBeforeTextureOverlays(skin);

            // El jugador local ya tiene los colores calculados por ExtraSkinnable,
            // incluidos los aportados por mods. Se usan como respaldo para variantes
            // que hemos mezclado desde el JSON sin perder su color de muestra.
            EntityBehaviorExtraSkinnable playerSkin = null;
            if (api is ICoreClientAPI capi && capi.World?.Player?.Entity != null)
                playerSkin = capi.World.Player.Entity.GetBehavior<EntityBehaviorExtraSkinnable>();

            var appliedVariants = new Dictionary<string, string>(StringComparer.Ordinal);
            if (skin != null)
            {
                // ExtraSkinnable persists selected variants under skinConfig.appliedParts.
                // AppliedSkinParts reads that authoritative tree; part.Code is not stored
                // as a root watched attribute for texture/shape parts.
                foreach (AppliedSkinnablePartVariant applied in skin.AppliedSkinParts)
                {
                    if (applied == null || string.IsNullOrWhiteSpace(applied.PartCode)
                        || string.IsNullOrWhiteSpace(applied.Code)) continue;
                    appliedVariants[applied.PartCode] = applied.Code;
                }
            }

            if (skin?.AvailableSkinParts != null)
            {
                foreach (SkinnablePart part in skin.AvailableSkinParts)
                {
                    if (part == null || string.IsNullOrWhiteSpace(part.Code)
                        || part.Code.Length > MaxPartCodeLength || IsGearPart(part.Code)
                        || part.Variants == null || part.Variants.Length == 0)
                        continue;

                    var codes = new List<string>();
                    var colors = new List<int>();
                    SkinnablePart playerPart = null;
                    if (playerSkin?.AvailableSkinPartsByCode != null)
                        playerSkin.AvailableSkinPartsByCode.TryGetValue(part.Code, out playerPart);

                    foreach (SkinnablePartVariant variant in part.Variants)
                    {
                        if (variant == null || string.IsNullOrWhiteSpace(variant.Code)
                            || variant.Code.Length > MaxVariantCodeLength || codes.Contains(variant.Code))
                            continue;

                        codes.Add(variant.Code);
                        int color = variant.Color;
                        if (color == 0 && playerPart?.VariantsByCode != null
                            && playerPart.VariantsByCode.TryGetValue(variant.Code, out SkinnablePartVariant playerVariant)
                            && playerVariant != null)
                            color = playerVariant.Color;
                        colors.Add(color);
                    }

                    if (codes.Count == 0) continue;
                    string current = null;
                    if (!appliedVariants.TryGetValue(part.Code, out current))
                        current = entity.WatchedAttributes.GetString(part.Code, null); // voice compatibility fallback
                    int index = codes.IndexOf(current);
                    if (index < 0) index = 0;
                    bool useColorPicker = part.Type == EnumSkinnableType.Texture && !part.UseDropDown;
                    choices.Add(new Choice
                    {
                        Code = part.Code,
                        Label = Pretty(part.Code),
                        Variants = codes.ToArray(),
                        Colors = colors.ToArray(),
                        UseColorPicker = useColorPicker,
                        Index = index
                    });
                }
            }

            return choices;
        }

        /// <summary>Devuelve false sin modificar el NPC si la solicitud no contiene ningún cambio válido.</summary>
        public static bool TryApply(Entity entity, ICoreAPI api, string name, string[] partCodes, string[] variantCodes)
        {
            if (entity == null || api == null || api.Side != EnumAppSide.Server || IsLocked(entity)) return false;
            if (partCodes == null || variantCodes == null || partCodes.Length != variantCodes.Length
                || partCodes.Length > MaxPartsPerRequest) return false;

            EntityBehaviorExtraSkinnable skin = entity.GetBehavior<EntityBehaviorExtraSkinnable>();
            MergeModVariants(api, skin);
            EnsureShapePartsBeforeTextureOverlays(skin);

            string safeName = SanitizeName(name);
            var accepted = new List<KeyValuePair<string, string>>();
            var seenParts = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < partCodes.Length; i++)
            {
                string partCode = partCodes[i];
                string variantCode = variantCodes[i];
                if (string.IsNullOrWhiteSpace(partCode) || string.IsNullOrWhiteSpace(variantCode)
                    || partCode.Length > MaxPartCodeLength || variantCode.Length > MaxVariantCodeLength
                    || !seenParts.Add(partCode) || IsGearPart(partCode))
                    return false;

                if (skin?.AvailableSkinPartsByCode == null
                    || !skin.AvailableSkinPartsByCode.TryGetValue(partCode, out SkinnablePart skinPart)
                    || skinPart?.VariantsByCode == null
                    || !skinPart.VariantsByCode.ContainsKey(variantCode))
                    return false;

                accepted.Add(new KeyValuePair<string, string>(partCode, variantCode));
            }

            // Si no hay una parte válida ni un nombre nuevo, no fijar accidentalmente al NPC.
            if (accepted.Count == 0 && safeName.Length == 0) return false;

            // ExtraSkinnable builds its final shape by iterating AvailableSkinParts in
            // array order. Apply shape parts before texture overlays so eye textures that
            // target facial-expression shapes are present when the overlay is composed.
            foreach (KeyValuePair<string, string> choice in accepted)
                skin.selectSkinPart(choice.Key, choice.Value, retesselateShape: true, playVoice: false);

            if (safeName.Length > 0) ApplyName(entity, safeName);
            var stored = new List<string>(accepted.Count);
            foreach (KeyValuePair<string, string> choice in accepted)
                stored.Add(choice.Key + "=" + choice.Value);

            entity.WatchedAttributes.SetString(StoredKey, string.Join("|", stored));
            entity.WatchedAttributes.SetBool(LockedKey, true);
            entity.Attributes.SetBool("companion:skinned", true);
            entity.WatchedAttributes.MarkPathDirty("skinConfig");
            entity.WatchedAttributes.MarkPathDirty(StoredKey);
            entity.WatchedAttributes.MarkPathDirty(LockedKey);
            entity.WatchedAttributes.MarkAllDirty();
            return true;
        }

        public static void ApplyName(Entity entity, string name)
        {
            if (entity == null) return;
            name = SanitizeName(name);
            if (name.Length == 0) return;

            ITreeAttribute tag = entity.WatchedAttributes.GetTreeAttribute("nametag");
            if (tag == null)
            {
                tag = new TreeAttribute();
                entity.WatchedAttributes["nametag"] = tag;
            }
            tag.SetString("name", name);
            entity.WatchedAttributes.SetString(NameKey, name);
            entity.WatchedAttributes.MarkPathDirty("nametag");
            entity.WatchedAttributes.MarkPathDirty(NameKey);
        }

        public static string SanitizeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            name = name.Trim();
            if (name.Length > 256) name = name.Substring(0, 256);
            var clean = new StringBuilder(Math.Min(name.Length, MaxNameLength));
            foreach (char c in name)
            {
                // Evita saltos, controles y etiquetas VTML en el nombre visible.
                if (char.IsControl(c) || c == '<' || c == '>') continue;
                clean.Append(c);
                if (clean.Length >= MaxNameLength) break;
            }
            return clean.ToString().Trim();
        }

        public static string CurrentName(Entity entity)
        {
            if (entity == null) return "";
            string given = entity.WatchedAttributes.GetString(NameKey, "");
            if (!string.IsNullOrWhiteSpace(given)) return given;
            return entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName ?? "";
        }

        static bool IsGearPart(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return true;
            string c = code.ToLowerInvariant();
            return c.Contains("shirt") || c.Contains("pants") || c.Contains("trouser")
                || c.Contains("armor") || c.Contains("cape") || c.Contains("backpack")
                || c.Contains("clothing") || c.Contains("accessory") || c.Contains("footwear");
        }

        static string Pretty(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return "";
            string normalized = code.Trim().ToLowerInvariant();
            switch (normalized)
            {
                case "baseskin": return Lang.Get("companionsmod:appearance-part-skin-tone");
                case "eyecolor": return Lang.Get("companionsmod:appearance-part-eye-color");
                case "underwear": return Lang.Get("companionsmod:appearance-part-underwear");
                case "voicetype": return Lang.Get("companionsmod:appearance-part-voice-type");
                case "voicepitch": return Lang.Get("companionsmod:appearance-part-voice-pitch");
                case "hairbase": return Lang.Get("companionsmod:appearance-part-hair-type");
                case "hairextra": return Lang.Get("companionsmod:appearance-part-hair-extra");
                case "facialexpression": return Lang.Get("companionsmod:appearance-part-facial-expression");
                case "mustache": return Lang.Get("companionsmod:appearance-part-mustache");
                case "beard": return Lang.Get("companionsmod:appearance-part-beard");
                case "haircolor": return Lang.Get("companionsmod:appearance-part-hair-color");
            }

            // Respaldo legible para partes que registren otros mods.
            string spaced = code.Replace('-', ' ').Replace('_', ' ');
            return char.ToUpperInvariant(spaced[0]) + spaced.Substring(1);
        }

        public static void PrepareEntity(Entity entity)
        {
            EnsureShapePartsBeforeTextureOverlays(entity?.GetBehavior<EntityBehaviorExtraSkinnable>());
        }

        static void EnsureShapePartsBeforeTextureOverlays(EntityBehaviorExtraSkinnable skin)
        {
            if (skin?.AvailableSkinParts == null || skin.AvailableSkinParts.Length < 2) return;
            var ordered = new List<SkinnablePart>(skin.AvailableSkinParts.Length);
            // Keep the relative order inside each type, preserving mod-defined dependencies.
            EnumSkinnableType[] order = { EnumSkinnableType.Shape, EnumSkinnableType.Texture, EnumSkinnableType.Voice };
            foreach (EnumSkinnableType type in order)
                foreach (SkinnablePart part in skin.AvailableSkinParts)
                    if (part != null && part.Type == type) ordered.Add(part);
            if (ordered.Count == skin.AvailableSkinParts.Length)
                skin.AvailableSkinParts = ordered.ToArray();
        }

        /// <summary>
        /// Mezcla variantes añadidas a la definición de jugador conservando sus datos
        /// completos (textura/forma/sonido), no solo el código visible en la GUI.
        /// </summary>
        static void MergeModVariants(ICoreAPI api, EntityBehaviorExtraSkinnable skin)
        {
            if (api?.World == null || skin?.AvailableSkinPartsByCode == null) return;
            EntityProperties player = api.World.GetEntityType(new AssetLocation("game", "player"));
            JsonObject parts = null;
            if (player?.Attributes != null && player.Attributes.KeyExists("skinnableParts"))
                parts = player.Attributes["skinnableParts"];
            if (parts == null || !parts.IsArray()) return;

            JsonObject[] list;
            try { list = parts.AsArray(); }
            catch { return; }
            if (list == null) return;

            foreach (JsonObject entry in list)
            {
                if (entry == null) continue;
                string code = entry["code"].AsString();
                if (string.IsNullOrWhiteSpace(code) || IsGearPart(code)) continue;
                if (!skin.AvailableSkinPartsByCode.TryGetValue(code, out SkinnablePart part) || part == null)
                    continue;
                JsonObject variants = entry["variants"];
                if (variants == null || !variants.IsArray()) continue;

                JsonObject[] variantList;
                try { variantList = variants.AsArray(); }
                catch { continue; }
                if (variantList == null) continue;

                var merged = new List<SkinnablePartVariant>(part.Variants ?? Array.Empty<SkinnablePartVariant>());
                part.VariantsByCode ??= new Dictionary<string, SkinnablePartVariant>();
                foreach (SkinnablePartVariant existing in merged)
                {
                    if (existing != null && !string.IsNullOrWhiteSpace(existing.Code)
                        && !part.VariantsByCode.ContainsKey(existing.Code))
                        part.VariantsByCode[existing.Code] = existing;
                }

                bool added = false;
                foreach (JsonObject variantJson in variantList)
                {
                    if (variantJson == null) continue;
                    SkinnablePartVariant variant;
                    try { variant = variantJson.AsObject<SkinnablePartVariant>(); }
                    catch { continue; }
                    if (variant == null || string.IsNullOrWhiteSpace(variant.Code)
                        || part.VariantsByCode.ContainsKey(variant.Code))
                        continue;

                    merged.Add(variant);
                    part.VariantsByCode[variant.Code] = variant;
                    added = true;
                }

                if (added) part.Variants = merged.ToArray();
            }
        }
    }
}
