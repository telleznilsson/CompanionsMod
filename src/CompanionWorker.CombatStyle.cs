using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        const float GroundMeleeSwitchDistance = 5.0f;

        // Compromiso temporal por objetivo: ataque a distancia (arco/piedra) lejos,
        // melee en contacto.
        // No consulta preferencias neuronales ni inicia maniobras de alejamiento.
        // La histéresis solo evita alternancias cerca del umbral al volver a arco.
        long combatStyleTargetEntityId;
        long combatStylePendingSinceMs;
        bool combatStyleInitialized;
        bool combatStyleUseBow;
        bool combatStylePendingUseBow;
        Vec3d combatSessionDefenseAnchor;

        void ResetCombatStyleCommitment()
        {
            combatStyleTargetEntityId = 0L;
            combatStylePendingSinceMs = 0L;
            combatStyleInitialized = false;
            combatStyleUseBow = false;
            combatStylePendingUseBow = false;
            combatSessionDefenseAnchor = null;
        }

        bool ResolveCombatStyleCommitment(Entity foe, bool rangedEquipmentReady,
            bool meleeWeaponAvailable, bool flyingTarget, bool flyingTargetMeleeReachable,
            double meleeBodyDistance, float meleeSwitchDistance, bool rangedUsesStone)
        {
            if (foe == null) return false;

            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            bool targetRequiresRanged = flyingTarget && !flyingTargetMeleeReachable;
            bool meleeIsAvailable = meleeWeaponAvailable
                && (!flyingTarget || flyingTargetMeleeReachable);
            bool distancePrefersBow = meleeBodyDistance > meleeSwitchDistance;
            bool desiredBow = rangedEquipmentReady
                && (targetRequiresRanged || !meleeIsAvailable || distancePrefersBow);

            if (!combatStyleInitialized || combatStyleTargetEntityId != foe.EntityId)
            {
                combatStyleTargetEntityId = foe.EntityId;
                combatStyleInitialized = true;
                combatStylePendingSinceMs = 0L;
                combatStylePendingUseBow = false;
                combatStyleUseBow = desiredBow;
                LogCd("combat-style-distance-initial-" + foe.EntityId, 4f,
                    "estilo inicial por distancia: " + (combatStyleUseBow
                        ? (rangedUsesStone ? "lanzamiento de piedra" : "arco") : "melee")
                    + "; separación corporal=" + meleeBodyDistance.ToString("0.0")
                    + "; umbral melee=" + meleeSwitchDistance.ToString("0.0"));
                return combatStyleUseBow;
            }

            // El contacto cercano tiene prioridad inmediata. La red no puede mantener
            // arco ni ordenar que el NPC se aleje cuando el enemigo ya cerró el rango.
            if (!desiredBow)
            {
                bool changed = combatStyleUseBow;
                combatStyleUseBow = false;
                combatStylePendingSinceMs = 0L;
                combatStylePendingUseBow = false;
                if (changed)
                    LogCd("combat-style-distance-melee-" + foe.EntityId, 3f,
                        "cambio a melee por distancia corta contra " + foe.Code
                        + "; separación corporal=" + meleeBodyDistance.ToString("0.0"));
                return false;
            }

            // Recuperar arco después de que el enemigo vuelva a alejarse requiere
            // un margen adicional y 1.2 s estable; nunca provoca movimiento de huida.
            double bowReentryDistance = meleeSwitchDistance + 1.25d;
            bool canReenterBow = rangedEquipmentReady
                && meleeBodyDistance >= bowReentryDistance;
            if (!combatStyleUseBow && !canReenterBow)
            {
                combatStylePendingSinceMs = 0L;
                combatStylePendingUseBow = false;
                return false;
            }

            if (combatStyleUseBow)
            {
                combatStylePendingSinceMs = 0L;
                combatStylePendingUseBow = false;
                return true;
            }

            if (combatStylePendingSinceMs == 0L || !combatStylePendingUseBow)
            {
                combatStylePendingUseBow = true;
                combatStylePendingSinceMs = nowMs > 0L ? nowMs : 1L;
                return false;
            }

            long pendingElapsedMs = nowMs - combatStylePendingSinceMs;
            if (pendingElapsedMs < 1200L) return false;

            combatStyleUseBow = true;
            combatStylePendingSinceMs = 0L;
            combatStylePendingUseBow = false;
            LogCd("combat-style-distance-bow-" + foe.EntityId, 3f,
                "recupero el ataque a distancia porque el objetivo mantiene separación larga; distancia="
                + meleeBodyDistance.ToString("0.0") + "; estabilidad=" + pendingElapsedMs + " ms");
            return true;
        }
    }
}
