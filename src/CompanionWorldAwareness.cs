using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Globalization;
using System.Security.Cryptography;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Categorías semánticas de bloques y entidades que reconoce la memoria compartida.
    /// </summary>
    internal enum WorldAwarenessKind : byte
    {
        Unknown = 0,
        Air,
        Solid,
        GroundSupport,
        Water,
        Lava,
        Fence,
        FenceGate,
        Door,
        Trapdoor,
        Ladder,
        Stairs,
        Wall,
        Grass,
        Crop,      // reservado: ID persistido de versiones con el módulo agrícola
        Farmland,  // reservado: ID persistido de versiones con el módulo agrícola
        TreeTrunk,
        Leaves,
        Bush,
        Plant,
        CorpseBlock,
        OtherLiquid,
        // Se agregan al final para no cambiar los valores numéricos persistidos de 16al/16am.
        Ramp,
        FruitTreePart,
        // IDs heredados reservados: se conservan para leer snapshots antiguos sin renumerar el formato.
        LegacyReserved24,
        LegacyReserved25,
        LegacyReserved26,
        LegacyReserved27,
        // v4/v5 de memoria espacial: tipos nuevos al final para no desplazar IDs históricos.
        SaltWater = 28,
        GrassCover = 29
    }

    [Flags]
    internal enum WorldAwarenessFlags : byte
    {
        None = 0,
        SolidTop = 1,
        Liquid = 2,
        Hazard = 4,
        Interactive = 8,
        Climbable = 16,
        WorkTarget = 32,
        SurfaceConnector = 64,
        // v4 de memoria espacial: se reserva el bit alto para identificar bloques construidos.
        Constructed = 128
    }

    internal enum WorldAwarenessAccess : byte
    {
        Unknown = 0,
        Reachable,
        Unreachable
    }

    internal enum WorldAwarenessEntityKind : byte
    {
        Unknown = 0,
        Player,
        Companion,
        Hostile,
        Humanoid,
        Animal,
        Corpse,
        DeadCreature,
        ItemDrop,
        Other
    }

    internal struct WorldAwarenessCell
    {
        public WorldAwarenessKind Kind;
        public WorldAwarenessFlags Flags;
        public long LastObservedMs;
        public bool IsVerified;
    }

    internal struct WorldAwarenessObject
    {
        public int X;
        public int Y;
        public int Z;
        public int BlockId;
        public WorldAwarenessKind Kind;
        public WorldAwarenessAccess Access;
        public long LastObservedMs;
        public bool IsVerified;
    }

    internal struct WorldAwarenessEntity
    {
        public long EntityId;
        public int X;
        public int Y;
        public int Z;
        public string Code;
        public WorldAwarenessEntityKind Kind;
        public bool Alive;
        public long LastObservedMs;
        public bool IsVerified;
    }

    /// <summary>
    /// Memoria espacial por compañero. Guarda una representación vertical compacta por
    /// columna X/Z, distingue chunks cargados de zonas desconocidas y conserva objetivos
    /// semánticos para que las profesiones puedan consultarlos en fases posteriores.
    /// </summary>
    internal sealed class CompanionWorldAwareness
    {
        const int ChunkSize = 32;
        const int DefaultRadius = 50;
        const int RecenterDistance = 18;
        const long FullRefreshMs = 120000;
        const long PersistentSaveIntervalMs = 120000;
        const int DefaultChunkSectionsPerTick = 8;
        // Las secciones que se consultaron mientras su chunk estaba descargado se revisitan
        // dentro del mismo motor. El sondeo es acotado para no competir con el barrido principal.
        const int PendingChunkSectionChecksPerTick = 32;
        const int PendingChunkSectionLoadsPerTick = 1;
        const double DefaultBudgetMs = 1.25;
        const int PersistenceMagic = 0x4357414D; // "CWAM"
        const int PersistenceVersion = 5;
        const int PreviousPersistenceVersion = 4;
        const int LegacyPersistenceVersion = 3;
        const string LegacyPersistenceKey = "companionsmod:worldAwareness:v1";
        const string PersistenceManifestKey = "companionsmod:worldAwareness:v2:manifest";
        const string PersistencePartPrefix = "companionsmod:worldAwareness:v2:part:";
        // Vintage Story ByteArrayAttribute escribe la longitud como UInt16, pero la lee
        // como Int16. Cada SetBytes debe permanecer por debajo de 32768 bytes.
        const int PersistentPartBytes = 24 * 1024;
        const int MaxPersistentSections = 100000;
        const int MaxPersistentObjects = 50000;
        const int MaxPersistentEntityHints = 512;
        const int MaxPersistentBytes = 2 * 1024 * 1024;
        const int MaxPersistentParts = (MaxPersistentBytes + PersistentPartBytes - 1) / PersistentPartBytes;

        sealed class ColumnMemory
        {
            public readonly byte[] Kinds;
            public readonly byte[] Flags;
            public readonly long[] ChunkObservedMs;
            // 0 = desconocido, 1 = observado en esta sesión, 2 = memoria persistida no verificada.
            public readonly byte[] ChunkKnowledge;
            public readonly List<int> ObjectY = new List<int>();
            public readonly Dictionary<int, (int blockId, WorldAwarenessAccess access)> PreservedAccessByY =
                new Dictionary<int, (int blockId, WorldAwarenessAccess access)>();

            public ColumnMemory(int mapHeight)
            {
                Kinds = new byte[mapHeight];
                Flags = new byte[mapHeight];
                ChunkObservedMs = new long[(mapHeight + ChunkSize - 1) / ChunkSize];
                ChunkKnowledge = new byte[(mapHeight + ChunkSize - 1) / ChunkSize];
            }
        }

        struct ScanColumn
        {
            public int X;
            public int Z;
            public double DistanceSquared;
        }

        readonly Dictionary<(int x, int z), ColumnMemory> columns =
            new Dictionary<(int x, int z), ColumnMemory>();
        readonly Dictionary<(int x, int y, int z), WorldAwarenessObject> objects =
            new Dictionary<(int x, int y, int z), WorldAwarenessObject>();
        readonly Dictionary<long, WorldAwarenessEntity> nearbyEntities =
            new Dictionary<long, WorldAwarenessEntity>();
        readonly List<WorldAwarenessEntity> persistedEntityHints = new List<WorldAwarenessEntity>();
        readonly List<ScanColumn> scanColumns = new List<ScanColumn>();
        readonly List<int> scanChunkOrder = new List<int>();
        // Cola interna del propio motor World Awareness: no crea otro scanner ni otro mapa.
        // Conserva las secciones cuyo chunk no estaba cargado cuando pasó el barrido principal.
        readonly Queue<(int x, int z, int section)> pendingUnloadedSections =
            new Queue<(int x, int z, int section)>();
        readonly HashSet<(int x, int z, int section)> pendingUnloadedSectionSet =
            new HashSet<(int x, int z, int section)>();

        int centerX, centerY, centerZ, centerDimension, radius, mapHeight, scanCursor, scanChunkCursor;
        int pendingCenterX, pendingCenterY, pendingCenterZ, pendingDimension;
        long lastScanCompletedMs;
        long lastEntityScanMs;
        long lastPersistentSaveMs;
        bool initialized, scanActive, pendingRecenter;
        bool persistentLoaded, persistentDirty, restoredNeedsRefresh;

        public int Radius => radius;
        public int CenterX => centerX;
        public int CenterY => centerY;
        public int CenterZ => centerZ;
        public int KnownColumnCount => columns.Count;
        public int KnownObjectCount => objects.Count;
        public int KnownLiveEntityCount => nearbyEntities.Count;
        public int KnownChunkSectionCount
        {
            get
            {
                int count = 0;
                foreach (ColumnMemory column in columns.Values)
                    for (int i = 0; i < column.ChunkObservedMs.Length; i++)
                        if (column.ChunkKnowledge[i] != 0) count++;
                return count;
            }
        }
        public bool ScanComplete => initialized && !scanActive && scanColumns.Count > 0;
        public int PendingUnloadedSectionCount => pendingUnloadedSectionSet.Count;
        public int LastPendingSectionRefreshCount { get; private set; }

        public float ScanProgress
        {
            get
            {
                if (scanColumns.Count == 0 || scanChunkOrder.Count == 0) return 0f;
                double total = (double)scanColumns.Count * scanChunkOrder.Count;
                double completed = (double)scanCursor * scanChunkOrder.Count + scanChunkCursor;
                return (float)Math.Min(1.0, completed / total);
            }
        }

        /// <summary>
        /// Reinicia inmediatamente el barrido espacial desde la posición actual del compañero.
        /// Se usa al finalizar un viaje como pasajero: no conviene terminar primero un barrido
        /// largo de la zona anterior porque los trabajos locales quedarían esperando memoria
        /// que ya no corresponde al lugar donde está el NPC.
        /// </summary>
        public bool RecenterImmediately(IBlockAccessor blockAccessor, BlockPos origin, int dimension,
            int requestedRadius = DefaultRadius, bool force = false)
        {
            if (blockAccessor == null || origin == null) return false;

            int safeRadius = Math.Max(1, Math.Min(DefaultRadius, requestedRadius));
            int safeHeight = Math.Max(1, blockAccessor.MapSizeY);
            bool dimensionsChanged = initialized && (dimension != centerDimension || safeHeight != mapHeight);
            bool moved = initialized && (DistanceSquaredXZ(origin.X, origin.Z, centerX, centerZ)
                >= RecenterDistance * RecenterDistance || Math.Abs(origin.Y - centerY) >= 12);
            bool settingsChanged = initialized && (safeRadius != radius || safeHeight != mapHeight);

            // Si el viaje fue corto y seguimos dentro del centro vigente, no interrumpimos
            // un barrido útil ni obligamos a reconstruir una zona que ya está cubierta.
            if (initialized && !dimensionsChanged && !moved && !settingsChanged && !force) return false;
            if (dimensionsChanged) Clear();

            pendingRecenter = false;
            BeginScan(origin.X, origin.Y, origin.Z, dimension, safeRadius, safeHeight);
            restoredNeedsRefresh = false;
            return true;
        }

        /// <summary>
        /// Mantiene un barrido incremental del radio alrededor del compañero. Solo lee chunks
        /// ya cargados; un chunk no cargado permanece desconocido y jamás se interpreta como aire.
        /// </summary>
        public void Tick(IBlockAccessor blockAccessor, BlockPos origin, int dimension, long nowMs,
            int requestedRadius = DefaultRadius,
            int maxChunkSectionsPerTick = DefaultChunkSectionsPerTick,
            double budgetMs = DefaultBudgetMs)
        {
            if (blockAccessor == null || origin == null) return;

            int safeRadius = Math.Max(1, Math.Min(DefaultRadius, requestedRadius));
            int safeHeight = Math.Max(1, blockAccessor.MapSizeY);
            if (initialized && (dimension != centerDimension || safeHeight != mapHeight)) Clear();
            bool firstScan = !initialized || safeHeight != mapHeight || safeRadius != radius || dimension != centerDimension;
            bool moved = initialized && (DistanceSquaredXZ(origin.X, origin.Z, centerX, centerZ)
                >= RecenterDistance * RecenterDistance || Math.Abs(origin.Y - centerY) >= 12);
            bool refreshDue = initialized && !scanActive
                && (restoredNeedsRefresh || nowMs - lastScanCompletedMs >= FullRefreshMs);

            if (firstScan || refreshDue)
            {
                pendingRecenter = false;
                BeginScan(origin.X, origin.Y, origin.Z, dimension, safeRadius, safeHeight);
                restoredNeedsRefresh = false;
            }
            else if (moved)
            {
                // No reiniciar una exploración grande cada vez que el NPC se desplaza.
                // Se termina el barrido actual y luego se programa el nuevo centro.
                pendingRecenter = true;
                pendingCenterX = origin.X;
                pendingCenterY = origin.Y;
                pendingCenterZ = origin.Z;
                pendingDimension = dimension;
                if (!scanActive)
                {
                    pendingRecenter = false;
                    BeginScan(origin.X, origin.Y, origin.Z, dimension, safeRadius, safeHeight);
                }
            }

            LastPendingSectionRefreshCount = 0;
            long started = Stopwatch.GetTimestamp();
            int processedSections = 0;
            int maxSections = Math.Max(1, Math.Min(64, maxChunkSectionsPerTick));
            double safeBudget = Math.Max(0.25, Math.Min(4.0, budgetMs));

            // Primero avanza el barrido normal si hay uno activo. Las secciones que no
            // estaban cargadas quedan registradas para revalidación incremental posterior.
            while (scanActive && scanColumns.Count > 0
                && scanCursor < scanColumns.Count && processedSections < maxSections)
            {
                ScanColumn column = scanColumns[scanCursor];
                int chunkIndex = scanChunkOrder[scanChunkCursor];
                ScanOneChunkSection(blockAccessor, column.X, column.Z, chunkIndex, nowMs);
                processedSections++;

                scanChunkCursor++;
                if (scanChunkCursor >= scanChunkOrder.Count)
                {
                    scanChunkCursor = 0;
                    scanCursor++;
                }

                double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs >= safeBudget) break;
            }

            // No depende de que el barrido principal siga activo: un chunk puede cargarse minutos después de que
            // el cursor principal ya haya pasado por su sección. El mismo motor lo vuelve
            // a leer, con límites por tick, sin esperar a salir y entrar al mundo.
            LastPendingSectionRefreshCount = ProcessPendingUnloadedSections(blockAccessor, nowMs,
                PendingChunkSectionChecksPerTick, PendingChunkSectionLoadsPerTick);

            if (scanActive && scanCursor >= scanColumns.Count)
            {
                scanActive = false;
                lastScanCompletedMs = nowMs;
                if (pendingRecenter)
                {
                    int nextX = pendingCenterX;
                    int nextY = pendingCenterY;
                    int nextZ = pendingCenterZ;
                    int nextDimension = pendingDimension;
                    pendingRecenter = false;
                    BeginScan(nextX, nextY, nextZ, nextDimension, radius, mapHeight);
                }
            }
        }

        void BeginScan(int x, int y, int z, int dimension, int scanRadius, int height)
        {
            centerX = x;
            centerY = y;
            centerZ = z;
            centerDimension = dimension;
            radius = scanRadius;
            mapHeight = height;
            scanCursor = 0;
            scanChunkCursor = 0;
            scanColumns.Clear();
            scanChunkOrder.Clear();

            int chunkCount = (mapHeight + ChunkSize - 1) / ChunkSize;
            for (int chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
                scanChunkOrder.Add(chunkIndex);
            scanChunkOrder.Sort((a, b) =>
            {
                int ay = a * ChunkSize + ChunkSize / 2;
                int by = b * ChunkSize + ChunkSize / 2;
                return Math.Abs(ay - centerY).CompareTo(Math.Abs(by - centerY));
            });

            int radiusSquared = radius * radius;
            for (int dx = -radius; dx <= radius; dx++)
            for (int dz = -radius; dz <= radius; dz++)
            {
                int distanceSquared = dx * dx + dz * dz;
                if (distanceSquared > radiusSquared) continue;
                scanColumns.Add(new ScanColumn
                {
                    X = centerX + dx,
                    Z = centerZ + dz,
                    DistanceSquared = distanceSquared
                });
            }

            scanColumns.Sort((a, b) => a.DistanceSquared.CompareTo(b.DistanceSquared));
            PruneOutsideRadius();
            initialized = true;
            scanActive = true;
        }

        void ScanOneChunkSection(IBlockAccessor blockAccessor, int x, int z, int chunkIndex, long nowMs)
        {
            var key = (x, z);
            if (!columns.TryGetValue(key, out ColumnMemory memory) || memory.Kinds.Length != mapHeight)
            {
                memory = new ColumnMemory(mapHeight);
                columns[key] = memory;
            }

            int chunkMinY = chunkIndex * ChunkSize;
            if (chunkMinY >= mapHeight) return;
            int chunkMaxY = Math.Min(mapHeight, chunkMinY + ChunkSize);
            int sectionLength = chunkMaxY - chunkMinY;

            BlockPos pos = new BlockPos(x, chunkMinY, z, centerDimension);
            // Una sección no cargada no equivale a aire. Conservamos su último mapa como
            // memoria histórica y solo cambiamos su estado a "no verificado".
            if (blockAccessor.GetChunkAtBlockPos(pos) == null)
            {
                // Un chunk ausente NO es una observación terminada. Mantener timestamp cero
                // impide que los trabajos lo confundan con una columna ya verificada.
                memory.ChunkKnowledge[chunkIndex] = 2;
                memory.ChunkObservedMs[chunkIndex] = 0;
                QueueUnloadedSection(x, z, chunkIndex);
                persistentDirty = true;
                if (memory.ObjectY.Count > 0)
                {
                    for (int i = memory.ObjectY.Count - 1; i >= 0; i--)
                    {
                        int oldY = memory.ObjectY[i];
                        if (oldY < chunkMinY || oldY >= chunkMaxY) continue;
                        var oldKey = (x, oldY, z);
                        if (objects.TryGetValue(oldKey, out WorldAwarenessObject staleObject))
                        {
                            staleObject.Access = WorldAwarenessAccess.Unknown;
                            staleObject.IsVerified = false;
                            objects[oldKey] = staleObject;
                        }
                    }
                    persistentDirty = true;
                }
                return;
            }

            Array.Clear(memory.Kinds, chunkMinY, sectionLength);
            Array.Clear(memory.Flags, chunkMinY, sectionLength);
            memory.ChunkObservedMs[chunkIndex] = 0;
            memory.PreservedAccessByY.Clear();

            // Retira solo los objetos de esta sección y conserva su evaluación de acceso
            // si el mismo bloque sigue presente después del refresco.
            for (int i = memory.ObjectY.Count - 1; i >= 0; i--)
            {
                int oldY = memory.ObjectY[i];
                if (oldY < chunkMinY || oldY >= chunkMaxY) continue;
                var oldKey = (x, oldY, z);
                if (objects.TryGetValue(oldKey, out WorldAwarenessObject oldObject))
                    memory.PreservedAccessByY[oldY] = (oldObject.BlockId, oldObject.Access);
                objects.Remove(oldKey);
                memory.ObjectY.RemoveAt(i);
            }

            for (int y = chunkMinY; y < chunkMaxY; y++)
            {
                pos.Set(x, y, z);
                Block block = blockAccessor.GetBlock(pos);
                // El agua vive en la capa Fluid cuando la capa sólida es aire. La
                // percepción debe reconocer fuentes de agua sin convertir todo el
                // volumen líquido en miles de entradas persistentes.
                if (block == null || block.Id == 0)
                {
                    Block fluid = blockAccessor.GetBlock(pos, BlockLayersAccess.Fluid);
                    if (fluid != null && fluid.IsLiquid()) block = fluid;
                }
                WorldAwarenessKind kind = Classify(block);
                WorldAwarenessFlags flags = ClassifyFlags(block, kind);
                memory.Kinds[y] = (byte)kind;
                memory.Flags[y] = (byte)flags;

                bool rememberObject = IsRememberedObject(kind);
                // Solo persistimos fuentes de agua dulce. El agua corriente y la salada
                // siguen clasificadas en el mapa, pero no llenan la lista de objetos.
                if (kind == WorldAwarenessKind.Water)
                    rememberObject = block.LiquidCode == "water" && block.LiquidLevel >= 7;
                if (rememberObject)
                {
                    WorldAwarenessAccess previousAccess = WorldAwarenessAccess.Unknown;
                    if (memory.PreservedAccessByY.TryGetValue(y, out var remembered)
                        && remembered.blockId == block.Id)
                        previousAccess = remembered.access;

                    objects[(x, y, z)] = new WorldAwarenessObject
                    {
                        X = x,
                        Y = y,
                        Z = z,
                        BlockId = block.Id,
                        Kind = kind,
                        Access = previousAccess,
                        LastObservedMs = nowMs,
                        IsVerified = true
                    };
                    memory.ObjectY.Add(y);
                }
            }

            memory.PreservedAccessByY.Clear();
            memory.ChunkObservedMs[chunkIndex] = Math.Max(1L, nowMs);
            memory.ChunkKnowledge[chunkIndex] = 1;
            persistentDirty = true;
        }

        static WorldAwarenessKind Classify(Block block)
        {
            if (block == null) return WorldAwarenessKind.Unknown;
            if (block.Id == 0) return WorldAwarenessKind.Air;

            string path = (block.Code?.Path ?? string.Empty).ToLowerInvariant();
            bool liquid = block.IsLiquid();
            if (liquid)
            {
                string liquidCode = (block.LiquidCode ?? string.Empty).ToLowerInvariant();
                if (path.Contains("lava") || liquidCode.Contains("lava")) return WorldAwarenessKind.Lava;
                if (path.Contains("saltwater") || path.Contains("seawater")
                    || liquidCode.Contains("salt")) return WorldAwarenessKind.SaltWater;
                if (path.Contains("water") || liquidCode == "water") return WorldAwarenessKind.Water;
                return WorldAwarenessKind.OtherLiquid;
            }

            if (path.Contains("fencegate") || path.Contains("fence-gate") || path.Contains("gate"))
                return WorldAwarenessKind.FenceGate;
            if (path.Contains("fence")) return WorldAwarenessKind.Fence;
            if (path.Contains("trapdoor")) return WorldAwarenessKind.Trapdoor;
            if (path.Contains("ladder")) return WorldAwarenessKind.Ladder;
            if (path.Contains("door")) return WorldAwarenessKind.Door;
            if (path.Contains("stair")) return WorldAwarenessKind.Stairs;
            if (path.Contains("ramp") || path.Contains("slope")) return WorldAwarenessKind.Ramp;
            if (path.Contains("wall")) return WorldAwarenessKind.Wall;
            if (path.Contains("corpse")) return WorldAwarenessKind.CorpseBlock;

            if (IsCuttableGrass(block)) return WorldAwarenessKind.Grass;
            if (path.Contains("grass") || path.Contains("turf") || path.Contains("sod")
                || path.Contains("meadow")) return WorldAwarenessKind.GrassCover;
            // Los bloques de ramas/hojas de los árboles frutales tienen BE propio y
            // algunos no contienen "leaves", "log" ni "trunk" en su código.
            if (block is BlockFruitTreePart) return WorldAwarenessKind.FruitTreePart;
            if (path.Contains("leaves")) return WorldAwarenessKind.Leaves;
            if (path.Contains("bush") || path.Contains("shrub")) return WorldAwarenessKind.Bush;
            if (path.Contains("log") || path.Contains("trunk")) return WorldAwarenessKind.TreeTrunk;
            if (block.BlockMaterial == EnumBlockMaterial.Plant) return WorldAwarenessKind.Plant;

            if (HasSolidTop(block)) return WorldAwarenessKind.GroundSupport;
            return WorldAwarenessKind.Solid;
        }

        static WorldAwarenessFlags ClassifyFlags(Block block, WorldAwarenessKind kind)
        {
            WorldAwarenessFlags flags = WorldAwarenessFlags.None;
            if (block != null && HasSolidTop(block)) flags |= WorldAwarenessFlags.SolidTop;
            if (kind == WorldAwarenessKind.Water || kind == WorldAwarenessKind.SaltWater
                || kind == WorldAwarenessKind.Lava || kind == WorldAwarenessKind.OtherLiquid)
                flags |= WorldAwarenessFlags.Liquid;
            if (kind == WorldAwarenessKind.Lava) flags |= WorldAwarenessFlags.Hazard;
            if (kind == WorldAwarenessKind.Door || kind == WorldAwarenessKind.FenceGate || kind == WorldAwarenessKind.Trapdoor)
                flags |= WorldAwarenessFlags.Interactive;
            if (kind == WorldAwarenessKind.Ladder || kind == WorldAwarenessKind.Stairs || kind == WorldAwarenessKind.Ramp
                || kind == WorldAwarenessKind.Trapdoor)
                flags |= WorldAwarenessFlags.Climbable | WorldAwarenessFlags.SurfaceConnector;
            if (kind == WorldAwarenessKind.Grass
                || kind == WorldAwarenessKind.TreeTrunk || kind == WorldAwarenessKind.Bush
                || kind == WorldAwarenessKind.FruitTreePart)
                flags |= WorldAwarenessFlags.WorkTarget;
            if (IsLikelyConstructedBlock(block, kind))
                flags |= WorldAwarenessFlags.Constructed;
            return flags;
        }

        static bool IsLikelyConstructedBlock(Block block, WorldAwarenessKind kind)
        {
            if (block == null) return false;
            if (kind == WorldAwarenessKind.Fence || kind == WorldAwarenessKind.FenceGate
                || kind == WorldAwarenessKind.Door || kind == WorldAwarenessKind.Trapdoor
                || kind == WorldAwarenessKind.Ladder || kind == WorldAwarenessKind.Stairs
                || kind == WorldAwarenessKind.Ramp || kind == WorldAwarenessKind.Wall)
                return true;

            string path = (block.Code?.Path ?? string.Empty).ToLowerInvariant();
            // Pistas conservadoras de bloques manufacturados. La roca natural y la tierra
            // normal no se consideran construcción solo por ser sólidas.
            return path.Contains("brick") || path.Contains("plank") || path.Contains("board")
                || path.Contains("roof") || path.Contains("beam") || path.Contains("pillar")
                || path.Contains("glass") || path.Contains("tile") || path.Contains("slab")
                || path.Contains("cobble") || path.Contains("paving") || path.Contains("crate")
                || path.Contains("chest") || path.Contains("barrel") || path.Contains("masonry")
                || path.Contains("stonepath") || path.Contains("wooden-fence")
                || path.Contains("plaster") || path.Contains("stonebrick")
                || path.Contains("workbench") || path.Contains("anvil") || path.Contains("oven")
                || path.Contains("kiln") || path.Contains("shelf") || path.Contains("table")
                || path.Contains("chair") || path.Contains("bridge") || path.Contains("scaffold")
                || path.Contains("pathway") || path.Contains("metalblock")
                || path.Contains("metalplate") || path.Contains("metal-bar")
                || path.Contains("wooden") || path.Contains("floor") || path.Contains("ceiling")
                || path.Contains("foundation") || path.Contains("window")
                || path.Contains("furniture") || path.Contains("counter")
                || path.Contains("furnace") || path.Contains("bloomery")
                || path.Contains("smelter") || path.Contains("quern")
                || path.Contains("lantern") || path.Contains("torchholder")
                || path == "road" || path.StartsWith("road-", StringComparison.Ordinal)
                || path.StartsWith("road_", StringComparison.Ordinal);
        }

        static bool HasSolidTop(Block block)
        {
            return block?.SideSolid != null && block.SideSolid[BlockFacing.UP.Index];
        }

        internal static bool TryGetTallGrassVariant(Block block, out string variantKey, out string state)
        {
            variantKey = null;
            state = null;
            if (block?.Code == null || block.Variant == null
                || block.BlockMaterial != EnumBlockMaterial.Plant) return false;
            foreach (KeyValuePair<string, string> variant in block.Variant)
            {
                if (!string.Equals(variant.Key, "tallgrass", StringComparison.OrdinalIgnoreCase)) continue;
                variantKey = variant.Key;
                state = variant.Value;
                return !string.IsNullOrEmpty(state);
            }
            return false;
        }

        internal static bool IsCuttableGrass(Block block)
        {
            return TryGetTallGrassVariant(block, out _, out string state)
                && !state.Equals("eaten", StringComparison.OrdinalIgnoreCase);
        }






        static bool IsRememberedObject(WorldAwarenessKind kind)
        {
            switch (kind)
            {
                case WorldAwarenessKind.Grass:
                case WorldAwarenessKind.TreeTrunk:
                case WorldAwarenessKind.Leaves:
                case WorldAwarenessKind.Bush:
                case WorldAwarenessKind.FruitTreePart:
                case WorldAwarenessKind.Fence:
                case WorldAwarenessKind.FenceGate:
                case WorldAwarenessKind.Door:
                case WorldAwarenessKind.Trapdoor:
                case WorldAwarenessKind.Ladder:
                case WorldAwarenessKind.Stairs:
                case WorldAwarenessKind.Ramp:
                case WorldAwarenessKind.Wall:
                case WorldAwarenessKind.Water:
                case WorldAwarenessKind.Lava:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Actualiza el registro de entidades cercanas. Los recuerdos persistidos se conservan
        /// únicamente como pistas no verificadas; nunca se devuelven como entidades activas.
        /// </summary>
        public void ScanEntities(IWorldAccessor world, Vec3d center, long ownEntityId,
            int requestedRadius, long nowMs)
        {
            if (world == null || center == null) return;
            int safeRadius = Math.Max(1, Math.Min(DefaultRadius, requestedRadius));
            Entity[] found = world.GetEntitiesAround(center, safeRadius, safeRadius);
            nearbyEntities.Clear();

            // Si una región se ha vuelto a observar y una entidad histórica ya no aparece,
            // retiramos su pista antigua dentro de esa región.
            int centerX = (int)Math.Floor(center.X);
            int centerY = (int)Math.Floor(center.Y);
            int centerZ = (int)Math.Floor(center.Z);
            persistedEntityHints.RemoveAll(hint =>
            {
                long dx = (long)hint.X - centerX;
                int dy = hint.Y - centerY;
                long dz = (long)hint.Z - centerZ;
                if (dx * dx + dz * dz > (long)safeRadius * safeRadius || Math.Abs(dy) > safeRadius) return false;
                // Solo olvidamos una pista cuando el chunk de esa posición está cargado y
                // la consulta actual pudo comprobar que ya no hay una entidad allí.
                BlockPos hintPos = new BlockPos(hint.X, hint.Y, hint.Z, centerDimension);
                return world.BlockAccessor.GetChunkAtBlockPos(hintPos) != null;
            });

            if (found != null)
            {
                foreach (Entity candidate in found)
                {
                    if (candidate == null || candidate.EntityId == ownEntityId || candidate.Code == null) continue;
                    WorldAwarenessEntityKind kind = ClassifyEntity(candidate);
                    if (kind == WorldAwarenessEntityKind.Unknown) continue;

                    nearbyEntities[candidate.EntityId] = new WorldAwarenessEntity
                    {
                        EntityId = candidate.EntityId,
                        X = (int)Math.Floor(candidate.Pos.X),
                        Y = (int)Math.Floor(candidate.Pos.Y),
                        Z = (int)Math.Floor(candidate.Pos.Z),
                        Code = candidate.Code.ToString(),
                        Kind = kind,
                        Alive = candidate.Alive,
                        LastObservedMs = nowMs,
                        IsVerified = true
                    };
                }
            }

            lastEntityScanMs = nowMs;
            persistentDirty = true;
        }

        internal static WorldAwarenessEntityKind ClassifyEntity(Entity candidate)
        {
            if (candidate == null || candidate.Code == null) return WorldAwarenessEntityKind.Unknown;
            if (candidate is EntityPlayer) return WorldAwarenessEntityKind.Player;
            if (candidate is EntityItem) return WorldAwarenessEntityKind.ItemDrop;
            if (candidate.GetBehavior<EntityBehaviorCompanion>() != null) return WorldAwarenessEntityKind.Companion;

            string path = candidate.Code.Path ?? string.Empty;
            if (!candidate.Alive)
            {
                if (candidate.IsCreature && HasHarvestableBehavior(candidate)) return WorldAwarenessEntityKind.Corpse;
                return candidate.IsCreature ? WorldAwarenessEntityKind.DeadCreature : WorldAwarenessEntityKind.Other;
            }

            if (CompanionHostiles.IsHostileCode(candidate.Code))
                return WorldAwarenessEntityKind.Hostile;

            if (path.IndexOf("trader", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("villager", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("humanoid", StringComparison.OrdinalIgnoreCase) >= 0
                || candidate is EntityAgent && !candidate.IsCreature)
                return WorldAwarenessEntityKind.Humanoid;

            if (candidate.IsCreature) return WorldAwarenessEntityKind.Animal;
            return WorldAwarenessEntityKind.Other;
        }

        static bool HasHarvestableBehavior(Entity candidate)
        {
            try
            {
                JsonObject[] behaviors = candidate.Properties?.Server?.BehaviorsAsJsonObj;
                if (behaviors == null) return false;
                for (int i = 0; i < behaviors.Length; i++)
                    if (behaviors[i] != null
                        && string.Equals(behaviors[i]["code"].AsString(), "harvestable", StringComparison.OrdinalIgnoreCase))
                        return true;
            }
            catch { }
            return false;
        }

        public IEnumerable<WorldAwarenessEntity> GetLiveEntities()
        {
            return nearbyEntities.Values;
        }

        /// <summary>
        /// Restaura el mapa desde partes pequeñas de atributos persistentes. Cada parte
        /// permanece por debajo del límite firmado de ByteArrayAttribute de Vintage Story.
        /// Todo dato restaurado queda sin verificar hasta que el chunk correspondiente vuelva a leerse.
        /// </summary>
        public bool LoadPersistent(ITreeAttribute attributes)
        {
            if (persistentLoaded) return false;
            persistentLoaded = true;
            if (attributes == null) return false;

            string manifest = attributes.GetString(PersistenceManifestKey, null);
            if (string.IsNullOrWhiteSpace(manifest))
            {
                // Si quedó un snapshot antiguo (formato v1 en un único byte[]) y la entidad
                // pudo cargarse, lo retiramos sin intentar deserializarlo. Ese formato no era
                // seguro para snapshots grandes.
                if (attributes.HasAttribute(LegacyPersistenceKey))
                    attributes.RemoveAttribute(LegacyPersistenceKey);
                return false;
            }

            try
            {
                if (!TryParsePersistenceManifest(manifest, out int manifestVersion,
                    out string generation, out int partCount, out int payloadLength, out string expectedHash))
                    throw new InvalidDataException("Manifiesto de memoria espacial inválido");

                byte[] payload = new byte[payloadLength];
                int offset = 0;
                for (int i = 0; i < partCount; i++)
                {
                    string partKey = GetPersistencePartKey(generation, i);
                    byte[] part = attributes.GetBytes(partKey);
                    int expectedLength = Math.Min(PersistentPartBytes, payloadLength - offset);
                    if (part == null || part.Length != expectedLength || part.Length >= 32768)
                        throw new InvalidDataException("Parte de memoria espacial ausente o con tamaño inválido");
                    Buffer.BlockCopy(part, 0, payload, offset, part.Length);
                    offset += part.Length;
                }
                if (offset != payloadLength)
                    throw new InvalidDataException("Snapshot de memoria espacial incompleto");
                if (!string.Equals(ComputePayloadHash(payload), expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Checksum del snapshot espacial incorrecto");

                using (var input = new MemoryStream(payload, false))
                using (var decompressor = new DeflateStream(input, CompressionMode.Decompress))
                using (var reader = new BinaryReader(decompressor, Encoding.UTF8, false))
                {
                    if (reader.ReadInt32() != PersistenceMagic)
                        throw new InvalidDataException("Cabecera de memoria espacial no compatible");
                    int snapshotVersion = reader.ReadInt32();
                    if ((snapshotVersion != PersistenceVersion && snapshotVersion != PreviousPersistenceVersion
                        && snapshotVersion != LegacyPersistenceVersion)
                        || snapshotVersion != manifestVersion)
                        throw new InvalidDataException("Versión de memoria espacial no compatible");
                    bool extendedSemantics = snapshotVersion >= PreviousPersistenceVersion;
                    bool newestSemantics = snapshotVersion >= PersistenceVersion;

                    int savedCenterX = reader.ReadInt32();
                    int savedCenterY = reader.ReadInt32();
                    int savedCenterZ = reader.ReadInt32();
                    int savedDimension = reader.ReadInt32();
                    int savedRadius = reader.ReadInt32();
                    int savedHeight = reader.ReadInt32();
                    if (savedRadius < 1 || savedRadius > DefaultRadius || savedHeight < 1 || savedHeight > 65536)
                        throw new InvalidDataException("Cabecera de memoria espacial inválida");

                    centerX = savedCenterX;
                    centerY = savedCenterY;
                    centerZ = savedCenterZ;
                    centerDimension = savedDimension;
                    radius = savedRadius;
                    mapHeight = savedHeight;

                    int sectionCount = reader.ReadInt32();
                    if (sectionCount < 0 || sectionCount > MaxPersistentSections)
                        throw new InvalidDataException("Cantidad de secciones persistidas inválida");
                    for (int i = 0; i < sectionCount; i++)
                    {
                        int x = reader.ReadInt32();
                        int z = reader.ReadInt32();
                        int section = reader.ReadInt32();
                        if (section < 0 || section >= (mapHeight + ChunkSize - 1) / ChunkSize)
                            throw new InvalidDataException("Índice de sección persistida inválido");
                        long dx = (long)x - centerX;
                        long dz = (long)z - centerZ;
                        long savedRadiusSquared = (long)(radius + 6) * (radius + 6);
                        if (dx * dx + dz * dz > savedRadiusSquared)
                            throw new InvalidDataException("Columna persistida fuera del radio guardado");
                        int minY = section * ChunkSize;
                        int length = Math.Min(ChunkSize, mapHeight - minY);
                        ColumnMemory memory = GetOrCreateColumn(x, z);

                        int runCount = reader.ReadByte();
                        int filled = 0;
                        for (int run = 0; run < runCount; run++)
                        {
                            int runLength = reader.ReadByte();
                            byte kind = reader.ReadByte();
                            byte flags = reader.ReadByte();
                            byte maxKind = newestSemantics ? (byte)WorldAwarenessKind.GrassCover
                                : extendedSemantics ? (byte)WorldAwarenessKind.SaltWater
                                : (byte)WorldAwarenessKind.LegacyReserved27;
                            if (runLength <= 0 || filled + runLength > length
                                || kind > maxKind || (!extendedSemantics && (flags & 0x80) != 0))
                                throw new InvalidDataException("Secuencia RLE de terreno inválida");
                            // Los valores Crop/Farmland quedan reservados para no
                            // renumerar snapshots antiguos; ya no se restauran como datos
                            // agrícolas activos en el mapa compartido.
                            bool oldCropKind = kind == (byte)WorldAwarenessKind.Crop;
                            bool retiredMineralKind = kind >= (byte)WorldAwarenessKind.LegacyReserved24
                                && kind <= (byte)WorldAwarenessKind.LegacyReserved27;
                            byte restoredKind = oldCropKind ? (byte)WorldAwarenessKind.Plant
                                : kind == (byte)WorldAwarenessKind.Farmland
                                    ? (byte)WorldAwarenessKind.GroundSupport : kind;
                            // Los snapshots antiguos pueden conservar WorkTarget para
                            // recursos retirados. Mantener el byte de Kind reservado evita
                            // renumerar el formato, pero borrar la marca impide que reaparezcan
                            // como objetivos laborales en la nueva versión.
                            byte restoredFlags = oldCropKind || retiredMineralKind
                                ? (byte)(flags & ~(byte)WorldAwarenessFlags.WorkTarget) : flags;
                            for (int j = 0; j < runLength; j++)
                            {
                                memory.Kinds[minY + filled + j] = restoredKind;
                                memory.Flags[minY + filled + j] = restoredFlags;
                            }
                            filled += runLength;
                        }
                        if (filled != length) throw new InvalidDataException("Sección RLE incompleta");
                        memory.ChunkKnowledge[section] = 2;
                        memory.ChunkObservedMs[section] = 0;
                    }

                    int objectCount = reader.ReadInt32();
                    if (objectCount < 0 || objectCount > MaxPersistentObjects)
                        throw new InvalidDataException("Cantidad de objetos persistidos inválida");
                    for (int i = 0; i < objectCount; i++)
                    {
                        int x = reader.ReadInt32();
                        int y = reader.ReadInt32();
                        int z = reader.ReadInt32();
                        int blockId = reader.ReadInt32();
                        WorldAwarenessKind kind = (WorldAwarenessKind)reader.ReadByte();
                        if (y < 0 || y >= mapHeight || blockId < 0)
                            throw new InvalidDataException("Objeto persistido fuera de rango");
                        // Descartar objetivos de cultivo/farmland que hubiera guardado
                        // una versión anterior; se mantienen sus byte values reservados.
                        if (kind == WorldAwarenessKind.Crop || kind == WorldAwarenessKind.Farmland
                            || (kind >= WorldAwarenessKind.LegacyReserved24
                                && kind <= WorldAwarenessKind.LegacyReserved27))
                            continue;
                        long dx = (long)x - centerX;
                        long dz = (long)z - centerZ;
                        long savedRadiusSquared = (long)(radius + 6) * (radius + 6);
                        byte maxObjectKind = newestSemantics ? (byte)WorldAwarenessKind.GrassCover
                            : extendedSemantics ? (byte)WorldAwarenessKind.SaltWater
                            : (byte)WorldAwarenessKind.LegacyReserved27;
                        if (dx * dx + dz * dz > savedRadiusSquared
                            || kind == WorldAwarenessKind.Unknown || (byte)kind > maxObjectKind)
                            throw new InvalidDataException("Objeto persistido fuera de la memoria válida");
                        ColumnMemory objectColumn = columns.TryGetValue((x, z), out ColumnMemory existingColumn)
                            ? existingColumn : null;
                        if (objectColumn == null || objectColumn.ChunkKnowledge[y / ChunkSize] != 2)
                            throw new InvalidDataException("Objeto persistido sin sección de terreno asociada");
                        var key = (x, y, z);
                        objects[key] = new WorldAwarenessObject
                        {
                            X = x, Y = y, Z = z, BlockId = blockId, Kind = kind,
                            Access = WorldAwarenessAccess.Unknown, LastObservedMs = 0, IsVerified = false
                        };
                        if (!objectColumn.ObjectY.Contains(y)) objectColumn.ObjectY.Add(y);
                    }

                    int entityCount = reader.ReadInt32();
                    if (entityCount < 0 || entityCount > MaxPersistentEntityHints)
                        throw new InvalidDataException("Cantidad de entidades persistidas inválida");
                    persistedEntityHints.Clear();
                    for (int i = 0; i < entityCount; i++)
                    {
                        int x = reader.ReadInt32();
                        int y = reader.ReadInt32();
                        int z = reader.ReadInt32();
                        string code = ReadBoundedString(reader, 256);
                        WorldAwarenessEntityKind kind = (WorldAwarenessEntityKind)reader.ReadByte();
                        bool alive = reader.ReadBoolean();
                        long dx = (long)x - centerX;
                        long dz = (long)z - centerZ;
                        long savedRadiusSquared = (long)(radius + 6) * (radius + 6);
                        if (y < 0 || y >= mapHeight
                            || dx * dx + dz * dz > savedRadiusSquared
                            || kind == WorldAwarenessEntityKind.Unknown || (byte)kind > (byte)WorldAwarenessEntityKind.Other)
                            throw new InvalidDataException("Pista de entidad persistida fuera de rango");
                        persistedEntityHints.Add(new WorldAwarenessEntity
                        {
                            EntityId = 0, X = x, Y = y, Z = z, Code = code,
                            Kind = kind, Alive = alive, LastObservedMs = 0, IsVerified = false
                        });
                    }
                }

                initialized = true;
                scanActive = false;
                scanColumns.Clear();
                scanChunkOrder.Clear();
                scanCursor = scanChunkCursor = 0;
                lastScanCompletedMs = 0;
                lastEntityScanMs = 0;
                restoredNeedsRefresh = true;
                persistentDirty = false;
                return true;
            }
            catch
            {
                // La memoria histórica es opcional: cualquier fallo descarta solo el snapshot.
                // Nunca debe impedir que la entidad cargue ni mantener datos parciales.
                Clear();
                persistentLoaded = true;
                return false;
            }
        }

        void QueueUnloadedSection(int x, int z, int section)
        {
            var key = (x, z, section);
            if (pendingUnloadedSectionSet.Add(key)) pendingUnloadedSections.Enqueue(key);
        }

        int ProcessPendingUnloadedSections(IBlockAccessor blockAccessor, long nowMs,
            int maxChecks, int maxLoadedSections)
        {
            if (blockAccessor == null || pendingUnloadedSections.Count == 0) return 0;

            int checks = 0;
            int loadedSections = 0;
            while (pendingUnloadedSections.Count > 0 && checks < maxChecks)
            {
                var key = pendingUnloadedSections.Dequeue();
                checks++;
                if (!pendingUnloadedSectionSet.Contains(key)) continue;

                if (!columns.TryGetValue((key.x, key.z), out ColumnMemory memory)
                    || key.section < 0 || key.section >= memory.ChunkKnowledge.Length)
                {
                    pendingUnloadedSectionSet.Remove(key);
                    continue;
                }

                int minY = key.section * ChunkSize;
                if (minY >= mapHeight)
                {
                    pendingUnloadedSectionSet.Remove(key);
                    continue;
                }

                BlockPos pos = new BlockPos(key.x, minY, key.z, centerDimension);
                if (blockAccessor.GetChunkAtBlockPos(pos) == null)
                {
                    // No se lee ni se interpreta el bloque de una zona descargada.
                    // La entrada vuelve al final para que otras zonas puedan avanzar.
                    pendingUnloadedSections.Enqueue(key);
                    continue;
                }

                if (loadedSections >= maxLoadedSections)
                {
                    pendingUnloadedSections.Enqueue(key);
                    break;
                }

                pendingUnloadedSectionSet.Remove(key);
                ScanOneChunkSection(blockAccessor, key.x, key.z, key.section, nowMs);
                loadedSections++;
            }
            return loadedSections;
        }

        static bool TryParsePersistenceManifest(string manifest, out int manifestVersion,
            out string generation, out int partCount, out int payloadLength, out string checksum)
        {
            manifestVersion = 0;
            generation = null;
            partCount = 0;
            payloadLength = 0;
            checksum = null;
            string[] fields = manifest.Split('|');
            if (fields.Length != 5
                || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedVersion)
                || (parsedVersion != PersistenceVersion && parsedVersion != PreviousPersistenceVersion
                    && parsedVersion != LegacyPersistenceVersion))
                return false;
            manifestVersion = parsedVersion;
            if (fields[1].Length != 32) return false;
            for (int i = 0; i < fields[1].Length; i++)
                if (!Uri.IsHexDigit(fields[1][i])) return false;
            if (!int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out partCount)
                || !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out payloadLength))
                return false;
            if (partCount < 1 || partCount > MaxPersistentParts
                || payloadLength < 1 || payloadLength > MaxPersistentBytes
                || partCount != (payloadLength + PersistentPartBytes - 1) / PersistentPartBytes)
                return false;
            if (fields[4].Length != 64) return false;
            generation = fields[1];
            checksum = fields[4];
            return true;
        }

        static string GetPersistencePartKey(string generation, int index)
        {
            return PersistencePartPrefix + generation + ":" + index.ToString("D4", CultureInfo.InvariantCulture);
        }

        static string ComputePayloadHash(byte[] payload)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(payload);
                StringBuilder result = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    result.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return result.ToString();
            }
        }

        static string ReadBoundedString(BinaryReader reader, int maxCharacters)
        {
            int byteLength = reader.Read7BitEncodedInt();
            int maxBytes = maxCharacters * 4;
            if (byteLength < 0 || byteLength > maxBytes)
                throw new InvalidDataException("Cadena persistida excede el límite permitido");
            byte[] bytes = reader.ReadBytes(byteLength);
            if (bytes.Length != byteLength) throw new EndOfStreamException();
            return Encoding.UTF8.GetString(bytes);
        }

        /// <summary>
        /// Guarda un snapshot comprimido dividido en atributos de bytes pequeños. No se debe
        /// guardar un array grande con SetBytes: ByteArrayAttribute de VS usa un largo Int16 al leer.
        /// </summary>
        public bool SavePersistent(ITreeAttribute attributes, long nowMs, bool force = false)
        {
            if (attributes == null || !initialized || (!persistentDirty && !force)) return false;
            if (!force && lastPersistentSaveMs > 0 && nowMs - lastPersistentSaveMs < PersistentSaveIntervalMs) return false;
            lastPersistentSaveMs = nowMs;

            try
            {
                byte[] payload = CreatePersistentSnapshot();
                if (payload == null || payload.Length == 0 || payload.Length > MaxPersistentBytes) return false;

                string previousManifest = attributes.GetString(PersistenceManifestKey, null);
                string generation = Guid.NewGuid().ToString("N");
                int partCount = (payload.Length + PersistentPartBytes - 1) / PersistentPartBytes;
                for (int i = 0; i < partCount; i++)
                {
                    int offset = i * PersistentPartBytes;
                    int length = Math.Min(PersistentPartBytes, payload.Length - offset);
                    byte[] part = new byte[length];
                    Buffer.BlockCopy(payload, offset, part, 0, length);
                    attributes.SetBytes(GetPersistencePartKey(generation, i), part);
                }

                // El manifiesto se escribe al final: un conjunto incompleto de partes nunca se restaura.
                string checksum = ComputePayloadHash(payload);
                string manifest = PersistenceVersion.ToString(CultureInfo.InvariantCulture) + "|"
                    + generation + "|" + partCount.ToString(CultureInfo.InvariantCulture) + "|"
                    + payload.Length.ToString(CultureInfo.InvariantCulture) + "|" + checksum;
                attributes.SetString(PersistenceManifestKey, manifest);
                attributes.RemoveAttribute(LegacyPersistenceKey);

                // Ya existe un snapshot nuevo completo; ahora se puede retirar la generación anterior.
                if (TryParsePersistenceManifest(previousManifest, out _, out string oldGeneration,
                    out int oldPartCount, out _, out _))
                {
                    for (int i = 0; i < oldPartCount; i++)
                        attributes.RemoveAttribute(GetPersistencePartKey(oldGeneration, i));
                }

                persistentDirty = false;
                return true;
            }
            catch
            {
                // Un fallo de persistencia no invalida el mapa vivo ni afecta al ciclo de la entidad.
                return false;
            }
        }

        byte[] CreatePersistentSnapshot()
        {
            var sections = new List<(int x, int z, int section, long distance)>();
            foreach (var entry in columns)
            {
                long dx = (long)entry.Key.x - centerX;
                long dz = (long)entry.Key.z - centerZ;
                long distance = dx * dx + dz * dz;
                long maxDistanceSquared = (long)(radius + 6) * (radius + 6);
                if (distance > maxDistanceSquared) continue;
                for (int section = 0; section < entry.Value.ChunkKnowledge.Length; section++)
                    if (entry.Value.ChunkKnowledge[section] != 0)
                        sections.Add((entry.Key.x, entry.Key.z, section, distance));
            }
            sections.Sort((a, b) => a.distance.CompareTo(b.distance));
            if (sections.Count > MaxPersistentSections) sections.RemoveRange(MaxPersistentSections, sections.Count - MaxPersistentSections);

            var includedSections = new HashSet<(int x, int z, int section)>();
            foreach (var section in sections)
                includedSections.Add((section.x, section.z, section.section));

            var objectList = new List<WorldAwarenessObject>();
            foreach (WorldAwarenessObject item in objects.Values)
                if (includedSections.Contains((item.X, item.Z, item.Y / ChunkSize))) objectList.Add(item);
            objectList.Sort((a, b) => DistanceSquaredXZ(a.X, a.Z, centerX, centerZ)
                .CompareTo(DistanceSquaredXZ(b.X, b.Z, centerX, centerZ)));
            if (objectList.Count > MaxPersistentObjects) objectList.RemoveRange(MaxPersistentObjects, objectList.Count - MaxPersistentObjects);

            var entityList = new List<WorldAwarenessEntity>(persistedEntityHints);
            entityList.AddRange(nearbyEntities.Values);
            entityList.Sort((a, b) => DistanceSquaredXZ(a.X, a.Z, centerX, centerZ)
                .CompareTo(DistanceSquaredXZ(b.X, b.Z, centerX, centerZ)));
            if (entityList.Count > MaxPersistentEntityHints)
                entityList.RemoveRange(MaxPersistentEntityHints, entityList.Count - MaxPersistentEntityHints);

            using (var output = new MemoryStream())
            {
                using (var compressor = new DeflateStream(output, CompressionLevel.Fastest, true))
                using (var writer = new BinaryWriter(compressor, Encoding.UTF8, true))
                {
                    writer.Write(PersistenceMagic);
                    writer.Write(PersistenceVersion);
                    writer.Write(centerX); writer.Write(centerY); writer.Write(centerZ);
                    writer.Write(centerDimension); writer.Write(radius); writer.Write(mapHeight);
                    writer.Write(sections.Count);

                    foreach (var sectionRef in sections)
                    {
                        writer.Write(sectionRef.x);
                        writer.Write(sectionRef.z);
                        writer.Write(sectionRef.section);
                        ColumnMemory memory = columns[(sectionRef.x, sectionRef.z)];
                        int minY = sectionRef.section * ChunkSize;
                        int length = Math.Min(ChunkSize, mapHeight - minY);
                        var runs = new List<(byte length, byte kind, byte flags)>();
                        for (int offset = 0; offset < length;)
                        {
                            byte kind = memory.Kinds[minY + offset];
                            byte flags = memory.Flags[minY + offset];
                            int runLength = 1;
                            while (offset + runLength < length && runLength < 32
                                && memory.Kinds[minY + offset + runLength] == kind
                                && memory.Flags[minY + offset + runLength] == flags)
                                runLength++;
                            runs.Add(((byte)runLength, kind, flags));
                            offset += runLength;
                        }
                        writer.Write((byte)runs.Count);
                        foreach (var run in runs)
                        {
                            writer.Write(run.length);
                            writer.Write(run.kind);
                            writer.Write(run.flags);
                        }
                    }

                    writer.Write(objectList.Count);
                    foreach (WorldAwarenessObject item in objectList)
                    {
                        writer.Write(item.X); writer.Write(item.Y); writer.Write(item.Z);
                        writer.Write(item.BlockId); writer.Write((byte)item.Kind);
                    }

                    writer.Write(entityList.Count);
                    foreach (WorldAwarenessEntity item in entityList)
                    {
                        writer.Write(item.X); writer.Write(item.Y); writer.Write(item.Z);
                        writer.Write((item.Code ?? string.Empty).Length > 256
                            ? (item.Code ?? string.Empty).Substring(0, 256) : item.Code ?? string.Empty);
                        writer.Write((byte)item.Kind);
                        writer.Write(item.Alive);
                    }
                }
                return output.ToArray();
            }
        }

        ColumnMemory GetOrCreateColumn(int x, int z)
        {
            var key = (x, z);
            if (!columns.TryGetValue(key, out ColumnMemory memory) || memory.Kinds.Length != mapHeight)
            {
                memory = new ColumnMemory(mapHeight);
                columns[key] = memory;
            }
            return memory;
        }

        public bool TryGetCell(int x, int y, int z, long nowMs, out WorldAwarenessCell cell, long maxAgeMs = 120000)
        {
            cell = default;
            if (y < 0 || y >= mapHeight || !columns.TryGetValue((x, z), out ColumnMemory memory)) return false;
            int chunkIndex = y / ChunkSize;
            if (chunkIndex < 0 || chunkIndex >= memory.ChunkObservedMs.Length) return false;
            long observed = memory.ChunkObservedMs[chunkIndex];
            byte knowledge = memory.ChunkKnowledge[chunkIndex];
            if (knowledge == 0) return false;
            if (knowledge == 1 && (observed <= 0 || nowMs - observed > maxAgeMs)) return false;

            cell = new WorldAwarenessCell
            {
                Kind = (WorldAwarenessKind)memory.Kinds[y],
                Flags = (WorldAwarenessFlags)memory.Flags[y],
                LastObservedMs = observed,
                IsVerified = knowledge == 1
            };
            return true;
        }

        /// <summary>
        /// Indica si el motor leyó realmente todas las secciones verticales de una columna.
        /// Una sección cuyo chunk no estaba cargado permanece pendiente y no cuenta como observada.
        /// Los snapshots persistidos y las secciones pendientes tienen timestamp cero.
        /// </summary>
        public bool IsRangeObserved(int x, int z, int minY, int maxY, long nowMs, long maxAgeMs = 120000)
        {
            if (!initialized || x < centerX - radius || x > centerX + radius
                || z < centerZ - radius || z > centerZ + radius
                || DistanceSquaredXZ(x, z, centerX, centerZ) > radius * radius)
                return false;

            minY = Math.Max(0, minY);
            maxY = Math.Min(mapHeight - 1, maxY);
            if (minY > maxY) return false;
            if (!columns.TryGetValue((x, z), out ColumnMemory memory)) return false;

            int firstSection = minY / ChunkSize;
            int lastSection = maxY / ChunkSize;
            for (int section = firstSection; section <= lastSection; section++)
            {
                if (section < 0 || section >= memory.ChunkKnowledge.Length) return false;
                byte knowledge = memory.ChunkKnowledge[section];
                long observed = memory.ChunkObservedMs[section];
                if (knowledge != 1 || observed <= 0 || nowMs - observed > maxAgeMs) return false;
            }
            return true;
        }

        public bool IsInsideCurrentMapRadius(int x, int z)
        {
            return initialized && DistanceSquaredXZ(x, z, centerX, centerZ) <= radius * radius;
        }

        public bool TryGetVerifiedObject(int x, int y, int z, out WorldAwarenessObject awarenessObject)
        {
            if (objects.TryGetValue((x, y, z), out awarenessObject) && awarenessObject.IsVerified)
                return true;
            awarenessObject = default;
            return false;
        }

        public List<WorldAwarenessObject> CopyVerifiedObjects(WorldAwarenessKind kind)
        {
            var result = new List<WorldAwarenessObject>();
            foreach (WorldAwarenessObject item in objects.Values)
                if (item.Kind == kind && item.IsVerified) result.Add(item);
            return result;
        }

        public void MarkObjectAccess(int x, int y, int z, WorldAwarenessAccess access)
        {
            var key = (x, y, z);
            if (!objects.TryGetValue(key, out WorldAwarenessObject item)) return;
            if (!item.IsVerified) return;
            item.Access = access;
            persistentDirty = true;
            objects[key] = item;
        }

        /// <summary>Marca una celda y sus datos derivados como obsoletos tras un cambio local.</summary>
        public void InvalidateCell(int x, int y, int z)
        {
            if (y < 0 || y >= mapHeight || !columns.TryGetValue((x, z), out ColumnMemory memory)) return;
            int chunkIndex = y / ChunkSize;
            if (chunkIndex >= 0 && chunkIndex < memory.ChunkObservedMs.Length)
            {
                memory.ChunkObservedMs[chunkIndex] = 0;
                if (memory.ChunkKnowledge[chunkIndex] != 0) memory.ChunkKnowledge[chunkIndex] = 2;
                QueueUnloadedSection(x, z, chunkIndex);
                int chunkMinY = chunkIndex * ChunkSize;
                int chunkMaxY = Math.Min(mapHeight, chunkMinY + ChunkSize);
                for (int i = 0; i < memory.ObjectY.Count; i++)
                {
                    int oldY = memory.ObjectY[i];
                    if (oldY < chunkMinY || oldY >= chunkMaxY) continue;
                    var oldKey = (x, oldY, z);
                    if (objects.TryGetValue(oldKey, out WorldAwarenessObject staleObject))
                    {
                        staleObject.Access = WorldAwarenessAccess.Unknown;
                        staleObject.IsVerified = false;
                        objects[oldKey] = staleObject;
                    }
                }
            }
            objects.Remove((x, y, z));
            persistentDirty = true;
        }

        public void Clear()
        {
            columns.Clear();
            objects.Clear();
            nearbyEntities.Clear();
            persistedEntityHints.Clear();
            scanColumns.Clear();
            scanChunkOrder.Clear();
            pendingUnloadedSections.Clear();
            pendingUnloadedSectionSet.Clear();
            scanCursor = 0;
            scanChunkCursor = 0;
            initialized = false;
            scanActive = false;
            pendingRecenter = false;
            mapHeight = 0;
            centerDimension = 0;
            lastScanCompletedMs = 0;
            lastEntityScanMs = 0;
            lastPersistentSaveMs = 0;
            persistentDirty = false;
            restoredNeedsRefresh = false;
            LastPendingSectionRefreshCount = 0;
            persistentLoaded = false;
        }

        void PruneOutsideRadius()
        {
            int pruneRadius = radius + 6;
            long pruneRadiusSquared = (long)pruneRadius * pruneRadius;
            var removeColumns = new List<(int x, int z)>();
            foreach (var entry in columns)
            {
                long dx = (long)entry.Key.x - centerX;
                long dz = (long)entry.Key.z - centerZ;
                if (dx * dx + dz * dz > pruneRadiusSquared) removeColumns.Add(entry.Key);
            }

            for (int i = 0; i < removeColumns.Count; i++)
            {
                var key = removeColumns[i];
                if (columns.TryGetValue(key, out ColumnMemory memory))
                {
                    for (int j = 0; j < memory.ObjectY.Count; j++)
                        objects.Remove((key.x, memory.ObjectY[j], key.z));
                }
                columns.Remove(key);
                for (int section = 0; section < (mapHeight + ChunkSize - 1) / ChunkSize; section++)
                    pendingUnloadedSectionSet.Remove((key.x, key.z, section));
            }

            int oldHintCount = persistedEntityHints.Count;
            persistedEntityHints.RemoveAll(hint =>
            {
                long dx = (long)hint.X - centerX;
                long dz = (long)hint.Z - centerZ;
                return dx * dx + dz * dz > pruneRadiusSquared;
            });
            if (removeColumns.Count > 0 || oldHintCount != persistedEntityHints.Count)
                persistentDirty = true;
        }

        // Las coordenadas del mundo pueden separarse cientos de miles de bloques.
        // Elevar deltas int al cuadrado desborda 32 bits y puede impedir el recentrado
        // tras viajes largos o alterar el orden de las pistas persistidas.
        static long DistanceSquaredXZ(int x1, int z1, int x2, int z2)
        {
            long dx = (long)x1 - x2;
            long dz = (long)z1 - z2;
            return dx * dx + dz * dz;
        }
    }
}
