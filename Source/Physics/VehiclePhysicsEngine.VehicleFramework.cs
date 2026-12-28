using RimWorld;
using RimWorld.Planet;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class VehiclePhysicsEngine
    {
        private static System.Action<JobDriver_Goto> TryExitMap;

        // VF orders an exit for the whole vehicle, but Goto only tests its center cell.
        private static bool ExitOnArrival(VehiclePathFollower __instance, VehiclePawn ___vehicle)
        {
            var vehicle = ___vehicle;
            if (vehicle.CurJob?.exitMapOnArrival != true || vehicle.jobs.curDriver is not JobDriver_Goto driver ||
                !vehicle.Spawned || vehicle.Faction != Faction.OfPlayer || MultiplayerOrders.Replica ||
                !SupportsPhysics(vehicle))
                return true;

            var map = vehicle.Map;
            if (vehicle.Position.OnEdge(map) || map.exitMapGrid.IsExitCell(vehicle.Position) ||
                !CaravanExitMapUtility.CanExitMapAndJoinOrCreateCaravanNow(vehicle))
                return true;

            var endRot = RefPatherEndRot(__instance);
            Rot4 rotation = endRot.IsValid ? (Rot4)endRot : vehicle.Rotation;
            foreach (var cell in vehicle.VehicleRect(vehicle.Position, rotation))
            {
                if (!cell.InBounds(map) || !map.exitMapGrid.IsExitCell(cell)) continue;
                TryExitMap(driver);
                return vehicle.Spawned;
            }
            return true;
        }

        // VehicleRaid Framework wraps Goto to set the final heading of an assault move.
        private static bool IsMoveJob(JobDef job) =>
            job == JobDefOf.Goto || job?.defName == "VRF_VanillaAssaultGoto";

        private static bool ShouldDeferToVanillaVf(VehiclePawn vehicle, LocalTargetInfo dest, PathEndMode peMode)
        {
            if (!dest.IsValid || vehicle?.Map == null)
            {
                return true;
            }
            if (peMode != PathEndMode.OnCell || vehicle.CurJob?.exitMapOnArrival == true || VehicleMapBridge.IsTransfer(vehicle))
            {
                return true;
            }
            if (dest.HasThing && dest.Thing != null)
            {
                return true;
            }
            IntVec3 cell = dest.Cell;
            if (VehicleMapBridge.CrossesFloor(vehicle, cell)) return true;
            // Home-map caravan departures use a travel duty without exitMapOnArrival.
            var duty = vehicle.mindState?.duty;
            if (duty?.def == DutyDefOf_Vehicles.TravelOrWaitVehicle && duty.focus.Cell == cell && vehicle.CurJob?.playerForced != true)
                return true;
            if (cell.x <= 1 || cell.z <= 1 || cell.x >= vehicle.Map.Size.x - 2 || cell.z >= vehicle.Map.Size.z - 2)
            {
                return true;
            }
            if (vehicle.CurJobDef != null && !IsMoveJob(vehicle.CurJobDef) && vehicle.CurJobDef.defName != "IdleVehicle")
            {
                return true;
            }
            // Fleet routing needs VF path nodes. Work trips treat prolonged low-speed manoeuvres as a stalled route.
            if (AutoDriving != null && vehicle.GetComp(UtilityVehicle) is ThingComp rig && AutoDriving.Invoke(rig, null) is true)
                return true;
            if (TripOfVehicle != null && vehicle.CurJob?.playerForced != true &&
                vehicle.Map.GetComponent(WorkTrips) is MapComponent trips && TripOfVehicle.Invoke(trips, new object[] { vehicle }) != null)
                return true;
            return false;
        }

        // VF can start the Goto job synchronously before it writes endRot.
#if NETFRAMEWORK
        private static void BeginOrder(VehiclePawn vehicle, IntVec3 gotoLoc, Rot8 rot,
            out (VehiclePathFollower, IntVec3, Rot8) __state)
        {
            __state = pendingOrder;
            pendingOrder = (vehicle.vehiclePather, gotoLoc, rot);
        }
#else
        private static bool BeginOrder(VehiclePathFollower __instance, in PathOrderData data, ref bool __result,
            out (VehiclePathFollower, IntVec3, Rot8) __state)
        {
            __state = pendingOrder;
            pendingOrder = (__instance, data.destination, data.endRotation);
            VehiclePawn vehicle = __instance.vehicle;
            IntVec3 cell = data.destination;
            if (!data.exitMapOnArrival && VehicleMapBridge.CrossesFloor(vehicle, cell) && SupportsPhysics(vehicle))
            {
                if (VehicleOrderUI.QueueHeld && Bodies.TryGetValue(vehicle, out var moving) &&
                    (moving.HasActiveOrder || moving.RampTrip))
                {
                    __result = MultiplayerOrders.Submit(vehicle, new VehicleNavLeg
                    {
                        DestPos = new Vector2(cell.x + 0.5f, cell.z + 0.5f),
                        HasDestHeading = data.endRotation.IsValid,
                        DestHeadingDeg = data.endRotation.IsValid ? data.endRotation.AsAngle : 0f
                    }, true);
                    return false;
                }
                return true;
            }
            if (vehicle.CurJobDef != JobDefOf.Goto || !Bodies.TryGetValue(vehicle, out var body) ||
                body.MoveOwner != VehicleMoveOwner.Physics || !body.FromVfGotoJob || !body.HasActiveOrder ||
                !KeyBindingDefOf.QueueOrder.IsDownEvent || !SupportsPhysics(vehicle))
                return true;

            // VF drains its queue only while following a native path.
            if (data.exitMapOnArrival || ShouldDeferToVanillaVf(vehicle, cell, PathEndMode.OnCell))
                return true;

            __result = OrderMoveLeg(vehicle, new VehicleNavLeg
            {
                DestPos = new Vector2(cell.x + 0.5f, cell.z + 0.5f),
                HasDestHeading = data.endRotation.IsValid,
                DestHeadingDeg = data.endRotation.IsValid ? data.endRotation.AsAngle : 0f
            }, appendQueue: true, fromVfGoto: true);
            if (__result)
            {
                RefPatherDest(__instance) = cell;
                RefPatherEndRot(__instance) = data.endRotation;
            }
            return false;
        }

        private static void ConsumeRampOrder(VehiclePathFollower __instance, in PathOrderData data, bool __result)
        {
            if (__result && VehicleMapBridge.CrossesFloor(__instance.vehicle, data.destination) && SupportsPhysics(__instance.vehicle))
                VehicleOrderUI.ConsumeOrderModifiers(__instance.vehicle);
        }

        private static bool RampContacts(VehiclePawn vehicle, out VehiclePhysicsBody body) =>
            Bodies.TryGetValue(vehicle, out body) && body.RampTrip && body.MoveOwner == VehicleMoveOwner.VanillaVf &&
            SmoothVehicleMod.Settings.EntityCollisionActive && VehicleMod.settings.main.runOverPawns && !MultiplayerOrders.Replica;

        private static bool AllowRampWarning(Pawn pawn, VehiclePawn vehicle) =>
            !RampContacts(vehicle, out var body) || pawn is VehiclePawn || body.Damage.PawnScale(vehicle, pawn) > 0f;

        private static bool CheckRampStep(VehiclePathFollower __instance)
        {
            var vehicle = __instance.vehicle;
            if (__instance.Waiting || __instance.RequestStatus == VehiclePathFollower.PathRequestStatus.Calculating ||
                __instance.curPath == null || !RampContacts(vehicle, out var body) ||
                !vehicle.Position.AdjacentTo8Way(__instance.nextCell)) return true;

            int tick = Find.TickManager.TicksGame;
            if (tick < body.YieldUntil) return false;
            if (VehicleEntityCollision.ClearRampStep(vehicle, body, __instance.nextCell, tick))
            {
                body.TrafficDeadline = 0;
                return true;
            }
            if (body.TrafficDeadline == 0) body.TrafficDeadline = tick + 480;
            body.YieldUntil = tick + 8;
            if (tick >= body.TrafficDeadline) __instance.PatherFailed();
            return false;
        }
#endif
        private static void EndOrder((VehiclePathFollower, IntVec3, Rot8) __state) => pendingOrder = __state;

        private static bool StartPath_Prefix(VehiclePathFollower __instance, VehiclePawn ___vehicle, LocalTargetInfo dest, PathEndMode peMode, bool ignoreReachability)
        {
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = ___vehicle;
            if (vehicle == null)
            {
                return true;
            }

            if (MultiplayerOrders.Replica) return true;
            DirectDriving.ReleaseForOrder(vehicle);
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned || !vehicle.Drafted || !vehicle.CanMoveFinal || ShouldDeferToVanillaVf(vehicle, dest, peMode))
            {
                bool ramp = vehicle.Spawned && dest.IsValid && VehicleMapBridge.CrossesFloor(vehicle, dest.Cell) && SupportsPhysics(vehicle);
                if (ramp) EnsureInitialized(vehicle);
                if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody existing))
                {
                    if (existing.HasActiveOrder || existing.IsActiveOrCoasting)
                    {
                        if (vehicle.Spawned && existing.LastMap == vehicle.Map && !VehicleHeadingEngine.InExternalFlight(vehicle))
                        {
                            SyncDiscreteVehicleState(vehicle, existing);
                        }
                        OrderBrakeStop(vehicle);
                        existing.BrakingToHalt = false;
                        existing.Velocity = Vector2.zero;
                        existing.ForwardSpeed = 0f;
                        existing.LateralSpeed = 0f;
                        existing.YawRateDeg = 0f;
                        existing.SuspensionOffset = Vector2.zero;
                        existing.SuspensionVel = Vector2.zero;
                    }
                    existing.RampTrip = ramp;
                    existing.YieldUntil = existing.TrafficDeadline = 0;
                    existing.MoveOwner = VehicleMoveOwner.VanillaVf;
                    NotifyMoving(vehicle, existing, false);
                    existing.HasContinuousPose = false;
                    existing.EnabledEpoch = physicsEnabledEpoch;
                }
                return true;
            }

            VehiclePhysicsBody body = EnsureInitialized(vehicle);
            if (body.BoggedInDeepWater)
            {
                Messages.Message(string.Format("VehiclePhysics_Stuck".TranslateSimple(), vehicle.LabelShort), vehicle, MessageTypeDefOf.RejectInput, false);
                body.MoveOwner = VehicleMoveOwner.None;
                if (vehicle.jobs?.curDriver is JobDriver_IdleVehicle || vehicle.CurJobDef?.defName == "IdleVehicle")
                {
                    StopVfPathSilently(__instance);
                }
                else
                {
                    __instance.PatherFailed();
                }
                return false;
            }

            Vector3 targetVec3 = dest.HasThing && dest.Thing != null && !dest.Thing.Destroyed && dest.Thing.Spawned
                ? dest.Thing.DrawPos
                : dest.CenterVector3;
            Vector2 destPos = new Vector2(targetVec3.x, targetVec3.z);
            Rot8 endRot = pendingOrder.Pather == __instance && dest.Cell == pendingOrder.Cell
                ? pendingOrder.Rotation : RefPatherEndRot(__instance);
            float? endHeading = endRot.IsValid ? endRot.AsAngle : (float?)null;

            if (OrderStopAtPose(vehicle, destPos, endHeading, fromVfGoto: true))
            {
                RefPatherDest(__instance) = dest;
                body.MoveOwner = VehicleMoveOwner.Physics;
                body.HasContinuousPose = true;
                return false;
            }

            body.MoveOwner = VehicleMoveOwner.VanillaVf;
            body.HasContinuousPose = false;
            return true;
        }

        private static bool PatherTick_Prefix(VehiclePathFollower __instance, VehiclePawn ___vehicle)
        {
            if (MultiplayerOrders.Replica) return true;
            // VF calls PatherTick immediately after TickHandlers. Avoid re-patching
            // the occupied-handler loop rewritten by squad aircraft mods.
            VehicleCrewEffects.TickCrewStuns(___vehicle);
            if (MultiplayerOrders.HostAuthoritative) Bootstrap.SyncTurretsToContinuousHullMainThread(___vehicle);
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = ___vehicle;
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned)
            {
                // Discard the takeoff pose once. The first ground tick reads the actual landing cell.
                if (VehicleHeadingEngine.InExternalFlight(vehicle) &&
                    Bodies.TryGetValue(vehicle, out var airborne) && airborne.Initialized)
                {
                    EndPhysicsMotion(vehicle);
                    InvalidateGroundPose(vehicle);
                }
                return true;
            }

            VehiclePhysicsBody body = EnsureInitialized(vehicle);
            int curTick = Find.TickManager?.TicksGame ?? 0;

            if (body.MoveOwner == VehicleMoveOwner.VanillaVf)
            {
                Vector3 tc = vehicle.TrueCenter();
                body.Pos = new Vector2(tc.x, tc.z);
                body.PrevPos = body.Pos;
                body.HeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
                body.PrevHeadingDeg = body.HeadingDeg;
                body.Velocity = Vector2.zero;
                body.ForwardSpeed = 0f;
                body.LateralSpeed = 0f;
                body.YawRateDeg = 0f;

                if (IsVanillaVfMoving(__instance))
                {
                    body.HasContinuousPose = false;
                    body.LastTickSimulated = curTick;
                    return true;
                }

                body.MoveOwner = VehicleMoveOwner.None;
                body.RampTrip = false;
                body.HasContinuousPose = true;
            }
            else if (body.MoveOwner == VehicleMoveOwner.None && !body.IsActiveOrCoasting && IsVanillaVfMoving(__instance))
            {
                Vector3 tc = vehicle.TrueCenter();
                body.Pos = new Vector2(tc.x, tc.z);
                body.PrevPos = body.Pos;
                body.HeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
                body.PrevHeadingDeg = body.HeadingDeg;
                body.Velocity = Vector2.zero;
                body.ForwardSpeed = 0f;
                body.LateralSpeed = 0f;
                body.YawRateDeg = 0f;
                body.MoveOwner = VehicleMoveOwner.VanillaVf;
                body.HasContinuousPose = false;
                body.LastTickSimulated = curTick;
                return true;
            }
            else if (body.MoveOwner == VehicleMoveOwner.None && !body.IsActiveOrCoasting &&
                     (!body.HasContinuousPose || (vehicle.VehicleDef.graphicData.drawRotated &&
                       Rot8.FromAngle(body.HeadingDeg) != vehicle.FullRotation)))
            {
                Vector3 tc = vehicle.TrueCenter();
                body.Pos = new Vector2(tc.x, tc.z);
                body.PrevPos = body.Pos;
                body.HeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
                body.PrevHeadingDeg = body.HeadingDeg;
                body.HasContinuousPose = true;
            }

            if (body.LastTickSimulated == curTick)
            {
                return false;
            }
            body.LastTickSimulated = curTick;

            if (MultiplayerOrders.Networked) body.Driver?.CheckTimeout(vehicle, curTick);
            if (MultiplayerOrders.Active)
            {
                Bootstrap.SyncTurretsToContinuousHullMainThread(vehicle);
            }
            VehicleEntityCollision.TickActiveKnockbacks(curTick);

            if (vehicle.stances?.stunner?.Stunned == true)
            {
                StepSuspensionSpring(body, FixedDt);
                return false;
            }

            // Raid AI can replace Goto with Wait_Combat without stopping the vehicle pather.
            if (body.HasActiveOrder && (!vehicle.Drafted || !vehicle.CanMoveFinal ||
                (body.FromVfGotoJob && vehicle.CurJobDef == JobDefOf.Wait_Combat)))
            {
                OrderBrakeStop(vehicle);
            }

            if (body.IsActiveOrCoasting || DirectDriving.HasInput(vehicle))
            {
                StepBodyTick(vehicle, body, curTick);
                return false;
            }

            // Update stationary engine power state: 0% when engine off (undrafted/disabled), 12% idling when drafted & ready!
            if (body.BoggedInDeepWater && curTick - body.LastStationaryTerrainTick >= 15)
            {
                body.LastStationaryTerrainTick = curTick;
                body.CachedStationaryTerrain = VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, body.Pos, body.Profile.DriveType);
                if (!body.CachedStationaryTerrain.IsDeepWater)
                {
                    body.BoggedInDeepWater = false; // Rescued via bridge/terrain change!
                }
            }

            bool engineRunning = UpdateStationaryEnginePower(vehicle, body);

            // Stationary idle exhaust, damaged-engine smoke/sparks, and dynamic engine audio (cached terrain sample every 15 ticks!)
            if (vehicle.Drafted || body.Profile.EngineHealth < 0.72f)
            {
                RefreshProfileIfNeeded(vehicle, body);
                if (curTick - body.LastStationaryTerrainTick >= 15)
                {
                    body.LastStationaryTerrainTick = curTick;
                    body.CachedStationaryTerrain = SmoothVehicleMod.Settings.TerrainGripActive
                        ? VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, body.Pos, body.Profile.DriveType)
                        : new TerrainPhysicsSample(1f, 1f, 1f);
                }
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 idleRight, out Vector2 idleFwd);
                VehicleVfxAndAudio.TickVehicleAtmosphere(vehicle, body, body.Profile, body.CachedStationaryTerrain, idleRight, idleFwd, curTick, engineRunning);
            }

            // Even when parked/stationary, keep any prone pawn pinned under the hull from standing up & apply static weight pressure!
            if (VehicleEntityCollision.DueForIdleCheck(vehicle, curTick) && SmoothVehicleMod.Settings.EntityCollisionActive && VehicleMod.settings.main.runOverPawns)
            {
                RefreshProfileIfNeeded(vehicle, body);
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 sRight, out Vector2 sFwd);
                VehicleEntityCollision.StepEntityCollisions(vehicle, body, body.Profile, body.Pos, body.HeadingDeg, sRight, sFwd, curTick, out _, out _, out _, out _);
            }

            body.PrevPos = body.Pos;
            body.PrevHeadingDeg = body.HeadingDeg;
            return false;
        }

        private static void StopDead_Prefix(VehiclePathFollower __instance, VehiclePawn ___vehicle)
        {
            if (___vehicle == null) return;
            VehiclePawn vehicle = ___vehicle;
            if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.Initialized)
            {
                if (body.MoveOwner == VehicleMoveOwner.VanillaVf)
                {
                    // VF sends MoveStart before a path exists, but StopDead only notifies for a completed path.
                    if (vehicle.Spawned && __instance.curPath == null && IsVanillaVfMoving(__instance))
                        vehicle.EventRegistry[VehicleEventDefOf.MoveStop].ExecuteEvents();
                    if (internalStopDeadGuard) return;
                    if (vehicle.Spawned)
                    {
                        Vector3 tc = vehicle.TrueCenter();
                        body.Pos = new Vector2(tc.x, tc.z);
                        body.PrevPos = body.Pos;
                        body.HeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
                        body.PrevHeadingDeg = body.HeadingDeg;
                        body.Velocity = Vector2.zero;
                        body.ForwardSpeed = 0f;
                        body.LateralSpeed = 0f;
                        body.YawRateDeg = 0f;
                        body.HasContinuousPose = true;
                    }
                    body.MoveOwner = VehicleMoveOwner.None;
                    body.RampTrip = false;
                    return;
                }
                if (!internalStopDeadGuard && (!vehicle.Spawned || !vehicle.Drafted || !vehicle.CanMoveFinal || body.FromVfGotoJob))
                {
                    OrderBrakeStop(vehicle);
                }
            }
        }

        private static bool PatherFailed_Prefix(VehiclePathFollower __instance, VehiclePawn ___vehicle)
        {
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = ___vehicle;
            if (vehicle == null || !Enabled || !SupportsPhysics(vehicle))
            {
                return true;
            }
            if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.MoveOwner == VehicleMoveOwner.VanillaVf)
            {
                return true;
            }
            if (vehicle.jobs?.curDriver is JobDriver_IdleVehicle || vehicle.CurJobDef?.defName == "IdleVehicle")
            {
                StopVfPathSilently(__instance);
                return false;
            }
            return true;
        }

        private static void AwaitOrders_TryGiveJob_Prefix()
        {
            inJobGiverAwaitOrders = true;
        }

        private static void AwaitOrders_TryGiveJob_Postfix()
        {
            inJobGiverAwaitOrders = false;
        }

        private static bool EngageBrakes_Prefix(VehiclePathFollower __instance, VehiclePawn ___vehicle)
        {
            EnsureEnabledEpochSynced();
            if (___vehicle == null || !SupportsPhysics(___vehicle))
            {
                return true;
            }
            if (Bodies.TryGetValue(___vehicle, out VehiclePhysicsBody body) &&
                body.MoveOwner == VehicleMoveOwner.VanillaVf)
            {
                return true;
            }
            if (inJobGiverAwaitOrders &&
                body != null &&
                (body.HasActiveOrder || DirectDriving.Controls(___vehicle)))
            {
                return false;
            }
            if (body?.BrakingToHalt == true && body.HandbrakeCells >= 0)
                return false;
#if !NETFRAMEWORK
            bool handbrake = !inJobGiverAwaitOrders && body?.HasActiveOrder == true && VehicleMod.settings.main.useHandBrakes;
            OrderBrakeStop(___vehicle);
            if (handbrake && body.BrakingToHalt)
                body.HandbrakeCells = 0;
#else
            OrderBrakeStop(___vehicle);
#endif
            ___vehicle.EventRegistry[VehicleEventDefOf.Braking].ExecuteEvents();
            return false;
        }

        internal static void EndPhysicsMotion(VehiclePawn __instance)
        {
            DirectDriving.Release(__instance);
            if (Bodies.TryGetValue(__instance, out var body))
            {
                body.HasContinuousPose = false;
                NotifyMoving(__instance, body, false);
            }
        }

        private static void InvalidateGroundPose(VehiclePawn __instance)
        {
            if (!Bodies.TryGetValue(__instance, out var body)) return;
            body.Initialized = false;
            body.HasContinuousPose = false;
            body.LastMap = null;
            body.Zones = null;
            body.ResetTransientNavigationState(clearBlockedAndHistory: true);
        }

        // Parking can finish in the current cell without VF issuing a path or changing Rot8.
        private static void ParkingCompleted_Postfix(VehicleComp __instance)
        {
            if (__instance.Vehicle is { Spawned: true } vehicle)
                InvalidateGroundPose(vehicle);
        }

        private static void NotifyTeleported_Postfix(VehiclePathFollower __instance, VehiclePawn ___vehicle)
        {
            if (___vehicle == null)
            {
                return;
            }
            DirectDriving.Release(___vehicle);
            if (Bodies.TryGetValue(___vehicle, out VehiclePhysicsBody body))
            {
                Vector3 tc = ___vehicle.TrueCenter();
                body.Pos = new Vector2(tc.x, tc.z);
                body.PrevPos = body.Pos;
                body.HeadingDeg = VehicleHeadingEngine.ClampAngle360(___vehicle.FullRotation.AsAngle);
                body.PrevHeadingDeg = body.HeadingDeg;
                body.Velocity = Vector2.zero;
                body.ForwardSpeed = 0f;
                body.LateralSpeed = 0f;
                body.YawRateDeg = 0f;
                body.SuspensionOffset = Vector2.zero;
                body.SuspensionVel = Vector2.zero;
                body.ResetTransientNavigationState(clearBlockedAndHistory: true);
                body.LastMap = ___vehicle.Map;
                NotifyMoving(___vehicle, body, false);
            }
        }

        private static void PatherMoving_Postfix(VehiclePathFollower __instance, VehiclePawn ___vehicle, ref bool __result)
        {
            if (internalVfMovingCheckGuard)
            {
                return;
            }
            if (!__result && ___vehicle != null && IsPhysicsMoving(___vehicle))
            {
                __result = true;
            }
        }

        private static bool Tweener_TweenedPosRoot_Prefix(VehicleTweener __instance, ref Vector3 __result)
        {
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = RefTweenerVehicle(__instance);
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned) return true;
            if (!Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) ||
                !body.Initialized ||
                !body.HasContinuousPose ||
                body.MoveOwner == VehicleMoveOwner.VanillaVf ||
                body.LastMap != vehicle.Map ||
                body.EnabledEpoch != physicsEnabledEpoch)
            {
                return true;
            }

            float y = vehicle.def.Altitude;
            __result = new Vector3(body.Pos.x + body.SuspensionOffset.x, y, body.Pos.y + body.SuspensionOffset.y);
            return false;
        }

        private static bool Tweener_PreDrawPosCalculation_Prefix(VehicleTweener __instance)
        {
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = RefTweenerVehicle(__instance);
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned) return true;
            if (!Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) ||
                !body.Initialized ||
                !body.HasContinuousPose ||
                body.MoveOwner == VehicleMoveOwner.VanillaVf ||
                body.LastMap != vehicle.Map ||
                body.EnabledEpoch != physicsEnabledEpoch)
            {
                return true;
            }

            if (MultiplayerOrders.Active && !MultiplayerOrders.Interface)
            {
                __instance.ResetTweenedPosToRoot();
                return false;
            }

            int frame = RealTime.frameCount;
            if (RefTweenerLastFrame(__instance) == frame)
            {
                return false;
            }
            float y = vehicle.def.Altitude;
            Vector3 cur = new Vector3(body.Pos.x + body.SuspensionOffset.x, y, body.Pos.y + body.SuspensionOffset.y);
            if (DrivePreview.Vehicle == vehicle && MultiplayerOrders.LocalInput)
                cur += DrivePreview.Offset;
            RefTweenerLastPos(__instance) = RefTweenerPos(__instance);
            RefTweenerPos(__instance) = cur;
            RefTweenerLastFrame(__instance) = frame;
            return false;
        }
    }
}
