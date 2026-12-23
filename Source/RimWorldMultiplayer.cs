using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Vehicles.Rendering;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    // General1337's RimWorld Multiplayer simulates only on the server. Keep rwmt's
    // lockstep flags separate: async routes and damage stay entirely on this host.
    internal static partial class MultiplayerOrders
    {
        internal static partial class Relay
        {
            internal enum Op : byte { Drive, Move, Speed, Aim, Area, Halt, Disembark, Cycle, Auto, Empty, Load }

#if NETFRAMEWORK
            // General1337's host-authoritative API is only available on RimWorld 1.7.
            internal static bool Active => false;
            internal static bool Client => false;
            internal static bool Sending => false;
            internal static int LocalSlot => -1;
            internal static string Name(int slot) => null;
            internal static Action LocalAction(Action action) => action;
            internal static bool Send(VehiclePawn v, Op op, Action<System.IO.BinaryWriter> write) => false;
            internal static bool CanIssueVfMove(VehiclePawn vehicle) => true;
            internal static bool HiddenHere(Thing target) => false;
            internal static Visibility Tracking(VehiclePawn vehicle, Thing target) => Visibility.Visible;
            internal static bool FilterVisible(List<Thing> targets, int requested) => true;
            internal static void Install(Harmony harmony) { }
            internal static void Update() { }
            internal static void Reset() { }
#else
            private const string Channel = "VehiclePhysics.v4";
            private static Func<bool> sessionActive, isHost;
            private static Func<int> localSlot, currentPlayer;
            private static Func<string[]> players;
            private static Func<int, object, string> refusal;
            private static Func<object, IDisposable> colony;
            private static Func<int, IDisposable> messages;
            private static Func<string, string, bool> send;
            private static Func<int, string, string, bool> publish;
            private static Func<object, bool> sendComponent;
            private static Func<MethodInfo, string> localMethod;
            private static readonly HashSet<MethodInfo> registered = new();
            internal static bool Active => sessionActive?.Invoke() == true;
            internal static bool Client => Active && !isHost();
            internal static int LocalSlot => localSlot();
            internal static bool Sending => Active && sender < 0;

            internal static void Install(Harmony harmony)
            {
                if (!ModsConfig.IsActive("rimworld.multiplayer")) return;
                var api = AccessTools.TypeByName("RimworldMultiplayer.Compat.CompatApi");
                try
                {
                    T Bind<T>(string name) where T : Delegate =>
                        (api?.GetMethod(name, BindingFlags.Public | BindingFlags.Static)
                            ?? throw new MissingMethodException("CompatApi", name)).CreateDelegate<T>();
                    isHost = Bind<Func<bool>>("IsHost");
                    localSlot = Bind<Func<int>>("LocalPlayer");
                    currentPlayer = Bind<Func<int>>("CurrentPlayer");
                    try { BindVision(api.Assembly); }
                    catch (Exception ex) { Log.Warning("[Vehicle Physics] Remote target visibility unavailable: " + ex.Message); }
                    players = Bind<Func<string[]>>("Players");
                    refusal = Bind<Func<int, object, string>>("ControlRefusal");
                    colony = Bind<Func<object, IDisposable>>("ColonyScope");
                    messages = Bind<Func<int, IDisposable>>("PersonalMessages");
                    send = Bind<Func<string, string, bool>>("SendInput");
                    publish = Bind<Func<int, string, string, bool>>("SendToPlayer");
                    try
                    {
                        sendComponent = Bind<Func<object, bool>>("SendNow");
                        Check(Bind<Func<Type, Action<object>, Action<object>, string>>("RegisterApplyCallbacks")(
                            typeof(SpeedZones), null, component => ((SpeedZones)component).InvalidateOverlay()));
                    }
                    catch (Exception ex) { Log.Warning("[Vehicle Physics] Immediate speed zone sync unavailable: " + ex.Message); }
                    // A guest must keep its own selected driver and drag state even
                    // when the generic static-field synchronizer snapshots the host.
                    var local = Bind<Func<Type, string, string>>("RegisterLocalStaticField");
                    foreach (var type in new[] { typeof(DirectDriving), typeof(DrivePreview), typeof(VehicleOrderUI),
                                                 typeof(VehicleAreaDestruction), typeof(MultiplayerOrders), typeof(Relay) })
                        foreach (var field in AccessTools.GetDeclaredFields(type))
                            if (field.IsStatic && !field.IsLiteral && !typeof(Delegate).IsAssignableFrom(field.FieldType))
                                Check(local(type, field.Name));
                    Check(Bind<Func<Type, string[], string>>("RegisterPersonalSettings")(typeof(MultiplayerPreferences),
                        new[] { nameof(MultiplayerPreferences.prediction), nameof(MultiplayerPreferences.leadTicks) }));
                    localMethod = Bind<Func<MethodInfo, string>>("RegisterLocalMethod");
                    Check(Bind<Func<string, Action<int, string>, string>>("RegisterInputChannel")(Channel, Receive));
                    Check(Bind<Func<string, Action<string>, string>>("RegisterPlayerHandler")(Channel, ReceiveState));
                    harmony.Patch(AccessTools.Method(typeof(Root), nameof(Root.Update)),
                        postfix: new HarmonyMethod(typeof(SmoothVehicleGameComponent), nameof(SmoothVehicleGameComponent.UpdateClient)));
                    var commit = AccessTools.Method(typeof(Command_TargeterCooldownAction), "CommitTarget");
                    if (commit != null)
                        harmony.Patch(commit, prefix: new HarmonyMethod(typeof(MultiplayerOrders), nameof(Commit)) { priority = Priority.First });
                    foreach (var button in new[] { nameof(VehicleTurret.SubGizmo_FireMode), nameof(VehicleTurret.SubGizmo_AutoTarget),
                        nameof(VehicleTurret.SubGizmo_RemoveAmmo), nameof(VehicleTurret.SubGizmo_ReloadFromInventory) })
                        harmony.Patch(AccessTools.Method(typeof(VehicleTurret), button),
                            postfix: new HarmonyMethod(typeof(Relay), nameof(TurretButton)));
                    sessionActive = Bind<Func<bool>>("InSession");
                }
                catch (Exception ex)
                {
                    Log.Error("[Vehicle Physics] RimWorld Multiplayer API: " + ex);
                }
            }

            internal static bool CanIssueVfMove(VehiclePawn vehicle)
            {
                if (!VehiclePhysicsEngine.TryGetBody(vehicle, out var b) || b.Driver == null) return true;
                int player = currentPlayer();
                if (player == b.Driver.Player) return true;
                if (player == LocalSlot) RejectOccupied(vehicle);
                return false;
            }

            private static bool Available(VehicleTurret turret, bool only = false) =>
                turret?.IsTargetable == true && turret.vehicle.CompUpgradeTree?.Upgrading != true &&
                !turret.IsDisabled(out _) && (only ? Bootstrap.CanAimEvenWithoutAmmo(turret) : !turret.TurretDisabled);

            private static void Check(string result)
            {
                if (result?.StartsWith("refused|", StringComparison.Ordinal) == true)
                    throw new InvalidOperationException(result);
            }

            // The native UI relay otherwise replays the click on the host before
            // the player has chosen the heading, modifiers, or even entered driving.
            internal static Action LocalAction(Action action)
            {
                if (localMethod != null && registered.Add(action.Method)) Check(localMethod(action.Method));
                return action;
            }

            // VF invokes these callbacks directly from GizmoOnGUI. Route just the
            // user actions, never the simulation's automatic reload or target scan.
            private static void TurretButton(VehicleTurret __0, MethodBase __originalMethod, ref VehicleTurret.SubGizmo __result)
            {
                if (!Sending || __result == null) return;
                var t = __0;
                var op = __originalMethod.Name switch {
                    nameof(VehicleTurret.SubGizmo_FireMode) => Op.Cycle,
                    nameof(VehicleTurret.SubGizmo_AutoTarget) => Op.Auto,
                    nameof(VehicleTurret.SubGizmo_RemoveAmmo) => Op.Empty,
                    _ => Op.Load
                };
                __result = new VehicleTurret.SubGizmo(__result.drawGizmo, __result.canClick,
                    LocalAction(() => Click(t, op)), __result.tooltip);
            }

            private static void Click(VehicleTurret t, Op op)
            {
                var v = t.vehicle;
                int id = t.uniqueID;
                if (id < 0 || Index(t) < 0) return;
                if (op != Op.Load || t.def.ammunition == null || t.def.genericAmmo)
                {
                    Send(v, op, w => w.Write(id));
                    return;
                }
                var options = new List<FloatMenuOption>();
                foreach (var ammo in v.inventory.innerContainer.Select(x => x.def).Distinct().Where(t.ContainsAmmoDefOrShell))
                    options.Add(new FloatMenuOption(ammo.LabelCap, LocalAction(() =>
                        Send(v, Op.Load, w => { w.Write(id); w.Write(ammo.shortHash); }))));
                if (options.Count == 0) options.Add(new FloatMenuOption("VF_VehicleTurrets_NoAmmoToReload".Translate(), null));
                Find.WindowStack.Add(new FloatMenu(options));
            }

            internal static int Mount(VehiclePawn v, int id)
            {
                if (id >= 0 && v.CompVehicleTurrets?.Turrets is { } list)
                    for (int i = 0; i < list.Count; i++)
                        if (list[i].uniqueID == id) return i;
                return -1;
            }

            private static VehiclePawn Vehicle(int id)
            {
                foreach (var map in Find.Maps)
                    if (VehiclePhysicsEngine.VehicleById(map, id) is { } vehicle) return vehicle;
                return null;
            }

            private static Thing Target(int id, Map map)
            {
                if (id <= 0) return null;
                foreach (var pawn in map.mapPawns.AllPawnsSpawned)
                    if (pawn.thingIDNumber == id) return pawn;
                foreach (var t in map.listerThings.AllThings)
                    if (t.thingIDNumber == id) return t;
                if (VehicleMapBridge.Active)
                    foreach (var interior in Find.Maps)
                        if (interior != map)
                            foreach (var p in interior.mapPawns.AllPawnsSpawned)
                                if (p.thingIDNumber == id && VehicleMapBridge.OnMap(p, map)) return p;
                return null;
            }
#endif
        }
    }
}
