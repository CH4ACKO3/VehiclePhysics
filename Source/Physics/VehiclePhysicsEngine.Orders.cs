using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class VehiclePhysicsEngine
    {
        /// <summary>
        /// Evaluates whether a leg should automatically use Reverse gear based on geometry &amp; desired heading
        /// (inspired by Company of Heroes / Men of War: rear clicks within reverse radius, or dragging
        /// a rear point while keeping front armor facing forward).
        /// </summary>
        public static bool ShouldAutoReverse(
            VehicleDriveType driveType,
            Vector2 startPos,
            float startHeadingDeg,
            Vector2 destPos,
            bool hasDestHeading,
            float destHeadingDeg,
            bool fullSpeedArrival) =>
            ShouldAutoReverse(driveType, startPos, startHeadingDeg, destPos, hasDestHeading, destHeadingDeg, fullSpeedArrival, null);

        internal static bool ShouldAutoReverse(VehicleDriveType driveType, Vector2 startPos, float startHeadingDeg,
            Vector2 destPos, bool hasDestHeading, float destHeadingDeg, bool fullSpeedArrival, VehiclePawn vehicle)
        {
            if (fullSpeedArrival)
            {
                return false;
            }
            Vector2 delta = destPos - startPos;
            float dist = delta.magnitude;
            if (dist < 0.45f)
            {
                return false;
            }
            float angleToDest = Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
            float relAngle = Mathf.Abs(Mathf.DeltaAngle(startHeadingDeg, angleToDest));

            // Case 1: Player dragged final heading near current forward direction while target is behind -> tactical reverse!
            if (hasDestHeading && relAngle > 102f)
            {
                float headingKeepErr = Mathf.Abs(Mathf.DeltaAngle(startHeadingDeg, destHeadingDeg));
                // On long moves, only back up if the requested pose also lines up with reverse travel.
                if (headingKeepErr <= 82f && (dist <= 28f || Mathf.Abs(Mathf.DeltaAngle(angleToDest + 180f, destHeadingDeg)) <= 45f))
                {
                    return true;
                }
            }

            // A close rear target may require a U-turn larger than the available approach.
            if (driveType == VehicleDriveType.Wheeled && hasDestHeading && dist <= 14f && relAngle > 145f)
                return true;

            // Case 2: Rear click without heading drag within natural reverse radius (faster than turning 180 deg)
            float maxAutoRevDist = driveType == VehicleDriveType.Tracked ? 11.0f : 14.0f;
            if (!hasDestHeading && relAngle > 125f && dist <= maxAutoRevDist)
            {
                return true;
            }

            // A bike in a narrow lane can back out even when neither U-turn fits.
            if (driveType == VehicleDriveType.Wheeled && relAngle > 145f && vehicle?.Map != null &&
                VehicleStatConverter.IsTwoWheeler(vehicle.VehicleDef))
            {
                var p = GetCachedProfile(vehicle);
                VehicleOBBCollision.ComputeObbAxes(startHeadingDeg, out var right, out _);
                float clearance = Mathf.Sqrt(p.HalfWidth * p.HalfWidth + p.HalfLength * p.HalfLength);
                Vector2 offset = right * p.MinTurnRadius;
                return VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, startPos + offset, startHeadingDeg,
                           clearance + p.MinTurnRadius, p.HalfLength, ignoreVehicles: true).Kind != ObbHitKind.Clear &&
                       VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, startPos - offset, startHeadingDeg,
                           clearance + p.MinTurnRadius, p.HalfLength, ignoreVehicles: true).Kind != ObbHitKind.Clear;
            }
            return false;
        }

        internal static void ComputeLegAnchor(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            bool appendQueue,
            out Vector2 anchorPos,
            out float anchorHead)
        {
            anchorPos = body != null && body.Initialized
                ? body.Pos
                : new Vector2(vehicle.DrawPos.x, vehicle.DrawPos.z);
            anchorHead = body != null && body.Initialized
                ? body.HeadingDeg
                : vehicle.FullRotation.AsAngle;

            if (appendQueue && body != null && body.HasActiveOrder)
            {
                Vector2 prevOrigin = body.QueuedLegs.Count > 1
                    ? body.QueuedLegs[body.QueuedLegs.Count - 2].DestPos
                    : (body.QueuedLegs.Count == 1 ? body.CurrentLeg.DestPos : body.Pos);
                VehicleNavLeg last = body.QueuedLegs.Count > 0
                    ? body.QueuedLegs[body.QueuedLegs.Count - 1]
                    : body.CurrentLeg;
                anchorPos = last.DestPos;
                if (last.HasDestHeading)
                {
                    anchorHead = last.DestHeadingDeg;
                }
                else
                {
                    Vector2 prevDelta = last.DestPos - prevOrigin;
                    if (prevDelta.sqrMagnitude > 0.25f)
                    {
                        float travelDeg = Mathf.Atan2(prevDelta.x, prevDelta.y) * Mathf.Rad2Deg;
                        // A reverse leg travels backwards along -forward, so the hull nose faces travelDeg + 180!
                        anchorHead = VehicleHeadingEngine.ClampAngle360(last.ForceReverse ? travelDeg + 180f : travelDeg);
                    }
                }
            }
        }

        internal static void TakeOverVfPath(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            if (body.MoveOwner != VehicleMoveOwner.VanillaVf) return;
            if (body.RampTrip)
            {
                vehicle.jobs.jobQueue.RemoveAll(vehicle, job => job.playerForced && job.def == JobDefOf.Goto);
                body.RampTrip = false;
            }
            StopVfPathSilently(vehicle.vehiclePather);
            if (body.HasContinuousPose) return;
            Vector3 tc = vehicle.TrueCenter();
            body.Pos = body.PrevPos = new Vector2(tc.x, tc.z);
            body.HeadingDeg = body.PrevHeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
            body.Velocity = Vector2.zero;
            body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = body.SteerAngleDeg = 0f;
            body.HasContinuousPose = true;
        }

        /// <summary>
        /// Unified orthogonal movement order API supporting:
        ///   - Avoid vs Crush/Breach (AllowCollision)
        ///   - StopAtPose vs FullSpeed/Charge (FullSpeedArrival)
        ///   - Auto/Explicit Reverse (ForceReverse)
        ///   - Single replace vs Multi-leg Waypoint Queue (appendQueue)
        /// </summary>
        public static bool OrderMoveLeg(
            VehiclePawn vehicle,
            VehicleNavLeg leg,
            bool appendQueue = false,
            bool fromVfGoto = false)
        {
            EnsureEnabledEpochSynced();
            if (vehicle == null || !vehicle.Spawned || vehicle.Destroyed || !SupportsPhysics(vehicle))
            {
                return false;
            }
            if (!vehicle.CanMoveFinal)
            {
                return false;
            }
            if (!vehicle.Drafted)
            {
                vehicle.ignition.Drafted = true;
            }

            VehiclePhysicsBody body = EnsureInitialized(vehicle);
            if (body.BoggedInDeepWater)
            {
                Messages.Message(string.Format("VehiclePhysics_Stuck".TranslateSimple(), vehicle.LabelShort), vehicle, MessageTypeDefOf.RejectInput, false);
                return false;
            }
            if (appendQueue && body.RampTrip && body.MoveOwner == VehicleMoveOwner.VanillaVf &&
                vehicle.CurJobDef == JobDefOf.Goto)
            {
                // A native ramp path has no active physics leg. Let its Goto finish first.
                var job = JobMaker.MakeJob(JobDefOf.Goto, leg.Cell);
                job.playerForced = true;
                vehicle.jobs.jobQueue.EnqueueLast(job, JobTag.Misc);
                return true;
            }
            DirectDriving.ReleaseForOrder(vehicle);
            TakeOverVfPath(vehicle, body);
            RefreshProfileIfNeeded(vehicle, body);

            Map map = vehicle.Map;
            if (leg.FullSpeedArrival)
            {
                leg.AllowCollision = true;
            }
            leg.DestPos.x = Mathf.Clamp(leg.DestPos.x, 2f, map.Size.x - 2f);
            leg.DestPos.y = Mathf.Clamp(leg.DestPos.y, 2f, map.Size.z - 2f);
            if (leg.HasDestHeading)
            {
                leg.DestHeadingDeg = VehicleHeadingEngine.ClampAngle360(leg.DestHeadingDeg);
            }

            // Evaluate smart auto-reverse from the exact same anchor used by UI drag preview!
            ComputeLegAnchor(vehicle, body, appendQueue, out Vector2 anchorPos, out float anchorHead);

            // Wheeled vehicles cannot pivot in place; allow one gear change when reorienting near current pose.
            if (TryBuildWheeledTurnManeuver(map, vehicle, body, anchorPos, anchorHead, leg, ScratchManeuverLegs))
            {
                if (appendQueue && body.HasActiveOrder)
                {
                    for (int i = 0; i < ScratchManeuverLegs.Count; i++)
                    {
                        body.QueuedLegs.Add(ScratchManeuverLegs[i]);
                    }
                    return true;
                }

                body.QueuedLegs.Clear();
                for (int i = 1; i < ScratchManeuverLegs.Count; i++)
                {
                    body.QueuedLegs.Add(ScratchManeuverLegs[i]);
                }
                body.FromVfGotoJob = fromVfGoto;
                if (!fromVfGoto && vehicle.CurJobDef == JobDefOf.Goto)
                {
                    vehicle.jobs.EndCurrentJob(JobCondition.InterruptForced, false, false);
                }
                return ActivateLeg(vehicle, body, ScratchManeuverLegs[0]);
            }

            if (!leg.ForceReverse &&
                ShouldAutoReverse(body.Profile.DriveType, anchorPos, anchorHead, leg.DestPos, leg.HasDestHeading, leg.DestHeadingDeg, leg.FullSpeedArrival, leg.AllowCollision ? null : vehicle))
            {
                leg.ForceReverse = true;
            }

            if (appendQueue && body.HasActiveOrder)
            {
                body.QueuedLegs.Add(leg);
                return true;
            }

            body.QueuedLegs.Clear();
            body.FromVfGotoJob = fromVfGoto;
            if (!fromVfGoto && vehicle.CurJobDef == JobDefOf.Goto)
            {
                vehicle.jobs.EndCurrentJob(JobCondition.InterruptForced, false, false);
            }

            return ActivateLeg(vehicle, body, leg);
        }

        private static bool TryBuildWheeledTurnManeuver(
            Map map,
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            Vector2 anchorPos,
            float anchorHead,
            VehicleNavLeg finalLeg,
            List<VehicleNavLeg> outLegs)
        {
            outLegs.Clear();
            var p = body.Profile;
            if (p.DriveType != VehicleDriveType.Wheeled || finalLeg.FullSpeedArrival ||
                finalLeg.AllowCollision || finalLeg.TargetThing != null) return false;

            Vector2 delta = finalLeg.DestPos - anchorPos;
            float radius = p.MinTurnRadius;
            float distance = delta.magnitude;
            if (distance < 1.55f || distance > 2f * radius) return false;
            VehicleOBBCollision.ComputeObbAxes(anchorHead, out var right, out var front);
            float lateral = Vector2.Dot(delta, right);
            float along = Vector2.Dot(front, delta);
            if (distance * distance >= 2f * radius * Mathf.Abs(lateral)) return false;

            // A single arc cannot reach a point inside the turning circle. Back out
            // on the opposite lock until the final arc fits, with one gear change.
            bool reverse = finalLeg.ForceReverse || along < 0f;
            float side = Mathf.Sign(lateral);
            Vector2 center = anchorPos - right * (side * radius);
            float limit = Mathf.Min(1.1f, (distance + 2f) / radius);
            float best = float.PositiveInfinity;
            Vector2 bestCusp = default;
            bool bestReverse = false;
            int choices = finalLeg.HasDestHeading && !finalLeg.ForceReverse ? 2 : 1;
            for (int i = 0; i < choices; i++, reverse = !reverse)
            {
                float gear = reverse ? -1f : 1f;
                for (float angle = 0.08f; angle <= limit; angle += 0.08f)
                {
                    float heading = anchorHead + gear * side * angle * Mathf.Rad2Deg;
                    VehicleOBBCollision.ComputeObbAxes(heading, out var normal, out var forward);
                    Vector2 cusp = center + normal * (side * radius);
                    if (VehicleOBBCollision.CheckPose(map, vehicle, cusp, heading, p.HalfWidth, p.HalfLength).Kind != ObbHitKind.Clear)
                        break;
                    Vector2 remaining = finalLeg.DestPos - cusp;
                    float ahead = gear * Vector2.Dot(remaining, forward);
                    float across = gear * Vector2.Dot(remaining, normal);
                    if (radius * angle < 1.6f || ahead <= 0f || remaining.sqrMagnitude < 2.2f * radius * Mathf.Abs(across)) continue;

                    // The second arc turns twice the angle between its tangent and chord.
                    float cost = radius * angle + remaining.magnitude;
                    if (finalLeg.HasDestHeading)
                    {
                        float end = heading + 2f * Mathf.Atan2(across, ahead) * Mathf.Rad2Deg;
                        cost += Mathf.Abs(Mathf.DeltaAngle(end, finalLeg.DestHeadingDeg)) / 15f;
                    }
                    if (cost >= best) continue;
                    if (!VehicleOBBCollision.IsCorridorClear(map, vehicle, anchorPos, cusp, p.HalfWidth, p.HalfLength) ||
                        !VehicleOBBCollision.IsCorridorClear(map, vehicle, cusp, finalLeg.DestPos, p.HalfWidth, p.HalfLength))
                        continue;
                    best = cost;
                    bestCusp = cusp;
                    bestReverse = reverse;
                    if (!finalLeg.HasDestHeading) break;
                }
            }
            if (float.IsPositiveInfinity(best)) return false;
            outLegs.Add(new VehicleNavLeg { DestPos = bestCusp, ForceReverse = !bestReverse, ManeuverPoint = true });
            finalLeg.ForceReverse = bestReverse;
            outLegs.Add(finalLeg);
            return true;
        }

        internal static bool ActivateLeg(VehiclePawn vehicle, VehiclePhysicsBody body, VehicleNavLeg leg)
        {
            if (VehicleMapBridge.CrossesFloor(vehicle, leg.Cell))
            {
                var route = new List<VehicleNavLeg>(body.QueuedLegs.Count + 1) { leg };
                route.AddRange(body.QueuedLegs);
                bool resume = body.FromVfGotoJob && vehicle.CurJobDef == JobDefOf.Goto;
                OrderBrakeStop(vehicle);
                return ResumeVfRoute(vehicle, route, resume);
            }
            RefreshProfileIfNeeded(vehicle, body);
            Map map = vehicle.Map;
            float finalHeading = leg.HasDestHeading ? leg.DestHeadingDeg : body.HeadingDeg;

            // Only nudge away from obstacles when NOT in collision/crush mode
            if (!leg.PivotInPlace && !leg.AllowCollision && !body.FromVfGotoJob)
            {
                ObbCollisionResult destHit = VehicleOBBCollision.CheckPose(
                    map, vehicle, leg.DestPos, finalHeading, body.Profile.HalfWidth, body.Profile.HalfLength, false);
                if (destHit.Kind != ObbHitKind.Clear)
                {
                    Vector2 nudged = leg.DestPos + destHit.PushNormal * 0.65f;
                    ObbCollisionResult retry = VehicleOBBCollision.CheckPose(
                        map, vehicle, nudged, finalHeading, body.Profile.HalfWidth, body.Profile.HalfLength, false);
                    if (retry.Kind == ObbHitKind.Clear)
                    {
                        leg.DestPos = nudged;
                    }
                }
            }

            // Promote only obstacles ahead of intended travel direction (never rear obstacles when driving forward,
            // and never front walls when reversing away!) into OverrideCrushThingIds.
            body.OverrideCrushThingIds.Clear();
            foreach (int id in body.LastBlockedThingIds)
            {
                body.OverrideCrushThingIds.Add(id);
            }
            body.LastBlockedThingIds.Clear();
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 curFwd);
            Vector2 activateIntendedDir = leg.ForceReverse ? -curFwd : curFwd;
            CollectAlreadyTouchingObstacles(vehicle, body, activateIntendedDir, body.OverrideCrushThingIds);

            bool isFinalLeg = body.QueuedLegs.Count == 0;
            body.DropPlan();
            body.NextSafetyCheck = body.YieldUntil = body.YieldTicks = body.BackoffTicks = 0;
            body.RetriedApproach = body.PullForward = false;
            body.WaitingForRoute = false;
            body.SearchDeadline = 0;
            bool hasRoute = BuildSmoothWaypoints(vehicle, body, leg, isFinalLeg);
            body.LastRouteCell = vehicle.Position;
            body.LastRoutePos = body.Pos;
            body.LastRouteSpeed = body.ForwardSpeed;
            body.WaitingForRoute = !hasRoute;
            body.NextRouteCheck = body.NextReplan = body.TrafficDeadline = 0;

            body.CurrentLeg = leg;
            body.EnteringQueuedTurn = false;
            body.MoveOwner = VehicleMoveOwner.Physics;
            body.HasContinuousPose = true;
            body.HasActiveOrder = true;
            body.HandbrakeCells = -1;
            body.BrakingToHalt = false;
            body.AligningFinalHeading = leg.PivotInPlace;
            body.ParkingGear = 0;
            body.DriftPhase = ArrivalDriftPhase.None;
            body.DriftFlickTicks = 0;
            body.CompletedArrivalDrift = false;
            body.PassedFullSpeedTarget = false;
            body.PostPassTicks = 0;
            body.FullSpeedPostPassDist = 0f;
            body.StuckTicks = 0;
            body.ReverseLockTicks = 0;

            NotifyMoving(vehicle, body, true);
            return true;
        }

        private static void NotifyMoving(VehiclePawn vehicle, VehiclePhysicsBody body, bool moving)
        {
            if (body.MovingNotified == moving) return;
            body.MovingNotified = moving;
            vehicle.animator?.SetBool(PropertyIds.Moving, moving);
            vehicle.EventRegistry[moving ? VehicleEventDefOf.MoveStart : VehicleEventDefOf.MoveStop].ExecuteEvents();
        }

        /// <summary>
        /// Convenience wrapper: Mode 1 (Avoid + StopAtPose).
        /// </summary>
        public static bool OrderStopAtPose(
            VehiclePawn vehicle,
            Vector2 destPos,
            float? destHeadingDeg = null,
            bool fromVfGoto = false)
        {
            var leg = new VehicleNavLeg
            {
                DestPos = destPos,
                HasDestHeading = destHeadingDeg.HasValue,
                DestHeadingDeg = destHeadingDeg ?? 0f,
                AllowCollision = false,
                FullSpeedArrival = false,
                ForceReverse = false,
                TargetThing = null
            };
            return OrderMoveLeg(vehicle, leg, appendQueue: false, fromVfGoto: fromVfGoto);
        }

        /// <summary>
        /// Convenience wrapper: Mode 2+3 combined (Collision/Crush + Full-Speed Charge).
        /// </summary>
        public static bool OrderRamTarget(VehiclePawn vehicle, LocalTargetInfo target)
        {
            if (vehicle == null || !target.IsValid) return false;
            Vector3 targetVec3 = target.HasThing && target.Thing != null && !target.Thing.Destroyed
                ? target.Thing.DrawPos
                : target.CenterVector3;

            var leg = new VehicleNavLeg
            {
                DestPos = new Vector2(targetVec3.x, targetVec3.z),
                HasDestHeading = false,
                DestHeadingDeg = 0f,
                AllowCollision = true,
                FullSpeedArrival = true,
                ForceReverse = false,
                TargetThing = target.HasThing ? target.Thing : null
            };
            return OrderMoveLeg(vehicle, leg, appendQueue: false, fromVfGoto: false);
        }

        /// <summary>
        /// Commands smooth inertia braking to a stop and clears queued legs.
        /// </summary>
        // Parking can abort before or after the normal VF job check in StepBodyTick.
        private static void AbortParking(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            Job job = body.FromVfGotoJob && IsMoveJob(vehicle.CurJobDef) ? vehicle.CurJob : null;
            OrderBrakeStop(vehicle);
            if (job != null && vehicle.CurJob == job) vehicle.vehiclePather.PatherFailed();
        }

        public static void OrderBrakeStop(VehiclePawn vehicle)
        {
            DirectDriving.Release(vehicle);
            if (vehicle == null || !Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) || !body.Initialized)
            {
                return;
            }
            bool wasPhysics = body.MoveOwner == VehicleMoveOwner.Physics;
            bool wasMoving = Mathf.Abs(body.ForwardSpeed) > 0.08f || Mathf.Abs(body.LateralSpeed) > 0.08f || Mathf.Abs(body.YawRateDeg) > 1f;
            body.ResetTransientNavigationState(clearBlockedAndHistory: false);
            body.BrakingToHalt = wasMoving;
            if (wasMoving && wasPhysics)
            {
                body.MoveOwner = VehicleMoveOwner.Physics;
            }
            if (!body.BrakingToHalt)
            {
                body.ForwardSpeed = 0f;
                body.LateralSpeed = 0f;
                body.Velocity = Vector2.zero;
                body.YawRateDeg = 0f;
                NotifyMoving(vehicle, body, false);
            }
        }

        private static void UpdateMovingTarget(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            Thing t = body.CurrentLeg.TargetThing;
            if (t.Destroyed || !t.Spawned || t.Map != vehicle.Map || (t is Pawn tp && (tp.Dead || VehicleHeadingEngine.IsFlying(tp) || !tp.HostileTo(vehicle))))
            {
                body.CurrentLeg.TargetThing = null;
                body.LastTrackedTargetId = -1;
                if (body.CurrentLeg.FullSpeedArrival && body.QueuedLegs.Count == 0)
                {
                    body.PassedFullSpeedTarget = true;
                    body.FullSpeedPostPassDist = 0f;
                    body.PostPassTicks = 0;
                }
                return;
            }

            var sight = MultiplayerOrders.Tracking(vehicle, t);
            if (sight == MultiplayerOrders.Visibility.Pending) return;
            if (sight == MultiplayerOrders.Visibility.Hidden)
            {
                if (body.LastTrackedTargetId == t.thingIDNumber)
                {
                    body.CurrentLeg.DestPos = body.LastTrackedTargetPos;
                    if (body.Route.Count > 0) body.Route.ReplaceLast(body.LastTrackedTargetPos);
                }
                body.CurrentLeg.TargetThing = null;
                body.LastTrackedTargetId = -1;
                return;
            }

            Vector2 tPos;
            Vector2 tVel = Vector2.zero;
            if (t is VehiclePawn tv && TryGetVelocity(tv, out Vector2 tvPos, out Vector2 tvVel))
            {
                tPos = tvPos;
                tVel = tvVel;
            }
            else
            {
                Vector3 tp3 = t.DrawPos;
                tPos = new Vector2(tp3.x, tp3.z);
                if (body.LastTrackedTargetId == t.thingIDNumber)
                {
                    Vector2 rawVel = (tPos - body.LastTrackedTargetPos) / FixedDt;
                    if (rawVel.sqrMagnitude < 400f) // ignore teleports
                    {
                        tVel = rawVel;
                    }
                }
            }
            body.LastTrackedTargetId = t.thingIDNumber;
            body.LastTrackedTargetPos = tPos;

            // Compute smooth intercept point ahead of moving target (zero stat lookups, clamped <= 2.6c)
            float distToTarget = Vector2.Distance(body.Pos, tPos);
            float approachSpd = Mathf.Max(2.8f, Mathf.Max(Mathf.Abs(body.ForwardSpeed), body.Profile.MaxSpeed * 0.75f));
            float leadTime = Mathf.Clamp(distToTarget / approachSpd, 0f, 0.55f);
            Vector2 leadOffset = tVel * leadTime;
            if (leadOffset.sqrMagnitude > 2.6f * 2.6f)
            {
                leadOffset = leadOffset.normalized * 2.6f;
            }
            Vector2 aimPt = tPos + leadOffset;
            body.CurrentLeg.DestPos = aimPt;
            if (body.Route.Count > 0)
            {
                body.Route.ReplaceLast(aimPt);
            }
        }

        private static void CheckOrderCompletion(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            if (!body.HasActiveOrder)
            {
                if (body.BrakingToHalt &&
                    Mathf.Abs(body.ForwardSpeed) <= 0.04f &&
                    Mathf.Abs(body.LateralSpeed) <= 0.04f &&
                    Mathf.Abs(body.YawRateDeg) <= 0.5f)
                {
                    body.BrakingToHalt = false;
                    body.ForwardSpeed = 0f;
                    body.LateralSpeed = 0f;
                    body.Velocity = Vector2.zero;
                    body.DriftPhase = ArrivalDriftPhase.None;
                    body.DriftFlickTicks = 0;
                    body.YawRateDeg = 0f;
                    if (body.MoveOwner == VehicleMoveOwner.Physics)
                    {
                        body.MoveOwner = VehicleMoveOwner.None;
                    }
#if !NETFRAMEWORK
                    // Continuous driving has no VF path nodes. Count the cells crossed during a manual stop.
                    float wear = body.HandbrakeCells * vehicle.VehicleDef.properties.brakeDamagePerNode;
                    body.HandbrakeCells = -1;
                    if (wear > 0f && VehicleMod.settings.main.useHandBrakes)
                    {
                        foreach (VehicleComponent wheel in vehicle.statHandler.components)
                        {
                            if (wheel.props.tags?.Contains("Wheel") != true) continue;
                            var damage = new DamageInfo(DamageDefOf.Scratch, wear);
                            wheel.TakeDamage(vehicle, ref damage, ignoreArmor: true);
                        }
                    }
#endif
                    NotifyMoving(vehicle, body, false);
                }
                return;
            }

            float distFinal = Vector2.Distance(body.Pos, body.CurrentLeg.DestPos);

            if (body.CurrentLeg.PivotInPlace && body.QueuedLegs.Count > 0 &&
                (Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg)) > 2f ||
                 Mathf.Abs(body.YawRateDeg) > 10f)) return;

            if (body.ParkingGear != 0)
            {
                float error = Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg));
                if (error > 2f || body.Velocity.sqrMagnitude > 0.01f) return;
                if (distFinal > 1.55f) { AbortParking(vehicle, body); return; }
                if (body.QueuedLegs.Count == 0) { CompleteArrival(vehicle, body); return; }
            }
            if (body.QueuedLegs.Count > 0)
            {
                bool gearChangeCusp = body.CurrentLeg.ForceReverse != body.QueuedLegs[0].ForceReverse;
                float handoffDist = gearChangeCusp || body.ParkingGear != 0 ? 1.55f : VehicleDriver.HandoffDistance(body.Profile);
                float curSpeed = body.Velocity.magnitude;
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 cuspFwd);
                float cuspDirSign = (body.CurrentLeg.ForceReverse || body.Reversing) ? -1f : 1f;
                bool passedCusp = gearChangeCusp &&
                                  distFinal <= 1.65f &&
                                  Vector2.Dot(body.CurrentLeg.DestPos - body.Pos, cuspFwd * cuspDirSign) < 0f &&
                                  curSpeed <= 0.78f;
                bool cuspSlowEnough = !gearChangeCusp || curSpeed <= 0.75f || distFinal <= 0.65f;
                if ((distFinal <= handoffDist && cuspSlowEnough) || passedCusp)
                {
                    VehicleNavLeg nextLeg = body.QueuedLegs[0];
                    body.QueuedLegs.RemoveAt(0);
                    bool turn = body.Profile.DriveType == VehicleDriveType.Wheeled && !gearChangeCusp &&
                                !body.CurrentLeg.FullSpeedArrival && !nextLeg.FullSpeedArrival && !nextLeg.ForceReverse &&
                                Vector2.Dot(cuspFwd, (nextLeg.DestPos - body.CurrentLeg.DestPos).normalized) < 0.866f;
                    if (ActivateLeg(vehicle, body, nextLeg) && body.HasActiveOrder)
                        body.EnteringQueuedTurn = turn;
                }
                return;
            }

            // Final leg in FullSpeedArrival mode (Mode 3): blast straight past target at full throttle for ~3.8 cells
            // (resetting distance on every new collision!), then smoothly brake to a halt once clear!
            if (body.CurrentLeg.FullSpeedArrival)
            {
                Vector2 toTarget = body.CurrentLeg.DestPos - body.Pos;
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 fwd);
                float moveSign = body.CurrentLeg.ForceReverse ? -1f : 1f;
                float aheadDot = Vector2.Dot(toTarget, fwd * moveSign);
                if (!body.PassedFullSpeedTarget && (distFinal < 1.35f || (aheadDot < -0.5f && distFinal < 4.5f)))
                {
                    body.PassedFullSpeedTarget = true;
                    body.FullSpeedPostPassDist = 0f;
                    body.PostPassTicks = 0;
                }
                if (body.PassedFullSpeedTarget)
                {
                    body.PostPassTicks++;
                    body.FullSpeedPostPassDist += Vector2.Distance(body.Pos, body.PrevPos);
                    if (body.FullSpeedPostPassDist >= 6.5f || body.PostPassTicks >= 220)
                    {
                        OrderBrakeStop(vehicle);
                    }
                }
                return;
            }

            // Final leg StopAtPose
            float speedAbs = body.Velocity.magnitude;
            Vector2 toDest = body.CurrentLeg.DestPos - body.Pos;
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 curFwd);
            float moveDirSign = (body.CurrentLeg.ForceReverse || body.Reversing) ? -1f : 1f;
            bool slightlyPassedDest = distFinal <= 1.45f && Vector2.Dot(toDest, curFwd * moveDirSign) < 0f;

            // Never complete mid-drift; let the physical handbrake slide come to a natural slow-down first!
            if (body.DriftPhase != ArrivalDriftPhase.None)
            {
                return;
            }

            float finalHeadingErrAbs = body.CurrentLeg.HasDestHeading
                ? Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg))
                : 0f;

            if (body.Profile.DriveType == VehicleDriveType.Tracked)
            {
                // Generous position tolerance after physical drift (<= 2.8c) or normal stop (<= 0.90c) -> ZERO micro-shuffling!
                bool settledDrift = body.CompletedArrivalDrift && speedAbs <= 0.65f;
                if (!body.AligningFinalHeading && ((distFinal <= 0.90f && speedAbs <= 0.48f) || (slightlyPassedDest && speedAbs <= 0.48f) || settledDrift))
                {
                    // Accept small residual heading deviation (<= 6.5 deg) cleanly so smooth small-angle roll-ins NEVER stop-and-twitch!
                    // Large-angle approaches (> 6.5 deg, e.g. 90-180 deg) still cleanly pivot in place onto DestHeadingDeg.
                    if (body.CurrentLeg.HasDestHeading && finalHeadingErrAbs > 6.5f)
                    {
                        body.AligningFinalHeading = true;
                        body.ForwardSpeed = 0f;
                        body.LateralSpeed = 0f;
                        body.Velocity = Vector2.zero;
                        return;
                    }
                    CompleteArrival(vehicle, body);
                    return;
                }

                if (body.AligningFinalHeading)
                {
                    if (finalHeadingErrAbs <= 2.0f && Mathf.Abs(body.YawRateDeg) <= 10f)
                    {
                        body.HeadingDeg = body.CurrentLeg.DestHeadingDeg;
                        body.YawRateDeg = 0f;
                        CompleteArrival(vehicle, body);
                    }
                }
            }
            else
            {
                float along = Vector2.Dot(toDest, curFwd) * (body.CurrentLeg.ForceReverse ? -1f : 1f);
                float arriveTol = along < distFinal * Mathf.Cos(80f * Mathf.Deg2Rad) ? 1.55f : 1.05f;
                bool settledDrift = body.CompletedArrivalDrift && speedAbs <= 0.65f;
                if ((distFinal <= arriveTol && speedAbs <= 0.50f) || (slightlyPassedDest && speedAbs <= 0.50f) || settledDrift)
                {
                    if (!body.CurrentLeg.AllowCollision && !settledDrift && finalHeadingErrAbs > 30f)
                    {
                        // Symmetric three-point turn. Equal outer arcs cancel the middle arc's displacement.
                        float half = finalHeadingErrAbs * 0.5f;
                        float split = Mathf.Asin(Mathf.Sin(half * Mathf.Deg2Rad) * 0.5f) * Mathf.Rad2Deg;
                        body.FirstTurnEnd = half + split;
                        body.LastTurnStart = half - split;
                        body.ParkingGear = Vector2.Dot(toDest, curFwd) >= 0f ? 1 : -1;
                        body.BackoffTicks = 0;
                        // Allow for the full steering arc plus braking and gear changes.
                        float arcLength = finalHeadingErrAbs * Mathf.Deg2Rad * body.Profile.MinTurnRadius;
                        int driveTicks = Mathf.CeilToInt(arcLength / (BaseParkingSpeed * FixedDt));
                        body.TrafficDeadline = Find.TickManager.TicksGame + Mathf.Clamp(driveTicks + 360, 600, 1800);
                        return;
                    }
                    CompleteArrival(vehicle, body);
                }
            }
        }

        private static void CompleteArrival(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            bool wasVfJob = body.FromVfGotoJob;
            body.ResetTransientNavigationState(clearBlockedAndHistory: false);
            body.ForwardSpeed = 0f;
            body.LateralSpeed = 0f;
            body.Velocity = Vector2.zero;
            body.YawRateDeg = 0f;

            SyncDiscreteVehicleState(vehicle, body);
            NotifyMoving(vehicle, body, false);

            if (wasVfJob && vehicle.vehiclePather != null && DelegatePatherArrived != null)
            {
                internalStopDeadGuard = true;
                try
                {
                    DelegatePatherArrived(vehicle.vehiclePather);
                }
                finally
                {
                    internalStopDeadGuard = false;
                }
            }
        }
    }
}
