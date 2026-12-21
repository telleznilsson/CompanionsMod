using HarmonyLib;
using Vintagestory.API.Common;

namespace CompanionsMod
{
    /// <summary>
    /// Mientras la ventana de un acompañante está abierta, Shift+clic desde un
    /// inventario personal del jugador debe ordenar/mover únicamente entre sus
    /// propios inventarios. El comportamiento vanilla permite cualquier inventario
    /// abierto y por eso enviaba el objeto al inventario del NPC.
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
            if (op == null || !op.ShiftDown || op.ActingPlayer == null)
            {
                return true;
            }

            IPlayerInventoryManager manager = op.ActingPlayer.InventoryManager;
            if (manager == null || !HasOpenCompanionInventory(manager))
            {
                return true;
            }

            // No interceptar cofres, inventarios ajenos ni el propio inventario del NPC.
            IInventory ownInventory = manager.GetOwnInventory(__instance.ClassName);
            if (!object.ReferenceEquals(ownInventory, __instance))
            {
                return true;
            }

            ItemSlot clickedSlot = __instance[slotId];
            if (clickedSlot == null || clickedSlot.Empty)
            {
                return true;
            }

            // Mantiene el paquete de sincronización del método vanilla, pero limita
            // los destinos a los inventarios personales del jugador.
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
                    && baseInventory.ClassName == "companiongear")
                {
                    return true;
                }
            }

            return false;
        }
    }
}
