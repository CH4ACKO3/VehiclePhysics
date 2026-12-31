using System;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public enum ObbHitKind
    {
        Clear = 0,
        OutOfBounds = 1,
        ImpassableTerrain = 2,
        DestructibleObstacle = 3,
        IndestructibleWall = 4,
        OtherVehicle = 5
    }

    public struct ObbCollisionResult
    {
        public ObbHitKind Kind;
        public Thing HitThing;
        public IntVec3 HitCell;
        public Vector2 PushNormal;
    }

    /// <summary>
    /// Fast 2D Oriented Bounding Box (OBB) collision queries against RimWorld's map grid,
    /// edifices, terrain, and other vehicles at any continuous (x, z, headingDeg) pose.
    /// Zero heap allocations per query.
    /// </summary>
    internal static class VehicleOBBCollision
    {
        public static void ComputeObbAxes(float headingDeg, out Vector2 right, out Vector2 forward)
        {
            float rad = headingDeg * Mathf.Deg2Rad;
            float sin = Mathf.Sin(rad);
            float cos = Mathf.Cos(rad);
            // Clockwise from North (+Z): forward=(sin, cos), right=(cos, -sin)
            forward = new Vector2(sin, cos);
            right = new Vector2(cos, -sin);
        }

        public static void GetObbCorners(Vector2 center, float headingDeg, float halfW, float halfL,
            out Vector2 fl, out Vector2 fr, out Vector2 rr, out Vector2 rl)
        {
            ComputeObbAxes(headingDeg, out Vector2 right, out Vector2 forward);
            Vector2 rx = right * halfW;
            Vector2 fz = forward * halfL;
            fl = center - rx + fz;
            fr = center + rx + fz;
            rr = center + rx - fz;
            rl = center - rx - fz;
        }

        internal static bool BlocksVehicle(Building b, VehicleDef vehicle) =>
            b.def.passability == Traversability.Impassable ||
            (vehicle.properties.customThingCosts.TryGetValue(b.def, out int cost) && cost >= VehiclePathGrid.ImpassableCost);

        internal static bool BlocksDrive(Thing t, VehicleDriveType drive, VehicleDef vehicle)
        {
            if (t is Building b && b is not Building_Door)
                return IsPhysicalObstacle(b) && (BlocksVehicle(b, vehicle) ||
                    VehicleCollisionPhysics.IsWallLikeHeight(VehicleCollisionPhysics.GetPhysicalHeightMeters(b), drive));
            return drive == VehicleDriveType.Wheeled && t.def.category == ThingCategory.Item &&
                VehicleEnvironmentPhysics.IsStoneOrSlagChunk(t) &&
                VehicleCollisionPhysics.IsWallLikeHeight(VehicleCollisionPhysics.GetPhysicalHeightMeters(t), drive);
        }

        // Drawbridges replaces the water with concrete when lowered, but the deck has full fill.
        internal static bool IsBridgeDeck(Building b) =>
            b.def.passability == Traversability.PassThroughOnly &&
            b.def.thingClass.FullName == "Drawbridges.Drawbridge" &&
            !b.def.defName.EndsWith("Raised", System.StringComparison.Ordinal);

        internal static bool IsPhysicalObstacle(Building b) =>
            !IsBridgeDeck(b) &&
            // RimThunder's gantry hangs above the vehicle. Its supporting walls are separate buildings.
            !(b.def.passability == Traversability.PassThroughOnly && b.def.defName == "RT_AssemblyCrane") &&
            (b.def.passability != Traversability.Standable || b is Building_Turret || b.def.fillPercent > 0.15f);

        /// <summary>
        /// Exact 2D Separating Axis Theorem (SAT) OBB-vs-OBB intersection test between two rotated rectangles.
        /// Zero heap allocations. Returns true if overlapping, along with pushNormalA (pointing from B -> A) and penetration depth.
        /// </summary>
        public static bool IntersectsObb(
            Vector2 centerA,
            float headingA,
            float halfWA,
            float halfLA,
            Vector2 centerB,
            float headingB,
            float halfWB,
            float halfLB,
            out Vector2 pushNormalA,
            out float penDepth)
        {
            pushNormalA = Vector2.up;
            penDepth = float.MaxValue;

            ComputeObbAxes(headingA, out Vector2 rA, out Vector2 fA);
            ComputeObbAxes(headingB, out Vector2 rB, out Vector2 fB);
            Vector2 delta = centerA - centerB;

            // Quick bounding-circle reject
            float maxR = Mathf.Sqrt(halfWA * halfWA + halfLA * halfLA) + Mathf.Sqrt(halfWB * halfWB + halfLB * halfLB);
            if (delta.sqrMagnitude > maxR * maxR)
            {
                return false;
            }

            if (!TestSatAxis(rA, delta, rA, fA, halfWA, halfLA, rB, fB, halfWB, halfLB, ref pushNormalA, ref penDepth)) return false;
            if (!TestSatAxis(fA, delta, rA, fA, halfWA, halfLA, rB, fB, halfWB, halfLB, ref pushNormalA, ref penDepth)) return false;
            if (!TestSatAxis(rB, delta, rA, fA, halfWA, halfLA, rB, fB, halfWB, halfLB, ref pushNormalA, ref penDepth)) return false;
            if (!TestSatAxis(fB, delta, rA, fA, halfWA, halfLA, rB, fB, halfWB, halfLB, ref pushNormalA, ref penDepth)) return false;

            if (Vector2.Dot(pushNormalA, delta) < 0f)
            {
                pushNormalA = -pushNormalA;
            }
            return true;
        }

        private static bool TestSatAxis(
            Vector2 axis,
            Vector2 delta,
            Vector2 rA, Vector2 fA, float hwA, float hlA,
            Vector2 rB, Vector2 fB, float hwB, float hlB,
            ref Vector2 bestAxis,
            ref float bestPen)
        {
            float dist = Mathf.Abs(Vector2.Dot(delta, axis));
            float projA = Mathf.Abs(Vector2.Dot(rA, axis)) * hwA + Mathf.Abs(Vector2.Dot(fA, axis)) * hlA;
            float projB = Mathf.Abs(Vector2.Dot(rB, axis)) * hwB + Mathf.Abs(Vector2.Dot(fB, axis)) * hlB;
            float overlap = (projA + projB) - dist;
            if (overlap <= 0f)
            {
                return false;
            }
            if (overlap < bestPen)
            {
                bestPen = overlap;
                bestAxis = axis;
            }
            return true;
        }

        /// <summary>
        /// Checks whether the vehicle OBB at (center, headingDeg) is free of impassable obstacles.
        /// In ramMode=true, weak/destructible obstacles (sandbags, fences, hostile turrets, low-HP walls)
        /// are returned as DestructibleObstacle rather than blocking the path!
        /// </summary>
        public static ObbCollisionResult CheckPose(
            Map map,
            VehiclePawn self,
            Vector2 center,
            float headingDeg,
            float halfW,
            float halfL,
            bool allowRamDestructibles = false,
            System.Collections.Generic.HashSet<int> overrideCrushIds = null,
            bool checkGatePassage = false, bool ignoreVehicles = false,
            System.Collections.Generic.List<VehiclePawn> departing = null)
        {
            ObbCollisionResult res = default;
            if (map == null)
            {
                res.Kind = ObbHitKind.OutOfBounds;
                return res;
            }

            ComputeObbAxes(headingDeg, out Vector2 right, out Vector2 forward);
            // Half-extents of axis-aligned bounding box enclosing the rotated OBB
            float extX = Mathf.Abs(right.x) * halfW + Mathf.Abs(forward.x) * halfL;
            float extZ = Mathf.Abs(right.y) * halfW + Mathf.Abs(forward.y) * halfL;

            int minX = Mathf.FloorToInt(center.x - extX);
            int maxX = Mathf.FloorToInt(center.x + extX);
            int minZ = Mathf.FloorToInt(center.y - extZ);
            int maxZ = Mathf.FloorToInt(center.y + extZ);

            if (minX < 1 || minZ < 1 || maxX >= map.Size.x - 1 || maxZ >= map.Size.z - 1)
            {
                res.Kind = ObbHitKind.OutOfBounds;
                res.PushNormal = (new Vector2(map.Size.x * 0.5f, map.Size.z * 0.5f) - center).normalized;
                return res;
            }

            // Slight cell-radius inflation so OBB corner touches count cleanly
            float testW = halfW + 0.28f;
            float testL = halfL + 0.28f;
            var drive = allowRamDestructibles || self == null
                ? VehicleDriveType.Unsupported : VehicleStatConverter.ClassifyDriveType(self.VehicleDef);
            int lastSatSkippedVehId = -1;

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    Vector2 cellCenter = new Vector2(x + 0.5f, z + 0.5f);
                    Vector2 d = cellCenter - center;
                    float localX = Vector2.Dot(d, right);
                    float localZ = Vector2.Dot(d, forward);
                    if (Mathf.Abs(localX) > testW || Mathf.Abs(localZ) > testL)
                    {
                        continue;
                    }

                    IntVec3 cell = new IntVec3(x, 0, z);
                    TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
                    if (terrain != null && terrain.passability == Traversability.Impassable)
                    {
                        res.Kind = ObbHitKind.ImpassableTerrain;
                        res.HitCell = cell;
                        res.PushNormal = (-d).sqrMagnitude > 0.001f ? (-d).normalized : -forward;
                        return res;
                    }

                    Building edifice = cell.GetEdifice(map);
                    if (edifice != null)
                    {
                        bool blocks = edifice.def.passability == Traversability.Impassable;
                        if (!blocks && edifice is Building_Door door && !door.Open && !door.CanPhysicallyPass(self))
                        {
                            blocks = true;
                        }
                        // The gate's invisible barrier stays up until every section is fully open.
                        if (!blocks && checkGatePassage && edifice.def.defName == "AVG_AdaptiveVehicleGate")
                        {
                            var contents = map.thingGrid.ThingsListAtFast(cell);
                            for (int i = 0; i < contents.Count; i++)
                                if (contents[i].def.defName == "AVG_ClosedGateBarrier") { blocks = true; break; }
                        }
                        if (blocks)
                        {
                            // In collision/crush mode OR if this already-contacted obstacle was promoted to overrideCrushIds,
                            // allow physical collision & breaching; only non-destroyable map bounds block outright.
                            bool allowThis = allowRamDestructibles ||
                                             (overrideCrushIds != null && overrideCrushIds.Contains(edifice.thingIDNumber));
                            bool canCollide = allowThis &&
                                              edifice.def.useHitPoints &&
                                              edifice.def.destroyable;
                            res.Kind = canCollide ? ObbHitKind.DestructibleObstacle : ObbHitKind.IndestructibleWall;
                            res.HitThing = edifice;
                            res.HitCell = cell;
                            res.PushNormal = (-d).sqrMagnitude > 0.001f ? (-d).normalized : -forward;
                            return res;
                        }
                    }

                    // Check vehicles and obstacles that this drive cannot cross.
                    var things = map.thingGrid.ThingsListAtFast(cell);
                    for (int i = 0; i < things.Count; i++)
                    {
                        Thing t = things[i];
                        if (!ignoreVehicles && t is VehiclePawn other && other != self && !other.Destroyed && !VehicleHeadingEngine.IsFlying(other))
                        {
                            if (departing != null && departing.Contains(other) && other.CanMoveFinal) continue;
                            if (other.thingIDNumber == lastSatSkippedVehId)
                            {
                                continue; // Already tested & cleared this multi-cell vehicle in an earlier cell of this CheckPose!
                            }
                            // Exact 2D SAT OBB-vs-OBB test using zero-stat O(1) hull extents & continuous pose
                            Vector2 oPos;
                            float oHead;
                            if (!VehiclePhysicsEngine.TryGetContinuousPose(other, out oPos, out oHead, out _))
                            {
                                Vector3 tc = other.TrueCenter();
                                oPos = new Vector2(tc.x, tc.z);
                                oHead = VehicleHeadingEngine.ClampAngle360(other.FullRotation.AsAngle);
                            }
                            VehicleStatConverter.GetHullHalfExtents(other.VehicleDef, out float oHw, out float oHl);

                            if (IntersectsObb(center, headingDeg, halfW * 0.94f, halfL * 0.94f, oPos, oHead, oHw * 0.94f, oHl * 0.94f,
                                out Vector2 satNormal, out _))
                            {
                                res.Kind = ObbHitKind.OtherVehicle;
                                res.HitThing = other;
                                res.HitCell = cell;
                                res.PushNormal = satNormal;
                                return res;
                            }
                            lastSatSkippedVehId = other.thingIDNumber;
                        }
                        if (drive != VehicleDriveType.Unsupported && t != null && !t.Destroyed && t.def != null &&
                            BlocksDrive(t, drive, self.VehicleDef) &&
                            (overrideCrushIds == null || !overrideCrushIds.Contains(t.thingIDNumber)))
                        {
                            res.Kind = ObbHitKind.IndestructibleWall;
                            res.HitThing = t;
                            res.HitCell = cell;
                            res.PushNormal = (-d).sqrMagnitude > 0.001f ? (-d).normalized : -forward;
                            return res;
                        }
                    }
                }
            }

            res.Kind = ObbHitKind.Clear;
            return res;
        }

        /// <summary>
        /// Zero-allocation check returning true iff moving from (prevPos, prevHeading) to (nextPos, nextHeading)
        /// hits no NEW obstacle and strictly reduces penetration / increases clearance from every currently
        /// overlapping obstacle (allowing reverse or escape out of tight wall/rock/vehicle contacts).
        /// </summary>
        public static bool IsStrictlySeparatingMove(
            Map map,
            VehiclePawn self,
            Vector2 prevPos,
            float prevHeading,
            Vector2 nextPos,
            float nextHeading,
            float halfW,
            float halfL,
            bool allowRamDestructibles = false,
            System.Collections.Generic.HashSet<int> overrideCrushIds = null)
        {
            if (map == null)
            {
                return false;
            }

            ComputeObbAxes(prevHeading, out Vector2 prevRight, out Vector2 prevFwd);
            ComputeObbAxes(nextHeading, out Vector2 nextRight, out Vector2 nextFwd);

            float extX = Mathf.Abs(nextRight.x) * halfW + Mathf.Abs(nextFwd.x) * halfL;
            float extZ = Mathf.Abs(nextRight.y) * halfW + Mathf.Abs(nextFwd.y) * halfL;

            int minX = Mathf.FloorToInt(nextPos.x - extX);
            int maxX = Mathf.FloorToInt(nextPos.x + extX);
            int minZ = Mathf.FloorToInt(nextPos.y - extZ);
            int maxZ = Mathf.FloorToInt(nextPos.y + extZ);

            bool anyFound = false;
            bool anyStrictlyReduced = false;

            if (minX < 1 || minZ < 1 || maxX >= map.Size.x - 1 || maxZ >= map.Size.z - 1)
            {
                Vector2 mapCenter = new Vector2(map.Size.x * 0.5f, map.Size.z * 0.5f);
                if ((nextPos - mapCenter).sqrMagnitude >= (prevPos - mapCenter).sqrMagnitude - 0.00001f)
                {
                    return false;
                }
                anyFound = true;
                anyStrictlyReduced = true;
                minX = Math.Max(0, minX);
                minZ = Math.Max(0, minZ);
                maxX = Math.Min(map.Size.x - 1, maxX);
                maxZ = Math.Min(map.Size.z - 1, maxZ);
            }

            float testW = halfW + 0.28f;
            float testL = halfL + 0.28f;
            var drive = allowRamDestructibles || self == null
                ? VehicleDriveType.Unsupported : VehicleStatConverter.ClassifyDriveType(self.VehicleDef);
            int seenVeh0 = -1;
            int seenVeh1 = -1;

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    Vector2 cellCenter = new Vector2(x + 0.5f, z + 0.5f);
                    Vector2 dn = cellCenter - nextPos;
                    float penNext = Mathf.Min(
                        testW - Mathf.Abs(Vector2.Dot(dn, nextRight)),
                        testL - Mathf.Abs(Vector2.Dot(dn, nextFwd)));
                    if (penNext <= 0f)
                    {
                        continue;
                    }

                    IntVec3 cell = new IntVec3(x, 0, z);
                    bool cellBlocked = false;

                    TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
                    if (terrain != null && terrain.passability == Traversability.Impassable)
                    {
                        cellBlocked = true;
                    }

                    if (!cellBlocked)
                    {
                        Building edifice = cell.GetEdifice(map);
                        if (edifice != null)
                        {
                            bool blocks = edifice.def.passability == Traversability.Impassable;
                            if (!blocks && edifice is Building_Door door && !door.Open && !door.CanPhysicallyPass(self))
                            {
                                blocks = true;
                            }
                            if (blocks)
                            {
                                bool allowThis = allowRamDestructibles ||
                                                 (overrideCrushIds != null && overrideCrushIds.Contains(edifice.thingIDNumber));
                                bool canCollide = allowThis && edifice.def.useHitPoints && edifice.def.destroyable;
                                if (!canCollide)
                                {
                                    cellBlocked = true;
                                }
                            }
                        }
                    }

                    var things = map.thingGrid.ThingsListAtFast(cell);
                    if (!cellBlocked && drive != VehicleDriveType.Unsupported)
                    {
                        for (int i = 0; i < things.Count; i++)
                        {
                            Thing t = things[i];
                            if (t != null && !t.Destroyed && t.def != null &&
                                BlocksDrive(t, drive, self.VehicleDef) &&
                                (overrideCrushIds == null || !overrideCrushIds.Contains(t.thingIDNumber)))
                            {
                                cellBlocked = true;
                                break;
                            }
                        }
                    }

                    if (cellBlocked)
                    {
                        Vector2 dp = cellCenter - prevPos;
                        float penPrev = Mathf.Min(
                            testW - Mathf.Abs(Vector2.Dot(dp, prevRight)),
                            testL - Mathf.Abs(Vector2.Dot(dp, prevFwd)));
                        if (penPrev <= 0.001f || penNext > penPrev + 0.002f)
                        {
                            return false;
                        }
                        anyFound = true;
                        if (penNext < penPrev - 0.0001f || dn.sqrMagnitude > dp.sqrMagnitude + 0.00001f)
                        {
                            anyStrictlyReduced = true;
                        }
                    }

                    for (int i = 0; i < things.Count; i++)
                    {
                        if (things[i] is not VehiclePawn other || other == self || other.Destroyed || VehicleHeadingEngine.IsFlying(other))
                        {
                            continue;
                        }
                        int oid = other.thingIDNumber;
                        if (oid == seenVeh0 || oid == seenVeh1)
                        {
                            continue;
                        }
                        if (seenVeh0 < 0) seenVeh0 = oid;
                        else if (seenVeh1 < 0) seenVeh1 = oid;

                        Vector2 oPos;
                        float oHead;
                        if (!VehiclePhysicsEngine.TryGetContinuousPose(other, out oPos, out oHead, out _))
                        {
                            Vector3 tc = other.TrueCenter();
                            oPos = new Vector2(tc.x, tc.z);
                            oHead = VehicleHeadingEngine.ClampAngle360(other.FullRotation.AsAngle);
                        }
                        VehicleStatConverter.GetHullHalfExtents(other.VehicleDef, out float oHw, out float oHl);

                        if (IntersectsObb(nextPos, nextHeading, halfW * 0.94f, halfL * 0.94f,
                                oPos, oHead, oHw * 0.94f, oHl * 0.94f, out _, out float nextPenVeh))
                        {
                            bool prevHit = IntersectsObb(prevPos, prevHeading, halfW * 0.94f, halfL * 0.94f,
                                oPos, oHead, oHw * 0.94f, oHl * 0.94f, out _, out float prevPenVeh);
                            if (!prevHit || nextPenVeh > prevPenVeh + 0.002f)
                            {
                                return false;
                            }
                            anyFound = true;
                            if (nextPenVeh < prevPenVeh - 0.0001f ||
                                (oPos - nextPos).sqrMagnitude > (oPos - prevPos).sqrMagnitude + 0.00001f)
                            {
                                anyStrictlyReduced = true;
                            }
                        }
                    }
                }
            }

            return !anyFound || anyStrictlyReduced;
        }

        /// <summary>
        /// Checks straight-line OBB corridor clearance between two points (used for String Pulling).
        /// Uses an explicit positive clearanceMargin so Avoid-Mode paths never cut corners flush against walls!
        /// </summary>
        public static bool IsCorridorClear(
            Map map,
            VehiclePawn self,
            Vector2 from,
            Vector2 to,
            float halfW,
            float halfL,
            float clearanceMargin = 0.48f,
            System.Collections.Generic.HashSet<int> overrideCrushIds = null, float? departureHeading = null)
        {
            int blockedStep = 0;
            return IsCorridorClear(map, self, from, to, halfW, halfL, clearanceMargin, overrideCrushIds, ref blockedStep, departureHeading);
        }

        internal static bool IsCorridorClear(Map map, VehiclePawn self, Vector2 from, Vector2 to,
            float halfW, float halfL, float clearanceMargin, System.Collections.Generic.HashSet<int> overrideCrushIds,
            ref int blockedStep, float? departureHeading = null)
        {
            Vector2 delta = to - from;
            float dist = delta.magnitude;
            if (dist < 0.25f)
            {
                return true;
            }
            float heading = Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
            int steps = Mathf.Max(2, Mathf.CeilToInt(dist / 0.75f));
            float testW = halfW + clearanceMargin;
            float tightW = halfW + Mathf.Min(clearanceMargin, 0.14f);
            float testL = halfL + clearanceMargin * 0.65f;
            // Adjacent path candidates often hit the same wall. Swap the probe order, never skip a sample.
            int first = blockedStep > 1 && blockedStep <= steps ? blockedStep : 1;
            for (int step = 1; step <= steps; step++)
            {
                int i = step == 1 ? first : step == first ? 1 : step;
                float frac = i / (float)steps;
                // Slightly relax margin right at the start/end endpoints if the vehicle is parked near a wall
                bool nearEndpoint = i == 1 || i == steps;
                float w = nearEndpoint ? tightW : testW;
                float l = nearEndpoint ? halfL + Mathf.Min(clearanceMargin * 0.65f, 0.10f) : testL;
                Vector2 p = Vector2.Lerp(from, to, frac);
                ObbCollisionResult hit = CheckPose(map, self, p, heading, w, l, false, overrideCrushIds);
                // Relax only the planner's padding while leaving a wall. The first sample still faces the parked heading.
                if (departureHeading.HasValue && hit.HitThing is Building)
                {
                    float facing = i == 1 && Vector2.Dot(delta, hit.PushNormal) > 0f ? departureHeading.Value : heading;
                    hit = CheckPose(map, self, p, facing, halfW, halfL, false, overrideCrushIds);
                }
                // Along walls, retry with endpoint side clearance but keep the full length margin.
                else if (w > tightW && hit.Kind == ObbHitKind.IndestructibleWall && hit.HitThing is Building)
                    hit = CheckPose(map, self, p, heading, tightW, l, false, overrideCrushIds);
                else if (!nearEndpoint && hit.Kind == ObbHitKind.Clear) departureHeading = null;
                // A deck can fit the hull exactly, leaving no space for the planner's side margin.
                if (clearanceMargin > 0f && hit.Kind == ObbHitKind.ImpassableTerrain)
                {
                    Vector2 side = new Vector2(delta.y, -delta.x) / dist;
                    Vector2 bank = new Vector2(hit.HitCell.x + 0.5f, hit.HitCell.z + 0.5f);
                    Vector2 axis = bank - side * Vector2.Dot(bank - p, side);
                    IntVec3 cell = new IntVec3(Mathf.FloorToInt(axis.x), 0, Mathf.FloorToInt(axis.y));
                    if (cell.InBounds(map) && cell.GetEdifice(map) is Building deck && IsBridgeDeck(deck))
                        hit = CheckPose(map, self, p, heading, halfW, l, false, overrideCrushIds);
                }
                if (hit.Kind != ObbHitKind.Clear)
                {
                    blockedStep = i;
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Collects destructible obstacles (sandbags, barricades, enemy turrets, walls) and pawns
        /// overlapping the front/body of the vehicle OBB for high-speed ramming impacts.
        /// </summary>
        public static void CollectRamImpactsInObb(
            Map map,
            VehiclePawn self,
            Vector2 center,
            float headingDeg,
            float halfW,
            float halfL,
            System.Collections.Generic.List<Thing> outTargets)
        {
            outTargets.Clear();
            if (map == null || self == null)
            {
                return;
            }

            ComputeObbAxes(headingDeg, out Vector2 right, out Vector2 forward);
            float testW = halfW + 0.35f;
            float testL = halfL + 0.45f;
            float extX = Mathf.Abs(right.x) * testW + Mathf.Abs(forward.x) * testL;
            float extZ = Mathf.Abs(right.y) * testW + Mathf.Abs(forward.y) * testL;

            int minX = Mathf.Max(0, Mathf.FloorToInt(center.x - extX));
            int maxX = Mathf.Min(map.Size.x - 1, Mathf.FloorToInt(center.x + extX));
            int minZ = Mathf.Max(0, Mathf.FloorToInt(center.y - extZ));
            int maxZ = Mathf.Min(map.Size.z - 1, Mathf.FloorToInt(center.y + extZ));

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    Vector2 d = new Vector2(x + 0.5f, z + 0.5f) - center;
                    float lx = Vector2.Dot(d, right);
                    float lz = Vector2.Dot(d, forward);
                    if (Mathf.Abs(lx) > testW || Mathf.Abs(lz) > testL)
                    {
                        continue;
                    }

                    IntVec3 cell = new IntVec3(x, 0, z);
                    var things = map.thingGrid.ThingsListAtFast(cell);
                    for (int i = 0; i < things.Count; i++)
                    {
                        Thing t = things[i];
                        if (t == null || t == self || t.Destroyed || !t.Spawned)
                        {
                            continue;
                        }
                        if (t is Building b)
                        {
                            bool isObstacle = IsPhysicalObstacle(b);
                            if (isObstacle && b.def.useHitPoints && b.def.destroyable)
                            {
                                if (!outTargets.Contains(b))
                                {
                                    outTargets.Add(b);
                                }
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Computes terrain rolling-resistance multiplier under the vehicle's current position.
        /// </summary>
        public static float SampleTerrainDragMultiplier(Map map, Vector2 pos, VehicleDef def)
        {
            if (map == null) return 1f;
            IntVec3 cell = new IntVec3(Mathf.FloorToInt(pos.x), 0, Mathf.FloorToInt(pos.y));
            if (!cell.InBounds(map)) return 1f;
            TerrainDef t = map.terrainGrid.TerrainAt(cell);
            if (t == null) return 1f;
            // Paved/concrete roads: low rolling drag (0.65x); mud/marsh/snow: higher drag (up to 2.2x)
            if (t.pathCost <= 0) return 0.72f;
            return Mathf.Clamp(0.85f + t.pathCost / 28f, 0.72f, 2.4f);
        }
    }
}
