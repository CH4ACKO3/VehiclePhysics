using System;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Collections.Generic;
#if NETFRAMEWORK
using IPathPromise = CH4AcKO3.VehicleTurretStabilizer.LegacyPathRequest;
#else
using CoreLib.PathFinding;
#endif
using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class VehiclePhysicsEngine
    {
        // Disposing an unfinished VF receipt calls JobHandle.Complete. Retire it without waiting.
        private static readonly Queue<((int map, VehicleDef def) key, IPathPromise request)> retiredPaths = new();
        // VF reuses one snapshot and two summed-area tables per map and vehicle definition.
        private static readonly Dictionary<(int map, VehicleDef def), IPathPromise> activeSearches = new();

        // Warm one VF grid at load without issuing an order or keeping the route.
        internal static void WarmPathFinder()
        {
#if !NETFRAMEWORK
            if (!Enabled) return;
            try
            {
                foreach (var map in Find.Maps)
                {
                    var system = map.GetCachedMapComponent<VehiclePathingSystem>();
                    var finder = system?.PathFinder;
                    if (finder == null || finder is VehiclePathFinder) continue;
                    foreach (var vehicle in VehiclesOn(map))
                    {
                        if (!vehicle.Spawned || !SupportsPhysics(vehicle)) continue;
                        var key = (map.uniqueID, vehicle.VehicleDef);
                        var grid = system[vehicle.VehicleDef].VehiclePathGrid;
                        foreach (var offset in GenAdj.CardinalDirections)
                        {
                            var end = vehicle.Position + offset;
                            if (!grid.Walkable(end)) continue;
                            var ctx = PathSettings.For(vehicle);
                            ctx.search = PathSettings.GridSetting.None;
                            var request = finder.RequestPath(vehicle.Position.ToPathNode(), end.ToPathNode(), ctx);
                            if (request == null) break;
                            activeSearches[key] = request;
                            retiredPaths.Enqueue((key, request));
                            return;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[VehiclePhysics] Path finder warmup skipped: {ex.Message}");
            }
#endif
        }

        internal static void ReclaimPaths()
        {
            int count = Math.Min(retiredPaths.Count, 8);
            while (count-- > 0)
            {
                var (key, request) = retiredPaths.Dequeue();
                ReleasePath(key, request);
            }
        }

        private sealed class RouteJob(VehiclePawn vehicle, VehiclePhysicsBody body, int serial, VehicleNavLeg leg)
        {
            internal readonly VehiclePawn Vehicle = vehicle;
            internal readonly VehiclePhysicsBody Body = body;
            internal readonly int Serial = serial;
            internal readonly VehicleNavLeg Leg = leg;
            internal readonly (int, VehicleDef) Key = (vehicle.Map.uniqueID, vehicle.VehicleDef);
            internal IPathPromise Request;
            internal bool Cancelled;
        }

        private static readonly List<RouteJob> networkRoutes = new();

        internal static void PumpRoutes()
        {
            if (networkRoutes.Count == 0 || !MultiplayerOrders.Interface || !MultiplayerOrders.Host) return;
            for (int i = 0; i < networkRoutes.Count; i++)
            {
                var job = networkRoutes[i];
                var v = job.Vehicle;
                if (job.Cancelled || !v.Spawned || v.Map.uniqueID != job.Key.Item1 || job.Serial != job.Body.RouteSerial)
                {
                    if (job.Request != null) ReleasePath(job.Key, job.Request);
                    networkRoutes.RemoveAt(i--);
                    continue;
                }
                if (job.Request == null)
                {
                    if (activeSearches.ContainsKey(job.Key)) continue;
                    var dest = new IntVec3((int)job.Leg.DestPos.x, 0, (int)job.Leg.DestPos.y);
                    job.Request = RequestRoute(v, dest, job.Leg.AllowCollision);
                    if (job.Request != null) activeSearches[job.Key] = job.Request;
                }
                if (job.Request != null && !job.Request.IsCompleted) continue;
                networkRoutes.RemoveAt(i);
                int[] indices = Array.Empty<int>();
                if (job.Request != null)
                {
                    try
                    {
                        var path = job.Request.GetPath();
#if !NETFRAMEWORK
                        using var lease = path as IDisposable;
                        if (path != null && path.IsValid)
#else
                        if (path != null && path.Found)
#endif
                        {
                            var nodes = path.Nodes;
                            indices = new int[nodes.Count];
                            for (int j = 0; j < indices.Length; j++)
                            {
                                var n = nodes[nodes.Count - j - 1];
#if !NETFRAMEWORK
                                indices[j] = v.Map.cellIndices.CellToIndex(new IntVec3(n.x, 0, n.y));
#else
                                indices[j] = v.Map.cellIndices.CellToIndex(n);
#endif
                            }
                        }
                    }
                    finally { ReleasePath(job.Key, job.Request); }
                }
                MultiplayerOrders.Route(v, job.Serial, indices);
                break;
            }
        }

        private static IPathPromise RequestRoute(VehiclePawn vehicle, IntVec3 end, bool breach)
        {
            var system = vehicle.Map.GetCachedMapComponent<VehiclePathingSystem>();
#if NETFRAMEWORK
            var finder = system?[vehicle.VehicleDef].VehiclePathFinder;
            return finder == null ? null : new LegacyPathRequest(finder, vehicle, end, breach);
#else
            // VF v2 returns an empty receipt for invalid destinations. Calling GetPath on it logs an error.
            var finder = system?.PathFinder;
            if (finder == null || !end.InBounds(vehicle.Map)) return null;
            if (finder is not VehiclePathFinder && (end == vehicle.Position ||
                (!breach && !system[vehicle.VehicleDef].VehiclePathGrid.Walkable(end)))) return null;
            var ctx = PathSettings.For(vehicle);
            ctx.search = breach ? PathSettings.GridSetting.BreachWalls : PathSettings.GridSetting.None;
            ctx.rotation = vehicle.FullRotation;
            return finder.RequestPath(vehicle.Position.ToPathNode(), end.ToPathNode(), ctx);
#endif
        }

        private static void ReleasePath((int map, VehicleDef def) key, IPathPromise request)
        {
            if (!request.IsCompleted)
            {
                retiredPaths.Enqueue((key, request));
                return;
            }
            if (activeSearches.TryGetValue(key, out var current) && ReferenceEquals(current, request))
                activeSearches.Remove(key);
            request.Dispose();
        }

        private static void CheckRoute(VehiclePawn vehicle, VehiclePhysicsBody body, int tick)
        {
            // A map edit can relocate the pawn without updating the continuous pose.
            IntVec3 cell = vehicle.Position;
            if (cell != body.LastRouteCell && cell != new IntVec3(Mathf.FloorToInt(body.Pos.x), 0, Mathf.FloorToInt(body.Pos.y)))
            {
                body.Pos += new Vector2(cell.x - body.LastRouteCell.x, cell.z - body.LastRouteCell.z);
            }
            bool displaced = (body.Pos - body.LastRoutePos).sqrMagnitude >= 1f;
            bool speedChanged = Mathf.Abs(body.ForwardSpeed - body.LastRouteSpeed) > 2f;
            if (body.BackoffTicks > 0 && !displaced) return;
            if (!displaced && !speedChanged && tick < body.NextRouteCheck) return;
            body.NextRouteCheck = tick + (body.WaitingForRoute ? 30 : 10);

            if (!displaced && !speedChanged && tick < body.NextReplan)
            {
                // While stranded, detect a reopened straight path without repeating a full map search.
                if (!body.WaitingForRoute || (body.CurrentLeg.DestPos - body.Pos).sqrMagnitude > 48f * 48f ||
                    body.Route.Count == 0 || RouteBlocked(vehicle, body, 48f)) return;
            }
            if (!displaced && !body.WaitingForRoute)
            {
                float speed = Mathf.Abs(body.ForwardSpeed);
                float horizon = Mathf.Clamp(10f + speed * speed / Mathf.Max(1f, body.Profile.MaxBrakeDecel), 14f, 32f);
                if (!RouteBlocked(vehicle, body, horizon)) return;
            }

            body.PullForward = false;
            body.BackoffTicks = body.ReverseLockTicks = 0;
            body.AligningFinalHeading = false;
            body.EnteringQueuedTurn = false;
            if (Mathf.Abs(body.ForwardSpeed) > 4f && !body.ApproachingVehicle)
            {
                body.WaitingForRoute = true;
                body.NextRouteCheck = body.NextReplan = tick + 2;
                return;
            }
            body.WaitingForRoute = !BuildSmoothWaypoints(vehicle, body, body.CurrentLeg, body.QueuedLegs.Count == 0);
            if (body.Planning != null) return;
            body.SearchDeadline = 0;
            if (body.WaitingForRoute) VehicleTraffic.StartWait(body, tick);
            body.NextReplan = tick + (body.WaitingForRoute ? 180 : body.ApproachingVehicle ? 10 : 45);
        }

        private static bool RouteBlocked(VehiclePawn vehicle, VehiclePhysicsBody body, float horizon)
        {
            Vector2 start = body.Pos;
            for (int i = body.Route.Index; i < body.Route.Count && horizon > 0f; i++)
            {
                Vector2 delta = body.Route[i] - start;
                float length = delta.magnitude;
                if (length < 0.1f) continue;
                // When braking alongside the final point, a corridor aimed at it turns the
                // hull sideways. Keep checking the actual swept pose in StepBodyTick instead.
                if (i == body.Route.Count - 1 && i == body.Route.Index && body.QueuedLegs.Count == 0 &&
                    body.Profile.DriveType == VehicleDriveType.Wheeled && length <= 1.55f &&
                    body.Route[i] == body.CurrentLeg.DestPos)
                {
                    VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 forward);
                    float along = Vector2.Dot(delta, forward) * (body.CurrentLeg.ForceReverse ? -1f : 1f);
                    if (along < length * Mathf.Cos(80f * Mathf.Deg2Rad)) return false;
                }
                Vector2 end = length > horizon ? start + delta * (horizon / length) : body.Route[i];
                if (!VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, start, end,
                    body.Profile.HalfWidth, body.Profile.HalfLength, 0f, body.OverrideCrushThingIds)) return true;
                horizon -= length;
                start = end;
            }
            return false;
        }

        private static bool BuildSmoothWaypoints(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehicleNavLeg leg,
            bool isFinalLeg)
        {
            body.Route.Clear();
            body.ApproachingVehicle = false;

            Map map = vehicle.Map;
            Vector2 startPos = body.Pos;
            Vector2 destPos = leg.DestPos;
            float hw = body.Profile.HalfWidth;
            float hl = body.Profile.HalfLength;

            // Keep the real hull clearance when driving alongside or away from a wall.
            Vector2 direction = (destPos - startPos).normalized;
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out var side, out _);
            var clearance = VehicleOBBCollision.CheckPose(map, vehicle, startPos, body.HeadingDeg, hw + 0.48f, hl);
            float? departureHeading = clearance.HitThing is Building &&
                Vector2.Dot(side, direction) * Vector2.Dot(side, clearance.PushNormal) >= -0.01f
                ? body.HeadingDeg : null;

            bool parking = isFinalLeg && leg.HasDestHeading && !leg.AllowCollision && !leg.ForceReverse &&
                !leg.FullSpeedArrival && leg.TargetThing == null && !SmoothVehicleMod.Settings.enableArrivalHandbrakeDrift &&
                (destPos - startPos).sqrMagnitude > 64f;
            // Tracked vehicles can face the requested direction in place if there is room to pivot.
            float pivot = Mathf.Sqrt(hw * hw + hl * hl) + 0.5f;
            bool approach = parking && (body.Profile.DriveType == VehicleDriveType.Wheeled ||
                VehicleOBBCollision.CheckPose(map, vehicle, destPos, 0f, pivot, pivot).Kind != ObbHitKind.Clear);
            if (!leg.AllowCollision && (destPos - startPos).sqrMagnitude > 64f * 64f)
            {
                BeginSearch(body, PlanRoute(vehicle, body, leg, isFinalLeg, approach, null, departureHeading));
                return false;
            }
            if (approach &&
                LocalVehiclePlanner.TryPark(vehicle, body, leg, startPos, body.HeadingDeg))
            {
                body.Route.LocalDetour = true;
                return true;
            }

            // In AllowCollision mode, direct straight line through buildings/rock is allowed unless impassable water/map-edge blocks it!
            HashSet<int> overrideIds = body.OverrideCrushThingIds.Count > 0 ? body.OverrideCrushThingIds : null;
            bool directClear = leg.AllowCollision
                ? IsCorridorFreeOfImpassableTerrain(map, startPos, destPos)
                : VehicleOBBCollision.IsCorridorClear(map, vehicle, startPos, destPos, hw, hl, 0.48f, overrideIds, departureHeading);

            if (!directClear && leg.ForceReverse && !leg.AllowCollision)
            {
                Vector2 deltaRev = destPos - startPos;
                float distRev = deltaRev.magnitude;
                if (distRev > 0.35f)
                {
                    Vector2 dirRev = deltaRev / distRev;
                    Vector2 pullPos = startPos + dirRev * Mathf.Min(1.25f, distRev * 0.5f);
                    if (VehicleOBBCollision.IsStrictlySeparatingMove(
                            map, vehicle, startPos, body.HeadingDeg, pullPos, body.HeadingDeg, hw, hl, false, overrideIds) &&
                        VehicleOBBCollision.IsCorridorClear(map, vehicle, pullPos, destPos, hw, hl, 0.35f, overrideIds))
                    {
                        directClear = true;
                    }
                }
            }

            if (directClear)
            {
                AppendWithWheeledApproachPrePoint(map, vehicle, body, startPos, destPos, leg, isFinalLeg);
                return true;
            }

            // Moving traffic needs a different response from a parked vehicle or a wall.
            Vector2? obstacle = null;
            if (!leg.AllowCollision &&
                TryBuildVehicleBypassDetour(map, vehicle, body, startPos, destPos, hw, hl, overrideIds, leg, isFinalLeg, out bool wait, out obstacle))
            {
                return !wait;
            }

            BeginSearch(body, PlanRoute(vehicle, body, leg, isFinalLeg, approach, obstacle));
            return false;
        }

        // Exclude pause time without scaling the search allowance with game speed.
        private static long pauseStart, pausedTime;
        private static long SearchTime => MultiplayerOrders.Active ? Find.TickManager.TicksGame : (pauseStart != 0 ? pauseStart : Stopwatch.GetTimestamp()) - pausedTime;

        internal static void UpdateSearchClock(bool paused)
        {
            if (paused == (pauseStart != 0)) return;
            if (paused) pauseStart = Stopwatch.GetTimestamp();
            else
            {
                pausedTime += Stopwatch.GetTimestamp() - pauseStart;
                pauseStart = 0;
            }
        }

        private static void BeginSearch(VehiclePhysicsBody body, IEnumerable<bool> plan)
        {
            if (body.SearchDeadline == 0)
            {
                body.SearchDeadline = SearchTime + (MultiplayerOrders.Active ? 180 : Stopwatch.Frequency * 3 / 2);
                body.Retried = false;
            }
            body.NoPath = false;
            body.Planning = plan.GetEnumerator();
        }

        // Share the main-thread allowance across vehicles and accelerated game ticks.
        // A running slice cannot be interrupted, so also cap the work in each slice.
        private static int planningFrame = -1, frameRequests;
        private static long planningTime, sliceStart;
        private static readonly long FrameBudget = Stopwatch.Frequency / 800; // 1.25 ms
        private static readonly long SliceBudget = Stopwatch.Frequency / 4000; // 0.25 ms

        private static int workUnits;
        private static bool SliceUsed()
        {
            if (MultiplayerOrders.Active) return ++workUnits >= 8;
            long elapsed = Stopwatch.GetTimestamp() - sliceStart;
            return elapsed >= SliceBudget || planningTime + elapsed >= FrameBudget;
        }

        private static void AdvancePlan(VehiclePawn vehicle, VehiclePhysicsBody body, int tick)
        {
            if (planningFrame != Time.frameCount)
            {
                planningFrame = Time.frameCount;
                frameRequests = 0;
                planningTime = 0;
            }
            workUnits = 0;
            if (!MultiplayerOrders.Active && planningTime >= FrameBudget) return;
            long started = sliceStart = System.Diagnostics.Stopwatch.GetTimestamp();
            bool success = false;
            try
            {
                if (body.Planning.MoveNext())
                {
                    if (!body.Planning.Current) return;
                    success = SearchTime < body.SearchDeadline;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[VehiclePhysics] Route for {vehicle.LabelShort}: {ex.Message}");
            }
            finally
            {
                planningTime += System.Diagnostics.Stopwatch.GetTimestamp() - started;
            }
            body.DropPlan();
            body.WaitingForRoute = !success;
            if (success)
            {
                body.NextRouteCheck = tick + 8;
                body.NextReplan = tick + 20;
                body.SearchDeadline = 0;
                return;
            }
            body.Route.Clear();
            if (!body.NoPath && body.Retried && !body.RetriedApproach && body.TrafficDeadline != 0 &&
                body.Velocity.sqrMagnitude < 0.04f && !body.CurrentLeg.ForceReverse &&
                body.CurrentLeg.TargetThing == null && body.Profile.DriveType == VehicleDriveType.Wheeled)
            {
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out var front);
                if (VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, body.Pos, body.Pos - front * 3f,
                    body.Profile.HalfWidth, body.Profile.HalfLength, 0f))
                {
                    body.WaitingForRoute = false;
                    body.BackoffTicks = 70;
                    body.RetriedApproach = true;
                    body.NextSafetyCheck = 0;
                    return;
                }
            }
            if ((body.NoPath && body.Velocity.sqrMagnitude < 0.04f) || SearchTime >= body.SearchDeadline ||
                body.CurrentLeg.AllowCollision || body.CurrentLeg.FullSpeedArrival)
            {
                OrderBrakeStop(vehicle);
                return;
            }
            body.NextRouteCheck = body.NextReplan = tick + (body.Retried ? 30 : 8);
            body.Retried = true;
        }

        // False yields control until the next tick. True publishes a complete, checked route.
        private static IEnumerable<bool> PlanRoute(VehiclePawn vehicle, VehiclePhysicsBody body,
            VehicleNavLeg leg, bool final, bool approach, Vector2? obstacle, float? departureHeading = null)
        {
            Map map = vehicle.Map;
            var origin = body.Pos;
            bool local = !leg.AllowCollision && !leg.FullSpeedArrival && !leg.ForceReverse &&
                (leg.DestPos - origin).sqrMagnitude <= 48f * 48f;
            var p = body.Profile;
            float hw = p.HalfWidth, hl = p.HalfLength;
            if (!leg.AllowCollision && (leg.DestPos - origin).sqrMagnitude > 64f * 64f)
            {
                // Keep long, open roads straight without scanning the entire map on mouse-up.
                Vector2 start = origin;
                while ((leg.DestPos - start).sqrMagnitude > 0.01f)
                {
                    var endPoint = Vector2.MoveTowards(start, leg.DestPos, 40f);
                    if (!VehicleOBBCollision.IsCorridorClear(map, vehicle, start, endPoint, hw, hl, 0.48f,
                        body.OverrideCrushThingIds, departureHeading)) break;
                    departureHeading = null;
                    start = endPoint;
                    if ((leg.DestPos - start).sqrMagnitude <= 0.01f)
                    {
                        if ((body.Pos - origin).sqrMagnitude > 1f) yield break;
                        AppendWithWheeledApproachPrePoint(map, vehicle, body, origin, leg.DestPos, leg, final);
                        yield return true;
                        yield break;
                    }
                    if (SliceUsed()) yield return false;
                }
            }
            // Find the nearer end of a short obstruction. This point only guides the arc search.
            if (local && obstacle.HasValue)
            {
                var delta = leg.DestPos - origin;
                var right = new Vector2(delta.y, -delta.x).normalized;
                var heading = Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
                float side = Vector2.Dot(obstacle.Value - origin, right) > 0f ? -1f : 1f;
                for (int i = 0; i < 24; i++, side = -side)
                {
                    var point = obstacle.Value + right * (side * (hw + 1.5f + i / 2));
                    if (VehicleOBBCollision.CheckPose(map, vehicle, point, heading, hw + 1f, hl + 0.5f).Kind
                        != ObbHitKind.Clear) continue;
                    body.Route.Add(point);
                    break;
                }
            }
            if (local && body.Route.Count > 0)
            {
                body.Route.Add(leg.DestPos);
                foreach (bool found in LocalVehiclePlanner.TryPlan(vehicle, body, leg.DestPos, approach ? leg : null, 80))
                {
                    if (found)
                    {
                        if ((body.Pos - origin).sqrMagnitude > 1f || RouteBlocked(vehicle, body, 12f)) yield break;
                        body.Route.LocalDetour = true;
                        yield return true;
                        yield break;
                    }
                    if (SliceUsed()) yield return false;
                }
                body.Route.Clear();
                yield return false;
            }
            List<Vector2> nodes;
            if (MultiplayerOrders.Active)
            {
                // Only the host reads the asynchronous VF result. Both simulations resume
                // on the same command tick, even if their render frames differ.
                body.RouteCells = null;
                int serial = ++body.RouteSerial;
                var job = new RouteJob(vehicle, body, serial, leg);
                if (MultiplayerOrders.Host) networkRoutes.Add(job);
                try
                {
                    while (body.RouteCells == null) yield return false;
                    nodes = new List<Vector2>(body.RouteCells.Length + 1) { origin };
                    foreach (int index in body.RouteCells)
                    {
                        var cell = map.cellIndices.IndexToCell(index);
                        var point = new Vector2(cell.x + 0.5f, cell.z + 0.5f);
                        if ((point - nodes[^1]).sqrMagnitude > 0.25f) nodes.Add(point);
                    }
                    if (nodes.Count < 2) body.NoPath = true;
                }
                finally
                {
                    job.Cancelled = true;
                    body.RouteCells = null;
                }
            }
            else
            {
                // Don't starve the first request behind route cleanup. Reserve extra time for a second.
                var key = (map.uniqueID, vehicle.VehicleDef);
                while (frameRequests >= 2 || (frameRequests != 0 && planningTime >= 2 * SliceBudget) ||
                    (activeSearches.TryGetValue(key, out var previous) && !previous.IsCompleted))
                    yield return false;
                frameRequests++;
                origin = body.Pos;
                var end = new IntVec3(Mathf.Clamp((int)leg.DestPos.x, 1, map.Size.x - 2), 0,
                    Mathf.Clamp((int)leg.DestPos.y, 1, map.Size.z - 2));
                var request = RequestRoute(vehicle, end, leg.AllowCollision);
                if (request == null)
                {
                    body.NoPath = true;
                    yield break;
                }
                activeSearches[key] = request;
                try
                {
                    do { yield return false; } while (!request.IsCompleted);
                    var raw = request.GetPath();
#if !NETFRAMEWORK
                    using var lease = raw as IDisposable;
                    if (raw == null || !raw.IsValid)
#else
                    if (raw == null || !raw.Found)
#endif
                    {
                        body.NoPath = true;
                        yield break;
                    }
                    // Read CoreLib's (x, z) pairs directly instead of materializing two more path lists.
                    var cells = raw.Nodes;
                    nodes = new List<Vector2>(cells.Count + 1) { origin };
                    for (int i = cells.Count - 1; i >= 0; i--)
                    {
                        var n = cells[i];
#if !NETFRAMEWORK
                        var point = new Vector2(n.x + 0.5f, n.y + 0.5f);
#else
                        var point = new Vector2(n.x + 0.5f, n.z + 0.5f);
#endif
                        if ((point - nodes[^1]).sqrMagnitude > 0.25f) nodes.Add(point);
                    }
                }
                finally
                {
                    ReleasePath(key, request);
                }
            }
            if (nodes.Count < 2) yield break;
            nodes[^1] = leg.DestPos;
            // Give the driver room to finish turning on the bank before entering a lowered bridge.
            if (!leg.AllowCollision && !leg.ForceReverse && !leg.FullSpeedArrival && ModsConfig.IsActive("mlie.drawbridges"))
            {
                for (int i = 1; i < nodes.Count - 1; i++)
                {
                    if (i % 64 == 0 && SliceUsed()) yield return false;
                    var cell = new IntVec3((int)nodes[i].x, 0, (int)nodes[i].y);
                    var deck = cell.GetEdifice(map);
                    if (deck == null || !VehicleOBBCollision.IsBridgeDeck(deck)) continue;
                    var center = deck.TrueCenter();
                    var mid = new Vector2(center.x, center.z);
                    var axis = deck.Rotation.IsHorizontal ? Vector2.right : Vector2.up;
                    if (Vector2.Dot(leg.DestPos - origin, axis) < 0f) axis = -axis;
                    float run = deck.def.size.z * 0.5f + hl + 6f;
                    var entry = mid - axis * run;
                    var exit = mid + axis * run;
                    if (Vector2.Dot(entry - origin, axis) < 0f || Vector2.Dot(leg.DestPos - exit, axis) < 0f) break;
                    var from = origin;
                    bool clear = true;
                    foreach (var target in new[] { entry, exit, leg.DestPos })
                    {
                        while ((target - from).sqrMagnitude > 0.01f)
                        {
                            var to = Vector2.MoveTowards(from, target, 40f);
                            if (!VehicleOBBCollision.IsCorridorClear(map, vehicle, from, to, hw, hl))
                            {
                                clear = false;
                                break;
                            }
                            from = to;
                            if (SliceUsed()) yield return false;
                        }
                        if (!clear) break;
                    }
                    if (!clear) break;
                    if ((body.Pos - origin).sqrMagnitude > 1f) yield break;
                    body.Route.AddBridge(entry, exit);
                    AppendWithWheeledApproachPrePoint(map, vehicle, body, exit, leg.DestPos, leg, final);
                    if (RouteBlocked(vehicle, body, 12f)) yield break;
                    yield return true;
                    yield break;
                }
            }
            if (!leg.AllowCollision)
            {
                for (int i = 1; i < nodes.Count - 1; i += 16)
                {
                    NudgeWaypointsAwayFromWalls(map, vehicle, nodes, hw, hl, body.OverrideCrushThingIds, i);
                    if (SliceUsed()) yield return false;
                }
            }
            int probes = 0;
            bool connected = true;
            for (int anchor = 0; anchor < nodes.Count - 1;)
            {
                int blockedStep = 0, next = anchor;
                // Bound each string-pull probe. Never silently accept a blocked adjacent cell.
                for (int i = Math.Min(nodes.Count - 1, anchor + 40); i > anchor; i--)
                {
                    if (++probes > 6)
                    {
                        probes = 1;
                        if (SliceUsed()) yield return false;
                    }
                    bool clear = leg.AllowCollision
                        ? IsCorridorFreeOfImpassableTerrain(map, nodes[anchor], nodes[i])
                        : VehicleOBBCollision.IsCorridorClear(map, vehicle, nodes[anchor], nodes[i],
                            hw, hl, i == anchor + 1 ? 0f : 0.48f, body.OverrideCrushThingIds, ref blockedStep);
                    if (clear) { next = i; break; }
                }
                if (next == anchor && anchor > 0 && !leg.AllowCollision)
                {
                    // VF can hug a corner tighter than the hull permits. Shift the turn, checking both legs.
                    Vector2 prev = body.Route.Count > 1 ? body.Route[^2] : origin;
                    int exit = Math.Min(nodes.Count - 1, anchor + 10);
                    Vector2 d = (nodes[exit] - prev).normalized;
                    Vector2 right = new Vector2(d.y, -d.x);
                    for (int k = 0; k < 16; k++)
                    {
                        float offset = (k % 2 == 0 ? 1f : -1f) * (2f + 2f * (k % 8 / 2));
                        Vector2 via = nodes[anchor] + right * offset;
                        Vector2 entry = k < 8 ? prev : Vector2.MoveTowards(nodes[anchor], prev, hl + 2f);
                        if (SliceUsed()) yield return false;
                        if (!VehicleOBBCollision.IsCorridorClear(map, vehicle, entry, via, hw, hl, 0.35f, body.OverrideCrushThingIds) ||
                            !VehicleOBBCollision.IsCorridorClear(map, vehicle, via, nodes[exit], hw, hl, 0.35f, body.OverrideCrushThingIds)) continue;
                        if (entry != prev)
                        {
                            body.Route.ReplaceLast(entry);
                            body.Route.Add(via);
                        }
                        else body.Route.ReplaceLast(via);
                        nodes[anchor] = via;
                        next = exit;
                        break;
                    }
                }
                if (next == anchor)
                {
                    connected = false;
                    body.Route.Add(leg.DestPos);
                    break;
                }
                if (next == nodes.Count - 1)
                    AppendWithWheeledApproachPrePoint(map, vehicle, body, nodes[anchor], leg.DestPos, leg, final);
                else body.Route.Add(nodes[next]);
                anchor = next;
            }
            bool wheelApproach = p.DriveType == VehicleDriveType.Wheeled && !leg.AllowCollision &&
                !leg.ForceReverse && !leg.FullSpeedArrival && (leg.DestPos - origin).sqrMagnitude <= 80f * 80f;
            if ((local || wheelApproach) && (!connected || body.Route.Count is > 1 and <= 24))
            {
                foreach (bool found in LocalVehiclePlanner.TryPlan(vehicle, body, leg.DestPos, approach ? leg : null))
                {
                    if (found) { body.Route.LocalDetour = true; connected = true; break; }
                    if (SliceUsed()) yield return false;
                }
            }
            if (!connected || (body.Pos - origin).sqrMagnitude > 1f ||
                (!leg.AllowCollision && RouteBlocked(vehicle, body, 12f))) yield break;
            yield return true;
        }

        private static void UpdateRoute(VehiclePawn vehicle, VehiclePhysicsBody body, int curTick)
        {
            VehicleTraffic.CheckProgress(vehicle, body, curTick);
            if (!body.HasActiveOrder) return;
            if (body.SearchDeadline != 0 && SearchTime >= body.SearchDeadline)
                OrderBrakeStop(vehicle);
            else if (body.Planning != null)
            {
                if (vehicle.Position != body.LastRouteCell && !body.CurrentLeg.AllowCollision)
                {
                    body.DropPlan();
                    body.NextRouteCheck = body.NextReplan = curTick;
                    CheckRoute(vehicle, body, curTick);
                }
                else AdvancePlan(vehicle, body, curTick);
            }
            else if (!body.CurrentLeg.AllowCollision && !body.CurrentLeg.FullSpeedArrival &&
                body.CurrentLeg.TargetThing == null && body.DriftPhase == ArrivalDriftPhase.None && body.ParkingGear == 0)
                CheckRoute(vehicle, body, curTick);
        }
    }
}
