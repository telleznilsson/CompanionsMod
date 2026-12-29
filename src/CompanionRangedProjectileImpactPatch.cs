using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;

namespace CompanionsMod
{
    /// <summary>
    /// Atribuye el impacto al proyectil que produjo el daño. No utiliza cambios globales
    /// de salud, que podrían proceder del jugador, otro compañero u otro atacante.
    /// </summary>
    [HarmonyPatch(typeof(Entity), nameof(Entity.OnHurt))]
    internal static class CompanionRangedProjectileImpactPatch
    {
        static void Postfix(Entity __instance, DamageSource __0, float __1)
        {
            Entity projectileEntity = __0?.SourceEntity;
            if (projectileEntity is not IProjectile projectile || projectile.FiredBy == null) return;
            EntityBehaviorCompanion behavior = projectile.FiredBy.GetBehavior<EntityBehaviorCompanion>();
            behavior?.RegisterRangedProjectileImpact(projectileEntity, __instance);
        }
    }
}
