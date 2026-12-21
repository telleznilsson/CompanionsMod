using HarmonyLib;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// The helper entity definition is shared by hired companions and uncontracted
    /// world spawns. Keep vanilla mortally-wounded handling exclusive to contracted
    /// companions; uncontracted helpers must follow the normal vanilla death path.
    /// This prefix runs on both client and server so neither side can start the KO
    /// state or its wounded animation for an uncontracted helper.
    /// </summary>
    [HarmonyPatch(typeof(EntityBehaviorMortallyWoundable), nameof(EntityBehaviorMortallyWoundable.OnEntityReceiveDamage))]
    internal static class CompanionMortallyWoundableScopePatch
    {
        static bool Prefix(EntityBehaviorMortallyWoundable __instance)
        {
            if (__instance?.entity == null) return true;

            EntityBehaviorCompanion companion =
                __instance.entity.GetBehavior<EntityBehaviorCompanion>();

            // Leave the vanilla behavior untouched for all other entity types.
            // For this mod's helper, only an active owner enables KO/rescue.
            return companion == null || companion.IsHired;
        }
    }
}
