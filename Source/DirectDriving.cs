using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    [DefOf]
    internal static class DrivingKeys
    {
        public static KeyBindingDef VP_Forward = null;
        public static KeyBindingDef VP_Reverse = null;
        public static KeyBindingDef VP_Left = null;
        public static KeyBindingDef VP_Right = null;
        public static KeyBindingDef VP_Brake = null;
        public static KeyBindingDef VP_Exit = null;
        static DrivingKeys() => DefOfHelper.EnsureInitializedInCtor(typeof(DrivingKeys));
    }

    internal static class DirectDriving
    {
        private static VehiclePawn driver;
        private static readonly System.Action<CameraDriver> ApplyCameraPosition =
            AccessTools.MethodDelegate<System.Action<CameraDriver>>(AccessTools.Method(typeof(CameraDriver), "ApplyPositionToGameObject"));
        private static int lastFollowFrame = -1;
        private static bool perspective;
        private static int lastInputFrame;
        private static (int vehicle, int forward, int turn) heldAtOrder;
        private static int forward, turn;
        private static bool braking;
        private static int lastSent, lastTick = -1, requestedAt;
        private static bool confirmed;
        internal static int Session { get; private set; }

        private static void Send(bool begin = false)
        {
            if (!MultiplayerOrders.LocalInput || driver == null) return;
            int code = (forward + 1) * 3 + turn + 1 + (braking ? 9 : 0);
            int tick = MultiplayerOrders.InputTick(VehiclePhysicsEngine.GetBody(driver));
            if (begin)
            {
                requestedAt = tick;
                if (MultiplayerOrders.HostAuthoritative) Session++;
            }
            if (!begin && code == lastSent && tick - lastTick < MultiplayerOrders.Heartbeat && tick >= lastTick) return;
            if (begin || code != lastSent) DrivePreview.Record(tick, forward, turn, braking);
            lastTick = tick;
            lastSent = code;
            MultiplayerOrders.Drive(driver, forward, turn, braking, false, begin, tick);
        }

        private static void Stop()
        {
            if (MultiplayerOrders.Networked)
            {
                if (MultiplayerOrders.LocalInput && driver.Spawned) MultiplayerOrders.Drive(driver, 0, 0, true, true, false, lastTick);
                Clear();
            }
            else VehiclePhysicsEngine.OrderBrakeStop(driver);
        }

        internal static void ApplyPatches(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI)),
                prefix: new HarmonyMethod(typeof(DirectDriving), nameof(HandleKeys)) { priority = Priority.First });
            harmony.Patch(AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.Update)),
                prefix: new HarmonyMethod(typeof(DirectDriving), nameof(Follow)));
            DrivingCompatibility.ApplyPatches(harmony);
        }

        internal static bool IsLocalDriver(VehiclePawn vehicle) => driver == vehicle;

        internal static bool Controls(VehiclePawn vehicle) => MultiplayerOrders.SimulatesDrivers
            ? vehicle != null && VehiclePhysicsEngine.GetBody(vehicle).Driver != null
            : driver != null && driver == vehicle;
        internal static bool HasInput(VehiclePawn vehicle) => MultiplayerOrders.Networked
            ? VehiclePhysicsEngine.GetBody(vehicle).Driver is { } input && (input.Forward != 0 || input.Turn != 0)
            : Controls(vehicle) && (forward != 0 || turn != 0);

        internal static void Clear()
        {
            DrivePreview.Clear();
            confirmed = false;
            lastTick = -1;
            driver = null;
            perspective = false;
            heldAtOrder = default;
            forward = turn = 0;
            braking = false;
        }

        internal static void Release(VehiclePawn vehicle)
        {
            if (MultiplayerOrders.Networked && vehicle != null)
            {
                var body = VehiclePhysicsEngine.GetBody(vehicle);
                if (body.Driver == null) return;
                body.Driver = null;
            }
            if (driver != null && driver == vehicle) Clear();
        }

        internal static void ReleaseForOrder(VehiclePawn vehicle)
        {
            if (MultiplayerOrders.Networked) VehiclePhysicsEngine.GetBody(vehicle).Driver = null;
            if (driver == null || driver != vehicle) return;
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
            if (!CanDrive(v) || MultiplayerOrders.OccupiedReason(v) != null) return false;
            if (driver != null) Stop();
            if (!MultiplayerOrders.Networked && !StartMotion(v)) return false;
            driver = v;
            lastFollowFrame = -1;
            perspective = fromPerspective;
            Send(begin: true);
            return true;
        }

        internal static bool StartMotion(VehiclePawn v)
        {
            var body = VehiclePhysicsEngine.EnsureInitialized(v);
            if (body.BoggedInDeepWater) return false;
            if (body.MoveOwner == VehicleMoveOwner.VanillaVf && v.CurJobDef != JobDefOf.Goto &&
                v.vehiclePather.Moving) return false;
            if (v.CurJobDef == JobDefOf.Goto)
                v.jobs.EndCurrentJob(JobCondition.InterruptForced, false, false);
            VehiclePhysicsEngine.TakeOverVfPath(v, body);
            VehiclePhysicsEngine.OrderBrakeStop(v);
            body.CurrentLeg = default;
            body.BrakingToHalt = false;
            body.MoveOwner = VehicleMoveOwner.Physics;
            body.HasContinuousPose = true;
            return true;
        }

        internal static void Toggle(VehiclePawn v)
        {
            if (driver == v) Stop();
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
            Send();
        }

        internal static void PerspectiveStop(Pawn vehicle)
        {
            if (heldAtOrder.vehicle == vehicle?.thingIDNumber) heldAtOrder = default;
            if (perspective && driver == vehicle) Stop();
        }

        private static bool KeyboardFree => !Find.WindowStack.WindowsForcePause &&
            !Find.WindowStack.WindowsPreventCameraMotion && GUIUtility.keyboardControl == 0;

        private static void HandleKeys()
        {
            if (driver == null || perspective || !KeyboardFree) return;
            Event ev = Event.current;
            if (ev?.type != EventType.KeyDown) return;
            if (DrivingKeys.VP_Exit.KeyDownEvent)
            {
                if (VehicleOrderUI.ActiveOrientation is { IsTargeting: true } orientation)
                    orientation.StopTargeting();
                else if (TurretTargeter.Instance?.IsTargeting == true)
                    TurretTargeter.Instance.StopTargeting(true);
                else if (Find.Targeter.IsTargeting) return;
                else Stop();
            }
            else if (!DrivingKeys.VP_Forward.KeyDownEvent && !DrivingKeys.VP_Reverse.KeyDownEvent &&
                     !DrivingKeys.VP_Left.KeyDownEvent && !DrivingKeys.VP_Right.KeyDownEvent &&
                     !DrivingKeys.VP_Brake.KeyDownEvent) return;
            ev.Use();
        }

        // CameraDriver.Update can run before this frame's ticks and hull interpolation.
        internal static void FollowDrawPosition(VehiclePawn vehicle, Vector3 position)
        {
            if (driver != vehicle || perspective || vehicle.Map != Find.CurrentMap ||
                Find.WindowStack.WindowsPreventCameraMotion) return;
            lastFollowFrame = Time.frameCount;
            var camera = Find.CameraDriver;
            camera.JumpToCurrentMapLoc(position);
            ApplyCameraPosition(camera);
            Current.SubcameraDriver.UpdatePositions(Find.Camera);
        }

        private static void Follow(CameraDriver __instance, ref Vector2 ___desiredDolly, ref Vector3 ___velocity)
        {
            if (driver == null || perspective || !driver.Spawned || driver.Map != Find.CurrentMap ||
                Find.WindowStack.WindowsPreventCameraMotion) return;
            ___desiredDolly = Vector2.zero;
            ___velocity = Vector3.zero;
            // Reacquire off-screen vehicles. Multiplayer uses its own predicted DrawPos.
            if (Time.frameCount - lastFollowFrame > 1) __instance.JumpToCurrentMapLoc(driver.DrawPos);
        }

        internal static void Update()
        {
            if (driver == null) return;
            if (MultiplayerOrders.Networked)
            {
                if (!MultiplayerOrders.LocalInput) return;
                var body = VehiclePhysicsEngine.GetBody(driver);
                var owner = body.Driver;
                if (owner != null && !MultiplayerOrders.Local(owner))
                {
                    MultiplayerOrders.RejectOccupied(driver);
                    Clear();
                    return;
                }
                if (owner != null && (!MultiplayerOrders.HostAuthoritative || owner.Session == Session))
                {
                    confirmed = true;
                }
                else if (confirmed || MultiplayerOrders.InputTick(body) - requestedAt >= MultiplayerOrders.DriverTimeout)
                {
                    Messages.Message("VehiclePhysics_DriveFailed".Translate(), MessageTypeDefOf.RejectInput, false);
                    Stop();
                    return;
                }
            }
            if (!CanDrive(driver) || WorldRendererUtility.WorldSelected ||
                (perspective ? !Application.isFocused || !DrivingCompatibility.PerspectiveActive || Time.frameCount - lastInputFrame > 1 :
                    Find.Selector.SingleSelectedThing != driver || DrivingCompatibility.PerspectiveActive))
            {
                Stop();
                return;
            }
            if (!perspective)
            {
                bool free = KeyboardFree && Application.isFocused;
                braking = !free || DrivingKeys.VP_Brake.IsDown;
                forward = free ? Axis(DrivingKeys.VP_Forward, DrivingKeys.VP_Reverse) : 0;
                turn = free ? Axis(DrivingKeys.VP_Right, DrivingKeys.VP_Left) : 0;
                Send();
            }
            if (MultiplayerOrders.LocalInput) DrivePreview.Update(driver);
        }

        private static int Axis(KeyBindingDef positive, KeyBindingDef negative) =>
            (positive.IsDown ? 1 : 0) - (negative.IsDown ? 1 : 0);

        internal static void ReadControls(VehiclePawn vehicle, VehiclePhysicsBody body, out float throttle, out float brake,
            out float steer, out float yawRate)
        {
            GetControls(body, body.Driver?.Forward ?? forward, body.Driver?.Turn ?? turn,
                (body.Driver?.Brake ?? braking) || !vehicle.Drafted || !vehicle.CanMoveFinal || Deployed(vehicle),
                out throttle, out brake, out steer, out yawRate);
        }

        internal static void GetControls(VehiclePhysicsBody body, int forward, int turn, bool stop,
            out float throttle, out float brake, out float steer, out float yawRate)
        {
            var p = body.Profile;
            bool reverseDirection = forward * body.ForwardSpeed < -0.1f;
            throttle = stop || reverseDirection ? 0f : forward;
            brake = stop || reverseDirection ? 1f : forward == 0 ? 0.35f : 0f;
            steer = stop ? 0f : turn * p.MaxSteerDeg;
            yawRate = stop ? 0f : turn * p.MaxYawRateDeg * (forward < 0 ? -1f : 1f);
        }
    }
}
