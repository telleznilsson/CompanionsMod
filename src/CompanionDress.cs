using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>Utilidades de vestimenta: tipo de prenda y ropa aleatoria al aparecer.</summary>
    public static class CompanionDress
    {
        public static bool IsArmorType(EnumCharacterDressType t)
        {
            return t == EnumCharacterDressType.ArmorHead
                || t == EnumCharacterDressType.ArmorBody
                || t == EnumCharacterDressType.ArmorLegs;
        }

        /// <summary>Averigua el hueco de vestimenta usando primero la interfaz oficial de wearables.</summary>
        public static bool TryGetDressType(ItemStack stack, out EnumCharacterDressType type)
        {
            type = EnumCharacterDressType.Foot;
            CollectibleObject c = stack?.Collectible;
            if (c?.Code == null) return false;

            // 1) Interfaz oficial: es la misma ruta que usa ItemSlotCharacter.IsDressType.
            // Forgotten Armory 2.0 y otros sistemas de wearables pueden exponer sus ranuras
            // mediante IWearableStatsSupplier sin publicar clothescategory como atributo plano.
            IWearableStatsSupplier supplier = c.GetCollectibleInterface<IWearableStatsSupplier>();
            if (supplier != null)
            {
                try
                {
                    EnumCharacterDressType supplied = supplier.GetDressType(new DummySlot(stack));
                    if (supplied != EnumCharacterDressType.Unknown
                        && Enum.IsDefined(typeof(EnumCharacterDressType), supplied))
                    {
                        type = supplied;
                        return true;
                    }
                }
                catch { /* Continúa con las vías JSON/vanilla por si el proveedor no está listo. */ }
            }

            // 2) Atributo estándar. También acepta categoryCode de attachableToEntity,
            // que el propio juego consulta como alternativa cuando clothescategory falta.
            string cat = c.Attributes?["clothescategory"]?.AsString();
            if (string.IsNullOrEmpty(cat))
                cat = c.Attributes?["attachableToEntity"]?["categoryCode"]?.AsString();
            if (!string.IsNullOrEmpty(cat) && Enum.TryParse(cat, true, out type)) return true;

            // 3) Por el código: armor-<head|body|legs>..., clothes-<tipo>-...
            string[] seg = c.Code.Path.Split('-');
            if (seg.Length >= 2)
            {
                if (seg[0] == "armor" && Enum.TryParse("armor" + seg[1], true, out type)) return true;
                if (seg[0] == "clothes" && Enum.TryParse(seg[1], true, out type)) return true;
            }

            // 4) Clase antigua, como respaldo para mods anteriores.
#pragma warning disable CS0618
            if (c is ItemWearable w) { type = w.DressType; return true; }
#pragma warning restore CS0618

            // 5) Regla JSON como último recurso: nunca desplaza una clasificación nativa.
            if (CompanionCompat.TryGetArmorSlot(c, out type)) return true;
            type = EnumCharacterDressType.Foot;
            return false;
        }

        // Compatibilidad con llamadores que solo tienen el CollectibleObject.
        public static bool TryGetDressType(CollectibleObject c, out EnumCharacterDressType type)
        {
            return c != null
                ? TryGetDressType(new ItemStack(c), out type)
                : FailDressType(out type);
        }

        static bool FailDressType(out EnumCharacterDressType type)
        {
            type = EnumCharacterDressType.Foot;
            return false;
        }

        /// <summary>Viste al acompañante con ropa común aleatoria (solo huecos vacíos).</summary>
        public static void RandomDress(InventoryBase dress, IWorldAccessor world, Random rand)
        {
            if (dress == null) return;

            var byType = new Dictionary<EnumCharacterDressType, List<Item>>();
            foreach (Item item in world.Items)
            {
                if (item?.Code == null || !item.Code.Path.StartsWith("clothes-")) continue;
                if (!TryGetDressType(item, out EnumCharacterDressType t) || IsArmorType(t)) continue;
                if (!byType.TryGetValue(t, out List<Item> list)) byType[t] = list = new List<Item>();
                list.Add(item);
            }

            // tipo, probabilidad de llevarlo
            var wanted = new (EnumCharacterDressType type, double chance)[]
            {
                (EnumCharacterDressType.UpperBody, 1.0),
                (EnumCharacterDressType.LowerBody, 1.0),
                (EnumCharacterDressType.Foot, 1.0),
                (EnumCharacterDressType.Head, 0.4),
                (EnumCharacterDressType.Waist, 0.5),
                (EnumCharacterDressType.Shoulder, 0.25),
                (EnumCharacterDressType.Neck, 0.25),
                (EnumCharacterDressType.Hand, 0.3)
            };

            foreach (var (type, chance) in wanted)
            {
                if (rand.NextDouble() > chance) continue;
                if (!byType.TryGetValue(type, out List<Item> list) || list.Count == 0) continue;
                int idx = (int)type;
                if (idx < 0 || idx >= dress.Count || dress[idx].Itemstack != null) continue;
                dress[idx].Itemstack = new ItemStack(list[rand.Next(list.Count)]);
                dress[idx].MarkDirty();
            }
        }
    }
}
