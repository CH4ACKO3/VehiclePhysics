using RimWorld;
using UnityEngine;
using Vehicles;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class VehicleTraffic
    {
        internal static void CheckProgress(VehiclePawn vehicle, VehiclePhysicsBody body, int curTick)
        {
            if (body.TrafficDeadline == 0) return;
            // A new route or backing away from the same corner isn't forward progress.
            Vector2 progress = body.Pos - body.TrafficOrigin;
            if (body.ParkingGear == 0 && body.BackoffTicks == 0 && progress.sqrMagnitude >= 16f &&
                Vector2.Dot(progress, body.CurrentLeg.DestPos - body.TrafficOrigin) >= 0f)
            {
                body.TrafficDeadline = 0;
                body.YieldTicks = 0;
                body.RetriedApproach = false;
            }
            else if (curTick >= body.TrafficDeadline) VehiclePhysicsEngine.OrderBrakeStop(vehicle);
        }

        internal static void ApplyControls(VehiclePawn vehicle, VehiclePhysicsBody body,
            in TerrainPhysicsSample terrainSample, int curTick, ref DrivingControls controls)
        {
            if (body.Route.LocalDetour && (body.CurrentLeg.HasDestHeading || body.Route.AtBridgePoint) &&
                !body.Route.AtLastPoint &&
                body.ForwardSpeed > 4f && (body.Pos - body.Route.Current).sqrMagnitude < 100f)
            {
                controls.Throttle = 0f;
                controls.Brake = 1f;
            }

            if (body.CurrentLeg.PivotInPlace || body.CurrentLeg.AllowCollision ||
                body.CurrentLeg.FullSpeedArrival || body.DriftPhase != ArrivalDriftPhase.None) return;

            var p = body.Profile;
            if (body.BackoffTicks > 0)
            {
                controls.YawRate = 0f;
                controls.Throttle = body.PullForward ? 0.7f : -0.7f;
                controls.Brake = 0f;
                // Clear the corner first, then turn the nose toward the goal, not the blocked waypoint.
                Vector2 goal = body.CurrentLeg.DestPos - body.Pos;
                float angle = Mathf.DeltaAngle(body.HeadingDeg, Mathf.Atan2(goal.x, goal.y) * Mathf.Rad2Deg);
                controls.Steering = body.BackoffTicks > 36 ? 0f : -Mathf.Clamp(angle, -p.MaxSteerDeg, p.MaxSteerDeg);
            }
            if (curTick >= body.NextSafetyCheck)
            {
                body.NextSafetyCheck = curTick + 3;
                bool reverse = controls.Throttle < 0f || (controls.Throttle == 0f && body.CurrentLeg.ForceReverse);
                if (ConflictAhead(vehicle, body, terrainSample, reverse, out var parked))
                {
                    body.YieldUntil = curTick + 6;
                    if (body.ParkingGear == 0 && body.Velocity.sqrMagnitude < 0.04f && body.CurrentLeg.TargetThing == null)
                        HandleStoppedTraffic(vehicle, body, curTick, reverse, parked);
                }
                else if (curTick >= body.YieldUntil) body.YieldTicks = 0;
            }
            if (curTick < body.YieldUntil)
            {
                controls.Throttle = 0f;
                controls.Brake = 1f;
                controls.Overdrive = false;
            }
            else if (body.BackoffTicks > 0 && (body.PullForward ? body.ForwardSpeed > 0.5f : body.ForwardSpeed < -0.5f) &&
                (--body.BackoffTicks == 0 || (body.Pos - body.TrafficOrigin).sqrMagnitude > 20f))
            {
                body.BackoffTicks = 0;
                body.PullForward = false;
                body.WaitingForRoute = true;
                body.NextReplan = body.NextRouteCheck = curTick + 12;
            }
        }

        internal static void StartWait(VehiclePhysicsBody body, int tick)
        {
            if (body.TrafficDeadline != 0) return;
            body.TrafficOrigin = body.Pos;
            body.TrafficDeadline = tick + 480;
        }

        private static bool ConflictAhead(VehiclePawn vehicle, VehiclePhysicsBody body, TerrainPhysicsSample terrain,
            bool reverse, out Vector2? parked)
        {
            parked = null;
            var p = body.Profile;
            float speed = body.Velocity.magnitude;
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out var forward);
            Vector2 travel = speed > 0.2f ? body.Velocity / speed :
                (reverse ? -forward : forward);
            float stopping = speed * speed / (2f * Mathf.Max(0.1f, p.MaxBrakeDecel * terrain.BrakeGrip));
            float range = Mathf.Min(36f, stopping + 0.15f * speed + 0.55f);
            // Sweep the braking arc, including the outside corner of a turning hull.
            if (speed > 0.65f)
            {
                float yaw = body.YawRateDeg / speed;
                Vector2 pos = body.Pos;
                int steps = Mathf.Clamp(Mathf.CeilToInt(range / 0.55f), 1, 48);
                for (int i = 1; i <= steps; i++)
                {
                    float turn = yaw * range * (i - 0.5f) / steps * Mathf.Deg2Rad;
                    float c = Mathf.Cos(turn), s = Mathf.Sin(turn);
                    pos += new Vector2(travel.x * c + travel.y * s, travel.y * c - travel.x * s) * (range / steps);
                    var hit = VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, pos,
                        body.HeadingDeg + yaw * range * i / steps, p.HalfWidth, p.HalfLength, ignoreVehicles: true);
                    if (hit.Kind != ObbHitKind.Clear && hit.HitThing is not Building_Door) return true;
                }
            }

            foreach (var other in VehiclePhysicsEngine.VehiclesOn(vehicle.Map))
            {
                if (other == vehicle || !other.Spawned || VehicleHeadingEngine.IsFlying(other) || other.Map != vehicle.Map) continue;
                if (!VehiclePhysicsEngine.TryGetContinuousPose(other, out var center, out float heading, out _))
                {
                    var tc = other.TrueCenter();
                    center = new Vector2(tc.x, tc.z);
                    heading = other.FullRotation.AsAngle;
                }
                Vector2 delta = center - body.Pos;
                if (delta.sqrMagnitude > 64f * 64f || Vector2.Dot(travel, delta) <= 0f) continue;
                VehiclePhysicsEngine.TryGetVelocity(other, out _, out var velocity);
                float alignment = Vector2.Dot(velocity.normalized, travel);
                bool crossing = velocity.sqrMagnitude > 0.25f && Mathf.Abs(alignment) < 0.7f;
                float probeSpeed = Mathf.Max(speed, 1f);
                float horizon = Mathf.Clamp(range / probeSpeed + (crossing ? 0.65f : 0.25f), 0.55f, 3f);
                // Do not project the current gear past the next stop.
                if (body.ParkingGear != 0 && velocity.sqrMagnitude < 0.04f)
                    horizon = Mathf.Min(horizon, Mathf.Max(stopping, body.ParkingArcLeft * Mathf.Deg2Rad * p.MinTurnRadius) / probeSpeed);
                // Leave a stopped leader room to reverse out of a blocked turn.
                if (!reverse && velocity.sqrMagnitude < 0.04f && VehiclePhysicsEngine.TryGetBody(other, out var leader) &&
                    leader.HasActiveOrder && (leader.BackoffTicks > 0 || leader.TrafficDeadline != 0 || leader.WaitingForRoute))
                    horizon += 3f / probeSpeed;
                Vector2 closing = travel * probeSpeed - velocity;
                float closest = Mathf.Clamp(Vector2.Dot(delta, closing) / Mathf.Max(0.01f, closing.sqrMagnitude), 0f, horizon);
                VehicleStatConverter.GetHullHalfExtents(other.VehicleDef, out float w, out float l);
                float radius = p.HalfLength + p.HalfWidth + w + l + 1f;
                if ((delta - closing * closest).sqrMagnitude > radius * radius) continue;
                // A consistent right of way prevents both drivers repeatedly braking and restarting.
                if (crossing && vehicle.thingIDNumber < other.thingIDNumber && speed > 1f &&
                    VehiclePhysicsEngine.TryGetBody(other, out var ob) && ob.HasActiveOrder && !ob.CurrentLeg.AllowCollision &&
                    Vector2.Dot(velocity, delta) < 0f && delta.magnitude > radius) continue;
                int samples = Mathf.Clamp(Mathf.CeilToInt(horizon * closing.magnitude / 0.7f), 2, 48);
                for (int i = 1; i <= samples; i++)
                {
                    float time = horizon * i / samples;
                    if (VehicleOBBCollision.IntersectsObb(body.Pos + closing * time, body.HeadingDeg,
                        p.HalfWidth + 0.15f, p.HalfLength + 0.35f, center, heading, w, l, out _, out _))
                    {
                        if (velocity.sqrMagnitude < 0.04f) parked = center;
                        return true;
                    }
                }
            }
            return false;
        }

        // Two adjacent hulls may have room to pull apart but not to pivot in place.
        internal static bool TryClearTurn(VehiclePawn vehicle, VehiclePhysicsBody body, Vector2 other, int tick, bool wall = false)
        {
            if (body.RetriedApproach && (!wall || (body.Pos - body.TrafficOrigin).sqrMagnitude >= 16f)) return false;
            if (body.BackoffTicks != 0 || body.CurrentLeg.TargetThing != null ||
                body.Profile.DriveType != VehicleDriveType.Tracked || body.AligningFinalHeading) return false;
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out var forward);
            bool pull = Vector2.Dot(body.Pos - other, forward) > 0f;
            Vector2 end = body.Pos + forward * (pull ? 3f : -3f);
            if (!VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, body.Pos, end,
                body.Profile.HalfWidth, body.Profile.HalfLength, 0f)) return false;
            StartWait(body, tick);
            body.PullForward = pull;
            body.BackoffTicks = 60;
            body.RetriedApproach = true;
            body.WaitingForRoute = false;
            body.NextSafetyCheck = 0;
            return true;
        }

        private static void HandleStoppedTraffic(VehiclePawn vehicle, VehiclePhysicsBody body, int tick,
            bool reverse, Vector2? parked)
        {
            body.YieldTicks += 3;
            if (body.YieldTicks == 36) StartWait(body, tick);
            if (parked.HasValue && body.YieldTicks == 72 && TryClearTurn(vehicle, body, parked.Value, tick)) return;
            if (!parked.HasValue || reverse || body.CurrentLeg.ForceReverse || body.RetriedApproach) return;

            if (body.YieldTicks == 36)
            {
                if (body.Profile.DriveType == VehicleDriveType.Tracked)
                    body.RetriedApproach = TryPassStoppedVehicle(vehicle, body, parked.Value);
                else if (body.ReverseLockTicks == 0)
                    body.ReverseLockTicks = 60;
            }
            else if (body.YieldTicks == 72)
            {
                body.RetriedApproach = true;
                body.BackoffTicks = 60;
            }
        }

        // A route can clear the hull but still intersect the safety margin at launch.
        private static bool TryPassStoppedVehicle(VehiclePawn vehicle, VehiclePhysicsBody body, Vector2 center)
        {
            if (body.Route.Index >= body.Route.Count) return false;
            var p = body.Profile;
            Vector2 next = body.Route.Current;
            Vector2 dir = (next - body.Pos).normalized;
            Vector2 side = new Vector2(dir.y, -dir.x);
            if (Vector2.Dot(center - body.Pos, side) > 0f) side = -side;
            float lead = Mathf.Max(6f, p.HalfLength * 2f);
            if ((next - body.Pos).sqrMagnitude < lead * lead) return false;
            for (int i = 1; i <= 3; i++)
            {
                Vector2 via = body.Pos + dir * lead + side * (i * 2f);
                if (!VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, body.Pos, via,
                        p.HalfWidth, p.HalfLength, 0.55f) ||
                    !VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, via,
                        Vector2.MoveTowards(via, next, 14f), p.HalfWidth, p.HalfLength, 0.35f)) continue;
                body.Route.InsertDetour(via);
                return true;
            }
            return false;
        }
    }
}
