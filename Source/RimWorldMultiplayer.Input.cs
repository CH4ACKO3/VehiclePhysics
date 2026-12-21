using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class MultiplayerOrders
    {
        internal static partial class Relay
        {
            // CT accepts 512 Base64 characters per input and 40 inputs/second.
            // Pack one frame of commands in order, including begin/release edges.
            private const int PacketBytes = 384;
            private static readonly MemoryStream outgoing = new(PacketBytes);
            private static readonly BinaryWriter inputWriter = new(outgoing);
            private static readonly Dictionary<(int vehicle, int mount), Queue<Order>> pendingOrders = new();
            private static float nextSend;

            internal static bool Send(VehiclePawn v, Op op, Action<BinaryWriter> write)
            {
                if (v?.Spawned != true || v.Faction != Faction.OfPlayer) return false;
                if (isHost())
                {
                    // Host execution can invoke another order synchronously.
                    using var local = new MemoryStream(32);
                    using var writer = new BinaryWriter(local);
                    WriteCommand(writer);
                    ReceiveOne(LocalSlot, local.GetBuffer(), 0, (int)local.Length);
                    return true;
                }

                int start = (int)outgoing.Length;
                outgoing.WriteByte(0);
                WriteCommand(inputWriter);
                outgoing.GetBuffer()[start] = checked((byte)(outgoing.Length - start - 1));
                return true;

                void WriteCommand(BinaryWriter writer)
                {
                    writer.Write((byte)op);
                    writer.Write(v.thingIDNumber);
                    write(writer);
                }
            }

            private static void FlushInputs(float now)
            {
                if (outgoing.Length == 0 || now < nextSend) return;
                var data = outgoing.GetBuffer();
                int bytes = 0;
                while (bytes < outgoing.Length && bytes + 1 + data[bytes] <= PacketBytes)
                    bytes += 1 + data[bytes];
                if (send(Channel, Convert.ToBase64String(data, 0, bytes)))
                {
                    int remaining = (int)outgoing.Length - bytes;
                    if (remaining > 0) Buffer.BlockCopy(outgoing.GetBuffer(), bytes, outgoing.GetBuffer(), 0, remaining);
                    outgoing.SetLength(remaining);
                }
                nextSend = now + 0.03f;
            }

            private static void Receive(int player, string payload)
            {
                if (!Active || !isHost() || Current.ProgramState != ProgramState.Playing || player < 0) return;
                byte[] data;
                try { data = Convert.FromBase64String(payload); }
                catch (FormatException) { return; }
                for (int i = 0; i < data.Length;)
                {
                    int size = data[i++];
                    if (size < 5 || size > data.Length - i) return;
                    ReceiveOne(player, data, i, size);
                    i += size;
                }
            }

            private enum OrderResult { Applied, Rejected, Pending }

            private struct Order
            {
                internal int Player, Vehicle, Mount, Requested, Target;
                internal Op Action;
                internal MoveFlags Flags;
                internal Vector2 Destination;
                internal float Heading;
                internal IntVec3 Cell;
                internal bool AimOnly;
                internal Vector3 Start, End;
            }

            private static bool Authorized(int player, VehiclePawn v) => v?.Faction?.IsPlayer == true &&
                !spectators.Contains(player) && refusal(player, v).NullOrEmpty();

            private static void ReceiveOne(int player, byte[] data, int offset, int length)
            {
                using var r = new BinaryReader(new MemoryStream(data, offset, length, false));
                var op = (Op)r.ReadByte();
                var v = Vehicle(r.ReadInt32());
                if (!Authorized(player, v)) return;
                using var scope = colony(v.Faction);
                using var notice = messages(player);
                int previous = sender;
                sender = player;
                try
                {
                    if (!Owns(v)) return;
                    switch (op)
                    {
                        case Op.Drive when length == 18:
                            int forward = r.ReadSByte(), turn = r.ReadSByte();
                            bool brake = r.ReadBoolean(), release = r.ReadBoolean(), begin = r.ReadBoolean();
                            if (begin && release) return;
                            if (begin && CanOrderMove(v)) pendingOrders.Remove((v.thingIDNumber, -1));
                            ApplyDrive(v, forward, turn, brake, release, begin, r.ReadInt32(), r.ReadInt32());
                            break;
                        case Op.Move when length == 22:
                        case Op.Aim when length == 22:
                        case Op.Area when length == 25:
                            ReadOrder(player, v, op, r);
                            break;
                        case Op.Speed when length == 9:
                            Speed(v, r.ReadSingle());
                            break;
                        case Op.Cycle or Op.Auto or Op.Empty or Op.Load when length == 9 || (op == Op.Load && length == 11):
                            var gun = Turret(v, Mount(v, r.ReadInt32()));
                            if (gun == null) return;
                            if (op == Op.Cycle && gun.def.fireModes.Count > 1) gun.CycleFireMode();
                            if (op == Op.Auto && gun.CanAutoTarget) gun.SwitchAutoTarget();
                            if (op == Op.Empty && gun.def.ammunition != null && gun.shellCount > 0) gun.TryClearChamber();
                            if (op != Op.Load || gun.def.magazineCapacity <= 0) return;
                            if (gun.def.ammunition == null) gun.Reload();
                            else
                            {
                                var ammo = gun.def.genericAmmo ? gun.def.ammunition.AllowedThingDefs.FirstOrDefault()
                                    : length == 11 ? DefDatabase<ThingDef>.GetByShortHash(r.ReadUInt16()) : null;
                                if (ammo != null && gun.ContainsAmmoDefOrShell(ammo) && v.inventory.innerContainer.Contains(ammo))
                                    gun.Reload(ammo);
                            }
                            break;
                        case Op.Disembark when length == 9:
                            int pawnId = r.ReadInt32();
                            if (pawnId >= -1 && !VehicleHeadingEngine.IsFlying(v) && VehicleEntityCollision.CanSafelyDisembarkNow(v))
                                CrewDraftState.Disembark(v, pawnId, SmoothVehicleMod.Settings.alwaysDraftOnManualExit);
                            break;
                        case Op.Halt when length == 9:
                            int stop = r.ReadInt32();
                            if (stop == -1)
                            {
                                foreach (var key in pendingOrders.Keys.Where(k => k.vehicle == v.thingIDNumber && k.mount >= 0).ToArray())
                                    pendingOrders.Remove(key);
                            }
                            else
                            {
                                pendingOrders.Remove((v.thingIDNumber, stop));
                                stop = Mount(v, stop);
                                if (stop < 0) return;
                            }
                            Halt(v, stop);
                            break;
                    }
                }
                finally { sender = previous; }
            }

            private static void ReadOrder(int player, VehiclePawn v, Op op, BinaryReader r)
            {
                var order = new Order { Player = player, Vehicle = v.thingIDNumber, Action = op,
                    Mount = op == Op.Move ? -1 : r.ReadInt32(), Requested = Find.TickManager.TicksGame };
                if (op == Op.Move)
                {
                    order.Destination = new Vector2(r.ReadSingle(), r.ReadSingle());
                    order.Heading = r.ReadSingle();
                    order.Flags = (MoveFlags)r.ReadByte();
                    order.Target = r.ReadInt32();
                }
                else if (op == Op.Aim)
                {
                    order.Cell = new IntVec3(r.ReadInt32(), 0, r.ReadInt32());
                    order.Target = r.ReadInt32();
                    order.AimOnly = r.ReadBoolean();
                }
                else
                {
                    order.Start = new Vector3(r.ReadSingle(), 0, r.ReadSingle());
                    order.End = new Vector3(r.ReadSingle(), 0, r.ReadSingle());
                }

                var key = (order.Vehicle, order.Mount);
                bool append = op == Op.Area || (order.Flags & MoveFlags.Append) != 0;
                if (append && pendingOrders.TryGetValue(key, out var queue))
                {
                    queue.Enqueue(order);
                    return;
                }
                var result = Execute(v, order);
                if (result != OrderResult.Rejected && !append) pendingOrders.Remove(key);
                if (result == OrderResult.Pending)
                {
                    var pending = new Queue<Order>();
                    pending.Enqueue(order);
                    pendingOrders[key] = pending;
                }
                // A guest releases direct driving as soon as it submits a move.
                if (op == Op.Move && player != LocalSlot && VehiclePhysicsEngine.TryGetBody(v, out var body) &&
                    body.Driver?.Player == player) VehiclePhysicsEngine.OrderBrakeStop(v);
            }

            private static OrderResult Execute(VehiclePawn v, Order order)
            {
                if (order.Action == Op.Move)
                {
                    var dest = order.Destination;
                    if (!CanOrderMove(v) || !v.Drafted || DirectDriving.Deployed(v) ||
                        !(dest.x >= 0 && dest.y >= 0 && dest.x < v.Map.Size.x && dest.y < v.Map.Size.z) ||
                        !float.IsFinite(order.Heading) || Math.Abs(order.Heading) > 720f || (byte)order.Flags >= 64 ||
                        (order.Target != 0 && (order.Flags & MoveFlags.FullSpeed) == 0)) return OrderResult.Rejected;
                }
                int index = order.Action == Op.Move ? -1 : Mount(v, order.Mount);
                var gun = index >= 0 ? Turret(v, index) : null;
                if (order.Action != Op.Move && !Available(gun, order.AimOnly)) return OrderResult.Rejected;
                if (order.Action == Op.Area)
                {
                    if (!float.IsFinite(order.Start.x) || !float.IsFinite(order.Start.z) ||
                        !float.IsFinite(order.End.x) || !float.IsFinite(order.End.z)) return OrderResult.Rejected;
                    int added = VehicleAreaDestruction.CommitBoxSelection(gun, order.Start, order.End, order.Requested, out bool pending);
                    if (pending) return OrderResult.Pending;
                    if (added > 0) ResetPreviewIdleTicks(v);
                    return OrderResult.Applied;
                }

                Thing target = null;
                if (order.Target != 0)
                {
                    target = Target(order.Target, v.Map);
                    if (target == null || target == v || (order.Action == Op.Move && target.Map != v.Map)) return OrderResult.Rejected;
                    var sight = ForOrder(target, order.Requested);
                    if (sight == Visibility.Pending) return OrderResult.Pending;
                    if (sight == Visibility.Hidden) return OrderResult.Rejected;
                }
                if (order.Action == Op.Move) Move(v, order.Destination, order.Heading, order.Flags, target);
                else if (target != null) Aim(v, index, target, order.AimOnly);
                else if (order.Cell.InBounds(v.Map)) Aim(v, index, order.Cell, order.AimOnly);
                else return OrderResult.Rejected;
                return OrderResult.Applied;
            }

            private static void ResumeOrders()
            {
                if (pendingOrders.Count == 0) return;
                foreach (var (key, queue) in pendingOrders.ToArray())
                {
                    var v = Vehicle(key.vehicle);
                    while (queue.Count > 0)
                    {
                        var order = queue.Peek();
                        int previous = sender;
                        try
                        {
                            if (names.ContainsKey(order.Player) && Authorized(order.Player, v))
                            {
                                using var scope = colony(v.Faction);
                                using var notice = messages(order.Player);
                                sender = order.Player;
                                if (Owns(v) && Execute(v, order) == OrderResult.Pending) break;
                            }
                        }
                        catch (Exception ex) { Log.Error("[Vehicle Physics] Pending order: " + ex); }
                        finally { sender = previous; }
                        queue.Dequeue();
                    }
                    if (queue.Count == 0) pendingOrders.Remove(key);
                }
            }
        }
    }
}
