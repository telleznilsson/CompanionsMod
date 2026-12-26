using System;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // Margen normal del objetivo ya adquirido. No amplía la detección de objetivos nuevos.
        const double CombatTargetLockGrace = 1.5d;

        /// <summary>
        /// Reintroduce únicamente el objetivo ya adquirido si sigue válido y dentro del
        /// margen normal del perfil; no concede radios especiales por estrategia de combate.
        /// </summary>
        Entity[] IncludeTacticalLockedCombatTarget(Entity[] nearby, Vec3d center,
            float horRange, float vertRange, float maxDistance3D, BlockPos guardCenter,
            double retentionGrace)
        {
            if (retentionGrace <= 0d
                || (!IsGuardWorkProfile() && !IsEscortCombatProfile()) || !fighting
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
    }
}
