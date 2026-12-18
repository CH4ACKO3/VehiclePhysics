using System.Collections.Generic;
using UnityEngine;
using Vehicles;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    // Short forward detours only. Keep the VF route if the search budget runs out.
    internal static class LocalVehiclePlanner
    {
        private const int Budget = 192;
        private const float Step = 2f;
        private readonly record struct Node(Vector2 Pos, float Heading, float Cost, int Parent);

        // Connect a search node to a straight parking approach via a tangent and a circular turn.
        public static bool TryPark(VehiclePawn vehicle, VehiclePhysicsBody body, VehicleNavLeg leg, Vector2 start, float startHeading)
        {
            var p = body.Profile;
            float radius = Mathf.Max(p.DriveType == VehicleDriveType.Tracked ? 4f : 5f, p.MinTurnRadius * 1.22f);
            VehicleOBBCollision.ComputeObbAxes(leg.DestHeadingDeg, out var right, out var forward);
            float lead = p.DriveType == VehicleDriveType.Tracked ? 5f : 3.5f;
            Vector2 entry = leg.DestPos - forward * lead;
            float width = p.HalfWidth + 0.22f, length = p.HalfLength + 0.15f;
            if (!VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, entry, leg.DestPos, width, length, 0f))
                return false;
            int originalCount = body.Waypoints.Count;
            int side = Vector2.Dot(start - entry, right) < 0f ? -1 : 1;
            for (int attempt = 0; attempt < 2; attempt++, side = -side)
            {
                Vector2 center = entry + right * (side * radius);
                Vector2 offset = center - start;
                if (offset.magnitude <= radius) continue;
                float heading = Mathf.Atan2(offset.x, offset.y) * Mathf.Rad2Deg -
                    side * Mathf.Asin(radius / offset.magnitude) * Mathf.Rad2Deg;
                float sweep = Mathf.Repeat((leg.DestHeadingDeg - heading) * side, 360f);
                if (sweep > 125f || Mathf.Abs(Mathf.DeltaAngle(startHeading, heading)) > 42f) continue;
                float direct = Vector2.Distance(start, leg.DestPos);
                float distance = Mathf.Sqrt(offset.sqrMagnitude - radius * radius) + radius * sweep * Mathf.Deg2Rad + lead;
                if (distance > direct + Mathf.Min(9f, direct * 0.27f)) continue;
                int count = Mathf.Max(1, Mathf.CeilToInt(radius * sweep * Mathf.Deg2Rad / Step));
                Vector2 prev = start;
                bool clear = true;
                for (int i = 0; i <= count; i++)
                {
                    float angle = heading + side * sweep * i / count;
                    VehicleOBBCollision.ComputeObbAxes(angle, out var normal, out _);
                    Vector2 point = center - normal * (side * radius);
                    if (!VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, prev, point, width, length, 0f))
                    {
                        clear = false;
                        break;
                    }
                    body.Waypoints.Add(point);
                    prev = point;
                }
                if (clear)
                {
                    body.Waypoints.Add(leg.DestPos);
                    return true;
                }
                body.Waypoints.RemoveRange(originalCount, body.Waypoints.Count - originalCount);
            }
            return false;
        }

        public static IEnumerable<bool> TryPlan(VehiclePawn vehicle, VehiclePhysicsBody body, Vector2 goal, VehicleNavLeg? parking, int budget = Budget)
        {
            var p = body.Profile;
            var route = body.Waypoints;
            float[] remaining = new float[route.Count];
            for (int i = route.Count - 2; i >= 0; i--)
                remaining[i] = remaining[i + 1] + Vector2.Distance(route[i], route[i + 1]);
            float width = p.HalfWidth + 0.45f;
            float length = p.HalfLength + 0.35f;
            float turn = Mathf.Min(30f, Step * Mathf.Rad2Deg / Mathf.Max(1f, p.MinTurnRadius));
            var open = new System.Collections.Generic.PriorityQueue<Node, float>();
            var closed = new HashSet<(int, int, int)>();
            var nodes = new List<Node>(budget);
            open.Enqueue(new Node(body.Pos, body.HeadingDeg, 0f, -1), 0f);

            while (nodes.Count < budget && open.TryDequeue(out Node node, out _))
            {
                var key = (Mathf.RoundToInt(node.Pos.x), Mathf.RoundToInt(node.Pos.y),
                    Mathf.RoundToInt(Mathf.Repeat(node.Heading, 360f) / 15f) % 24);
                if (!closed.Add(key)) continue;
                int index = nodes.Count;
                if (index > 0 && index % (parking.HasValue ? 3 : 6) == 0) yield return false;
                nodes.Add(node);
                Vector2 delta = goal - node.Pos;
                float angle = Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
                int prefix = route.Count;
                if (index > 0 && (parking.HasValue && delta.sqrMagnitude > 64f &&
                    TryPark(vehicle, body, parking.Value, node.Pos, node.Heading) ||
                    Mathf.Abs(Mathf.DeltaAngle(node.Heading, angle)) <= turn * 0.65f &&
                    VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, node.Pos, goal, width, length, 0f)))
                {
                    route.RemoveRange(0, prefix);
                    int tail = route.Count;
                    for (int i = index; i > 0; i = nodes[i].Parent)
                        route.Add(nodes[i].Pos);
                    route.Reverse(0, tail);
                    route.Reverse();
                    if (tail == 0) route.Add(goal);
                    yield return true;
                    yield break;
                }

                for (int steer = -1; steer <= 1; steer++)
                {
                    float yaw = steer * turn;
                    Vector2 pos = node.Pos;
                    bool clear = true;
                    for (int j = 1; j <= 4; j++)
                    {
                        float heading = node.Heading + yaw * j / 4f;
                        VehicleOBBCollision.ComputeObbAxes(heading - yaw / 8f, out _, out Vector2 forward);
                        pos += forward * (Step / 4f);
                        if (VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, pos, heading, width, length).Kind != ObbHitKind.Clear)
                        {
                            clear = false;
                            break;
                        }
                    }
                    if (!clear) continue;
                    float cost = node.Cost + Step + 0.15f * Mathf.Abs(steer);
                    // Bias the search toward the clearance point or the VF route.
                    float nearest = float.MaxValue, along = 0f;
                    Vector2 start = body.Pos;
                    for (int i = 0; i < route.Count; i++)
                    {
                        Vector2 segment = route[i] - start;
                        float t = Mathf.Clamp01(Vector2.Dot(pos - start, segment) / Mathf.Max(0.001f, segment.sqrMagnitude));
                        Vector2 projection = start + segment * t;
                        float offset = (pos - projection).sqrMagnitude;
                        if (offset < nearest)
                        {
                            nearest = offset;
                            along = remaining[i] + Vector2.Distance(projection, route[i]);
                        }
                        start = route[i];
                    }
                    float priority = cost + 1.25f * along + 0.85f * Mathf.Sqrt(nearest);
                    open.Enqueue(new Node(pos, node.Heading + yaw, cost, index), priority);
                }
            }
        }
    }
}
