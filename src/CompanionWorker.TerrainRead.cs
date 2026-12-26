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
            Sea = 8,
        }

        internal struct TerrainColumn
        {
            public TerrainShape Shape;
            public bool Observed;
            public bool HasSurface;
            public bool Work;
            public bool Tree;
            public bool Vegetation;
            public bool Grass;
            public bool Liquid;
            public bool FreshWater;
            public bool SaltWater;
            public bool Hazard;
            public bool Constructed;
            public bool Wall;
            public bool SolidObstruction;
            public bool Connector;
            public bool OverheadBlocked;
            public double SurfaceY;
            public double Uphill;
            public double Downhill;
            public double Roughness;
            public int WaterDepth;
            public int ObservedCells;
        }

        readonly Dictionary<(int x, int y, int z), TerrainColumn> terrainColumnCache =
            new Dictionary<(int x, int y, int z), TerrainColumn>();
        readonly Dictionary<(int x, int y, int z, bool higher), TerrainColumn> terrainRawColumnCache =
            new Dictionary<(int x, int y, int z, bool higher), TerrainColumn>();
        long terrainCacheExpiresAtMs;
        int terrainColumnCacheDimension = int.MinValue;
        const long TerrainColumnCacheLifetimeMs = 500L;
        const long TerrainColumnObservationMaxAgeMs = 120000L;
        const int TerrainDerivedCacheCapacity = 8192;
        const int TerrainRawCacheCapacity = 16384;

        TerrainColumn ReadTerrainColumn(int x, int feetY, int z)
        {
            TerrainColumn unknown = new TerrainColumn { Shape = TerrainShape.Unknown };
            if (sapi?.World == null || entity == null || !worldAwarenessLoaded) return unknown;
            int currentDimension = entity.Pos?.Dimension ?? int.MinValue;
            if (currentDimension != terrainColumnCacheDimension)
            {
                terrainColumnCache.Clear();
                terrainRawColumnCache.Clear();
                terrainCacheExpiresAtMs = 0L;
                terrainColumnCacheDimension = currentDimension;
            }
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

            List<double> neighborSurfaces = new List<double>(8);
            int freshWaterNeighbors = 0;
            int saltWaterNeighbors = 0;
            double minSurface = double.MaxValue;
            double maxSurface = double.MinValue;
            double maxRise = 0d;
            double maxDrop = 0d;
            double centerSurface = center.HasSurface ? center.SurfaceY : feetY;
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (dx == 0 && dz == 0) continue;
                TerrainColumn neighbor = ReadTerrainColumnRaw(x + dx, feetY, z + dz, now, true);
                if (!neighbor.Observed) continue;
                // Solo cuenta agua que llega al volumen cercano a los pies. Un acuífero
                // aislado varios bloques más abajo no convierte la superficie en lago/mar.
                if (neighbor.Liquid && neighbor.FreshWater) freshWaterNeighbors++;
                if (neighbor.Liquid && neighbor.SaltWater) saltWaterNeighbors++;
                // La cara superior de un techo no es una ladera del terreno. Se conserva
                // la señal Constructed/Overhead para el modelo, pero no contamina el relieve.
                if (!neighbor.HasSurface || (neighbor.OverheadBlocked
                    && (neighbor.Constructed || neighbor.Wall))) continue;
                neighborSurfaces.Add(neighbor.SurfaceY);
                minSurface = Math.Min(minSurface, neighbor.SurfaceY);
                maxSurface = Math.Max(maxSurface, neighbor.SurfaceY);
                double delta = neighbor.SurfaceY - centerSurface;
                if (delta > maxRise) maxRise = delta;
                if (delta < 0d && -delta > maxDrop) maxDrop = -delta;
            }

            center.Uphill = Math.Min(1d, maxRise / 4d);
            center.Downhill = Math.Min(1d, maxDrop / 4d);
            center.Roughness = neighborSurfaces.Count > 1
                ? Math.Min(1d, (maxSurface - minSurface) / 8d) : 0d;
            center.Shape = TerrainShape.Unknown;

            // No confundimos cualquier bloque de líquido con un lago. Una masa salada
            // debe tener continuidad espacial; el agua dulce necesita una extensión o
            // profundidad observada mayor. El desconocido nunca se convierte en vacío.
            if (center.Liquid && center.SaltWater && (saltWaterNeighbors >= 2
                || (saltWaterNeighbors >= 1 && center.WaterDepth >= 2)))
                center.Shape = TerrainShape.Sea;
            else if (center.Liquid && center.FreshWater && (freshWaterNeighbors >= 2
                || (freshWaterNeighbors >= 1 && center.WaterDepth >= 3)))
                center.Shape = TerrainShape.Lake;
            else if (center.Liquid)
                center.Shape = TerrainShape.Unknown;
            else if (neighborSurfaces.Count >= 5)
            {
                neighborSurfaces.Sort();
                double median = neighborSurfaces[neighborSurfaces.Count / 2];
                double relative = median - centerSurface;
                double relativeRise = Math.Abs(relative);
                double localRelief = maxSurface - minSurface;
                int higherNeighbors = 0;
                if (center.HasSurface)
                {
                    for (int i = 0; i < neighborSurfaces.Count; i++)
                        if (neighborSurfaces[i] - center.SurfaceY >= 1.75d) higherNeighbors++;
                }

                // En un anillo de ocho columnas, una depresión debe estar rodeada
                // por la mayoría del perímetro para no confundir una ladera con un hoyo.
                bool enclosedDepression = center.HasSurface && !center.OverheadBlocked
                    && higherNeighbors >= Math.Max(4, (int)Math.Ceiling(neighborSurfaces.Count * 0.70d))
                    && relative >= 1.75d;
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
                // Árboles y techos son capas semánticas independientes: no deben
                // ocultar la forma real del terreno cuando hay datos suficientes.
                center.Shape = center.Tree ? TerrainShape.Tree : TerrainShape.Unknown;
            }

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

            int liquid = 0, freshWater = 0, saltWater = 0, waterDepth = 0;
            int contiguousWaterMask = 0;
            int tree = 0, vegetation = 0, grass = 0, workGrass = 0, hazard = 0;
            int constructed = 0, wall = 0, solidObstruction = 0, connector = 0;
            int supports = 0;
            int bestSupportY = int.MinValue;
            int highestSupportY = includeHigherSupport ? Math.Min(maxY, feetY + 4) : feetY;
            for (int y = minY; y <= maxY; y++)
            {
                if (!worldAwareness.TryGetCell(x, y, z, nowMs,
                    out WorldAwarenessCell cell, TerrainColumnObservationMaxAgeMs)
                    || !cell.IsVerified)
                {
                    CacheRawTerrainColumn(key, result);
                    return result;
                }
                result.ObservedCells++;
                bool isFresh = cell.Kind == WorldAwarenessKind.Water;
                bool isSalt = cell.Kind == WorldAwarenessKind.SaltWater;
                bool isLiquid = (cell.Flags & WorldAwarenessFlags.Liquid) != 0
                    || isFresh || isSalt || cell.Kind == WorldAwarenessKind.OtherLiquid
                    || cell.Kind == WorldAwarenessKind.Lava;
                if (isFresh && y >= feetY - 1 && y <= feetY + 1) freshWater++;
                if (isSalt && y >= feetY - 1 && y <= feetY + 1) saltWater++;
                if (isFresh || isSalt || cell.Kind == WorldAwarenessKind.OtherLiquid)
                    contiguousWaterMask |= 1 << (y - minY);
                if (isLiquid && y >= feetY - 1 && y <= feetY + 1) liquid++;
                if ((cell.Flags & WorldAwarenessFlags.Hazard) != 0
                    || cell.Kind == WorldAwarenessKind.Lava) hazard++;

                bool isTree = cell.Kind == WorldAwarenessKind.TreeTrunk
                    || cell.Kind == WorldAwarenessKind.Leaves
                    || cell.Kind == WorldAwarenessKind.Bush
                    || cell.Kind == WorldAwarenessKind.FruitTreePart;
                if (isTree) tree++;
                if (isTree || cell.Kind == WorldAwarenessKind.Grass
                    || cell.Kind == WorldAwarenessKind.GrassCover
                    || cell.Kind == WorldAwarenessKind.Plant) vegetation++;
                if (cell.Kind == WorldAwarenessKind.Grass
                    || cell.Kind == WorldAwarenessKind.GrassCover) grass++;
                if (cell.Kind == WorldAwarenessKind.Grass
                    && (cell.Flags & WorldAwarenessFlags.WorkTarget) != 0) workGrass++;
                if ((cell.Flags & WorldAwarenessFlags.Constructed) != 0) constructed++;
                if (cell.Kind == WorldAwarenessKind.Wall) wall++;
                if ((cell.Flags & WorldAwarenessFlags.SurfaceConnector) != 0
                    || cell.Kind == WorldAwarenessKind.Ladder
                    || cell.Kind == WorldAwarenessKind.Stairs
                    || cell.Kind == WorldAwarenessKind.Ramp) connector++;

                bool solidTop = (cell.Flags & WorldAwarenessFlags.SolidTop) != 0
                    || cell.Kind == WorldAwarenessKind.GroundSupport;
                if (solidTop && y <= highestSupportY && y >= feetY - 4)
                {
                    bestSupportY = Math.Max(bestSupportY, y);
                    supports++;
                }
                bool isSolid = cell.Kind == WorldAwarenessKind.Solid
                    || (cell.Kind == WorldAwarenessKind.GroundSupport && y >= feetY)
                    || (cell.Kind != WorldAwarenessKind.Wall
                        && (cell.Flags & WorldAwarenessFlags.Constructed) != 0);
                if (isSolid && y >= feetY && y <= feetY + 2) solidObstruction++;
                if (y >= feetY + 2 && y <= feetY + 3
                    && (solidTop || isSolid || cell.Kind == WorldAwarenessKind.Wall))
                    result.OverheadBlocked = true;
            }

            result.Observed = result.ObservedCells == maxY - minY + 1;
            // Profundidad de agua contigua desde el volumen cercano al NPC. No suma
            // bolsas de agua separadas por roca ni agua subterránea desconectada.
            int topWaterY = int.MinValue;
            for (int y = Math.Min(maxY, feetY + 1); y >= Math.Max(minY, feetY - 1); y--)
            {
                if ((contiguousWaterMask & (1 << (y - minY))) == 0) continue;
                topWaterY = y;
                break;
            }
            if (topWaterY != int.MinValue)
            {
                for (int y = topWaterY; y >= minY; y--)
                {
                    if ((contiguousWaterMask & (1 << (y - minY))) == 0) break;
                    waterDepth++;
                }
            }
            result.Liquid = liquid > 0;
            result.FreshWater = freshWater > 0;
            result.SaltWater = saltWater > 0;
            result.WaterDepth = waterDepth;
            result.Tree = tree > 0;
            result.Vegetation = vegetation > 0;
            result.Grass = grass > 0;
            result.Work = workGrass > 0 && !result.Liquid;
            result.Hazard = hazard > 0;
            result.Constructed = constructed > 0;
            result.Wall = wall > 0;
            result.SolidObstruction = solidObstruction > 0;
            result.Connector = connector > 0;
            result.HasSurface = bestSupportY != int.MinValue;
            result.SurfaceY = result.HasSurface ? bestSupportY + 1d : feetY;
            CacheRawTerrainColumn(key, result);
            return result;
        }

        void ClearTerrainColumnCaches()
        {
            terrainColumnCache.Clear();
            terrainRawColumnCache.Clear();
            terrainCacheExpiresAtMs = 0L;
            terrainColumnCacheDimension = int.MinValue;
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
