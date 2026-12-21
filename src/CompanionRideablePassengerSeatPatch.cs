using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Vanilla EntityRideableSeat.CanMount intentionally accepts only EntityPlayer.
    /// That also rejects NPC companions, including on the passive rear pillion seat.
    /// Permit only a currently hired CompanionsMod NPC on a non-controllable rideable
    /// seat. Controlling seats and every other entity keep the vanilla decision.
    /// This does not grant controls to the passenger or alter the mount's movement.
    /// </summary>
    [HarmonyPatch(typeof(EntityRideableSeat), nameof(EntityRideableSeat.CanMount))]
    internal static class CompanionRideablePassengerSeatPatch
    {
        static bool Prefix(EntityRideableSeat __instance, EntityAgent entityAgent, ref bool __result)
        {
            if (__instance == null || entityAgent == null) return true;

            EntityBehaviorCompanion companion =
                entityAgent.GetBehavior<EntityBehaviorCompanion>();

            if (companion?.IsHired != true) return true;

            // A hired companion may occupy only the extra passenger/pillion seat.
            // Keep the primary rider seat and any other controllable seat vanilla-locked.
            if (__instance.Config == null || __instance.Config.Controllable) return true;

            __result = true;
            return false;
        }
    }
}
