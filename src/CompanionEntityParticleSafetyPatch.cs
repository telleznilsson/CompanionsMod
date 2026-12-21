using System;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    /// <summary>
    /// Protege el renderizado de partículas de descomposición de entidades.
    /// En 1.22.7 EntityBehaviorDeadDecay puede enviar EntityCubeParticles justo
    /// cuando la entidad muerta deja de estar cargada en el cliente. En ese caso
    /// EntityCubeParticles conserva textureSubId = 0 y su GetRgbaColor delega en
    /// el atlas sin validar el identificador; el NRE se origina dentro del atlas.
    /// Si falla únicamente esa consulta de color, usamos blanco neutro para que
    /// las partículas no cierren el cliente. No altera su cantidad, posición,
    /// velocidad, duración ni el ciclo de vida de la entidad.
    /// </summary>
    [HarmonyPatch(typeof(EntityCubeParticles), nameof(EntityCubeParticles.GetRgbaColor))]
    internal static class CompanionEntityParticleColorSafetyPatch
    {
        static Exception Finalizer(Exception __exception, ref int __result)
        {
            if (__exception is NullReferenceException)
            {
                __result = ColorUtil.WhiteArgb;
                return null;
            }

            return __exception;
        }
    }
}
