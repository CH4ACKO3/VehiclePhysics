using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using CH4AcKO3.ImmersionCore.Vfx;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Vehicles.Rendering;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    // Bind only in an MP installation. The sender comes from MP's command, never from the payload.
    internal static partial class MultiplayerOrders
    {
        private static Func<bool> active, inInterface, hosting;
        internal static bool Networked => Active || Relay.Active;
        internal static bool LocalInput => Interface || Relay.Sending;
        internal static bool HostAuthoritative => Relay.Active;
        internal static bool Replica => Relay.Client;
        internal static bool SimulatesDrivers => (Active && !Interface) || (HostAuthoritative && !Replica);
        internal static int InputTick(VehiclePhysicsBody body) => HostAuthoritative ? Find.TickManager.TicksGame : body.LastTickSimulated;
        internal static Action LocalAction(Action action) => Relay.LocalAction(action);
        internal static bool CanIssueVfMove(VehiclePawn vehicle) => !HostAuthoritative || Relay.CanIssueVfMove(vehicle);
        internal static void UpdateSession() => Relay.Update();
        internal static void ResetSession() => Relay.Reset();

        internal enum Visibility { Visible, Hidden, Pending }
        internal static bool HiddenHere(Thing target) => Relay.HiddenHere(target);
        internal static Visibility Tracking(VehiclePawn vehicle, Thing target) => Relay.Tracking(vehicle, target);
        internal static bool LostSight(VehiclePawn vehicle, Thing target) => Tracking(vehicle, target) != Visibility.Visible;
        internal static bool FilterVisible(List<Thing> targets, int requested) => !HostAuthoritative || Relay.FilterVisible(targets, requested);

        internal static bool ForwardDisembark(VehiclePawn vehicle, int pawnId)
        {
            if (!Relay.Sending) return false;
            Relay.Send(vehicle, Relay.Op.Disembark, w => w.Write(pawnId));
            return true;
        }

        private static FieldInfo playerId, session, localId;
        private static Func<int, object> playerById;
        private static PropertyInfo username;
        private static float nextRosterCheck;
        internal static bool Local(Input owner) =>
            Relay.Active ? Relay.LocalSlot == owner.Player :
            session?.GetValue(null) is { } current && (int)localId.GetValue(current) == owner.Player;
        private static int sender = -1;
        internal static bool Active => active?.Invoke() == true;
        internal static bool Interface => inInterface?.Invoke() == true;
        internal static bool Host => hosting?.Invoke() == true;

        internal static void Install(Harmony harmony)
        {
            Relay.Install(harmony);
            if (!ModsConfig.IsActive("rwmt.multiplayer")) return;
            var api = AccessTools.TypeByName("Multiplayer.API.MP");
            var sync = AccessTools.TypeByName("Multiplayer.Client.Sync");
            var context = AccessTools.TypeByName("Multiplayer.Client.AsyncTimeComp");
            var command = AccessTools.TypeByName("Multiplayer.Common.ScheduledCommand");
            if (api == null || context == null || command == null || sync == null)
            {
                Log.Error("[Vehicle Physics] Unsupported Multiplayer build.");
                return;
            }
            // The 1.7 compat port accidentally syncs a LINQ filter as a dev button.
            // Leave the actual gizmo actions and other mods' patches alone.
            foreach (var nested in typeof(CompVehicleTurrets).GetNestedTypes(BindingFlags.NonPublic))
                foreach (var predicate in AccessTools.GetDeclaredMethods(nested))
                    if (predicate.Name.StartsWith("<CompGetGizmosExtra>b__", StringComparison.Ordinal) &&
                        predicate.ReturnType == typeof(bool) &&
                        predicate.GetParameters() is [{ ParameterType: var p }] && p == typeof(VehicleRoleHandler) &&
                        Harmony.GetPatchInfo(predicate) is { } patches)
                        foreach (var patch in patches.Transpilers)
                            if (patch.PatchMethod.DeclaringType?.FullName == "Multiplayer.Client.SyncTemplates")
                                harmony.Unpatch(predicate, patch.PatchMethod);

            active = AccessTools.PropertyGetter(api, "IsInMultiplayer").CreateDelegate<Func<bool>>();
            inInterface = AccessTools.PropertyGetter(api, "InInterface").CreateDelegate<Func<bool>>();
            hosting = AccessTools.PropertyGetter(api, "IsHosting").CreateDelegate<Func<bool>>();
            var lookup = AccessTools.Method(api, "GetPlayerById", new[] { typeof(int) });
            playerById = lookup?.CreateDelegate<Func<int, object>>();
            username = lookup?.ReturnType.GetProperty("Username");
            playerId = AccessTools.Field(command, "playerId");
            session = AccessTools.Field(AccessTools.TypeByName("Multiplayer.Client.Multiplayer"), "session");
            localId = AccessTools.Field(session.FieldType, "playerId");
            harmony.Patch(AccessTools.Method(context, "ExecuteCmd"),
                prefix: new HarmonyMethod(typeof(MultiplayerOrders), nameof(Enter)),
                finalizer: new HarmonyMethod(typeof(MultiplayerOrders), nameof(Exit)));
            var register = sync.GetMethods().Single(m => m.Name == "RegisterSyncMethod" &&
                m.GetParameters()[0].ParameterType == typeof(MethodInfo));
            object Bind(Type type, string name, bool hostOnly = false)
            {
                var handler = register.Invoke(null, new object[] { AccessTools.Method(type, name), null });
                if (hostOnly) AccessTools.Method(handler.GetType(), "SetHostOnly").Invoke(handler, null);
                return handler;
            }
            Bind(typeof(MultiplayerOrders), nameof(Drive));
            Bind(typeof(MultiplayerOrders), nameof(ReleaseDisconnected), true);
            Bind(typeof(MultiplayerOrders), nameof(Move));
            Bind(typeof(MultiplayerOrders), nameof(Speed));
            Bind(typeof(MultiplayerOrders), nameof(Aim));
            Bind(typeof(MultiplayerOrders), nameof(Area));
            Bind(typeof(MultiplayerOrders), nameof(Halt));
            Bind(typeof(MultiplayerOrders), nameof(Service));
            Bind(typeof(MultiplayerOrders), nameof(Route), true);
            Bind(typeof(CrewDraftState), nameof(CrewDraftState.Disembark));
            var vfMove = Bind(typeof(VehicleOrderUI), nameof(VehicleOrderUI.OrderVfMove));
            var setContext = AccessTools.Method(vfMove.GetType(), "SetContext");
            setContext.Invoke(vfMove, new[] { Enum.Parse(setContext.GetParameters()[0].ParameterType, "QueueOrder_Down") });

            // Current 1.7 VF uses a named commit. Older compatibility patches expect a lambda
            // and never reach the reload, mode and effect registrations.
            var commit = AccessTools.Method(typeof(Command_TargeterCooldownAction), "CommitTarget");
            if (commit != null)
            {
                harmony.Patch(commit, prefix: new HarmonyMethod(typeof(MultiplayerOrders), nameof(Commit)));
                var turret = typeof(VehicleTurret);
                // Fuel-powered turrets can handle reload and unload without calling the base implementation.
                foreach (var type in turret.AllSubclasses().Prepend(turret))
                {
                    foreach (var method in new[] {
                        AccessTools.DeclaredMethod(type, nameof(VehicleTurret.Reload), new[] { typeof(ThingDef), typeof(bool) }),
                        AccessTools.DeclaredMethod(type, nameof(VehicleTurret.CycleFireMode), Type.EmptyTypes),
                        AccessTools.DeclaredMethod(type, nameof(VehicleTurret.SwitchAutoTarget), Type.EmptyTypes),
                        AccessTools.DeclaredMethod(type, nameof(VehicleTurret.TryClearChamber), Type.EmptyTypes)
                    })
                    {
                        if (method == null || method.IsAbstract || method.GetBaseDefinition().DeclaringType != turret) continue;
                        harmony.Patch(method, prefix: new HarmonyMethod(typeof(MultiplayerOrders),
                            method.Name == nameof(VehicleTurret.Reload) ? nameof(Reload) : nameof(ChangeMode)) { priority = Priority.First });
                    }
                }
                foreach (var type in new[] { turret, typeof(Verb_ShootRealistic) })
                    if (AccessTools.Method(type, "InitTurretMotes") is { } motes)
                        harmony.Patch(motes, prefix: new HarmonyMethod(typeof(MultiplayerOrders), nameof(BeginEffects)) { priority = Priority.First },
                            finalizer: new HarmonyMethod(typeof(MultiplayerOrders), nameof(EndEffects)));
            }
            // Visibility and particle budgets differ between clients. Keep their random draws local.
            foreach (var name in new[] { nameof(VfxPrimitives.EmitImpactDustBurst), nameof(VfxPrimitives.EmitDebrisBurst),
                         nameof(VfxPrimitives.EmitDirectionalSparks) })
                harmony.Patch(AccessTools.Method(typeof(VfxPrimitives), name),
                    prefix: new HarmonyMethod(typeof(MultiplayerOrders), nameof(BeginEffects)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(MultiplayerOrders), nameof(EndEffects)));

            foreach (var name in new[] { "SetTarget", "StartTicking", "AlignToAngleRestricted" })
                harmony.Patch(AccessTools.Method(typeof(VehicleTurret), name),
                    prefix: new HarmonyMethod(typeof(MultiplayerOrders), nameof(SimulationOnly)) { priority = Priority.First });
            harmony.Patch(AccessTools.PropertyGetter(typeof(TurretTargeter), "Turret"),
                postfix: new HarmonyMethod(typeof(MultiplayerOrders), nameof(LocalTargeter)));
            // VF advances hull recoil inside the camera rect, but uses DrawPos for aiming.
            harmony.Patch(AccessTools.PropertyGetter(typeof(Vehicle_RecoilTracker), nameof(Vehicle_RecoilTracker.Recoil)),
                prefix: new HarmonyMethod(typeof(MultiplayerOrders), nameof(AllowVisualRecoil)));
#if !NETFRAMEWORK
            harmony.Patch(AccessTools.Method(typeof(TurretTargeter), nameof(TurretTargeter.TargeterUpdate)),
                transpiler: new HarmonyMethod(typeof(MultiplayerOrders), nameof(GuardTargetPreview)));
#endif
        }

#if !NETFRAMEWORK
        private static IEnumerable<CodeInstruction> GuardTargetPreview(IEnumerable<CodeInstruction> instructions) =>
            instructions.MethodReplacer(AccessTools.Method(typeof(VehiclePawn), nameof(VehiclePawn.ResetIdleTicks)),
                AccessTools.Method(typeof(MultiplayerOrders), nameof(ResetPreviewIdleTicks)));
#endif

        internal static void ResetPreviewIdleTicks(VehiclePawn v)
        {
#if !NETFRAMEWORK
            if (!Interface) v.ResetIdleTicks();
#endif
        }

        private static void Enter(object __0, out int __state)
        {
            __state = sender;
            sender = (int)playerId.GetValue(__0);
        }
        private static void Exit(int __state) => sender = __state;
        private static bool SimulationOnly() => !Interface;
        private static bool AllowVisualRecoil() => !Active || Interface;
        private static void LocalTargeter(ref VehicleTurret __result)
        {
            if (Active && !Interface) __result = null;
        }

        internal static bool Owns(VehiclePawn v) => v != null && v.Spawned && !v.Destroyed &&
            v.Faction == Faction.OfPlayer && (!Active || sender >= 0);

        // Join points reload both peers. Keep the actual pose and orders, never a pathfinder
        // promise or a local keyboard state. A human driver must resume after reload.
        internal sealed class Leg : IExposable
        {
            internal VehicleNavLeg Value;
            public void ExposeData()
            {
                Scribe_Values.Look(ref Value.DestPos, "dest");
                Scribe_Values.Look(ref Value.DestHeadingDeg, "angle");
                Scribe_Values.Look(ref Value.HasDestHeading, "facing");
                Scribe_Values.Look(ref Value.AllowCollision, "ram");
                Scribe_Values.Look(ref Value.FullSpeedArrival, "full");
                Scribe_Values.Look(ref Value.ForceReverse, "reverse");
                Scribe_Values.Look(ref Value.PivotInPlace, "pivot");
                Scribe_Values.Look(ref Value.ManeuverPoint, "maneuver");
                Scribe_References.Look(ref Value.TargetThing, "target");
            }
        }

        internal sealed class Motion : IExposable
        {
            internal Vector2 Position, Velocity;
            internal float Heading, ForwardSpeed, LateralSpeed, YawRate, Steer;
            internal int Serial;
            internal bool Brake, Bogged, Goto;
            internal List<Leg> Orders;
            public void ExposeData()
            {
                Scribe_Values.Look(ref Position, "position");
                Scribe_Values.Look(ref Velocity, "velocity");
                Scribe_Values.Look(ref ForwardSpeed, "forwardSpeed");
                Scribe_Values.Look(ref LateralSpeed, "lateralSpeed");
                Scribe_Values.Look(ref Heading, "heading");
                Scribe_Values.Look(ref YawRate, "yawRate");
                Scribe_Values.Look(ref Steer, "steer");
                Scribe_Values.Look(ref Serial, "serial");
                Scribe_Values.Look(ref Brake, "brake");
                Scribe_Values.Look(ref Bogged, "bogged");
                Scribe_Values.Look(ref Goto, "goto");
                Scribe_Collections.Look(ref Orders, "orders", LookMode.Deep);
            }
        }

        internal static void ExposeMotion(VehiclePawn v)
        {
            var b = VehiclePhysicsEngine.GetBody(v);
            Scribe_Values.Look(ref b.LastMuzzleBlastTick, "vpLastMuzzleBlastTick", -9999);
            var motion = b.LoadedMotion;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (!v.Spawned || !b.Initialized || !b.HasContinuousPose || b.LastMap != v.Map ||
                    b.MoveOwner == VehicleMoveOwner.VanillaVf) return;
                motion = new Motion {
                    Position = b.Pos, Heading = b.HeadingDeg, Velocity = b.Velocity,
                    ForwardSpeed = b.ForwardSpeed, LateralSpeed = b.LateralSpeed,
                    YawRate = b.YawRateDeg, Steer = b.SteerAngleDeg, Serial = b.RouteSerial,
                    Brake = b.BrakingToHalt || b.Driver != null, Bogged = b.BoggedInDeepWater,
                    Goto = b.FromVfGotoJob
                };
                if (b.HasActiveOrder)
                {
                    motion.Orders = new() { new Leg { Value = b.CurrentLeg } };
                    foreach (var leg in b.QueuedLegs) motion.Orders.Add(new Leg { Value = leg });
                }
            }
            Scribe_Deep.Look(ref motion, "vpMotion");
            if (Scribe.mode == LoadSaveMode.LoadingVars) b.LoadedMotion = motion;
        }

        internal static void RestoreMotion(VehiclePawn v)
        {
            var b = VehiclePhysicsEngine.GetBody(v);
            var saved = b.LoadedMotion;
            b.LoadedMotion = null;
            if (saved == null || !VehiclePhysicsEngine.SupportsPhysics(v)) return;
            VehiclePhysicsEngine.EnsureInitialized(v);
            b.Pos = b.PrevPos = saved.Position;
            b.HeadingDeg = b.PrevHeadingDeg = saved.Heading;
            b.Velocity = saved.Velocity;
            b.ForwardSpeed = saved.ForwardSpeed;
            b.LateralSpeed = saved.LateralSpeed;
            b.YawRateDeg = saved.YawRate;
            b.SteerAngleDeg = saved.Steer;
            b.RouteSerial = saved.Serial;
            b.BrakingToHalt = saved.Brake;
            b.BoggedInDeepWater = saved.Bogged;
            if (saved.Orders is not { Count: > 0 } || !v.Drafted || !v.CanMoveFinal) return;
            VehiclePhysicsEngine.GetCachedProfile(v);
            b.FromVfGotoJob = saved.Goto;
            for (int i = 1; i < saved.Orders.Count; i++) b.QueuedLegs.Add(saved.Orders[i].Value);
            VehiclePhysicsEngine.ActivateLeg(v, b, saved.Orders[0].Value);
        }

        internal static string OccupiedReason(VehiclePawn v)
        {
            if (!LocalInput || v == null || !VehiclePhysicsEngine.TryGetBody(v, out var body) ||
                body.Driver is not { } owner || Local(owner)) return null;
            var player = playerById?.Invoke(owner.Player);
            var name = Relay.Active ? Relay.Name(owner.Player) : player == null ? null : username?.GetValue(player) as string;
            return "VehiclePhysics_DriverOccupied".Translate(name ?? $"#{owner.Player}");
        }

        internal static bool RejectOccupied(VehiclePawn v)
        {
            if (OccupiedReason(v) is not { } reason) return false;
            Messages.Message(reason, MessageTypeDefOf.RejectInput, false);
            return true;
        }

        // A roster update is local. Only the host may turn it into a synchronized stop.
        internal static void CheckDrivers()
        {
            if (!Interface || !Host || playerById == null || Time.realtimeSinceStartup < nextRosterCheck) return;
            nextRosterCheck = Time.realtimeSinceStartup + 0.25f;
            foreach (var map in Find.Maps)
                foreach (var v in VehiclePhysicsEngine.VehiclesOn(map))
                    if (VehiclePhysicsEngine.TryGetBody(v, out var body) && body.Driver is { } input &&
                        !Local(input) && playerById(input.Player) == null)
                        ReleaseDisconnected(v, input.Player, input.Expires);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReleaseDisconnected(VehiclePawn v, int player, int expires)
        {
            if (v != null && v.Spawned && VehiclePhysicsEngine.TryGetBody(v, out var body) &&
                body.Driver is { } input && input.Player == player && input.Expires == expires)
                VehiclePhysicsEngine.OrderBrakeStop(v);
        }

        internal const int Heartbeat = 12;
        internal static int DriverTimeout => SmoothVehicleMod.Settings.releaseAfterTicks;

        internal sealed class Input
        {
            internal int Player, Expires, Forward, Turn, SentTick, Session;
            internal bool Brake, Interrupted;

            // Brake on missing heartbeats, but let a delayed packet resume the same session.
            internal void CheckTimeout(VehiclePawn vehicle, int tick)
            {
                int remaining = Expires - tick;
                if (remaining <= 0 || !vehicle.Drafted || !vehicle.CanMoveFinal || DirectDriving.Deployed(vehicle))
                    VehiclePhysicsEngine.OrderBrakeStop(vehicle);
                else if (remaining <= DriverTimeout - SmoothVehicleMod.Settings.brakeAfterTicks)
                {
                    Forward = Turn = 0;
                    Brake = Interrupted = true;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Drive(VehiclePawn v, int forward, int turn, bool brake, bool release, bool begin, int sentTick)
        {
            if (Relay.Sending)
            {
                Relay.Send(v, Relay.Op.Drive, w => {
                    w.Write((sbyte)forward); w.Write((sbyte)turn); w.Write(brake);
                    w.Write(release); w.Write(begin); w.Write(sentTick); w.Write(DirectDriving.Session);
                });
                return;
            }
            ApplyDrive(v, forward, turn, brake, release, begin, sentTick, 0);
        }

        private static void ApplyDrive(VehiclePawn v, int forward, int turn, bool brake, bool release, bool begin, int sentTick, int sessionId)
        {
            if (!Owns(v)) return;
            var body = VehiclePhysicsEngine.GetBody(v);
            var input = body.Driver;
            if (input != null && (input.Player != sender || (!begin && input.Session != sessionId))) return;
            if (release)
            {
                if (input != null) VehiclePhysicsEngine.OrderBrakeStop(v);
                return;
            }
            if (!v.Drafted || !v.CanMoveFinal || DirectDriving.Deployed(v) || !VehiclePhysicsEngine.SupportsPhysics(v)) return;
            if (input == null)
            {
                if (!begin || !DirectDriving.StartMotion(v)) return;
                input = body.Driver = new Input { Player = sender };
            }
            input.Session = sessionId;
            input.Forward = Math.Sign(forward);
            input.Turn = Math.Sign(turn);
            input.Brake = brake;
            input.Interrupted = false;
            input.SentTick = sentTick;
            input.Expires = Find.TickManager.TicksGame + DriverTimeout;
            if (Local(input)) DrivePreview.Confirm(v, sentTick, body.LastTickSimulated);
        }

        // Harmony on RimWorld 1.6 cannot generate the MP invoker for eleven arguments.
        [Flags]
        private enum MoveFlags : byte
        {
            Facing = 1, Pivot = 2, Ram = 4, FullSpeed = 8, Reverse = 16, Append = 32
        }

        internal static bool Submit(VehiclePawn v, VehicleNavLeg leg, bool append)
        {
            if (!Networked) return VehiclePhysicsEngine.OrderMoveLeg(v, leg, append);
            if (!LocalInput || RejectOccupied(v)) return false;
            MoveFlags flags = 0;
            if (leg.HasDestHeading) flags |= MoveFlags.Facing;
            if (leg.PivotInPlace) flags |= MoveFlags.Pivot;
            if (leg.AllowCollision) flags |= MoveFlags.Ram;
            if (leg.FullSpeedArrival) flags |= MoveFlags.FullSpeed;
            if (leg.ForceReverse) flags |= MoveFlags.Reverse;
            if (append) flags |= MoveFlags.Append;
            if (Relay.Active)
            {
                bool sent = Relay.Send(v, Relay.Op.Move, w => {
                    w.Write(leg.DestPos.x); w.Write(leg.DestPos.y); w.Write(leg.DestHeadingDeg);
                    w.Write((byte)flags); w.Write(leg.TargetThing?.thingIDNumber ?? 0);
                });
                if (sent && Relay.Client && DirectDriving.IsLocalDriver(v)) DirectDriving.ReleaseForOrder(v);
                return sent;
            }
            Move(v, leg.DestPos, leg.DestHeadingDeg, flags, leg.TargetThing);
            return true;
        }

        internal static bool CanOrderMove(VehiclePawn v) => Owns(v) &&
            (VehiclePhysicsEngine.GetBody(v).Driver is not { } input || input.Player == sender);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Move(VehiclePawn v, Vector2 dest, float yaw, MoveFlags flags, Thing target)
        {
            if (!CanOrderMove(v) || !float.IsFinite(dest.x) || !float.IsFinite(dest.y) || !float.IsFinite(yaw) ||
                (target != null && target.Map != v.Map)) return;
            VehiclePhysicsEngine.OrderMoveLeg(v, new VehicleNavLeg {
                DestPos = dest, DestHeadingDeg = yaw, HasDestHeading = (flags & MoveFlags.Facing) != 0,
                PivotInPlace = (flags & MoveFlags.Pivot) != 0, AllowCollision = (flags & MoveFlags.Ram) != 0,
                FullSpeedArrival = (flags & MoveFlags.FullSpeed) != 0, ForceReverse = (flags & MoveFlags.Reverse) != 0,
                TargetThing = target
            }, (flags & MoveFlags.Append) != 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Speed(VehiclePawn v, float value)
        {
            if (Relay.Sending) { Relay.Send(v, Relay.Op.Speed, w => w.Write(value)); return; }
            if (CanOrderMove(v) && float.IsFinite(value))
                VehiclePhysicsEngine.GetBody(v).SpeedOverride = value == 0f ? 0f : Mathf.Clamp(value, 0.1f, 1f);
        }

        private static void BeginEffects(out bool __state)
        {
            __state = Active;
            if (__state) Rand.PushState();
        }
        private static void EndEffects(bool __state)
        {
            if (__state) Rand.PopState();
        }

        private static bool Reload(VehicleTurret __instance, ThingDef __0, bool __1)
        {
            if (!Interface) return true;
            Service(__instance.vehicle, Index(__instance), nameof(VehicleTurret.Reload), __0, __1);
            return false;
        }

        private static bool ChangeMode(VehicleTurret __instance, MethodBase __originalMethod)
        {
            if (!Interface) return true;
            Service(__instance.vehicle, Index(__instance), __originalMethod.Name, null, false);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Service(VehiclePawn v, int index, string command, ThingDef ammo, bool ignoreTimer)
        {
            var turret = Turret(v, index);
            if (turret == null) return;
            switch (command)
            {
                case nameof(VehicleTurret.Reload): turret.Reload(ammo, ignoreTimer); break;
                case nameof(VehicleTurret.CycleFireMode): turret.CycleFireMode(); break;
                case nameof(VehicleTurret.SwitchAutoTarget): turret.SwitchAutoTarget(); break;
                case nameof(VehicleTurret.TryClearChamber): turret.TryClearChamber(); break;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Halt(VehiclePawn v, int index)
        {
            if (Relay.Sending)
            {
                int id = index == -1 ? -1 : Turret(v, index)?.uniqueID ?? -2;
                if (id >= -1) Relay.Send(v, Relay.Op.Halt, w => w.Write(id));
                return;
            }
            if (index == -1)
            {
                if (Owns(v)) VehicleAreaDestruction.ClearAllQueues(v);
                return;
            }
            var turret = Turret(v, index);
            if (turret == null) return;
            VehicleAreaDestruction.ClearQueue(turret);
            Bootstrap.ClearManualAimOnly(turret);
            Bootstrap.ClearTargetWithoutMemory(turret);
        }

        private static bool Commit(Command_TargeterCooldownAction __instance, LocalTargetInfo __0)
        {
            if (!LocalInput) return true;
            Target(__instance.turret, __0, false);
            return false;
        }

        internal static int Index(VehicleTurret turret)
        {
            if (turret?.vehicle?.CompVehicleTurrets?.Turrets is not { } list) return -1;
            for (int i = 0; i < list.Count; i++) if (list[i] == turret) return i;
            // A guest refresh can replace turret instances during a targeting gesture.
            if (Relay.Client && turret.uniqueID >= 0)
                for (int i = 0; i < list.Count; i++) if (list[i]?.uniqueID == turret.uniqueID) return i;
            return -1;
        }

        internal static void Target(VehicleTurret turret, LocalTargetInfo target, bool only)
        {
            var v = turret.vehicle;
            Aim(v, Index(turret), target, only);
        }

        private static VehicleTurret Turret(VehiclePawn v, int index)
        {
            if (!Owns(v) || v.CompVehicleTurrets?.Turrets is not { } list || (uint)index >= (uint)list.Count) return null;
            return list[index];
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Aim(VehiclePawn v, int index, LocalTargetInfo target, bool only)
        {
            if (Relay.Sending)
            {
                if (Turret(v, index) is not { uniqueID: >= 0 } gun || !target.IsValid || Relay.HiddenHere(target.Thing)) return;
                Relay.Send(v, Relay.Op.Aim, w => {
                    w.Write(gun.uniqueID); w.Write(target.Cell.x); w.Write(target.Cell.z);
                    w.Write(target.Thing?.thingIDNumber ?? 0); w.Write(only);
                });
                return;
            }
            var turret = Turret(v, index);
            if (turret == null || !target.IsValid) return;
            if (target.HasThing)
            {
                if (!target.Thing.Spawned || !VehicleMapBridge.OnMap(target.Thing, v.Map)) return;
            }
            else if (!target.Cell.InBounds(v.Map)) return;
#if !NETFRAMEWORK
            if (Networked) v.ResetIdleTicks();
#endif
            if (only) Bootstrap.SetManualAimOnly(turret, target);
            else
            {
                VehicleAreaDestruction.ClearQueue(turret);
                turret.SetTarget(target);
                turret.ResetPrefireTimer();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Area(VehiclePawn v, int index, Vector3 start, Vector3 end)
        {
            if (Relay.Sending)
            {
                if (Turret(v, index) is not { uniqueID: >= 0 } gun) return;
                Relay.Send(v, Relay.Op.Area, w => {
                    w.Write(gun.uniqueID); w.Write(start.x); w.Write(start.z); w.Write(end.x); w.Write(end.z);
                });
                return;
            }
            var turret = Turret(v, index);
            if (turret != null && VehicleAreaDestruction.CommitBoxSelection(turret, start, end) > 0)
                ResetPreviewIdleTicks(v);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Route(VehiclePawn v, int serial, int[] cells)
        {
            if (v == null || !v.Spawned) return;
            var body = VehiclePhysicsEngine.GetBody(v);
            if (body.RouteSerial == serial && body.Planning != null) body.RouteCells = cells;
        }
    }
}
