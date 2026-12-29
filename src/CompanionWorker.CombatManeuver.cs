using Vintagestory.API.Common.Entities;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        void EnsureCombatSessionStarted(bool closeDefense, bool stormDefense)
        {
            if (fighting) return;

            // Una nueva sesión de combate, incluso contra el mismo EntityId,
            // debe elegir su estilo sin heredar la táctica de la sesión anterior.
            // El ancla defensiva del Recolector se captura antes de llegar aquí;
            // conservarla evita recentrar el perímetro en cada primer tick de combate.
            Vintagestory.API.MathTools.Vec3d defenseAnchor = combatSessionDefenseAnchor;
            ResetCombatStyleCommitment();
            combatSessionDefenseAnchor = defenseAnchor;
            if (!closeDefense && !guardExploreActive)
            {
                CompleteGuardInterest(false);
                guardWaypoint = null;
            }
            fighting = true;
            if (job == Job.Skin && skinTarget != null)
            {
                // El combate preempta CorpseSalvage en el coordinador. Marcar también
                // la autorización de reanudación conserva el cadáver y su progreso.
                if (!SuspendSkinForPriorityInterruption("combate"))
                    ResetJob();
            }
            else if (stormDefense || damageResponseCombatActive)
            {
                // Tormenta y respuesta a daño suspenden el movimiento, no el trabajo.
                if (stormDefense && depPhase != DepPhase.Approach) AbortDeposit();
                SetHeld(null);
                StopNav();
                if (damageResponseCombatActive)
                    Log("suspendo temporalmente el módulo de trabajo por daño hostil; conservaré su objetivo y progreso");
            }
            else
            {
                ResetJob();
            }
            if (sleeping && temporalStormSafetyActive) WakeUp();
            MaintainOffhandItem();
            Log("hostil detectado; combato");
        }
    }
}
