using System;
using System.Collections.Generic;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    /// <summary>
    /// Percepción de terreno compartida. Solo traduce celdas verificadas de WorldAwareness;
    /// no decide tareas, no modifica el mundo y no participa en la expansión de A*.
    /// </summary>
    public partial class CompanionWorker
    {
        internal enum TerrainShape : byte
        {
            Unknown = 0,
            Flat = 1,
            Hill = 2,
            Cliff = 3,
            Hole = 4,
            Lake = 5,
            Mountain = 6,
            Tree = 7,
        }

        internal struct TerrainColumn
        {
            public TerrainShape Shape;
            public bool Observed;
            public bool HasSurface;
            public bool Work;
            public bool Tree;
            public bool Liquid;
            public bool Hazard;
            public bool OverheadBlocked;
            public double SurfaceY;
            public int ObservedCells;
        }

        readonly Dictionary<(int x, int y, int z), TerrainColumn> terrainColumnCache =
            new Dictionary<(int x, int y, int z), TerrainColumn>();
        readonly Dictionary<(int x, int y, int z, bool higher), TerrainColumn> terrainRawColumnCache =
            new Dictionary<(int x, int y, int z, bool higher), TerrainColumn>();
        long terrainCacheExpiresAtMs;
        const long TerrainColumnCacheLifetimeMs = 500L;
        const long TerrainColumnObservationMaxAgeMs = 120000L;
        const int TerrainDerivedCacheCapacity = 8192;
        const int TerrainRawCacheCapacity = 16384;

        TerrainColumn ReadTerrainColumn(int x, int feetY, int z)
        {
            TerrainColumn unknown = new TerrainColumn { Shape = TerrainShape.Unknown };
            if (sapi?.World == null || entity == null || !worldAwarenessLoaded) return unknown;
            long now = sapi.World.ElapsedMilliseconds;
            RefreshTerrainColumnCache(now);
            var key = (x, feetY, z);
            if (terrainColumnCache.TryGetValue(key, out TerrainColumn cached)) return cached;

            TerrainColumn center = ReadTerrainColumnRaw(x, feetY, z, now, false);
            if (!center.Observed)
            {
                CacheTerrainColumn(key, unknown);
                return unknown;
            }

            List<double> neighborSurfaces = new List<double>(4);
            double minSurface = double.MaxValue;
            double maxSurface = double.MinValue;
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (Math.Abs(dx) + Math.Abs(dz) != 1) continue;
                TerrainColumn neighbor = ReadTerrainColumnRaw(x + dx, feetY, z + dz, now, true);
                if (!neighbor.Observed) continue;
                if (neighbor.HasSurface)
                {
                    neighborSurfaces.Add(neighbor.SurfaceY);
                    minSurface = Math.Min(minSurface, neighbor.SurfaceY);
                    maxSurface = Math.Max(maxSurface, neighbor.SurfaceY);
                }
            }

            center.Shape = TerrainShape.Unknown;

            // Agua y peligros son propiedades de las celdas observadas, no una inferencia
            // de altura. Una sola celda líquida se conserva en Liquid aunque no sea un lago.
            if (center.Liquid)
            {
                center.Shape = TerrainShape.Lake;
            }
            else if (center.Tree)
            {
                center.Shape = TerrainShape.Tree;
            }
            else if (center.OverheadBlocked)
            {
                // Bajo un techo o dentro de un edificio no inferimos hoyos/relieves
                // usando superficies superiores que podrían ser tejados.
                center.Shape = center.HasSurface ? TerrainShape.Flat : TerrainShape.Unknown;
            }
            else if (neighborSurfaces.Count >= 3)
            {
                neighborSurfaces.Sort();
                double median = neighborSurfaces[neighborSurfaces.Count / 2];
                double relative = median - (center.HasSurface ? center.SurfaceY : feetY);
                double relativeRise = Math.Abs(relative);
                double localRelief = maxSurface - minSurface;
                int higherNeighbors = 0;
                if (center.HasSurface)
                {
                    for (int i = 0; i < neighborSurfaces.Count; i++)
                        if (neighborSurfaces[i] - center.SurfaceY >= 1.75d) higherNeighbors++;
                }

                // Un hoyo no es una columna sin bloque: un NPC normalmente está apoyado
                // también en el fondo del hoyo. Se exige una depresión rodeada por al menos
                // tres superficies cardinales claramente más altas, o ausencia de apoyo
                // con un anillo observado por encima de los pies.
                bool enclosedDepression = center.HasSurface && !center.OverheadBlocked
                    && higherNeighbors >= 3 && relative >= 1.75d;
                bool unsupportedPit = !center.HasSurface && !center.OverheadBlocked
                    && median >= feetY + 1.25d;
                if (enclosedDepression || unsupportedPit)
                    center.Shape = TerrainShape.Hole;
                else if (relativeRise >= 5d || localRelief >= 6d)
                    center.Shape = TerrainShape.Mountain;
                else if (relativeRise >= 3d || localRelief >= 4d)
                    center.Shape = TerrainShape.Cliff;
                else if (relativeRise >= 1.25d || localRelief >= 2d)
                    center.Shape = TerrainShape.Hill;
                else
                    center.Shape = TerrainShape.Flat;
            }
            else
            {
                // La columna central es válida, pero no hay suficiente vecindad para clasificar
                // una forma. No inventamos Flat, Hole o montaña con una muestra incompleta.
                center.Shape = TerrainShape.Unknown;
            }

            // Work es un dato independiente de la forma: encontrar hierba no debe ocultar
            // que la misma columna tiene un desnivel, árbol o peligro.
            CacheTerrainColumn(key, center);
            return center;
        }

        void CacheTerrainColumn((int x, int y, int z) key, TerrainColumn value)
        {
            if (terrainColumnCache.Count >= TerrainDerivedCacheCapacity)
                terrainColumnCache.Clear();
            terrainColumnCache[key] = value;
        }

        void CacheRawTerrainColumn((int x, int y, int z, bool higher) key, TerrainColumn value)
        {
            if (terrainRawColumnCache.Count >= TerrainRawCacheCapacity)
                terrainRawColumnCache.Clear();
            terrainRawColumnCache[key] = value;
        }

        TerrainColumn ReadTerrainColumnRaw(int x, int feetY, int z, long nowMs, bool includeHigherSupport)
        {
            var key = (x, feetY, z, includeHigherSupport);
            if (terrainRawColumnCache.TryGetValue(key, out TerrainColumn cached)) return cached;

            TerrainColumn result = new TerrainColumn { Shape = TerrainShape.Unknown };
            if (sapi?.World?.BlockAccessor == null || worldAwareness == null)
                return result;

            int minY = Math.Max(0, feetY - 4);
            int maxY = Math.Min(sapi.World.BlockAccessor.MapSizeY - 1, feetY + 4);
            if (minY > maxY || !worldAwareness.IsRangeObserved(x, z, minY, maxY,
                nowMs, TerrainColumnObservationMaxAgeMs))
            {
                CacheRawTerrainColumn(key, result);
                return result;
            }

            int liquid = 0;
            int tree = 0;
            int grass = 0;
            int hazard = 0;
            int bestSupportY = int.MinValue;
            int highestSupportY = includeHigherSupport ? Math.Min(maxY, feetY + 4) : feetY;
            for (int y = minY; y <= maxY; y++)
            {
                if (!worldAwareness.TryGetCell(x, y, z, nowMs,
                    out WorldAwarenessCell cell, TerrainColumnObservationMaxAgeMs)
                    || !cell.IsVerified)
                {
                    // IsRangeObserved garantiza el tramo completo; si una celda no puede
                    // leerse como verificada, invalida toda la muestra en vez de asumir aire.
                    CacheRawTerrainColumn(key, result);
                    return result;
                }
                result.ObservedCells++;
                bool isLiquid = (cell.Flags & WorldAwarenessFlags.Liquid) != 0
                    || cell.Kind == WorldAwarenessKind.Water
                    || cell.Kind == WorldAwarenessKind.OtherLiquid
                    || cell.Kind == WorldAwarenessKind.Lava;
                if (isLiquid && y >= feetY - 1 && y <= feetY + 1) liquid++;
                if ((cell.Flags & WorldAwarenessFlags.Hazard) != 0
                    || cell.Kind == WorldAwarenessKind.Lava) hazard++;
                if (cell.Kind == WorldAwarenessKind.TreeTrunk
                    || cell.Kind == WorldAwarenessKind.Leaves
                    || cell.Kind == WorldAwarenessKind.Bush
                    || cell.Kind == WorldAwarenessKind.FruitTreePart) tree++;
                if (cell.Kind == WorldAwarenessKind.Grass
                    && (cell.Flags & WorldAwarenessFlags.WorkTarget) != 0) grass++;

                // En la columna central solo usamos soporte bajo los pies. Las columnas
                // vecinas pueden buscar una superficie más alta para reconocer desniveles.
                bool solidTop = (cell.Flags & WorldAwarenessFlags.SolidTop) != 0
                    || cell.Kind == WorldAwarenessKind.GroundSupport;
                if (solidTop && y <= highestSupportY && y >= feetY - 4)
                    bestSupportY = Math.Max(bestSupportY, y);
                if (!includeHigherSupport && y >= feetY + 1 && y <= feetY + 3
                    && (solidTop || cell.Kind == WorldAwarenessKind.Solid
                        || cell.Kind == WorldAwarenessKind.Wall))
                    result.OverheadBlocked = true;
            }

            result.Observed = result.ObservedCells == maxY - minY + 1;
            result.Liquid = liquid > 0;
            result.Tree = tree >= 2;
            result.Work = grass > 0 && !result.Liquid;
            result.Hazard = hazard > 0;
            result.HasSurface = bestSupportY != int.MinValue;
            result.SurfaceY = result.HasSurface ? bestSupportY + 1d : feetY;
            CacheRawTerrainColumn(key, result);
            return result;
        }

        void RefreshTerrainColumnCache(long nowMs)
        {
            if (nowMs < terrainCacheExpiresAtMs) return;
            terrainColumnCache.Clear();
            terrainRawColumnCache.Clear();
            terrainCacheExpiresAtMs = nowMs + TerrainColumnCacheLifetimeMs;
        }
    }
}
