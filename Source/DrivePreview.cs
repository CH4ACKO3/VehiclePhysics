using UnityEngine;
using Vehicles;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    // UI only. Replay recent local inputs from the last synchronized pose, never from a previous prediction.
    internal static class DrivePreview
    {
        internal const int MaxLead = 12;
        private static readonly (int Tick, int Forward, int Turn, bool Brake)[] history = new (int, int, int, bool)[MaxLead + 1];
        private static int head, count, lastTick = -1;
        private static float delay;
        private static VehiclePhysicsBody scratch;
        internal static VehiclePawn Vehicle { get; private set; }
        internal static Vector3 Offset { get; private set; }
        internal static float YawOffset { get; private set; }

        internal static void ResetPose()
        {
            Vehicle = null;
            Offset = default;
            YawOffset = 0;
        }

        internal static void Clear()
        {
            ResetPose();
            delay = 0;
            head = count = 0;
            lastTick = -1;
        }

        internal static void Record(int tick, int forward, int turn, bool brake)
        {
            if (count == 0 || history[head].Tick != tick)
            {
                head = (head + 1) % history.Length;
                count = Mathf.Min(history.Length, count + 1);
            }
            history[head] = (tick, forward, turn, brake);
        }

        internal static void Confirm(VehiclePawn vehicle, int sentTick, int current)
        {
            if (!DirectDriving.IsLocalDriver(vehicle) || sentTick < 0 || current < sentTick) return;
            float sample = Mathf.Min(current - sentTick, MaxLead);
            delay = delay == 0 ? sample : Mathf.Lerp(delay, sample, 0.3f);
        }

        internal static void Update(VehiclePawn v)
        {
            var prefs = MultiplayerPreferences.Current;
            if (!prefs.prediction)
            {
                ResetPose();
                return;
            }
            var body = VehiclePhysicsEngine.GetBody(v);
            int tick = body.LastTickSimulated;
            if (count == 0 || tick < 0 || tick == lastTick) return;
            int elapsed = Mathf.Clamp(tick - lastTick, 1, MaxLead);
            lastTick = tick;
            Vehicle = null;
            if (tick < history[head].Tick || !body.HasContinuousPose || body.HasActiveOrder ||
                body.Profile.MaxSpeed <= 0f || body.CachedStationaryTerrain.IsWater || v.stances?.stunner?.Stunned == true)
            {
                Offset = default;
                YawOffset = 0;
                return;
            }

            var sim = scratch ??= new VehiclePhysicsBody();
            sim.Pos = body.Pos;
            sim.HeadingDeg = body.HeadingDeg;
            sim.Velocity = body.Velocity;
            sim.ForwardSpeed = body.ForwardSpeed;
            sim.LateralSpeed = body.LateralSpeed;
            sim.SteerAngleDeg = body.SteerAngleDeg;
            sim.YawRateDeg = body.YawRateDeg;
            sim.Profile = body.Profile;
            sim.SpeedOverride = body.SpeedOverride;
            sim.Zones = body.Zones;
            sim.RemoteLimit = body.RemoteLimit;
            sim.CachedStationaryTerrain = body.CachedStationaryTerrain;
            sim.LastFoliageDrag = body.LastFoliageDrag;
            sim.RecoilThrottleDipTicks = body.RecoilThrottleDipTicks;

            // While the first acknowledgement is in flight, grow the horizon by one step per tick.
            int lead = body.Driver switch
            {
                null => prefs.leadTicks,
                { Interrupted: true } => 0,
                _ => Mathf.Min(prefs.leadTicks, Mathf.RoundToInt(delay))
            };
            int index = (head + history.Length - count + 1) % history.Length;
            for (int i = 0; i < lead; i++)
            {
                int at = tick - lead + i + 1;
                while (index != head && history[(index + 1) % history.Length].Tick <= at)
                    index = (index + 1) % history.Length;
                var input = history[index];
                if (input.Tick > at) continue;
                DrivingControls controls = default;
                DirectDriving.GetControls(sim, input.Forward, input.Turn, input.Brake,
                    out controls.Throttle, out controls.Brake, out controls.Steering, out controls.YawRate);
                VehiclePhysicsEngine.PreviewMotion(v, sim, tick + i + 1, controls);
            }
            sim.Zones = null;

            // Limit the visible correction, especially after a collision or delayed packet.
            // Scale the whole displacement at speed so the first braking input remains visible.
            float coast = body.Velocity.magnitude * lead / 60f;
            Vector2 delta = (sim.Pos - body.Pos) * (0.55f / Mathf.Max(0.55f, coast));
            delta = Vector2.ClampMagnitude(delta, 0.55f);
            float yaw = Mathf.Clamp(Mathf.DeltaAngle(body.HeadingDeg, sim.HeadingDeg), -8f, 8f);
            Offset = Vector3.MoveTowards(Offset, new Vector3(delta.x, 0, delta.y), elapsed * 0.09f);
            YawOffset = Mathf.MoveTowards(YawOffset, yaw, elapsed * 1.5f);
            if (Offset.sqrMagnitude < 1e-9f && Mathf.Abs(YawOffset) < 0.001f) return;
            var center = body.Pos + new Vector2(Offset.x, Offset.z);
            if (VehicleOBBCollision.CheckPose(v.Map, v, center, body.HeadingDeg + YawOffset,
                body.Profile.HalfWidth, body.Profile.HalfLength, checkGatePassage: true).Kind != ObbHitKind.Clear)
            {
                Offset = default;
                YawOffset = 0;
                return;
            }
            Vehicle = v;
        }
    }
}
