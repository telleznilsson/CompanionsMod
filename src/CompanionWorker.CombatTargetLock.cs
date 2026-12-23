using System;
using System.Collections.Generic;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // Si la ruta del objetivo actual falla de verdad, damos una ventana acotada
        // para revalidarla antes de ceder a otro objetivo. El enfriamiento del escaneo
        // A* no consume esta ventana.
        const long CombatTargetPathFailureGraceMs = 6000L;
        const double CombatUrgentAlternativeDistance = 3.5d;
        // Un enemigo que acaba de infligir daño real puede interrumpir un foco lejano
        // hasta 7 bloques 3D; la proximidad sin daño no rompe Target Lock.
        const double CombatRecentAttackerInterruptDistance = 7.0d;
        // Daño confirmado puede interrumpir cualquier trabajo dentro del radio efectivo
        // de combate, incluidos atacantes a distancia. No altera el Target Lock normal.
        const double CombatDamageResponseRadius = 25.0d;

        Entity FindNearestRecentDamageThreatForDefense(double radius = CombatDamageResponseRadius)
        {
            if (comp?.IsHired != true || sapi?.World == null || entity?.Pos == null || radius <= 0d)
                return null;

            Entity[] nearby = sapi.World.GetEntitiesAround(entity.Pos.XYZ, (float)radius,
                (float)radius, candidate => candidate != null && candidate != entity
                    && IsHostile(candidate) && comp.IsRecentCombatAttacker(candidate));
            if (nearby == null || nearby.Length == 0) return null;

            double radiusSq = radius * radius;
            Entity best = null;
            double bestScore = double.MaxValue;
            foreach (Entity candidate in nearby)
            {
                if (candidate == null || !candidate.Alive || candidate.Pos.Dimension != entity.Pos.Dimension
                    || !IsHostile(candidate) || !comp.IsRecentCombatAttacker(candidate)) continue;
                double distanceSq = entity.Pos.XYZ.SquareDistanceTo(candidate.Pos.X, candidate.Pos.Y, candidate.Pos.Z);
                if (distanceSq > radiusSq) continue;
                double distance = Math.Sqrt(distanceSq);
                double damagePriority = Math.Min(1000d, comp.GetRecentCombatAttackerDamage(candidate));
                double score = distance - Math.Min(2.5d, damagePriority * 0.03d);
                if (score >= bestScore) continue;
                bestScore = score;
                best = candidate;
            }
            return best;
        }

        Entity FindNearestHostileForDamageDefense(double radius = CombatDamageResponseRadius)
        {
            if (comp?.IsHired != true || sapi?.World == null || entity?.Pos == null || radius <= 0d)
                return null;

            Entity[] nearby = sapi.World.GetEntitiesAround(entity.Pos.XYZ, (float)radius,
                (float)radius, candidate => candidate != null && candidate != entity && IsHostile(candidate));
            if (nearby == null || nearby.Length == 0) return null;

            double radiusSq = radius * radius;
            Entity best = null;
            double bestDistanceSq = double.MaxValue;
            foreach (Entity candidate in nearby)
            {
                if (candidate == null || !candidate.Alive || candidate.Pos.Dimension != entity.Pos.Dimension
                    || !IsHostile(candidate)) continue;
                double distanceSq = entity.Pos.XYZ.SquareDistanceTo(candidate.Pos.X, candidate.Pos.Y, candidate.Pos.Z);
                if (distanceSq > radiusSq || distanceSq >= bestDistanceSq) continue;
                bestDistanceSq = distanceSq;
                best = candidate;
            }
            return best;
        }

        bool IsRecentCombatAttackerWithinInterruptRange(Entity candidate, Vec3d center,
            BlockPos guardCenter)
        {
            if (candidate == null || center == null || comp?.IsRecentCombatAttacker(candidate) != true
                || !IsHostile(candidate)) return false;
            if (guardCenter != null && !InsideGuardRadius(candidate.Pos.XYZ, guardCenter)) return false;
            double limitSq = CombatRecentAttackerInterruptDistance * CombatRecentAttackerInterruptDistance;
            return center.SquareDistanceTo(candidate.Pos.X, candidate.Pos.Y, candidate.Pos.Z) <= limitSq;
        }

        void DeferCombatTarget(Entity target, long nowMs)
        {
            if (target == null || !target.Alive || !IsHostile(target)) return;
            if (deferredCombatTargetEntityId != 0L && deferredCombatTargetUntilMs > nowMs)
            {
                Entity alreadyDeferred = sapi?.World?.GetEntityById(deferredCombatTargetEntityId);
                if (alreadyDeferred != null && alreadyDeferred.Alive && IsHostile(alreadyDeferred)) return;
            }
            deferredCombatTargetEntityId = target.EntityId;
            deferredCombatTargetUntilMs = nowMs + 45000L;
            Log("combate: conservo temporalmente el foco " + target.EntityId
                + " para revalidarlo después de resolver la amenaza prioritaria o cuando mejore el acceso");
        }

        void ClearDeferredCombatTarget(string reason)
        {
            if (deferredCombatTargetEntityId == 0L) return;
            Log("combate: descarto el foco pospuesto " + deferredCombatTargetEntityId
                + "; motivo=" + (reason ?? "sin motivo"));
            deferredCombatTargetEntityId = 0L;
            deferredCombatTargetUntilMs = 0L;
        }

        Entity TryGetDeferredCombatTarget(Vec3d center, float horRange, float vertRange,
            float maxDistance3D, BlockPos guardCenter, long nowMs)
        {
            if (deferredCombatTargetEntityId == 0L) return null;
            if (deferredCombatTargetUntilMs <= nowMs)
            {
                ClearDeferredCombatTarget("caducó la ventana para retomar el objetivo");
                return null;
            }

            Entity deferred = sapi?.World?.GetEntityById(deferredCombatTargetEntityId);
            if (deferred == null || !deferred.Alive || !IsHostile(deferred)
                || entity?.Pos == null || deferred.Pos.Dimension != entity.Pos.Dimension)
            {
                ClearDeferredCombatTarget("el objetivo murió, desapareció o dejó de ser hostil");
                return null;
            }

            double dx = deferred.Pos.X - center.X;
            double dy = deferred.Pos.Y - center.Y;
            double dz = deferred.Pos.Z - center.Z;
            if (Math.Abs(dx) > horRange || Math.Abs(dy) > vertRange || Math.Abs(dz) > horRange) return null;
            if (maxDistance3D > 0f && dx * dx + dy * dy + dz * dz > maxDistance3D * maxDistance3D)
                return null;
            if (guardCenter != null && !InsideGuardRadius(deferred.Pos.XYZ, guardCenter)) return null;
            return deferred;
        }

        Entity FindNearestRecentCombatAttacker(Entity[] nearby, Vec3d center, BlockPos guardCenter,
            long excludedEntityId = 0L, Entity deferredFocus = null)
        {
            if (nearby == null || center == null) return null;
            var attackers = new List<(Entity target, double distance, double baseScore)>();
            Entity lockedFocus = excludedEntityId != 0L
                ? sapi?.World?.GetEntityById(excludedEntityId) : null;
            Entity baselineBest = null;
            Entity baselineSecond = null;
            double baselineScore = double.MaxValue;
            double secondBaselineScore = double.MaxValue;

            foreach (Entity candidate in nearby)
            {
                if (candidate?.EntityId == excludedEntityId
                    || !IsRecentCombatAttackerWithinInterruptRange(candidate, center, guardCenter)) continue;
                double distance = Math.Sqrt(center.SquareDistanceTo(
                    candidate.Pos.X, candidate.Pos.Y, candidate.Pos.Z));
                double damagePriority = Math.Min(1000d,
                    comp?.GetRecentCombatAttackerDamage(candidate) ?? 0f);
                double baseScore = distance - Math.Min(2.5d, damagePriority * 0.03d);
                attackers.Add((candidate, distance, baseScore));
                if (baseScore < baselineScore)
                {
                    secondBaselineScore = baselineScore;
                    baselineSecond = baselineBest;
                    baselineScore = baseScore;
                    baselineBest = candidate;
                }
                else if (baseScore < secondBaselineScore)
                {
                    secondBaselineScore = baseScore;
                    baselineSecond = candidate;
                }
            }
            if (attackers.Count == 0) return null;

            Entity best = null;
            double bestScore = double.MaxValue;
            foreach (var item in attackers)
            {
                Entity competitor = lockedFocus != null && lockedFocus.EntityId != item.target.EntityId
                    ? lockedFocus
                    : (deferredFocus != null && deferredFocus.EntityId != item.target.EntityId
                        ? deferredFocus
                        : (baselineBest?.EntityId != item.target.EntityId ? baselineBest : baselineSecond));
                // La red solo ordena enemigos que ya han causado daño real y están dentro
                // del radio defensivo; nunca inventa hostilidad ni amplía el alcance.
                double score = item.baseScore
                    + GetCombatTargetPriorityPenalty(item.target, competitor) * 1.25d;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = item.target;
                }
            }

            if (best != null && baselineBest != null && best.EntityId != baselineBest.EntityId
                && HasDecisionLearningExperience(DecisionLearningDomain.Combat,
                    DecisionLearningAction.CombatTargetPriority))
            {
                long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
                bool sameDecision = lastCombatNeuralAttackerSelectedId == best.EntityId
                    && lastCombatNeuralAttackerBaselineId == baselineBest.EntityId;
                if (!sameDecision || now - lastCombatNeuralAttackerChangeMs >= 10000L)
                {
                    lastCombatNeuralAttackerSelectedId = best.EntityId;
                    lastCombatNeuralAttackerBaselineId = baselineBest.EntityId;
                    lastCombatNeuralAttackerChangeMs = now;
                    GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Combat);
                    LogCd("combat-neural-attacker-choice", 15f,
                        "la red neuronal cambió la prioridad entre atacantes que ya me habían dañado; elegido="
                        + best.EntityId + "; criterio distancia/daño habría elegido=" + baselineBest.EntityId);
                }
            }
            return best;
        }

        void NoteNeuralCombatTargetSelection(Entity selected, long nearestTargetId,
            long neuralPreferredTargetId)
        {
            if (selected == null || neuralPreferredTargetId == 0L
                || selected.EntityId != neuralPreferredTargetId
                || nearestTargetId == 0L || nearestTargetId == selected.EntityId) return;

            GetDecisionLearning()?.NoteDecisionChanged(DecisionLearningDomain.Combat);
            LogCd("combat-neural-target-choice", 20f,
                "la prioridad neuronal cambió la selección de objetivo; elegido=" + selected.EntityId
                + "; más cercano=" + nearestTargetId
                + "; motivo=menor riesgo aprendido entre objetivos accesibles");
        }

        bool IsCurrentCombatTarget(Entity candidate)
        {
            return fighting && candidate != null
                && combatDiagnosticTargetEntityId == candidate.EntityId;
        }

        bool HoldCurrentCombatTargetAfterPathFailure(Entity candidate, long nowMs)
        {
            if (!IsCurrentCombatTarget(candidate)) return false;
            if (combatTargetPathFailureEntityId != candidate.EntityId)
            {
                combatTargetPathFailureEntityId = candidate.EntityId;
                combatTargetPathFailureSinceMs = nowMs;
            }
            long elapsed = nowMs - combatTargetPathFailureSinceMs;
            return elapsed >= 0L && elapsed < CombatTargetPathFailureGraceMs;
        }

        void ClearCombatTargetPathFailure(Entity candidate = null)
        {
            if (candidate != null && combatTargetPathFailureEntityId != candidate.EntityId) return;
            combatTargetPathFailureEntityId = 0L;
            combatTargetPathFailureSinceMs = 0L;
        }

        bool HasUrgentCombatAlternative(Entity[] nearby, Vec3d center, long lockedTargetId,
            float maxDistance3D, BlockPos guardCenter)
        {
            if (nearby == null || center == null || lockedTargetId == 0L) return false;
            Entity locked = sapi?.World?.GetEntityById(lockedTargetId);
            if (locked == null || !locked.Alive || !IsHostile(locked)) return true;

            double lockedDistanceSq = center.SquareDistanceTo(locked.Pos.X, locked.Pos.Y, locked.Pos.Z);
            if (maxDistance3D > 0f && lockedDistanceSq > maxDistance3D * maxDistance3D) return true;
            if (guardCenter != null && !InsideGuardRadius(locked.Pos.XYZ, guardCenter)) return true;

            // La cercanía por sí sola no rompe el bloqueo: cruzarse con un mob no basta.
            // Sí puede interrumpirlo cualquier hostil que haya infligido daño real reciente,
            // aunque ya pertenezca a una facción hostil normal y no a la lista retaliatoria.
            double recentAttackerDistanceSq = CombatRecentAttackerInterruptDistance
                * CombatRecentAttackerInterruptDistance;
            double retaliatoryDistanceSq = CombatUrgentAlternativeDistance
                * CombatUrgentAlternativeDistance;
            foreach (Entity candidate in nearby)
            {
                if (candidate == null || candidate.EntityId == lockedTargetId || !IsHostile(candidate)) continue;
                if (guardCenter != null && !InsideGuardRadius(candidate.Pos.XYZ, guardCenter)) continue;
                double distanceSq = center.SquareDistanceTo(candidate.Pos.X, candidate.Pos.Y, candidate.Pos.Z);
                if (comp?.IsRecentCombatAttacker(candidate) == true
                    && distanceSq <= recentAttackerDistanceSq) return true;
                if (comp?.IsRetaliatoryHostile(candidate) == true
                    && distanceSq <= retaliatoryDistanceSq) return true;
            }
            return false;
        }
    }
}
