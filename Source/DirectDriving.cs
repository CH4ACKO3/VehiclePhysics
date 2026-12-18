using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class DirectDriving
    {
        private static VehiclePawn driver;
        private static bool perspective;
        private static int lastInputFrame;
        private static (int vehicle, int forward, int turn) heldAtOrder;
        private static int forward, turn;
        private static bool braking;

        internal static void ApplyPatches(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI)),
                prefix: new HarmonyMethod(typeof(DirectDriving), nameof(HandleKeys)) { priority = Priority.First });
            harmony.Patch(AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.Update)),
                prefix: new HarmonyMethod(typeof(DirectDriving), nameof(Follow)));
            DrivingCompatibility.ApplyPatches(harmony);
        }

        internal static bool Controls(VehiclePawn vehicle) => driver != null && driver == vehicle;
        internal static bool HasInput(VehiclePawn vehicle) => Controls(vehicle) && (forward != 0 || turn != 0);

        internal static void Clear()
        {
            driver = null;
            perspective = false;
            heldAtOrder = default;
            forward = turn = 0;
            braking = false;
        }

        internal static void Release(VehiclePawn vehicle)
        {
            if (Controls(vehicle)) Clear();
        }

        internal static void ReleaseForOrder(VehiclePawn vehicle)
        {
            if (!Controls(vehicle)) return;
            var held = perspective ? (vehicle.thingIDNumber, forward, turn) : default;
            Clear();
            heldAtOrder = held;
        }

        internal static bool Deployed(VehiclePawn v) =>
            v.CompVehicleTurrets is { } turrets && (turrets.Deployed || turrets.Deploying);

        private static bool CanDrive(VehiclePawn v) =>
            v.Spawned && v.Map == Find.CurrentMap && v.Faction == Faction.OfPlayer && v.Drafted &&
            v.CanMoveFinal && !Deployed(v) && VehiclePhysicsEngine.SupportsPhysics(v) && !VehiclePhysicsEngine.GetBody(v).BoggedInDeepWater;

        private static bool Begin(VehiclePawn v, bool fromPerspective)
        {
            if (!CanDrive(v)) return false;
            var body = VehiclePhysicsEngine.EnsureInitialized(v);
            if (body.MoveOwner == VehicleMoveOwner.VanillaVf && v.CurJobDef != JobDefOf.Goto &&
                v.vehiclePather.Moving) return false;
            if (driver != null) VehiclePhysicsEngine.OrderBrakeStop(driver);
            if (v.CurJobDef == JobDefOf.Goto)
                v.jobs.EndCurrentJob(JobCondition.InterruptForced, false, false);
            VehiclePhysicsEngine.TakeOverVfPath(v, body);
            VehiclePhysicsEngine.OrderBrakeStop(v);
            body.CurrentLeg = default;
            body.BrakingToHalt = false;
            body.MoveOwner = VehicleMoveOwner.Physics;
            body.HasContinuousPose = true;
            driver = v;
            perspective = fromPerspective;
            return true;
        }

        internal static void Toggle(VehiclePawn v)
        {
            if (Controls(v)) VehiclePhysicsEngine.OrderBrakeStop(v);
            else if (Find.Selector.SingleSelectedThing == v) Begin(v, false);
        }

        internal static void PerspectiveInput(VehiclePawn v, Vector3 axes)
        {
            var input = (v.thingIDNumber, Mathf.RoundToInt(axes.z), Mathf.RoundToInt(axes.x));
            // A held key is reported every frame. Only fresh input should cancel a new route.
            bool held = heldAtOrder == input && Time.frameCount - lastInputFrame <= 1;
            lastInputFrame = Time.frameCount;
            if (held) return;
            heldAtOrder = default;
            if ((!Controls(v) || !perspective) && !Begin(v, true)) return;
            (_, forward, turn) = input;
        }

        internal static void PerspectiveStop(Pawn vehicle)
        {
            if (heldAtOrder.vehicle == vehicle?.thingIDNumber) heldAtOrder = default;
            if (perspective && driver == vehicle) VehiclePhysicsEngine.OrderBrakeStop(driver);
        }

        private static bool KeyboardFree => !Find.WindowStack.WindowsForcePause &&
            !Find.WindowStack.WindowsPreventCameraMotion && GUIUtility.keyboardControl == 0;

        private static void HandleKeys()
        {
            if (driver == null || perspective || !KeyboardFree) return;
            Event ev = Event.current;
            if (ev?.type != EventType.KeyDown) return;
            switch (ev.keyCode)
            {
                case KeyCode.Escape:
                    if (VehicleOrderUI.ActiveOrientation is { IsTargeting: true } orientation)
                    {
                        orientation.StopTargeting();
                        break;
                    }
                    if (TurretTargeter.Instance?.IsTargeting == true)
                    {
                        TurretTargeter.Instance.StopTargeting(true);
                        break;
                    }
                    if (Find.Targeter.IsTargeting) return;
                    VehiclePhysicsEngine.OrderBrakeStop(driver);
                    break;
                case KeyCode.W:
                case KeyCode.S:
                case KeyCode.A:
                case KeyCode.D:
                case KeyCode.Space:
                    break;
                default:
                    return;
            }
            ev.Use();
        }

        private static void Follow(CameraDriver __instance, ref Vector2 ___desiredDolly, ref Vector3 ___velocity)
        {
            if (driver == null || perspective || !driver.Spawned || driver.Map != Find.CurrentMap ||
                Find.WindowStack.WindowsPreventCameraMotion) return;
            ___desiredDolly = Vector2.zero;
            ___velocity = Vector3.zero;
            __instance.JumpToCurrentMapLoc(driver.DrawPos);
        }

        internal static void Update()
        {
            if (driver == null) return;
            if (!CanDrive(driver) || WorldRendererUtility.WorldSelected ||
                (perspective ? !Application.isFocused || !DrivingCompatibility.PerspectiveActive || Time.frameCount - lastInputFrame > 1 :
                    Find.Selector.SingleSelectedThing != driver || DrivingCompatibility.PerspectiveActive))
            {
                VehiclePhysicsEngine.OrderBrakeStop(driver);
                return;
            }
            if (perspective) return;
            if (!KeyboardFree || !Application.isFocused)
            {
                forward = turn = 0;
                braking = true;
                return;
            }
            braking = Input.GetKey(KeyCode.Space);
            forward = Axis(KeyCode.W, KeyCode.S);
            turn = Axis(KeyCode.D, KeyCode.A);
        }

        private static int Axis(KeyCode positive, KeyCode negative) =>
            (Input.GetKey(positive) ? 1 : 0) - (Input.GetKey(negative) ? 1 : 0);

        internal static void ReadControls(VehiclePhysicsBody body, out float throttle, out float brake,
            out float steer, out float yawRate)
        {
            var p = body.Profile;
            bool stop = braking || !driver.Drafted || !driver.CanMoveFinal || Deployed(driver);
            bool reverseDirection = forward * body.ForwardSpeed < -0.1f;
            throttle = stop || reverseDirection ? 0f : forward;
            brake = stop || reverseDirection ? 1f : forward == 0 ? 0.35f : 0f;
            steer = stop ? 0f : turn * p.MaxSteerDeg;
            yawRate = stop ? 0f : turn * p.MaxYawRateDeg * (forward < 0 ? -1f : 1f);
        }
    }
}
