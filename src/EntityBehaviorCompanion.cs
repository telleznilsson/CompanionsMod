using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Contratación, rol, inventario, cofre/cama asignados, expiración del contrato
    /// (6 meses de juego) y desaparición si nadie lo contrata en 1 hora real.
    /// </summary>
    public class EntityBehaviorCompanion : EntityBehavior
    {
        public const string BehaviorCode = "companion";

        public const int HireCostGears = 30;
        public const int HireMonths = 6;
        public const float MaxSaturation = 1500f;
        public const double UnhiredLifetimeSeconds = 3600; // 1 hora real (con el mundo cargado)
        const string GearCode = "game:gear-rusty";

        const string KeyOwner = "companion:owner";
        const string KeyUntil = "companion:hiredUntil";
        const string KeyRole = "companion:role";
        const string KeyIdle = "companion:unhiredSeconds";
        const string KeyOrder = "companion:order";
        const string KeySat = "companion:sat";
        const string KeyWorkRevision = "companion:workRevision";
        const string KeyLumberjackRadius = "companion:lumberjackRadius";
        const string KeyHarvesterRadius = "companion:harvesterRadius";
        const string KeyGuardianRadius = "companion:guardianRadius";
        const string KeyGuardianMode = "companion:guardianMode";
        const string KeyRecollectionCloseDefense = "companion:recollectionCloseDefense";
        // Se reutilizan las claves persistentes del antiguo RecollectionAnchor para
        // no duplicar coordenadas ni perder compatibilidad con los guardados existentes.
        const string KeyWorkAnchorX = "companion:recollectionAnchorX";
        const string KeyWorkAnchorY = "companion:recollectionAnchorY";
        const string KeyWorkAnchorZ = "companion:recollectionAnchorZ";
        const string KeyWorkAnchorDim = "companion:recollectionAnchorDim";
        const string KeyWorkAnchorVersion = "companion:workAnchorVersion";
        const string KeyGuardianOrderBeforeEscort = "companion:guardianOrderBeforeEscort";
        const string KeySleepPersisted = "companion:sleepPersisted";
        const string KeySleepReturnX = "companion:sleepReturnX";
        const string KeySleepReturnY = "companion:sleepReturnY";
        const string KeySleepReturnZ = "companion:sleepReturnZ";
        const string KeySleepReturnYaw = "companion:sleepReturnYaw";
        // Identifica cualquier montura de entidad a la que el compañero subió automáticamente
        // con el propietario. La clave anterior de barco se migra para conservar guardados.
        const string KeyAutoBoardedMountEntityId = "companionsmod:autoBoardedMountEntityId";
        const string LegacyKeyAutoBoardedBoatEntityId = "companionsmod:autoBoardedBoatEntityId";
        const long MountAutoBoardRetryMs = 1000L;
        const long MountOwnerLeaveGraceMs = 2500L;
        const double MountOwnerSafeDisembarkDistance = 10.5d;
        const long MountOrderDiagnosticRepeatMs = 5000L;
        const long EmergencyDismountRetryMs = 1000L;
        const long EmergencyDismountBoardCooldownMs = 10000L;

        float checkTimer;
        readonly Random rand = new Random();
        CompanionWorker worker;
        InventoryGeneric gearInv;
        // Memoria de neutrales/retaliatorios: conserva la clasificación original por NPC.
        readonly Dictionary<long, long> retaliatoryHostileUntilMs = new Dictionary<long, long>();
        const long RetaliatoryHostileMemoryMs = 45000L;
        // Mantener la asistencia dentro del máximo de persecución A* existente (28 bloques),
        // reservando margen para la separación entre dueño y agresor.
        internal const float OwnerDefenseAssistRadius = 26f;
        long ownerDefenseThreatEntityId;
        long ownerDefenseThreatUntilMs;

        // Memoria táctica separada: cualquier entidad que realmente cause daño físico o
        // de proyectil a este companion es un atacante reciente, aunque ya sea hostil por
        // naturaleza. No cambia la facción/hostilidad; solo permite priorizar defensa.
        readonly Dictionary<long, long> recentCombatAttackerUntilMs = new Dictionary<long, long>();
        readonly Dictionary<long, float> recentCombatAttackerDamage = new Dictionary<long, float>();
        // Un impacto real puede solicitar una sola revalidación A* inmediata. Después
        // vuelve a respetarse el backoff negativo hasta el reintento normal.
        readonly HashSet<long> recentCombatAttackerPathProbePending = new HashSet<long>();
        const long RecentCombatAttackerMemoryMs = 20000L;
        const int RecentCombatAttackerCapacity = 32;
        bool relocating;
        bool workerPausedForKnockout;
        bool workerPausedForMount;
        bool boatPassengerAnimationActive;
        bool boatPassengerAnimationStarted;
        bool boatPassengerAnimationFailureLogged;
        long nextMountAutoBoardAttemptMs;
        long nextMountOrderDiagnosticMs;
        long mountOwnerLeftSinceMs;
        long nextEmergencyDismountAttemptMs;
        long emergencyDismountBoardCooldownUntilMs;
        long passengerWaterHealthSampleAtMs;
        float passengerWaterHealthSample = -1f;
        long nextGearConditionNoticeCheckMs;
        bool wasGalloping;
        float gallopDialogueTimer;
        bool wasBoatRiding;
        float boatRideDialogueTimer;
        int lastBoatRidePhraseIndex = -1;
        long boatRideMountEntityId;
        bool wasDragonRiding;
        float dragonRideDialogueTimer;
        int lastDragonRidePhraseIndex = -1;
        long dragonRideMountEntityId;
        EntityTalkUtil clientTalkUtil;
        ICoreClientAPI capiForTalk;

        public EntityBehaviorCompanion(Entity entity) : base(entity) { }

        public override void OnEntityLoaded()
        {
            base.OnEntityLoaded();
            CompanionAppearance.PrepareEntity(entity);
            EnsureCompanionMaxHealth();
        }

        public override void OnEntitySpawn()
        {
            base.OnEntitySpawn();
            CompanionAppearance.PrepareEntity(entity);
            EnsureCompanionMaxHealth();
        }

        void EnsureCompanionMaxHealth()
        {
            if (entity?.Api?.Side != EnumAppSide.Server || entity.Attributes == null) return;
            const string migrationKey = "companionsmod:health18-migrated";
            if (entity.Attributes.GetBool(migrationKey, false)) return;

            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            if (health == null) return;

            // En entidades antiguas el JSON nuevo puede haber establecido ya MaxHealth=18
            // antes de ejecutar esta migración, aunque el valor de Health guardado siga
            // expresado sobre el máximo histórico de 15. Por eso el marcador persistente,
            // y no solo MaxHealth, decide si la conversión ya se realizó.
            float oldMaximum = health.MaxHealth > 0f && health.MaxHealth < 18f
                ? health.MaxHealth : 15f;

            // No reducir entidades que ya superen 18 por efectos externos/modificaciones.
            if (health.MaxHealth > 18f)
            {
                entity.Attributes.SetBool(migrationKey, true);
                return;
            }

            float currentFraction = Math.Max(0f, Math.Min(1f, health.Health / Math.Max(0.01f, oldMaximum)));
            health.MaxHealth = 18f;
            health.Health = Math.Max(0f, Math.Min(18f, currentFraction * 18f));
            entity.Attributes.SetBool(migrationKey, true);
            entity.WatchedAttributes.MarkAllDirty();
        }

        public override void Initialize(EntityProperties properties, JsonObject attributes)
        {
            base.Initialize(properties, attributes);
            capiForTalk = entity.Api as ICoreClientAPI;

            // Retirada definitiva del módulo de cosecha de cultivos. Limpiar los
            // antiguos selectores y datos persistidos del cuidador agrícola para que
            // ninguna entidad conserve una asignación o memoria de parcelas obsoleta.
            if (entity.Api?.Side == EnumAppSide.Server)
            {
                string[] legacyWatchedKeys = {
                    "companion:farmX", "companion:farmY", "companion:farmZ",
                    "companion:farmSet", "companion:lumberjackMode",
                    "companion:harvesterMode", "companion:recollectionMode"
                };
                foreach (string key in legacyWatchedKeys)
                {
                    if (!entity.WatchedAttributes.HasAttribute(key)) continue;
                    entity.WatchedAttributes.RemoveAttribute(key);
                    entity.WatchedAttributes.MarkPathDirty(key);
                }

                ITreeAttribute saved = entity.Attributes;
                if (saved != null)
                {
                    const string manifestKey = "companionsmod:farmMemory:manifest";
                    const string partPrefix = "companionsmod:farmMemory:part:";
                    string manifest = saved.GetString(manifestKey, "");
                    string[] fields = manifest.Split('|');
                    if (fields.Length == 3 && fields[1].Length > 0 && fields[1].Length <= 40
                        && int.TryParse(fields[2], out int segmentCount)
                        && segmentCount >= 0 && segmentCount <= 128)
                    {
                        bool safeGeneration = true;
                        foreach (char c in fields[1])
                            if (!char.IsLetterOrDigit(c) && c != '-' && c != '_') { safeGeneration = false; break; }
                        if (safeGeneration)
                        {
                            for (int i = 0; i < segmentCount; i++)
                            {
                                string partKey = partPrefix + fields[1] + ":" + i;
                                // entity.Attributes no expone MarkPathDirty; los cambios
                                // de atributos persistentes se guardan con la entidad.
                                saved.RemoveAttribute(partKey);
                            }
                        }
                    }
                    string[] legacyFarmDataKeys = {
                        manifestKey,
                        "companionsmod:farmMemory:history",
                        "companionsmod:farm:workAnchor"
                    };
                    foreach (string key in legacyFarmDataKeys)
                    {
                        if (!saved.HasAttribute(key)) continue;
                        // Attributes es persistencia local de la entidad, no watched data.
                        saved.RemoveAttribute(key);
                    }
                }
            }
        }

        public override string PropertyName() => BehaviorCode;

        public string OwnerUid => entity.WatchedAttributes.GetString(KeyOwner, "");
        public bool IsHired => OwnerUid != "";

        internal void RegisterRangedProjectileImpact(Entity projectileEntity, Entity hitTarget)
        {
            if (!IsHired || projectileEntity == null || hitTarget == null
                || projectileEntity is not IProjectile projectile
                || !ReferenceEquals(projectile.FiredBy, entity)) return;
            worker?.RegisterRangedProjectileImpact(projectileEntity, hitTarget);
        }

        internal void RegisterRetaliatoryHostile(Entity attacker)
        {
            if (entity?.World == null || entity.World.Side != EnumAppSide.Server || !IsHired
                || attacker == null || !attacker.Alive) return;
            bool configuredRetaliator = CompanionHostiles.IsRetaliatoryCode(attacker.Code);
            bool neutralRetaliator = CompanionHostiles.CanRetaliateAsNeutral(attacker);
            if (!configuredRetaliator && !neutralRetaliator) return;
            if (attacker.Pos.Dimension != entity.Pos.Dimension) return;

            RememberRetaliatoryHostile(attacker, neutralRetaliator,
                "infligio dano al acompanante");
        }

        /// <summary>
        /// Un mob o jugador que daña al dueño pasa a ser hostil para los acompañantes
        /// contratados que están dentro de su radio de asistencia. Esta vía es separada
        /// de RetaliatoryWhenAttacked: no altera las reglas globales del mob ni afecta
        /// a otros jugadores/compañeros que no compartan este OwnerUid.
        /// </summary>
        internal void RegisterOwnerAttacker(Entity attacker)
        {
            if (entity?.World == null || entity.World.Side != EnumAppSide.Server || !IsHired
                || attacker == null || !attacker.Alive || attacker == entity
                || attacker.World != entity.World || attacker.Pos.Dimension != entity.Pos.Dimension
                || attacker is IProjectile || attacker is EntityPlayerBot
                || attacker.GetBehavior<EntityBehaviorCompanion>() != null) return;

            if (attacker is EntityPlayer player && player.PlayerUID == OwnerUid) return;

            RememberRetaliatoryHostile(attacker, !(attacker is EntityPlayer), "ataco al propietario");
            ownerDefenseThreatEntityId = attacker.EntityId;
            ownerDefenseThreatUntilMs = entity.World.ElapsedMilliseconds + RetaliatoryHostileMemoryMs;
            worker?.RegisterOwnerDefenseThreatPending(attacker);
        }

        void RememberRetaliatoryHostile(Entity attacker, bool shareWithHostileTargeting, string reason)
        {
            long nowMs = entity.World.ElapsedMilliseconds;
            if (retaliatoryHostileUntilMs.Count > 0)
            {
                List<long> expired = null;
                foreach (KeyValuePair<long, long> entry in retaliatoryHostileUntilMs)
                {
                    if (entry.Value > nowMs) continue;
                    if (expired == null) expired = new List<long>();
                    expired.Add(entry.Key);
                }
                if (expired != null)
                    foreach (long id in expired) retaliatoryHostileUntilMs.Remove(id);
            }

            bool firstProvocation = !retaliatoryHostileUntilMs.TryGetValue(attacker.EntityId, out long previousUntil)
                || previousUntil <= nowMs;
            retaliatoryHostileUntilMs[attacker.EntityId] = nowMs + RetaliatoryHostileMemoryMs;
            if (shareWithHostileTargeting)
                CompanionHostiles.FlagRetaliator(attacker.EntityId,
                    nowMs + RetaliatoryHostileMemoryMs, nowMs);

            if (firstProvocation && entity.Api is ICoreServerAPI serverApi)
            {
                serverApi.Logger.Notification("[Companions #" + entity.EntityId + "] entidad retaliatoria "
                    + attacker.Code + " (id=" + attacker.EntityId + ") " + reason
                    + "; sera hostil para este NPC durante 45 s desde el ultimo ataque");
            }
        }

        internal Entity GetOwnerDefenseThreat()
        {
            if (!IsHired || entity?.World == null || ownerDefenseThreatEntityId == 0L) return null;
            long nowMs = entity.World.ElapsedMilliseconds;
            if (ownerDefenseThreatUntilMs <= nowMs)
            {
                ownerDefenseThreatEntityId = 0L;
                ownerDefenseThreatUntilMs = 0L;
                return null;
            }

            Entity attacker = entity.World.GetEntityById(ownerDefenseThreatEntityId);
            if (attacker == null || !attacker.Alive || attacker.World != entity.World
                || attacker.Pos.Dimension != entity.Pos.Dimension
                || entity.Pos.XYZ.DistanceTo(attacker.Pos.XYZ) > 28d
                || !IsRetaliatoryHostile(attacker))
            {
                ownerDefenseThreatEntityId = 0L;
                ownerDefenseThreatUntilMs = 0L;
                return null;
            }
            return attacker;
        }

        /// <summary>
        /// En Follow, la defensa del propietario queda limitada a su entorno inmediato.
        /// Si el agresor se aleja, se descarta el foco de asistencia en vez de perseguirlo
        /// como lo haría Guardian/Escort. Los demás perfiles conservan GetOwnerDefenseThreat().
        /// </summary>
        internal Entity GetOwnerDefenseThreat(Entity ownerEntity, double maxDistanceFromOwner)
        {
            Entity attacker = GetOwnerDefenseThreat();
            if (attacker == null) return null;
            if (ownerEntity != null && ownerEntity.Pos != null
                && ownerEntity.Pos.Dimension == attacker.Pos.Dimension
                && ownerEntity.Pos.XYZ.DistanceTo(attacker.Pos.XYZ) <= Math.Max(0d, maxDistanceFromOwner))
                return attacker;

            // No destruir la memoria compartida aquí: Follow deja de perseguir al
            // agresor fuera del radio, pero un cambio posterior a Guardian/Escort puede
            // volver a usar el tiempo de memoria restante. Si vuelve a acercarse, Follow
            // también podrá responder mientras la amenaza siga vigente.
            return null;
        }

        internal bool IsRetaliatoryHostile(Entity candidate)
        {
            if (!IsHired || entity?.World == null || candidate == null || !candidate.Alive
                || candidate.World != entity.World || candidate.Pos.Dimension != entity.Pos.Dimension) return false;
            // La memoria puede originarse al dañar al propio compañero (con las reglas
            // retaliatorias existentes) o al atacar al dueño. En ambos casos la clasificación
            // solo pertenece a este NPC; nunca se vuelve hostil a todos los companions.

            if (!retaliatoryHostileUntilMs.TryGetValue(candidate.EntityId, out long untilMs)) return false;
            if (untilMs > entity.World.ElapsedMilliseconds) return true;
            retaliatoryHostileUntilMs.Remove(candidate.EntityId);
            return false;
        }

        internal void RegisterRecentCombatAttacker(Entity attacker, float damage)
        {
            if (entity?.World == null || entity.World.Side != EnumAppSide.Server || !IsHired
                || attacker == null || !attacker.Alive || attacker == entity
                || attacker.World != entity.World || attacker.Pos.Dimension != entity.Pos.Dimension
                || damage <= 0f) return;

            long now = entity.World.ElapsedMilliseconds;
            if (recentCombatAttackerUntilMs.Count > 0)
            {
                List<long> expired = null;
                foreach (KeyValuePair<long, long> entry in recentCombatAttackerUntilMs)
                {
                    if (entry.Value > now) continue;
                    if (expired == null) expired = new List<long>();
                    expired.Add(entry.Key);
                }
                if (expired != null)
                {
                    foreach (long id in expired)
                    {
                        recentCombatAttackerUntilMs.Remove(id);
                        recentCombatAttackerDamage.Remove(id);
                        recentCombatAttackerPathProbePending.Remove(id);
                    }
                }
            }

            bool firstRecentHit = !recentCombatAttackerUntilMs.TryGetValue(attacker.EntityId, out long oldUntil)
                || oldUntil <= now;
            recentCombatAttackerUntilMs[attacker.EntityId] = now + RecentCombatAttackerMemoryMs;
            float previous = recentCombatAttackerDamage.TryGetValue(attacker.EntityId, out float stored)
                ? stored : 0f;
            recentCombatAttackerDamage[attacker.EntityId] = Math.Min(1000f, previous + damage);
            // Cada impacto nuevo habilita como máximo una revalidación inmediata de una
            // ruta negativa. La memoria defensiva de 20 s permanece independiente.
            recentCombatAttackerPathProbePending.Add(attacker.EntityId);
            if (firstRecentHit)
            {
                (entity.Api as ICoreServerAPI)?.Logger.Notification(
                    "[Companions #" + entity.EntityId + "] memoria táctica: atacante reciente por daño recibido id="
                    + attacker.EntityId + "; tipo=" + (attacker.Code?.ToString() ?? "desconocido")
                    + "; daño entrante antes de mitigación=" + damage.ToString("0.00")
                    + "; prioridad defensiva durante 20 s");
            }

            while (recentCombatAttackerUntilMs.Count > RecentCombatAttackerCapacity)
            {
                long oldestId = 0L;
                long oldestUntil = long.MaxValue;
                foreach (KeyValuePair<long, long> entry in recentCombatAttackerUntilMs)
                {
                    if (entry.Value >= oldestUntil) continue;
                    oldestUntil = entry.Value;
                    oldestId = entry.Key;
                }
                if (oldestId == 0L) break;
                recentCombatAttackerUntilMs.Remove(oldestId);
                recentCombatAttackerDamage.Remove(oldestId);
                recentCombatAttackerPathProbePending.Remove(oldestId);
            }
        }

        internal bool IsRecentCombatAttacker(Entity candidate)
        {
            if (!IsHired || entity?.World == null || candidate == null || !candidate.Alive
                || candidate.World != entity.World || candidate.Pos.Dimension != entity.Pos.Dimension)
                return false;
            if (!recentCombatAttackerUntilMs.TryGetValue(candidate.EntityId, out long untilMs)) return false;
            if (untilMs > entity.World.ElapsedMilliseconds) return true;
            recentCombatAttackerUntilMs.Remove(candidate.EntityId);
            recentCombatAttackerDamage.Remove(candidate.EntityId);
            recentCombatAttackerPathProbePending.Remove(candidate.EntityId);
            return false;
        }

        internal bool HasPendingRecentCombatAttackerPathProbe(Entity candidate)
        {
            return IsRecentCombatAttacker(candidate) && candidate != null
                && recentCombatAttackerPathProbePending.Contains(candidate.EntityId);
        }

        internal bool ConsumeRecentCombatAttackerPathProbe(Entity candidate)
        {
            return HasPendingRecentCombatAttackerPathProbe(candidate)
                && recentCombatAttackerPathProbePending.Remove(candidate.EntityId);
        }

        internal float GetRecentCombatAttackerDamage(Entity candidate)
        {
            if (!IsRecentCombatAttacker(candidate)) return 0f;
            return recentCombatAttackerDamage.TryGetValue(candidate.EntityId, out float damage)
                ? damage : 0f;
        }

        // True solo si ese objetivo sigue siendo su combate o amenaza inmediata.
        internal bool IsCombatTarget(Entity target) => worker?.IsCombatTarget(target) == true;
        internal long CompanionEntityId => entity.EntityId;
        internal long ActiveCombatTargetEntityId => worker?.ActiveCombatTargetEntityId ?? 0L;
        internal bool CanProvideCombatSupport => worker?.CanProvideCombatSupport == true;
        internal bool NeedsSupportAgainst(Entity target) => worker?.NeedsSupportAgainst(target) == true;
        internal bool IsRescuingTarget(long targetEntityId) => worker?.IsRescuingTarget(targetEntityId) == true;
        public double HiredUntilDays => entity.WatchedAttributes.GetDouble(KeyUntil, 0);
        public float Saturation => entity.WatchedAttributes.GetFloat(KeySat, MaxSaturation * 0.8f);

        public void SetSaturation(float v)
        {
            entity.WatchedAttributes.SetFloat(KeySat, Math.Max(0f, Math.Min(MaxSaturation, v)));
            entity.WatchedAttributes.MarkPathDirty(KeySat);
        }

        public CompanionRole Role => (CompanionRole)entity.WatchedAttributes.GetInt(KeyRole, 0);
        public CompanionOrder Order => (CompanionOrder)entity.WatchedAttributes.GetInt(KeyOrder, (int)CompanionOrder.Pause);
        public int WorkRevision => entity.WatchedAttributes.GetInt(KeyWorkRevision, 0);
        // Leñador y Corte de hierba usan el mismo conjunto de radios válidos: 10, 15 y 25 bloques.
        // El radio solo limita la búsqueda de objetivos de trabajo, no los viajes al cofre asignado.
        public int LumberjackRadius => ValidLumberjackRadius(entity.WatchedAttributes.GetInt(KeyLumberjackRadius, 15));
        public int HarvesterRadius => ValidGrassHarvesterRadius(
            entity.WatchedAttributes.GetInt(KeyHarvesterRadius, 15));
        public int GuardianRadius => ValidWorkRadius(entity.WatchedAttributes.GetInt(KeyGuardianRadius, 25), 25);
        public bool RecollectionCloseDefense =>
            entity.WatchedAttributes.GetBool(KeyRecollectionCloseDefense, false);
        /// <summary>Centro persistente de la zona de trabajo, independiente del hogar.</summary>
        public BlockPos WorkAnchor
        {
            get
            {
                var watched = entity.WatchedAttributes;
                if (!watched.HasAttribute(KeyWorkAnchorX)
                    || !watched.HasAttribute(KeyWorkAnchorY)
                    || !watched.HasAttribute(KeyWorkAnchorZ)) return null;
                int dimension = watched.GetInt(KeyWorkAnchorDim, entity.Pos.Dimension);
                return new BlockPos(watched.GetInt(KeyWorkAnchorX), watched.GetInt(KeyWorkAnchorY),
                    watched.GetInt(KeyWorkAnchorZ), dimension);
            }
        }

        internal void SetWorkAnchor(BlockPos anchor)
        {
            if (anchor == null) return;
            var watched = entity.WatchedAttributes;
            watched.SetInt(KeyWorkAnchorX, anchor.X);
            watched.SetInt(KeyWorkAnchorY, anchor.Y);
            watched.SetInt(KeyWorkAnchorZ, anchor.Z);
            watched.SetInt(KeyWorkAnchorDim, anchor.dimension);
            watched.MarkPathDirty(KeyWorkAnchorX);
            watched.MarkPathDirty(KeyWorkAnchorY);
            watched.MarkPathDirty(KeyWorkAnchorZ);
            watched.MarkPathDirty(KeyWorkAnchorDim);
        }

        internal BlockPos EnsureWorkAnchor(BlockPos currentPosition)
        {
            if (currentPosition == null) return WorkAnchor;
            var watched = entity.WatchedAttributes;
            BlockPos anchor = WorkAnchor;
            // Los guardados anteriores usaban este mismo campo como ancla de Corte de hierba,
            // tomada desde el jugador. Una sola migración lo redefine desde el NPC.
            if (watched.GetInt(KeyWorkAnchorVersion, 0) != 1
                || anchor == null || anchor.dimension != currentPosition.dimension)
            {
                SetWorkAnchor(currentPosition);
                watched.SetInt(KeyWorkAnchorVersion, 1);
                watched.MarkPathDirty(KeyWorkAnchorVersion);
                return currentPosition.Copy();
            }
            return anchor;
        }
        public CompanionGuardianMode GuardianMode =>
            entity.WatchedAttributes.GetInt(KeyGuardianMode, (int)CompanionGuardianMode.Guard) == (int)CompanionGuardianMode.Escort
                ? CompanionGuardianMode.Escort : CompanionGuardianMode.Guard;

        internal bool ShouldAnimalFleeFromCompanion()
        {
            // Las criaturas que ya huyen de jugadores deben reconocer como amenaza
            // a cualquier compañero contratado, sin depender de su rol u orden.
            return entity?.World != null && entity.Alive
                && IsHired && !string.IsNullOrEmpty(OwnerUid);
        }


        // Guardia usa un radio tridimensional (esfera), independiente de los radios
        // de búsqueda de Leñador y Cosechador.
        static int ValidWorkRadius(int radius, int fallback)
        {
            return radius == 25 || radius == 40 || radius == 60 ? radius : fallback;
        }

        // Corte de hierba valida y migra radios anteriores al conjunto 10/15/25.
        static int ValidGrassHarvesterRadius(int radius)
        {
            if (radius == 10 || radius == 15 || radius == 25) return radius;
            if (radius == 20 || radius == 23) return 15; // radio intermedio anterior
            if (radius == 30 || radius == 32) return 25; // radio amplio anterior
            if (radius == 50) return 15; // radio fijo del antiguo modo agrícola retirado
            return 15;
        }

        static int ValidLumberjackRadius(int radius)
        {
            if (radius == 10 || radius == 15 || radius == 25) return radius;
            // Migración conservadora de radios guardados por las versiones anteriores.
            if (radius == 20 || radius == 23 || radius == 40) return 15;
            if (radius == 32 || radius == 50) return 25;
            if (radius == 30) return 10; // opción histórica estrecha de DEV15
            return 15;
        }

        void BumpWorkRevision()
        {
            var watched = entity.WatchedAttributes;
            watched.SetInt(KeyWorkRevision, watched.GetInt(KeyWorkRevision, 0) + 1);
            watched.MarkPathDirty(KeyWorkRevision);
        }

        // ---------- Posiciones guardadas (casa, cofre, cama) ----------
        public BlockPos HomePos => GetPos("home");
        public BlockPos StoragePos => GetPos("storage");
        public BlockPos BedPos => GetPos("bed");

        public void SetHome(BlockPos p) => SetPos("home", p);
        public void SetStorage(BlockPos p) => SetPos("storage", p);
        public void SetBed(BlockPos p) => SetPos("bed", p);
        public void ClearHome() { entity.WatchedAttributes.SetBool("companion:homeSet", false); entity.WatchedAttributes.MarkPathDirty("companion:homeSet"); }
        public void ClearBed()
        {
            entity.WatchedAttributes.SetBool("companion:bedSet", false);
            entity.WatchedAttributes.MarkPathDirty("companion:bedSet");
            ClearPersistedSleepState();
            if (IsHired && entity.Api?.Side == EnumAppSide.Server)
                entity.Api.ModLoader.GetModSystem<CompanionsModSystem>()?.ClearBedReservation(OwnerUid, entity.EntityId);
        }
        public void ClearStorage() { entity.WatchedAttributes.SetBool("companion:storageSet", false); entity.WatchedAttributes.MarkPathDirty("companion:storageSet"); }

        /// <summary>
        /// Persiste el descanso real junto con la posición previa a acostarse. El estado
        /// runtime del trabajador no sobrevive a un cierre del servidor, pero Attributes
        /// sí forma parte de los datos serializados de la entidad.
        /// </summary>
        public void PersistSleepState(Vec3d returnPosition, float returnYaw)
        {
            if (returnPosition == null) return;
            ITreeAttribute saved = entity.Attributes;
            saved.SetDouble(KeySleepReturnX, returnPosition.X);
            saved.SetDouble(KeySleepReturnY, returnPosition.Y);
            saved.SetDouble(KeySleepReturnZ, returnPosition.Z);
            saved.SetFloat(KeySleepReturnYaw, returnYaw);
            saved.SetBool(KeySleepPersisted, true);
        }

        public bool TryGetPersistedSleepState(out Vec3d returnPosition, out float returnYaw)
        {
            ITreeAttribute saved = entity.Attributes;
            returnPosition = null;
            returnYaw = 0f;
            if (saved == null || !saved.GetBool(KeySleepPersisted, false)
                || !saved.HasAttribute(KeySleepReturnX)
                || !saved.HasAttribute(KeySleepReturnY)
                || !saved.HasAttribute(KeySleepReturnZ)
                || !saved.HasAttribute(KeySleepReturnYaw)) return false;

            returnPosition = new Vec3d(
                saved.GetDouble(KeySleepReturnX),
                saved.GetDouble(KeySleepReturnY),
                saved.GetDouble(KeySleepReturnZ));
            returnYaw = saved.GetFloat(KeySleepReturnYaw);
            return true;
        }

        public void ClearPersistedSleepState()
        {
            ITreeAttribute saved = entity.Attributes;
            if (saved == null) return;
            saved.SetBool(KeySleepPersisted, false);
            saved.RemoveAttribute(KeySleepReturnX);
            saved.RemoveAttribute(KeySleepReturnY);
            saved.RemoveAttribute(KeySleepReturnZ);
            saved.RemoveAttribute(KeySleepReturnYaw);
        }

        void SetPos(string name, BlockPos p)
        {
            string k = "companion:" + name;
            var w = entity.WatchedAttributes;
            w.SetInt(k + "X", p.X); w.SetInt(k + "Y", p.Y); w.SetInt(k + "Z", p.Z);
            w.SetInt(k + "Dim", p.dimension);
            w.SetBool(k + "Set", true);
            w.MarkPathDirty(k + "X"); w.MarkPathDirty(k + "Y"); w.MarkPathDirty(k + "Z");
            w.MarkPathDirty(k + "Dim"); w.MarkPathDirty(k + "Set");
        }

        BlockPos GetPos(string name)
        {
            string k = "companion:" + name;
            var w = entity.WatchedAttributes;
            if (!w.GetBool(k + "Set", false)) return null;
            // Legacy positions did not store dimension; migrate once to the entity's
            // current dimension. New assignments persist the exact dimension.
            int dimension;
            if (w.HasAttribute(k + "Dim")) dimension = w.GetInt(k + "Dim", entity.Pos.Dimension);
            else
            {
                dimension = entity.Pos.Dimension;
                w.SetInt(k + "Dim", dimension);
                w.MarkPathDirty(k + "Dim");
            }
            return new BlockPos(w.GetInt(k + "X"), w.GetInt(k + "Y"), w.GetInt(k + "Z"), dimension);
        }

        // ---------- Inventario (servidor) ----------
        public InventoryGeneric GearInventory
        {
            get
            {
                if (gearInv == null)
                {
                    InventoryGeneric fresh = CompanionGear.Create(entity.World.Api, entity.EntityId);
                    ITreeAttribute saved = entity.Attributes.GetTreeAttribute("gearInv");
                    int version = entity.Attributes.GetInt("gearInvVersion", 0);

                    if (saved != null)
                    {
                        if (version == CompanionGear.GearVersion)
                        {
                            fresh.FromTreeAttributes(saved);
                            fresh.ResolveBlocksOrItems();
                            if (fresh.Count != CompanionGear.SlotCount) fresh = CompanionGear.Create(entity.World.Api, entity.EntityId);
                        }
                        else MigrateOldInventory(fresh, saved);
                    }

                    gearInv = fresh;
                    gearInv.SlotModified += (slotId) => SaveGear();
                    // Persistir de inmediato la nueva disposición de ranuras; de lo contrario,
                    // una recarga antes de mover un objeto podría dejar la versión y los datos desincronizados.
                    SaveGear();
                }
                return gearInv;
            }
        }

        /// <summary>
        /// Migra inventarios antiguos al diseño v7: cinco ranuras de herramientas/armas,
        /// tres ranuras de armadura a continuación y +1 en todas las ranuras posteriores.
        /// v6 tenía 158 ranuras; las antiguas v1-v5 conservan sus rutas de conversión históricas.
        /// </summary>
        void MigrateOldInventory(InventoryGeneric target, ITreeAttribute saved)
        {
            int q = saved.GetInt("qslots", 0);
            if (q <= 0) return;

            var old = new InventoryGeneric(q, "oldcompaniongear", entity.EntityId.ToString(), entity.World.Api);
            old.FromTreeAttributes(saved);
            old.ResolveBlocksOrItems();

            for (int i = 0; i < q; i++)
            {
                ItemStack st = old[i].Itemstack;
                if (st == null) continue;

                int to;
                if (q == target.Count)
                {
                    // Recuperación defensiva: los datos ya tienen el tamaño v7.
                    to = i;
                }
                else
                {
                    int v6Slot;
                    if (q == 158 || q == 62)
                    {
                        // v6 (158) y v5 (62): disposición original compartida; v7
                        // inserta la nueva herramienta en el índice 4 y desplaza lo demás.
                        v6Slot = i;
                    }
                    else if (q == 56)
                    {
                        // v4 -> v6: 0-17 conservan índice y las 38 ranuras de
                        // almacenamiento se desplazan seis posiciones.
                        v6Slot = i < 18 ? i : i + 6;
                    }
                    else
                    {
                        int v3Slot;
                        if (q == 35) v3Slot = i;                         // v3
                        else if (q == 33) v3Slot = i < 2 ? i : i + 2;   // v2 -> v3
                        else if (q == 18)                               // v1 -> v3
                        {
                            if (i < 2) v3Slot = i;
                            else if (i == 2) v3Slot = 12;                // medicina
                            else if (i <= 5) v3Slot = 4 + (i - 3);       // armadura
                            else v3Slot = 15 + (i - 6);                  // almacenamiento antiguo
                        }
                        else continue;

                        // v3 -> v6: 0-6 iguales, 7 era la única mochila y
                        // las ranuras desde 8 se desplazaban +3.
                        v6Slot = v3Slot == 7 ? 7 : v3Slot >= 8 ? v3Slot + 3 : v3Slot;
                    }

                    // v6 -> v7: conservar 0-3; desplazar armadura, mochila,
                    // consumibles, arco/flechas, mano secundaria y almacenamiento +1.
                    to = v6Slot < 4 ? v6Slot : v6Slot + 1;
                }

                if (to >= 0 && to < target.Count && target[to].Itemstack == null)
                    target[to].Itemstack = st;
                else
                    entity.World.SpawnItemEntity(st, entity.Pos.XYZ);
            }
        }

        /// <summary>Si se quita la mochila extra, lo que había en sus ranuras pasa a la mochila base o cae al suelo.</summary>
        void RelocateExtras()
        {
            InventoryGeneric inv = gearInv;
            int cap = CompanionGear.StorageCapacity(inv);
            for (int i = cap; i < CompanionGear.StorageCount; i++)
            {
                ItemSlot from = inv[CompanionGear.StorageStart + i];
                if (from.Itemstack == null) continue;

                ItemStack st = from.Itemstack;
                from.Itemstack = null;
                from.MarkDirty();

                for (int j = 0; j < cap && st.StackSize > 0; j++)
                {
                    ItemSlot to = inv[CompanionGear.StorageStart + j];
                    if (to.Itemstack == null) { to.Itemstack = st.Clone(); st.StackSize = 0; to.MarkDirty(); }
                    else if (to.Itemstack.Equals(entity.World, st, GlobalConstants.IgnoredStackAttributes))
                    {
                        int n = Math.Min(st.StackSize, to.Itemstack.Collectible.MaxStackSize - to.Itemstack.StackSize);
                        if (n <= 0) continue;
                        to.Itemstack.StackSize += n; st.StackSize -= n; to.MarkDirty();
                    }
                }
                if (st.StackSize > 0) entity.World.SpawnItemEntity(st, entity.Pos.XYZ);
            }
        }

        void SaveGear()
        {
            if (!relocating)
            {
                relocating = true;
                try { RelocateExtras(); } finally { relocating = false; }
            }
            var t = new TreeAttribute();
            GearInventory.ToTreeAttributes(t);
            entity.Attributes["gearInv"] = t;
            entity.Attributes.SetInt("gearInvVersion", CompanionGear.GearVersion);
            SyncArmorVisuals();
        }

        /// <summary>Copia las armaduras al inventario de vestimenta del modelo para que se vean puestas.</summary>
        void SyncArmorVisuals()
        {
            InventoryBase dress = entity.GetBehavior<EntityBehaviorContainer>()?.Inventory;
            if (dress == null || gearInv == null) return;

            // limpiar siempre los 3 huecos de armadura (funciona también tras recargar el mundo)
            EnumCharacterDressType[] armorTypes =
                { EnumCharacterDressType.ArmorHead, EnumCharacterDressType.ArmorBody, EnumCharacterDressType.ArmorLegs };
            foreach (EnumCharacterDressType t in armorTypes)
            {
                int idx = (int)t;
                if (idx < dress.Count && dress[idx].Itemstack != null)
                {
                    dress[idx].Itemstack = null;
                    dress[idx].MarkDirty();
                }
            }

            for (int i = CompanionGear.Armor1; i <= CompanionGear.Armor3; i++)
            {
                ItemStack st = gearInv[i].Itemstack;
                if (st?.Collectible == null) continue;
                if (!CompanionDress.TryGetDressType(st, out EnumCharacterDressType type)) continue;
                if (!CompanionDress.IsArmorType(type)) continue;

                int idx = (int)type;
                if (idx < dress.Count)
                {
                    dress[idx].Itemstack = st.Clone();
                    dress[idx].MarkDirty();
                }
            }
            entity.WatchedAttributes.MarkAllDirty();
        }

        /// <summary>
        /// El comportamiento vanilla extraskinnable ya elige y persiste el aspecto/voz
        /// aleatorios durante Initialize(). No volvemos a seleccionar variantes aquí:
        /// hacerlo provocaba un segundo cambio de piel después del spawn/contratación.
        /// </summary>
        void EnsureSkinned()
        {
            EntityBehaviorExtraSkinnable skin = entity.GetBehavior<EntityBehaviorExtraSkinnable>();
            if (skin == null || skin.AvailableSkinParts == null) return; // todavía no terminó Initialize()

            // Si algún NPC guardado no tiene ajustes de voz, asignar solo esas dos partes.
            // No volver a sortear baseskin, pelo, barba, ropa ni ninguna otra parte visual.
            bool voiceChanged = EnsureMissingVoicePart(skin, "voicetype")
                | EnsureMissingVoicePart(skin, "voicepitch");
            if (voiceChanged)
            {
                entity.WatchedAttributes.MarkPathDirty("skinConfig");
                entity.WatchedAttributes.MarkAllDirty();
            }

            if (entity.Attributes.GetBool("companion:skinned", false)) return;
            // CharacterSystem ya seleccionó y persistió el aspecto aleatorio durante
            // EntityBehaviorExtraSkinnable.Initialize(); esta marca evita el antiguo segundo sorteo.
            entity.Attributes.SetBool("companion:skinned", true);
            (entity.Api as ICoreServerAPI)?.Logger.Notification(
                "[Companions #" + entity.EntityId + "] aspecto vanilla conservado; voz individual verificada");
        }

        bool EnsureMissingVoicePart(EntityBehaviorExtraSkinnable skin, string partCode)
        {
            if (!string.IsNullOrWhiteSpace(entity.WatchedAttributes.GetString(partCode))) return false;
            if (skin?.AvailableSkinPartsByCode == null
                || !skin.AvailableSkinPartsByCode.TryGetValue(partCode, out SkinnablePart part)
                || part?.Variants == null || part.Variants.Length == 0) return false;

            SkinnablePartVariant selected = part.Variants[rand.Next(part.Variants.Length)];
            if (selected == null || string.IsNullOrWhiteSpace(selected.Code)) return false;
            skin.selectSkinPart(partCode, selected.Code, retesselateShape: false, playVoice: false);
            return true;
        }

        /// <summary>Reproduce una vocalización sincronizada del NPC en el cliente cercano.</summary>
        public void PlayTalkClient(int talkType)
        {
            if (entity.World.Side != EnumAppSide.Client || capiForTalk == null
                || !Enum.IsDefined(typeof(EnumTalkType), talkType)) return;

            EntityBehaviorExtraSkinnable skin = entity.GetBehavior<EntityBehaviorExtraSkinnable>();
            string voiceCode = entity.WatchedAttributes.GetString("voicetype", skin?.VoiceType ?? "altoflute");
            string pitchCode = entity.WatchedAttributes.GetString("voicepitch", skin?.VoicePitch ?? "medium");

            AssetLocation voiceSound = null;
            if (skin?.AvailableSkinPartsByCode != null
                && skin.AvailableSkinPartsByCode.TryGetValue("voicetype", out SkinnablePart voicePart)
                && voicePart?.VariantsByCode != null
                && voicePart.VariantsByCode.TryGetValue(voiceCode, out SkinnablePartVariant voiceVariant))
            {
                voiceSound = voiceVariant?.Sound;
            }
            if (voiceSound == null)
                voiceSound = new AssetLocation("game", "sounds/voice/altoflute");

            clientTalkUtil ??= new EntityTalkUtil(capiForTalk, entity, true);
            clientTalkUtil.soundName = voiceSound;
            clientTalkUtil.pitchModifier = pitchCode == "verylow" ? 0.6f
                : pitchCode == "low" ? 0.8f
                : pitchCode == "high" ? 1.2f
                : pitchCode == "veryhigh" ? 1.4f : 1.0f;
            clientTalkUtil.chordDelayMul = 1.1f;
            clientTalkUtil.idleTalkChance = 0f;
            clientTalkUtil.ShouldDoIdleTalk = false;
            clientTalkUtil.Talk((EnumTalkType)talkType);
        }

        /// <summary>Primera vez que aparece: ropa común aleatoria.</summary>
        void EnsureDressed()
        {
            if (entity.Attributes.GetBool("companion:dressed", false)) return;
            InventoryBase dress = entity.GetBehavior<EntityBehaviorContainer>()?.Inventory;
            if (dress == null) return;

            CompanionDress.RandomDress(dress, entity.World, new Random());
            entity.Attributes.SetBool("companion:dressed", true);
            entity.WatchedAttributes.MarkAllDirty();
        }

        public ItemStack GetGear(int i)
        {
            return GearInventory[i].Itemstack;
        }

        public void ConsumeOneGear(int i)
        {
            ItemSlot s = GearInventory[i];
            if (s.Itemstack == null) return;
            s.TakeOut(1);
            s.MarkDirty();
        }

        void DropAllGear()
        {
            InventoryGeneric inv = GearInventory;
            for (int i = 0; i < inv.Count; i++)
            {
                ItemSlot s = inv[i];
                if (s.Itemstack == null) continue;
                entity.World.SpawnItemEntity(s.Itemstack, entity.Pos.XYZ);
                s.Itemstack = null;
                s.MarkDirty();
            }
        }

        public override void OnEntityDeath(DamageSource damageSourceForDeath)
        {
            if (entity.World.Side == EnumAppSide.Server)
            {
                if ((entity as EntityAgent)?.MountedOn != null)
                    (entity as EntityAgent).TryUnmount();
                ClearAutoBoardedMount();
                if (IsHired) entity.Api.ModLoader.GetModSystem<CompanionsModSystem>().ReleaseHire(OwnerUid, entity.EntityId);
                worker?.Cleanup();
                DropAllGear();
            }
            base.OnEntityDeath(damageSourceForDeath);
        }

        public override void OnEntityDespawn(EntityDespawnData despawn)
        {
            // Descargar el chunk no cancela el contrato: se deja que Vintage Story
            // retire y persista la entidad con su ciclo normal, sin mantenerla activa.
            if (entity.World.Side == EnumAppSide.Server && IsHired && despawn != null)
            {
                CompanionsModSystem modSystem = entity.Api.ModLoader.GetModSystem<CompanionsModSystem>();
                if (despawn.Reason == EnumDespawnReason.Unload)
                {
                    // Descargar el chunk no cancela el contrato, pero sí cierra la GUI
                    // temporal. Capturamos luego la posición real antes de salir de memoria.
                    modSystem?.CloseCompanionGearInventory(OwnerUid, entity.EntityId);
                    modSystem?.UpdateCompanionMapPosition(OwnerUid, entity);
                }
                else if (despawn.Reason != EnumDespawnReason.Disconnect)
                {
                    // ReleaseHire realiza el cierre sincronizado; no repetirlo aquí.
                    modSystem?.ReleaseHire(OwnerUid, entity.EntityId);
                }
            }
            base.OnEntityDespawn(despawn);
        }

        // ---------- Montura: solo asiento pasajero no controlador ----------
        void ToggleMount(IServerPlayer player)
        {
            EntityAgent agent = entity as EntityAgent;
            if (agent == null || !entity.Alive)
            {
                Notify(player, Lang.GetL(player.LanguageCode, "companionsmod:msg-mount-failed"));
                return;
            }

            // Si ya está montado, siempre permitimos desmontar, incluso si acaba de
            // entrar en un estado de agonía/recuperación durante el viaje.
            if (agent.MountedOn != null)
            {
                if (agent.TryUnmount())
                {
                    ClearAutoBoardedMount();
                    gallopDialogueTimer = 0f;
                    wasGalloping = false;
                    ResetBoatRideDialogue();
                    ResetDragonRideDialogue();
                    Notify(player, Lang.GetL(player.LanguageCode, "companionsmod:msg-dismounted", CompanionDisplayName()));
                }
                else Notify(player, Lang.GetL(player.LanguageCode, "companionsmod:msg-dismount-failed"));
                return;
            }

            EntityBehaviorMortallyWoundable woundable = entity.GetBehavior<EntityBehaviorMortallyWoundable>();
            if (woundable != null && woundable.HealthState != EnumEntityHealthState.Normal)
            {
                Notify(player, Lang.GetL(player.LanguageCode, "companionsmod:msg-mount-unavailable"));
                return;
            }

            IMountableSeat chosenSeat = null;
            double bestDistance = double.MaxValue;

            // Prioridad al animal que ya monta el dueño: facilita que el compañero
            // suba como pasajero detrás del jugador cuando hay un asiento adicional.
            EntityAgent ownerAgent = player.Entity as EntityAgent;
            IMountable ownerMount = ownerAgent?.MountedOn?.MountSupplier;
            if (ownerMount != null)
                FindPassengerSeat(ownerMount, agent, ref chosenSeat, ref bestDistance, "manual-owner-mount");

            // Si el dueño no está montado, o su montura no tiene asiento libre seguro,
            // buscar una montura cercana. Nunca ocupar asientos capaces de controlarla.
            if (chosenSeat == null)
            {
                Entity[] nearby = entity.World.GetEntitiesAround(entity.Pos.XYZ, 8f, 5f,
                    e => e != null && e != entity && e.Alive && e.GetInterface<IMountable>() != null);
                foreach (Entity candidate in nearby)
                {
                    IMountable mountable = candidate.GetInterface<IMountable>();
                    if (mountable == null) continue;
                    FindPassengerSeat(mountable, agent, ref chosenSeat, ref bestDistance, "manual-nearby");
                }
            }

            if (chosenSeat == null)
            {
                Notify(player, Lang.GetL(player.LanguageCode, "companionsmod:msg-no-passenger-seat"));
                return;
            }

            // El motor copia los controles actuales al asiento al montar. Vaciar ambos
            // conjuntos antes de TryMount evita transferir una orden de movimiento.
            agent.Controls.StopAllMovement();
            agent.ServerControls.StopAllMovement();
            Entity selectedMount = chosenSeat.MountSupplier?.OnEntity;
            AnimationMetaData selectedAnimation = chosenSeat.SuggestedAnimation;
            bool mounted = agent.TryMount(chosenSeat);
            LogMountDiagnostic(
                "TryMount manual=" + (mounted ? "true" : "false")
                + "; montura=" + MountEntityLabel(selectedMount)
                + "; asiento=" + MountSeatLabel(chosenSeat)
                + "; CanControl=" + chosenSeat.CanControl
                + "; SuggestedAnimation=" + MountAnimationLabel(selectedAnimation));

            if (mounted)
            {
                Entity ownerVehicle = ownerAgent?.MountedOn?.MountSupplier?.OnEntity;
                if (selectedMount != null && ownerVehicle?.EntityId == selectedMount.EntityId)
                    SetAutoBoardedMount(selectedMount.EntityId);
                else
                    ClearAutoBoardedMount();

                gallopDialogueTimer = 0f;
                wasGalloping = false;
                ResetBoatRideDialogue();
                ResetDragonRideDialogue();
                Notify(player, Lang.GetL(player.LanguageCode, "companionsmod:msg-mounted", CompanionDisplayName()));
            }
            else Notify(player, Lang.GetL(player.LanguageCode, "companionsmod:msg-mount-failed"));
        }

        void SetAutoBoardedMount(long mountEntityId)
        {
            if (entity?.Attributes == null || mountEntityId <= 0L) return;
            entity.Attributes.SetLong(KeyAutoBoardedMountEntityId, mountEntityId);
            if (entity.Attributes.HasAttribute(LegacyKeyAutoBoardedBoatEntityId))
                entity.Attributes.RemoveAttribute(LegacyKeyAutoBoardedBoatEntityId);
        }

        long GetAutoBoardedMountEntityId()
        {
            if (entity?.Attributes == null) return 0L;
            long mountEntityId = entity.Attributes.GetLong(KeyAutoBoardedMountEntityId, 0L);
            if (mountEntityId > 0L) return mountEntityId;

            // Migration-only fallback for companions saved by the boat-specific build.
            long legacyEntityId = entity.Attributes.GetLong(LegacyKeyAutoBoardedBoatEntityId, 0L);
            if (legacyEntityId > 0L)
            {
                entity.Attributes.SetLong(KeyAutoBoardedMountEntityId, legacyEntityId);
                entity.Attributes.RemoveAttribute(LegacyKeyAutoBoardedBoatEntityId);
                return legacyEntityId;
            }
            return 0L;
        }

        void ClearAutoBoardedMount()
        {
            if (entity?.Attributes != null)
            {
                if (entity.Attributes.HasAttribute(KeyAutoBoardedMountEntityId))
                    entity.Attributes.RemoveAttribute(KeyAutoBoardedMountEntityId);
                if (entity.Attributes.HasAttribute(LegacyKeyAutoBoardedBoatEntityId))
                    entity.Attributes.RemoveAttribute(LegacyKeyAutoBoardedBoatEntityId);
            }
            mountOwnerLeftSinceMs = 0L;
            passengerWaterHealthSampleAtMs = 0L;
            passengerWaterHealthSample = -1f;
        }

        void LogMountDiagnostic(string message)
        {
            if (entity?.Api?.Side != EnumAppSide.Server || string.IsNullOrEmpty(message)) return;
            entity.Api.Logger.Notification("[Companions #" + entity.EntityId + "] Montura: " + message);
        }

        static string MountEntityLabel(Entity mountEntity)
        {
            if (mountEntity == null) return "(sin-entidad)";
            return (mountEntity.Code?.ToString() ?? mountEntity.GetType().Name) + "#" + mountEntity.EntityId;
        }

        static string MountSeatLabel(IMountableSeat seat)
        {
            if (seat == null) return "(sin-asiento)";
            return string.IsNullOrEmpty(seat.SeatId) ? "(sin-id)" : seat.SeatId;
        }

        static string MountAnimationLabel(AnimationMetaData animation)
        {
            return animation == null
                ? "none"
                : (animation.Code ?? "(sin-code)") + "/" + (animation.Animation ?? "(sin-animation)");
        }

        IServerPlayer GetOwnerServerPlayer()
        {
            if (!IsHired || string.IsNullOrEmpty(OwnerUid)) return null;
            return (entity.Api as ICoreServerAPI)?.World.PlayerByUid(OwnerUid) as IServerPlayer;
        }

        /// <summary>
        /// Usa la misma interacción vanilla de montar del propietario: cuando el dueño
        /// ya está sentado en cualquier entidad IMountable y el compañero está en Follow,
        /// busca un asiento pasivo libre en esa misma montura. No depende del nombre del
        /// mob ni crea una ruta/control de montura paralelo.
        /// </summary>
        void TryAutoBoardOwnerMount(long nowMs)
        {
            if (!IsHired || nowMs < nextMountAutoBoardAttemptMs
                || nowMs < emergencyDismountBoardCooldownUntilMs) return;

            EntityAgent companionAgent = entity as EntityAgent;
            if (companionAgent == null || companionAgent.MountedOn != null) return;
            nextMountAutoBoardAttemptMs = nowMs + MountAutoBoardRetryMs;

            IServerPlayer owner = GetOwnerServerPlayer();
            EntityAgent ownerAgent = owner?.Entity as EntityAgent;
            if (ownerAgent?.MountedOn == null) return;

            IMountable ownerMount = ownerAgent.MountedOn.MountSupplier;
            Entity mountEntity = ownerMount?.OnEntity;
            if (ownerMount == null || mountEntity == null)
            {
                if (nowMs >= nextMountOrderDiagnosticMs)
                {
                    nextMountOrderDiagnosticMs = nowMs + MountOrderDiagnosticRepeatMs;
                    LogMountDiagnostic(
                        "propietario montado pero sin IMountable accesible; MountedOn="
                        + ownerAgent.MountedOn.GetType().FullName
                        + "; MountSupplier="
                        + (ownerAgent.MountedOn.MountSupplier == null
                            ? "null"
                            : ownerAgent.MountedOn.MountSupplier.GetType().FullName)
                        + "; la detección genérica no puede enumerar asientos de esa montura.");
                }
                return;
            }

            if (mountEntity.World != entity.World || mountEntity.Pos.Dimension != entity.Pos.Dimension)
            {
                if (nowMs >= nextMountOrderDiagnosticMs)
                {
                    nextMountOrderDiagnosticMs = nowMs + MountOrderDiagnosticRepeatMs;
                    LogMountDiagnostic(
                        "montura IMountable del propietario encontrada, pero está en otro mundo/dimensión; "
                        + "montura=" + MountEntityLabel(mountEntity)
                        + "; mismaMundo=" + (mountEntity.World == entity.World)
                        + "; dimensiónMontura=" + mountEntity.Pos.Dimension
                        + "; dimensiónNPC=" + entity.Pos.Dimension);
                }
                return;
            }

            if (Order != CompanionOrder.Follow)
            {
                if (nowMs >= nextMountOrderDiagnosticMs)
                {
                    nextMountOrderDiagnosticMs = nowMs + MountOrderDiagnosticRepeatMs;
                    LogMountDiagnostic(
                        "auto-board omitido por orden=" + Order
                        + "; montura del propietario=" + MountEntityLabel(mountEntity)
                        + "; la subida automática requiere Follow/Guardian-Escort.");
                }
                return;
            }

            // Este callback ocurre antes de worker.Tick(). EnterPassengerMode() llama
            // ResetAll() y reinicia el coordinador, así que comprobar el permiso aquí
            // es imprescindible: nunca se debe subir por delante de WaterEscape,
            // HealthRetreat, StormSafety, una respuesta Combat/Flee o una recuperación.
            // El intento se reprograma normalmente y se repetirá cuando la emergencia
            // haya terminado; Follow y Guardian/Escort conservan el autoembarque.
            string boardBlockReason = null;
            if (worker == null || !worker.CanAutoBoardOwnerMount(out boardBlockReason))
            {
                if (nowMs >= nextMountOrderDiagnosticMs)
                {
                    nextMountOrderDiagnosticMs = nowMs + MountOrderDiagnosticRepeatMs;
                    LogMountDiagnostic(
                        "auto-board aplazado por prioridad del trabajador; motivo="
                        + (worker == null ? "trabajador todavía no inicializado" : boardBlockReason)
                        + "; montura=" + MountEntityLabel(mountEntity)
                        + "; se reintentará después de la emergencia.");
                }
                return;
            }

            IMountableSeat chosenSeat = null;
            double bestDistance = double.MaxValue;
            FindPassengerSeat(ownerMount, companionAgent, ref chosenSeat, ref bestDistance, "auto-owner-mount");
            if (chosenSeat == null)
            {
                // El reintento de asiento continúa siendo cada segundo, pero el diagnóstico
                // se limita al mismo intervalo de montaje para no inundar el log cuando
                // un barco no ofrece asiento pasivo o todos están ocupados.
                if (nowMs >= nextMountOrderDiagnosticMs)
                {
                    nextMountOrderDiagnosticMs = nowMs + MountOrderDiagnosticRepeatMs;
                    LogMountDiagnostic(
                        "auto-board sin asiento pasivo disponible; montura=" + MountEntityLabel(mountEntity)
                        + "; número de asientos=" + (ownerMount.Seats?.Length ?? 0)
                        + "; el intento se repetirá sin reclamar ni alterar el coordinador.");
                }
                return;
            }

            AnimationMetaData suggested = chosenSeat.SuggestedAnimation;
            // TryMount copia los controles actuales del NPC; vaciarlos evita que el
            // pasajero transfiera una orden A*/Follow al sistema de control de la montura.
            companionAgent.Controls.StopAllMovement();
            companionAgent.ServerControls.StopAllMovement();
            bool mounted = companionAgent.TryMount(chosenSeat);
            LogMountDiagnostic(
                "TryMount auto=" + (mounted ? "true" : "false")
                + "; montura=" + MountEntityLabel(mountEntity)
                + "; asiento=" + MountSeatLabel(chosenSeat)
                + "; CanControl=" + chosenSeat.CanControl
                + "; SuggestedAnimation=" + MountAnimationLabel(suggested));
            if (!mounted) return;

            SetAutoBoardedMount(mountEntity.EntityId);
            mountOwnerLeftSinceMs = 0L;
            Notify(owner, Lang.GetL(owner.LanguageCode, "companionsmod:msg-mounted", CompanionDisplayName()));
        }

        /// <summary>
        /// Mantiene al NPC a bordo mientras el dueño sigue en la misma montura. Si el
        /// dueño llega a suelo seco cerca de ella, el companion se baja tras un margen
        /// breve para permitir cambios de asiento. Si el dueño cae al agua, sigue en el
        /// aire o queda lejos, no se expulsa al pasajero durante el trayecto.
        /// </summary>
        void UpdateAutoBoardedMountPassenger(EntityAgent companionAgent, long nowMs)
        {
            if (companionAgent == null || companionAgent.MountedOn == null) return;

            long trackedMountId = GetAutoBoardedMountEntityId();
            if (trackedMountId <= 0L) return;

            Entity currentMount = companionAgent.MountedOn.MountSupplier?.OnEntity;
            if (currentMount == null || currentMount.EntityId != trackedMountId)
            {
                ClearAutoBoardedMount();
                return;
            }

            IServerPlayer owner = GetOwnerServerPlayer();
            EntityAgent ownerAgent = owner?.Entity as EntityAgent;
            // Si el propietario está desconectado no desmontamos al compañero de una
            // montura que puede seguir transportándolo.
            if (ownerAgent == null)
            {
                mountOwnerLeftSinceMs = 0L;
                return;
            }

            Entity ownerVehicle = ownerAgent.MountedOn?.MountSupplier?.OnEntity;
            if (ownerVehicle != null && ownerVehicle.EntityId == trackedMountId)
            {
                mountOwnerLeftSinceMs = 0L;
                return;
            }

            // En barcos, el dueño puede bajar a tierra y seguir caminando más allá
            // del radio de proximidad antes de que termine el margen de 2.5 s. Exigir
            // que permanezca a 10.5 bloques reiniciaba el temporizador continuamente y
            // dejaba al compañero atrapado como pasajero. Para barcos basta confirmar
            // que el dueño ya está en suelo seco y en la misma dimensión; el margen de
            // proximidad se conserva para caballos, dragones y otras monturas.
            // OnGround sigue evitando expulsar al pasajero mientras el dueño cae o vuela.
            bool isBoat = IsBoatMount(currentMount);
            bool ownerOnSafeGround = ownerAgent.MountedOn == null && ownerAgent.OnGround
                && !ownerAgent.Swimming && !ownerAgent.FeetInLiquid
                && ownerAgent.Pos.Dimension == currentMount.Pos.Dimension;
            bool ownerNearMount = ownerAgent.Pos.XYZ.DistanceTo(currentMount.Pos.XYZ)
                <= MountOwnerSafeDisembarkDistance;
            bool disembarkSafe = ownerOnSafeGround && (isBoat || ownerNearMount);

            if (mountOwnerLeftSinceMs <= 0L)
            {
                if (!disembarkSafe) return;

                mountOwnerLeftSinceMs = nowMs;
                return;
            }
            if (!disembarkSafe)
            {
                mountOwnerLeftSinceMs = 0L;
                return;
            }
            if (nowMs - mountOwnerLeftSinceMs < MountOwnerLeaveGraceMs) return;

            if (companionAgent.TryUnmount())
            {
                ClearAutoBoardedMount();
                LogMountDiagnostic(
                    "desmontaje automático completado; montura=" + MountEntityLabel(currentMount)
                    + "; propietario en suelo seco.");
            }
            else
            {
                // Reintento espaciado si el asiento/mod de montura aplaza el desmontaje.
                mountOwnerLeftSinceMs = nowMs - MountOwnerLeaveGraceMs + 1000L;
                LogMountDiagnostic(
                    "TryUnmount automático rechazado por la montura=" + MountEntityLabel(currentMount)
                    + "; se reintentará.");
            }
        }

        /// <summary>
        /// Algunos barcos (incluido game:boat-sailed-oak en VS 1.22.8) dejan
        /// SuggestedAnimation vacío en sus asientos. En ese caso el registro dinámico
        /// de sitboatidle ya existe en el helper, pero doMount no recibe una animación
        /// que pueda iniciar. Aplicamos una postura de respaldo solo a barcos y solo
        /// cuando el asiento no propone su propia animación; otras monturas siguen
        /// usando exclusivamente el comportamiento que ofrece su asiento.
        /// </summary>
        static bool IsBoatMount(Entity mountEntity)
        {
            if (mountEntity == null) return false;
            string mountCode = mountEntity.Code?.Path ?? string.Empty;
            string mountType = mountEntity.GetType().Name ?? string.Empty;
            return mountCode.IndexOf("boat", StringComparison.OrdinalIgnoreCase) >= 0
                || mountType.IndexOf("Boat", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void UpdateBoatPassengerAnimation(EntityAgent passengerAgent)
        {
            IMountableSeat seat = passengerAgent?.MountedOn;
            Entity mountEntity = seat?.MountSupplier?.OnEntity;
            bool isBoat = IsBoatMount(mountEntity);
            bool useFallback = seat != null && isBoat
                && seat.SuggestedAnimation == null;

            if (useFallback)
            {
                bool animationActive = entity.AnimManager?.IsAnimationActive("sitboatidle") == true;
                if (!animationActive && entity.AnimManager != null)
                {
                    animationActive = entity.AnimManager.StartAnimation("sitboatidle");
                    if (!animationActive && !boatPassengerAnimationFailureLogged)
                    {
                        LogMountDiagnostic("no pude iniciar sitboatidle en el asiento de barco sin SuggestedAnimation; montura="
                            + MountEntityLabel(mountEntity) + "; asiento=" + seat.SeatId);
                        boatPassengerAnimationFailureLogged = true;
                    }
                }

                if (animationActive && !boatPassengerAnimationStarted)
                {
                    LogMountDiagnostic("postura de pasajero de barco iniciada como respaldo; montura="
                        + MountEntityLabel(mountEntity) + "; asiento=" + seat.SeatId
                        + "; animación=sitboatidle; SuggestedAnimation vacío");
                }
                boatPassengerAnimationStarted = animationActive;
                if (animationActive) boatPassengerAnimationFailureLogged = false;
                boatPassengerAnimationActive = true;
                return;
            }

            if (boatPassengerAnimationActive)
            {
                if (boatPassengerAnimationStarted)
                    entity.AnimManager?.StopAnimation("sitboatidle");
                boatPassengerAnimationActive = false;
                if (boatPassengerAnimationStarted)
                    LogMountDiagnostic("postura de respaldo sitboatidle detenida; el pasajero dejó el asiento de barco sin animación sugerida");
                boatPassengerAnimationStarted = false;
                boatPassengerAnimationFailureLogged = false;
            }
        }

        bool TryEmergencyDismountPassenger(EntityAgent passengerAgent, long nowMs)
        {
            if (!IsHired || passengerAgent == null || passengerAgent.MountedOn == null)
            {
                passengerWaterHealthSampleAtMs = 0L;
                passengerWaterHealthSample = -1f;
                return false;
            }

            EntityBehaviorHealth health = entity.GetBehavior<EntityBehaviorHealth>();
            bool criticalHealth = health != null && health.MaxHealth > 0f
                && health.Health / health.MaxHealth <= CompanionWorker.HealthRetreatStart;
            bool confirmedWaterDamage = false;
            bool exposedToWater = passengerAgent.Swimming && passengerAgent.FeetInLiquid;

            // Do not dismount merely because a passenger is on a boat in water. Treat
            // this as a water emergency only after health actually falls while the
            // passenger is both swimming and touching liquid.
            if (exposedToWater && health != null && health.MaxHealth > 0f)
            {
                if (passengerWaterHealthSampleAtMs <= 0L || passengerWaterHealthSample < 0f)
                {
                    passengerWaterHealthSampleAtMs = nowMs;
                    passengerWaterHealthSample = health.Health;
                }
                else if (nowMs - passengerWaterHealthSampleAtMs >= 1000L)
                {
                    confirmedWaterDamage = passengerWaterHealthSample - health.Health >= 0.5f;
                    passengerWaterHealthSampleAtMs = nowMs;
                    passengerWaterHealthSample = health.Health;
                }
            }
            else
            {
                passengerWaterHealthSampleAtMs = 0L;
                passengerWaterHealthSample = -1f;
            }

            if (!criticalHealth && !confirmedWaterDamage) return false;
            if (nowMs < nextEmergencyDismountAttemptMs) return false;
            nextEmergencyDismountAttemptMs = nowMs + EmergencyDismountRetryMs;

            Entity currentMount = passengerAgent.MountedOn.MountSupplier?.OnEntity;
            string reason = criticalHealth ? "salud por debajo del umbral de retirada médica"
                : "daño confirmado mientras nadaba con los pies en líquido";
            if (!passengerAgent.TryUnmount())
            {
                LogMountDiagnostic("desmontaje de emergencia rechazado por la montura="
                    + MountEntityLabel(currentMount) + "; motivo=" + reason
                    + "; se reintentará en " + EmergencyDismountRetryMs + " ms");
                return false;
            }

            ClearAutoBoardedMount();
            emergencyDismountBoardCooldownUntilMs = nowMs + EmergencyDismountBoardCooldownMs;
            nextEmergencyDismountAttemptMs = nowMs + EmergencyDismountRetryMs;
            wasGalloping = false;
            gallopDialogueTimer = 0f;
            ResetBoatRideDialogue();
            ResetDragonRideDialogue();
            LogMountDiagnostic("desmontaje de emergencia completado; montura="
                + MountEntityLabel(currentMount) + "; motivo=" + reason
                + "; se suspende el reembarque automático durante "
                + EmergencyDismountBoardCooldownMs + " ms para que supervivencia recupere el control");

            IServerPlayer owner = GetOwnerServerPlayer();
            if (owner != null)
            {
                Notify(owner, Lang.GetL(owner.LanguageCode,
                    "companionsmod:msg-guard-health-retreat", CompanionDisplayName()));
            }
            return true;
        }

        void FindPassengerSeat(IMountable mountable, EntityAgent passenger,
            ref IMountableSeat chosenSeat, ref double bestDistance, string context)
        {
            if (mountable == null || passenger == null) return;
            IMountableSeat[] seats = mountable.Seats;
            Entity mountEntity = mountable.OnEntity;
            if (mountEntity == null || !mountEntity.Alive)
            {
                LogMountDiagnostic("scan=" + context + "; IMountable sin entidad viva asociada.");
                return;
            }

            double distance = passenger.Pos.XYZ.DistanceTo(mountEntity.Pos.XYZ);
            LogMountDiagnostic(
                "scan=" + context + "; montura=" + MountEntityLabel(mountEntity)
                + "; distanciaNPC=" + distance.ToString("0.00")
                + "; asientos=" + (seats?.Length ?? 0));
            if (seats == null || seats.Length == 0 || distance > 8.5)
            {
                if (distance > 8.5)
                    LogMountDiagnostic("scan=" + context + "; fuera del radio de búsqueda de asiento (8.5 bloques).");
                return;
            }

            for (int i = 0; i < seats.Length; i++)
            {
                IMountableSeat seat = seats[i];
                if (seat == null)
                {
                    LogMountDiagnostic("scan=" + context + "; asiento[" + i + "]=null");
                    continue;
                }

                Entity occupant = seat.Passenger;
                bool canControl = seat.CanControl;
                AnimationMetaData suggested = seat.SuggestedAnimation;
                string canMountResult;
                bool canMount = false;
                if (canControl) canMountResult = "omitido-asiento-controlador";
                else if (occupant != null && occupant != passenger) canMountResult = "omitido-ocupado#" + occupant.EntityId;
                else
                {
                    try
                    {
                        canMount = seat.CanMount(passenger);
                        canMountResult = canMount ? "true" : "false";
                    }
                    catch (Exception exception)
                    {
                        canMountResult = "excepcion:" + exception.GetType().Name;
                    }
                }

                LogMountDiagnostic(
                    "scan=" + context + "; asiento[" + i + "]=" + MountSeatLabel(seat)
                    + "; ocupado=" + (occupant == null ? "no" : "#" + occupant.EntityId)
                    + "; CanControl=" + canControl
                    + "; CanMount=" + canMountResult
                    + "; SuggestedAnimation=" + MountAnimationLabel(suggested));

                if (canControl || (occupant != null && occupant != passenger) || !canMount) continue;
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                chosenSeat = seat;
                LogMountDiagnostic(
                    "scan=" + context + "; asiento candidato aceptado=" + MountSeatLabel(seat)
                    + "; montura=" + MountEntityLabel(mountEntity));
            }
        }

        string CompanionDisplayName()
        {
            return entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName ?? Lang.Get("companionsmod:dlg-title");
        }

        internal string ContractReminderDisplayName => CompanionDisplayName();

        /// <summary>
        /// Revisa el desgaste del equipo sin depender del tick del trabajador; también funciona
        /// durante el modo pasajero. Se emite un único aviso por día de juego y se agrupan todas
        /// las familias que estén realmente cerca de romperse para no saturar el chat.
        /// </summary>
        void TickGearConditionNotices(long nowMs)
        {
            if (!IsHired || !entity.Alive || nowMs < nextGearConditionNoticeCheckMs) return;
            nextGearConditionNoticeCheckMs = nowMs + 10000L;

            if (entity.World?.Calendar == null) return;
            const string noticeDayAttribute = "companion:gearConditionNoticeDay";
            int today = (int)Math.Floor(entity.World.Calendar.TotalDays);
            if (entity.Attributes.GetInt(noticeDayAttribute, -1) == today) return;

            IServerPlayer owner = GetOwnerServerPlayer();
            if (owner == null) return;

            InventoryGeneric inventory = GearInventory;
            if (inventory == null) return;

            var categories = new List<string>(4);
            bool nearBreakingWeapon = false;
            bool nearBreakingBow = false;
            bool nearBreakingShield = false;
            bool nearBreakingArmor = false;

            // Mantener la misma población de candidatos que usa el selector de armas:
            // hotbar + almacenamiento activo. Los arcos y escudos se clasifican aparte.
            int storageCapacity = CompanionGear.StorageCapacity(inventory);
            for (int i = 0; i < CompanionGear.HotbarCount && !nearBreakingWeapon; i++)
            {
                ItemStack stack = inventory[CompanionGear.HotbarStart + i]?.Itemstack;
                if (IsNearBreakingWeapon(stack)) nearBreakingWeapon = true;
            }
            for (int i = 0; i < storageCapacity && !nearBreakingWeapon; i++)
            {
                ItemStack stack = inventory[CompanionGear.StorageStart + i]?.Itemstack;
                if (IsNearBreakingWeapon(stack)) nearBreakingWeapon = true;
            }

            // Arco dedicado y ubicaciones de respaldo reconocidas por el sistema de combate.
            if (inventory.Count > CompanionGear.BowSlot)
                nearBreakingBow = IsNearBreakingBow(inventory[CompanionGear.BowSlot]?.Itemstack);
            for (int i = 0; i < CompanionGear.HotbarCount && !nearBreakingBow; i++)
            {
                nearBreakingBow = IsNearBreakingBow(inventory[CompanionGear.HotbarStart + i]?.Itemstack);
            }
            for (int i = 0; i < storageCapacity && !nearBreakingBow; i++)
            {
                nearBreakingBow = IsNearBreakingBow(inventory[CompanionGear.StorageStart + i]?.Itemstack);
            }

            // El escudo puede estar en la segunda mano o guardado en cualquier otra ranura;
            // el combatiente lo puede localizar en ambas ubicaciones.
            for (int i = 0; i < inventory.Count && !nearBreakingShield; i++)
            {
                ItemStack stack = inventory[i]?.Itemstack;
                nearBreakingShield = CompanionGear.IsShieldItem(stack?.Collectible)
                    && IsNearBreaking(stack);
            }

            for (int i = CompanionGear.Armor1; i <= CompanionGear.Armor3 && !nearBreakingArmor; i++)
            {
                nearBreakingArmor = IsNearBreaking(inventory[i]?.Itemstack);
            }

            if (nearBreakingWeapon) categories.Add("weapon");
            if (nearBreakingBow) categories.Add("bow");
            if (nearBreakingShield) categories.Add("shield");
            if (nearBreakingArmor) categories.Add("armor");
            if (categories.Count == 0) return;

            string warning = CompanionGearConditionDialogue.BuildLine(owner.LanguageCode, categories);
            Notify(owner, CompanionDisplayName() + ": «" + warning + "»");
            entity.Attributes.SetInt(noticeDayAttribute, today);
            entity.WatchedAttributes.MarkPathDirty(noticeDayAttribute);
            CompanionSounds.Talk(entity, "Idle");
            entity.Api.Logger.Notification("[Companions #" + entity.EntityId
                + "] aviso diario de desgaste enviado; categorías=" + string.Join(",", categories)
                + "; umbral=20%; día=" + today);
        }

        static bool IsNearBreakingWeapon(ItemStack stack)
        {
            if (stack?.Collectible == null
                || CompanionGear.IsBowItem(stack.Collectible)
                || CompanionGear.IsShieldItem(stack.Collectible)) return false;

            // Este es el mismo criterio de poder de ataque que usa FindWeaponSlot(); no
            // advertir por hachas/herramientas que el compañero no considera armas de combate.
            try
            {
                return CompanionCompat.AttackPower(stack) > 0.5f && IsNearBreaking(stack);
            }
            catch { return false; }
        }

        static bool IsNearBreakingBow(ItemStack stack)
        {
            return CompanionGear.IsBowItem(stack?.Collectible) && IsNearBreaking(stack);
        }

        static bool IsNearBreaking(ItemStack stack)
        {
            if (stack?.Collectible == null) return false;
            try
            {
                int maximum = stack.Collectible.GetMaxDurability(stack);
                if (maximum <= 0) return false;
                int remaining = Math.Max(0, stack.Collectible.GetRemainingDurability(stack));
                if (remaining <= 0) return false; // los objetos ya rotos conservan sus avisos propios
                int warningThreshold = Math.Max(1, (int)Math.Ceiling(maximum * 0.20d));
                return remaining <= warningThreshold;
            }
            catch
            {
                // No declarar desgastado un objeto externo si su propio collectible no permite
                // consultar la durabilidad con seguridad.
                return false;
            }
        }

        void TickGallopDialogue(float deltaTime)
        {
            EntityAgent agent = entity as EntityAgent;
            Entity mountEntity = agent?.MountedOn?.MountSupplier?.OnEntity;
            string gaitCode = mountEntity?.GetBehavior<EntityBehaviorGait>()?.CurrentGait?.Code ?? "";
            bool galloping = gaitCode.Equals("sprint", StringComparison.OrdinalIgnoreCase)
                || gaitCode.IndexOf("gallop", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!galloping)
            {
                wasGalloping = false;
                gallopDialogueTimer = 0f;
                return;
            }

            if (!wasGalloping)
            {
                wasGalloping = true;
                gallopDialogueTimer = 10f + (float)rand.NextDouble() * 8f;
                return;
            }

            gallopDialogueTimer -= deltaTime;
            if (gallopDialogueTimer > 0f) return;
            IServerPlayer owner = string.IsNullOrEmpty(OwnerUid)
                ? null
                : (entity.Api as ICoreServerAPI)?.World.PlayerByUid(OwnerUid) as IServerPlayer;
            if (owner == null)
            {
                gallopDialogueTimer = 12f;
                return;
            }

            string key = "companionsmod:msg-gallop-" + (1 + rand.Next(5));
            Notify(owner, Lang.GetL(owner.LanguageCode, key, CompanionDisplayName()));
            gallopDialogueTimer = 52f + (float)rand.NextDouble() * 28f;
        }

        void TickDragonRideDialogue(float deltaTime, Entity mountEntity)
        {
            if (!CompanionDragonRideDialogue.IsDragonologyAdult(mountEntity))
            {
                ResetDragonRideDialogue();
                return;
            }

            if (!wasDragonRiding || dragonRideMountEntityId != mountEntity.EntityId)
            {
                wasDragonRiding = true;
                dragonRideMountEntityId = mountEntity.EntityId;
                dragonRideDialogueTimer = 20f + (float)rand.NextDouble() * 25f;
                lastDragonRidePhraseIndex = -1;
                return;
            }

            dragonRideDialogueTimer -= Math.Max(0f, deltaTime);
            if (dragonRideDialogueTimer > 0f) return;

            // Espaciado deliberadamente largo entre comentarios durante el vuelo.
            dragonRideDialogueTimer = 35f + (float)rand.NextDouble() * 35f;

            IServerPlayer owner = string.IsNullOrEmpty(OwnerUid)
                ? null
                : (entity.Api as ICoreServerAPI)?.World.PlayerByUid(OwnerUid) as IServerPlayer;
            if (owner == null) return;

            int index = CompanionDragonRideDialogue.ChooseIndex(rand, lastDragonRidePhraseIndex);
            lastDragonRidePhraseIndex = index;
            string line = CompanionDragonRideDialogue.GetLine(owner.LanguageCode, index);
            Notify(owner, CompanionDisplayName() + ": «" + line + "»");
            CompanionSounds.Talk(entity, "Idle");
        }

        void TickBoatRideDialogue(float deltaTime, Entity mountEntity)
        {
            if (!IsBoatMount(mountEntity))
            {
                ResetBoatRideDialogue();
                return;
            }

            if (!wasBoatRiding || boatRideMountEntityId != mountEntity.EntityId)
            {
                wasBoatRiding = true;
                boatRideMountEntityId = mountEntity.EntityId;
                boatRideDialogueTimer = 8f + (float)rand.NextDouble() * 6f;
                lastBoatRidePhraseIndex = -1;
                return;
            }

            boatRideDialogueTimer -= Math.Max(0f, deltaTime);
            if (boatRideDialogueTimer > 0f) return;

            IServerPlayer owner = GetOwnerServerPlayer();
            if (owner == null)
            {
                boatRideDialogueTimer = 12f;
                return;
            }

            int index = CompanionBoatRideDialogue.ChooseIndex(rand, lastBoatRidePhraseIndex);
            lastBoatRidePhraseIndex = index;
            string line = CompanionBoatRideDialogue.GetLine(owner.LanguageCode, index);
            Notify(owner, CompanionDisplayName() + ": «" + line + "»");
            CompanionSounds.Talk(entity, "Idle");
            LogMountDiagnostic("diálogo de barco enviado; montura=" + MountEntityLabel(mountEntity)
                + "; frase=" + (index + 1) + "/" + CompanionBoatRideDialogue.LineCount);
            boatRideDialogueTimer = 52f + (float)rand.NextDouble() * 28f;
        }

        void ResetBoatRideDialogue()
        {
            wasBoatRiding = false;
            boatRideDialogueTimer = 0f;
            lastBoatRidePhraseIndex = -1;
            boatRideMountEntityId = 0L;
        }

        void ResetDragonRideDialogue()
        {
            wasDragonRiding = false;
            dragonRideDialogueTimer = 0f;
            dragonRideMountEntityId = 0L;
            lastDragonRidePhraseIndex = -1;
        }

        // ---------- Servidor: temporizadores y trabajo ----------
        public override void OnGameTick(float deltaTime)
        {
            if (entity.World.Side == EnumAppSide.Client)
            {
                clientTalkUtil?.OnGameTick(deltaTime);
                return;
            }
            if (entity.World.Side != EnumAppSide.Server) return;

            EnsureSkinned();
            EnsureDressed();
            worker ??= new CompanionWorker(entity, this);

            // KO/agonía: el comportamiento vanilla conserva la salud y el temporizador,
            // mientras el trabajador del mod queda completamente detenido. También se
            // mantiene esta pausa durante la animación de recuperación para no reanudar
            // combate/trabajos antes de que el compañero termine de levantarse.
            EntityBehaviorMortallyWoundable woundable = entity.GetBehavior<EntityBehaviorMortallyWoundable>();
            EnumEntityHealthState healthState = woundable?.HealthState ?? EnumEntityHealthState.Normal;
            bool knockoutState = IsHired && (healthState == EnumEntityHealthState.MortallyWounded
                || healthState == EnumEntityHealthState.Recovering);
            if (knockoutState)
            {
                if (!workerPausedForKnockout)
                {
                    worker.EnterKnockout();
                    workerPausedForKnockout = true;
                }

                if (healthState == EnumEntityHealthState.MortallyWounded)
                    worker.TickKnockoutDialogue(deltaTime);

                // No acumular el temporizador normal del compañero durante la agonía:
                // al rescatarlo no debe procesar horas de inactividad de golpe ni expirar
                // el contrato mientras el dueño intenta salvarlo.
                checkTimer = 0f;
                return;
            }

            if (workerPausedForKnockout)
            {
                // Solo Normal + entidad viva significa que el comportamiento vanilla
                // completó el rescate. Dead (o Alive=false) nunca debe confundirse con
                // una recuperación: OnEntityDeath ya se encarga de limpiar al NPC.
                if (!entity.Alive || healthState == EnumEntityHealthState.Dead)
                    return;

                // Mantener la pausa ante cualquier estado intermedio/desconocido.
                if (healthState != EnumEntityHealthState.Normal)
                    return;

                worker.ExitKnockout();
                workerPausedForKnockout = false;
                checkTimer = 0f;
            }

            // Un contrato que venza mientras el NPC está en agonía se procesa después
            // de la recuperación; no debe desaparecer mientras el jugador lo rescata.
            if (IsHired && entity.World.Calendar.TotalDays >= HiredUntilDays)
            {
                ExpireContract();
                return;
            }

            long nowMs = entity.World.ElapsedMilliseconds;
            TickGearConditionNotices(nowMs);
            TryAutoBoardOwnerMount(nowMs);

            // Pasajero montado: no ejecutar absolutamente ninguna rutina del trabajador.
            // La entidad permanece vinculada al asiento vanilla, que aporta su animación.
            EntityAgent passengerAgent = entity as EntityAgent;
            if (passengerAgent?.MountedOn != null)
            {
                UpdateAutoBoardedMountPassenger(passengerAgent, nowMs);
                if (passengerAgent.MountedOn != null)
                    TryEmergencyDismountPassenger(passengerAgent, nowMs);
                if (passengerAgent.MountedOn != null)
                {
                    if (!workerPausedForMount)
                    {
                        worker.EnterPassengerMode();
                        workerPausedForMount = true;
                    }

                    // EnterPassengerMode limpia las poses residuales de nado. Si el
                    // asiento es de barco y no aporta SuggestedAnimation, iniciar la
                    // postura registrada sitboatidle como fallback universal para ese
                    // tipo de vehículo, sin intervenir en caballos, dragones ni asientos
                    // de otros mods que sí especifican su propia animación.
                    UpdateBoatPassengerAnimation(passengerAgent);

                    Entity currentMount = passengerAgent.MountedOn.MountSupplier?.OnEntity;
                    if (IsBoatMount(currentMount))
                    {
                        wasGalloping = false;
                        gallopDialogueTimer = 0f;
                        ResetDragonRideDialogue();
                        TickBoatRideDialogue(deltaTime, currentMount);
                    }
                    else if (CompanionDragonRideDialogue.IsDragonologyAdult(currentMount))
                    {
                        wasGalloping = false;
                        gallopDialogueTimer = 0f;
                        ResetBoatRideDialogue();
                        TickDragonRideDialogue(deltaTime, currentMount);
                    }
                    else
                    {
                        ResetBoatRideDialogue();
                        ResetDragonRideDialogue();
                        TickGallopDialogue(deltaTime);
                    }
                    checkTimer = 0f;
                    return;
                }
            }
            else if (GetAutoBoardedMountEntityId() > 0L)
            {
                ClearAutoBoardedMount();
            }

            if (passengerAgent?.MountedOn == null)
                UpdateBoatPassengerAnimation(null);

            if (workerPausedForMount)
            {
                worker.ExitPassengerMode();
                workerPausedForMount = false;
                wasGalloping = false;
                gallopDialogueTimer = 0f;
                ResetBoatRideDialogue();
                ResetDragonRideDialogue();
                checkTimer = 0f;
            }

            worker.Tick(deltaTime);

            checkTimer += deltaTime;
            if (checkTimer < 1f) return;
            float dt = checkTimer;
            checkTimer = 0;

            if (!IsHired)
            {
                double idle = entity.Attributes.GetDouble(KeyIdle, 0) + dt;
                entity.Attributes.SetDouble(KeyIdle, idle);
                if (idle >= UnhiredLifetimeSeconds)
                {
                    entity.Die(EnumDespawnReason.Removed);
                }
            }
        }

        // ---------- Cliente: clic derecho ----------
        // Sin contratar -> ventana de contratación.
        // Contratado por ti -> ventana de gestión con el inventario del acompañante.
        public override void OnInteract(EntityAgent byEntity, ItemSlot itemslot, Vec3d hitPosition, EnumInteractMode mode, ref EnumHandling handled)
        {
            if (mode != EnumInteractMode.Interact) return;

            // Un cadáver deja de ser seleccionable/contratable: no consumir la interacción
            // de la cosecha vanilla ni volver a abrir el diálogo de contratación al desollar.
            EntityBehaviorMortallyWoundable woundable = entity.GetBehavior<EntityBehaviorMortallyWoundable>();
            if (!entity.Alive || woundable?.HealthState == EnumEntityHealthState.Dead) return;

            if (entity.World.Side == EnumAppSide.Client && entity.Api is ICoreClientAPI capi)
            {
                if (byEntity is EntityPlayer ep && ep.PlayerUID == capi.World.Player?.PlayerUID)
                {
                    var ms = capi.ModLoader.GetModSystem<CompanionsModSystem>();
                    if (!IsHired) ms.OpenHireDialog(entity);
                    else if (OwnerUid == ep.PlayerUID) ms.RequestOpenGear(entity);
                }
            }
            handled = EnumHandling.PreventDefault;
        }

        // ---------- Servidor: acciones del jugador ----------
        public void HandleAction(IServerPlayer player, CompanionAction action, int param, int option = 0,
            int radius = 0, bool recollectionCloseDefense = false)
        {
            string lang = player.LanguageCode;

            if (action == CompanionAction.Hire)
            {
                if (IsHired && OwnerUid != player.PlayerUID)
                {
                    Notify(player, Lang.GetL(lang, "companionsmod:msg-not-owner"));
                    return;
                }

                var modSys = entity.Api.ModLoader.GetModSystem<CompanionsModSystem>();
                if (modSys.PlayerHasOtherCompanion(player.PlayerUID, entity.EntityId))
                {
                    Notify(player, Lang.GetL(lang, "companionsmod:msg-already-hired"));
                    return;
                }

                if (CountGears(player) < HireCostGears)
                {
                    Notify(player, Lang.GetL(lang, "companionsmod:msg-no-gears", HireCostGears));
                    return;
                }

                TakeGears(player, HireCostGears);

                var cal = entity.World.Calendar;
                double start = IsHired ? Math.Max(cal.TotalDays, HiredUntilDays) : cal.TotalDays;
                double until = start + HireMonths * cal.DaysPerMonth;

                bool firstHire = !IsHired;
                entity.WatchedAttributes.SetString(KeyOwner, player.PlayerUID);
                if (firstHire)
                {
                    entity.WatchedAttributes.SetInt(KeyOrder, (int)CompanionOrder.Pause);
                    entity.WatchedAttributes.MarkPathDirty(KeyOrder);
                    SetSaturation(MaxSaturation * 0.8f);
                }
                entity.WatchedAttributes.SetDouble(KeyUntil, until);
                entity.Attributes.SetDouble(KeyIdle, 0);
                entity.WatchedAttributes.MarkPathDirty(KeyOwner);
                entity.WatchedAttributes.MarkPathDirty(KeyUntil);

                modSys.RegisterHire(player.PlayerUID, entity.EntityId, until);

                Notify(player, Lang.GetL(lang, "companionsmod:msg-hired", HireMonths));
                if (HomePos == null) Notify(player, Lang.GetL(lang, "companionsmod:msg-ask-home"));
                return;
            }

            // Todo lo demás exige ser el dueño
            if (!IsHired || OwnerUid != player.PlayerUID)
            {
                Notify(player, Lang.GetL(lang, "companionsmod:msg-not-owner"));
                return;
            }

            switch (action)
            {
                case CompanionAction.ToggleMount:
                    ToggleMount(player);
                    break;

                case CompanionAction.SetRole:
                {
                    CompanionRole selectedRole = (CompanionRole)param;
                    entity.WatchedAttributes.SetInt(KeyRole, param);
                    entity.WatchedAttributes.MarkPathDirty(KeyRole);
                    if (selectedRole != CompanionRole.None
                        && !(selectedRole == CompanionRole.Guardian && GuardianMode == CompanionGuardianMode.Escort))
                    {
                        SetWorkAnchor(entity.Pos.AsBlockPos);
                        entity.WatchedAttributes.SetInt(KeyWorkAnchorVersion, 1);
                        entity.WatchedAttributes.MarkPathDirty(KeyWorkAnchorVersion);
                    }
                    BumpWorkRevision();
                    Notify(player, Lang.GetL(lang, "companionsmod:msg-role-set",
                        Lang.GetL(lang, "companionsmod:role-" + selectedRole.ToString().ToLowerInvariant())));
                    break;
                }

                case CompanionAction.SetWorkConfig:
                {
                    CompanionRole selectedRole = (CompanionRole)param;
                    if (selectedRole != CompanionRole.Harvester && selectedRole != CompanionRole.Lumberjack
                        && selectedRole != CompanionRole.Guardian) return;

                    int selectedRadius = selectedRole == CompanionRole.Lumberjack
                        ? ValidLumberjackRadius(radius)
                        : selectedRole == CompanionRole.Harvester
                            ? ValidGrassHarvesterRadius(radius)
                            : ValidWorkRadius(radius, GuardianRadius);
                    string radiusKey = selectedRole == CompanionRole.Lumberjack ? KeyLumberjackRadius
                        : selectedRole == CompanionRole.Harvester ? KeyHarvesterRadius : KeyGuardianRadius;
                    CompanionRole previousRole = Role;
                    CompanionOrder previousOrder = Order;
                    CompanionGuardianMode previousGuardianMode = GuardianMode;
                    CompanionGuardianMode selectedGuardianMode = option == (int)CompanionGuardianMode.Escort
                        ? CompanionGuardianMode.Escort : CompanionGuardianMode.Guard;
                    bool wasGuardianEscort = previousRole == CompanionRole.Guardian
                        && previousGuardianMode == CompanionGuardianMode.Escort;
                    bool willGuardianEscort = selectedRole == CompanionRole.Guardian
                        && selectedGuardianMode == CompanionGuardianMode.Escort;

                    // El centro de trabajo es la posición actual del compañero al asignar
                    // la tarea, no el hogar ni la posición del jugador.
                    if (!willGuardianEscort)
                    {
                        SetWorkAnchor(entity.Pos.AsBlockPos);
                        entity.WatchedAttributes.SetInt(KeyWorkAnchorVersion, 1);
                        entity.WatchedAttributes.MarkPathDirty(KeyWorkAnchorVersion);
                    }

                    entity.WatchedAttributes.SetInt(KeyRole, (int)selectedRole);
                    entity.WatchedAttributes.MarkPathDirty(KeyRole);
                    // El radio pertenece a Guardia y se conserva incluso al aplicar Escolta.
                    // En Escolta no se muestra ni se usa, pero no se pierde la selección anterior.
                    entity.WatchedAttributes.SetInt(radiusKey, selectedRadius);
                    entity.WatchedAttributes.MarkPathDirty(radiusKey);
                    if (CompanionRoleRules.SupportsCloseWorkDefense(selectedRole))
                    {
                        entity.WatchedAttributes.SetBool(KeyRecollectionCloseDefense, recollectionCloseDefense);
                        entity.WatchedAttributes.MarkPathDirty(KeyRecollectionCloseDefense);
                    }
                    if (selectedRole == CompanionRole.Guardian)
                    {
                        entity.WatchedAttributes.SetInt(KeyGuardianMode, (int)selectedGuardianMode);
                        entity.WatchedAttributes.MarkPathDirty(KeyGuardianMode);
                    }

                    // La transición se determina también por el rol anterior, no solo
                    // por el valor guardado de GuardianMode: si el compañero sale de
                    // Patrullero mientras está en Escolta, hay que restaurar la orden
                    // anterior incluso cuando cambia directamente a Leñador/Cosechador.
                    if (willGuardianEscort)
                    {
                        if (!wasGuardianEscort)
                        {
                            entity.WatchedAttributes.SetInt(KeyGuardianOrderBeforeEscort, (int)previousOrder);
                            entity.WatchedAttributes.MarkPathDirty(KeyGuardianOrderBeforeEscort);
                        }
                        entity.WatchedAttributes.SetInt(KeyOrder, (int)CompanionOrder.Follow);
                        entity.WatchedAttributes.MarkPathDirty(KeyOrder);
                    }
                    else if (wasGuardianEscort)
                    {
                        int restoreOrder = entity.WatchedAttributes.GetInt(
                            KeyGuardianOrderBeforeEscort, (int)CompanionOrder.Work);
                        if (restoreOrder < (int)CompanionOrder.Work || restoreOrder > (int)CompanionOrder.Follow)
                            restoreOrder = (int)CompanionOrder.Work;
                        entity.WatchedAttributes.SetInt(KeyOrder, restoreOrder);
                        entity.WatchedAttributes.MarkPathDirty(KeyOrder);
                        entity.WatchedAttributes.RemoveAttribute(KeyGuardianOrderBeforeEscort);
                        entity.WatchedAttributes.MarkPathDirty(KeyGuardianOrderBeforeEscort);
                    }

                    if (selectedRole == CompanionRole.Lumberjack)
                    {
                        Notify(player, Lang.GetL(lang, "companionsmod:msg-work-config-set-lumberjack", selectedRadius));
                        if (recollectionCloseDefense)
                            Notify(player, Lang.GetL(lang, "companionsmod:msg-recollection-close-defense-enabled"));
                    }
                    else if (selectedRole == CompanionRole.Harvester)
                    {
                        Notify(player, Lang.GetL(lang, "companionsmod:msg-work-config-set-harvester", selectedRadius));
                        if (recollectionCloseDefense)
                            Notify(player, Lang.GetL(lang, "companionsmod:msg-recollection-close-defense-enabled"));
                    }
                    else
                    {
                        if (selectedGuardianMode == CompanionGuardianMode.Escort)
                        {
                            Notify(player, Lang.GetL(lang, "companionsmod:msg-work-config-set-guardian-escort"));
                        }
                        else
                        {
                            Notify(player, Lang.GetL(lang, "companionsmod:msg-work-config-set-guardian", selectedRadius));
                        }
                    }

                    BumpWorkRevision();
                    break;
                }

                case CompanionAction.SetOrder:
                {
                    // Guardian/Escort es una modalidad explícita de trabajo que usa
                    // Order=Follow internamente. Si el jugador elige una orden desde el
                    // menú normal, esa orden debe prevalecer y salir de Escolta; para
                    // volver a Escolta debe seleccionarse de nuevo en WorkConfig.
                    if (Role == CompanionRole.Guardian && GuardianMode == CompanionGuardianMode.Escort)
                    {
                        entity.WatchedAttributes.SetInt(KeyGuardianMode, (int)CompanionGuardianMode.Guard);
                        entity.WatchedAttributes.MarkPathDirty(KeyGuardianMode);
                        entity.WatchedAttributes.RemoveAttribute(KeyGuardianOrderBeforeEscort);
                        entity.WatchedAttributes.MarkPathDirty(KeyGuardianOrderBeforeEscort);
                    }
                    entity.WatchedAttributes.SetInt(KeyOrder, param);
                    entity.WatchedAttributes.MarkPathDirty(KeyOrder);
                    BumpWorkRevision();
                    Notify(player, Lang.GetL(lang, "companionsmod:msg-order-set",
                        Lang.GetL(lang, "companionsmod:order-" + ((CompanionOrder)param).ToString().ToLowerInvariant())));
                    break;
                }

                case CompanionAction.AssignStorage:
                    entity.Api.ModLoader.GetModSystem<CompanionsModSystem>().BeginAssign(player.PlayerUID, entity.EntityId, 0);
                    Notify(player, Lang.GetL(lang, "companionsmod:msg-assign-chest"));
                    break;

                case CompanionAction.SetHome:
                    SetHome(player.Entity.Pos.AsBlockPos);
                    Notify(player, Lang.GetL(lang, "companionsmod:msg-home-set"));
                    break;

                case CompanionAction.AssignBed:
                {
                    BlockPos bed = FindBedNear(player);
                    if (bed == null) Notify(player, Lang.GetL(lang, "companionsmod:msg-no-bed"));
                    else if (entity.Api.ModLoader.GetModSystem<CompanionsModSystem>().TryAssignBed(this, bed))
                    {
                        Notify(player, Lang.GetL(lang, "companionsmod:msg-bed-set"));
                        // Solo duerme con la orden Continuar; en Pausa, Seguirme o Escolta nunca
                        // va a la cama. Se avisa al asignar para que no parezca un fallo de la cama.
                        bool escorting = Role == CompanionRole.Guardian && GuardianMode == CompanionGuardianMode.Escort;
                        if (Order != CompanionOrder.Work || escorting)
                            Notify(player, Lang.GetL(lang, "companionsmod:msg-bed-needs-work"));
                    }
                    else
                        Notify(player, Lang.GetL(lang, "companionsmod:msg-bed-in-use"));
                    break;
                }
            }
        }

        bool IsBed(IBlockAccessor accessor, BlockPos position)
        {
            return accessor != null && CompanionsModSystem.IsBedBlock(entity.Api?.World, position);
        }

        /// <summary>La cama que miras, o la más cercana a menos de 12 bloques (no hace falta hacer clic).</summary>
        BlockPos FindBedNear(IServerPlayer player)
        {
            var sapi = entity.Api as ICoreServerAPI;
            if (sapi == null) return null;
            IBlockAccessor ba = sapi.World.BlockAccessor;

            BlockSelection sel = player.CurrentBlockSelection;
            if (sel?.Position != null && IsBed(ba, sel.Position)) return sel.Position.Copy();

            Vec3d pp = player.Entity.Pos.XYZ;
            BlockPos pc = player.Entity.Pos.AsBlockPos;
            BlockPos best = null;
            double bestD = double.MaxValue;

            ba.WalkBlocks(pc.AddCopy(-12, -3, -12), pc.AddCopy(12, 4, 12), (block, x, y, z) =>
            {
                BlockPos candidateBed = new BlockPos(x, y, z);
                if (!IsBed(ba, candidateBed)) return;
                if (sapi.ModLoader.GetModSystem<CompanionsModSystem>()
                    .IsBedReservedByOther(OwnerUid, entity.EntityId, candidateBed)) return;
                double d = pp.SquareDistanceTo(x + 0.5, y + 0.5, z + 0.5);
                if (block.Code.Path.Contains("head")) d -= 0.5; // preferir la cabecera
                if (d < bestD) { bestD = d; best = new BlockPos(x, y, z); }
            });
            return best;
        }

        // ---------- Reducción de daño por armadura y protección pasiva de escudo ----------
        // Cada golpe de armadura cae en UNA zona (cabeza 20 %, pecho 50 %, piernas 30 %).
        // El escudo aporta una reducción pasiva adicional: +10 % relativo sobre los
        // valores anteriores (22 % físico / 33 % proyectiles), escalada por durabilidad.
        // No ejecuta bloqueo activo.
        struct ArmorStats { public float rel, flat; public int tier; public bool highRes; }

        int armorLogCount;

        static bool IsCombatDamage(DamageSource ds)
        {
            return ds.Type == EnumDamageType.SlashingAttack
                || ds.Type == EnumDamageType.PiercingAttack
                || ds.Type == EnumDamageType.BluntAttack;
        }

        static bool IsPhysicalShieldDamage(DamageSource ds)
        {
            return IsCombatDamage(ds) || ds.Type == EnumDamageType.Crushing;
        }

        static bool IsProjectileDamage(DamageSource ds)
        {
            if (ds == null) return false;

            // IProjectile cubre el sistema de proyectiles moderno. CauseEntity se usa
            // además como respaldo para proyectiles de mods que exponen el tirador en
            // DamageSource pero no implementan la interfaz común.
            return ds.SourceEntity is IProjectile
                || (ds.CauseEntity != null && !ReferenceEquals(ds.CauseEntity, ds.SourceEntity));
        }

        // Punto único de balance para la protección pasiva. El predictor de retirada
        // utiliza estos mismos porcentajes que el daño real para no subestimar escudos.
        static float ShieldBaseProtection(bool projectileDamage, bool physicalDamage)
        {
            const float PassiveShieldProtectionBonus = 1.10f;
            if (projectileDamage) return 0.30f * PassiveShieldProtectionBonus;
            return physicalDamage ? 0.20f * PassiveShieldProtectionBonus : 0f;
        }

        ItemSlot FindShieldGearSlot(ItemStack heldShield)
        {
            if (heldShield?.Collectible == null) return null;
            InventoryGeneric inv = GearInventory;
            if (inv == null) return null;

            bool SameStack(ItemStack candidate)
            {
                if (!CompanionGear.IsShieldItem(candidate?.Collectible)) return false;
                try
                {
                    return candidate.Equals(entity.World, heldShield, GlobalConstants.IgnoredStackAttributes);
                }
                catch { return ReferenceEquals(candidate.Collectible, heldShield.Collectible); }
            }

            // Mantener exactamente la misma prioridad que CompanionWorker.FindCombatShieldSlot:
            // ranura secundaria dedicada primero y después el resto del inventario.
            ItemSlot preferred = inv.Count > CompanionGear.OffhandSlot ? inv[CompanionGear.OffhandSlot] : null;
            if (SameStack(preferred?.Itemstack)) return preferred;

            ItemSlot uniqueFallback = null;
            int sameCollectibleCount = 0;
            if (preferred?.Itemstack?.Collectible != null
                && ReferenceEquals(preferred.Itemstack.Collectible, heldShield.Collectible)
                && CompanionGear.IsShieldItem(preferred.Itemstack.Collectible))
            {
                uniqueFallback = preferred;
                sameCollectibleCount++;
            }
            for (int i = 0; i < inv.Count; i++)
            {
                if (i == CompanionGear.OffhandSlot) continue;
                ItemSlot slot = inv[i];
                if (SameStack(slot?.Itemstack)) return slot;
                if (slot?.Itemstack?.Collectible != null
                    && ReferenceEquals(slot.Itemstack.Collectible, heldShield.Collectible)
                    && CompanionGear.IsShieldItem(slot.Itemstack.Collectible))
                {
                    uniqueFallback = slot;
                    sameCollectibleCount++;
                }
            }

            // Si solo existe otro stack de esa variante, permite repararlo/sincronizarlo
            // aunque un mod haya añadido atributos variables al clon de la mano.
            return sameCollectibleCount == 1 ? uniqueFallback : null;
        }

        static float ShieldDurabilityFactor(ItemStack shield, out int remaining, out int maximum)
        {
            remaining = 0;
            maximum = 0;
            if (shield?.Collectible == null) return 0f;

            try
            {
                maximum = shield.Collectible.GetMaxDurability(shield);
                if (maximum <= 0) return 1f; // escudo sin durabilidad declarada: protección completa constante
                remaining = Math.Max(0, shield.Collectible.GetRemainingDurability(shield));
                return Math.Max(0f, Math.Min(1f, (float)remaining / maximum));
            }
            catch
            {
                // No retirar protección a un escudo externo por una consulta de durabilidad
                // que su propio collectible no implemente correctamente.
                maximum = 0;
                remaining = 0;
                return 1f;
            }
        }

        bool HasShieldInOffhand()
        {
            EntityAgent agent = entity as EntityAgent;
            ItemStack held = agent?.LeftHandItemSlot?.Itemstack;
            return held?.Collectible != null && CompanionGear.IsShieldItem(held.Collectible);
        }

        void SyncOffhandShieldFromGear(ItemSlot gearShieldSlot)
        {
            ItemStack updated = gearShieldSlot?.Itemstack?.Clone();
            ItemSlot hand = (entity as EntityAgent)?.LeftHandItemSlot;
            if (hand != null)
            {
                hand.Itemstack = updated?.Clone();
                hand.MarkDirty();
            }

            InventoryBase dress = entity.GetBehavior<EntityBehaviorContainer>()?.Inventory;
            ItemSlot dressLeft = dress != null && dress.Count >= 17 ? dress[16] : null;
            if (dressLeft != null && !ReferenceEquals(hand, dressLeft))
            {
                dressLeft.Itemstack = updated?.Clone();
                dressLeft.MarkDirty();
            }
            entity.WatchedAttributes.MarkAllDirty();
        }

        void DamagePassiveShield(ItemStack heldShield, ItemSlot shieldGearSlot, float absorbedDamage,
            out int durabilityBefore, out int durabilityAfter, out int maximum, out int wear, out bool broke)
        {
            durabilityBefore = 0;
            durabilityAfter = 0;
            maximum = 0;
            wear = 0;
            broke = false;
            if (heldShield?.Collectible == null || absorbedDamage <= 0f) return;

            ItemSlot damageSlot = shieldGearSlot ?? (entity as EntityAgent)?.LeftHandItemSlot;
            ItemStack damageStack = damageSlot?.Itemstack;
            if (damageStack?.Collectible == null) return;

            ShieldDurabilityFactor(damageStack, out durabilityBefore, out maximum);
            durabilityAfter = durabilityBefore;
            if (maximum <= 0 || durabilityBefore <= 0) return;

            // El escudo absorbe la parte reducida. El 25 % de ese daño absorbido
            // se convierte en desgaste, con un mínimo de 1 punto por impacto.
            wear = Math.Max(1, (int)Math.Ceiling(absorbedDamage * 0.25f));
            string shieldName = damageStack.GetName();
            damageStack.Collectible.DamageItem(entity.World, entity, damageSlot, wear);
            damageSlot.MarkDirty();

            if (shieldGearSlot != null)
            {
                SyncOffhandShieldFromGear(shieldGearSlot);
            }
            else
            {
                // Respaldo para un escudo puesto directamente en la mano y no asociado
                // a una ranura de equipo; el inventario oficial se usa siempre que exista.
                ItemSlot hand = (entity as EntityAgent)?.LeftHandItemSlot;
                InventoryBase dress = entity.GetBehavior<EntityBehaviorContainer>()?.Inventory;
                ItemSlot dressLeft = dress != null && dress.Count >= 17 ? dress[16] : null;
                if (dressLeft != null && !ReferenceEquals(hand, dressLeft))
                {
                    dressLeft.Itemstack = hand?.Itemstack?.Clone();
                    dressLeft.MarkDirty();
                }
                entity.WatchedAttributes.MarkAllDirty();
            }

            if (damageSlot.Itemstack?.Collectible != null)
                ShieldDurabilityFactor(damageSlot.Itemstack, out durabilityAfter, out _);
            broke = damageSlot.Itemstack == null;
            if (broke && entity.Api is ICoreServerAPI ownerApi
                && ownerApi.World.PlayerByUid(OwnerUid) is IServerPlayer owner)
            {
                string myName = entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName ?? "Acompañante";
                Notify(owner, Lang.GetL(owner.LanguageCode, "companionsmod:msg-item-broke", myName, shieldName));
            }
        }

        public override void OnEntityReceiveDamage(DamageSource damageSource, ref float damage)
        {
            if (entity.World.Side != EnumAppSide.Server || damage <= 0 || !IsHired || damageSource == null) return;

            // Los poachers siguen neutrales hasta que uno de ellos realmente alcance
            // a este acompanante. La memoria no se comparte con otros NPC contratados.
            Entity retaliationSource = null;
            try { retaliationSource = damageSource.GetCauseEntity(); } catch { }
            if (retaliationSource != null) RegisterRetaliatoryHostile(retaliationSource);

            bool physicalDamage = IsPhysicalShieldDamage(damageSource);
            bool projectileDamage = IsProjectileDamage(damageSource);
            // Registrar cualquier daño con entidad causante. La selección defensiva
            // comprobará después IsHostile(), de modo que golpes de jugadores o fuentes
            // neutrales no se conviertan en enemigos por el mero hecho de causar daño.
            if (retaliationSource != null)
            {
                RegisterRecentCombatAttacker(retaliationSource, damage);
                worker?.RegisterDamageResponsePending(retaliationSource);
            }
            else if (physicalDamage || projectileDamage)
                (entity.Api as ICoreServerAPI)?.Logger.Notification(
                    "[Companions #" + entity.EntityId + "] memoria táctica: recibí daño físico/proyectil, pero DamageSource no proporcionó entidad causante; no puedo asociar este impacto a un atacante");
            if (!physicalDamage && !projectileDamage) return;

            double r = rand.NextDouble();
            int slotIdx = r < 0.2 ? CompanionGear.Armor1 : r < 0.7 ? CompanionGear.Armor2 : CompanionGear.Armor3;
            ItemSlot sl = GearInventory[slotIdx];
            ItemStack st = sl.Itemstack;
            bool hasArmor = st?.Collectible != null;
            EntityAgent agent = entity as EntityAgent;
            ItemSlot offhand = agent?.LeftHandItemSlot;
            ItemStack heldShield = offhand?.Itemstack;
            bool hasShield = heldShield?.Collectible != null && CompanionGear.IsShieldItem(heldShield.Collectible);
            ItemSlot shieldGearSlot = hasShield ? FindShieldGearSlot(heldShield) : null;
            ItemStack shieldStatsStack = shieldGearSlot?.Itemstack ?? heldShield;
            float before = damage;
            int dmgTier = damageSource.DamageTier;
            ArmorStats a = new ArmorStats();
            bool fromAttrs = false;

            // La armadura conserva su cálculo anterior, incluidas sus zonas y desgaste.
            // El escudo se procesa después de la armadura como protección pasiva adicional.
            if (IsCombatDamage(damageSource) && hasArmor)
            {
                a = ReadArmor(st, out fromAttrs);

                float loss = 0.03f * (dmgTier + 1) * (a.highRes ? 0.5f : 1f);
                if (dmgTier > a.tier) loss += 0.12f * (dmgTier - a.tier);

                float relEff = Math.Max(0f, a.rel - loss);
                float flatEff = a.rel > 0 ? a.flat * (relEff / a.rel) : a.flat;
                damage = Math.Max(0f, damage - flatEff) * (1f - relEff);
            }

            float afterArmor = damage;
            float shieldBaseProtection = ShieldBaseProtection(projectileDamage, physicalDamage);
            int shieldDurabilityBefore = 0;
            int shieldMaximum = 0;
            int shieldWear = 0;
            int shieldDurabilityAfter = 0;
            bool shieldBroke = false;
            float shieldCondition = hasShield
                ? ShieldDurabilityFactor(shieldStatsStack, out shieldDurabilityBefore, out shieldMaximum)
                : 0f;
            float shieldProtection = shieldBaseProtection * shieldCondition;

            if (hasShield && shieldProtection > 0f)
            {
                damage = Math.Max(0f, damage * (1f - shieldProtection));
                float absorbed = Math.Max(0f, afterArmor - damage);
                if (absorbed > 0f)
                {
                    DamagePassiveShield(heldShield, shieldGearSlot, absorbed,
                        out shieldDurabilityBefore, out shieldDurabilityAfter, out shieldMaximum,
                        out shieldWear, out shieldBroke);
                }
                else
                {
                    shieldDurabilityAfter = shieldDurabilityBefore;
                }
            }

            if (armorLogCount < 6 && (hasArmor || hasShield))
            {
                armorLogCount++;
                string defenseName = hasArmor ? "armadura " + st.Collectible.Code
                    + " (zona " + (slotIdx == CompanionGear.Armor1 ? "cabeza" : slotIdx == CompanionGear.Armor2 ? "pecho" : "piernas") + ")"
                    : "sin armadura";
                string armorDetails = hasArmor
                    ? " [prot " + a.rel.ToString("0.00") + ", plano " + a.flat.ToString("0.00")
                        + ", tier arm " + a.tier + " vs atq " + dmgTier + (fromAttrs ? ", valores del objeto" : ", valores estimados") + "]"
                    : "";
                string shieldDetails = hasShield
                    ? " [escudo pasivo " + (projectileDamage ? "proyectil" : "físico") + ": "
                        + (shieldProtection * 100f).ToString("0.0") + "%; durabilidad "
                        + (shieldMaximum > 0 ? shieldDurabilityBefore + "/" + shieldMaximum : "no degradable")
                        + (shieldWear > 0 ? "; desgaste -" + shieldWear + (shieldBroke ? "; roto" : "; restante " + shieldDurabilityAfter) : "") + "]"
                    : "";
                (entity.Api as ICoreServerAPI)?.Logger.Notification("[Companions #" + entity.EntityId + "] " + defenseName
                    + ": daño " + before.ToString("0.00") + " -> " + damage.ToString("0.00") + armorDetails + shieldDetails);
            }

            if (!hasArmor) return;

            AssetLocation hitSound = CompanionSounds.PickWearable(st.Collectible.Code?.Path, "hit", "impact", "clink", "clang", "metal", "armor", "chain", "plate");
            if (hitSound != null)
            {
                try { entity.World.PlaySoundAt(hitSound, entity, null, true, 24f, 0.7f); } catch { }
            }

            string armorName = st.GetName();
            st.Collectible.DamageItem(entity.World, entity, sl, Math.Max(1, (int)Math.Ceiling(before)));
            if (sl.Itemstack == null && entity.Api is ICoreServerAPI ownerApi
                && ownerApi.World.PlayerByUid(OwnerUid) is IServerPlayer owner)
            {
                string myName = entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName ?? "Acompañante";
                Notify(owner, Lang.GetL(owner.LanguageCode, "companionsmod:msg-item-broke", myName, armorName));
            }
        }

        /// <summary>Valores de una pieza: del propio objeto (protectionModifiers) o, si faltan, de la wiki por material.</summary>
        static ArmorStats ReadArmor(ItemStack stack, out bool fromAttrs)
        {
            var a = new ArmorStats();
            fromAttrs = false;
            CollectibleObject c = stack?.Collectible;
            if (c == null) return a;

            // API oficial de wearables: algunos sistemas (incluido el formato nuevo
            // de Forgotten Armory) calculan la ranura/protección mediante esta interfaz,
            // no como un objeto plano en CollectibleObject.Attributes.
            IWearableStatsSupplier supplier = c.GetCollectibleInterface<IWearableStatsSupplier>();
            if (supplier != null)
            {
                try
                {
                    ProtectionModifiers supplied = supplier.GetProtectionModifiers(new DummySlot(stack));
                    if (supplied != null)
                    {
                        a.rel = supplied.RelativeProtection;
                        a.flat = supplied.FlatDamageReduction;
                        a.tier = supplied.ProtectionTier;
                        a.highRes = supplied.HighDamageTierResistant;
                        fromAttrs = true;
                        return a;
                    }
                }
                catch { /* Sigue con protectionModifiers y los fallbacks ya existentes. */ }
            }

            JsonObject pm = c.Attributes?["protectionModifiers"];
            if (pm != null && pm.Exists)
            {
                a.rel = pm["relativeProtection"].AsFloat(0f);
                a.flat = pm["flatDamageReduction"].AsFloat(0f);
                a.tier = pm["protectionTier"].AsInt(0);
                a.highRes = pm["highDamageTierResistant"].AsBool(false);
                fromAttrs = true;
                return a;
            }

            // Regla declarativa para armadura externa, solo si el objeto no aporta
            // protectionModifiers nativos (comprobados arriba).
            if (CompanionCompat.TryGetArmorStats(c, out float cfgRel, out float cfgFlat,
                out int cfgTier, out bool cfgHighResist))
            {
                a.rel = cfgRel;
                a.flat = cfgFlat;
                a.tier = cfgTier;
                a.highRes = cfgHighResist;
                fromAttrs = true;
                return a;
            }

            string path = c.Code?.Path ?? "";
            if (path.Contains("improvised")) { a.rel = 0.55f; a.flat = 0f; a.tier = 0; }
            else if (path.Contains("hide")) { a.rel = 0.55f; a.flat = 0.5f; a.tier = 1; }
            else if (path.Contains("jerkin")) { a.rel = 0.40f; a.flat = 0.25f; a.tier = 1; }
            else if (path.Contains("leather")) { a.rel = 0.60f; a.flat = 0.6f; a.tier = 1; }
            else if (path.Contains("gambeson")) { a.rel = 0.70f; a.flat = 0.7f; a.tier = 2; }
            else if (path.Contains("copper")) { a.rel = 0.75f; a.flat = 0.5f; a.tier = 1; }
            else if (path.Contains("bronze")) { a.rel = 0.77f; a.flat = 0.6f; a.tier = 2; }
            else if (path.Contains("meteoric")) { a.rel = 0.82f; a.flat = 1.0f; a.tier = 3; }
            else if (path.Contains("iron")) { a.rel = 0.80f; a.flat = 0.9f; a.tier = 3; }
            else if (path.Contains("steel")) { a.rel = 0.85f; a.flat = 1.1f; a.tier = 4; }
            else { a.rel = 0.55f; a.flat = 0.5f; a.tier = 1; }
            return a;
        }

        /// <summary>Promedio ponderado del tier de casco, pecho y piernas (probabilidad real de impacto).</summary>
        public float GetAverageArmorTier()
        {
            InventoryGeneric inv = GearInventory;
            if (inv == null) return 0f;
            float tier = 0f;
            tier += (inv[CompanionGear.Armor1].Itemstack?.Collectible == null ? 0f : ReadArmor(inv[CompanionGear.Armor1].Itemstack, out _).tier) * 0.20f;
            tier += (inv[CompanionGear.Armor2].Itemstack?.Collectible == null ? 0f : ReadArmor(inv[CompanionGear.Armor2].Itemstack, out _).tier) * 0.50f;
            tier += (inv[CompanionGear.Armor3].Itemstack?.Collectible == null ? 0f : ReadArmor(inv[CompanionGear.Armor3].Itemstack, out _).tier) * 0.30f;
            return tier;
        }

        /// <summary>Daño medio esperado con la misma mitigación que OnEntityReceiveDamage, por zonas 20/50/30.</summary>
        public float EstimateIncomingCombatDamage(float rawDamage, int attackTier, bool projectileDamage)
        {
            if (rawDamage <= 0f) return 0f;
            InventoryGeneric inv = GearInventory;
            if (inv == null) return rawDamage;
            float expected = EstimateZoneDamage(inv[CompanionGear.Armor1].Itemstack, rawDamage, attackTier) * 0.20f
                + EstimateZoneDamage(inv[CompanionGear.Armor2].Itemstack, rawDamage, attackTier) * 0.50f
                + EstimateZoneDamage(inv[CompanionGear.Armor3].Itemstack, rawDamage, attackTier) * 0.30f;
            if (!HasShieldInOffhand()) return expected;
            ItemStack heldShield = (entity as EntityAgent)?.LeftHandItemSlot?.Itemstack;
            float shieldCondition = ShieldDurabilityFactor(heldShield, out _, out _);
            float shieldProtection = ShieldBaseProtection(projectileDamage, physicalDamage: !projectileDamage)
                * shieldCondition;
            return expected * (1f - shieldProtection);
        }

        static float EstimateZoneDamage(ItemStack stack, float rawDamage, int attackTier)
        {
            if (stack?.Collectible == null) return rawDamage;
            ArmorStats a = ReadArmor(stack, out _);
            float loss = 0.03f * (attackTier + 1) * (a.highRes ? 0.5f : 1f);
            if (attackTier > a.tier) loss += 0.12f * (attackTier - a.tier);
            float relEff = Math.Max(0f, a.rel - loss);
            float flatEff = a.rel > 0 ? a.flat * (relEff / a.rel) : a.flat;
            return Math.Max(0f, rawDamage - flatEff) * (1f - relEff);
        }

        void ExpireContract()
        {
            EndContract(expired: true);
        }

        /// <summary>Ends only this player's own contract; the NPC remains alive and free.</summary>
        public bool CancelContractForOwner(IServerPlayer player)
        {
            if (player == null || !IsHired || OwnerUid != player.PlayerUID) return false;
            EndContract(expired: false);
            return true;
        }

        void EndContract(bool expired)
        {
            string owner = OwnerUid;
            if (string.IsNullOrEmpty(owner)) return;

            entity.Api.ModLoader.GetModSystem<CompanionsModSystem>().ReleaseHire(owner, entity.EntityId);
            if ((entity as EntityAgent)?.MountedOn != null)
                (entity as EntityAgent).TryUnmount();
            ClearAutoBoardedMount();
            if (workerPausedForMount)
            {
                worker?.ExitPassengerMode();
                workerPausedForMount = false;
            }
            worker?.Cleanup();
            worker = null;
            DropAllGear();

            // Al terminar el contrato se borran todas las asignaciones.
            ClearBed();
            ClearStorage();
            ClearHome();
            entity.WatchedAttributes.SetInt(KeyOrder, (int)CompanionOrder.Pause);
            entity.WatchedAttributes.MarkPathDirty(KeyOrder);
            entity.WatchedAttributes.SetString(KeyOwner, "");
            entity.WatchedAttributes.SetInt(KeyRole, 0);
            entity.WatchedAttributes.SetDouble(KeyUntil, 0);
            entity.WatchedAttributes.MarkPathDirty(KeyOwner);
            entity.WatchedAttributes.MarkPathDirty(KeyRole);
            entity.WatchedAttributes.MarkPathDirty(KeyUntil);
            entity.Attributes.SetDouble(KeyIdle, 0);

            if (entity.Api is ICoreServerAPI sapi && sapi.World.PlayerByUid(owner) is IServerPlayer p)
            {
                string key = expired ? "companionsmod:msg-contract-expired" : "companionsmod:msg-contract-cancelled";
                Notify(p, Lang.GetL(p.LanguageCode, key));
            }
        }

        static void Notify(IServerPlayer player, string text)
        {
            player.SendMessage(GlobalConstants.GeneralChatGroup, text, EnumChatType.Notification);
        }

        // ---------- Engranajes oxidados ----------
        static bool IsGear(ItemSlot slot)
        {
            return slot?.Itemstack?.Collectible?.Code != null
                && slot.Itemstack.Collectible.Code.ToString() == GearCode;
        }

        static readonly string[] InvNames = { GlobalConstants.hotBarInvClassName, GlobalConstants.backpackInvClassName };

        static int CountGears(IServerPlayer player)
        {
            int total = 0;
            foreach (string name in InvNames)
            {
                IInventory inv = player.InventoryManager.GetOwnInventory(name);
                if (inv == null) continue;
                for (int i = 0; i < inv.Count; i++)
                {
                    if (IsGear(inv[i])) total += inv[i].StackSize;
                }
            }
            return total;
        }

        static void TakeGears(IServerPlayer player, int amount)
        {
            foreach (string name in InvNames)
            {
                IInventory inv = player.InventoryManager.GetOwnInventory(name);
                if (inv == null) continue;
                for (int i = 0; i < inv.Count && amount > 0; i++)
                {
                    ItemSlot slot = inv[i];
                    if (!IsGear(slot)) continue;
                    int take = Math.Min(amount, slot.StackSize);
                    slot.TakeOut(take);
                    slot.MarkDirty();
                    amount -= take;
                }
            }
        }
    }
}
