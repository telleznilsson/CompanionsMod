using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// EntityBehaviorRipHarvestable assumes that a ripHarvest attack comes from a real
    /// EntityPlayer and that the victim has EntityBehaviorHarvestable. Companion melee
    /// damage is ordinary entity damage, not a player harvesting action. Skip only this
    /// optional vanilla rip-harvest callback for hired companions so normal damage
    /// processing can continue without entering its unsafe player/harvestable path.
    /// The companion's own corpse-loot/skin system remains unchanged.
    /// </summary>
    [HarmonyPatch(typeof(EntityBehaviorRipHarvestable), nameof(EntityBehaviorRipHarvestable.OnEntityReceiveDamage))]
    internal static class CompanionRipHarvestableNpcHitPatch
    {
        static bool Prefix(DamageSource damageSource)
        {
            var sourceEntity = damageSource?.SourceEntity;
            if (sourceEntity == null) return true;

            EntityBehaviorCompanion companion = sourceEntity.GetBehavior<EntityBehaviorCompanion>();
            return companion?.IsHired != true;
        }
    }
}
