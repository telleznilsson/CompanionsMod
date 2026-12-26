using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // El lore conserva su reloj largo. La charla cotidiana, en cambio, sigue el calendario
        // del mundo para garantizar dos oportunidades diarias independientemente del reloj real.
        float companionLoreDialogueTimer;
        float companionDialogueRetryTimer;
        bool companionDialogueInitialized;
        long companionDialogueDay = long.MinValue;
        long companionGoodnightDay = long.MinValue;
        bool companionMorningSpokenToday;
        bool companionEveningSpokenToday;
        bool companionDailyDialogueSpokenToday;
        bool companionMorningGreetingPending;
        readonly Dictionary<string, int> lastCompanionDialogueIndices = new Dictionary<string, int>();
        int lastCompanionLoreIndex = -1;
        float personalMemoryDialogueTimer = -1f;
        double dialogueLearningEventAgeDays;
        double dialogueLearningEventDurationDays;
        int dialogueLearningPendingMemoryCount;
        PendingDialogueLearning pendingDialogueLearning;

        sealed class PendingDialogueLearning
        {
            public float[] Features;
            public string OwnerUid;
            public int OwnerDimension;
            public float ElapsedSeconds;
        }

        /// <summary>
        /// Vida cotidiana del compañero: saludo matutino, comentario de tarde y, cuando
        /// realmente llega a la cama, despedida nocturna. El clima/calendario solo eligen
        /// comentarios verificados en la posición actual; nunca cambian la profesión.
        /// </summary>
        void TickCompanionDialogue(float dt)
        {
            TickPendingDialogueLearning(dt);
            if (!comp.IsHired || string.IsNullOrEmpty(comp.OwnerUid) || sapi == null || sapi.World.Calendar == null) return;

            var calendar = sapi.World.Calendar;
            long today = (long)Math.Floor(calendar.TotalDays);
            if (today != companionDialogueDay)
            {
                companionDialogueDay = today;
                companionMorningSpokenToday = false;
                companionEveningSpokenToday = false;
                companionDailyDialogueSpokenToday = false;
                // La despedida tiene su propio sello diario, pero se conserva al cambiar
                // de día solo para impedir que una llamada duplicada duerma dos veces.
            }

            if (!companionDialogueInitialized)
            {
                companionDialogueInitialized = true;
                companionLoreDialogueTimer = 14400f + (float)rand.NextDouble() * 7200f; // 4-6 horas reales
            }
            if (companionLoreDialogueTimer > 0) companionLoreDialogueTimer -= dt;
            if (personalMemoryDialogueTimer < 0f)
                personalMemoryDialogueTimer = 900f + (float)rand.NextDouble() * 1800f;
            else if (personalMemoryDialogueTimer > 0f)
                personalMemoryDialogueTimer = Math.Max(0f, personalMemoryDialogueTimer - dt);

            float hour = calendar.HourOfDay;
            // Si el acompañante despierta tarde o el dueño no estuvo cerca durante la mañana,
            // no arrastramos un saludo matutino a la tarde.
            if (hour >= 12f && !companionMorningSpokenToday)
            {
                companionMorningGreetingPending = false;
                companionMorningSpokenToday = true;
            }
            if (hour >= 22.5f && !companionEveningSpokenToday)
                companionEveningSpokenToday = true;

            bool urgentMorningGreeting = companionMorningGreetingPending && hour >= 6f && hour < 12f;
            if (companionDialogueRetryTimer > 0 && !urgentMorningGreeting)
            {
                companionDialogueRetryTimer -= dt;
                if (companionDialogueRetryTimer > 0) return;
            }
            else if (urgentMorningGreeting)
            {
                // El saludo al despertar es un evento puntual: no debe quedarse esperando
                // el enfriamiento de una frase nocturna anterior.
                companionDialogueRetryTimer = 0f;
            }

            if (fighting || retreating || fleeing || guardThreatRetreating || sleeping
                || eating || hungerBlocked || healthAwaitingMedicine)
            {
                companionDialogueRetryTimer = 90f + (float)rand.NextDouble() * 120f;
                LogCd("dialogue-paused-state", 600f,
                    "diálogo pospuesto: estoy ocupado con combate, retirada o supervivencia");
                return;
            }

            IServerPlayer owner = sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer;
            if (!IsOwnerCloseForDialogue(owner))
            {
                if (owner?.Entity != null)
                {
                    double distance = owner.Entity.Pos.XYZ.DistanceTo(entity.Pos.XYZ);
                    LogCd("dialogue-owner-distance", 600f,
                        "diálogo pospuesto: el dueño está a " + distance.ToString("0.0")
                        + " bloques; el alcance actual es 24 bloques");
                }
                companionDialogueRetryTimer = 120f + (float)rand.NextDouble() * 180f;
                return;
            }

            // Prioridad 1: saludo al despertar de verdad. Un WakeUp por combate/orden manual
            // no activa esta bandera; solo lo hace el fin natural de la noche.
            if (companionMorningGreetingPending && hour >= 6f && hour < 12f)
            {
                if (TrySendDialogueFromPool(owner, "dialogue-routine-wakeup-", 8, null))
                {
                    companionMorningGreetingPending = false;
                    companionMorningSpokenToday = true;
                    companionDailyDialogueSpokenToday = true;
                    SetDialogueCooldown();
                }
                return;
            }

            // Dos ventanas vinculadas al día del calendario: mañana y tarde. No son
            // temporizadores en tiempo real y funcionan aunque cambie la velocidad del mundo.
            if (!companionMorningSpokenToday && hour >= 6.5f && hour < 12f)
            {
                string key = null;
                object[] args = null;
                bool contextual = rand.Next(100) < 28 && TryChooseContextDialogue(owner, out key, out args);
                bool sent = contextual
                    ? TrySendDialogue(owner, key, args)
                    : TrySendDialogueFromPool(owner, "dialogue-routine-morning-", 10, null);
                if (sent)
                {
                    companionMorningSpokenToday = true;
                    companionDailyDialogueSpokenToday = true;
                    SetDialogueCooldown();
                }
                return;
            }

            if (!companionEveningSpokenToday && hour >= 15.5f && hour < 22.5f)
            {
                string key = null;
                object[] args = null;
                bool contextual = rand.Next(100) < 38 && TryChooseContextDialogue(owner, out key, out args);
                bool sent = contextual
                    ? TrySendDialogue(owner, key, args)
                    : TrySendDialogueFromPool(owner, "dialogue-routine-evening-", 10, null);
                if (sent)
                {
                    companionEveningSpokenToday = true;
                    companionDailyDialogueSpokenToday = true;
                    SetDialogueCooldown();
                }
                return;
            }

            // Recuperación diaria: si pasó la ventana matutina sin que pudiera hablar
            // (por distancia al dueño, combate o actividad prioritaria), no descartar
            // el día entero. En cuanto vuelva a estar cerca y en calma, dice una frase
            // neutral; la ventana de tarde todavía puede producir su comentario propio.
            if (!companionDailyDialogueSpokenToday && hour >= 12f)
            {
                if (TrySendDialogueFromPool(owner, "dialogue-routine-general-", 8, null))
                {
                    companionMorningSpokenToday = true;
                    companionDailyDialogueSpokenToday = true;
                    SetDialogueCooldown();
                    Log("comentario diario enviado al dueño (recuperación): diálogo general");
                }
                return;
            }

            // Los recuerdos personales se mencionan solo después de una espera real
            // desde el acontecimiento y con un enfriamiento largo entre recuerdos.
            // La red elige el episodio; una composición localizada puede expresarlo con
            // variantes, mientras las frases base y el pool de lore permanecen intactos.
            if (personalMemoryDialogueTimer <= 0f)
            {
                if (TrySendPersonalMemoryDialogue(owner))
                {
                    SetDialogueCooldown();
                    personalMemoryDialogueTimer = 21600f + (float)rand.NextDouble() * 14400f;
                    return;
                }
                // No consultar recuerdos ni ejecutar inferencias en cada tick cuando
                // todavía no existe uno elegible o falta una traducción.
                personalMemoryDialogueTimer = 90f + (float)rand.NextDouble() * 90f;
            }

            // El lore queda deliberadamente detrás de los momentos cotidianos y recuerdos.
            if (companionLoreDialogueTimer <= 0)
            {
                if (TrySendDialogueFromPool(owner, "dialogue-lore-", 50, ref lastCompanionLoreIndex))
                {
                    companionLoreDialogueTimer = 21600f + (float)rand.NextDouble() * 14400f; // 6-10 horas reales
                    SetDialogueCooldown();
                }
            }
        }

        float knockoutDialogueCooldown;
        int lastKnockoutDialogueIndex = -1;

        /// <summary>Petición de auxilio mientras el compañero permanece en agonía.</summary>
        public void TickKnockoutDialogue(float dt)
        {
            sapi ??= entity.Api as ICoreServerAPI;
            if (sapi == null || !comp.IsHired || string.IsNullOrEmpty(comp.OwnerUid)) return;
            knockoutDialogueCooldown = Math.Max(0f, knockoutDialogueCooldown - dt);
            if (knockoutDialogueCooldown > 0f) return;

            IServerPlayer owner = sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer;
            if (owner == null) return;

            string[] keys = {
                "dialogue-ko-help-01",
                "dialogue-ko-help-02",
                "dialogue-ko-help-03"
            };
            int index = rand.Next(keys.Length);
            if (keys.Length > 1 && index == lastKnockoutDialogueIndex)
                index = (index + 1 + rand.Next(keys.Length - 1)) % keys.Length;

            if (TrySendDialogue(owner, keys[index], null))
            {
                lastKnockoutDialogueIndex = index;
                knockoutDialogueCooldown = 28f + (float)rand.NextDouble() * 12f;
            }
            else
            {
                // No saturar el log ni repetir cada tick si falta traducción o el dueño no está disponible.
                knockoutDialogueCooldown = 15f;
            }
        }

        void NotifyKnockoutRecovered()
        {
            sapi ??= entity.Api as ICoreServerAPI;
            if (sapi == null || !comp.IsHired || string.IsNullOrEmpty(comp.OwnerUid)) return;
            IServerPlayer owner = sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer;
            if (owner == null) return;
            TrySendDialogue(owner, "dialogue-ko-thanks", null);
            knockoutDialogueCooldown = 0f;
        }

        bool IsOwnerCloseForDialogue(IServerPlayer owner)
        {
            return owner?.Entity != null
                && owner.Entity.Pos.Dimension == entity.Pos.Dimension
                && owner.Entity.Pos.XYZ.DistanceTo(entity.Pos.XYZ) <= 24.0;
        }

        void SetDialogueCooldown()
        {
            companionDialogueRetryTimer = 90f + (float)rand.NextDouble() * 90f;
        }

        bool TrySendDialogueFromPool(IServerPlayer owner, string prefix, int count, ref int previous)
        {
            if (count <= 0) return false;
            int index = ChooseDifferentDialogueIndex(count, ref previous);
            return TrySendDialogue(owner, prefix + (index + 1).ToString("00"), null);
        }

        bool TrySendDialogueFromPool(IServerPlayer owner, string prefix, int count, int? unused)
        {
            int previous = lastCompanionDialogueIndices.TryGetValue(prefix, out int old) ? old : -1;
            bool sent = TrySendDialogueFromPool(owner, prefix, count, ref previous);
            if (sent) lastCompanionDialogueIndices[prefix] = previous;
            return sent;
        }

        bool TrySendDialogue(IServerPlayer owner, string key, object[] args)
        {
            if (owner == null || string.IsNullOrEmpty(key)) return false;
            string line = args == null
                ? Lang.GetL(owner.LanguageCode, "companionsmod:" + key)
                : Lang.GetL(owner.LanguageCode, "companionsmod:" + key, args);
            if (string.IsNullOrWhiteSpace(line) || line == "companionsmod:" + key || line.Contains(key))
            {
                sapi.Logger.Warning("[Companions] falta la traducción de diálogo " + key + "; se omite la frase");
                companionDialogueRetryTimer = 300f;
                return false;
            }

            owner.SendMessage(GlobalConstants.GeneralChatGroup,
                MyName() + ": «" + line + "»", EnumChatType.OthersMessage);
            QueueDialogueLearning(owner, key);
            Log("diálogo enviado al dueño: " + key);
            CompanionSounds.Talk(entity, "Idle");
            return true;
        }

        bool TrySendPersonalMemoryDialogue(IServerPlayer owner)
        {
            if (!TryChoosePersonalMemory(owner, out CompanionPersonalMemoryEntry memory,
                out DecisionLearningAction action, out _, out double ageDays)) return false;

            string basePrefix = null;
            switch (memory.Type)
            {
                case CompanionPersonalMemoryType.KnockoutRecovered:
                    basePrefix = "dialogue-memory-near-death-";
                    break;
                case CompanionPersonalMemoryType.TemporalStormSurvived:
                    basePrefix = "dialogue-memory-temporal-storm-";
                    break;
                case CompanionPersonalMemoryType.CombatAdaptedToMelee:
                case CompanionPersonalMemoryType.WaterEscapeCompleted:
                case CompanionPersonalMemoryType.HarvestCompleted:
                    break;
                default:
                    return false;
            }

            dialogueLearningEventAgeDays = ageDays;
            dialogueLearningEventDurationDays = memory.DurationDays;
            EnsurePersonalMemoriesLoaded();
            dialogueLearningPendingMemoryCount = CountUnmentionedPersonalMemories();

            // Las experiencias nuevas se expresan con el generador. Para los dos
            // recuerdos históricos se alterna entre la composición y sus frases base,
            // que siguen disponibles sin cambios como parte de la identidad del NPC.
            bool useGeneratedPhrase = basePrefix == null || rand.NextDouble() < 0.55d;
            bool sent = useGeneratedPhrase && TrySendGeneratedExperiencePhrase(owner, memory);
            if (!sent && basePrefix != null)
                sent = TrySendDialogueFromPool(owner, basePrefix, 4, null);

            dialogueLearningEventAgeDays = 0d;
            dialogueLearningEventDurationDays = 0d;
            dialogueLearningPendingMemoryCount = 0;
            if (sent)
            {
                MarkPersonalMemoryMentioned(memory);
                Log("comenté un recuerdo personal: " + action.ToString());
            }
            return sent;
        }

        void QueueDialogueLearning(IServerPlayer owner, string key)
        {
            if (owner?.Entity == null || string.IsNullOrEmpty(key) || key.StartsWith("dialogue-ko-", StringComparison.Ordinal))
                return;

            DecisionLearningAction action;
            if (key.StartsWith("dialogue-memory-near-death-", StringComparison.Ordinal))
                action = DecisionLearningAction.DialogueNearDeath;
            else if (key.StartsWith("dialogue-memory-temporal-storm-", StringComparison.Ordinal))
                action = DecisionLearningAction.DialogueTemporalStorm;
            else if (key.StartsWith("dialogue-generated-experience-", StringComparison.Ordinal)
                || key.StartsWith("dialogue-context-", StringComparison.Ordinal))
                action = DecisionLearningAction.DialogueContext;
            else if (key.StartsWith("dialogue-lore-", StringComparison.Ordinal))
                action = DecisionLearningAction.DialogueLore;
            else if (key.StartsWith("dialogue-routine-", StringComparison.Ordinal))
                action = DecisionLearningAction.DialogueDaily;
            else
                return;

            if (pendingDialogueLearning != null)
                pendingDialogueLearning = null; // No convertir un diálogo sin evaluar en un fallo.

            float[] features = BuildDialogueDecisionFeatures(action, owner,
                dialogueLearningEventAgeDays, Math.Max(1, dialogueLearningPendingMemoryCount),
                dialogueLearningEventDurationDays);
            pendingDialogueLearning = new PendingDialogueLearning
            {
                Features = features,
                OwnerUid = owner.PlayerUID,
                OwnerDimension = owner.Entity.Pos.Dimension,
                ElapsedSeconds = 0f
            };
            dialogueLearningEventAgeDays = 0d;
            dialogueLearningEventDurationDays = 0d;
            dialogueLearningPendingMemoryCount = 0;
        }

        void TickPendingDialogueLearning(float dt)
        {
            PendingDialogueLearning pending = pendingDialogueLearning;
            if (pending == null || pending.Features == null) return;
            pending.ElapsedSeconds += Math.Max(0f, dt);
            if (pending.ElapsedSeconds < 25f) return;

            IServerPlayer owner = sapi?.World?.PlayerByUid(pending.OwnerUid) as IServerPlayer;
            if (owner?.Entity == null || owner.Entity.Pos.Dimension != pending.OwnerDimension)
            {
                pendingDialogueLearning = null;
                return;
            }

            // Señal de aprendizaje limitada: si el jugador sigue en el radio habitual
            // después de 25 s, se considera una oportunidad contextual válida. Solo se
            // marca fallo cuando se aleja mucho (40 bloques); no mide si le gustó el texto.
            double distance = owner.Entity.Pos.XYZ.DistanceTo(entity.Pos.XYZ);
            DecisionLearningOutcome outcome;
            if (distance <= 24d && !fighting && !fleeing && !retreating)
                outcome = DecisionLearningOutcome.Success;
            else if (distance >= 40d && pending.ElapsedSeconds >= 45f
                && !fighting && !fleeing && !retreating)
                outcome = DecisionLearningOutcome.DecisionFailure;
            else if (pending.ElapsedSeconds >= 60f)
            {
                pendingDialogueLearning = null;
                return;
            }
            else return;

            GetDecisionLearning()?.RecordOutcome(pending.Features, outcome,
                outcome == DecisionLearningOutcome.DecisionFailure ? 0.25f : 0f);
            pendingDialogueLearning = null;
        }

        bool TryChooseContextDialogue(IServerPlayer owner, out string key, out object[] args)
        {
            key = null;
            args = null;
            var pools = new List<(string Prefix, int Count, int Weight)>();
            float currentTemperature = float.NaN;

            try
            {
                BlockPos pos = entity.Pos.AsBlockPos;
                var calendar = sapi.World.Calendar;
                float hour = calendar.HourOfDay;
                if (hour >= 5.0f && hour < 9.0f) pools.Add(("dialogue-context-dawn-", 6, 2));
                else if (hour >= 9.0f && hour < 15.5f) pools.Add(("dialogue-context-midday-", 6, 2));
                else if (hour >= 15.5f && hour < 19.0f) pools.Add(("dialogue-context-sunset-", 6, 2));
                else if (hour >= 19.0f || hour < 5.0f) pools.Add(("dialogue-context-night-", 6, 2));

                // NowValues entrega el clima de este instante en la posición del compañero.
                ClimateCondition climate = sapi.World.BlockAccessor.GetClimateAt(
                    pos, EnumGetClimateMode.NowValues, calendar.TotalDays);
                if (climate != null)
                {
                    // NowValues ajusta la temperatura actual por estación y ciclo día/noche.
                    // Rainfall, en cambio, es una característica climática de la zona; no
                    // demuestra que esté lloviendo ahora mismo y no debe usarse como tal.
                    currentTemperature = climate.Temperature;

                    if (currentTemperature >= 30f)
                        pools.Add(("dialogue-context-heat-", 5, 3));
                    else if (currentTemperature >= 18f)
                        pools.Add(("dialogue-context-warm-", 4, 2));
                    else if (currentTemperature >= 8f)
                        pools.Add(("dialogue-context-mild-", 4, 2));
                    else if (currentTemperature > 2f)
                        pools.Add(("dialogue-context-chilly-", 4, 2));
                    else
                        pools.Add(("dialogue-context-cold-", 5, 3));

                    // Una lectura exacta de temperatura es deliberadamente poco común.
                    pools.Add(("dialogue-context-temperature-reading-", 3, 1));
                }

                // Detecta precipitación real cercana, no la media climática de lluvia.
                // El mismo radio 12x4 se usa para la consciencia ambiental del jugador.
                int rainDistance = sapi.World.BlockAccessor.GetDistanceToRainFall(pos, 12, 4);
                if (rainDistance < 99)
                {
                    if (!float.IsNaN(currentTemperature) && currentTemperature < 4f)
                        pools.Add(("dialogue-context-snow-", 6, 5));
                    else if (rainDistance == 0)
                        pools.Add(("dialogue-context-rain-heavy-", 6, 5));
                    else if (rainDistance <= 5)
                        pools.Add(("dialogue-context-rain-", 6, 4));
                    else
                        pools.Add(("dialogue-context-rain-light-", 6, 3));
                }
                else
                {
                    pools.Add(("dialogue-context-dry-", 6, 1));
                }

                EnumSeason season = calendar.GetSeason(pos);
                if (season == EnumSeason.Spring) pools.Add(("dialogue-context-spring-", 4, 2));
                else if (season == EnumSeason.Summer) pools.Add(("dialogue-context-summer-", 4, 2));
                else if (season == EnumSeason.Fall)
                {
                    pools.Add(("dialogue-context-autumn-", 4, 2));
                    if (!float.IsNaN(currentTemperature) && currentTemperature <= 8f)
                        pools.Add(("dialogue-context-winter-approach-", 4, 2));
                }
                else if (season == EnumSeason.Winter) pools.Add(("dialogue-context-winter-", 4, 3));

                // Viento: solo se comenta si el vector actual supera un umbral conservador.
                Vec3d wind = sapi.World.BlockAccessor.GetWindSpeedAt(pos);
                if (wind != null && wind.Length() >= 0.5)
                    pools.Add(("dialogue-context-wind-", 4, 2));

                if (hour >= 19f || hour < 5f)
                {
                    if (calendar.MoonPhase == EnumMoonPhase.Full)
                        pools.Add(("dialogue-context-moon-full-", 3, 3));
                    else if (calendar.MoonPhase == EnumMoonPhase.Empty)
                        pools.Add(("dialogue-context-moon-empty-", 3, 2));
                    else if (calendar.MoonPhase == EnumMoonPhase.Grow1
                        || calendar.MoonPhase == EnumMoonPhase.Grow2
                        || calendar.MoonPhase == EnumMoonPhase.Grow3)
                        pools.Add(("dialogue-context-moon-growing-", 3, 2));
                    else if (calendar.MoonPhase == EnumMoonPhase.Shrink1
                        || calendar.MoonPhase == EnumMoonPhase.Shrink2
                        || calendar.MoonPhase == EnumMoonPhase.Shrink3)
                        pools.Add(("dialogue-context-moon-waning-", 3, 2));
                }

                int daysPerMonth = Math.Max(1, calendar.DaysPerMonth);
                int dayOfMonth = (calendar.DayOfYear % daysPerMonth) + 1;
                if (dayOfMonth == 1) pools.Add(("dialogue-context-month-begin-", 3, 2));
                if (dayOfMonth >= daysPerMonth) pools.Add(("dialogue-context-month-end-", 3, 2));
                if (calendar.DayOfYear <= 1) pools.Add(("dialogue-context-year-begin-", 3, 3));
                if (calendar.DayOfYear >= calendar.DaysPerYear - 2) pools.Add(("dialogue-context-year-end-", 3, 3));

                // Fecha exacta muy ocasional: el nombre del mes se pide al propio sistema
                // de idiomas del juego, por lo que también respeta mods de calendario.
                if (rand.Next(5) == 0)
                {
                    pools.Add(("dialogue-context-calendar-date-", 3, 1));
                    // Los argumentos se aplican después de seleccionar la pool.
                }

                // Solo el Guardián que está ejecutando una patrulla activa puede informar
                // que no detecta hostiles alcanzables en su zona inmediata.
                if (comp.Role == CompanionRole.Guardian
                    && comp.GuardianMode == CompanionGuardianMode.Guard
                    && comp.Order == CompanionOrder.Work
                    && coordinatedTaskOwner == AutonomyIntent.GuardPatrol
                    && !fighting && !retreating && !fleeing && !guardThreatRetreating)
                {
                    pools.Add(("dialogue-context-patrol-", 8, 1));
                }
            }
            catch
            {
                // Una lectura climática/calendárica fallida solo omite ese contexto.
            }

            if (pools.Count == 0) return false;
            int totalWeight = 0;
            foreach (var pool in pools) totalWeight += pool.Weight;
            int roll = rand.Next(Math.Max(1, totalWeight));
            var chosen = pools[0];
            foreach (var pool in pools)
            {
                roll -= pool.Weight;
                if (roll < 0) { chosen = pool; break; }
            }

            int previous = lastCompanionDialogueIndices.TryGetValue(chosen.Prefix, out int oldIndex) ? oldIndex : -1;
            int index = ChooseDifferentDialogueIndex(chosen.Count, ref previous);
            lastCompanionDialogueIndices[chosen.Prefix] = previous;
            key = chosen.Prefix + (index + 1).ToString("00");

            if (chosen.Prefix == "dialogue-context-calendar-date-")
            {
                var calendar = sapi.World.Calendar;
                int daysPerMonth = Math.Max(1, calendar.DaysPerMonth);
                int dayOfMonth = (calendar.DayOfYear % daysPerMonth) + 1;
                string monthName = Lang.GetL(owner.LanguageCode, "game:month-" + calendar.MonthName.ToString());
                if (string.IsNullOrWhiteSpace(monthName) || monthName.StartsWith("game:month-"))
                    monthName = calendar.MonthName.ToString();
                args = new object[] { dayOfMonth, monthName, calendar.Year };
            }
            else if (chosen.Prefix == "dialogue-context-temperature-reading-")
            {
                if (float.IsNaN(currentTemperature)) return false;
                args = new object[] { Math.Round(currentTemperature, 0) };
            }
            return true;
        }

        bool TrySpeakGoodnight()
        {
            if (sapi == null || sapi.World.Calendar == null) return false;
            long today = (long)Math.Floor(sapi.World.Calendar.TotalDays);
            if (companionGoodnightDay == today) return false;
            IServerPlayer owner = sapi.World.PlayerByUid(comp.OwnerUid) as IServerPlayer;
            if (!IsOwnerCloseForDialogue(owner)) return false;
            if (!TrySendDialogueFromPool(owner, "dialogue-routine-goodnight-", 8, null)) return false;
            companionGoodnightDay = today;
            companionEveningSpokenToday = true;
            companionDailyDialogueSpokenToday = true;
            SetDialogueCooldown();
            return true;
        }

        int ChooseDifferentDialogueIndex(int count, ref int previous)
        {
            if (count <= 1) { previous = 0; return 0; }
            int selected = rand.Next(count);
            if (selected == previous) selected = (selected + 1 + rand.Next(count - 1)) % count;
            previous = selected;
            return selected;
        }
    }
}
