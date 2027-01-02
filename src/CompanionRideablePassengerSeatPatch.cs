using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Vanilla EntityRideableSeat.CanMount intentionally accepts only EntityPlayer.
    /// Some other mods implement IMountableSeat without deriving from that class.
    /// Patch every loaded concrete IMountableSeat.CanMount implementation, but only
    /// relax the decision for a hired companion on a free, non-controlling passenger seat.
    /// Controlling seats, occupied seats, non-hired agents and all other decisions remain
    /// under the original implementation.
    /// </summary>
    [HarmonyPatch]
    internal static class CompanionRideablePassengerSeatPatch
    {
        internal static int TargetMethodCount { get; private set; }

        static IEnumerable<MethodBase> TargetMethods()
        {
            var targets = new HashSet<MethodBase>();
            MethodInfo vanillaMethod = AccessTools.Method(
                typeof(EntityRideableSeat), nameof(EntityRideableSeat.CanMount), new[] { typeof(EntityAgent) });
            if (vanillaMethod != null) targets.Add(vanillaMethod);

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (Assembly assembly in assemblies)
            {
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException exception)
                {
                    var available = new List<Type>();
                    foreach (Type type in exception.Types ?? Array.Empty<Type>())
                        if (type != null) available.Add(type);
                    types = available.ToArray();
                }
                catch
                {
                    continue;
                }

                foreach (Type type in types)
                {
                    if (type == null || type.IsInterface || type.IsAbstract
                        || !typeof(IMountableSeat).IsAssignableFrom(type)) continue;

                    try
                    {
                        InterfaceMapping mapping = type.GetInterfaceMap(typeof(IMountableSeat));
                        for (int i = 0; i < mapping.InterfaceMethods.Length; i++)
                        {
                            MethodInfo interfaceMethod = mapping.InterfaceMethods[i];
                            if (interfaceMethod == null
                                || !string.Equals(interfaceMethod.Name, nameof(IMountableSeat.CanMount), StringComparison.Ordinal)
                                || interfaceMethod.ReturnType != typeof(bool)) continue;

                            ParameterInfo[] parameters = interfaceMethod.GetParameters();
                            if (parameters.Length != 1 || parameters[0].ParameterType != typeof(EntityAgent)) continue;

                            MethodInfo implementation = mapping.TargetMethods[i];
                            if (implementation == null || implementation.IsAbstract) continue;
                            targets.Add(implementation);
                        }
                    }
                    catch
                    {
                        // A third-party proxy or partially loadable type must not prevent
                        // the remaining seat implementations from receiving the patch.
                    }
                }
            }

            TargetMethodCount = targets.Count;
            return targets;
        }

        static bool Prefix(object __instance, EntityAgent __0, ref bool __result)
        {
            if (__instance == null || __0 == null) return true;

            EntityBehaviorCompanion companion = __0.GetBehavior<EntityBehaviorCompanion>();
            if (companion?.IsHired != true) return true;

            IMountableSeat mountableSeat = __instance as IMountableSeat;
            if (mountableSeat != null)
            {
                Entity currentPassenger = mountableSeat.Passenger;
                bool seatAvailable = currentPassenger == null || currentPassenger == __0;
                __result = !mountableSeat.CanControl && seatAvailable;
                return false;
            }

            // Defensive fallback for an EntityRideableSeat implementation whose interface
            // mapping is unusual. Keep the old passive SeatConfig behavior in that case.
            EntityRideableSeat rideableSeat = __instance as EntityRideableSeat;
            if (rideableSeat == null || rideableSeat.Config == null || rideableSeat.Config.Controllable)
                return true;

            __result = true;
            return false;
        }
    }

    /// <summary>
    /// EntityAgent.doMount starts IMountableSeat.SuggestedAnimation immediately. Register
    /// that exact metadata before the vanilla method runs, on both client and server, so
    /// a helper does not depend on the boat-only sitboatidle animation being predeclared.
    /// </summary>
    [HarmonyPatch]
    internal static class CompanionPassengerAnimationMountPatch
    {
        internal static bool TargetAvailable { get; private set; }

        static IEnumerable<MethodBase> TargetMethods()
        {
            var targets = new HashSet<MethodBase>();

            // Vintage Story 1.22.8 implements the mount animation handoff in
            // EntityAgent.doMount(IMountableSeat). Patching this known API method
            // avoids making the whole Harmony PatchAll depend on resolving the
            // internal EntityPlayerBot type name.
            MethodInfo baseMethod = AccessTools.Method(
                typeof(EntityAgent), "doMount", new[] { typeof(IMountableSeat) });
            if (baseMethod != null) targets.Add(baseMethod);

            // Also patch a helper-specific override if the game version or another
            // runtime layer supplies one. Inherited implementations use the base hook.
            Type helperClass = AccessTools.TypeByName("Vintagestory.GameContent.EntityPlayerBot");
            if (helperClass != null && typeof(EntityAgent).IsAssignableFrom(helperClass))
            {
                MethodInfo helperMethod = AccessTools.DeclaredMethod(
                    helperClass, "doMount", new[] { typeof(IMountableSeat) });
                if (helperMethod != null) targets.Add(helperMethod);
            }

            TargetAvailable = targets.Count > 0;
            return targets;
        }

        static void Prefix(EntityAgent __instance, IMountableSeat __0)
        {
            IMountableSeat mountable = __0;
            if (__instance == null || mountable == null) return;

            EntityBehaviorCompanion companion = __instance.GetBehavior<EntityBehaviorCompanion>();
            if (companion?.IsHired != true) return;

            AnimationMetaData suggested = mountable.SuggestedAnimation;
            Entity mountEntity = mountable.MountSupplier?.OnEntity;
            string mountCode = mountEntity?.Code?.ToString() ?? mountEntity?.GetType().Name ?? "mountable-without-entity";
            string seatId = string.IsNullOrEmpty(mountable.SeatId) ? "(sin-id)" : mountable.SeatId;
            string animationDetail = suggested == null
                ? "none"
                : (suggested.Code ?? "(sin-code)") + "/" + (suggested.Animation ?? "(sin-animation)");

            bool registered = suggested == null
                || CompanionsModSystem.EnsurePassengerAnimation(
                    __instance.Api, suggested, "doMount " + mountCode + " seat=" + seatId);

            if (__instance.World?.Side == EnumAppSide.Server)
            {
                __instance.Api.Logger.Notification(
                    "[Companions #" + __instance.EntityId + "] Montura: doMount detectado; montura="
                    + mountCode + "#" + (mountEntity?.EntityId ?? 0L)
                    + "; asiento=" + seatId
                    + "; CanControl=" + mountable.CanControl
                    + "; SuggestedAnimation=" + animationDetail
                    + "; metadataHelper=" + (suggested == null ? "no-solicitada" : (registered ? "registrada/disponible" : "no-registrada")));
            }
        }
    }
}
