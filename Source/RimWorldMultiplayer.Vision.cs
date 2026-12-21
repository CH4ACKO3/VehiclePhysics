using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class MultiplayerOrders
    {
        internal static partial class Relay
        {
            private static Predicate<Thing> localHidden;
            private static Func<object> rules;
            private static Func<int> localViewer;
            private static Func<object, int> owner;
            private static Func<int, int, bool> shares;
            private static MethodInfo group, startVision, rivalLand;
            private static PropertyInfo visionMode;
            private static ConstructorInfo createView;
            private static FieldInfo visionJob;

            private static bool visionReady;

            private static void BindVision(Assembly assembly)
            {
                var vision = assembly.GetType("ColonyTogether.ColonyVision", true);
                var view = vision.GetNestedType("MapVision", BindingFlags.NonPublic);
                group = AccessTools.Method(assembly.GetType("ColonyTogether.SettlementData"), "Group");
                rules = AccessTools.PropertyGetter(assembly.GetType("ColonyTogether.OwnershipContext"), "Rules").CreateDelegate<Func<object>>();
                owner = AccessTools.Method(assembly.GetType("RimworldMultiplayer.Compat.CompatApi"), "ThingColony").CreateDelegate<Func<object, int>>();
                localHidden = AccessTools.Method(vision, "HiddenThing", new[] { typeof(Thing) }).CreateDelegate<Predicate<Thing>>();
                shares = AccessTools.Method(vision, "Shares").CreateDelegate<Func<int, int, bool>>();
                localViewer = AccessTools.PropertyGetter(vision, "Viewer").CreateDelegate<Func<int>>();
                visionMode = AccessTools.Property(vision, "Mode");
                createView = AccessTools.Constructor(view, new[] { typeof(Map) });
                startVision = AccessTools.Method(vision, "Start");
                visionJob = AccessTools.Field(view, "Job");
                rivalLand = AccessTools.Method(vision, "RivalLand");
                if (group == null || visionMode == null || createView == null || startVision == null ||
                    visionJob?.FieldType != typeof(Task<bool[]>) || rivalLand == null)
                    throw new MissingMemberException("ColonyVision");
                visionReady = true;
            }

            // CT's HiddenThing is tied to the local display, even inside ColonyScope.
            // Share one CT visibility calculation per remote colony/map, at CT's 15-tick cadence.
            private sealed class Sight(object view)
            {
                internal readonly object View = view;
                internal Task<bool[]> Job;
                internal bool[] Visible;
                internal int Started = -1, Completed = -1, LastUse;
            }

            private const int VisionInterval = 15;
            private static readonly Dictionary<(Map map, int viewer), Sight> sightFields = new();
            private static string mode;
            private static int modeFrame = -1;

            private static string Mode
            {
                get
                {
                    if (modeFrame == Time.frameCount) return mode;
                    modeFrame = Time.frameCount;
                    string current = visionMode.GetValue(null).ToString();
                    if (current != mode) sightFields.Clear();
                    return mode = current;
                }
            }

            internal static bool HiddenHere(Thing thing) =>
                thing != null && Active && (localHidden == null || localHidden(thing));

            private static int SenderColony() => Mode == "Off" || rules() is not { } data ? 0 :
                (int)group.Invoke(data, new object[] { sender });

            private static Visibility ForOrder(Thing target, int requested)
            {
                if (!Active) return Visibility.Visible;
                if (sender < 0 || sender == LocalSlot) return HiddenHere(target) ? Visibility.Hidden : Visibility.Visible;
                return visionReady ? CheckSight(SenderColony(), target, requested) : Visibility.Hidden;
            }

            internal static bool FilterVisible(List<Thing> targets, int requested)
            {
                int kept = 0;
                bool pending = false;
                for (int i = 0; i < targets.Count; i++)
                {
                    var sight = ForOrder(targets[i], requested);
                    if (sight == Visibility.Visible) targets[kept++] = targets[i];
                    if (sight == Visibility.Pending) pending = true;
                }
                targets.RemoveRange(kept, targets.Count - kept);
                return !pending;
            }

            internal static Visibility Tracking(VehiclePawn vehicle, Thing target)
            {
                if (target == null || !Active || vehicle?.Faction?.IsPlayer != true) return Visibility.Visible;
                if (!visionReady) return Visibility.Hidden;
                if (Mode == "Off") return Visibility.Visible;
                int viewer = owner(vehicle);
                if (Client || viewer == localViewer()) return HiddenHere(target) ? Visibility.Hidden : Visibility.Visible;
                return CheckSight(viewer, target, null);
            }

            // VF may scan only once per 60 ticks. Keep recently used fields warm
            // between scans, without continuously updating every colony on every map.
            private static void RefreshSight()
            {
                if (sightFields.Count == 0 || Mode == "Off") return;
                int tick = Find.TickManager.TicksGame;
                foreach (var pair in sightFields)
                {
                    var sight = pair.Value;
                    if (tick - sight.LastUse <= 60 && sight.Started + VisionInterval <= tick && Find.Maps.Contains(pair.Key.map))
                        UpdateSight(pair.Key.map, pair.Key.viewer, sight, tick);
                }
            }

            private static void UpdateSight(Map map, int viewer, Sight sight, int tick)
            {
                if (sight.Job != null)
                {
                    if (!sight.Job.IsCompleted) return;
                    sight.Visible = sight.Job.Status == TaskStatus.RanToCompletion ? sight.Job.Result : null;
                    sight.Completed = sight.Started;
                    sight.Job = null;
                }
                if (sight.Started >= 0 && tick - sight.Started < VisionInterval) return;
                startVision.Invoke(null, new object[] { map, sight.View, viewer, tick });
                sight.Started = tick;
                sight.Job = (Task<bool[]>)visionJob.GetValue(sight.View);
                if (sight.Job?.Status == TaskStatus.RanToCompletion)
                {
                    sight.Visible = sight.Job.Result;
                    sight.Completed = tick;
                    sight.Job = null;
                }
            }

            private static Visibility CheckSight(int viewer, Thing thing, int? requested)
            {
                if (viewer <= 0) return Visibility.Visible;
                var map = thing.MapHeld;
                if (map == null || !thing.PositionHeld.InBounds(map)) return Visibility.Hidden;
                int id = owner(thing);
                if (id != 0 && shares(viewer, id)) return Visibility.Visible;
                if (id == 0 && Mode == "Rivals" && !(bool)rivalLand.Invoke(null,
                    new object[] { rules(), map, map.cellIndices.CellToIndex(thing.PositionHeld), viewer })) return Visibility.Visible;

                var key = (map, viewer);
                int tick = Find.TickManager.TicksGame;
                if (!sightFields.TryGetValue(key, out var sight) || tick < sight.Started)
                    sightFields[key] = sight = new Sight(createView.Invoke(new object[] { map }));
                sight.LastUse = tick;
                UpdateSight(map, viewer, sight, tick);
                // A waiting order can consume its completed field even if a refresh
                // has already started. Tracking never treats a cold cache as loss.
                int oldest = requested.HasValue ? Math.Min(requested.Value, tick - VisionInterval + 1) : tick - 2 * VisionInterval;
                if (sight.Visible == null || sight.Completed < oldest)
                    return sight.Job == null ? Visibility.Hidden : Visibility.Pending;
                foreach (var cell in thing.OccupiedRect())
                    if (cell.InBounds(map) && sight.Visible[map.cellIndices.CellToIndex(cell)]) return Visibility.Visible;
                return Visibility.Hidden;
            }
        }
    }
}
