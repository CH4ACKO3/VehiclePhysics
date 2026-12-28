using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class VehiclePhysicsEngine
    {
        private static void CollectAlreadyTouchingObstacles(VehiclePawn vehicle, VehiclePhysicsBody body, Vector2 intendedDir, HashSet<int> outIds)
        {
            Map map = vehicle?.Map;
            if (map == null) return;
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 right, out Vector2 forward);
            float testW = body.Profile.HalfWidth + 0.55f;
            float testL = body.Profile.HalfLength + 0.60f;
            float extX = Mathf.Abs(right.x) * testW + Mathf.Abs(forward.x) * testL;
            float extZ = Mathf.Abs(right.y) * testW + Mathf.Abs(forward.y) * testL;

            int minX = Mathf.Max(0, Mathf.FloorToInt(body.Pos.x - extX));
            int maxX = Mathf.Min(map.Size.x - 1, Mathf.FloorToInt(body.Pos.x + extX));
            int minZ = Mathf.Max(0, Mathf.FloorToInt(body.Pos.y - extZ));
            int maxZ = Mathf.Min(map.Size.z - 1, Mathf.FloorToInt(body.Pos.y + extZ));

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    Vector2 d = new Vector2(x + 0.5f, z + 0.5f) - body.Pos;
                    if (Mathf.Abs(Vector2.Dot(d, right)) > testW || Mathf.Abs(Vector2.Dot(d, forward)) > testL)
                    {
                        continue;
                    }
                    if (Vector2.Dot(d, intendedDir) < 0.05f)
                    {
                        continue;
                    }
                    IntVec3 cell = new IntVec3(x, 0, z);
                    var things = map.thingGrid.ThingsListAtFast(cell);
                    for (int i = 0; i < things.Count; i++)
                    {
                        Thing t = things[i];
                        if (t == null || t == vehicle || t.Destroyed || !t.Spawned) continue;
                        if (t is Plant pl && pl.def?.plant?.IsTree == true)
                        {
                            outIds.Add(pl.thingIDNumber);
                        }
                        else if (t is Building b && b.def.useHitPoints && b.def.destroyable &&
                                 VehicleOBBCollision.IsPhysicalObstacle(b) &&
                                 (b.def.passability == Traversability.Impassable || b.def.fillPercent > 0.35f))
                        {
                            outIds.Add(b.thingIDNumber);
                        }
                        else if (t.def != null && t.def.category == ThingCategory.Item && VehicleEnvironmentPhysics.IsStoneOrSlagChunk(t))
                        {
                            outIds.Add(t.thingIDNumber);
                        }
                    }
                }
            }
        }

        private static void NudgeWaypointsAwayFromWalls(
            Map map,
            VehiclePawn vehicle,
            List<Vector2> pts,
            float halfW,
            float halfL,
            HashSet<int> overrideIds, int first)
        {
            if (map == null || pts == null || pts.Count < 2) return;
            int searchR = Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(halfW, halfL) + 1.2f), 2, 4);
            var drive = VehicleStatConverter.ClassifyDriveType(vehicle.VehicleDef);
            float clearRadius = Mathf.Max(halfW, 1.0f) + 1.15f;

            // Only adjust intermediate points (keep final destination exact!)
            for (int idx = first; idx < Math.Min(pts.Count - 1, first + 16); idx++)
            {
                Vector2 p = pts[idx];
                int cx = Mathf.FloorToInt(p.x);
                int cz = Mathf.FloorToInt(p.y);
                Vector2 repel = Vector2.zero;

                for (int dz = -searchR; dz <= searchR; dz++)
                {
                    for (int dx = -searchR; dx <= searchR; dx++)
                    {
                        if (dx == 0 && dz == 0) continue;
                        // Cells outside the repulsion radius cannot move this waypoint.
                        Vector2 away = p - new Vector2(cx + dx + 0.5f, cz + dz + 0.5f);
                        if (away.sqrMagnitude >= clearRadius * clearRadius) continue;
                        IntVec3 c = new IntVec3(cx + dx, 0, cz + dz);
                        if (!c.InBounds(map)) continue;

                        bool solid = false;
                        TerrainDef terr = map.terrainGrid.TerrainAt(c);
                        if (terr != null && terr.passability == Traversability.Impassable)
                        {
                            solid = true;
                        }
                        else
                        {
                            Building b = c.GetEdifice(map);
                            if (b != null && b.def.passability == Traversability.Impassable &&
                                (overrideIds == null || !overrideIds.Contains(b.thingIDNumber)))
                            {
                                solid = true;
                            }
                            else
                            {
                                var cellThings = map.thingGrid.ThingsListAtFast(c);
                                for (int ti = 0; ti < cellThings.Count; ti++)
                                {
                                    Thing thing = cellThings[ti];
                                    if (thing == vehicle || thing.Destroyed || overrideIds?.Contains(thing.thingIDNumber) == true) continue;
                                    if (thing is VehiclePawn ov ? !VehicleHeadingEngine.IsFlying(ov) : VehicleOBBCollision.BlocksDrive(thing, drive, vehicle.VehicleDef))
                                    {
                                        solid = true;
                                        break;
                                    }
                                }
                            }
                        }

                        if (!solid) continue;
                        float d = away.magnitude;
                        if (d > 0.05f && d < clearRadius)
                        {
                            float w = (clearRadius - d) / (d * d);
                            repel += (away / d) * w;
                        }
                    }
                }

                if (repel.sqrMagnitude > 0.01f)
                {
                    Vector2 dir = repel.normalized;
                    float segHead = idx + 1 < pts.Count
                        ? Mathf.Atan2(pts[idx + 1].x - p.x, pts[idx + 1].y - p.y) * Mathf.Rad2Deg
                        : 0f;

                    for (int t = 0; t < WallNudgeTries.Length; t++)
                    {
                        Vector2 cand = p + dir * WallNudgeTries[t];
                        ObbCollisionResult check = VehicleOBBCollision.CheckPose(
                            map, vehicle, cand, segHead, halfW + 0.15f, halfL + 0.10f, false, overrideIds);
                        if (check.Kind == ObbHitKind.Clear)
                        {
                            pts[idx] = cand;
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// When Avoid-Mode straight corridor is blocked by another vehicle (invisible to VF's static grid PathFinder),
        /// computes a clean lateral bypass waypoint around the blocking vehicle on whichever flank is shorter and clear.
        /// </summary>
        private static bool TryBuildVehicleBypassDetour(
            Map map,
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            Vector2 startPos,
            Vector2 destPos,
            float halfW,
            float halfL,
            HashSet<int> overrideIds,
            VehicleNavLeg leg,
            bool isFinalLeg, out bool wait, out Vector2? obstacle)
        {
            obstacle = null;
            wait = false;
            Vector2 delta = destPos - startPos;
            float dist = delta.magnitude;
            if (dist < 1.0f) return false;

            float heading = Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
            int steps = Mathf.Max(2, Mathf.CeilToInt(dist / 0.75f));
            VehiclePawn blocker = null;
            for (int i = 1; i <= steps; i++)
            {
                Vector2 p = Vector2.Lerp(startPos, destPos, i / (float)steps);
                ObbCollisionResult h = VehicleOBBCollision.CheckPose(map, vehicle, p, heading, halfW + 0.45f, halfL + 0.30f, false, overrideIds);
                if (h.Kind == ObbHitKind.OtherVehicle && h.HitThing is VehiclePawn bv)
                {
                    blocker = bv;
                    break;
                }
                if (h.Kind != ObbHitKind.Clear)
                {
                    if (h.Kind != ObbHitKind.OutOfBounds)
                        obstacle = new Vector2(h.HitCell.x + 0.5f, h.HitCell.z + 0.5f);
                    return false;
                }
            }
            if (blocker == null) return false;

            bool moving = TryGetVelocity(blocker, out _, out var velocity) && velocity.sqrMagnitude > 0.04f;
            bool ordered = Bodies.TryGetValue(blocker, out var other) && other.HasActiveOrder;
            Vector2 blockerCenter = TryGetContinuousPose(blocker, out Vector2 bp, out _, out _)
                ? bp
                : new Vector2(blocker.TrueCenter().x, blocker.TrueCenter().z);
            float blockerRad = Mathf.Max(blocker.VehicleDef.Size.x, blocker.VehicleDef.Size.z) * 0.50f;
            Vector2 dir = delta / dist;
            Vector2 perp = new Vector2(dir.y, -dir.x);

            if (ordered && Vector2.Dot(other.CurrentLeg.DestPos - blockerCenter, dir) < -1f &&
                Mathf.Abs(Vector2.Dot(other.CurrentLeg.DestPos - blockerCenter, perp)) < halfW + blockerRad &&
                dist > 12f)
            {
                // Opposing traffic passes on its own right, with a straight section through the meeting point.
                float offset = halfW + blockerRad + 0.8f;
                float lead = Mathf.Min(dist * 0.34f, Mathf.Max(7f, offset * 2.8f));
                Vector2 enter = startPos + dir * lead + perp * offset;
                Vector2 leave = destPos - dir * lead + perp * offset;
                if (VehicleOBBCollision.IsCorridorClear(map, vehicle, startPos, enter, halfW, halfL, 0.18f) &&
                    VehicleOBBCollision.IsCorridorClear(map, vehicle, enter, leave, halfW, halfL, 0.18f) &&
                    VehicleOBBCollision.IsCorridorClear(map, vehicle, leave, destPos, halfW, halfL, 0.18f))
                {
                    body.Route.Add(enter);
                    body.Route.Add(leave);
                    body.Route.Add(destPos);
                    body.Route.LocalDetour = true;
                    return true;
                }
            }
            if (ordered || moving)
            {
                // Moving blockers are handled by the predictive speed controller.
                body.Route.Add(destPos);
                body.ApproachingVehicle = true;
                return true;
            }

            float bestCost = float.MaxValue;
            Vector2 bestDetour = Vector2.zero;
            bool found = false;

            for (int oi = 0; oi < 2 && !found; oi++)
            {
                float off = halfW + blockerRad + (oi == 0 ? 1.25f : 2.45f);
                for (int side = -1; side <= 1; side += 2)
                {
                    Vector2 cand = blockerCenter + perp * (side * off);
                    if (VehicleOBBCollision.IsCorridorClear(map, vehicle, startPos, cand, halfW, halfL, 0.32f, overrideIds) &&
                        VehicleOBBCollision.IsCorridorClear(map, vehicle, cand, destPos, halfW, halfL, 0.32f, overrideIds))
                    {
                        float cost = Vector2.Distance(startPos, cand) + Vector2.Distance(cand, destPos);
                        if (cost < bestCost)
                        {
                            bestCost = cost;
                            bestDetour = cand;
                            found = true;
                        }
                    }
                }
            }

            if (!found)
            {
                body.Route.Add(destPos);
                if (dist < 7f && leg.HasDestHeading &&
                    VehicleOBBCollision.IsCorridorClear(map, vehicle, startPos, destPos, halfW, halfL, 0f))
                    return true;
                float gap = Vector2.Distance(startPos, blockerCenter) - halfL - blockerRad;
                float braking = 3f + body.ForwardSpeed * body.ForwardSpeed / Mathf.Max(1f, body.Profile.MaxBrakeDecel);
                wait = gap <= braking || body.WaitingForRoute;
                body.ApproachingVehicle = !wait;
                return true;
            }
            body.Route.LocalDetour = true;
            body.Route.Add(bestDetour);
            AppendWithWheeledApproachPrePoint(map, vehicle, body, bestDetour, destPos, leg, isFinalLeg);
            return true;
        }

        private static void AppendWithWheeledApproachPrePoint(
            Map map,
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            Vector2 fromPos,
            Vector2 destPos,
            VehicleNavLeg leg,
            bool isFinalLeg)
        {
            if (isFinalLeg &&
                !leg.FullSpeedArrival &&
                leg.HasDestHeading)
            {
                Vector2 toDest = destPos - fromPos;
                float dist = toDest.magnitude;
                if (dist >= 3.2f && (body.Profile.DriveType != VehicleDriveType.Wheeled || dist > body.Profile.MinTurnRadius))
                {
                    float approachDeg = Mathf.Atan2(toDest.x, toDest.y) * Mathf.Rad2Deg;
                    float desiredTravelDeg = leg.ForceReverse
                        ? VehicleHeadingEngine.ClampAngle360(leg.DestHeadingDeg + 180f)
                        : leg.DestHeadingDeg;
                    float headingDiff = Mathf.Abs(Mathf.DeltaAngle(approachDeg, desiredTravelDeg));

                    // Regime A (Small/Moderate angle offset 8..60 deg): smooth quadratic Bezier arc-in curve tangent to DestHeadingDeg
                    // for BOTH forward and reverse driving so hulls sweep naturally into DestPos already aligned!
                    // Regime B (Large angle offset > 60 deg): straight approach to DestPos, then pivot in place (or optional handbrake drift).
                    bool useSmallAngleCurve = headingDiff > 8f && headingDiff <= 60f;
                    bool useShortWheeledLoop = !leg.ForceReverse &&
                                               body.Profile.DriveType == VehicleDriveType.Wheeled &&
                                               headingDiff > 60f &&
                                               dist < 5.5f &&
                                               body.Profile.MinTurnRadius > 0.5f;

                    // A vehicle facing away needs room to turn before it can follow an approach curve.
                    if ((useSmallAngleCurve || useShortWheeledLoop) &&
                        (body.Profile.DriveType != VehicleDriveType.Wheeled || fromPos != body.Pos ||
                         Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg + (leg.ForceReverse ? 180f : 0f), approachDeg)) <= 42f))
                    {
                        VehicleOBBCollision.ComputeObbAxes(leg.DestHeadingDeg, out _, out Vector2 destFwd);
                        Vector2 arrivalTangent = leg.ForceReverse ? -destFwd : destFwd;
                        float maxLead = body.Profile.DriveType == VehicleDriveType.Wheeled ? 5.2f : 4.2f;
                        float leadDist = Mathf.Clamp(dist * 0.38f, 2.0f, maxLead);
                        Vector2 p1 = destPos - arrivalTangent * leadDist;

                        // Keep early segment straight on long moves, then enter a smooth 4-segment quadratic Bezier curve
                        // whose final tangent at t=1 is strictly parallel to DestHeadingDeg!
                        float curveSpan = leadDist * 2.2f;
                        Vector2 p0 = dist > curveSpan + 1.0f
                            ? fromPos + (toDest / dist) * (dist - curveSpan)
                            : fromPos;

                        // Maximum curvature occurs where the quadratic tangent is shortest.
                        if (body.Profile.DriveType == VehicleDriveType.Wheeled)
                        {
                            Vector2 a = p1 - p0;
                            Vector2 b = destPos - p1;
                            Vector2 change = b - a;
                            float t = -Vector2.Dot(a, change) / Mathf.Max(0.0001f, change.sqrMagnitude);
                            float shortest = Vector2.Lerp(a, b, t).magnitude;
                            if (2f * shortest * shortest * shortest < body.Profile.MinTurnRadius * Mathf.Abs(a.x * b.y - a.y * b.x))
                            {
                                body.Route.Add(destPos);
                                return;
                            }
                        }

                        Vector2 b1 = 0.5625f * p0 + 0.3750f * p1 + 0.0625f * destPos; // t = 0.25
                        Vector2 b2 = 0.2500f * p0 + 0.5000f * p1 + 0.2500f * destPos; // t = 0.50
                        Vector2 b3 = 0.0625f * p0 + 0.3750f * p1 + 0.5625f * destPos; // t = 0.75

                        float hw = body.Profile.HalfWidth * 0.92f;
                        float hl = body.Profile.HalfLength * 0.92f;
                        bool clear = leg.AllowCollision
                            ? IsCorridorFreeOfImpassableTerrain(map, fromPos, b1) &&
                              IsCorridorFreeOfImpassableTerrain(map, b1, b2) &&
                              IsCorridorFreeOfImpassableTerrain(map, b2, b3) &&
                              IsCorridorFreeOfImpassableTerrain(map, b3, destPos)
                            : VehicleOBBCollision.IsCorridorClear(map, vehicle, fromPos, b1, hw, hl) &&
                              VehicleOBBCollision.IsCorridorClear(map, vehicle, b1, b2, hw, hl) &&
                              VehicleOBBCollision.IsCorridorClear(map, vehicle, b2, b3, hw, hl) &&
                              VehicleOBBCollision.IsCorridorClear(map, vehicle, b3, destPos, hw, hl);
                        if (clear)
                        {
                            if ((p0 - fromPos).sqrMagnitude > 0.64f)
                            {
                                body.Route.Add(p0);
                            }
                            body.Route.Add(b1);
                            body.Route.Add(b2);
                            body.Route.Add(b3);
                        }
                    }
                }
            }
            body.Route.Add(destPos);
        }

        private static bool IsCorridorFreeOfImpassableTerrain(Map map, Vector2 from, Vector2 to)
        {
            if (map == null) return false;
            Vector2 delta = to - from;
            float dist = delta.magnitude;
            int steps = Mathf.Max(2, Mathf.CeilToInt(dist / 0.85f));
            for (int i = 1; i <= steps; i++)
            {
                Vector2 p = Vector2.Lerp(from, to, i / (float)steps);
                IntVec3 c = new IntVec3(Mathf.FloorToInt(p.x), 0, Mathf.FloorToInt(p.y));
                if (!c.InBounds(map)) return false;
                TerrainDef t = map.terrainGrid.TerrainAt(c);
                if (t != null && t.passability == Traversability.Impassable)
                {
                    return false;
                }
            }
            return true;
        }
    }
}
