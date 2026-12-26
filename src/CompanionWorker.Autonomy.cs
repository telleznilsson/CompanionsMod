using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        /// <summary>
        /// Registra la intención que ya obtuvo permiso del coordinador antes de actuar.
        /// Las rutinas heredadas que aún no reclaman antes de ejecutar dejan un diagnóstico
        /// de bypass: el registro nunca debe sustituir la autorización previa.
        /// </summary>
        enum AutonomyIntent : byte
        {
            None,
            NoTaskAI,
            Dead,
            WaterEscape,
            HealthRetreat,
            NavigationRecovery,
            StormSafety,
            MedicalCare,
            Rescue,
            Combat,
            Flee,
            HungerRecovery,
            Eating,
            Sleep,
            GuardReturn,
            ManualPause,
            FollowOwner,
            EscortOwner,
            CorpseSalvage,
            Deposit,
            LumberjackWork,
            HarvesterWork,
            GuardVisit,
            GuardPatrol,
            Greeting,
            UnhiredRoam,
            Idle
        }

        AutonomyIntent autonomyIntentThisTick = AutonomyIntent.None;
        AutonomyIntent autonomyIntentLastTick = AutonomyIntent.None;
        int autonomyIntentPriority = int.MaxValue;
        float autonomyFailurePruneTimer;

        const int CorpseAccessFailureLimit = 3;
        const long CorpseSoftRetryMs = 15000L;
        const long CorpseQuarantineMs = 120000L;
        const long CorpseFailureMemoryMs = 600000L;

        void BeginAutonomyTick()
        {
            autonomyIntentThisTick = AutonomyIntent.None;
            autonomyIntentPriority = int.MaxValue;
            PruneAutonomyFailureLedger();
            TaskCoordinatorBeginTick();
        }

        static int GetAutonomyPriority(AutonomyIntent intent)
        {
            switch (intent)
            {
                case AutonomyIntent.Dead: return 0;
                case AutonomyIntent.WaterEscape: return 4;
                case AutonomyIntent.HealthRetreat: return 10;
                case AutonomyIntent.NavigationRecovery: return 28;
                // La tormenta preempta incluso un combate que estaba lejos del dueño:
                // primero reunirse y después defender desde su burbuja. Combat tiene una
                // excepción explícita para interrumpir StormSafety cuando detecta allí un
                // objetivo alcanzable; Flee/HealthRetreat nunca pueden desplazarla.
                case AutonomyIntent.StormSafety: return 18;
                case AutonomyIntent.MedicalCare: return 25;
                case AutonomyIntent.Rescue: return 26;
                case AutonomyIntent.Combat:
                case AutonomyIntent.Flee: return 20;
                case AutonomyIntent.HungerRecovery: return 30;
                case AutonomyIntent.Eating: return 35;
                case AutonomyIntent.Sleep: return 50;
                case AutonomyIntent.GuardReturn: return 55;
                case AutonomyIntent.ManualPause:
                case AutonomyIntent.FollowOwner:
                case AutonomyIntent.EscortOwner: return 60;
                case AutonomyIntent.CorpseSalvage: return 65;
                case AutonomyIntent.Deposit: return 70;
                case AutonomyIntent.LumberjackWork:
                case AutonomyIntent.HarvesterWork:
                case AutonomyIntent.GuardVisit:
                case AutonomyIntent.GuardPatrol: return 80;
                case AutonomyIntent.Greeting:
                case AutonomyIntent.UnhiredRoam:
                case AutonomyIntent.Idle: return 90;
                case AutonomyIntent.NoTaskAI: return 100;
                default: return int.MaxValue;
            }
        }

        static string AutonomyIntentName(AutonomyIntent intent)
        {
            switch (intent)
            {
                case AutonomyIntent.NoTaskAI: return "sin TaskAI";
                case AutonomyIntent.Dead: return "entidad inactiva";
                case AutonomyIntent.WaterEscape: return "salida del agua";
                case AutonomyIntent.HealthRetreat: return "retirada por salud";
                case AutonomyIntent.NavigationRecovery: return "recuperación de navegación asistida";
                case AutonomyIntent.StormSafety: return "protección ante tormenta temporal";
                case AutonomyIntent.MedicalCare: return "curación puntual";
                case AutonomyIntent.Rescue: return "auxilio a compañero";
                case AutonomyIntent.Combat: return "combate";
                case AutonomyIntent.Flee: return "huida";
                case AutonomyIntent.HungerRecovery: return "emergencia por hambre";
                case AutonomyIntent.Eating: return "comer";
                case AutonomyIntent.Sleep: return "dormir";
                case AutonomyIntent.GuardReturn: return "regresar al territorio";
                case AutonomyIntent.ManualPause: return "orden manual: pausar";
                case AutonomyIntent.FollowOwner: return "orden manual: seguir";
                case AutonomyIntent.EscortOwner: return "proteger al dueño";
                case AutonomyIntent.CorpseSalvage: return "desollar cadáver";
                case AutonomyIntent.Deposit: return "depositar inventario";
                case AutonomyIntent.LumberjackWork: return "trabajo de tala";
                case AutonomyIntent.HarvesterWork: return "corte de hierba";
                case AutonomyIntent.GuardVisit: return "visita del guardia";
                case AutonomyIntent.GuardPatrol: return "patrulla del guardia";
                case AutonomyIntent.Greeting: return "saludo";
                case AutonomyIntent.UnhiredRoam: return "paseo sin contrato";
                case AutonomyIntent.Idle: return "espera";
                default: return "sin intención";
            }
        }

        void RecordAutonomyIntent(AutonomyIntent intent)
        {
            if (intent == AutonomyIntent.None) return;
            int priority = GetAutonomyPriority(intent);
            if (autonomyIntentThisTick != AutonomyIntent.None && priority > autonomyIntentPriority)
            {
                LogCd("autonomy-priority-conflict", 15f,
                    "el orden de Tick intentó registrar una intención de menor prioridad (" + AutonomyIntentName(intent)
                    + ") después de " + AutonomyIntentName(autonomyIntentThisTick));
                return;
            }

            autonomyIntentThisTick = intent;
            autonomyIntentPriority = priority;
            if (autonomyIntentLastTick != intent)
            {
                string previous = autonomyIntentLastTick == AutonomyIntent.None
                    ? "inicio" : AutonomyIntentName(autonomyIntentLastTick);
                Log("autonomía: " + previous + " → " + AutonomyIntentName(intent)
                    + " (prioridad " + priority + "; rol=" + comp.Role + "; orden=" + comp.Order + ")");
                autonomyIntentLastTick = intent;
            }
            TaskCoordinatorObserveIntent(intent);
        }

        bool IsCorpseAccessCoolingDown(long entityId)
        {
            if (!badCorpses.TryGetValue(entityId, out CorpseAccessFailure failure)) return false;
            long now = sapi.World.ElapsedMilliseconds;
            if (now - failure.LastFailureAtMs > CorpseFailureMemoryMs
                || (failure.Attempts >= CorpseAccessFailureLimit && failure.RetryAtMs <= now))
            {
                badCorpses.Remove(entityId);
                return false;
            }
            return failure.RetryAtMs > now;
        }

        void RegisterCorpseAccessFailure(Entity corpse, bool routePrecheck = false)
        {
            if (corpse == null || sapi == null) return;
            long now = sapi.World.ElapsedMilliseconds;
            badCorpses.TryGetValue(corpse.EntityId, out CorpseAccessFailure failure);
            if (now - failure.LastFailureAtMs > CorpseFailureMemoryMs) failure.Attempts = 0;
            failure.Attempts = Math.Min(CorpseAccessFailureLimit, failure.Attempts + 1);
            failure.LastFailureAtMs = now;
            bool quarantined = failure.Attempts >= CorpseAccessFailureLimit;
            failure.RetryAtMs = now + (quarantined ? CorpseQuarantineMs : CorpseSoftRetryMs);
            badCorpses[corpse.EntityId] = failure;
            Log((routePrecheck ? "no pude confirmar una ruta viable hacia el cadáver " : "no pude alcanzar el cadáver ")
                + corpse.Code + "; fallo " + failure.Attempts + "/" + CorpseAccessFailureLimit
                + (quarantined ? "; lo ignoro temporalmente durante 120 s" : "; lo omito 15 s y probaré otro objetivo"));
        }

        void PruneAutonomyFailureLedger()
        {
            autonomyFailurePruneTimer -= dtNow;
            if (autonomyFailurePruneTimer > 0f) return;
            autonomyFailurePruneTimer = 60f;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;

            if (bad.Count > 0)
            {
                var expiredTrees = new List<BlockPos>();
                foreach (var pair in bad)
                    if (pair.Value <= now) expiredTrees.Add(pair.Key);
                foreach (BlockPos pos in expiredTrees) bad.Remove(pos);
            }

            if (badCorpses.Count > 0)
            {
                var expiredCorpses = new List<long>();
                foreach (var pair in badCorpses)
                {
                    CorpseAccessFailure failure = pair.Value;
                    if (now - failure.LastFailureAtMs > CorpseFailureMemoryMs
                        || (failure.Attempts >= CorpseAccessFailureLimit && failure.RetryAtMs <= now))
                        expiredCorpses.Add(pair.Key);
                }
                foreach (long id in expiredCorpses) badCorpses.Remove(id);
            }
        }
    }
}
