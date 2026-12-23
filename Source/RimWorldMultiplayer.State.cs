using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class MultiplayerOrders
    {
        internal static partial class Relay
        {
            private static readonly Dictionary<int, string> names = new();
            private static readonly HashSet<int> spectators = new();
            private static float nextRoster, nextFrame;
            private static bool connected;

            internal static string Name(int slot) => names.TryGetValue(slot, out var name) ? name : null;

            internal static void Reset()
            {
                names.Clear();
                spectators.Clear();
                pendingOrders.Clear();
                sightFields.Clear();
                modeFrame = -1;
                outgoing.SetLength(0);
                nextSend = 0;
                nextRoster = nextFrame = 0;
                connected = false;
            }

            internal static void Update()
            {
                if (!Active)
                {
                    if (!connected) return;
                    foreach (var map in Find.Maps)
                        foreach (var v in VehiclePhysicsEngine.VehiclesOn(map))
                            if (VehiclePhysicsEngine.TryGetBody(v, out var body))
                            {
                                body.RemoteDefault = body.RemoteLimit = 0f;
                                if (body.Driver != null) VehiclePhysicsEngine.OrderBrakeStop(v);
                            }
                    DirectDriving.Clear();
                    Reset();
                    return;
                }
                connected = true;
                float now = Time.realtimeSinceStartup;
                FlushInputs(now);
                if (now < nextFrame) return;
                nextFrame = now + 0.05f;
                bool refresh = now >= nextRoster;
                if (refresh)
                {
                    nextRoster = now + 0.5f;
                    names.Clear();
                    spectators.Clear();
                    foreach (var row in players())
                    {
                        var columns = row.Split('\t');
                        if (columns.Length < 6 || columns[5] != "1" || !int.TryParse(columns[0], out int slot)) continue;
                        names[slot] = columns[1];
                        if (columns[4] == "1") spectators.Add(slot);
                    }
                }
                if (!isHost())
                {
                    // A vehicle handed back to VF (parking, flight, faction change)
                    // stops receiving VP snapshots. Drop the old pose and driver.
                    if (refresh)
                        foreach (var map in Find.Maps)
                            foreach (var v in VehiclePhysicsEngine.VehiclesOn(map))
                                if (VehiclePhysicsEngine.TryGetBody(v, out var b) && b.NextRelay > 0 && b.NextRelay < now)
                                {
                                    b.NextRelay = 0;
                                    b.RemoteDefault = b.RemoteLimit = 0f;
                                    b.RemoteQueue = b.RemoteRouteTruncated = false;
                                    b.HasContinuousPose = false;
                                    b.Driver = null;
                                    b.ResetTransientNavigationState();
                                    if (v.CompVehicleTurrets?.Turrets is { } turrets)
                                        foreach (var t in turrets)
                                        {
                                            Bootstrap.ClearManualAimOnly(t);
                                            Bootstrap.RemoteTargets(t)?.Clear();
                                        }
                                }
                    return;
                }
                if (refresh && sightFields.Count > 0)
                    foreach (var key in sightFields.Keys.Where(k => !Find.Maps.Contains(k.map)).ToArray()) sightFields.Remove(key);
                ResumeOrders();
                RefreshSight();
                foreach (var map in Find.Maps)
                {
                    if (sendComponent != null && map.GetComponent<SpeedZones>() is { PendingSync: true } zones)
                    {
                        zones.PendingSync = false;
                        sendComponent(zones);
                    }
                    foreach (var v in VehiclePhysicsEngine.VehiclesOn(map))
                    {
                        if (!v.Spawned || v.Faction?.IsPlayer != true) continue;
                        if (!VehiclePhysicsEngine.TryGetBody(v, out var body))
                        {
                            if (v.CompVehicleTurrets?.Turrets?.Count is not > 0) continue;
                            body = VehiclePhysicsEngine.GetBody(v);
                        }
                        if (refresh && body.Driver is { } driver && (!names.ContainsKey(driver.Player) || !Authorized(driver.Player, v)))
                            VehiclePhysicsEngine.OrderBrakeStop(v);
                        bool hull = body.Initialized && body.HasContinuousPose && body.LastMap == map &&
                            body.MoveOwner != VehicleMoveOwner.VanillaVf && VehiclePhysicsEngine.SupportsPhysics(v);
                        if (!hull && v.CompVehicleTurrets?.Turrets?.Count is not > 0) continue;
                        bool idle = (!hull || (body.Driver == null && !body.IsActiveOrCoasting)) && !Bootstrap.TurretsActive(v);
                        if (idle && body.NextRelay > now) continue;
                        body.NextRelay = idle ? now + 0.5f : 0;
                        // The native world already exposes hull and turret poses. Keep planned
                        // routes and targeting intent out of other colonies' packets.
                        string orders = null, pose = null;
                        foreach (int slot in names.Keys)
                        {
                            if (slot == LocalSlot) continue;
                            var data = Authorized(slot, v)
                                ? orders ??= State(v, hull ? body : null, true)
                                : pose ??= State(v, hull ? body : null, false);
                            publish(slot, Channel, data);
                        }
                    }
                }
            }

            // 16,384 Base64 characters. Each turret can include an aim point and a list of (thing, cell) pairs.
            private const int StateBytes = 16384 / 4 * 3;
            private const int TurretBytes = sizeof(int) + 3 * sizeof(float) + sizeof(bool) + sizeof(ushort);
            private const int TargetBytes = 2 * sizeof(int);
            private static readonly MemoryStream snapshot = new(512);
            private static readonly BinaryWriter snapshotWriter = new(snapshot);

            private static string State(VehiclePawn v, VehiclePhysicsBody b, bool orders)
            {
                snapshot.SetLength(0);
                var w = snapshotWriter;
                w.Write(v.thingIDNumber);
                w.Write(v.Map.uniqueID);
                w.Write(b != null);
                if (b != null) WriteHull(w, b, orders);
                w.Write(orders && VehicleAreaDestruction.HasAnyQueuedTargets(v));
                var turrets = v.CompVehicleTurrets?.Turrets;
                int count = Math.Min(255, turrets?.Count ?? 0);
                w.Write((byte)count);
                bool includeSpeed = orders && b != null;
                int budget = StateBytes - (int)snapshot.Length - count * TurretBytes - (includeSpeed ? sizeof(float) + sizeof(bool) : 0);
                for (int i = 0; i < count; i++)
                {
                    var t = turrets[i];
                    w.Write(t.uniqueID);
                    w.Write(t.TurretRotation - (t.attachedTo?.TurretRotation ?? 0f));
                    Vector3 point = default;
                    bool aim = orders && Bootstrap.TryGetManualAimPoint(t, out point);
                    w.Write(aim);
                    if (aim) { w.Write(point.x); w.Write(point.z); }
                    var targets = orders ? VehicleAreaDestruction.QueueTargets(t) : null;
                    int n = Math.Min(budget / TargetBytes, targets?.Count ?? 0);
                    w.Write((ushort)n);
                    for (int j = 0; j < n; j++)
                    {
                        var target = targets[j];
                        w.Write(target.thingIDNumber);
                        w.Write(target.Map == v.Map ? v.Map.cellIndices.CellToIndex(target.Position) : -1);
                    }
                    budget -= n * TargetBytes;
                }
                // Keep the v4 hull layout. Older clients can ignore this optional trailer.
                if (includeSpeed)
                {
                    w.Write(b.SpeedOverride > 0f);
                    w.Write(SpeedZones.Limit(v, b, b.Pos));
                }
                return Convert.ToBase64String(snapshot.GetBuffer(), 0, (int)snapshot.Length);
            }

            private static void WriteHull(BinaryWriter w, VehiclePhysicsBody b, bool orders)
            {
                w.Write(Find.TickManager.TicksGame);
                w.Write(orders ? b.Driver?.Player ?? -1 : -1);
                w.Write(orders ? b.Driver?.SentTick ?? -1 : -1);
                w.Write(orders ? b.Driver?.Session ?? 0 : 0);
                w.Write(b.Pos.x); w.Write(b.Pos.y); w.Write(b.HeadingDeg);
                w.Write(b.Velocity.x); w.Write(b.Velocity.y);
                w.Write(b.ForwardSpeed); w.Write(b.LateralSpeed); w.Write(b.YawRateDeg); w.Write(b.SteerAngleDeg);
                w.Write(orders ? b.SpeedLimit : 1f);
                w.Write(b.BoggedInDeepWater);
                int legs = orders && b.HasActiveOrder ? Math.Min(b.QueuedLegs.Count + 1, 64) : 0;
                w.Write((byte)legs);
                for (int i = 0; i < legs; i++)
                {
                    var leg = i == 0 ? b.CurrentLeg : b.QueuedLegs[i - 1];
                    w.Write(leg.DestPos.x); w.Write(leg.DestPos.y); w.Write(leg.DestHeadingDeg);
                    w.Write(leg.HasDestHeading); w.Write(leg.AllowCollision); w.Write(leg.FullSpeedArrival); w.Write(leg.ForceReverse);
                    w.Write(leg.TargetThing?.thingIDNumber ?? 0);
                }
                // Show the same remaining waypoints as the host. Never shortcut a truncated route.
                int remaining = legs > 0 ? b.Route.Count - b.Route.Index : 0;
                int points = Math.Min(byte.MaxValue, remaining);
                w.Write(remaining > points);
                w.Write((byte)points);
                for (int i = 0; i < points; i++)
                {
                    var p = b.Route[b.Route.Index + i];
                    w.Write(p.x); w.Write(p.y);
                }
            }

            private static void ReceiveState(string payload)
            {
                if (!Client || Current.ProgramState != ProgramState.Playing) return;
                using var r = new BinaryReader(new MemoryStream(Convert.FromBase64String(payload)));
                var v = Vehicle(r.ReadInt32());
                if (v == null || v.Map.uniqueID != r.ReadInt32()) return;
                var b = VehiclePhysicsEngine.GetBody(v);
                if (r.ReadBoolean()) ReadHull(r, v, VehiclePhysicsEngine.EnsureInitialized(v));
                else if (b.HasContinuousPose || b.Driver != null)
                {
                    b.Driver = null;
                    b.HasContinuousPose = false;
                    b.ResetTransientNavigationState();
                }
                b.NextRelay = Time.realtimeSinceStartup + 2f;
                b.RemoteQueue = r.ReadBoolean();
                int count = r.ReadByte();
                var turrets = v.CompVehicleTurrets?.Turrets;
                for (int i = 0; i < count; i++)
                {
                    int id = r.ReadInt32();
                    float angle = r.ReadSingle();
                    bool aim = r.ReadBoolean();
                    var point = aim ? new Vector3(r.ReadSingle(), 0, r.ReadSingle()) : default;
                    int index = i < turrets?.Count && turrets[i].uniqueID == id ? i : Mount(v, id);
                    int n = r.ReadUInt16();
                    if (index < 0) { r.BaseStream.Position += n * TargetBytes; continue; }
                    var turret = turrets[index];
                    var targets = Bootstrap.RemoteTargets(turret, n > 0);
                    targets?.Clear();
                    for (int j = 0; j < n; j++)
                    {
                        int target = r.ReadInt32(), cell = r.ReadInt32();
                        if (cell < 0)
                        {
                            if (Target(target, v.Map) is { } interior) targets.Add(interior);
                            continue;
                        }
                        if (cell >= v.Map.cellIndices.NumGridCells) continue;
                        foreach (var thing in v.Map.thingGrid.ThingsListAtFast(v.Map.cellIndices.IndexToCell(cell)))
                            if (thing.thingIDNumber == target) { targets.Add(thing); break; }
                    }
                    turret.TurretRotation = angle;
                    if (aim) Bootstrap.RemoteAim(turret, point);
                    else Bootstrap.ClearManualAimOnly(turret);
                }
                b.RemoteDefault = b.RemoteLimit = 0f;
                if (r.BaseStream.Length - r.BaseStream.Position == sizeof(float) + sizeof(bool))
                {
                    if (!r.ReadBoolean())
                    {
                        b.RemoteDefault = b.SpeedOverride;
                        b.SpeedOverride = 0f;
                    }
                    b.RemoteLimit = r.ReadSingle();
                }
            }

            private static void ReadHull(BinaryReader r, VehiclePawn v, VehiclePhysicsBody b)
            {
                int tick = r.ReadInt32();
                int owner = r.ReadInt32();
                int sent = r.ReadInt32();
                int sessionId = r.ReadInt32();
                b.LastTickSimulated = tick;
                b.HasContinuousPose = true;
                b.PrevPos = b.Pos;
                b.PrevHeadingDeg = b.HeadingDeg;
                b.Pos = new Vector2(r.ReadSingle(), r.ReadSingle());
                b.HeadingDeg = r.ReadSingle();
                b.Velocity = new Vector2(r.ReadSingle(), r.ReadSingle());
                b.ForwardSpeed = r.ReadSingle(); b.LateralSpeed = r.ReadSingle();
                b.YawRateDeg = r.ReadSingle(); b.SteerAngleDeg = r.ReadSingle();
                b.SpeedOverride = r.ReadSingle();
                b.BoggedInDeepWater = r.ReadBoolean();
                if (owner < 0) b.Driver = null;
                else
                {
                    var input = b.Driver ??= new Input();
                    input.Player = owner;
                    if (owner == LocalSlot && sessionId == DirectDriving.Session && (input.Session != sessionId || input.SentTick != sent))
                    {
                        VehiclePhysicsEngine.GetCachedProfile(v);
                        DrivePreview.Confirm(v, sent, tick);
                    }
                    input.Session = sessionId;
                    input.SentTick = sent;
                }
                int legs = r.ReadByte();
                b.HasActiveOrder = legs > 0;
                b.CurrentLeg = default;
                b.MoveOwner = legs > 0 || owner >= 0 ? VehicleMoveOwner.Physics : VehicleMoveOwner.None;
                b.QueuedLegs.Clear();
                b.Route.Clear();
                for (int i = 0; i < legs; i++)
                {
                    var leg = new VehicleNavLeg {
                        DestPos = new Vector2(r.ReadSingle(), r.ReadSingle()), DestHeadingDeg = r.ReadSingle(),
                        HasDestHeading = r.ReadBoolean(), AllowCollision = r.ReadBoolean(),
                        FullSpeedArrival = r.ReadBoolean(), ForceReverse = r.ReadBoolean()
                    };
                    int target = r.ReadInt32();
                    if (target > 0) leg.TargetThing = Target(target, v.Map);
                    if (i == 0) b.CurrentLeg = leg;
                    else b.QueuedLegs.Add(leg);
                }
                b.RemoteRouteTruncated = r.ReadBoolean();
                int points = r.ReadByte();
                for (int i = 0; i < points; i++) b.Route.Add(new Vector2(r.ReadSingle(), r.ReadSingle()));
            }
        }
    }
}
