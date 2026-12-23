using System;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // Margen exclusivo de retención del objetivo ya adquirido. No amplía la
        // detección de objetivos nuevos; en Guardia respeta el puesto y en Escolta
        // solo prolonga brevemente el foco ya adquirido dentro de sus radios originales.
        const double CombatTargetLockGrace = 1.5d;

        /// <summary>
        /// Reintroduce únicamente el objetivo que ya estaba combatiendo Guardia o Escolta,
        /// si sigue válido y permanece dentro del límite de su perfil. Evita cambiar de foco
        /// por una breve omisión del escaneo durante una maniobra/reubicación.
        /// </summary>
        Entity[] IncludeTacticalLockedCombatTarget(Entity[] nearby, Vec3d center,
            float horRange, float vertRange, float maxDistance3D, BlockPos guardCenter,
            double retentionGrace)
        {
            if (retentionGrace <= 0d || (!IsGuardWorkProfile() && !IsEscortCombatProfile()) || !fighting
                || combatDiagnosticTargetEntityId == 0L || center == null
                || entity == null || entity.World == null || sapi?.World == null)
                return nearby;

            Entity locked = sapi.World.GetEntityById(combatDiagnosticTargetEntityId);
            if (locked == null || !locked.Alive || locked.World != entity.World
                || locked.Pos == null || locked.Pos.Dimension != entity.Pos.Dimension
                || !IsHostile(locked))
                return nearby;

            // La gracia es acotada y simétrica: se aplica solo al EntityId fijado.
            // Ningún enemigo secundario obtiene un radio de detección mayor.
            double allowedHorizontal = Math.Max(0d, horRange) + retentionGrace;
            double allowedVertical = Math.Max(0d, vertRange) + retentionGrace;
            if (Math.Abs(locked.Pos.X - center.X) > allowedHorizontal
                || Math.Abs(locked.Pos.Z - center.Z) > allowedHorizontal
                || Math.Abs(locked.Pos.Y - center.Y) > allowedVertical)
                return nearby;

            double maxDistance = maxDistance3D > 0f ? maxDistance3D + retentionGrace : 0d;
            if (maxDistance > 0d
                && center.SquareDistanceTo(locked.Pos.X, locked.Pos.Y, locked.Pos.Z)
                    > maxDistance * maxDistance)
                return nearby;

            // Guardia conserva la frontera de la patrulla. Escolta no tiene centro fijo:
            // el límite aquí sigue siendo el rango concreto de la búsqueda actual.
            if (guardCenter != null && !InsideGuardRadius(locked.Pos.XYZ, guardCenter))
                return nearby;

            if (nearby != null)
            {
                for (int i = 0; i < nearby.Length; i++)
                    if (nearby[i]?.EntityId == locked.EntityId) return nearby;
            }

            int oldLength = nearby?.Length ?? 0;
            Entity[] expanded = new Entity[oldLength + 1];
            if (oldLength > 0) Array.Copy(nearby, expanded, oldLength);
            expanded[oldLength] = locked;
            LogCd("combat-tactics-target-lock-retained-" + locked.EntityId, 4f,
                "Combat Tactics: conservo el objetivo actual id=" + locked.EntityId
                + " durante una reubicación corta; permanece dentro del radio de retención"
                + " y de la zona de patrulla. Los objetivos secundarios no sustituyen el foco.");
            return expanded;
        }

        // Combat Transition Fix1: ventana breve para enlazar un enemigo con el
        // siguiente sin entregar Combat a la patrulla por un único escaneo vacío.
        // La duración cubre la pausa observada (~2 s), pero termina si no aparece
        // otra amenaza. No cambia adquisición, rango, rutas ni selección de objetivo.
        const long GuardCombatTargetTransitionGraceMs = 2500L;

        bool HoldGuardCombatTargetTransition()
        {
            if (!IsGuardWorkProfile() || !fighting || combatDiagnosticTargetEntityId == 0L)
            {
                ResetGuardCombatNoTargetGrace();
                return false;
            }

            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            bool firstTransitionTick = !guardCombatNoTargetGraceActive;
            if (firstTransitionTick)
            {
                guardCombatNoTargetGraceActive = true;
                guardCombatNoTargetSinceMs = now;
            }

            long elapsed = now - guardCombatNoTargetSinceMs;
            if (elapsed < 0L || elapsed >= GuardCombatTargetTransitionGraceMs)
            {
                ResetGuardCombatNoTargetGrace();
                return false;
            }

            combatSleepHoldTimer = Math.Max(combatSleepHoldTimer, CombatSleepGraceSeconds);
            CancelBowDraw();
            if (firstTransitionTick) StopNav();
            LogCd("combat-target-transition-grace", 1f,
                "mantengo la prioridad de combate durante una breve transición; vuelvo a buscar al siguiente enemigo");
            return true;
        }

        void ResetGuardCombatNoTargetGrace()
        {
            guardCombatNoTargetGraceActive = false;
            guardCombatNoTargetSinceMs = 0L;
        }
    }
}
