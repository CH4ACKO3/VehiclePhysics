using System;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class DrivingCompatibility
    {
        private static Func<bool> perspectiveActive;
        private static System.Collections.IDictionary seatCache;
        private static FieldInfo avatarPawn;
        private static Func<float> viewYaw;
        private static Func<Pawn, bool> ensureRunning, fpsActive, fpsOwnsSeat, fpsAircraft, flightOwnsMotion;
        private static Func<Vector3> fpsPosition;
        private static Func<float> fpsYaw;
        internal static bool PerspectiveActive => perspectiveActive?.Invoke() == true;
        internal static bool FpsOwns(VehiclePawn vehicle) => fpsActive?.Invoke(vehicle) == true ||
            (flightOwnsMotion != null && vehicle?.VehicleDef?.type == VehicleType.Air && flightOwnsMotion(vehicle));

        internal static void ApplyPatches(Harmony harmony)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;
                try { Bind(assembly); }
                catch (Exception ex)
                {
                    Log.Warning($"[Vehicle Physics] Could not bind driving controls for {assembly.GetName().Name}: {ex.Message}");
                }
            }

            void Bind(Assembly assembly)
            {
                if (assembly.GetType("PerspectiveShift.VehicleControl") is Type ps)
                {
                    var running = ps.GetMethod("TryEnsureRunning", BindingFlags.NonPublic | BindingFlags.Static);
                    if (running == null) return;
                    ensureRunning = running.CreateDelegate<Func<Pawn, bool>>();
                    var state = assembly.GetType("PerspectiveShift.State");
                    perspectiveActive = state?.GetProperty("IsActiveOrInVehicle")?.GetMethod.CreateDelegate<Func<bool>>();
                    avatarPawn = state?.GetField("lastAvatarPawn", BindingFlags.Public | BindingFlags.Static);
                    viewYaw = assembly.GetType("PerspectiveShift.ModCompatibility")?.GetMethod("IsoRimViewYaw")?.CreateDelegate<Func<float>>();
                    Patch(ps, "Drive", nameof(Drive), true);
                    Patch(ps, "NotifyNoInput", nameof(Stop), true);
                    Patch(ps, "StopDriving", nameof(Stop), true);
                    Patch(ps, "RecentlyDriven", nameof(RecentlyDriven));
                    var compat = assembly.GetType("PerspectiveShift.ModCompatibility");
                    seatCache = compat?.GetField("vehicleRoleCache", BindingFlags.NonPublic | BindingFlags.Static)
                        ?.GetValue(null) as System.Collections.IDictionary;
                    if (seatCache != null)
                        Patch(typeof(VehiclePawn), nameof(VehiclePawn.RecachePawnCount), nameof(SeatsChanged));
                }
                if (assembly.GetType("HSK.VehicleModels.VehicleRead") is Type models)
                {
                    Patch(models, "Yaw", nameof(HullYaw));
                    Patch(models, "TurretYaw", nameof(TurretYaw));
                }
                if (assembly.GetType("HSK.FpsBridge.VehicleDriving") is Type driving)
                {
                    fpsPosition = AccessTools.PropertyGetter(driving, "Position")?.CreateDelegate<Func<Vector3>>();
                    fpsYaw = AccessTools.PropertyGetter(driving, "VisualYaw")?.CreateDelegate<Func<float>>();
                    if (fpsPosition == null || fpsYaw == null) return;
                    fpsActive = AccessTools.Method(driving, "ActiveFor")?.CreateDelegate<Func<Pawn, bool>>();
                    if (fpsActive == null) return;
                    fpsOwnsSeat = AccessTools.Method(assembly.GetType("HSK.FpsBridge.VehicleControl"), "Owns")?.CreateDelegate<Func<Pawn, bool>>();
                    var flight = assembly.GetType("HSK.FpsBridge.AerialFlight");
                    fpsAircraft = flight?.GetMethod("Supports", AccessTools.all)?.CreateDelegate<Func<Pawn, bool>>();
                    flightOwnsMotion = flight?.GetMethod("OwnsMotion", AccessTools.all)?.CreateDelegate<Func<Pawn, bool>>();
                    Patch(driving, "Begin", nameof(BeginFps), true);
                    Patch(driving, "Begin", nameof(ReleasePhysics));
                    harmony.Patch(AccessTools.Method(driving, "End"),
                        prefix: new HarmonyMethod(typeof(DrivingCompatibility), nameof(EndFps)),
                        postfix: new HarmonyMethod(typeof(DrivingCompatibility), nameof(ResumePhysics)));
                    Patch(assembly.GetType("HSK.FpsBridge.VehicleApi"), "NativeYaw", nameof(InitialYaw));
                    Patch(assembly.GetType("HSK.FpsBridge.VehicleApi"), "Yaw", nameof(HullYaw));
                    Patch(assembly.GetType("HSK.FpsBridge.VehicleAimAlignment"), "TurretYaw", nameof(TurretYaw));
                    Patch(assembly.GetType("HSK.FpsBridge.VehicleAimAlignment"), "NativeBearing", nameof(NativeBearing));
                }
            }

            void Patch(Type type, string name, string patch, bool prefix = false)
            {
                if (type == null || AccessTools.Method(type, name) is not MethodInfo target) return;
                var method = new HarmonyMethod(typeof(DrivingCompatibility), patch);
                if (prefix) harmony.Patch(target, prefix: method);
                else harmony.Patch(target, postfix: method);
            }
        }

        // VF refreshes its roster on boarding, disembarking and seat swaps.
        private static void SeatsChanged(VehiclePawn __instance)
        {
            seatCache.Clear();
            if (!DirectDriving.Controls(__instance)) return;
            if (avatarPawn?.GetValue(null) is Pawn pawn &&
                __instance.PawnsByHandlingType[HandlingType.Movement].Contains(pawn)) return;
            DirectDriving.PerspectiveStop(__instance);
        }

        private static bool Drive(Pawn __0, Vector3 __1)
        {
            if (__0 is not VehiclePawn v || !v.Spawned || !VehiclePhysicsEngine.SupportsPhysics(v)) return true;
            if (v.Faction != Faction.OfPlayer) return true;
            if (!Application.isFocused)
            {
                DirectDriving.PerspectiveStop(v);
                return false;
            }
            if (v.CanMoveFinal && !DirectDriving.Deployed(v) && ensureRunning(v))
            {
                // Perspective Shift rotates input to map space. Recover the bound keys for hull-relative steering.
                float yaw = viewYaw?.Invoke() ?? 0f;
                DirectDriving.PerspectiveInput(v, yaw == 0f ? __1 : Quaternion.Euler(0f, -yaw, 0f) * __1);
            }
            return false;
        }

        private static void Stop(Pawn __0) => DirectDriving.PerspectiveStop(__0);

        private static void RecentlyDriven(Pawn __0, ref bool __result)
        {
            if (__0 is VehiclePawn v && DirectDriving.Controls(v)) __result = true;
        }

        private static void HullYaw(Pawn __0, ref float __result)
        {
            if (__0 is VehiclePawn v && Bootstrap.TryGetContinuousHullHeading(v, out float yaw))
                __result = yaw;
        }

        // Keep stabilized mounts in world angles on both sides of the FPS handoff.
        private static bool WorldBearings(VehiclePawn v) =>
            SmoothVehicleMod.Settings.enableTurretStabilizer &&
            (FpsOwns(v) ? v.VehicleDef.type != VehicleType.Air : Bootstrap.TryGetContinuousHullHeading(v, out _));

        private static void NativeBearing(Pawn __0, float __1, ref float __result)
        {
            if (__0 is VehiclePawn v && WorldBearings(v))
                __result = __1;
        }

        private static void TurretYaw(Pawn __0, object __1, ref float __result)
        {
            // Stabilized turret angles already include the continuous hull correction.
            if (__0 is VehiclePawn v && __1 is VehicleTurret turret &&
                (WorldBearings(v) || (FpsOwns(v) && !turret.IsTargetable && turret.attachedTo == null)))
                __result = turret.TurretRotation;
        }

        // FPS Bridge advances a separate motor and writes the VF grid itself.
        private static void BeginFps(Pawn __0)
        {
            if (__0 is VehiclePawn v && VehiclePhysicsEngine.SupportsPhysics(v))
                VehiclePhysicsEngine.OrderBrakeStop(v);
        }

        private static void ReleasePhysics(Pawn __0)
        {
            // Begin reads the continuous pose first. From here the FPS motor owns it.
            if (__0 is VehiclePawn v && FpsOwns(v))
                VehiclePhysicsEngine.EndPhysicsMotion(v);
        }

        private static void InitialYaw(Pawn __0, ref float __result)
        {
            if (fpsOwnsSeat?.Invoke(__0) == true && __0 is VehiclePawn v && !FpsOwns(v))
                HullYaw(v, ref __result);
        }

        private static void EndFps(Pawn ___vehicle, out (VehiclePawn vehicle, Vector3 pos, float yaw) __state)
        {
            __state = default;
            if (___vehicle is VehiclePawn v && v.Spawned && FpsOwns(v) && fpsAircraft?.Invoke(v) != true)
                __state = (v, fpsPosition(), fpsYaw());
        }

        private static void ResumePhysics((VehiclePawn vehicle, Vector3 pos, float yaw) __state)
        {
            // End notifies VF of a teleport, resetting the pose to the nearest grid cell.
            var (v, pos, yaw) = __state;
            if (v == null || !v.Spawned) return;
            Bootstrap.ResetTurretBearings(v);
            if (!VehiclePhysicsEngine.SupportsPhysics(v))
            {
                VehicleHeadingEngine.StepVehicleMainThread(v, yaw);
                return;
            }
            var body = VehiclePhysicsEngine.EnsureInitialized(v);
            body.ResetTransientNavigationState();
            body.Pos = body.PrevPos = new Vector2(pos.x, pos.z);
            body.HeadingDeg = body.PrevHeadingDeg = yaw;
            body.Velocity = Vector2.zero;
            body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = body.SteerAngleDeg = 0f;
            body.HasContinuousPose = true;
        }
    }
}
