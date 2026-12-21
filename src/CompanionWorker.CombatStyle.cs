using Vintagestory.API.Common.Entities;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // Compromiso táctico temporal del objetivo actual. No es memoria neuronal
        // ni se persiste en disco: evita cambiar arco/melee cada actualización.
        long combatStyleTargetEntityId;
        long combatStylePendingSinceMs;
        bool combatStyleInitialized;
        bool combatStyleUseBow;
        bool combatStylePendingUseBow;

        void ResetCombatStyleCommitment()
        {
            combatStyleTargetEntityId = 0L;
            combatStylePendingSinceMs = 0L;
            combatStyleInitialized = false;
            combatStyleUseBow = false;
            combatStylePendingUseBow = false;
        }

        bool ResolveCombatStyleCommitment(Entity foe, bool bowIsPhysicallyPreferred,
            bool rangedEquipmentReady, bool forceMeleeForTarget, bool stormDefense,
            bool flyingTarget, bool flyingTargetMeleeReachable, double bowShotDistance,
            float preferredBowStandOff, bool neuralDecisionAvailable,
            bool neuralPrefersBow, float neuralConfidence, float neuralRiskAdvantage)
        {
            if (foe == null) return false;

            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
            bool hardMelee = stormDefense || !rangedEquipmentReady || forceMeleeForTarget
                || !bowIsPhysicallyPreferred;
            bool strongNeuralSignal = neuralDecisionAvailable
                && neuralConfidence >= 0.30f && neuralRiskAdvantage >= 0.16f;

            if (!combatStyleInitialized || combatStyleTargetEntityId != foe.EntityId)
            {
                combatStyleTargetEntityId = foe.EntityId;
                combatStyleInitialized = true;
                combatStylePendingSinceMs = 0L;
                combatStylePendingUseBow = false;
                combatStyleUseBow = !hardMelee && bowIsPhysicallyPreferred;

                // La red puede inclinar la decisión dentro del margen de contacto,
                // pero no debe convertir en melee una situación donde ya existe distancia
                // táctica suficiente para usar un arco equipado. El aprendizaje de BowAim
                // sigue decidiendo la precisión; esta regla evita que el riesgo histórico
                // de rutas de tiro desplace sistemáticamente el estilo físico correcto.
                bool rangedStandOffEstablished = bowIsPhysicallyPreferred
                    && (flyingTarget && !flyingTargetMeleeReachable
                        || bowShotDistance >= preferredBowStandOff);
                if (!hardMelee && strongNeuralSignal)
                {
                    if (neuralPrefersBow || !rangedStandOffEstablished)
                    {
                        combatStyleUseBow = neuralPrefersBow;
                    }
                    else
                    {
                        combatStyleUseBow = true;
                        LogCd("combat-style-ranged-priority-" + foe.EntityId, 8f,
                            "mantengo arco contra " + foe.Code + "; la red sugirió melee, pero el objetivo conserva distancia de tiro "
                            + bowShotDistance.ToString("0.0") + " (preferida "
                            + preferredBowStandOff.ToString("0.0") + ")");
                    }
                }

                if (!hardMelee && strongNeuralSignal
                    && combatStyleUseBow != bowIsPhysicallyPreferred)
                {
                    GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Combat);
                    LogCd("combat-style-initial-neural-" + foe.EntityId, 4f,
                        "la red eligió inicialmente " + (combatStyleUseBow ? "arco" : "melee")
                        + " contra " + foe.Code + " (confianza "
                        + neuralConfidence.ToString("0.00") + ", ventaja "
                        + neuralRiskAdvantage.ToString("0.00") + ")");
                }
                return combatStyleUseBow;
            }

            // Un contacto real, la pérdida del equipo o el fallback validado tienen
            // prioridad inmediata sobre cualquier preferencia aprendida.
            if (hardMelee)
            {
                if (combatStyleUseBow)
                {
                    combatStyleUseBow = false;
                    LogCd("combat-style-hard-melee-" + foe.EntityId, 3f,
                        "cambio a melee contra " + foe.Code
                        + " por distancia/equipo/fallback; distancia de arco="
                        + bowShotDistance.ToString("0.0"));
                }
                combatStylePendingSinceMs = 0L;
                combatStylePendingUseBow = false;
                return false;
            }

            bool neuralOpposesCurrent = strongNeuralSignal
                && neuralPrefersBow != combatStyleUseBow;
            bool canReenterBowByDistance = !combatStyleUseBow
                && bowIsPhysicallyPreferred
                && (flyingTarget && !flyingTargetMeleeReachable
                    || bowShotDistance >= preferredBowStandOff + 1.25f);

            bool hasSwitchCandidate = false;
            bool candidateUseBow = combatStyleUseBow;
            long requiredHoldMs = 0L;
            if (neuralOpposesCurrent)
            {
                // El arco solo se abandona por aprendizaje cuando el objetivo ya entró
                // por debajo de la separación táctica preferida. La predicción de riesgo
                // a larga distancia no puede ordenar una persecución melee evitable.
                bool neuralBowIsUsable = !neuralPrefersBow
                    || (bowIsPhysicallyPreferred
                        && (flyingTarget && !flyingTargetMeleeReachable
                            || bowShotDistance >= preferredBowStandOff + 0.75f));
                bool neuralMeleeIsUsable = neuralPrefersBow
                    || ((!flyingTarget || flyingTargetMeleeReachable)
                        && bowShotDistance < preferredBowStandOff);
                if (neuralBowIsUsable && neuralMeleeIsUsable)
                {
                    hasSwitchCandidate = true;
                    candidateUseBow = neuralPrefersBow;
                    requiredHoldMs = 1800L;
                }
            }
            else if (canReenterBowByDistance)
            {
                // Si el enemigo se separa de nuevo, se permite recuperar el arco,
                // pero con un umbral superior al de salida para crear histéresis.
                hasSwitchCandidate = true;
                candidateUseBow = true;
                requiredHoldMs = 1200L;
            }

            if (!hasSwitchCandidate)
            {
                combatStylePendingSinceMs = 0L;
                combatStylePendingUseBow = false;
                return combatStyleUseBow;
            }

            if (combatStylePendingSinceMs == 0L
                || combatStylePendingUseBow != candidateUseBow)
            {
                combatStylePendingUseBow = candidateUseBow;
                combatStylePendingSinceMs = nowMs > 0L ? nowMs : 1L;
                return combatStyleUseBow;
            }

            long pendingElapsedMs = nowMs - combatStylePendingSinceMs;
            if (pendingElapsedMs < requiredHoldMs) return combatStyleUseBow;

            combatStyleUseBow = candidateUseBow;
            combatStylePendingSinceMs = 0L;
            combatStylePendingUseBow = false;
            if (neuralOpposesCurrent)
                GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Combat);
            LogCd("combat-style-committed-" + foe.EntityId, 3f,
                "mantengo el cambio confirmado a " + (combatStyleUseBow ? "arco" : "melee")
                + " contra " + foe.Code + "; preferencia sostenida "
                + pendingElapsedMs.ToString() + " ms"
                + (neuralOpposesCurrent ? ", evidencia neural" : ", separación táctica"));
            return combatStyleUseBow;
        }
    }
}
