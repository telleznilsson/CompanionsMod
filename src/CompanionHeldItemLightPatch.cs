using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// EntityPlayer calcula LightHsv mezclando la luz del itemstack de ambas manos.
    /// EntityPlayerBot no hereda ese override; replicamos la misma composición solo
    /// para acompañantes contratados, de modo que linternas/antorchas equipadas emitan
    /// luz dinámica real sin afectar a otros NPC ni a entidades ajenas.
    /// </summary>
    [HarmonyPatch(typeof(Entity), "get_LightHsv")]
    internal static class CompanionHeldItemLightPatch
    {
        static void Postfix(Entity __instance, ref byte[] __result)
        {
            if (__instance?.World == null || !(__instance is EntityPlayerBot) || !(__instance is EntityAgent agent)) return;

            EntityBehaviorCompanion companion = __instance.GetBehavior<EntityBehaviorCompanion>();
            if (companion?.IsHired != true) return;

            byte[] rightLight = GetHandLight(__instance, agent.RightHandItemSlot?.Itemstack);
            byte[] leftLight = GetHandLight(__instance, agent.LeftHandItemSlot?.Itemstack);
            if (rightLight == null || rightLight.Length < 3 || rightLight[2] == 0) rightLight = null;
            if (leftLight == null || leftLight.Length < 3 || leftLight[2] == 0) leftLight = null;
            if (rightLight == null && leftLight == null) return;

            byte[] handsLight = ColorUtil.MergeLightHSV(rightLight, leftLight);
            if (handsLight == null || handsLight.Length < 3 || handsLight[2] == 0) return;

            // Conserva otras fuentes dinámicas preexistentes (por ejemplo, fuego)
            // y combina la linterna de la mano secundaria igual que el jugador vanilla.
            __result = __result == null || __result.Length < 3
                ? handsLight
                : ColorUtil.MergeLightHSV(__result, handsLight);
        }

        static byte[] GetHandLight(Entity entity, ItemStack stack)
        {
            if (stack?.Collectible == null || entity?.World?.BlockAccessor == null) return null;
            return stack.Collectible.GetLightHsv(entity.World.BlockAccessor, null, stack);
        }
    }
}
