using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        const float RescueMedicineSearchRadius = 64f;
        const float RescueMedicineUseDistance = 1.5f;
        const float RescueClearRadius = 14f;
        const float LegacyPoulticeApplicationSeconds = 0.7f;
        const string RescueLogKey = "companion-rescue";
        const string RescueUseAnimationCode = "rescueuse";

        long rescueTargetEntityId;
        Vec3d rescueStand;
        float rescueMedicineCooldown;
        int rescueMedicineSlotIndex = -1;
        string rescueMedicineCode;
        float rescueMedicineUseElapsed;
        float rescueMedicineUseRequired;
        bool rescueMedicineIsLegacy;

        void TickRescueUseAnimation()
        {
            // El gesto de mano se combina con la pose sentada baja ya presente en
            // helper.json para que el auxilio se lea como una acción y no como espera.
            StartAnim("sitflooridle");
            if (oneShotCode == RescueUseAnimationCode && oneShotTimer > 0f) return;
            PlayOnce(RescueUseAnimationCode, 1f);
        }

        void StopRescueUseAnimation()
        {
            StopAnim(RescueUseAnimationCode);
            StopAnim("sitflooridle");
            if (oneShotCode == RescueUseAnimationCode)
            {
                oneShotCode = null;
                oneShotTimer = 0f;
            }
        }

        internal bool IsRescuingTarget(long targetEntityId)
        {
            return targetEntityId > 0 && rescueTargetEntityId == targetEntityId;
        }

        void CancelRescueMedicineUse()
        {
            bool wasUsingMedicine = rescueMedicineSlotIndex >= 0;
            rescueMedicineSlotIndex = -1;
            rescueMedicineCode = null;
            rescueMedicineUseElapsed = 0f;
            rescueMedicineUseRequired = 0f;
            rescueMedicineIsLegacy = false;
            if (wasUsingMedicine)
            {
                StopRescueUseAnimation();
                SetHeld(null);
            }
        }

        void ReleaseRescueClaim()
        {
            CancelRescueMedicineUse();
            if (rescueTargetEntityId != 0L && comp?.IsHired == true)
                sapi?.ModLoader?.GetModSystem<CompanionsModSystem>()?.ReleaseRescueTarget(
                    comp.OwnerUid, rescueTargetEntityId, entity.EntityId);
            rescueTargetEntityId = 0L;
            rescueStand = null;
            rescueMedicineCooldown = 0f;
        }

        bool TickRescueCompanion(float dt)
        {
            rescueMedicineCooldown = Math.Max(0f, rescueMedicineCooldown - dt);
            if (!comp.IsHired || comp.Order == CompanionOrder.Pause)
            {
                if (rescueTargetEntityId != 0L) ReleaseRescueClaim();
                if (coordinatedTaskOwner == AutonomyIntent.Rescue)
                    TaskCoordinatorComplete(AutonomyIntent.Rescue, "el compañero ya no puede prestar auxilio");
                return false;
            }

            CompanionsModSystem system = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
            if (system == null)
            {
                CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalRescue,
                    DecisionLearningOutcome.Interrupted);
                if (rescueTargetEntityId != 0L) ReleaseRescueClaim();
                if (coordinatedTaskOwner == AutonomyIntent.Rescue)
                    TaskCoordinatorComplete(AutonomyIntent.Rescue, "el sistema de rescate no está disponible");
                return false;
            }

            Entity target = rescueTargetEntityId == 0L ? null : sapi.World.GetEntityById(rescueTargetEntityId);
            EntityBehaviorMortallyWoundable woundable = target?.GetBehavior<EntityBehaviorMortallyWoundable>();
            if (target == null || !target.Alive || woundable == null
                || woundable.HealthState != EnumEntityHealthState.MortallyWounded
                || target.Pos.Dimension != entity.Pos.Dimension
                || entity.Pos.XYZ.SquareDistanceTo(target.Pos.XYZ) > RescueMedicineSearchRadius * RescueMedicineSearchRadius)
            {
                if (rescueTargetEntityId != 0L)
                {
                    bool allyRecovered = target != null && target.Alive && woundable != null
                        && woundable.HealthState != EnumEntityHealthState.MortallyWounded;
                    CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalRescue,
                        allyRecovered ? DecisionLearningOutcome.Success : DecisionLearningOutcome.TargetInvalidated);
                    ReleaseRescueClaim();
                    if (coordinatedTaskOwner == AutonomyIntent.Rescue)
                        TaskCoordinatorComplete(AutonomyIntent.Rescue, "el aliado dejó de estar en agonía o ya no es accesible");
                }
                target = FindNearestWoundedAlly(system);
                if (target == null) return false;
                if (!HasUsableRescueMedicine(target)) return false;
                if (!system.TryClaimRescueTarget(comp.OwnerUid, target.EntityId, entity.EntityId)) return false;
                rescueTargetEntityId = target.EntityId;
                rescueStand = null;
                Log("auxilio: asignado como rescatista del compañero " + target.EntityId + " en agonía");
            }

            // La ayuda nunca interrumpe un combate. TryFight/TryFlee ya tuvieron su
            // turno antes de llegar aquí; esta segunda validación también cubre enemigos
            // cercanos que aún no sean objetivos atacables y amenazas que aparezcan durante
            // la aplicación. Si vuelve a haber peligro, se cancela sin consumir medicina.
            if (!IsCombatAndRescueAreaClear(target))
            {
                CancelRescueMedicineUse();
                if (rescueTargetEntityId != 0L)
                {
                    LogCd(RescueLogKey + "-wait-combat", 5f,
                        "pospongo el auxilio: primero terminaré el combate y esperaré a que no queden hostiles cerca");
                    CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalRescue,
                        DecisionLearningOutcome.Interrupted);
                    ReleaseRescueClaim();
                    if (coordinatedTaskOwner == AutonomyIntent.Rescue)
                        TaskCoordinatorComplete(AutonomyIntent.Rescue, "hay enemigos o una retirada activa; el combate tiene prioridad sobre el rescate");
                }
                return false;
            }

            // Renovar el lease solo después de confirmar que el rescatista puede actuar.
            // Un compañero que vuelva a combatir libera la reserva para que otro pueda
            // ayudar si su propia zona sí está despejada.
            if (!system.TryClaimRescueTarget(comp.OwnerUid, target.EntityId, entity.EntityId))
            {
                CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalRescue,
                    DecisionLearningOutcome.Interrupted);
                ReleaseRescueClaim();
                return false;
            }
            if (!TaskCoordinatorTryClaim(AutonomyIntent.Rescue,
                "acompañante " + target.EntityId + " en agonía; acercarme para aplicar cataplasma"))
            {
                CompleteSurvivalLearningObservation(DecisionLearningAction.SurvivalRescue,
                    DecisionLearningOutcome.Interrupted);
                ReleaseRescueClaim();
                return false;
            }
            BeginSurvivalLearningObservation(DecisionLearningAction.SurvivalRescue, target);

            // En el caso de un rescate seguro, despierta y cancela el viaje de cama
            // utilizando el mismo camino de sueño que ya se usa ante combate.
            if (sleeping || bedTrip) CancelSleepForCombat();

            bool closeToWoundedAlly = entity.Pos.XYZ.SquareDistanceTo(target.Pos.XYZ)
                <= RescueMedicineUseDistance * RescueMedicineUseDistance
                && Math.Abs(entity.Pos.Y - target.Pos.Y) <= 2.5;
            if (closeToWoundedAlly)
            {
                StopNav();
                FaceTowards(target.Pos.X, target.Pos.Z);
                if (rescueMedicineCooldown <= 0f) TickRescueMedicineApplication(target, dt);
                else
                {
                    CancelRescueMedicineUse();
                    SetHeld(null); // esperar a que termine el efecto curativo vanilla antes de otra unidad
                }
                return true;
            }

            CancelRescueMedicineUse();
            if (rescueStand == null || rescueStand.DistanceTo(target.Pos.XYZ) > 3.5)
                rescueStand = FindStandNear(target.Pos.AsBlockPos, 4, true) ?? target.Pos.XYZ.Clone();
            GoTo(rescueStand, FightSpeed, 0.4f, 1.0f);
            return true;
        }

        bool IsCombatAndRescueAreaClear(Entity target)
        {
            if (fighting || fleeing || retreating || guardThreatRetreating
                || combatDiagnosticTargetEntityId != 0L
                || combatTargetValidationPending || bowDrawing || stoneCharging
                || coordinatedTaskOwner == AutonomyIntent.Combat
                || coordinatedTaskOwner == AutonomyIntent.Flee)
                return false;

            // La presencia bruta del radar del Guardia puede cubrir todo GuardianRadius
            // (por ejemplo, 40 bloques) e incluir hostiles sin ruta. Para el rescate basta
            // con comprobar el peligro real junto al rescatista y al aliado, además de los
            // estados Combat/Flee activos comprobados arriba.
            if (HasHostilesNearForRescue(entity.Pos.XYZ, entity)) return false;
            if (target != null && HasHostilesNearForRescue(target.Pos.XYZ, target)) return false;
            return true;
        }

        bool HasHostilesNearForRescue(Vec3d center, Entity observer)
        {
            if (center == null || sapi?.World == null) return true;
            EntityBehaviorCompanion observerBehavior = observer?.GetBehavior<EntityBehaviorCompanion>();
            Entity[] nearby = sapi.World.GetEntitiesAround(center, RescueClearRadius, RescueClearRadius,
                candidate => candidate != null && (IsHostile(candidate)
                    || observerBehavior?.IsRetaliatoryHostile(candidate) == true));
            if (nearby == null || nearby.Length == 0) return false;
            double radiusSq = RescueClearRadius * RescueClearRadius;
            foreach (Entity candidate in nearby)
            {
                if (candidate == null || candidate == entity
                    || candidate.Pos.Dimension != entity.Pos.Dimension) continue;
                bool hostileToRescuer = IsHostile(candidate);
                bool hostileToAlly = observerBehavior?.IsRetaliatoryHostile(candidate) == true;
                if (!hostileToRescuer && !hostileToAlly) continue;
                if (center.SquareDistanceTo(candidate.Pos.X, candidate.Pos.Y, candidate.Pos.Z) <= radiusSq)
                    return true;
            }
            return false;
        }

        Entity FindNearestWoundedAlly(CompanionsModSystem system)
        {
            Entity best = null;
            double bestDistance = RescueMedicineSearchRadius * RescueMedicineSearchRadius;
            foreach (long entityId in system.GetHiredCompanionIds(comp.OwnerUid))
            {
                if (entityId == entity.EntityId) continue;
                Entity candidate = sapi.World.GetEntityById(entityId);
                if (candidate == null || !candidate.Alive || candidate.Pos.Dimension != entity.Pos.Dimension) continue;
                EntityBehaviorCompanion behavior = candidate.GetBehavior<EntityBehaviorCompanion>();
                if (behavior == null || !behavior.IsHired || behavior.OwnerUid != comp.OwnerUid) continue;
                EntityBehaviorMortallyWoundable woundable = candidate.GetBehavior<EntityBehaviorMortallyWoundable>();
                if (woundable?.HealthState != EnumEntityHealthState.MortallyWounded) continue;
                double distance = entity.Pos.XYZ.SquareDistanceTo(candidate.Pos.XYZ);
                if (distance >= bestDistance || !HasUsableRescueMedicine(candidate)) continue;
                bestDistance = distance;
                best = candidate;
            }
            return best;
        }

        Entity FindWoundedAllyNeedingRescue()
        {
            if (comp?.IsHired != true || sapi?.ModLoader == null) return null;
            CompanionsModSystem system = sapi.ModLoader.GetModSystem<CompanionsModSystem>();
            return system == null ? null : FindNearestWoundedAlly(system);
        }

        int CountUsableRescueMedicineUnits(Entity target)
        {
            InventoryGeneric inventory = comp?.GearInventory;
            if (inventory == null || target == null) return 0;
            int total = 0;
            for (int i = CompanionGear.HealStart; i < CompanionGear.HealStart + CompanionGear.HealCount; i++)
            {
                ItemSlot slot = inventory[i];
                if (TryGetRescueMedicine(slot, target, out _, out _, out _, out _, out _))
                    total += Math.Max(0, slot.Itemstack?.StackSize ?? 0);
            }
            return total;
        }

        bool HasUsableRescueMedicine(Entity target)
        {
            InventoryGeneric inventory = comp?.GearInventory;
            if (inventory == null || target == null) return false;
            for (int i = CompanionGear.HealStart; i < CompanionGear.HealStart + CompanionGear.HealCount; i++)
            {
                ItemSlot slot = inventory[i];
                if (TryGetRescueMedicine(slot, target, out _, out _, out _, out _, out _)) return true;
            }
            return false;
        }

        bool TryGetRescueMedicine(ItemSlot slot, Entity target,
            out CollectibleBehaviorHealingItem healing,
            out ICanHealCreature healInterface,
            out float applicationSeconds,
            out float healingAmount,
            out bool legacyPoultice)
        {
            healing = null;
            healInterface = null;
            applicationSeconds = 0f;
            healingAmount = 0f;
            legacyPoultice = false;

            CollectibleObject collectible = slot?.Itemstack?.Collectible;
            if (collectible == null || target == null || slot.Itemstack.StackSize <= 0) return false;
            healInterface = collectible.GetCollectibleInterface<ICanHealCreature>();
            if (healInterface == null || !healInterface.CanHeal(target)) return false;

            EntityBehaviorHealth targetHealth = target.GetBehavior<EntityBehaviorHealth>();
            if (targetHealth == null || !targetHealth.IsHealable(entity as EntityAgent, slot)) return false;

            healing = GetRescueHealingBehavior(collectible);
            if (healing != null)
            {
                // CanRevive solo controla la rama de PlayerRevivable vanilla. El aliado
                // sigue vivo y usa MortallyWoundable, por lo que ese flag no debe excluir
                // HealingItem legítimos que aplican Heal a criaturas vivas.
                if (healing.Health <= 0f || healing.Ticks <= 0 || healing.EffectDurationSec <= 0f)
                    return false;
                applicationSeconds = GetVanillaHealingApplicationTime(healing);
                healingAmount = healing.Health;
                return true;
            }

            // En 1.22.7 la cataplasma antigua es ItemPoultice. Solo la aceptamos
            // cuando podemos ejecutar su propio ciclo vanilla; no simulamos el efecto
            // de otros objetos que implementen la interfaz sin conocer su contrato.
            if (collectible is ItemPoultice
                && collectible.Attributes != null && collectible.Attributes["health"].Exists)
            {
                healingAmount = collectible.Attributes["health"].AsFloat(0f);
                if (healingAmount <= 0f) return false;
                applicationSeconds = LegacyPoulticeApplicationSeconds;
                legacyPoultice = true;
                return true;
            }
            return false;
        }

        float GetVanillaHealingApplicationTime(CollectibleBehaviorHealingItem healing)
        {
            float effectiveness = 0f;
            if (healing.AffectedByArmor)
            {
                effectiveness = entity.Stats.GetBlended("healingeffectivness");
                effectiveness = Math.Clamp(effectiveness, 0f, 2f) - 1f;
            }
            if (effectiveness < 0f)
                return Math.Max(0f, healing.ApplicationTimeSec
                    + (healing.ApplicationTimeSec - healing.MaxApplicationTimeSec) * effectiveness);
            if (effectiveness > 0f)
                return Math.Max(0f, healing.ApplicationTimeSec * (1f - effectiveness));
            return Math.Max(0f, healing.ApplicationTimeSec);
        }

        CollectibleBehaviorHealingItem GetRescueHealingBehavior(CollectibleObject collectible)
        {
            if (collectible?.CollectibleBehaviors == null) return null;
            foreach (CollectibleBehavior behavior in collectible.CollectibleBehaviors)
                if (behavior is CollectibleBehaviorHealingItem healing) return healing;
            return null;
        }

        bool StartVanillaRescueMedicineUse(ItemSlot slot, Entity target, bool legacyPoultice)
        {
            if (slot?.Itemstack?.Collectible == null || target == null || entity is not EntityAgent rescuer)
                return false;
            EntitySelection selection = new EntitySelection { Entity = target };
            if (legacyPoultice)
            {
                if (slot.Itemstack.Collectible is not ItemPoultice poultice) return false;
                EnumHandHandling handHandling = EnumHandHandling.PreventDefault;
                poultice.OnHeldInteractStart(slot, rescuer, null, selection, true, ref handHandling);
                return true;
            }

            CollectibleBehaviorHealingItem healing = GetRescueHealingBehavior(slot.Itemstack.Collectible);
            if (healing == null) return false;
            EnumHandHandling modernHandHandling = EnumHandHandling.PreventDefault;
            EnumHandling modernHandling = EnumHandling.PassThrough;
            healing.OnHeldInteractStart(slot, rescuer, null, selection, true,
                ref modernHandHandling, ref modernHandling);
            return true;
        }

        bool InvokeVanillaRescueMedicineStop(ItemSlot slot, Entity target, EntityAgent rescuer,
            EntitySelection selection, float secondsUsed, bool legacyPoultice)
        {
            if (slot?.Itemstack?.Collectible == null || target == null || rescuer == null) return false;
            var controls = rescuer.Controls;
            bool oldCtrl = controls.CtrlKey;
            bool oldForward = controls.Forward;
            bool oldBackward = controls.Backward;
            bool oldLeft = controls.Left;
            bool oldRight = controls.Right;
            try
            {
                controls.CtrlKey = true;
                controls.Forward = false;
                controls.Backward = false;
                controls.Left = false;
                controls.Right = false;

                if (legacyPoultice)
                {
                    if (slot.Itemstack.Collectible is not ItemPoultice poultice) return false;
                    poultice.OnHeldInteractStop(secondsUsed, slot, rescuer, null, selection);
                    return true;
                }

                CollectibleBehaviorHealingItem healing = GetRescueHealingBehavior(slot.Itemstack.Collectible);
                if (healing == null) return false;
                EnumHandling stopHandling = EnumHandling.PassThrough;
                healing.OnHeldInteractStop(secondsUsed, slot, rescuer, null, selection, ref stopHandling);
                return true;
            }
            finally
            {
                controls.CtrlKey = oldCtrl;
                controls.Forward = oldForward;
                controls.Backward = oldBackward;
                controls.Left = oldLeft;
                controls.Right = oldRight;
            }
        }

        void TickRescueMedicineApplication(Entity target, float dt)
        {
            if (target == null) return;
            EntityBehaviorMortallyWoundable woundable = target.GetBehavior<EntityBehaviorMortallyWoundable>();
            if (!target.Alive || woundable?.HealthState != EnumEntityHealthState.MortallyWounded)
            {
                ReleaseRescueClaim();
                TaskCoordinatorComplete(AutonomyIntent.Rescue, "el aliado ya salió de la agonía");
                return;
            }

            InventoryGeneric inventory = comp.GearInventory;
            ItemSlot slot = rescueMedicineSlotIndex >= CompanionGear.HealStart
                && rescueMedicineSlotIndex < CompanionGear.HealStart + CompanionGear.HealCount
                ? inventory[rescueMedicineSlotIndex] : null;
            // Antes de iniciar una interacción, rescueMedicineCode es null y el índice
            // puede no apuntar a ninguna ranura. Comparar null == null daba true y la
            // segunda condición desreferenciaba slot, abortando el rescate cada tick.
            bool hasActiveUse = slot != null && slot.Itemstack != null
                && slot.Itemstack.StackSize > 0
                && !string.IsNullOrEmpty(rescueMedicineCode)
                && slot.Itemstack.Collectible?.Code?.ToString() == rescueMedicineCode;
            bool startedApplicationThisTick = false;

            if (!hasActiveUse)
            {
                CancelRescueMedicineUse();
                for (int i = CompanionGear.HealStart; i < CompanionGear.HealStart + CompanionGear.HealCount; i++)
                {
                    ItemSlot candidateSlot = inventory[i];
                    if (!TryGetRescueMedicine(candidateSlot, target, out CollectibleBehaviorHealingItem healing,
                        out ICanHealCreature _, out float applicationSeconds, out float _, out bool legacyPoultice))
                        continue;

                    rescueMedicineSlotIndex = i;
                    rescueMedicineCode = candidateSlot.Itemstack.Collectible.Code?.ToString();
                    rescueMedicineUseElapsed = 0f;
                    rescueMedicineUseRequired = applicationSeconds;
                    rescueMedicineIsLegacy = legacyPoultice;
                    SetHeld(candidateSlot.Itemstack);
                    if (!StartVanillaRescueMedicineUse(candidateSlot, target, legacyPoultice))
                    {
                        CancelRescueMedicineUse();
                        continue;
                    }
                    Log("auxilio: inicio de interacción vanilla con " + rescueMedicineCode
                        + "; tiempo de aplicación=" + rescueMedicineUseRequired.ToString("0.00") + " s");
                    slot = candidateSlot;
                    startedApplicationThisTick = true;
                    break;
                }
            }

            if (rescueMedicineSlotIndex < 0 || slot?.Itemstack == null)
            {
                LogCd(RescueLogKey + "-no-medicine", 30f,
                    "auxilio cancelado: no llevo una cataplasma compatible en las ranuras médicas");
                ReleaseRescueClaim();
                TaskCoordinatorComplete(AutonomyIntent.Rescue, "no quedan objetos de curación compatibles en las ranuras médicas");
                return;
            }

            // Comprueba la identidad del objeto y el destino en cada tick. Si aparece un
            // enemigo o el objetivo cambia de estado, no se termina la aplicación ni se
            // descuenta la pila. El flujo de curación posterior sí es el DamageType.Heal
            // vanilla (incluido el DoT y su duración configurada).
            if (!IsCombatAndRescueAreaClear(target))
            {
                LogCd(RescueLogKey + "-interrupt-use", 5f,
                    "interrumpo la aplicación de cataplasma: apareció una amenaza; no consumo el objeto");
                CancelRescueMedicineUse();
                ReleaseRescueClaim();
                TaskCoordinatorComplete(AutonomyIntent.Rescue, "el combate reapareció durante la aplicación; se conserva la medicina");
                return;
            }

            SetHeld(slot.Itemstack);
            TickRescueUseAnimation();
            // Avanza la interacción real del objeto vanilla en cada tick. La API usa
            // secondsUsed acumulado, no el delta aislado. El primer tick solo arranca.
            if (!startedApplicationThisTick)
                rescueMedicineUseElapsed += Math.Max(0f, dt);

            EntityAgent rescuer = entity as EntityAgent;
            EntitySelection selection = new EntitySelection { Entity = target };
            bool vanillaStepContinues = true;
            if (rescueMedicineIsLegacy)
            {
                if (slot.Itemstack.Collectible is not ItemPoultice legacyPoultice)
                {
                    CancelRescueMedicineUse();
                    return;
                }
                vanillaStepContinues = legacyPoultice.OnHeldInteractStep(
                    rescueMedicineUseElapsed, slot, rescuer, null, selection);
            }
            else
            {
                CollectibleBehaviorHealingItem healing = GetRescueHealingBehavior(slot.Itemstack.Collectible);
                if (healing == null)
                {
                    CancelRescueMedicineUse();
                    return;
                }
                EnumHandling stepHandling = EnumHandling.PassThrough;
                vanillaStepContinues = healing.OnHeldInteractStep(
                    rescueMedicineUseElapsed, slot, rescuer, null, selection, ref stepHandling);
            }

            if (rescueMedicineIsLegacy)
            {
                // ItemPoultice vanilla devuelve false desde OnHeldInteractStep al
                // alcanzar 0,7 s, pero su OnHeldInteractStop solo aplica el efecto si
                // secondsUsed > 0,7. Si el tick cae exactamente en 0,70, esperamos al
                // siguiente tick en vez de cancelar o completar prematuramente.
                if (rescueMedicineUseElapsed <= LegacyPoulticeApplicationSeconds)
                    return;
            }
            else if (rescueMedicineUseElapsed + 0.0001f < rescueMedicineUseRequired)
            {
                if (!vanillaStepContinues)
                {
                    LogCd(RescueLogKey + "-cancel-use", 5f,
                        "la interacción vanilla canceló la aplicación antes de completarse; conservo la cataplasma");
                    CancelRescueMedicineUse();
                }
                return;
            }

            // La aplicación ya terminó: delegar el efecto, el sonido, la duración DoT
            // y el consumo al OnHeldInteractStop original del juego. Ctrl se activa solo
            // durante esta llamada porque la selección de un tercero en vanilla requiere
            // Ctrl + inmovilidad; restauramos todos los controles inmediatamente después.
            string code = slot.Itemstack.Collectible.Code?.ToString() ?? "desconocida";
            float completedApplicationSeconds = rescueMedicineUseElapsed;
            bool usedLegacyPoultice = rescueMedicineIsLegacy;
            float completedCooldown = usedLegacyPoultice
                ? 0.1f
                : Math.Max(0.5f, (GetRescueHealingBehavior(slot.Itemstack.Collectible)?.EffectDurationSec ?? 0f) + 0.5f);
            bool stopSucceeded = InvokeVanillaRescueMedicineStop(slot, target, rescuer, selection,
                completedApplicationSeconds, usedLegacyPoultice);
            if (!stopSucceeded)
            {
                CancelRescueMedicineUse();
                LogCd(RescueLogKey + "-stop-failed", 10f,
                    "no se pudo completar la interacción vanilla; la medicina no se consume por el mod");
                rescueMedicineCooldown = 1f;
                return;
            }

            // HealingItem y ItemPoultice ya consumieron y marcaron el slot en su propio
            // OnHeldInteractStop. No repetir TakeOut ni aplicar ReceiveDamage manualmente.
            rescueMedicineCooldown = completedCooldown;
            CancelRescueMedicineUse();
            SetHeld(null);
            Log("auxilio: interacción vanilla completada con " + code + " después de "
                + completedApplicationSeconds.ToString("0.00") + " s; efecto y consumo delegados al juego");
        }
    }
}
