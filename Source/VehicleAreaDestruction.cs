using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Vehicles.Rendering;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    /// <summary>
    /// Area Destruction (区域摧毁) for VehicleTurret:
    /// - Normal LMB click on weapon targeter -> default single-target direct attack (clears queue).
    /// - Shift + LMB drag box -> appends destructible/attackable targets in the box into the turret's destruction queue.
    /// - Turret auto-targeting continuously picks the next queued target requiring the smallest turret rotation angle delta.
    /// </summary>
    internal static class VehicleAreaDestruction
    {
        private sealed class DestructionQueue
        {
            public readonly List<Thing> Targets = new(32);
            public Thing ActiveTarget;
            public int LastPickTick = -9999;
        }

        private static readonly ConditionalWeakTable<VehicleTurret, DestructionQueue> Queues = new();
        private static readonly List<Thing> ScratchBoxCandidates = new(64);
        private static readonly HashSet<int> ScratchCandidateIds = new();

        private static bool boxDragging;
        private static Vector3 dragStartMap;
        private static VehicleTurret dragTurret;

        public static bool IsBoxDragging => boxDragging;
        public static bool InBeginTargeting { get; private set; }

        public static void ClearSessionState()
        {
            boxDragging = false;
            dragTurret = null;
            InBeginTargeting = false;
            Queues.Clear();
            ScratchBoxCandidates.Clear();
            ScratchCandidateIds.Clear();
        }

        public static void ApplyPatches(Harmony harmony)
        {
            Type cmdTargeterType = AccessTools.TypeByName("Vehicles.Rendering.Command_TargeterCooldownAction");
            if (cmdTargeterType != null)
            {
                MethodInfo mFire = AccessTools.Method(cmdTargeterType, "FireTurret", new[] { typeof(VehicleTurret) });
                if (mFire != null)
                {
                    harmony.Patch(mFire,
                        prefix: new HarmonyMethod(typeof(VehicleAreaDestruction), nameof(FireTurret_BeginTargeting_Prefix)),
                        finalizer: new HarmonyMethod(typeof(VehicleAreaDestruction), nameof(FireTurret_BeginTargeting_Finalizer)));
                }
            }

            Patch(harmony, AccessTools.Method(typeof(TurretTargeter), nameof(TurretTargeter.ProcessInputEvents)),
                prefix: new HarmonyMethod(typeof(VehicleAreaDestruction), nameof(TurretTargeter_ProcessInputEvents_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(TurretTargeter), nameof(TurretTargeter.TargeterOnGUI)),
                postfix: new HarmonyMethod(typeof(VehicleAreaDestruction), nameof(TurretTargeter_TargeterOnGUI_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(TurretTargeter), nameof(TurretTargeter.TargeterUpdate)),
                prefix: new HarmonyMethod(typeof(VehicleAreaDestruction), nameof(TurretTargeter_TargeterUpdate_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(TurretTargeter), nameof(TurretTargeter.StopTargeting), Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(VehicleAreaDestruction), nameof(TurretTargeter_StopTargeting_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleTurret), "ScanForTarget"),
                prefix: new HarmonyMethod(typeof(VehicleAreaDestruction), nameof(VehicleTurret_ScanForTarget_Prefix)));

            Type targetingHelperType = AccessTools.TypeByName("Vehicles.TargetingHelper");
            if (targetingHelperType != null)
            {
                MethodInfo mReq = AccessTools.Method(targetingHelperType, "TargetMeetsRequirements",
                    new[] { typeof(VehicleTurret), typeof(IntVec3), typeof(LocalTargetInfo), typeof(IntVec3).MakeByRefType() });
                if (mReq != null)
                {
                    harmony.Patch(mReq,
                        prefix: new HarmonyMethod(typeof(VehicleAreaDestruction), nameof(TargetingHelper_TargetMeetsRequirements_Prefix)));
                }
            }
        }

        private static void Patch(Harmony harmony, MethodBase target, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            if (target == null)
            {
                Log.Warning("[SmoothVehicles] VehicleAreaDestruction skipped missing patch target.");
                return;
            }
            harmony.Patch(target, prefix: prefix, postfix: postfix);
        }

        internal static List<Thing> QueueTargets(VehicleTurret turret) =>
            Queues.TryGetValue(turret, out var queue) ? queue.Targets : null;

        public static bool HasQueuedTargets(VehicleTurret turret)
        {
            return turret != null && Queues.TryGetValue(turret, out DestructionQueue q) && q.Targets.Count > 0;
        }

        public static bool HasAnyQueuedTargets(VehiclePawn vehicle)
        {
            var turrets = vehicle?.CompVehicleTurrets?.Turrets;
            if (turrets == null) return false;
            for (int i = 0; i < turrets.Count; i++)
            {
                if (HasQueuedTargets(turrets[i])) return true;
            }
            return false;
        }

        public static bool IsQueuedTarget(VehicleTurret turret, Thing thing)
        {
            if (turret == null || thing == null || !Queues.TryGetValue(turret, out DestructionQueue q) || q.Targets.Count == 0)
            {
                return false;
            }
            if (q.ActiveTarget == thing) return true;
            for (int i = 0; i < q.Targets.Count; i++)
            {
                if (q.Targets[i] == thing) return true;
            }
            return false;
        }

        public static void ClearQueue(VehicleTurret turret)
        {
            if (turret == null) return;
            if (Queues.TryGetValue(turret, out DestructionQueue q))
            {
                q.Targets.Clear();
                q.ActiveTarget = null;
            }
        }

        public static void ClearAllQueues(VehiclePawn vehicle)
        {
            var turrets = vehicle?.CompVehicleTurrets?.Turrets;
            if (turrets == null) return;
            for (int i = 0; i < turrets.Count; i++)
            {
                VehicleTurret t = turrets[i];
                if (t == null) continue;
                if (!HasQueuedTargets(t)) continue;
                if (IsQueuedTarget(t, t.targetInfo.Thing))
                    Bootstrap.ClearTargetWithoutMemory(t);
                else
                    Bootstrap.ForgetQueuedTarget(t);
                ClearQueue(t);
            }
        }

        private static void FireTurret_BeginTargeting_Prefix()
        {
            InBeginTargeting = true;
        }

        private static void FireTurret_BeginTargeting_Finalizer()
        {
            InBeginTargeting = false;
        }

        private static bool TurretTargeter_ProcessInputEvents_Prefix(TurretTargeter __instance)
        {
            VehicleTurret turret = TurretTargeter.Turret;
            if (__instance == null || !__instance.IsTargeting || turret == null || turret.vehicle == null)
            {
                boxDragging = false;
                return true;
            }

            Event ev = Event.current;
            if (ev == null) return true;

            bool shift = ev.shift || Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

            if (!boxDragging && ev.type == EventType.MouseDown && ev.button == 0)
            {
                if (shift)
                {
                    boxDragging = true;
                    dragStartMap = UI.MouseMapPosition();
                    dragTurret = turret;
                    ev.Use();
                    return false;
                }

                // Normal left-click: default VF single-target direct attack (overrides any previous area queue)
                if (!MultiplayerOrders.Networked) ClearQueue(turret);
                return true;
            }

            if (boxDragging)
            {
                if (ev.type == EventType.MouseDrag && ev.button == 0)
                {
                    ev.Use();
                    return false;
                }
                if (ev.type == EventType.MouseUp && ev.button == 0)
                {
                    VehicleTurret targetTurret = dragTurret ?? turret;
                    Vector3 endMap = UI.MouseMapPosition();
                    boxDragging = false;
                    dragTurret = null;
                    ev.Use();

                    if (MultiplayerOrders.LocalInput)
                    {
                        var v = targetTurret.vehicle;
                        MultiplayerOrders.Area(v, MultiplayerOrders.Index(targetTurret), dragStartMap, endMap);
                        __instance.StopTargeting();
                        return false;
                    }
                    int added = CommitBoxSelection(targetTurret, dragStartMap, endMap);
                    if (added > 0)
                    {
                        SoundDefOf.Tick_High.PlayOneShotOnCamera();
                    }
                    else
                    {
                        SoundDefOf.ClickReject.PlayOneShotOnCamera();
                    }
                    __instance.StopTargeting();
                    return false;
                }
                if ((ev.type == EventType.MouseDown && ev.button == 1) || KeyBindingDefOf.Cancel.KeyDownEvent)
                {
                    boxDragging = false;
                    dragTurret = null;
                    ev.Use();
                    SoundDefOf.CancelMode.PlayOneShotOnCamera();
                    return false;
                }
            }

            return true;
        }

        private static void TurretTargeter_StopTargeting_Postfix()
        {
            boxDragging = false;
            dragTurret = null;
        }

        private static bool TurretTargeter_TargeterUpdate_Prefix(TurretTargeter __instance)
        {
            if (!boxDragging)
            {
                return true;
            }
            VehicleTurret turret = dragTurret ?? TurretTargeter.Turret;
            if (turret?.vehicle == null || !turret.vehicle.Spawned || !Input.GetMouseButton(0))
            {
                boxDragging = false;
                dragTurret = null;
                return true;
            }

            MultiplayerOrders.ResetPreviewIdleTicks(turret.vehicle);
            CollectBoxCandidates(turret, dragStartMap, UI.MouseMapPosition(), ScratchBoxCandidates);

            float y = Altitudes.AltitudeFor(AltitudeLayer.Blueprint) + 0.05f;
            for (int i = 0; i < ScratchBoxCandidates.Count; i++)
            {
                Thing th = ScratchBoxCandidates[i];
                bool readyNow = CanTurretEngageNow(turret, th);
                DrawThingOutline(th, y, readyNow ? new Color(1.0f, 0.38f, 0.12f, 0.90f) : new Color(1.0f, 0.82f, 0.25f, 0.78f));
            }
            return false;
        }

        private static void TurretTargeter_TargeterOnGUI_Postfix(TurretTargeter __instance)
        {
            if (__instance == null || !__instance.IsTargeting || TurretTargeter.Turret == null)
            {
                return;
            }

            if (boxDragging)
            {
                Vector2 a = dragStartMap.MapToUIPosition();
                Vector2 b = UI.MousePositionOnUIInverted;
                Rect box = Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
                Widgets.DrawBoxSolid(box, new Color(1.0f, 0.38f, 0.14f, 0.15f));
                Color prev = GUI.color;
                GUI.color = new Color(1.0f, 0.45f, 0.15f, 0.92f);
                Widgets.DrawBox(box, 2);
                GUI.color = prev;

                VehicleTurret turret = dragTurret ?? TurretTargeter.Turret;
                CollectBoxCandidates(turret, dragStartMap, UI.MouseMapPosition(), ScratchBoxCandidates);
                Rect badge = new Rect(b.x + 18f, b.y + 18f, 180f, 24f);
                GameFont oldFont = Text.Font;
                Text.Font = GameFont.Small;
                Widgets.DrawBoxSolid(badge, new Color(0.08f, 0.09f, 0.11f, 0.80f));
                GUI.color = new Color(1.0f, 0.72f, 0.38f);
                Widgets.Label(badge.ContractedBy(4f, 2f), string.Format("VehiclePhysics_AreaCount".TranslateSimple(), ScratchBoxCandidates.Count));
                GUI.color = prev;
                Text.Font = oldFont;
            }
            else if (Event.current != null && (Event.current.shift || Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)))
            {
                Vector2 m = UI.MousePositionOnUIInverted;
                Rect hint = new Rect(m.x + 18f, m.y + 20f, 195f, 22f);
                GameFont oldFont = Text.Font;
                Text.Font = GameFont.Tiny;
                Widgets.DrawBoxSolid(hint, new Color(0.08f, 0.09f, 0.11f, 0.75f));
                Color prev = GUI.color;
                GUI.color = new Color(1.0f, 0.78f, 0.42f);
                Widgets.Label(hint.ContractedBy(4f, 2f), "VehiclePhysics_AreaHint".TranslateSimple());
                GUI.color = prev;
                Text.Font = oldFont;
            }
        }

        private static bool VehicleTurret_ScanForTarget_Prefix(VehicleTurret __instance)
        {
            if (__instance == null || !HasQueuedTargets(__instance))
            {
                return true;
            }
            TickTurretQueue(__instance, Find.TickManager?.TicksGame ?? 0);
            return false;
        }

        private static bool TargetingHelper_TargetMeetsRequirements_Prefix(
            VehicleTurret turret,
            IntVec3 root,
            LocalTargetInfo target,
            out IntVec3 goodDest,
            ref bool __result)
        {
            goodDest = IntVec3.Invalid;
            if (target.HasThing && MultiplayerOrders.LostSight(turret?.vehicle, target.Thing))
            {
                __result = false;
                return false;
            }
            if (turret == null || !target.HasThing || !IsQueuedTarget(turret, target.Thing))
            {
                return true;
            }

            Thing th = target.Thing;
            Map map = turret.vehicle?.Map;
            if (!IsTargetAliveAndValid(map, turret.vehicle, th))
            {
                __result = false;
                return false;
            }
            if (!turret.InRange(target) || !turret.AngleBetween(th.DrawPos))
            {
                __result = false;
                return false;
            }

            bool flyOverhead = turret.ProjectileDef?.projectile?.flyOverhead ?? false;
            if (flyOverhead)
            {
                __result = !root.Roofed(map);
                if (__result) goodDest = VehicleMapBridge.Cell(th, map);
                return false;
            }

            bool hasLos = HasLineOfSightToThing(map, root, th);
            __result = hasLos;
            if (hasLos) goodDest = VehicleMapBridge.Cell(th, map);
            return false;
        }

        internal static int CommitBoxSelection(VehicleTurret turret, Vector3 startMap, Vector3 endMap) =>
            CommitBoxSelection(turret, startMap, endMap, 0, out _);

        internal static int CommitBoxSelection(VehicleTurret turret, Vector3 startMap, Vector3 endMap, int requested, out bool pending)
        {
            pending = !CollectBoxCandidates(turret, startMap, endMap, ScratchBoxCandidates, requested);
            if (pending || ScratchBoxCandidates.Count == 0) return 0;

            DestructionQueue queue = Queues.GetOrCreateValue(turret);
            int added = 0;
            for (int i = 0; i < ScratchBoxCandidates.Count; i++)
            {
                Thing th = ScratchBoxCandidates[i];
                if (!queue.Targets.Contains(th))
                {
                    queue.Targets.Add(th);
                    added++;
                }
            }

            if (queue.Targets.Count > 0)
            {
                int curTick = Find.TickManager?.TicksGame ?? 0;
                Thing best = PickBestMinAngleTarget(turret, queue);
                if (best != null)
                {
                    AssignTargetToTurret(turret, queue, best, curTick);
                }
            }
            return added;
        }

        private static bool CollectBoxCandidates(VehicleTurret turret, Vector3 startMap, Vector3 endMap, List<Thing> outList, int requested = 0)
        {
            outList.Clear();
            ScratchCandidateIds.Clear();

            Map map = turret?.vehicle?.Map;
            if (map == null) return true;

            int minX = Mathf.Clamp(Mathf.FloorToInt(Mathf.Min(startMap.x, endMap.x)), 0, map.Size.x - 1);
            int maxX = Mathf.Clamp(Mathf.FloorToInt(Mathf.Max(startMap.x, endMap.x)), 0, map.Size.x - 1);
            int minZ = Mathf.Clamp(Mathf.FloorToInt(Mathf.Min(startMap.z, endMap.z)), 0, map.Size.z - 1);
            int maxZ = Mathf.Clamp(Mathf.FloorToInt(Mathf.Max(startMap.z, endMap.z)), 0, map.Size.z - 1);

            VehiclePawn self = turret.vehicle;

            // Pass 1: enemies/hostile vehicles + destroyable buildings
            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    IntVec3 c = new IntVec3(x, 0, z);
                    if (c.Fogged(map)) continue;
                    List<Thing> things = map.thingGrid.ThingsListAtFast(c);
                    for (int i = 0; i < things.Count; i++)
                    {
                        Thing th = things[i];
                        if (th == null || th == self || th.Destroyed || !th.Spawned) continue;
                        if (th is Pawn pawn)
                        {
                            if (pawn.Dead || pawn.Downed || !pawn.HostileTo(self)) continue;
                            if (ScratchCandidateIds.Add(th.thingIDNumber))
                            {
                                outList.Add(th);
                            }
                        }
                        else if (th is Building b)
                        {
                            if (b.def.IsBlueprint || b.def.IsFrame) continue;
                            if (!b.def.destroyable || !b.def.useHitPoints || b.HitPoints <= 0) continue;
                            if (ScratchCandidateIds.Add(th.thingIDNumber))
                            {
                                outList.Add(th);
                            }
                        }
                    }
                }
            }

            VehicleMapBridge.AddInteriorTargets(self, CellRect.FromLimits(minX, minZ, maxX, maxZ), outList);

            if (!MultiplayerOrders.FilterVisible(outList, requested)) return false;

            // Pass 2 fallback: if no pawns/buildings in box, allow clearing mature trees
            if (outList.Count == 0)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        IntVec3 c = new IntVec3(x, 0, z);
                        if (c.Fogged(map)) continue;
                        List<Thing> things = map.thingGrid.ThingsListAtFast(c);
                        for (int i = 0; i < things.Count; i++)
                        {
                            if (things[i] is Plant pl &&
                                !pl.Destroyed &&
                                pl.Spawned &&
                                pl.def?.plant != null &&
                                pl.def.plant.IsTree &&
                                pl.Growth >= 0.45f &&
                                pl.def.destroyable &&
                                pl.def.useHitPoints &&
                                pl.HitPoints > 0 &&
                                ScratchCandidateIds.Add(pl.thingIDNumber))
                            {
                                outList.Add(pl);
                            }
                        }
                    }
                }
                if (!MultiplayerOrders.FilterVisible(outList, requested)) return false;
            }
            return true;
        }

        /// <summary>
        /// Steps a turret's Area Destruction queue. Returns true when this turret still owns queued destruction targets
        /// so standard hostile pre-scan and idle auto-centering yield to it.
        /// </summary>
        public static bool TickTurretQueue(VehicleTurret turret, int curTick)
        {
            if (turret?.vehicle == null || !turret.vehicle.Spawned || turret.ComponentDisabled || !turret.IsTargetable)
            {
                return false;
            }
            if (!Queues.TryGetValue(turret, out DestructionQueue queue) || queue.Targets.Count == 0)
            {
                return false;
            }

            PruneInvalidTargets(turret, queue);
            bool justCleared = false;
            if (queue.ActiveTarget != null && !IsTargetAliveAndValid(turret.vehicle.Map, turret.vehicle, queue.ActiveTarget))
            {
                if (turret.targetInfo.HasThing && turret.targetInfo.Thing == queue.ActiveTarget)
                {
                    Bootstrap.ClearTargetWithoutMemory(turret);
                }
                queue.ActiveTarget = null;
                justCleared = true;
            }

            if (queue.Targets.Count == 0 || turret.TurretDisabled || !turret.HasAmmo)
            {
                return false;
            }

            if (!turret.targetInfo.IsValid)
            {
                if (justCleared || curTick - queue.LastPickTick >= 6)
                {
                    queue.LastPickTick = curTick;
                    Thing next = PickBestMinAngleTarget(turret, queue);
                    if (next != null)
                    {
                        AssignTargetToTurret(turret, queue, next, curTick);
                    }
                }
            }
            else if (turret.targetInfo.HasThing && IsQueuedTarget(turret, turret.targetInfo.Thing))
            {
                queue.ActiveTarget = turret.targetInfo.Thing;
            }

            return true;
        }

        private static void AssignTargetToTurret(VehicleTurret turret, DestructionQueue queue, Thing target, int curTick)
        {
            queue.ActiveTarget = target;
            queue.LastPickTick = curTick;
            LocalTargetInfo info = new LocalTargetInfo(target);
            turret.SetTarget(info);
            turret.AlignToTargetRestricted();
            turret.StartTicking();
        }

        private static void PruneInvalidTargets(VehicleTurret turret, DestructionQueue queue)
        {
            var vehicle = turret.vehicle;
            Map map = vehicle.Map;
            for (int i = queue.Targets.Count - 1; i >= 0; i--)
            {
                if (!IsTargetAliveAndValid(map, vehicle, queue.Targets[i], keepPending: true))
                {
                    Bootstrap.ForgetQueuedTarget(turret, queue.Targets[i]);
                    queue.Targets.RemoveAt(i);
                }
            }
        }

        internal static bool IsTargetAliveAndValid(Map map, VehiclePawn self, Thing th, bool keepPending = false)
        {
            if (map == null || th == null || th == self || th.Destroyed || !th.Spawned || !VehicleMapBridge.OnMap(th, map))
            {
                return false;
            }
            if (th.Map != map && !VehicleMapBridge.IsInteriorEnemy(th, self)) return false;
            var sight = MultiplayerOrders.Tracking(self, th);
            if (sight == MultiplayerOrders.Visibility.Hidden || (!keepPending && sight == MultiplayerOrders.Visibility.Pending)) return false;
            if (th is Pawn p && (p.Dead || p.Downed || !p.HostileTo(self)))
            {
                return false;
            }
            if (th.def.useHitPoints && th.HitPoints <= 0)
            {
                return false;
            }
            return true;
        }

        private static bool CanTurretEngageNow(VehicleTurret turret, Thing th)
        {
            Map map = turret?.vehicle?.Map;
            if (!IsTargetAliveAndValid(map, turret.vehicle, th)) return false;
            if (!turret.InRange(new LocalTargetInfo(th))) return false;
            if (!turret.AngleBetween(th.DrawPos)) return false;
            bool flyOverhead = turret.ProjectileDef?.projectile?.flyOverhead ?? false;
            if (flyOverhead) return !turret.vehicle.Position.Roofed(map);
            IntVec3 root = turret.TurretLocation.ToIntVec3();
            if (!root.InBounds(map)) root = turret.vehicle.Position;
            return HasLineOfSightToThing(map, root, th);
        }

        private static bool HasLineOfSightToThing(Map map, IntVec3 root, Thing th)
        {
            if (VehicleMapBridge.Active) return VehicleMapBridge.CanSee(root, th, map);
            if (GenSight.LineOfSight(root, th.Position, map, skipFirstCell: true))
            {
                return true;
            }
            CellRect occ = th.OccupiedRect();
            if (occ.Area > 1)
            {
                foreach (IntVec3 c in occ)
                {
                    if (c != th.Position && GenSight.LineOfSight(root, c, map, skipFirstCell: true))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static Thing PickBestMinAngleTarget(VehicleTurret turret, DestructionQueue queue)
        {
            Map map = turret?.vehicle?.Map;
            if (map == null || queue.Targets.Count == 0) return null;

            Vector3 turretLoc = turret.TurretLocation;
            IntVec3 rootCell = turretLoc.ToIntVec3();
            if (!rootCell.InBounds(map)) rootCell = turret.vehicle.Position;

            bool flyOverhead = turret.ProjectileDef?.projectile?.flyOverhead ?? false;
            if (flyOverhead && rootCell.Roofed(map)) return null;

            float curWorldAngle = turret.TurretRotation;
            bool restricted = turret.angleRestricted != Vector2.zero;
            float minWorld = 0f;
            float arcSpan = 0f;
            float relCur = 0f;
            bool useArcDelta = false;
            if (restricted)
            {
                float baseAngle = turret.attachedTo != null
                    ? turret.attachedTo.TurretRotation
                    : Bootstrap.GetContinuousHullHeading(turret.vehicle);
                minWorld = (baseAngle + turret.angleRestricted.x).ClampAngle();
                float maxWorld = (baseAngle + turret.angleRestricted.y).ClampAngle();
                arcSpan = (maxWorld - minWorld).ClampAngle();
                relCur = (curWorldAngle - minWorld).ClampAngle();
                useArcDelta = arcSpan > 0.01f && arcSpan < 359.99f && relCur <= arcSpan;
            }

            Thing best = null;
            float bestScore = float.MaxValue;

            for (int i = 0; i < queue.Targets.Count; i++)
            {
                Thing th = queue.Targets[i];
                if (!IsTargetAliveAndValid(map, turret.vehicle, th)) continue;
                if (!turret.InRange(new LocalTargetInfo(th))) continue;

                Vector3 pos = th.DrawPos;
                if (!turret.AngleBetween(pos)) continue;

                float targetWorldAngle = turretLoc.AngleToPoint(pos).ClampAngle();
                float angleDelta;
                if (useArcDelta)
                {
                    float relTgt = (targetWorldAngle - minWorld).ClampAngle();
                    angleDelta = relTgt <= arcSpan
                        ? Mathf.Abs(relTgt - relCur)
                        : Mathf.Abs(Mathf.DeltaAngle(curWorldAngle, targetWorldAngle));
                }
                else
                {
                    angleDelta = Mathf.Abs(Mathf.DeltaAngle(curWorldAngle, targetWorldAngle));
                }

                float distSq = (pos - turretLoc).MagnitudeHorizontalSquared();
                float score = angleDelta + distSq * 0.0001f;
                if (score >= bestScore) continue;

                if (!flyOverhead && !HasLineOfSightToThing(map, rootCell, th))
                {
                    continue;
                }

                bestScore = score;
                best = th;
            }

            return best;
        }

        public static void DrawSelectedVehicleQueues(VehiclePawn vehicle, float y)
        {
            var turrets = vehicle?.CompVehicleTurrets?.Turrets;
            if (turrets == null) return;

            for (int ti = 0; ti < turrets.Count; ti++)
            {
                VehicleTurret t = turrets[ti];
                if (t == null) continue;
                var targets = MultiplayerOrders.Replica ? Bootstrap.RemoteTargets(t) : QueueTargets(t);
                if (targets == null) continue;
                for (int i = 0; i < targets.Count; i++)
                {
                    Thing th = targets[i];
                    if (th == null || th.Destroyed || !th.Spawned || !VehicleMapBridge.OnMap(th, vehicle.Map)) continue;
                    if (MultiplayerOrders.HiddenHere(th)) continue;
                    bool isActive = t.targetInfo.HasThing && t.targetInfo.Thing == th;
                    DrawThingOutline(th, y, isActive ? new Color(1.0f, 0.28f, 0.10f, 0.92f) : new Color(1.0f, 0.72f, 0.22f, 0.55f));
                }
            }
        }

        private static void DrawThingOutline(Thing th, float y, Color color)
        {
            Vector3 p = th.DrawPos;
            Vector2 s = th.RotatedSize.ToVector2();
            float hw = Mathf.Max(0.38f, s.x * 0.44f);
            float hh = Mathf.Max(0.38f, s.y * 0.44f);

            Vector3 p0 = new Vector3(p.x - hw, y, p.z - hh);
            Vector3 p1 = new Vector3(p.x + hw, y, p.z - hh);
            Vector3 p2 = new Vector3(p.x + hw, y, p.z + hh);
            Vector3 p3 = new Vector3(p.x - hw, y, p.z + hh);

            Material mat = SolidColorMaterials.SimpleSolidColorMaterial(color);
            GenDraw.DrawLineBetween(p0, p1, mat, 0.08f);
            GenDraw.DrawLineBetween(p1, p2, mat, 0.08f);
            GenDraw.DrawLineBetween(p2, p3, mat, 0.08f);
            GenDraw.DrawLineBetween(p3, p0, mat, 0.08f);
        }
    }
}
