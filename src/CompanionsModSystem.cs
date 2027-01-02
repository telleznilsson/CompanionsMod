using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;
using HarmonyLib;

namespace CompanionsMod
{
    public partial class CompanionsModSystem : ModSystem
    {
        public const string ChannelName = "companionsmod";

        class PendingAssign { public long EntityId; public int Kind; } // 0 cofre, 1 cama

        public sealed class CompanionMapPosition
        {
            public double X, Y, Z;
            public float Yaw;
            public int Dimension;
            public string Name;
        }

        readonly Dictionary<string, Dictionary<long, CompanionMapPosition>> lastMapPositions =
            new Dictionary<string, Dictionary<long, CompanionMapPosition>>();

        ICoreClientAPI capi;
        ICoreServerAPI sapi;
        IClientNetworkChannel clientChannel;
        IServerNetworkChannel serverChannel;
        GuiCompanionDialog dialog;
        GuiCompanionAppearance appearanceDialog;
        GuiCompanionClothingDialog clothingDialog;
        readonly Dictionary<long, GuiCompanionAppearance> pendingAppearanceDialogs = new Dictionary<long, GuiCompanionAppearance>();
        readonly Dictionary<string, PendingAssign> pending = new Dictionary<string, PendingAssign>();

        sealed class HiredRecord
        {
            public long EntityId;
            public double Until;
            public BlockPos BedPos;
            public double ReminderForExpiry = -1d;
        }

        sealed class RescueReservation
        {
            public long RescuerEntityId;
            public long ExpiresAtMs;
        }

        // Hasta dos acompañantes contratados por UID. El formato persistido nuevo usa
        // una entrada por entidad; LoadHired también migra el formato antiguo de una entrada.
        readonly Dictionary<string, List<HiredRecord>> hired = new Dictionary<string, List<HiredRecord>>();
        readonly Dictionary<(string ownerUid, long targetEntityId), RescueReservation> rescueReservations =
            new Dictionary<(string, long), RescueReservation>();

        sealed class GuardInterestReservation
        {
            public long EntityId;
            public long ExpiresAtMs;
        }

        // Reservas/cooldowns efímeros: no se guardan en el mundo ni comparten rutas.
        // La clave incluye propietario, dimensión y puesto para que dos puestos distintos
        // del mismo jugador no interfieran aunque sus coordenadas de conexión coincidan.
        readonly Dictionary<(string ownerUid, int dimension, int centerX, int centerY, int centerZ,
            int x, int y, int z), GuardInterestReservation> guardInterestReservations =
            new Dictionary<(string, int, int, int, int, int, int, int), GuardInterestReservation>();
        readonly Dictionary<(string ownerUid, int dimension, int centerX, int centerY, int centerZ,
            int x, int y, int z), long> guardInterestCooldowns =
            new Dictionary<(string, int, int, int, int, int, int, int), long>();
        CompanionDecisionLearning decisionLearning;
        const string DecisionLearningDataKey = "companionsmod:decisionLearning:v1";
        long lastDecisionLearningSaveMs;
        long nextGuardInterestPruneMs;
        const long GuardInterestReservationLeaseMs = 45000L;
        const long GuardInterestSuccessCooldownMs = 300000L;
        const long GuardInterestFailureCooldownMs = 15000L;

        readonly Random rand = new Random();
        Harmony harmony;
        public const int MaxHiredCompanionsPerPlayer = 2;
        public const double SpawnChance = 0.15; // 15 % por comerciante: poco frecuentes, sin ser casi imposibles
        const double TraderDuplicateRadius = 24.0; // evita acumulaciones en puestos cercanos

        /// <summary>Lee reglas JSON de equipamiento en cliente y servidor antes de usar la GUI o la IA.</summary>
        public override void AssetsLoaded(ICoreAPI api)
        {
            base.AssetsLoaded(api);
            CompanionCompat.Load(api);
            CompanionHostiles.Load(api);
        }

        public override void Start(ICoreAPI api)
        {
            // Amplía únicamente el filtro de objetivos de los mobs hostiles vanilla:
            // ahora también pueden seleccionar al acompañante (helper) como enemigo.
            if (harmony == null)
            {
                harmony = new Harmony("companionsmod.hostile-targeting");
                harmony.PatchAll(typeof(CompanionHostileTargetPatches).Assembly);
                api.Logger.Notification(
                    "[Companions] compatibilidad de pasajeros: interceptores CanMount detectados en "
                    + CompanionRideablePassengerSeatPatch.TargetMethodCount
                    + " implementación(es) IMountableSeat; registro dinámico de SuggestedAnimation en EntityAgent.doMount="
                    + (CompanionPassengerAnimationMountPatch.TargetAvailable ? "disponible" : "NO DISPONIBLE"));
                if (CompanionRideablePassengerSeatPatch.TargetMethodCount == 0)
                    api.Logger.Warning("[Companions] no se encontró ninguna implementación IMountableSeat.CanMount; los pasajeros pueden seguir rechazados por monturas de terceros.");
                if (!CompanionPassengerAnimationMountPatch.TargetAvailable)
                    api.Logger.Warning("[Companions] no se encontró EntityAgent.doMount(IMountableSeat); no se puede registrar previamente SuggestedAnimation en el helper.");
                api.Logger.Notification("[Companions] compatibilidad RipHarvestable instalada: los golpes de compañeros contratados omiten solo el callback de cosecha vanilla");
                api.Logger.Notification("[Companions] suprimido el aviso vanilla 'npc selected' solo para acompañantes; clic derecho de gestión preservado");
                api.Logger.Notification("[Companions] luz dinámica de mano secundaria y principal habilitada para companions contratados");
                if (CompanionTargetCandidateValidationPatch.MethodCount > 0)
                    api.Logger.Notification("[Companions] filtro individual de candidatos instalado en "
                        + CompanionTargetCandidateValidationPatch.MethodCount
                        + " método(s): huida de animales y exclusión del estado KO (MortallyWounded) durante la validación de objetivos hostiles");
                else
                    api.Logger.Warning("[Companions] no se encontró ningún método común de validación individual de objetivos; "
                        + "no se puede confirmar la protección KO durante la adquisición de objetivos ni ampliar FleeEntity");

                if (CompanionKnockoutActiveTargetGetterPatch.MethodCount > 0)
                    api.Logger.Notification("[Companions] filtro de objetivos hostiles ya adquiridos instalado en "
                        + CompanionKnockoutActiveTargetGetterPatch.MethodCount
                        + " getter(s) TargetEntity: un companion en KO (MortallyWounded) deja de exponerse como objetivo actual");
                else
                    api.Logger.Warning("[Companions] no se encontró ningún getter TargetEntity en las tareas targetable; "
                        + "la protección de objetivos ya adquiridos dependerá de la validación individual");
            }

            // Capa de mapa privada: representa únicamente al compañero contratado por el
            // jugador que consulta el mapa. No activa entityMapLayer (capa global de mobs).
            try
            {
                WorldMapManager mapManager = api.ModLoader.GetModSystem<WorldMapManager>();
                if (mapManager != null)
                {
                    mapManager.RegisterMapLayer<CompanionMapLayer>("companionsmod-companion", 0.55);
                    api.Logger.Notification("[Companions] registrado marcador privado del acompañante en el mapa");
                }
                else api.Logger.Warning("[Companions] WorldMapManager no está disponible; el marcador del acompañante no se mostrará");
            }
            catch (Exception ex)
            {
                api.Logger.Warning("[Companions] no pude registrar el marcador privado del acompañante: " + ex.Message);
            }

            api.RegisterEntityBehaviorClass(EntityBehaviorCompanion.BehaviorCode, typeof(EntityBehaviorCompanion));

            api.Network
                .RegisterChannel(ChannelName)
                .RegisterMessageType<CompanionActionPacket>()
                .RegisterMessageType<CompanionGearPacket>()
                .RegisterMessageType<CompanionTalkPacket>()
                .RegisterMessageType<CompanionAppearancePacket>()
                .RegisterMessageType<CompanionAppearanceResultPacket>()
                .RegisterMessageType<CompanionAppearancePromptPacket>()
                .RegisterMessageType<CompanionDressPacket>();
        }

        // ================= Servidor =================
        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            // La red y su replay buffer solo existen en servidor: no reservar varios
            // megabytes adicionales en cada cliente que cargue el mod Universal.
            decisionLearning ??= new CompanionDecisionLearning();
            serverChannel = api.Network.GetChannel(ChannelName);
            serverChannel.SetMessageHandler<CompanionActionPacket>((player, packet) => OnAction(player, packet));
            serverChannel.SetMessageHandler<CompanionAppearancePacket>((player, packet) => OnAppearance(player, packet));
            RegisterCompanionCommands(api);

            api.Event.DidUseBlock += OnDidUseBlock;
            // Un cierre por desconexión también debe retirar los inventarios temporales
            // del compañero del InventoryManager de ese jugador.
            api.Event.PlayerDisconnect += player => CloseAllCompanionGearInventories(player);
            api.Event.SaveGameLoaded += LoadHired;
            api.Event.SaveGameLoaded += LoadDecisionLearning;
            api.Event.SaveGameLoaded += () => CompanionSounds.Load(api);
            api.Event.GameWorldSave += SaveHired;
            api.Event.GameWorldSave += SaveDecisionLearning;
            api.Event.RegisterGameTickListener(TickDecisionLearningPersistence, 30000);

            // Los avisos de vencimiento se calculan desde el registro global, no desde
            // el tick de cada NPC: un contrato también se recuerda si el acompañante
            // está descargado o fuera del área de simulación.
            api.Event.RegisterGameTickListener(TickContractReminders, 5000);

            // aparición junto a los comerciantes
            api.Event.RegisterGameTickListener(OnSpawnTick, 8000);
        }

        // ---------------- Contrataciones: hasta dos acompañantes por jugador ----------------
        /// <summary>Envía la vocalización únicamente a clientes cercanos al acompañante.</summary>
        public void BroadcastCompanionTalk(Entity entity, int talkType)
        {
            if (sapi == null || serverChannel == null || entity == null || !entity.Alive
                || !Enum.IsDefined(typeof(EnumTalkType), talkType)) return;

            var packet = new CompanionTalkPacket { EntityId = entity.EntityId, TalkType = talkType };
            const double audibleRange = 8.5;
            double rangeSq = audibleRange * audibleRange;
            foreach (IPlayer online in sapi.World.AllOnlinePlayers)
            {
                IServerPlayer player = online as IServerPlayer;
                if (player?.Entity == null || player.ConnectionState != EnumClientState.Playing) continue;
                if (player.Entity.Pos.Dimension != entity.Pos.Dimension) continue;
                if (player.Entity.Pos.XYZ.SquareDistanceTo(entity.Pos.XYZ) > rangeSq) continue;
                serverChannel.SendPacket(packet, player);
            }
        }








        internal CompanionDecisionLearning DecisionLearning => decisionLearning;

        void LoadDecisionLearning()
        {
            byte[] data = sapi?.WorldManager?.SaveGame?.GetData(DecisionLearningDataKey);
            if (data == null || data.Length == 0)
            {
                decisionLearning.Reset();
                sapi?.Logger?.Notification("[Companions] Decision Learning inicializado; aún no hay experiencias persistidas");
                lastDecisionLearningSaveMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
                return;
            }

            if (decisionLearning.Deserialize(data))
            {
                if (decisionLearning.WasMigrated)
                    sapi?.Logger?.Notification("[Companions] memoria neuronal migrada al formato persistente actual; se conservaron los modelos, métricas y experiencias disponibles");
                // GetDetailedSummary contains literal braces; pass it as an argument so ILogger formats only this fixed placeholder.
                sapi?.Logger?.Notification("{0}", "[Companions] memoria neuronal restaurada: " + decisionLearning.GetDetailedSummary());
            }
            else
                sapi?.Logger?.Warning("[Companions] la memoria neuronal persistida no era válida o tenía otra versión; se inicia una memoria nueva");
            lastDecisionLearningSaveMs = sapi?.World?.ElapsedMilliseconds ?? 0L;
        }

        void SaveDecisionLearning()
        {
            if (decisionLearning == null || sapi?.WorldManager?.SaveGame == null || !decisionLearning.IsDirty) return;
            try
            {
                byte[] data = decisionLearning.Serialize();
                sapi.WorldManager.SaveGame.StoreData(DecisionLearningDataKey, data);
                decisionLearning.MarkSaved();
                lastDecisionLearningSaveMs = sapi.World.ElapsedMilliseconds;
                // GetDetailedSummary contains literal braces; pass it as an argument so ILogger formats only this fixed placeholder.
                sapi.Logger.Notification("{0}", "[Companions] memoria neuronal guardada: " + decisionLearning.GetDetailedSummary());
            }
            catch (Exception ex)
            {
                sapi.Logger.Warning("[Companions] no pude guardar la memoria neuronal: " + ex.Message);
            }
        }

        void TickDecisionLearningPersistence(float dt)
        {
            if (decisionLearning == null || !decisionLearning.IsDirty || sapi?.World == null) return;
            long now = sapi.World.ElapsedMilliseconds;
            if (lastDecisionLearningSaveMs <= 0L || now - lastDecisionLearningSaveMs >= 120000L)
                SaveDecisionLearning();
        }

        void LoadHired()
        {
            hired.Clear();
            lastMapPositions.Clear();
            rescueReservations.Clear();
            guardInterestReservations.Clear();
            guardInterestCooldowns.Clear();
            nextGuardInterestPruneMs = 0;
            byte[] data = sapi.WorldManager.SaveGame.GetData("companionsmod:hired");
            if (data == null)
            {
                sapi.Logger.Notification("[Companions] no hay registro de contratos guardados en este mundo");
                return;
            }

            TreeAttribute tree = TreeAttribute.CreateFromBytes(data);
            foreach (var kv in tree)
            {
                string ownerUid;
                long entityId;
                double until;
                string[] positionParts;
                string[] savedValueParts = tree.GetString(kv.Key, "").Split('|');

                // Formato nuevo: key = uid|entityId; value = until|x|y|z|yaw|name64|dimension[|bed:x:y:z:dimension]
                int separator = kv.Key.LastIndexOf('|');
                if (separator > 0 && long.TryParse(kv.Key.Substring(separator + 1), out entityId))
                {
                    ownerUid = kv.Key.Substring(0, separator);
                    string[] parts = savedValueParts;
                    if (parts.Length < 1 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out until)) continue;
                    positionParts = parts.Length >= 6 ? parts : null;
                }
                else
                {
                    // Compatibilidad con el formato anterior: key = uid; value = id|until|x|y|z|yaw|name64
                    ownerUid = kv.Key;
                    string[] parts = savedValueParts;
                    if (parts.Length < 2
                        || !long.TryParse(parts[0], out entityId)
                        || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out until)) continue;
                    positionParts = parts.Length >= 7
                        ? new[] { parts[1], parts[2], parts[3], parts[4], parts[5], parts[6] }
                        : null;
                }

                if (string.IsNullOrEmpty(ownerUid) || entityId <= 0) continue;
                AddLoadedHire(ownerUid, entityId, until);
                HiredRecord loadedRecord = hired[ownerUid].Find(r => r.EntityId == entityId);
                foreach (string savedPart in savedValueParts)
                {
                    if (savedPart.StartsWith("bed:", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] bedParts = savedPart.Split(':');
                        if (bedParts.Length == 5
                            && int.TryParse(bedParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bedX)
                            && int.TryParse(bedParts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bedY)
                            && int.TryParse(bedParts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bedZ)
                            && int.TryParse(bedParts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bedDimension)
                            && loadedRecord != null)
                            loadedRecord.BedPos = new BlockPos(bedX, bedY, bedZ, bedDimension);
                    }
                    else if (savedPart.StartsWith("reminder:", StringComparison.OrdinalIgnoreCase)
                        && loadedRecord != null
                        && double.TryParse(savedPart.Substring("reminder:".Length), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out double remindedExpiry))
                    {
                        loadedRecord.ReminderForExpiry = remindedExpiry;
                    }
                }

                if (positionParts != null
                    && double.TryParse(positionParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                    && double.TryParse(positionParts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                    && double.TryParse(positionParts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double z)
                    && float.TryParse(positionParts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float yaw))
                {
                    string savedName = "Acompañante";
                    try { savedName = System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(positionParts[5])); }
                    catch { }
                    int savedDimension = Dimensions.NormalWorld;
                    if (positionParts.Length >= 7)
                        int.TryParse(positionParts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out savedDimension);
                    SetLastMapPosition(ownerUid, entityId, new CompanionMapPosition
                    {
                        X = x, Y = y, Z = z, Yaw = yaw, Dimension = savedDimension,
                        Name = string.IsNullOrWhiteSpace(savedName) ? "Acompañante" : savedName
                    });
                }
            }

            // Los saves antiguos solo podían contener uno. En caso de datos corruptos
            // o manipulados, limitar igualmente la restauración a dos contratos.
            foreach (string uid in new List<string>(hired.Keys))
            {
                List<HiredRecord> records = hired[uid];
                records.Sort((a, b) => a.Until.CompareTo(b.Until));
                while (records.Count > MaxHiredCompanionsPerPlayer)
                {
                    HiredRecord removed = records[0];
                    records.RemoveAt(0);
                    RemoveLastMapPosition(uid, removed.EntityId);
                    sapi.Logger.Warning("[Companions] se descartó un contrato excedente al restaurar el límite de dos para " + uid);
                }
            }

            int totalRecords = 0;
            foreach (List<HiredRecord> records in hired.Values) totalRecords += records.Count;
            sapi.Logger.Notification("[Companions] registro de contratación cargado: " + totalRecords
                + " acompañante(s) en " + hired.Count + " propietario(s)");
        }

        void AddLoadedHire(string uid, long entityId, double until)
        {
            if (!hired.TryGetValue(uid, out List<HiredRecord> records))
            {
                records = new List<HiredRecord>();
                hired[uid] = records;
            }
            HiredRecord existing = records.Find(r => r.EntityId == entityId);
            if (existing != null)
            {
                if (Math.Abs(existing.Until - until) > 0.0001d)
                    existing.ReminderForExpiry = -1d;
                existing.Until = until;
            }
            else records.Add(new HiredRecord { EntityId = entityId, Until = until });
        }

        void SaveHired()
        {
            var tree = new TreeAttribute();
            foreach (var owner in hired)
            {
                foreach (HiredRecord record in owner.Value)
                {
                    // La entidad cargada es la fuente de verdad; la reserva almacenada
                    // conserva camas asignadas a compañeros que estén descargados.
                    Entity loaded = sapi?.World?.GetEntityById(record.EntityId);
                    EntityBehaviorCompanion behavior = loaded?.GetBehavior<EntityBehaviorCompanion>();
                    if (loaded != null && behavior != null && behavior.IsHired && behavior.OwnerUid == owner.Key)
                    {
                        // Actualizar la última ubicación conocida antes de persistir el
                        // registro; no mantiene el chunk cargado ni simula al acompañante.
                        UpdateCompanionMapPosition(owner.Key, loaded);
                        record.BedPos = behavior.BedPos?.Copy();
                    }

                    string value = record.Until.ToString(CultureInfo.InvariantCulture);
                    if (TryGetLastKnownMapPosition(owner.Key, record.EntityId, out CompanionMapPosition pos) && pos != null)
                    {
                        string encodedName = System.Convert.ToBase64String(
                            System.Text.Encoding.UTF8.GetBytes(pos.Name ?? "Acompañante"));
                        value += "|" + pos.X.ToString(CultureInfo.InvariantCulture)
                            + "|" + pos.Y.ToString(CultureInfo.InvariantCulture)
                            + "|" + pos.Z.ToString(CultureInfo.InvariantCulture)
                            + "|" + pos.Yaw.ToString(CultureInfo.InvariantCulture)
                            + "|" + encodedName
                            + "|" + pos.Dimension.ToString(CultureInfo.InvariantCulture);
                    }
                    if (record.BedPos != null)
                    {
                        value += "|bed:" + record.BedPos.X.ToString(CultureInfo.InvariantCulture)
                            + ":" + record.BedPos.Y.ToString(CultureInfo.InvariantCulture)
                            + ":" + record.BedPos.Z.ToString(CultureInfo.InvariantCulture)
                            + ":" + record.BedPos.dimension.ToString(CultureInfo.InvariantCulture);
                    }
                    if (record.ReminderForExpiry >= 0d)
                        value += "|reminder:" + record.ReminderForExpiry.ToString(CultureInfo.InvariantCulture);
                    tree.SetString(owner.Key + "|" + record.EntityId, value);
                }
            }
            sapi.WorldManager.SaveGame.StoreData("companionsmod:hired", tree.ToBytes());
        }

        void TickContractReminders(float dt)
        {
            if (sapi == null || hired.Count == 0) return;
            double currentDay = sapi.World.Calendar.TotalDays;
            bool changed = false;
            const string entityReminderKey = "companionsmod:contractReminderForExpiry";

            foreach (var ownerPair in hired)
            {
                IServerPlayer owner = sapi.World.PlayerByUid(ownerPair.Key) as IServerPlayer;
                if (owner == null || owner.ConnectionState != EnumClientState.Playing) continue;

                foreach (HiredRecord record in ownerPair.Value)
                {
                    double daysRemaining = record.Until - currentDay;
                    if (daysRemaining <= 0d || daysRemaining > 3d) continue;

                    Entity loaded = sapi.World.GetEntityById(record.EntityId);
                    EntityBehaviorCompanion behavior = loaded?.GetBehavior<EntityBehaviorCompanion>();
                    if (loaded != null && behavior != null && behavior.IsHired
                        && Math.Abs(loaded.Attributes.GetDouble(entityReminderKey, -1d) - record.Until) <= 0.0001d)
                    {
                        // Migrar el marcador que usaba la versión anterior, que guardaba
                        // el aviso dentro de Attributes del NPC y no en el registro global.
                        if (Math.Abs(record.ReminderForExpiry - record.Until) > 0.0001d)
                        {
                            record.ReminderForExpiry = record.Until;
                            changed = true;
                        }
                        continue;
                    }

                    if (Math.Abs(record.ReminderForExpiry - record.Until) <= 0.0001d) continue;

                    string companionName = behavior?.ContractReminderDisplayName;
                    if (string.IsNullOrWhiteSpace(companionName)
                        && TryGetLastKnownMapPosition(ownerPair.Key, record.EntityId, out CompanionMapPosition lastPos))
                        companionName = lastPos?.Name;
                    if (string.IsNullOrWhiteSpace(companionName)) companionName = "Acompañante";

                    int roundedDays = Math.Max(1, (int)Math.Ceiling(daysRemaining));
                    string message = Lang.GetL(owner.LanguageCode,
                        "companionsmod:msg-contract-reminder", companionName, roundedDays);
                    owner.SendMessage(GlobalConstants.GeneralChatGroup, message, EnumChatType.Notification);

                    record.ReminderForExpiry = record.Until;
                    if (loaded != null) loaded.Attributes.SetDouble(entityReminderKey, record.Until);
                    changed = true;
                }
            }

            if (changed) SaveHired();
        }

        static bool HasBedCodeIdentifier(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string code = path.ToLowerInvariant();
            return code == "bed" || code.StartsWith("bed-") || code.StartsWith("bed_")
                || code.Contains("bed-") || code.Contains("bed_")
                || code.EndsWith("-bed") || code.EndsWith("_bed");
        }

        /// <summary>
        /// Reconoce una cama real sin aceptar cualquier bloque cuyo código contenga
        /// accidentalmente "bed". Se conserva compatibilidad con BlockEntityBed y con
        /// camas moddeadas de dos piezas head/feet.
        /// </summary>
        internal static bool IsBedBlock(IWorldAccessor world, BlockPos position)
        {
            if (world == null || position == null) return false;
            IBlockAccessor accessor = world.BlockAccessor;
            try
            {
                if (accessor.GetChunkAtBlockPos(position) == null) return false;
                Block block = accessor.GetBlock(position);
                string path = block?.Code?.Path;
                if (string.IsNullOrWhiteSpace(path)) return false;

                // Una entidad de cama real también identifica camas moddeadas cuyo
                // código no contiene literalmente "bed".
                if (accessor.GetBlockEntity(position) is BlockEntityBed) return true;

                // Evitar invocar el resolver vanilla para miles de bloques normales
                // durante la búsqueda de cama cercana. Primero filtramos por código;
                // después aceptamos las camas que BlockBed reconoce por su mountable.
                if (!HasBedCodeIdentifier(path)) return false;
                try
                {
                    TreeAttribute mountTree = new TreeAttribute();
                    mountTree.SetInt("posx", position.X);
                    mountTree.SetInt("posy", position.InternalY);
                    mountTree.SetInt("posz", position.Z);
                    if (BlockBed.GetMountable(world, mountTree) is BlockEntityBed) return true;
                }
                catch { }

                // Sin una entidad de cama reconocida, solo consideramos la convención
                // de códigos de cama head/feet; no basta con que el nombre contenga
                // "bed" (por ejemplo bedrock, bedtable u objetos decorativos).

                // Respaldo para camas moddeadas de dos piezas sin BE vanilla. Una
                // mitad head/feet aislada no cuenta como cama: exigimos que la mitad
                // complementaria exista en la posición que marca su orientación.
                string part = block.LastCodePart(1) ?? string.Empty;
                bool isHead = string.Equals(part, "head", StringComparison.OrdinalIgnoreCase);
                bool isFeet = string.Equals(part, "feet", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(part, "foot", StringComparison.OrdinalIgnoreCase);
                BlockFacing facing = BlockFacing.FromCode(block.LastCodePart());
                if ((isHead || isFeet) && facing != null)
                {
                    BlockPos matePos = isFeet ? position.AddCopy(facing) : position.AddCopy(facing.Opposite);
                    // Si la otra mitad cae en un chunk no cargado, su ausencia no
                    // demuestra que la cama esté rota. Conservamos la asignación y
                    // la validamos de nuevo cuando ese chunk esté disponible.
                    if (accessor.GetChunkAtBlockPos(matePos) == null) return true;
                    Block mate = accessor.GetBlock(matePos);
                    string matePart = mate?.LastCodePart(1) ?? string.Empty;
                    bool mateIsHead = string.Equals(matePart, "head", StringComparison.OrdinalIgnoreCase);
                    bool mateIsFeet = string.Equals(matePart, "feet", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(matePart, "foot", StringComparison.OrdinalIgnoreCase);
                    if (mate?.Code != null
                        && HasBedCodeIdentifier(mate.Code.Path)
                        && ((isFeet && mateIsHead) || (isHead && mateIsFeet))) return true;
                    return false;
                }

                // Algunos mods dejan el sufijo de la pieza solo en una mitad.
                // Aceptarla únicamente si esa mitad apunta de vuelta a esta posición.
                foreach (BlockFacing side in BlockFacing.HORIZONTALS)
                {
                    BlockPos neighborPos = position.AddCopy(side);
                    Block neighbor = accessor.GetBlock(neighborPos);
                    if (neighbor?.Code == null
                        || !HasBedCodeIdentifier(neighbor.Code.Path)) continue;
                    string neighborPart = neighbor.LastCodePart(1) ?? string.Empty;
                    BlockFacing neighborFacing = BlockFacing.FromCode(neighbor.LastCodePart());
                    if (neighborFacing == null) continue;
                    bool neighborFeetPointsHere = (string.Equals(neighborPart, "feet", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(neighborPart, "foot", StringComparison.OrdinalIgnoreCase))
                        && neighborPos.AddCopy(neighborFacing).Equals(position);
                    bool neighborHeadPointsHere = string.Equals(neighborPart, "head", StringComparison.OrdinalIgnoreCase)
                        && neighborPos.AddCopy(neighborFacing.Opposite).Equals(position);
                    if ((neighborFeetPointsHere || neighborHeadPointsHere)
                        && string.IsNullOrEmpty(part)) return true;
                }
            }
            catch { }
            return false;
        }

        BlockPos NormalizeBedPosition(BlockPos requested)
        {
            if (sapi == null || requested == null) return requested?.Copy();
            BlockPos fallbackBedPos = requested.Copy();
            try
            {
                TreeAttribute mountTree = new TreeAttribute();
                mountTree.SetInt("posx", requested.X);
                mountTree.SetInt("posy", requested.InternalY);
                mountTree.SetInt("posz", requested.Z);
                BlockEntityBed bedEntity = BlockBed.GetMountable(sapi.World, mountTree) as BlockEntityBed;
                if (bedEntity == null)
                {
                    Block selected = sapi.World.BlockAccessor.GetBlock(requested);
                    BlockFacing facing = selected?.Code == null ? null : BlockFacing.FromCode(selected.LastCodePart());
                    BlockPos headPos = requested.Copy();
                    if (selected?.LastCodePart(1) == "feet" && facing != null)
                        headPos = requested.AddCopy(facing);
                    fallbackBedPos = headPos;
                    bedEntity = sapi.World.BlockAccessor.GetBlockEntity(headPos) as BlockEntityBed
                        ?? sapi.World.BlockAccessor.GetBlockEntity(requested) as BlockEntityBed;
                }
                if (bedEntity?.Pos != null) return bedEntity.Pos.Copy();
            }
            catch (Exception ex)
            {
                sapi.Logger.Debug("[Companions] no pude normalizar la mitad de cama " + requested + ": " + ex.Message);
            }
            // Respaldo para camas moddeadas sin BlockEntityBed resoluble: si sus
            // códigos conservan la convención feet/head, ambas mitades se reducen
            // igualmente a la posición de cabecera.
            return fallbackBedPos;
        }

        static bool SameBed(BlockPos a, BlockPos b)
        {
            return a != null && b != null && a.dimension == b.dimension
                && a.X == b.X && a.Y == b.Y && a.Z == b.Z;
        }

        public bool IsBedReservedByOther(string ownerUid, long entityId, BlockPos requested)
        {
            if (string.IsNullOrEmpty(ownerUid) || requested == null
                || !hired.TryGetValue(ownerUid, out List<HiredRecord> records)) return false;
            BlockPos normalized = NormalizeBedPosition(requested);
            foreach (HiredRecord record in records)
            {
                if (record.EntityId == entityId) continue;
                Entity loaded = sapi?.World?.GetEntityById(record.EntityId);
                EntityBehaviorCompanion behavior = loaded?.GetBehavior<EntityBehaviorCompanion>();
                BlockPos reserved = behavior?.BedPos;
                if (reserved != null)
                {
                    reserved = NormalizeBedPosition(reserved);
                    record.BedPos = reserved.Copy();
                }
                else reserved = record.BedPos;
                if (SameBed(normalized, reserved)) return true;
            }
            return false;
        }

        public bool TryAssignBed(EntityBehaviorCompanion behavior, BlockPos requested)
        {
            if (behavior == null || !behavior.IsHired || requested == null || sapi == null
                || !IsBedBlock(sapi.World, requested)) return false;
            BlockPos normalized = NormalizeBedPosition(requested);
            if (normalized == null || IsBedReservedByOther(behavior.OwnerUid, behavior.CompanionEntityId, normalized))
                return false;
            behavior.SetBed(normalized);
            SetBedReservation(behavior.OwnerUid, behavior.CompanionEntityId, normalized);
            return true;
        }

        public void SetBedReservation(string ownerUid, long entityId, BlockPos position)
        {
            if (string.IsNullOrEmpty(ownerUid) || entityId <= 0
                || !hired.TryGetValue(ownerUid, out List<HiredRecord> records)) return;
            HiredRecord record = records.Find(r => r.EntityId == entityId);
            if (record != null)
            {
                record.BedPos = position?.Copy();
                // La reserva acompaña al registro global de contratos y no depende
                // de que el chunk del NPC vuelva a guardarse antes de descargarse.
                SaveHired();
            }
        }

        public void ClearBedReservation(string ownerUid, long entityId)
        {
            SetBedReservation(ownerUid, entityId, null);
        }

        /// <summary>Reparte objetivos y permite un único apoyo cuando un hostil causa daño real al foco que lo tiene asignado.</summary>
        public bool IsCombatTargetAssignedToAlly(string ownerUid, long requestingEntityId, Entity target)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || target == null || !target.Alive
                || !hired.TryGetValue(ownerUid, out List<HiredRecord> records)) return false;

            int assignedAllies = 0;
            bool assignedAllyNeedsSupport = false;
            foreach (HiredRecord record in records)
            {
                if (record.EntityId == requestingEntityId) continue;
                Entity ally = sapi.World.GetEntityById(record.EntityId);
                if (ally == null || !ally.Alive || ally.Pos.Dimension != target.Pos.Dimension) continue;
                EntityBehaviorCompanion allyBehavior = ally.GetBehavior<EntityBehaviorCompanion>();
                if (allyBehavior == null || !allyBehavior.IsHired || allyBehavior.OwnerUid != ownerUid) continue;
                if (allyBehavior.ActiveCombatTargetEntityId != target.EntityId) continue;

                assignedAllies++;
                // La memoria es por EntityId y solo se activa tras daño recibido real.
                // También se conserva la excepción existente para amenazas superiores.
                if (allyBehavior.IsRecentCombatAttacker(target)
                    || allyBehavior.NeedsSupportAgainst(target))
                    assignedAllyNeedsSupport = true;
            }

            if (assignedAllies == 0) return false;
            // Máximo dos compañeros por objetivo: el foco principal y un ayudante.
            // Si ya hay dos, el resto conserva su reparto contra los demás hostiles.
            if (assignedAllies == 1 && assignedAllyNeedsSupport) return false;
            return true;
        }

        /// <summary>
        /// Comprueba el límite de reparto para las excepciones tácticas de apoyo.
        /// Las excepciones de amenaza superior/defensa nunca pueden introducir un tercer
        /// compañero sobre un objetivo que ya tiene dos asignaciones activas.
        /// </summary>
        public bool HasCombatTargetSupportCapacity(string ownerUid, long requestingEntityId, Entity target)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || target == null || !target.Alive
                || !hired.TryGetValue(ownerUid, out List<HiredRecord> records)) return false;

            int assignedAllies = 0;
            foreach (HiredRecord record in records)
            {
                if (record.EntityId == requestingEntityId) continue;
                Entity ally = sapi.World.GetEntityById(record.EntityId);
                if (ally == null || !ally.Alive || ally.Pos.Dimension != target.Pos.Dimension) continue;
                EntityBehaviorCompanion allyBehavior = ally.GetBehavior<EntityBehaviorCompanion>();
                if (allyBehavior == null || !allyBehavior.IsHired || allyBehavior.OwnerUid != ownerUid
                    || allyBehavior.ActiveCombatTargetEntityId != target.EntityId) continue;
                if (++assignedAllies >= 2) return false;
            }
            return true;
        }

        /// <summary>
        /// Señala si un objetivo ya asignado debe priorizarse como apoyo por un segundo
        /// compañero. Solo se activa para un único foco previo y tras daño real o una
        /// solicitud táctica de apoyo; nunca habilita un tercer compañero.
        /// </summary>
        public bool IsCombatTargetNeedingAllySupport(string ownerUid, long requestingEntityId, Entity target)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || target == null || !target.Alive
                || !hired.TryGetValue(ownerUid, out List<HiredRecord> records)) return false;

            int assignedAllies = 0;
            bool supportRequested = false;
            foreach (HiredRecord record in records)
            {
                if (record.EntityId == requestingEntityId) continue;
                Entity ally = sapi.World.GetEntityById(record.EntityId);
                if (ally == null || !ally.Alive || ally.Pos.Dimension != target.Pos.Dimension) continue;
                EntityBehaviorCompanion allyBehavior = ally.GetBehavior<EntityBehaviorCompanion>();
                if (allyBehavior == null || !allyBehavior.IsHired || allyBehavior.OwnerUid != ownerUid
                    || allyBehavior.ActiveCombatTargetEntityId != target.EntityId) continue;

                assignedAllies++;
                supportRequested |= allyBehavior.IsRecentCombatAttacker(target)
                    || allyBehavior.NeedsSupportAgainst(target);
                if (assignedAllies > 1) return false;
            }
            return assignedAllies == 1 && supportRequested;
        }

        public bool TryClaimRescueTarget(string ownerUid, long targetEntityId, long rescuerEntityId)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || targetEntityId <= 0 || rescuerEntityId <= 0)
                return false;
            long now = sapi.World.ElapsedMilliseconds;
            var key = (ownerUid, targetEntityId);
            if (rescueReservations.TryGetValue(key, out RescueReservation current)
                && current.ExpiresAtMs > now && current.RescuerEntityId != rescuerEntityId)
            {
                Entity currentRescuer = sapi.World.GetEntityById(current.RescuerEntityId);
                if (currentRescuer?.Alive == true
                    && currentRescuer.GetBehavior<EntityBehaviorCompanion>()?.IsRescuingTarget(targetEntityId) == true)
                    return false;
            }
            rescueReservations[key] = new RescueReservation
            {
                RescuerEntityId = rescuerEntityId,
                ExpiresAtMs = now + 8000L
            };
            return true;
        }

        public void ReleaseRescueTarget(string ownerUid, long targetEntityId, long rescuerEntityId)
        {
            if (string.IsNullOrEmpty(ownerUid) || targetEntityId <= 0) return;
            var key = (ownerUid, targetEntityId);
            if (rescueReservations.TryGetValue(key, out RescueReservation current)
                && current.RescuerEntityId == rescuerEntityId)
                rescueReservations.Remove(key);
        }

        (string ownerUid, int dimension, int centerX, int centerY, int centerZ, int x, int y, int z)
            GuardInterestRegistryKey(string ownerUid, int dimension, BlockPos center, BlockPos interest)
        {
            return (ownerUid ?? "", dimension,
                center?.X ?? 0, center?.Y ?? 0, center?.Z ?? 0,
                interest?.X ?? 0, interest?.Y ?? 0, interest?.Z ?? 0);
        }

        void PruneGuardInterestRegistry()
        {
            if (sapi == null) return;
            long now = sapi.World.ElapsedMilliseconds;
            if (now < nextGuardInterestPruneMs) return;
            nextGuardInterestPruneMs = now + 30000L;

            var expiredReservations = new List<(string ownerUid, int dimension, int centerX, int centerY,
                int centerZ, int x, int y, int z)>();
            foreach (var pair in guardInterestReservations)
                if (pair.Value == null || pair.Value.ExpiresAtMs <= now)
                    expiredReservations.Add(pair.Key);
            foreach (var key in expiredReservations) guardInterestReservations.Remove(key);

            var expiredCooldowns = new List<(string ownerUid, int dimension, int centerX, int centerY,
                int centerZ, int x, int y, int z)>();
            foreach (var pair in guardInterestCooldowns)
                if (pair.Value <= now) expiredCooldowns.Add(pair.Key);
            foreach (var key in expiredCooldowns) guardInterestCooldowns.Remove(key);
        }

        BlockPos GetGuardPatrolCenter(Entity entity, EntityBehaviorCompanion behavior)
        {
            BlockPos workCenter = behavior?.EnsureWorkAnchor(entity?.Pos?.AsBlockPos);
            if (workCenter != null && entity?.Pos != null && workCenter.dimension == entity.Pos.Dimension)
                return workCenter;
            if (entity?.WatchedAttributes == null || entity.Pos == null) return null;

            // Compatibilidad de lectura con el antiguo ancla de Guardia; nunca usar
            // HomePos como centro del radio de trabajo/patrulla.
            var attrs = entity.WatchedAttributes;
            const string key = "companion:guardAnchor";
            if (!attrs.GetBool(key + "Set", false)) return entity.Pos.AsBlockPos;
            return new BlockPos(attrs.GetInt(key + "X"), attrs.GetInt(key + "Y"),
                attrs.GetInt(key + "Z"), entity.Pos.Dimension);
        }

        /// <summary>
        /// Asigna lados opuestos solo a dos Guardianes en Trabajo/Guardia del mismo
        /// propietario y puesto. Es una preferencia de puntuación, nunca una frontera.
        /// </summary>
        public int GetGuardPatrolLane(string ownerUid, long entityId, int dimension, BlockPos center)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || entityId <= 0 || center == null) return 0;
            // No podar contrataciones desde el selector de patrulla: durante la carga
            // del mundo el otro NPC puede existir antes de que su comportamiento termine
            // de inicializarse. Si aún no está listo, simplemente se omite esta preferencia.
            if (!hired.TryGetValue(ownerUid, out List<HiredRecord> records) || records.Count < 2) return 0;

            var guardIds = new List<long>(2);
            foreach (HiredRecord record in records)
            {
                Entity candidate = sapi.World.GetEntityById(record.EntityId);
                if (candidate == null || !candidate.Alive || candidate.Pos.Dimension != dimension) continue;
                EntityBehaviorCompanion behavior = candidate.GetBehavior<EntityBehaviorCompanion>();
                if (behavior == null || !behavior.IsHired || behavior.OwnerUid != ownerUid
                    || behavior.Role != CompanionRole.Guardian
                    || behavior.GuardianMode != CompanionGuardianMode.Guard
                    || behavior.Order != CompanionOrder.Work) continue;

                BlockPos candidateCenter = GetGuardPatrolCenter(candidate, behavior);
                if (candidateCenter == null || candidateCenter.dimension != dimension
                    || candidateCenter.X != center.X || candidateCenter.Y != center.Y
                    || candidateCenter.Z != center.Z) continue;
                guardIds.Add(candidate.EntityId);
            }

            if (guardIds.Count < 2 || !guardIds.Contains(entityId)) return 0;
            guardIds.Sort();
            return guardIds[0] == entityId ? -1 : 1;
        }

        /// <summary>Comprueba el cooldown compartido y la reserva viva de otro compañero.</summary>
        public bool IsGuardInterestAvailable(string ownerUid, int dimension, BlockPos center,
            BlockPos interest, long entityId)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || center == null || interest == null) return true;
            PruneGuardInterestRegistry();
            long now = sapi.World.ElapsedMilliseconds;
            var key = GuardInterestRegistryKey(ownerUid, dimension, center, interest);
            if (guardInterestCooldowns.TryGetValue(key, out long cooldownUntil) && cooldownUntil > now)
                return false;
            if (guardInterestReservations.TryGetValue(key, out GuardInterestReservation reservation)
                && reservation != null && reservation.ExpiresAtMs > now
                && reservation.EntityId != entityId)
                return false;
            return true;
        }

        /// <summary>Enfría brevemente una conexión cuyo A* de ida/vuelta acaba de fallar.</summary>
        public void MarkGuardInterestAttemptFailed(string ownerUid, int dimension, BlockPos center,
            BlockPos interest, long entityId)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || center == null || interest == null) return;
            PruneGuardInterestRegistry();
            var key = GuardInterestRegistryKey(ownerUid, dimension, center, interest);
            if (guardInterestReservations.TryGetValue(key, out GuardInterestReservation reservation)
                && reservation != null && reservation.ExpiresAtMs > sapi.World.ElapsedMilliseconds
                && reservation.EntityId != entityId) return;
            long until = sapi.World.ElapsedMilliseconds + GuardInterestFailureCooldownMs;
            if (!guardInterestCooldowns.TryGetValue(key, out long existingUntil) || existingUntil < until)
                guardInterestCooldowns[key] = until;
        }

        /// <summary>Reserva atómica a nivel de servidor después de validar A* ida/vuelta.</summary>
        public bool TryReserveGuardInterest(string ownerUid, int dimension, BlockPos center,
            BlockPos interest, long entityId)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || center == null || interest == null || entityId <= 0)
                return true; // Sin registro disponible, no bloquear la exploración que ya funciona.
            if (!IsGuardInterestAvailable(ownerUid, dimension, center, interest, entityId)) return false;

            var key = GuardInterestRegistryKey(ownerUid, dimension, center, interest);
            guardInterestReservations[key] = new GuardInterestReservation
            {
                EntityId = entityId,
                ExpiresAtMs = sapi.World.ElapsedMilliseconds + GuardInterestReservationLeaseMs
            };
            return true;
        }

        /// <summary>Renueva únicamente la reserva que ya pertenece a esta entidad.</summary>
        public bool RenewGuardInterestReservation(string ownerUid, int dimension, BlockPos center,
            BlockPos interest, long entityId)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || center == null || interest == null) return false;
            PruneGuardInterestRegistry();
            long now = sapi.World.ElapsedMilliseconds;
            var key = GuardInterestRegistryKey(ownerUid, dimension, center, interest);
            if (guardInterestReservations.TryGetValue(key, out GuardInterestReservation reservation)
                && reservation != null && reservation.ExpiresAtMs > now)
            {
                if (reservation.EntityId != entityId) return false;
                reservation.ExpiresAtMs = now + GuardInterestReservationLeaseMs;
                return true;
            }

            // Una pausa larga puede dejar vencer el lease. Recuperarlo solo es seguro
            // cuando nadie más reservó el conector y no existe un cooldown compartido.
            if (!IsGuardInterestAvailable(ownerUid, dimension, center, interest, entityId)) return false;
            guardInterestReservations[key] = new GuardInterestReservation
            {
                EntityId = entityId,
                ExpiresAtMs = now + GuardInterestReservationLeaseMs
            };
            return true;
        }

        /// <summary>
        /// Libera la conexión y aplica el mismo cooldown local (5 min alcanzada, 15 s fallida).
        /// Una entidad antigua no puede enfriar ni borrar la reserva que ya tomó su compañera.
        /// </summary>
        public void CompleteGuardInterestReservation(string ownerUid, int dimension, BlockPos center,
            BlockPos interest, long entityId, bool reached)
        {
            if (sapi == null || string.IsNullOrEmpty(ownerUid) || center == null || interest == null) return;
            PruneGuardInterestRegistry();
            var key = GuardInterestRegistryKey(ownerUid, dimension, center, interest);
            long now = sapi.World.ElapsedMilliseconds;
            bool hasReservation = guardInterestReservations.TryGetValue(key, out GuardInterestReservation reservation)
                && reservation != null;
            bool ownsReservation = hasReservation && reservation.EntityId == entityId;
            bool otherReservationActive = hasReservation && !ownsReservation && reservation.ExpiresAtMs > now;
            if (ownsReservation || (hasReservation && !otherReservationActive))
                guardInterestReservations.Remove(key);

            // No aplicar un cooldown si otro NPC ya tomó legítimamente esa conexión.
            if (ownsReservation || !otherReservationActive)
            {
                long until = now + (reached ? GuardInterestSuccessCooldownMs : GuardInterestFailureCooldownMs);
                if (!guardInterestCooldowns.TryGetValue(key, out long existingUntil) || existingUntil < until)
                    guardInterestCooldowns[key] = until;
            }
        }

        void ReleaseGuardInterestReservationsForCompanion(string ownerUid, long entityId)
        {
            if (string.IsNullOrEmpty(ownerUid) || entityId <= 0) return;
            var release = new List<(string ownerUid, int dimension, int centerX, int centerY,
                int centerZ, int x, int y, int z)>();
            foreach (var pair in guardInterestReservations)
                if (pair.Key.ownerUid == ownerUid && pair.Value != null && pair.Value.EntityId == entityId)
                    release.Add(pair.Key);
            foreach (var key in release) guardInterestReservations.Remove(key);
        }

        void RemoveLastMapPosition(string uid, long entityId)
        {
            if (lastMapPositions.TryGetValue(uid, out Dictionary<long, CompanionMapPosition> positions))
            {
                positions.Remove(entityId);
                if (positions.Count == 0) lastMapPositions.Remove(uid);
            }
        }

        void SetLastMapPosition(string uid, long entityId, CompanionMapPosition position)
        {
            if (!lastMapPositions.TryGetValue(uid, out Dictionary<long, CompanionMapPosition> positions))
            {
                positions = new Dictionary<long, CompanionMapPosition>();
                lastMapPositions[uid] = positions;
            }
            positions[entityId] = position;
        }

        bool RemoveHireRecord(string uid, long entityId)
        {
            if (!hired.TryGetValue(uid, out List<HiredRecord> records)) return false;
            int removed = records.RemoveAll(r => r.EntityId == entityId);
            if (removed > 0)
            {
                RemoveLastMapPosition(uid, entityId);
            }
            if (records.Count == 0) hired.Remove(uid);
            return removed > 0;
        }

        /// <summary>
        /// Removes only records proven invalid by a loaded entity. An absent EntityId can mean
        /// its chunk is unloaded, not that the companion was deleted. Contract expiry is handled
        /// by EntityBehaviorCompanion when the entity is next loaded by the game.
        /// </summary>
        void PruneHires(string uid)
        {
            if (sapi == null || string.IsNullOrEmpty(uid) || !hired.TryGetValue(uid, out List<HiredRecord> records)) return;
            for (int i = records.Count - 1; i >= 0; i--)
            {
                HiredRecord record = records[i];
                Entity entity = sapi.World.GetEntityById(record.EntityId);
                if (entity == null) continue; // Unknown/unloaded is not proof of deletion.

                EntityBehaviorCompanion behavior = entity.GetBehavior<EntityBehaviorCompanion>();
                bool invalid = !entity.Alive || behavior == null || !behavior.IsHired || behavior.OwnerUid != uid;
                if (invalid)
                {
                    long id = record.EntityId;
                    records.RemoveAt(i);
                    RemoveLastMapPosition(uid, id);
                }
            }
            if (records.Count == 0) hired.Remove(uid);
        }

        /// <summary>Contratos activos del jugador; entidades descargadas siguen contando hasta verificar lo contrario.</summary>
        public int PlayerCompanionCount(string uid)
        {
            PruneHires(uid);
            return hired.TryGetValue(uid, out List<HiredRecord> records) ? records.Count : 0;
        }

        public bool PlayerHasCompanion(string uid) => PlayerCompanionCount(uid) > 0;

        public bool PlayerAtCompanionLimit(string uid) => PlayerCompanionCount(uid) >= MaxHiredCompanionsPerPlayer;

        /// <summary>True solo si contratar esta entidad superaría el máximo de dos; renovar una de las propias está permitido.</summary>
        public bool PlayerHasOtherCompanion(string uid, long entityId)
        {
            PruneHires(uid);
            if (!hired.TryGetValue(uid, out List<HiredRecord> records) || records.Count < MaxHiredCompanionsPerPlayer) return false;
            return !records.Exists(r => r.EntityId == entityId);
        }

        public void UpdateCompanionMapPosition(string uid, Entity entity)
        {
            if (string.IsNullOrEmpty(uid) || entity == null || !entity.Alive) return;
            EntityBehaviorCompanion behavior = entity.GetBehavior<EntityBehaviorCompanion>();
            if (behavior == null || !behavior.IsHired || behavior.OwnerUid != uid) return;
            SetLastMapPosition(uid, entity.EntityId, new CompanionMapPosition
            {
                X = entity.Pos.X, Y = entity.Pos.Y, Z = entity.Pos.Z, Yaw = entity.Pos.Yaw,
                Dimension = entity.Pos.Dimension,
                Name = entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName ?? "Acompañante"
            });
        }

        public bool TryGetLastKnownMapPosition(string uid, long entityId, out CompanionMapPosition position)
        {
            position = null;
            return lastMapPositions.TryGetValue(uid, out Dictionary<long, CompanionMapPosition> positions)
                && positions.TryGetValue(entityId, out position);
        }

        public void ForgetCompanionMapPosition(string uid)
        {
            if (!string.IsNullOrEmpty(uid)) lastMapPositions.Remove(uid);
        }

        public List<KeyValuePair<string, Entity>> GetLoadedHiredCompanionsForMap()
        {
            var result = new List<KeyValuePair<string, Entity>>();
            if (sapi == null) return result;
            foreach (string uid in new List<string>(hired.Keys))
            {
                PruneHires(uid);
                if (!hired.TryGetValue(uid, out List<HiredRecord> records)) continue;
                foreach (HiredRecord record in new List<HiredRecord>(records))
                {
                    Entity entity = sapi.World.GetEntityById(record.EntityId);
                    if (entity == null) continue;
                    EntityBehaviorCompanion behavior = entity.GetBehavior<EntityBehaviorCompanion>();
                    if (entity.Alive && behavior != null && behavior.IsHired && behavior.OwnerUid == uid)
                        result.Add(new KeyValuePair<string, Entity>(uid, entity));
                }
            }
            return result;
        }

        public List<long> GetHiredCompanionIds(string uid)
        {
            var result = new List<long>();
            PruneHires(uid);
            if (hired.TryGetValue(uid, out List<HiredRecord> records))
                foreach (HiredRecord record in records) result.Add(record.EntityId);
            return result;
        }

        public void RegisterHire(string uid, long entityId, double until)
        {
            if (string.IsNullOrEmpty(uid) || entityId <= 0) return;
            AddLoadedHire(uid, entityId, until);
            RemoveLastMapPosition(uid, entityId);
        }

        public void ReleaseHire(string uid, long entityId)
        {
            if (!string.IsNullOrEmpty(uid))
            {
                CloseCompanionGearInventory(uid, entityId);
                RemoveHireRecord(uid, entityId);
                ReleaseGuardInterestReservationsForCompanion(uid, entityId);
                var staleRescues = new List<(string ownerUid, long targetEntityId)>();
                foreach (var pair in rescueReservations)
                    if (pair.Key.ownerUid == uid && (pair.Value.RescuerEntityId == entityId || pair.Key.targetEntityId == entityId))
                        staleRescues.Add(pair.Key);
                foreach (var key in staleRescues) rescueReservations.Remove(key);
            }
        }

        /// <summary>Retira del administrador del propietario el inventario temporal de un NPC.
        /// El cierre se sincroniza con el cliente para que su GUI y su lista de inventarios
        /// abiertos no sigan ofreciendo ranuras de un compañero que ya no está disponible.</summary>
        public void CloseCompanionGearInventory(string ownerUid, long entityId)
        {
            if (sapi?.World == null || string.IsNullOrEmpty(ownerUid) || entityId <= 0) return;
            IServerPlayer owner = sapi.World.PlayerByUid(ownerUid) as IServerPlayer;
            if (owner == null) return;

            string inventoryId = "companiongear-" + entityId;
            var opened = new List<IInventory>(owner.InventoryManager.OpenedInventories);
            foreach (IInventory inventory in opened)
            {
                if (!(inventory is InventoryBase baseInventory)
                    || !string.Equals(baseInventory.ClassName, "companiongear", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(baseInventory.InventoryID, inventoryId, StringComparison.Ordinal))
                    continue;

                owner.InventoryManager.CloseInventory(inventory);
                break;
            }

            // Cerrar también el inventario cosmético real del EntityBehaviorContainer.
            Entity companion = sapi.World.GetEntityById(entityId);
            InventoryBase dressInventory = companion?.GetBehavior<EntityBehaviorContainer>()?.Inventory;
            if (dressInventory != null && owner.InventoryManager.OpenedInventories.Contains(dressInventory))
                owner.InventoryManager.CloseInventory(dressInventory);

            // No condicionarlo a que el servidor encuentre sus copias abiertas: ante una
            // desincronización la GUI cliente podría seguir visible aunque ya no figure abierta.
            serverChannel?.SendPacket(new CompanionGearPacket { EntityId = entityId, Close = true }, owner);
            serverChannel?.SendPacket(new CompanionDressPacket { EntityId = entityId, Close = true }, owner);
        }

        void CloseAllCompanionGearInventories(IPlayer player)
        {
            if (player?.InventoryManager == null) return;
            var opened = new List<IInventory>(player.InventoryManager.OpenedInventories);
            foreach (IInventory inventory in opened)
            {
                if (inventory is InventoryBase baseInventory
                    && string.Equals(baseInventory.ClassName, "companiongear", StringComparison.OrdinalIgnoreCase))
                    player.InventoryManager.CloseInventory(inventory);
            }

            if (sapi?.World != null && !string.IsNullOrEmpty(player.PlayerUID))
            {
                foreach (long id in GetHiredCompanionIds(player.PlayerUID))
                {
                    Entity companion = sapi.World.GetEntityById(id);
                    InventoryBase dressInventory = companion?.GetBehavior<EntityBehaviorContainer>()?.Inventory;
                    if (dressInventory != null && player.InventoryManager.OpenedInventories.Contains(dressInventory))
                        player.InventoryManager.CloseInventory(dressInventory);
                }
            }
        }

        // ---------------- Aparición cerca de comerciantes ----------------
        void OnSpawnTick(float dt)
        {
            var traders = new List<Entity>();
            foreach (Entity e in sapi.World.LoadedEntities.Values)
            {
                if (e?.Code == null || !e.Alive) continue;
                if (!e.Code.Path.StartsWith("trader")) continue;
                bool alreadyRolled = e.Attributes.GetBool("companions:rolled", false);
                bool spawnPending = e.Attributes.GetBool("companions:spawnpending", false);
                if (alreadyRolled && !spawnPending) continue;
                traders.Add(e);
            }

            foreach (Entity trader in traders)
            {
                if (!HasNearbyEligiblePlayer(trader, 70)) continue;

                // Una sola aparición por comerciante y no más de un acompañante en el
                // mismo pequeño núcleo de puestos/comerciantes.
                if (HasNearbyCompanion(trader, TraderDuplicateRadius))
                {
                    trader.Attributes.SetBool("companions:rolled", true);
                    trader.Attributes.SetBool("companions:spawnpending", false);
                    continue;
                }

                bool spawnPending = trader.Attributes.GetBool("companions:spawnpending", false);
                if (!spawnPending)
                {
                    trader.Attributes.SetBool("companions:rolled", true);
                    if (rand.NextDouble() >= SpawnChance) continue;
                    trader.Attributes.SetBool("companions:spawnpending", true);
                }

                if (SpawnHelperNear(trader))
                {
                    trader.Attributes.SetBool("companions:rolled", true);
                    trader.Attributes.SetBool("companions:spawnpending", false);
                    trader.Attributes.SetBool("companions:spawnwarned", false);
                }
                else
                {
                    // La tirada favorable queda pendiente hasta que encontremos suelo
                    // válido; no vuelve a tirar la probabilidad ni inunda el log.
                    trader.Attributes.SetBool("companions:rolled", false);
                    if (!trader.Attributes.GetBool("companions:spawnwarned", false))
                    {
                        trader.Attributes.SetBool("companions:spawnwarned", true);
                        sapi.Logger.Warning("[Companions] no encontré suelo seguro para aparecer junto al comerciante; se reintentará");
                    }
                }
            }
        }

        bool HasNearbyEligiblePlayer(Entity trader, double radius)
        {
            double radiusSq = radius * radius;
            foreach (IPlayer player in sapi.World.AllOnlinePlayers)
            {
                IServerPlayer serverPlayer = player as IServerPlayer;
                if (player?.Entity == null || serverPlayer == null
                    || serverPlayer.ConnectionState != EnumClientState.Playing) continue;
                if (player.Entity.Pos.Dimension != trader.Pos.Dimension) continue;
                if (player.Entity.Pos.XYZ.SquareDistanceTo(trader.Pos.XYZ) > radiusSq) continue;
                if (PlayerCompanionCount(player.PlayerUID) < MaxHiredCompanionsPerPlayer) return true;
            }
            return false;
        }

        bool HasNearbyCompanion(Entity trader, double radius)
        {
            double radiusSq = radius * radius;
            foreach (Entity entity in sapi.World.LoadedEntities.Values)
            {
                if (entity == null || !entity.Alive || entity == trader || entity.Code == null) continue;
                if (entity.Code.Domain != "companionsmod" || entity.Code.Path != "helper") continue;
                if (entity.Pos.Dimension != trader.Pos.Dimension) continue;
                if (entity.Pos.XYZ.SquareDistanceTo(trader.Pos.XYZ) <= radiusSq) return true;
            }
            return false;
        }

        bool SpawnHelperNear(Entity trader)
        {
            EntityProperties type = sapi.World.GetEntityType(new AssetLocation("companionsmod", "helper"));
            if (type == null) { sapi.Logger.Warning("[Companions] no existe el tipo de entidad companionsmod:helper"); return false; }

            IBlockAccessor ba = sapi.World.BlockAccessor;
            for (int attempt = 0; attempt < 14; attempt++)
            {
                double ang = rand.NextDouble() * Math.PI * 2;
                double dist = 4 + rand.NextDouble() * 6;
                // Floor, en lugar de truncar a cero, mantiene las celdas correctas
                // también cuando el comerciante está en coordenadas negativas.
                int x = (int)Math.Floor(trader.Pos.X + Math.Cos(ang) * dist);
                int z = (int)Math.Floor(trader.Pos.Z + Math.Sin(ang) * dist);
                int dimension = trader.Pos.Dimension;
                int targetY;
                if (dimension == Dimensions.NormalWorld)
                {
                    // La altura de terreno de generación solo es significativa en el mundo normal.
                    var mapProbe = new BlockPos(x, 0, z, dimension);
                    if (ba.GetMapChunkAtBlockPos(mapProbe) == null) continue;
                    targetY = ba.GetTerrainMapheightAt(mapProbe) + 1;
                }
                else
                {
                    // En otras dimensiones buscamos suelo cerca de la altura real del comerciante;
                    // GetTerrainMapheightAt no representa esas dimensiones.
                    targetY = (int)Math.Floor(trader.Pos.Y);
                }

                if (!TryFindSafeSpawnPosition(ba, x, z, dimension, targetY, out BlockPos pos)) continue;

                Entity helper = sapi.ClassRegistry.CreateEntity(type);
                if (helper == null) continue;
                helper.Pos.SetPos(x + 0.5, pos.Y, z + 0.5);
                helper.Pos.Dimension = dimension;
                helper.Pos.Yaw = (float)(rand.NextDouble() * Math.PI * 2);
                sapi.World.SpawnEntity(helper);
                sapi.Logger.Notification("[Companions] aparece un acompañante junto al comerciante en " + pos);
                return true;
            }
            return false;
        }

        bool TryFindSafeSpawnPosition(IBlockAccessor blockAccessor, int x, int z, int dimension, int targetY, out BlockPos safePos)
        {
            safePos = null;

            // Probar primero la altura esperada. En el mundo normal no buscar debajo de
            // la superficie calculada: aceptar niveles inferiores podría colocar al NPC
            // en una cueva. En otras dimensiones, conservar la búsqueda vertical local.
            for (int offset = 0; offset <= 8; offset++)
            {
                if (offset == 0 || dimension != Dimensions.NormalWorld)
                {
                    int candidateY = offset == 0 ? targetY : targetY - offset;
                    if (IsSafeSpawnCell(blockAccessor, x, candidateY, z, dimension, out safePos)) return true;
                }

                if (offset > 0)
                {
                    int candidateY = targetY + offset;
                    if (IsSafeSpawnCell(blockAccessor, x, candidateY, z, dimension, out safePos)) return true;
                }
            }
            return false;
        }

        bool IsSafeSpawnCell(IBlockAccessor blockAccessor, int x, int y, int z, int dimension, out BlockPos safePos)
        {
            safePos = null;
            var feetPos = new BlockPos(x, y, z, dimension);
            // No forzar la carga de chunks ni interpretar un chunk desconocido como aire.
            if (blockAccessor.GetChunkAtBlockPos(feetPos) == null) return false;

            Block below = blockAccessor.GetBlock(feetPos.DownCopy());
            Block feet = blockAccessor.GetBlock(feetPos);
            Block head = blockAccessor.GetBlock(feetPos.UpCopy());
            if (!below.SideSolid[BlockFacing.UP.Index] || below.IsLiquid() || feet.IsLiquid() || head.IsLiquid()) return false;
            if (HasBlockingCollision(feet) || HasBlockingCollision(head)) return false;

            safePos = feetPos;
            return true;
        }

        static bool HasBlockingCollision(Block block)
        {
            return block != null && block.Id != 0 && block.CollisionBoxes != null && block.CollisionBoxes.Length > 0;
        }

        void OnAppearance(IServerPlayer player, CompanionAppearancePacket packet)
        {
            if (player == null || packet == null) return;

            Entity entity = sapi?.World?.GetEntityById(packet.EntityId);
            var behavior = entity?.GetBehavior<EntityBehaviorCompanion>();
            bool accepted = false;
            bool locked = entity != null && CompanionAppearance.IsLocked(entity);
            bool inRange = entity != null && player.Entity != null
                && player.Entity.Pos.Dimension == entity.Pos.Dimension
                && player.Entity.Pos.XYZ.SquareDistanceTo(entity.Pos.XYZ) <= 64.0;

            // La apariencia inicial se fija después de contratar y solo por el propietario.
            if (entity != null && entity.Alive && behavior != null && behavior.IsHired
                && behavior.OwnerUid == player.PlayerUID && inRange && !locked)
            {
                accepted = CompanionAppearance.TryApply(entity, sapi, packet.Name, packet.PartCodes, packet.VariantCodes);
            }

            if (!accepted)
            {
                string key = locked || (entity != null && CompanionAppearance.IsLocked(entity))
                    ? "companionsmod:msg-appearance-locked"
                    : "companionsmod:msg-appearance-denied";
                player.SendMessage(GlobalConstants.GeneralChatGroup,
                    Lang.GetL(player.LanguageCode, key), EnumChatType.Notification);
            }

            serverChannel?.SendPacket(new CompanionAppearanceResultPacket
            {
                EntityId = packet.EntityId,
                Accepted = accepted
            }, player);
        }

        void OnAction(IServerPlayer player, CompanionActionPacket packet)
        {
            Entity entity = sapi.World.GetEntityById(packet.EntityId);
            if (entity == null || !entity.Alive) return;

            if (player.Entity.Pos.DistanceTo(entity.Pos.XYZ) > 8)
            {
                player.SendMessage(GlobalConstants.GeneralChatGroup,
                    Lang.GetL(player.LanguageCode, "companionsmod:msg-too-far"),
                    EnumChatType.Notification);
                return;
            }

            var behavior = entity.GetBehavior<EntityBehaviorCompanion>();
            if (behavior == null) return;

            if ((CompanionAction)packet.Action == CompanionAction.OpenDress)
            {
                if (!behavior.IsHired || behavior.OwnerUid != player.PlayerUID) return;
                InventoryBase dressInventory = entity.GetBehavior<EntityBehaviorContainer>()?.Inventory;
                if (dressInventory == null || dressInventory.Count < 12) return;

                // Evita que el inventario principal y el de vestimenta queden abiertos
                // simultáneamente para el mismo propietario.
                InventoryGeneric gearInventory = behavior.GearInventory;
                if (player.InventoryManager.OpenedInventories.Contains(gearInventory))
                {
                    player.InventoryManager.CloseInventory(gearInventory);
                    serverChannel.SendPacket(new CompanionGearPacket { EntityId = entity.EntityId, Close = true }, player);
                }

                foreach (IInventory opened in player.InventoryManager.OpenedInventories)
                {
                    if (opened is InventoryBase openedBase
                        && string.Equals(openedBase.ClassName, "companiongear", StringComparison.OrdinalIgnoreCase))
                    {
                        player.SendMessage(GlobalConstants.GeneralChatGroup,
                            Lang.GetL(player.LanguageCode, "companionsmod:msg-gear-already-open"), EnumChatType.Notification);
                        return;
                    }
                }

                if (!player.InventoryManager.OpenedInventories.Contains(dressInventory))
                    player.InventoryManager.OpenInventory(dressInventory);
                serverChannel.SendPacket(new CompanionDressPacket { EntityId = entity.EntityId }, player);
                return;
            }

            if ((CompanionAction)packet.Action == CompanionAction.OpenGear)
            {
                if (!behavior.IsHired || behavior.OwnerUid != player.PlayerUID) return;

                InventoryGeneric inv = behavior.GearInventory;
                // El cliente mantiene una sola GuiCompanionDialog activa. No abrir un
                // segundo inventario en el servidor si el primero todavía está abierto:
                // OnGearPacket descartaría el segundo paquete y dejaría los extremos
                // cliente/servidor desincronizados.
                foreach (IInventory opened in player.InventoryManager.OpenedInventories)
                {
                    if (opened is InventoryBase openedBase
                        && string.Equals(openedBase.ClassName, "companiongear", StringComparison.OrdinalIgnoreCase)
                        && !ReferenceEquals(opened, inv))
                    {
                        player.SendMessage(GlobalConstants.GeneralChatGroup,
                            Lang.GetL(player.LanguageCode, "companionsmod:msg-gear-already-open"), EnumChatType.Notification);
                        return;
                    }
                }

                // Un duplicado de OpenGear no debe abrir dos veces el mismo inventario.
                if (!player.InventoryManager.OpenedInventories.Contains(inv))
                    player.InventoryManager.OpenInventory(inv);

                var tree = new TreeAttribute();
                inv.ToTreeAttributes(tree);
                serverChannel.SendPacket(new CompanionGearPacket { EntityId = entity.EntityId, Data = tree.ToBytes() }, player);
                return;
            }

            bool wasHired = behavior.IsHired;
            behavior.HandleAction(player, (CompanionAction)packet.Action, packet.Role, packet.Option,
                packet.Radius, packet.RecollectionCloseDefense);

            if ((CompanionAction)packet.Action == CompanionAction.Hire && !wasHired
                && behavior.IsHired && behavior.OwnerUid == player.PlayerUID
                && !CompanionAppearance.IsLocked(entity))
            {
                serverChannel.SendPacket(new CompanionAppearancePromptPacket { EntityId = entity.EntityId }, player);
            }
        }

        // ---- Asignar cofre / cama: el siguiente clic derecho del jugador ----
        public void BeginAssign(string playerUid, long entityId, int kind)
        {
            pending[playerUid] = new PendingAssign { EntityId = entityId, Kind = kind };
        }

        void OnDidUseBlock(IServerPlayer player, BlockSelection sel)
        {
            if (sel == null || !pending.TryGetValue(player.PlayerUID, out PendingAssign p)) return;

            Entity ent = sapi.World.GetEntityById(p.EntityId);
            var b = ent?.GetBehavior<EntityBehaviorCompanion>();
            if (b == null || b.OwnerUid != player.PlayerUID)
            {
                pending.Remove(player.PlayerUID);
                return;
            }

            string lang = player.LanguageCode;
            Block block = sapi.World.BlockAccessor.GetBlock(sel.Position);

            if (p.Kind == 0)
            {
                if (sapi.World.BlockAccessor.GetBlockEntity(sel.Position) is IBlockEntityContainer container
                    && container.Inventory != null)
                {
                    pending.Remove(player.PlayerUID);
                    if (CompanionGear.IsGroundStorage(container))
                    {
                        player.SendMessage(GlobalConstants.GeneralChatGroup,
                            Lang.GetL(lang, "companionsmod:msg-storage-ground-unsupported"), EnumChatType.Notification);
                        return;
                    }
                    b.SetStorage(sel.Position.Copy());
                    player.SendMessage(GlobalConstants.GeneralChatGroup,
                        Lang.GetL(lang, "companionsmod:msg-chest-set"), EnumChatType.Notification);
                }
            }
            else
            {
                if (IsBedBlock(sapi.World, sel.Position))
                {
                    bool assigned = TryAssignBed(b, sel.Position.Copy());
                    pending.Remove(player.PlayerUID);
                    string key = assigned ? "companionsmod:msg-bed-set" : "companionsmod:msg-bed-in-use";
                    player.SendMessage(GlobalConstants.GeneralChatGroup,
                        Lang.GetL(lang, key), EnumChatType.Notification);
                }
            }
        }

        // ================= Cliente =================
        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;
            clientChannel = api.Network.GetChannel(ChannelName);
            clientChannel.SetMessageHandler<CompanionGearPacket>(OnGearPacket);
            clientChannel.SetMessageHandler<CompanionTalkPacket>(OnTalkPacket);
            clientChannel.SetMessageHandler<CompanionAppearanceResultPacket>(OnAppearanceResult);
            clientChannel.SetMessageHandler<CompanionAppearancePromptPacket>(OnAppearancePromptPacket);
            clientChannel.SetMessageHandler<CompanionDressPacket>(OnDressPacket);
        }

        /// <summary>Sin contratar: ventana de contratación.</summary>
        public void OpenHireDialog(Entity entity)
        {
            if (capi == null) return;
            if (dialog != null && dialog.IsOpened()) return;
            dialog = new GuiCompanionDialog(capi, entity, clientChannel, null);
            dialog.TryOpen();
        }

        /// <summary>Abre el selector cosmético únicamente para el acompañante contratado por el jugador.</summary>
        public void OpenAppearanceDialog(Entity entity)
        {
            if (capi == null || clientChannel == null || entity == null || !entity.Alive) return;
            var behavior = entity.GetBehavior<EntityBehaviorCompanion>();
            if (behavior == null || !behavior.IsHired
                || behavior.OwnerUid != capi.World.Player?.PlayerUID
                || CompanionAppearance.IsLocked(entity)) return;
            if (pendingAppearanceDialogs.ContainsKey(entity.EntityId)) return;
            if (appearanceDialog != null && appearanceDialog.IsOpened()) return;

            appearanceDialog = new GuiCompanionAppearance(capi, entity, SendAppearanceRequest);
            appearanceDialog.TryOpen();
        }

        void OnAppearancePromptPacket(CompanionAppearancePromptPacket packet)
        {
            if (packet == null || packet.EntityId <= 0 || capi == null) return;
            // El atributo de propietario puede llegar un instante después del paquete
            // de apertura. Reintentar brevemente evita perder el popup por el orden de red.
            capi.Event.RegisterCallback(dt => TryOpenAppearancePrompt(packet.EntityId, 0), 180);
        }

        void TryOpenAppearancePrompt(long entityId, int attempt)
        {
            Entity target = capi?.World?.GetEntityById(entityId);
            var behavior = target?.GetBehavior<EntityBehaviorCompanion>();
            if (target != null && target.Alive && behavior != null && behavior.IsHired
                && behavior.OwnerUid == capi.World.Player?.PlayerUID)
            {
                if (!CompanionAppearance.IsLocked(target)) OpenAppearanceDialog(target);
                return;
            }
            if (attempt < 6)
                capi?.Event.RegisterCallback(dt => TryOpenAppearancePrompt(entityId, attempt + 1), 180);
        }

        void SendAppearanceRequest(GuiCompanionAppearance dialog, CompanionAppearancePacket packet)
        {
            if (dialog == null || packet == null || clientChannel == null) return;
            pendingAppearanceDialogs[packet.EntityId] = dialog;
            clientChannel.SendPacket(packet);
        }

        void OnAppearanceResult(CompanionAppearanceResultPacket packet)
        {
            if (packet == null) return;
            if (!pendingAppearanceDialogs.TryGetValue(packet.EntityId, out GuiCompanionAppearance appearance)) return;
            pendingAppearanceDialogs.Remove(packet.EntityId);
            appearance?.HandleServerResult(packet.Accepted);

            if (packet.Accepted)
            {
                Entity target = capi?.World?.GetEntityById(packet.EntityId);
                target?.WatchedAttributes?.SetBool(CompanionAppearance.LockedKey, true);
            }
        }

        /// <summary>Abre la ropa usando el inventario de vestimenta ya persistido en el NPC.</summary>
        public void RequestOpenDress(Entity entity)
        {
            if (capi == null || clientChannel == null || entity == null || !entity.Alive) return;
            if (dialog != null && dialog.IsOpened()) return;
            clientChannel.SendPacket(new CompanionActionPacket
            {
                EntityId = entity.EntityId,
                Action = (int)CompanionAction.OpenDress
            });
        }

        void OnDressPacket(CompanionDressPacket packet)
        {
            if (packet == null || capi == null) return;
            if (packet.Close)
            {
                if (clothingDialog != null && clothingDialog.CloseFromServer(packet.EntityId)) return;
                Entity closingEntity = capi.World.GetEntityById(packet.EntityId);
                InventoryBase closingInventory = closingEntity?.GetBehavior<EntityBehaviorContainer>()?.Inventory;
                IPlayerInventoryManager manager = capi.World.Player?.InventoryManager;
                if (closingInventory != null && manager != null && manager.OpenedInventories.Contains(closingInventory))
                    manager.CloseInventory(closingInventory);
                return;
            }

            Entity entity = capi.World.GetEntityById(packet.EntityId);
            var behavior = entity?.GetBehavior<EntityBehaviorCompanion>();
            if (entity == null || !entity.Alive || behavior == null || !behavior.IsHired
                || behavior.OwnerUid != capi.World.Player?.PlayerUID) return;
            if (dialog != null && dialog.IsOpened()) return;
            if (clothingDialog != null && clothingDialog.IsOpened()) return;

            InventoryBase inventory = entity.GetBehavior<EntityBehaviorContainer>()?.Inventory;
            if (inventory == null || inventory.Count < 12) return;
            clothingDialog = new GuiCompanionClothingDialog(capi, entity, inventory, RequestOpenGear);
            clothingDialog.TryOpen();
        }

        /// <summary>Contratado: pide al servidor el inventario; la ventana se abre al recibirlo.</summary>
        public void RequestOpenGear(Entity entity)
        {
            if (capi == null) return;
            if (dialog != null && dialog.IsOpened()) return;
            clientChannel.SendPacket(new CompanionActionPacket
            {
                EntityId = entity.EntityId,
                Action = (int)CompanionAction.OpenGear
            });
        }

        void OnTalkPacket(CompanionTalkPacket packet)
        {
            Entity entity = capi?.World?.GetEntityById(packet.EntityId);
            entity?.GetBehavior<EntityBehaviorCompanion>()?.PlayTalkClient(packet.TalkType);
        }

        void OnGearPacket(CompanionGearPacket packet)
        {
            if (packet.Close)
            {
                if (dialog != null && dialog.CloseFromServer(packet.EntityId)) return;
                IPlayerInventoryManager manager = capi?.World?.Player?.InventoryManager;
                if (manager == null) return;
                var opened = new List<IInventory>(manager.OpenedInventories);
                foreach (IInventory inventory in opened)
                {
                    if (inventory is InventoryBase baseInventory
                        && string.Equals(baseInventory.ClassName, "companiongear", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(baseInventory.InventoryID, "companiongear-" + packet.EntityId, StringComparison.Ordinal))
                        manager.CloseInventory(inventory); // El servidor ya cerró su extremo.
                }
                return;
            }

            Entity entity = capi?.World?.GetEntityById(packet.EntityId);
            if (entity == null || packet.Data == null) return;
            if (dialog != null && dialog.IsOpened()) return;

            InventoryGeneric inv = CompanionGear.Create(capi, packet.EntityId);
            TreeAttribute tree = TreeAttribute.CreateFromBytes(packet.Data);
            inv.FromTreeAttributes(tree);
            inv.ResolveBlocksOrItems();

            dialog = new GuiCompanionDialog(capi, entity, clientChannel, inv);
            dialog.TryOpen();
        }

        public override void Dispose()
        {
            harmony?.UnpatchAll("companionsmod.hostile-targeting");
            harmony = null;
            guardInterestReservations.Clear();
            guardInterestCooldowns.Clear();
            pendingAppearanceDialogs.Clear();
            appearanceDialog = null;
            clothingDialog = null;
            if (decisionLearning?.IsDirty == true) SaveDecisionLearning();
            base.Dispose();
        }
    }
}
