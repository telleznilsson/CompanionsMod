using System;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Inventario del acompañante: 25 ranuras de equipo, 6 de almacenamiento base y hasta 128
    /// ranuras adicionales aportadas por las cuatro mochilas equipadas. La capacidad adicional
    /// real depende de las mochilas; el inventario reserva espacio suficiente para no truncarla.
    /// Las mochilas vanilla conservan su límite histórico de 8 ranuras por unidad.
    /// CompanionCompat puede completar mochilas externas que no declaran el atributo estándar.
    /// </summary>
    public static class CompanionGear
    {
        public const int GearVersion = 7;
        // v7 añade una quinta ranura de herramientas/armas y coloca la armadura
        // inmediatamente después. Las ranuras posteriores se desplazan +1.
        public const int HotbarStart = 0, HotbarCount = 5;
        public const int Armor1 = 5, Armor2 = 6, Armor3 = 7;
        public const int BackpackStart = 8, BackpackCount = 4, BackpackSlotsPerItem = 8;
        // Compatibilidad de código: Bag identifica la primera ranura de mochila.
        public const int Bag = BackpackStart;
        public const int FoodStart = 12, FoodCount = 4;
        public const int HealStart = 16, HealCount = 3;
        public const int BowSlot = 19;
        public const int ArrowStart = 20, ArrowCount = 4;
        public const int OffhandSlot = 24;
        // Alias conservado para compatibilidad con código interno de versiones anteriores.
        public const int OffhandLightSlot = OffhandSlot;
        // Límite global alto para mochilas externas. Cuatro mochilas de 17 ranuras (68 total)
        // y combinaciones superiores quedan soportadas sin reconstruir el inventario en caliente.
        public const int StorageStart = 25, StorageBase = 6, StorageExtraMax = 128;
        public const int StorageCount = StorageBase + StorageExtraMax;
        public const int SlotCount = StorageStart + StorageCount;

        public static InventoryGeneric Create(ICoreAPI api, long entityId)
        {
            // El inventario del NPC es temporal para el jugador: al cerrar la GUI debe
            // salir también de Inventories/InventoriesOrdered, no solo de OpenedInventories.
            // Así no queda disponible como reserva automática de herramientas ni como
            // destino de transferencias cuando la ventana ya está cerrada.
            return new CompanionGearInventory(api, entityId);
        }

        /// <summary>Ranuras extra aportadas por las cuatro mochilas equipadas, hasta 128 en total.</summary>
        public static int BagQuantity(IInventory inv)
        {
            if (inv == null) return 0;
            int total = 0;
            for (int i = 0; i < BackpackCount; i++)
            {
                int slotId = BackpackStart + i;
                if (slotId >= inv.Count) break;
                total += CompanionCompat.BagSlots(inv[slotId].Itemstack?.Collectible);
            }
            return Math.Min(StorageExtraMax, total);
        }

        public static bool HasAnyBackpack(IInventory inv)
        {
            if (inv == null) return false;
            for (int i = 0; i < BackpackCount; i++)
            {
                int slotId = BackpackStart + i;
                if (slotId < inv.Count && IsBagItem(inv[slotId].Itemstack?.Collectible)) return true;
            }
            return false;
        }

        /// <summary>Ranuras utilizables: 6 de base más la capacidad combinada de las mochilas equipadas.</summary>
        public static int StorageCapacity(IInventory inv)
        {
            int capacity = Math.Min(StorageCount, StorageBase + BagQuantity(inv));
            if (inv == null) return capacity;

            // Conserva temporalmente las ranuras superiores que ya contienen objetos
            // de una versión anterior o de una mochila recién retirada. La capacidad
            // vuelve a su valor normal cuando se vacían; así nunca se pierden drops
            // durante la migración ni al quitar una mochila con el inventario ocupado.
            int highestOccupied = -1;
            for (int i = StorageBase; i < StorageCount; i++)
            {
                int slotId = StorageStart + i;
                if (slotId >= inv.Count) break;
                if (inv[slotId].Itemstack != null) highestOccupied = i;
            }
            if (highestOccupied >= capacity) capacity = highestOccupied + 1;
            return Math.Min(StorageCount, capacity);
        }

        /// <summary>Ground Storage tiene reglas propias de capacidad/colocación y no admite la
        /// transferencia de inventario genérica que usa el depósito de los compañeros.</summary>
        public static bool IsGroundStorage(IBlockEntityContainer container)
        {
            if (container == null) return false;
            if (string.Equals(container.GetType().Name, "BlockEntityGroundStorage", StringComparison.Ordinal))
                return true;
            InventoryBase inventory = container.Inventory as InventoryBase;
            return inventory != null
                && string.Equals(inventory.ClassName, "groundstorage", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsBagItem(CollectibleObject c)
        {
            JsonObject bp = c?.Attributes?["backpack"];
            if (bp != null && bp.Exists) return true;
            return CompanionCompat.IsConfiguredBag(c);
        }

        public static bool IsBowItem(CollectibleObject c)
        {
            return c is ItemBow || CompanionCompat.IsBow(c);
        }

        /// <summary>Comprueba la compatibilidad de munición con el arco que se está usando.</summary>
        public static bool AmmoFits(ItemStack bow, ItemStack arrow)
        {
            return CompanionCompat.AmmoFits(bow?.Collectible, arrow?.Collectible);
        }

        public static bool IsArrowItem(CollectibleObject c)
        {
            string path = c?.Code?.Path;
            if (!string.IsNullOrEmpty(path) && path.StartsWith("arrow-", StringComparison.OrdinalIgnoreCase)) return true;
            return CompanionCompat.IsArrow(c);
        }

        public static bool IsArrowItem(ItemStack stack)
        {
            if (stack?.Collectible == null) return false;
            JsonObject attr = stack.ItemAttributes?["arrowEntityCode"];
            return (attr != null && attr.Exists) || IsArrowItem(stack.Collectible);
        }

        /// <summary>Roca suelta vanilla que puede lanzarse a mano; excluye ladrillos y bloques trabajados.</summary>
        public static bool IsThrowingStoneItem(CollectibleObject collectible)
        {
            string path = collectible?.Code?.Path;
            return collectible?.Code?.Domain == "game"
                && !string.IsNullOrEmpty(path)
                && path.StartsWith("stone-", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsThrowingStoneItem(ItemStack stack)
        {
            return stack?.Collectible != null && stack.StackSize > 0
                && IsThrowingStoneItem(stack.Collectible) && !IsArrowItem(stack);
        }

        /// <summary>Objetos que pueden ocupar visualmente la mano secundaria como fuente de luz.</summary>
        public static bool IsOffhandLightItem(CollectibleObject c)
        {
            if (c == null) return false;

            // La emisión LightHsv por sí sola no convierte un objeto en equipo portátil:
            // cristales, minerales, drops luminosos y otros objetos emisores no deben
            // aparecer espontáneamente en la mano secundaria. Aceptar solo familias de
            // fuentes que el jugador puede llevar en la mano: faroles, antorchas, lámparas
            // y velas, tanto vanilla como de mods que usen esos nombres de código.
            string path = c.Code?.Path;
            if (string.IsNullOrEmpty(path)) return false;
            return path.IndexOf("lantern", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("torch", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("lamp", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("candle", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Identifica escudos vanilla y escudos de mods que declaren atributos shield.</summary>
        public static bool IsShieldItem(CollectibleObject c)
        {
            if (c == null) return false;
            JsonObject shield = c.Attributes?["shield"];
            return c is ItemShield || (shield != null && shield.Exists);
        }

        /// <summary>Objetos admitidos en la mano secundaria: una fuente de luz o un escudo.</summary>
        public static bool IsOffhandItem(CollectibleObject c)
        {
            return IsOffhandLightItem(c) || IsShieldItem(c);
        }

        public static bool IsFoodItem(CollectibleObject c)
        {
            FoodNutritionProperties np = c?.NutritionProps;
            return np != null && np.Satiety > 0 && np.Health >= 0;
        }

        public static bool IsHealItem(CollectibleObject c)
        {
            if (c == null) return false;
            JsonObject a = c.Attributes;
            if (a != null && a["health"].Exists) return true;
            string p = c.Code?.Path ?? "";
            return p.Contains("bandage") || p.Contains("poultice") || p.Contains("medic") || p.Contains("herbal");
        }

        /// <summary>Herramientas, armas, armaduras y mochilas: no se llevan al cofre como botín.</summary>
        public static bool IsEquipmentLike(ItemStack st)
        {
            CollectibleObject c = st?.Collectible;
            if (c == null) return false;
            if (CompanionCompat.ToolOf(c) != null || CompanionCompat.IsConfiguredWeapon(c)
                || IsBagItem(c) || IsBowItem(c) || IsArrowItem(st) || IsThrowingStoneItem(st) || IsOffhandItem(c)
                || IsFoodItem(c) || IsHealItem(c)) return true;
            if (CompanionDress.TryGetDressType(st, out EnumCharacterDressType t) && CompanionDress.IsArmorType(t)) return true;
            return false;
        }
    }

    /// <summary>Inventario temporal de UI: vuelve a registrarse al abrirlo y se retira
    /// del administrador del jugador al cerrar la ventana.</summary>
    internal sealed class CompanionGearInventory : InventoryGeneric
    {
        public CompanionGearInventory(ICoreAPI api, long entityId)
            : base(CompanionGear.SlotCount, "companiongear", entityId.ToString(), api,
                (slotId, inv) => new GearSlot(inv, slotId))
        {
        }

        public override bool RemoveOnClose => true;
    }

    public class GearSlot : ItemSlot
    {
        readonly int slotId;

        public GearSlot(InventoryBase inventory, int slotId) : base(inventory)
        {
            this.slotId = slotId;
            if (IsBackpackSlot) MaxSlotStackSize = 1;
        }

        bool IsBackpackSlot =>
            slotId >= CompanionGear.BackpackStart && slotId < CompanionGear.BackpackStart + CompanionGear.BackpackCount;

        bool CanAcceptBackpack(ItemSlot sourceSlot)
        {
            ItemStack sourceStack = sourceSlot?.Itemstack;
            CollectibleObject bag = sourceStack?.Collectible;
            if (bag == null || !CompanionGear.IsBagItem(bag)) return false;

            // Conserva las protecciones generales de ItemSlot.CanHold/CanTakeFrom, pero omite
            // únicamente storageFlags: PutLocked y CanStoreTags siguen aplicándose a la ranura.
            if (Inventory?.PutLocked == true) return false;
            if (!CanStoreTags.IsEmpty && !bag.GetTags(sourceStack).Overlaps(CanStoreTags)) return false;
            return Inventory == null || Inventory.CanContain(this, sourceSlot);
        }

        public override bool CanHold(ItemSlot sourceSlot)
        {
            // La ranura de mochila decide por reconocimiento de mochila, no por storageFlags.
            // Algunas mochilas externas declaran flags distintos de General y la base las rechazaba.
            if (IsBackpackSlot) return CanAcceptBackpack(sourceSlot);
            return base.CanHold(sourceSlot) && Accepts(sourceSlot?.Itemstack);
        }

        public override bool CanTakeFrom(ItemSlot sourceSlot, EnumMergePriority priority = EnumMergePriority.AutoMerge)
        {
            if (IsBackpackSlot)
            {
                // Una mochila no se apila: solo una unidad en una ranura vacía.
                return Itemstack == null && CanAcceptBackpack(sourceSlot);
            }
            return base.CanTakeFrom(sourceSlot, priority) && Accepts(sourceSlot?.Itemstack);
        }

        bool Accepts(ItemStack stack)
        {
            if (stack?.Collectible == null) return true;
            CollectibleObject c = stack.Collectible;

            if (slotId >= CompanionGear.HotbarStart && slotId < CompanionGear.HotbarStart + CompanionGear.HotbarCount)
                return CompanionCompat.ToolOf(c) != null || CompanionCompat.AttackPower(stack) > 0.5f
                    || CompanionCompat.IsConfiguredWeapon(c);
            if (slotId >= CompanionGear.BackpackStart && slotId < CompanionGear.BackpackStart + CompanionGear.BackpackCount)
                return CompanionGear.IsBagItem(c);
            if (slotId >= CompanionGear.FoodStart && slotId < CompanionGear.FoodStart + CompanionGear.FoodCount)
                return CompanionGear.IsFoodItem(c);
            if (slotId >= CompanionGear.HealStart && slotId < CompanionGear.HealStart + CompanionGear.HealCount)
                return CompanionGear.IsHealItem(c);
            if (slotId == CompanionGear.BowSlot) return CompanionGear.IsBowItem(c);
            if (slotId >= CompanionGear.ArrowStart && slotId < CompanionGear.ArrowStart + CompanionGear.ArrowCount)
                return CompanionGear.IsArrowItem(stack) || CompanionGear.IsThrowingStoneItem(stack);
            if (slotId == CompanionGear.OffhandSlot) return CompanionGear.IsOffhandItem(c);

            if (slotId >= CompanionGear.Armor1 && slotId <= CompanionGear.Armor3)
            {
                EnumCharacterDressType want = slotId == CompanionGear.Armor1 ? EnumCharacterDressType.ArmorHead
                    : slotId == CompanionGear.Armor2 ? EnumCharacterDressType.ArmorBody
                    : EnumCharacterDressType.ArmorLegs;
                if (CompanionDress.TryGetDressType(stack, out EnumCharacterDressType t)) return t == want;
                return c.Code != null && c.Code.Path.StartsWith("armor-");
            }

            // Las ranuras extra de almacenamiento solo existen si hay mochilas equipadas.
            if (slotId >= CompanionGear.StorageStart + CompanionGear.StorageBase)
            {
                int extraIndex = slotId - (CompanionGear.StorageStart + CompanionGear.StorageBase);
                return extraIndex < CompanionGear.BagQuantity(Inventory);
            }
            return true;
        }
    }
}
