using System.Collections.Generic;
using UnityEngine;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    // One route per body. Geometry and driving constraints move together when traffic changes the path.
    internal sealed class VehicleRoute
    {
        private enum PointKind : byte { Normal, Detour, BridgeEntry, BridgeExit }
        private readonly record struct Point(Vector2 Position, PointKind Kind);
        private readonly List<Point> points = new(32);
        private int progressIndex = -1, stalledTicks;
        private float closestDistance, bestAngle;

        internal int Index { get; private set; }
        internal int Count => points.Count;
        internal Vector2 this[int index] => points[index].Position;
        internal bool LocalDetour { get; set; }
        internal Vector2 Current => this[Index];
        internal bool AtLastPoint => Index >= Count - 1;
        internal bool AtBridgePoint => Index < Count &&
            points[Index].Kind is PointKind.BridgeEntry or PointKind.BridgeExit;

        internal void Clear()
        {
            points.Clear();
            Index = 0;
            progressIndex = -1;
            LocalDetour = false;
        }

        internal void Add(Vector2 position) => points.Add(new(position, PointKind.Normal));
        internal void ReplaceLast(Vector2 position) => points[^1] = points[^1] with { Position = position };

        internal void AddBridge(Vector2 entry, Vector2 exit)
        {
            LocalDetour = true;
            points.Add(new(entry, PointKind.BridgeEntry));
            points.Add(new(exit, PointKind.BridgeExit));
        }

        internal void InsertDetour(Vector2 via)
        {
            points.Insert(Index, new(via, PointKind.Detour));
            LocalDetour = true;
            progressIndex = -1;
        }

        internal void Truncate(int count) => points.RemoveRange(count, Count - count);
        internal void RemovePrefix(int count) => points.RemoveRange(0, count);

        // The planner builds the parking arc first, then follows parent links back to the start.
        internal void FinishBacktrack(int arcLength, Vector2 goal)
        {
            points.Reverse(0, arcLength);
            points.Reverse();
            if (arcLength == 0) Add(goal);
        }

        internal Vector2 Advance(VehiclePhysicsBody body, float lookahead)
        {
            if (Count == 0) return body.CurrentLeg.DestPos;
            float slip = Mathf.Abs(body.LateralSpeed);
            bool drifting = slip > 0.65f;
            float distance = LocalDetour ? Mathf.Min(lookahead, 2.6f) :
                lookahead + (drifting ? Mathf.Clamp(slip * 0.95f, 0.6f, 2.2f) : 0f);

            while (!AtLastPoint)
            {
                float threshold = AtBridgePoint && body.Profile.DriveType == VehicleDriveType.Tracked
                    ? 0.35f : distance;
                if (!CanAdvance(body.Pos, this[Index], this[Index + 1], threshold, drifting)) break;
                Index++;
            }
            return this[Index];
        }

        private static bool CanAdvance(Vector2 pos, Vector2 current, Vector2 next, float threshold, bool drifting)
        {
            float distance = Vector2.Distance(pos, current);
            if (distance <= threshold) return true;

            Vector2 segment = next - current;
            float length = segment.magnitude;
            float toNext = Vector2.Distance(pos, next);
            if (drifting && toNext <= distance * 1.04f && distance < Mathf.Max(threshold * 3.5f, 8f))
                return true;
            if (length <= 0.25f) return false;

            float along = Vector2.Dot(pos - current, segment / length);
            return drifting
                ? along > -0.35f && toNext < length + 1.5f && distance < Mathf.Max(threshold * 3.2f, 7.5f)
                : along > length * 0.30f && toNext < distance;
        }

        internal bool IsStalled(VehiclePhysicsBody body, int tick)
        {
            if (Index >= Count) return false;
            Vector2 delta = this[Index] - body.Pos;
            float remaining = delta.magnitude;
            float heading = body.HeadingDeg + (body.CurrentLeg.ForceReverse ? 180f : 0f);
            float angle = Mathf.Abs(Mathf.DeltaAngle(heading, Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg));
            // A wide turn can initially increase distance. Credit only new best alignment.
            bool changed = progressIndex != Index;
            if (changed || remaining < closestDistance - 0.15f || (remaining > 3f && angle < bestAngle - 8f))
            {
                progressIndex = Index;
                closestDistance = changed ? remaining : Mathf.Min(remaining, closestDistance);
                bestAngle = changed ? angle : Mathf.Min(angle, bestAngle);
                stalledTicks = 0;
                return false;
            }
            return tick >= body.YieldUntil && ++stalledTicks >= 240;
        }
    }
}
