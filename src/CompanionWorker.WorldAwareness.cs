using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // Motor compartido de percepción. La memoria de bloques y entidades se conserva
        // por compañero y se serializa en sus atributos persistentes con un formato versionado.
        readonly CompanionWorldAwareness worldAwareness = new CompanionWorldAwareness();
        bool worldAwarenessLoaded;
        long lastWorldAwarenessEntityScanMs;

        BlockPos GetWorldAwarenessOrigin()
        {
            // Corte de hierba necesita que la memoria de bloques permanezca centrada en
            // el WorkAnchor para cubrir el radio asignado aunque el NPC se desplace.
            // Los demás motores mantienen World Awareness alrededor del NPC para no
            // alterar su percepción de navegación y combate.
            if (comp != null && entity != null
                && comp.Role == CompanionRole.Harvester
                && comp.Order == CompanionOrder.Work)
            {
                BlockPos previousAnchor = comp.WorkAnchor;
                BlockPos anchor = comp.EnsureWorkAnchor(entity.Pos.AsBlockPos);
                if (previousAnchor == null || previousAnchor.dimension != anchor.dimension
                    || previousAnchor.X != anchor.X || previousAnchor.Y != anchor.Y || previousAnchor.Z != anchor.Z)
                    LogCd("world-awareness-work-anchor-initialized", 60f,
                        "centro de percepción de Corte de hierba inicializado/migrado en la posición actual: " + anchor);
                return anchor;
            }
            return entity == null ? null : entity.Pos.AsBlockPos;
        }

        void TickWorldAwareness()
        {
            if (!comp.IsHired || entity == null || sapi == null) return;

            BlockPos awarenessOrigin = GetWorldAwarenessOrigin();
            if (awarenessOrigin == null) return;
            long nowMs = sapi.World.ElapsedMilliseconds;
            if (!worldAwarenessLoaded)
            {
                worldAwarenessLoaded = true;
                bool restored = worldAwareness.LoadPersistent(entity.Attributes);
                if (restored)
                    Log("memoria espacial persistida restaurada como no verificada; se revalidarán los chunks cargados antes de confiar en ella");
            }

            bool recollectionWorkAnchorActive = comp.Role == CompanionRole.Harvester
                && comp.Order == CompanionOrder.Work;
            if (recollectionWorkAnchorActive
                && (worldAwareness.CenterX != awarenessOrigin.X
                    || worldAwareness.CenterY != awarenessOrigin.Y
                    || worldAwareness.CenterZ != awarenessOrigin.Z))
            {
                // El umbral normal de recentrado es 18 bloques. Para Corte de hierba
                // mantenemos el mapa alineado con el WorkAnchor para cubrir el radio
                // completo asignado, sin arrastrarlo con la posición móvil del NPC.
                worldAwareness.RecenterImmediately(sapi.World.BlockAccessor,
                    awarenessOrigin, awarenessOrigin.dimension, 50, true);
            }

            bool completedBeforeTick = worldAwareness.ScanComplete;
            worldAwareness.Tick(
                sapi.World.BlockAccessor,
                awarenessOrigin,
                awarenessOrigin.dimension,
                nowMs,
                50,
                8,
                1.25);

            if (worldAwareness.LastPendingSectionRefreshCount > 0)
                LogCd("world-awareness-loaded-section-refresh", 5f,
                    "World Awareness revalidó " + worldAwareness.LastPendingSectionRefreshCount
                    + " sección(es) que ahora tienen el chunk cargado; quedan "
                    + worldAwareness.PendingUnloadedSectionCount + " sección(es) pendientes");

            // Las entidades cambian de posición; se mantiene un registro vivo separado de
            // las pistas persistidas para que un cadáver/animal antiguo nunca sea un objetivo
            // válido sin volver a detectarlo en el mundo cargado.
            if (lastWorldAwarenessEntityScanMs == 0 || nowMs - lastWorldAwarenessEntityScanMs >= 3000)
            {
                worldAwareness.ScanEntities(sapi.World, entity.Pos.XYZ, entity.EntityId, 50, nowMs);
                lastWorldAwarenessEntityScanMs = nowMs;
            }
            worldAwareness.SavePersistent(entity.Attributes, nowMs);

            if (!completedBeforeTick && worldAwareness.ScanComplete)
            {
                Log("memoria espacial inicial lista: "
                    + worldAwareness.KnownColumnCount + " columnas, "
                    + worldAwareness.KnownObjectCount + " elementos de bloque, "
                    + worldAwareness.KnownLiveEntityCount + " entidades vivas/cercanas y "
                    + worldAwareness.KnownChunkSectionCount + " secciones de chunk conocidas en radio "
                    + worldAwareness.Radius + "; secciones pendientes por chunk descargado="
                    + worldAwareness.PendingUnloadedSectionCount
                    + "; los datos históricos no verificados no se usan como objetivos");
            }
        }

        void RecenterWorldAwarenessAfterPassengerRide()
        {
            if (!worldAwarenessLoaded || entity == null || sapi == null) return;

            BlockPos awarenessOrigin = GetWorldAwarenessOrigin();
            if (awarenessOrigin == null) return;
            bool recentered = worldAwareness.RecenterImmediately(
                sapi.World.BlockAccessor,
                awarenessOrigin,
                awarenessOrigin.dimension,
                50,
                true);
            if (!recentered) return;

            lastWorldAwarenessEntityScanMs = 0;
            Log("Montura: memoria espacial recentrada en el WorkAnchor de Corte de hierba ("
                + awarenessOrigin + "); se conserva el área asignada durante el trabajo");
        }

        void SaveWorldAwarenessOnCleanup()
        {
            if (!worldAwarenessLoaded || entity == null) return;
            long nowMs = sapi?.World?.ElapsedMilliseconds ?? 0;
            worldAwareness.SavePersistent(entity.Attributes, nowMs, true);
            // Cleanup puede deberse al fin de contrato y el mismo EntityBehavior puede
            // contratarse de nuevo. Permite cargar otra vez el snapshot al reanudar.
            worldAwarenessLoaded = false;
            lastWorldAwarenessEntityScanMs = 0;
        }
    }
}
