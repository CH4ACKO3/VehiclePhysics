using System;
using System.Collections.Generic;
using HarmonyLib;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class DrivebyCompatibility
    {
        private static AccessTools.FieldRef<object, string> roleKey;
        private static FastInvokeHandler seatPosition;
        private static AccessTools.FieldRef<object, Vector3> north;
        private static AccessTools.FieldRef<object, float> lateral;

        internal static void Install(Harmony harmony)
        {
            var turret = AccessTools.TypeByName("Driveby.DrivebyTurret");
            if (turret == null || !typeof(VehicleTurret).IsAssignableFrom(turret)) return;
            try
            {
                var location = AccessTools.PropertyGetter(turret, "SeatLocation");
                if (location?.ReturnType == typeof(Vector3) && AccessTools.Field(turret, "roleKey")?.FieldType == typeof(string))
                {
                    roleKey = AccessTools.FieldRefAccess<string>(turret, "roleKey");
                    harmony.Patch(location, postfix: new HarmonyMethod(typeof(DrivebyCompatibility), nameof(AlignRider)));
                    if (AccessTools.DeclaredMethod(turret, "FireTurret", Type.EmptyTypes) is { } fire)
                    {
                        seatPosition = MethodInvoker.GetHandler(location);
                        harmony.Patch(fire, transpiler: new HarmonyMethod(typeof(DrivebyCompatibility), nameof(AlignLaunch)));
                    }
                }

                var render = AccessTools.TypeByName("Driveby.DrivebyEnclosedSeatRender");
                var geometry = render?.GetNestedType("SeatGeometry", AccessTools.all);
                if (geometry == null || AccessTools.Field(geometry, "north")?.FieldType != typeof(Vector3) ||
                    AccessTools.Field(geometry, "lateral")?.FieldType != typeof(float)) return;
                var offset = AccessTools.Method(render, "ToWorldOffset", new[] { typeof(VehiclePawn), geometry, typeof(float) });
                if (offset?.ReturnType != typeof(Vector3)) return;
                north = AccessTools.FieldRefAccess<Vector3>(geometry, "north");
                lateral = AccessTools.FieldRefAccess<float>(geometry, "lateral");
                harmony.Patch(offset, prefix: new HarmonyMethod(typeof(DrivebyCompatibility), nameof(AlignWindow)));
            }
            catch (Exception ex) { Log.Warning("[Vehicle Physics] Driveby seats: " + ex.Message); }
        }

        // Non-CE enclosed seats still launch from the generic mount after checking the window.
        private static IEnumerable<CodeInstruction> AlignLaunch(IEnumerable<CodeInstruction> instructions) =>
            instructions.MethodReplacer(AccessTools.PropertyGetter(typeof(VehicleTurret), nameof(VehicleTurret.TurretLocation)),
                AccessTools.Method(typeof(DrivebyCompatibility), nameof(LaunchOrigin)));

        private static Vector3 LaunchOrigin(VehicleTurret turret) =>
            Heading(turret.vehicle, out _) ? (Vector3)seatPosition(turret) : turret.TurretLocation;

        private static bool Heading(VehiclePawn vehicle, out float yaw)
        {
            yaw = 0f;
            if (vehicle?.Spawned != true) return false;
            var state = VehicleHeadingEngine.GetState(vehicle);
            if (!state.Initialized && !UnityData.IsInMainThread) return false;
            var mode = state.Initialized ? state.ActiveMode : VehicleHeadingEngine.ResolveRenderMode(vehicle, out _);
            if (mode != HullRenderMode.TopDown360 && mode != HullRenderMode.RealtimeAffine25D) return false;
            if (UnityData.IsInMainThread && VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out _, out yaw, out _)) return true;
            yaw = state.VisualHeadingSnapshot;
            return state.Initialized;
        }

        private static void AlignRider(VehicleTurret __instance, ref Vector3 __result)
        {
            var vehicle = __instance.vehicle;
            if (!Heading(vehicle, out float yaw)) return;
            string key = roleKey(__instance);
            foreach (var handler in vehicle.handlers)
                if (handler.role?.key == key && handler.role.PawnRenderer is { } renderer)
                {
                    __result = vehicle.DrawPos + renderer.DrawOffsetFor(Rot8.North).RotatedBy(yaw);
                    return;
                }
        }

        // Driveby uses this offset for both the window drawing and the shot origin.
        private static bool AlignWindow(VehiclePawn __0, object __1, float __2, ref Vector3 __result)
        {
            if (!Heading(__0, out float yaw)) return true;
            var local = north(__1);
            local.x += lateral(__1) * __2;
            __result = local.RotatedBy(yaw);
            return false;
        }
    }
}
