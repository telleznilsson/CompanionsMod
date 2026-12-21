using System;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // Tras una huida, el trabajador vuelve al punto donde interrumpió el corte de césped.
        Vec3d grassWorkReturnAfterFlee;
        float grassWorkReturnRetryTimer;
        bool recollectionDefenseFleeRequested;
        float recollectionDefenseFleeHoldTimer;
        float recollectionDefenseRetreatCooldown;
        long recollectionDefenseRetreatUnavailableUntilMs;

        void ClearGrassWorkReturnAfterFlee()
        {
            grassWorkReturnAfterFlee = null;
            grassWorkReturnRetryTimer = 0f;
        }

        void CaptureGrassWorkReturnAfterFlee()
        {
            if (comp?.IsHired != true || comp.Role != CompanionRole.Harvester
                || comp.Order != CompanionOrder.Work || grassWorkReturnAfterFlee != null) return;

            grassWorkReturnAfterFlee = entity.Pos.XYZ.Clone();
            Log("guardo el punto de trabajo antes de huir: "
                + grassWorkReturnAfterFlee.X.ToString("0.0") + ", "
                + grassWorkReturnAfterFlee.Y.ToString("0.0") + ", "
                + grassWorkReturnAfterFlee.Z.ToString("0.0"));
        }

        bool TickGrassWorkReturnAfterFlee()
        {
            if (grassWorkReturnAfterFlee == null) return false;

            // Una orden nueva o un cambio de profesión cancela la vuelta anterior.
            if (comp?.IsHired != true || comp.Role != CompanionRole.Harvester
                || comp.Order != CompanionOrder.Work)
            {
                ClearGrassWorkReturnAfterFlee();
                return false;
            }

            if (!TaskCoordinatorTryClaim(AutonomyIntent.HarvesterWork,
                "volver al punto de trabajo después de la huida")) return false;

            RecordAutonomyIntent(AutonomyIntent.HarvesterWork);
            double distance = entity.Pos.XYZ.DistanceTo(grassWorkReturnAfterFlee);
            if (distance <= 1.5)
            {
                Vec3d returnedTo = grassWorkReturnAfterFlee;
                ClearGrassWorkReturnAfterFlee();
                StopNav();
                Log("he vuelto a la zona de trabajo después de la huida: "
                    + returnedTo.X.ToString("0.0") + ", "
                    + returnedTo.Y.ToString("0.0") + ", "
                    + returnedTo.Z.ToString("0.0"));
                return false;
            }

            if (grassWorkReturnRetryTimer > 0f)
            {
                grassWorkReturnRetryTimer = Math.Max(0f, grassWorkReturnRetryTimer - dtNow);
                return true;
            }

            if (!navigating || navTarget == null || navTarget.DistanceTo(grassWorkReturnAfterFlee) > 0.75)
            {
                GoTo(grassWorkReturnAfterFlee, GrassWorkSpeed, 1.25f, 0.75);
                grassWorkReturnRetryTimer = 1.0f;
                if (navigating)
                    Log("regreso a mi zona de trabajo antes de buscar otro bloque (distancia "
                        + distance.ToString("0.0") + " bloques)");
            }
            return true;
        }

    }
}
