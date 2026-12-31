using System;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Permite que el propietario ayude con golpes melee al mismo enemigo que está
    /// combatiendo su compañero contratado, evitando que los invulnerability frames
    /// del golpe aliado descarten el apoyo del jugador. Funciona en combate general,
    /// no solo durante tormentas temporales. La excepción exige mismo dueño, mismo
    /// objetivo de combate y proximidad física entre el compañero y ese objetivo.
    /// </summary>
    [HarmonyPatch(typeof(Entity), "ReceiveDamage")]
    internal static class CompanionOwnerMeleeDamagePatch
    {
        static void Prefix(Entity __instance, ref DamageSource damageSource)
        {
            if (__instance?.World == null || damageSource == null
                || __instance is EntityPlayerBot) return;
            if (damageSource.Source != EnumDamageSource.Player
                || !(damageSource.SourceEntity is EntityPlayer attacker)) return;

            if (damageSource.Type != EnumDamageType.SlashingAttack
                && damageSource.Type != EnumDamageType.BluntAttack
                && damageSource.Type != EnumDamageType.PiercingAttack) return;

            // Solo el compañero contratado por este jugador y que esté siguiendo
            // exactamente a la entidad golpeada habilita el bypass. El radio limita
            // la excepción al enfrentamiento cercano, no a aliados en otra zona.
            Entity[] nearbyCompanions = __instance.World.GetEntitiesAround(
                __instance.Pos.XYZ, 6f, 4f,
                candidate => candidate is EntityPlayerBot bot
                    && bot.GetBehavior<EntityBehaviorCompanion>() is EntityBehaviorCompanion companion
                    && companion.IsHired
                    && companion.OwnerUid == attacker.PlayerUID
                    && companion.IsCombatTarget(__instance));

            if (nearbyCompanions != null && nearbyCompanions.Length > 0)
                damageSource.IgnoreInvFrames = true;
        }

        /// <summary>
        /// Cuando el dueño recibe daño causado por una entidad, todos sus compañeros
        /// contratados cercanos registran al causante como amenaza retaliatoria propia.
        /// Se usa el causante real (también para proyectiles) y nunca se clasifica como
        /// hostil al dueño ni a otros compañeros del mismo jugador.
        /// </summary>
        static void Postfix(Entity __instance, object[] __args)
        {
            if (!(__instance is EntityPlayer ownerEntity)
                || ownerEntity.World == null || ownerEntity.World.Side != EnumAppSide.Server
                || __args == null || __args.Length < 2
                || !(__args[0] is DamageSource damageSource)) return;

            float incomingDamage;
            try { incomingDamage = Convert.ToSingle(__args[1]); }
            catch { return; }
            if (incomingDamage <= 0f) return;

            Entity attacker = null;
            try { attacker = damageSource.GetCauseEntity(); } catch { }
            if (attacker == null || !attacker.Alive || attacker.World != ownerEntity.World
                || attacker.Pos.Dimension != ownerEntity.Pos.Dimension) return;

            Entity[] nearbyCompanions = ownerEntity.World.GetEntitiesAround(
                ownerEntity.Pos.XYZ,
                EntityBehaviorCompanion.OwnerDefenseAssistRadius,
                EntityBehaviorCompanion.OwnerDefenseAssistRadius,
                candidate => candidate is EntityPlayerBot);
            if (nearbyCompanions == null || nearbyCompanions.Length == 0) return;

            foreach (Entity candidate in nearbyCompanions)
            {
                EntityBehaviorCompanion companion = candidate?.GetBehavior<EntityBehaviorCompanion>();
                if (companion == null || !companion.IsHired
                    || companion.OwnerUid != ownerEntity.PlayerUID
                    || candidate.Pos.Dimension != ownerEntity.Pos.Dimension) continue;
                companion.RegisterOwnerAttacker(attacker);
            }
        }
    }
}
