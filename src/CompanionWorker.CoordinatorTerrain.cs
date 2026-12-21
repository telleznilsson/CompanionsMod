using System;
using System.Globalization;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    /// <summary>
    /// Solo decisión de inicio de trabajo. No expande nodos ni modifica costes de A*.
    /// Evita enviar a Harvester/Lumberjack a un pequeño sector ya observado sin objetivos.
    /// </summary>
    public partial class CompanionWorker
    {
        const string CoordinatorTerrainMemoryAttribute = "companion:coordinatorTerrain";
        float coordinatorLakeAvoid = 0.6f;
        float coordinatorHoleAvoid = 0.45f;
        bool coordinatorTerrainMemoryLoaded;
        bool coordinatorTerrainDecisionCached;
        bool coordinatorTerrainDecision;
        long coordinatorTerrainDecisionExpiresMs;
        int coordinatorTerrainDecisionX;
        int coordinatorTerrainDecisionZ;
        CompanionRole coordinatorTerrainDecisionRole;

        BlockPos GetCoordinatorTerrainOrigin()
        {
            if (entity == null || comp == null) return null;
            if ((comp.Role == CompanionRole.Harvester || comp.Role == CompanionRole.Lumberjack)
                && comp.Order == CompanionOrder.Work)
                return comp.EnsureWorkAnchor(entity.Pos.AsBlockPos);
            return entity.Pos.AsBlockPos;
        }

        bool IsTerrainWorkColumn(TerrainColumn column, CompanionRole role)
        {
            if (!column.Observed || column.Liquid || column.Shape == TerrainShape.Hole) return false;
            if (role == CompanionRole.Harvester) return column.Work;
            if (role == CompanionRole.Lumberjack) return column.Tree;
            return false;
        }

        bool CoordinatorHasKnownWorkInMap(CompanionRole role)
        {
            if (worldAwareness == null || !worldAwarenessLoaded || sapi?.World == null) return false;
            WorldAwarenessKind kind = role == CompanionRole.Harvester
                ? WorldAwarenessKind.Grass : WorldAwarenessKind.TreeTrunk;
            long now = sapi.World.ElapsedMilliseconds;
            var known = worldAwareness.CopyVerifiedObjects(kind);
            for (int i = 0; i < known.Count; i++)
            {
                WorldAwarenessObject item = known[i];
                if (!item.IsVerified || item.Access == WorldAwarenessAccess.Unreachable
                    || item.LastObservedMs <= 0 || now - item.LastObservedMs > TerrainColumnObservationMaxAgeMs)
                    continue;
                if (!worldAwareness.IsInsideCurrentMapRadius(item.X, item.Z)) continue;
                return true;
            }
            return false;
        }

        bool CoordinatorTerrainBlocksWork(CompanionRole role)
        {
            BlockPos origin = GetCoordinatorTerrainOrigin();
            if (origin == null || (role != CompanionRole.Harvester && role != CompanionRole.Lumberjack))
                return false;

            LoadCoordinatorTerrainMemory();
            int known = 0;
            int work = 0;
            double bad = 0d;
            for (int dx = -2; dx <= 2; dx++)
            for (int dz = -2; dz <= 2; dz++)
            {
                TerrainColumn column = ReadTerrainColumn(origin.X + dx, origin.Y, origin.Z + dz);
                if (!column.Observed) continue;
                known++;
                if (IsTerrainWorkColumn(column, role)) work++;
                if (column.Liquid || column.Shape == TerrainShape.Lake)
                    bad += 2d + coordinatorLakeAvoid * 2d;
                else if (column.Shape == TerrainShape.Hole) bad += 1d + coordinatorHoleAvoid * 2d;
                else if (column.Shape == TerrainShape.Cliff || column.Shape == TerrainShape.Mountain)
                    bad += 0.75d;
                if (column.Hazard) bad += 1.5d;
            }

            // Se requiere cubrir al menos 20 de 25 columnas y no encontrar objetivos.
            // Un área parcialmente explorada nunca bloquea el inicio de una profesión.
            return known >= 20 && work == 0 && bad >= 5.0d;
        }

        bool CoordinatorTerrainHasNoWork(int radius, CompanionRole role)
        {
            BlockPos origin = GetCoordinatorTerrainOrigin();
            if (origin == null || (role != CompanionRole.Harvester && role != CompanionRole.Lumberjack))
                return false;
            radius = Math.Max(1, Math.Min(8, radius));
            int known = 0;
            int total = 0;
            for (int dx = -radius; dx <= radius; dx += 2)
            for (int dz = -radius; dz <= radius; dz += 2)
            {
                total++;
                TerrainColumn column = ReadTerrainColumn(origin.X + dx, origin.Y, origin.Z + dz);
                if (!column.Observed) continue;
                known++;
                if (IsTerrainWorkColumn(column, role)) return false;
            }

            // La ausencia de objetivos solo es válida con al menos 32 de 49 muestras
            // verificadas; Unknown no equivale a terreno vacío.
            return known >= 32 && known * 1.0d / Math.Max(1, total) >= 0.65d;
        }


        bool CoordinatorTerrainShouldBlockWork(CompanionRole role)
        {
            BlockPos origin = GetCoordinatorTerrainOrigin();
            if (origin == null || (role != CompanionRole.Harvester && role != CompanionRole.Lumberjack))
                return false;
            long now = sapi?.World?.ElapsedMilliseconds ?? 0L;
            if (coordinatorTerrainDecisionCached
                && coordinatorTerrainDecisionRole == role
                && coordinatorTerrainDecisionX == origin.X
                && coordinatorTerrainDecisionZ == origin.Z
                && now < coordinatorTerrainDecisionExpiresMs)
                return coordinatorTerrainDecision;

            // Se calcula como una sola decisión: nunca recorrer el mapa varias veces
            // por tick solo para responder a los dos predicados históricos.
            bool result = !CoordinatorHasKnownWorkInMap(role)
                && (CoordinatorTerrainBlocksWork(role) || CoordinatorTerrainHasNoWork(6, role));
            coordinatorTerrainDecisionCached = true;
            coordinatorTerrainDecision = result;
            coordinatorTerrainDecisionRole = role;
            coordinatorTerrainDecisionX = origin.X;
            coordinatorTerrainDecisionZ = origin.Z;
            coordinatorTerrainDecisionExpiresMs = now + 1000L;
            return result;
        }

        void NoteCoordinatorTerrainOutcome(bool workSucceeded, BlockPos target = null)
        {
            LoadCoordinatorTerrainMemory();
            BlockPos origin = target?.Copy() ?? entity?.Pos?.AsBlockPos;
            if (origin == null || sapi?.World == null) return;

            // Un objetivo de hierba/tronco no describe necesariamente el terreno que rodea
            // el trabajo. Además, cortar/talar puede invalidar su propia columna. Descarta
            // la caché derivada antes de muestrear una pequeña zona ya verificada alrededor.
            terrainColumnCache.Clear();
            terrainRawColumnCache.Clear();
            terrainCacheExpiresAtMs = 0L;

            int observed = 0;
            int lakeColumns = 0;
            int holeColumns = 0;
            for (int dx = -2; dx <= 2; dx++)
            for (int dz = -2; dz <= 2; dz++)
            {
                TerrainColumn column = ReadTerrainColumn(origin.X + dx, origin.Y, origin.Z + dz);
                if (!column.Observed) continue;
                observed++;
                if (column.Liquid || column.Shape == TerrainShape.Lake) lakeColumns++;
                if (column.Shape == TerrainShape.Hole) holeColumns++;
            }

            // No se aprende del terreno si el mapa local no ofrece cobertura suficiente.
            // Tampoco se convierte una falta de recursos/herramientas en una penalización.
            if (observed < 12) return;
            coordinatorTerrainDecisionCached = false;
            if (workSucceeded)
            {
                // Un trabajo completado reduce ligeramente la evitación únicamente para
                // formas peligrosas que estaban realmente presentes en el sector.
                if (lakeColumns > 0)
                    coordinatorLakeAvoid = Math.Max(0.05f, coordinatorLakeAvoid - 0.015f);
                if (holeColumns > 0)
                    coordinatorHoleAvoid = Math.Max(0.05f, coordinatorHoleAvoid - 0.015f);
            }
            else
            {
                // Solo atribuir el fallo al terreno cuando exista una señal repetida y
                // observable. Un único bloque líquido/hoyo o la ausencia de trabajo no basta.
                if (lakeColumns >= 2 && lakeColumns >= holeColumns)
                    coordinatorLakeAvoid = Math.Min(1f, coordinatorLakeAvoid + 0.05f);
                else if (holeColumns >= 2)
                    coordinatorHoleAvoid = Math.Min(1f, coordinatorHoleAvoid + 0.05f);
            }
            SaveCoordinatorTerrainMemory();
        }

        void LoadCoordinatorTerrainMemory()
        {
            if (coordinatorTerrainMemoryLoaded) return;
            coordinatorTerrainMemoryLoaded = true;
            string raw = entity?.Attributes?.GetString(CoordinatorTerrainMemoryAttribute, "");
            if (string.IsNullOrWhiteSpace(raw)) return;
            string[] values = raw.Split(';');
            // Los formatos anteriores guardaban dos contadores sin efecto en decisiones.
            // Se aceptan valores v0.12.47 (cuatro campos) y se conservan solo los pesos.
            if (values.Length >= 2
                && float.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float lake)
                && float.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float hole))
            {
                if (!float.IsNaN(lake) && !float.IsInfinity(lake)) coordinatorLakeAvoid = Math.Max(0.05f, Math.Min(1f, lake));
                if (!float.IsNaN(hole) && !float.IsInfinity(hole)) coordinatorHoleAvoid = Math.Max(0.05f, Math.Min(1f, hole));
            }
        }

        void SaveCoordinatorTerrainMemory()
        {
            if (entity?.Attributes == null) return;
            entity.Attributes.SetString(CoordinatorTerrainMemoryAttribute,
                coordinatorLakeAvoid.ToString("0.0000", CultureInfo.InvariantCulture) + ";"
                + coordinatorHoleAvoid.ToString("0.0000", CultureInfo.InvariantCulture));
        }

        void SaveCoordinatorTerrainLearning()
        {
            LoadCoordinatorTerrainMemory();
            SaveCoordinatorTerrainMemory();
        }
    }
}
