using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    /// <summary>
    /// Evita que el compañero contratado tape un hostil situado detrás durante el
    /// golpe del dueño, pero conserva la selección vanilla del propio compañero
    /// cuando no hay un enemigo más lejano sobre el mismo rayo.
    /// </summary>
    [HarmonyPatch(typeof(Entity), "IntersectsRay")]
    internal static class CompanionMeleeSelectionPatch
    {
        static bool Prefix(Entity __instance, Ray __0, AABBIntersectionTest __1,
            ref double __2, ref int __3, ref bool __result)
        {
            if (__instance?.World == null || __instance.Code?.Path != "helper") return true;

            EntityBehaviorCompanion companion = __instance.GetBehavior<EntityBehaviorCompanion>();
            if (companion == null || !companion.IsHired || string.IsNullOrEmpty(companion.OwnerUid)) return true;

            IPlayer owner = __instance.World.PlayerByUid(companion.OwnerUid);
            EntityPlayer ownerEntity = owner?.Entity as EntityPlayer;
            if (ownerEntity?.Controls == null) return true;
            // Si el jugador está apuntando directamente al compañero, se conserva
            // su selección incluso si un hostil coincide con el mismo rayo detrás.
            if (owner.CurrentEntitySelection?.Entity == __instance) return true;

            bool ownerIsAttacking = ownerEntity.Controls.LeftMouseDown
                || ownerEntity.Controls.HandUse == EnumHandInteract.HeldItemAttack;
            if (!ownerIsAttacking) return true;

            // No anular la selección del compañero de forma global. Solo ceder su
            // intersección cuando un enemigo hostil también corta este mismo rayo y
            // está detrás de él; así el golpe llega al enemigo sin volver intangible
            // al NPC para los ataques del dueño.
            if (__instance.SelectionBox == null
                || !__1.RayIntersectsWithCuboid(__instance.SelectionBox,
                    __instance.Pos.X, __instance.Pos.InternalY, __instance.Pos.Z))
                return true;

            double companionDistance = __instance.Pos.SquareDistanceTo(__0.origin);
            Entity[] candidates = __instance.World.GetEntitiesAround(
                ownerEntity.Pos.XYZ, 9f, 8f,
                candidate => candidate != null && candidate != __instance && candidate.Alive);
            if (candidates == null || candidates.Length == 0) return true;

            foreach (Entity candidate in candidates)
            {
                if (candidate == null || candidate == __instance || !candidate.Alive
                    || candidate.Pos.Dimension != __instance.Pos.Dimension
                    || candidate.Code == null || candidate.Code.Path == "helper") continue;

                // Solo ceder la intersección por el objetivo real que este compañero
                // está enfrentando o del que se está replegando. Un hostil genérico en
                // otra dirección no debe volver a ocultar la hitbox del NPC.
                if (!companion.IsCombatTarget(candidate)) continue;

                int hostileSelectionBoxIndex = 0;
                if (candidate.IntersectsRay(__0, __1, out double hostileDistance,
                    ref hostileSelectionBoxIndex)
                    && hostileDistance > companionDistance + 0.001d)
                {
                    __result = false;
                    __2 = 0d;
                    __3 = 0;
                    return false;
                }
            }

            // Ningún hostil está detrás: conservar el resultado de Entity.IntersectsRay.
            return true;
        }
    }
}
