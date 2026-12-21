using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.ServerMods;

namespace CompanionsMod
{
    /// <summary>
    /// NpcControl vanilla selecciona cualquier EntityAnimalBot con clic derecho y
    /// muestra "Ok, npc selected". Los compañeros usan EntityPlayerBot, por lo que
    /// evitamos únicamente esa selección administrativa para esta entidad; su propio
    /// OnInteract sigue abriendo contratación/gestión con normalidad.
    /// </summary>
    [HarmonyPatch(typeof(NpcControl), "Event_OnPlayerInteractEntity")]
    internal static class CompanionNpcControlSelectionPatch
    {
        static bool Prefix(Entity entity)
        {
            return entity == null || entity.GetBehavior<EntityBehaviorCompanion>() == null;
        }
    }
}
