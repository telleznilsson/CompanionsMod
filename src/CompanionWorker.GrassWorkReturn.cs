using System;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    public partial class CompanionWorker
    {
        // Tras una huida, el trabajador vuelve al punto donde interrumpió el corte de césped.
        Vec3d grassWorkReturnAfterFlee;
        float grassWorkReturnRetryTimer;
        int grassWorkReturnAttempts;
        const int GrassWorkReturnMaxAttempts = 6;
        bool recollectionDefenseFleeRequested;
        float recollectionDefenseFleeHoldTimer;
        float recollectionDefenseRetreatCooldown;
        long recollectionDefenseRetreatUnavailableUntilMs;

        void ClearGrassWorkReturnAfterFlee()
        {
            grassWorkReturnAfterFlee = null;
            grassWorkReturnRetryTimer = 0f;
            grassWorkReturnAttempts = 0;
        }

        Vec3d GetGrassWorkReturnTarget()
        {
            if (grassWorkReturnAfterFlee == null) return null;

            // First try the exact saved point. If that surface became blocked, try
            // nearby approach points around the same work area before abandoning it.
            switch (grassWorkReturnAttempts)
            {
                case 0: return grassWorkReturnAfterFlee.Clone();
                case 1: return new Vec3d(grassWorkReturnAfterFlee.X + 1.0, grassWorkReturnAfterFlee.Y, grassWorkReturnAfterFlee.Z);
                case 2: return new Vec3d(grassWorkReturnAfterFlee.X - 1.0, grassWorkReturnAfterFlee.Y, grassWorkReturnAfterFlee.Z);
                case 3: return new Vec3d(grassWorkReturnAfterFlee.X, grassWorkReturnAfterFlee.Y, grassWorkReturnAfterFlee.Z + 1.0);
                case 4: return new Vec3d(grassWorkReturnAfterFlee.X, grassWorkReturnAfterFlee.Y, grassWorkReturnAfterFlee.Z - 1.0);
                default: return new Vec3d(grassWorkReturnAfterFlee.X + 0.7, grassWorkReturnAfterFlee.Y,
                    grassWorkReturnAfterFlee.Z + 0.7);
            }
        }

        void RegisterGrassWorkReturnNavigationFailure(string reason)
        {
            if (grassWorkReturnAfterFlee == null) return;

            StopNav();
            stuck = false;
            grassWorkReturnAttempts++;
            if (grassWorkReturnAttempts >= GrassWorkReturnMaxAttempts)
            {
                Vec3d abandoned = grassWorkReturnAfterFlee;
                ClearGrassWorkReturnAfterFlee();
                Log("no pude regresar a la posición guardada tras " + GrassWorkReturnMaxAttempts
                    + " intentos; omito solo ese punto y reanudo la búsqueda de hierba desde mi posición actual. Punto="
                    + abandoned.X.ToString("0.0") + ", " + abandoned.Y.ToString("0.0")
                    + ", " + abandoned.Z.ToString("0.0") + "; causa=" + (reason ?? "ruta no disponible"));
                return;
            }

            grassWorkReturnRetryTimer = 1.5f;
            LogCd("grass-return-path-failed", 8f,
                "falló el regreso al punto de trabajo; probaré otro acceso cercano ("
                + grassWorkReturnAttempts + "/" + GrassWorkReturnMaxAttempts + "); causa="
                + (reason ?? "ruta no disponible"));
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

            Vec3d returnTarget = GetGrassWorkReturnTarget();
            if (!navigating || navTarget == null || navTarget.DistanceTo(returnTarget) > 0.75)
            {
                GoTo(returnTarget, GrassWorkSpeed, 1.25f, 0.75);
                grassWorkReturnRetryTimer = 1.0f;
                if (navigating)
                {
                    Log("regreso a mi zona de trabajo antes de buscar otro bloque (distancia "
                        + distance.ToString("0.0") + " bloques; acceso "
                        + (grassWorkReturnAttempts + 1) + "/" + GrassWorkReturnMaxAttempts + ")");
                }
                else if (!stuck && navStartRetryTimer <= 0f)
                {
                    // Covers suppressed/empty start attempts that do not raise stuck.
                    RegisterGrassWorkReturnNavigationFailure("no se pudo iniciar la ruta hacia el acceso guardado");
                }
            }
            return true;
        }

    }
}
