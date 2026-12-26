using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Common;

namespace CompanionsMod
{
    /// <summary>
    /// Shift+clic desde el inventario del compañero envía los objetos a inventarios
    /// personales. El filtro de destinos de abajo impide que ese inventario se utilice
    /// como destino de otros contenedores o de la selección automática de herramientas.
    /// </summary>
    [HarmonyPatch(typeof(InventoryBase), nameof(InventoryBase.ActivateSlot))]
    internal static class CompanionPlayerInventoryShiftClickPatch
    {
        static bool Prefix(
            InventoryBase __instance,
            int slotId,
            ItemSlot sourceSlot,
            ref ItemStackMoveOperation op,
            ref object __result)
        {
            if (op == null || !op.ShiftDown || op.ActingPlayer == null
                || !string.Equals(__instance.ClassName, "companiongear", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            IPlayerInventoryManager manager = op.ActingPlayer.InventoryManager;
            if (manager == null || !HasOpenCompanionInventory(manager))
            {
                return true;
            }

            ItemSlot clickedSlot = __instance[slotId];
            if (clickedSlot == null || clickedSlot.Empty)
            {
                return true;
            }

            // Mantiene el paquete de sincronización vanilla y limita el destino de una
            // extracción explícita desde el compañero a los inventarios personales.
            // Shift+clic iniciado en cofres/jugador conserva el flujo vanilla; el parche
            // de GetBestSuitedSlot excluye siempre companiongear como destino.
            __result = __instance.InvNetworkUtil.GetActivateSlotPacket(slotId, op);
            op.RequestedQuantity = clickedSlot.StackSize;
            manager.TryTransferAway(clickedSlot, ref op, true);
            return false;
        }

        static bool HasOpenCompanionInventory(IPlayerInventoryManager manager)
        {
            foreach (IInventory inventory in manager.OpenedInventories)
            {
                if (inventory is InventoryBase baseInventory
                    && string.Equals(baseInventory.ClassName, "companiongear", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>El inventario del compañero no participa en búsquedas automáticas de
    /// ranuras. Las transferencias manuales por Shift+clic desde el inventario del
    /// jugador siguen permitidas.</summary>
    [HarmonyPatch(typeof(InventoryBase), nameof(InventoryBase.GetBestSuitedSlot),
        new Type[] { typeof(ItemSlot), typeof(ItemStackMoveOperation), typeof(List<ItemSlot>) })]
    internal static class CompanionGearAutomaticDestinationPatch
    {
        static bool Prefix(InventoryBase __instance, ItemSlot sourceSlot, ItemStackMoveOperation op,
            List<ItemSlot> skipSlots, ref WeightedSlot __result)
        {
            if (__instance == null
                || !string.Equals(__instance.ClassName, "companiongear", StringComparison.OrdinalIgnoreCase))
                return true;

            // Un Shift+clic iniciado en el inventario personal del jugador es una
            // transferencia manual explícita hacia la GUI abierta y debe seguir
            // funcionando. La exclusión se aplica a búsquedas automáticas (por
            // ejemplo, destinos genéricos al reemplazar/guardar herramientas).
            bool explicitPlayerShiftClick = false;
            if (op != null && op.ShiftDown && sourceSlot?.Inventory != null
                && op.ActingPlayer?.InventoryManager is IPlayerInventoryManager playerManager)
            {
                IInventory ownInventory = playerManager.GetOwnInventory(sourceSlot.Inventory.ClassName);
                explicitPlayerShiftClick = ReferenceEquals(ownInventory, sourceSlot.Inventory);
            }
            if (explicitPlayerShiftClick) return true;

            __result = new WeightedSlot();
            return false;
        }
    }
}
