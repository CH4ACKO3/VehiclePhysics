using System;
using System.Collections.Generic;
using System.Linq;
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
    /// Orthogonal Vehicle Order UI for land tracked/wheeled vehicles:
    /// - Default RMB / RMB-drag: Avoid obstacles + StopAtPose at continuous (x, z, headingDeg) [Green]
    /// - Ctrl (or Shift if swapped) / one-shot gizmo: Collision/Crush Mode (widens reachability through walls &amp; rock) [Orange]
    /// - Alt / one-shot gizmo: Full-Speed Mode (no pre-arrival braking + dashed braking-coast preview) [Red]
    /// - Shift (or Ctrl if swapped): Append queued waypoint leg (each leg keeps its own Collision/FullSpeed/Reverse flags)
    /// - Auto-Reverse: clicking behind within reverse range or dragging rear point while keeping front armor forward!
    /// - Live multi-leg path &amp; overshoot coast overlay rendered for selected vehicles.
    /// </summary>
    internal static class VehicleOrderUI
    {
        [StaticConstructorOnStartup]
        private static class Icons
        {
            public static readonly Texture2D Collision = ContentFinder<Texture2D>.Get("UI/VehiclePhysics/Collision");
            public static readonly Texture2D FullSpeed = ContentFinder<Texture2D>.Get("UI/VehiclePhysics/FullSpeed");
            public static readonly Texture2D Reverse = ContentFinder<Texture2D>.Get("UI/VehiclePhysics/Reverse");
            public static readonly Texture2D ClearQueue = ContentFinder<Texture2D>.Get("UI/VehiclePhysics/ClearQueue");
        }

        private static readonly AccessTools.FieldRef<BaseTargeter, VehiclePawn> RefTargeterVehicle =
            AccessTools.FieldRefAccess<BaseTargeter, VehiclePawn>("vehicle");
        private static readonly AccessTools.FieldRef<VehicleOrientationController, List<VehiclePawn>> RefOrientationVehicles =
            AccessTools.FieldRefAccess<VehicleOrientationController, List<VehiclePawn>>("vehicles");
        private static readonly AccessTools.FieldRef<VehicleOrientationController, Vector3> RefOrientationClickPos =
            AccessTools.FieldRefAccess<VehicleOrientationController, Vector3>("clickPos");
        private static readonly AccessTools.FieldRef<VehicleOrientationController, float> RefOrientationTimeHeld =
            AccessTools.FieldRefAccess<VehicleOrientationController, float>("timeHeldDown");
        private static readonly AccessTools.FieldRef<VehicleTurret, float> RefRestrictedTheta =
            AccessTools.FieldRefAccess<VehicleTurret, float>("restrictedTheta");
        private static readonly AccessTools.FieldRef<VehicleTurret, int> RefTurretReloadTicks =
            AccessTools.FieldRefAccess<VehicleTurret, int>("reloadTicks");

        internal static VehicleOrientationController ActiveOrientation { get; private set; }
        private static bool freePoseActive;
        private static Vector2 freeOrigin;
        private static bool freeHasHeading;
        private static float freeHeadingDeg;
        private static bool freePoseClear = true;
        private static Thing freeLockedTarget;

        private static bool multiPoseActive;
        private static readonly List<VehiclePawn> multiVehicles = new List<VehiclePawn>();
        private static Vector2 multiStartPos;
        private static Vector2 multiEndPos;
        private static bool multiIsLineDrag;
        private static bool multiHasManualYaw;
        private static float multiManualYawOffsetDeg;
        private static readonly List<Vector2> multiAssignedDests = new List<Vector2>();
        private static readonly List<float> multiAssignedHeadings = new List<float>();
        private static readonly List<bool> multiAssignedClear = new List<bool>();

        public static void ClearSessionState()
        {
            ActiveOrientation = null;
            freePoseActive = false;
            freeHasHeading = false;
            freePoseClear = true;
            freeLockedTarget = null;
            multiPoseActive = false;
            multiVehicles.Clear();
            multiIsLineDrag = false;
            multiHasManualYaw = false;
            multiManualYawOffsetDeg = 0f;
            multiAssignedDests.Clear();
            multiAssignedHeadings.Clear();
            multiAssignedClear.Clear();
        }

        public static void ApplyPatches(Harmony harmony)
        {
            DirectDriving.ApplyPatches(harmony);
            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), "Init",
                    new[] { typeof(List<VehiclePawn>), typeof(IntVec3), typeof(IntVec3) }),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_Init_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), nameof(VehicleOrientationController.TargeterUpdate)),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_TargeterUpdate_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), nameof(VehicleOrientationController.ProcessInputEvents)),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_ProcessInputEvents_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), "ConfirmOrientation"),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_Confirm_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), nameof(VehicleOrientationController.StopTargeting)),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_StopTargeting_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehiclePawn), nameof(VehiclePawn.ExposeData)),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(ExposeSpeedLimit)));

            Patch(harmony, AccessTools.Method(typeof(VehiclePawn), nameof(VehiclePawn.GetGizmos)),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(VehiclePawn_GetGizmos_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.PatherDraw)),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(PatherDraw_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(FloatMenuOptionProvider), nameof(FloatMenuOptionProvider.GetOptions),
                    new[] { typeof(FloatMenuContext) }),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(FloatMenuProvider_GetOptions_Prefix)));

            // Replace VF's expensive per-OnGUI-frame ChunkSearch BFS + null-region warning spam in OrderVehicle float menu
            // with an O(1) instant physics reachability check (eliminates the severe lag spike / freeze on "Cannot reach this area"!)
            Type orderVehProvider = AccessTools.TypeByName("Vehicles.FloatMenuOptionProvider_OrderVehicle");
            if (orderVehProvider != null)
            {
                Patch(harmony, AccessTools.Method(orderVehProvider, "GetSingleOption", new[] { typeof(FloatMenuContext) }),
                    prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(OrderVehicle_GetSingleOption_Prefix)));
                Patch(harmony, AccessTools.Method(orderVehProvider, "VehicleCanGoto", new[] { typeof(VehiclePawn), typeof(IntVec3) }),
                    prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(OrderVehicle_VehicleCanGoto_Prefix)));
            }

            // Guard VF's ChunkSearch.QueueNewOpenRegion against null regions when a vehicle rests close to walls/obstacles
            // under continuous OBB physics (prevents 190+/sec "Tried to queue null region (Vehicles)" stack-trace storms).
            Type chunkSearchType = AccessTools.TypeByName("Vehicles.ChunkSearch");
            if (chunkSearchType != null)
            {
                Patch(harmony, AccessTools.Method(chunkSearchType, "QueueNewOpenRegion"),
                    prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(ChunkSearch_QueueNewOpenRegion_Prefix)));
            }

            // Suppress vanilla Alt beauty overlay while controlling a drafted vehicle (Alt is our Full-Speed modifier!)
            Patch(harmony, AccessTools.Method(typeof(BeautyDrawer), "ShouldShow"),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(BeautyDrawer_ShouldShow_Prefix)));

            // Right-click on any VF Command_Turret / Command_CooldownAction Gizmo -> Aim Only
            // (Command_CooldownAction overrides GizmoOnGUI directly without calling Command.GizmoOnGUIInt!)
            Type cmdCooldownType = AccessTools.TypeByName("Vehicles.Rendering.Command_CooldownAction");
            if (cmdCooldownType != null)
            {
                Patch(harmony, AccessTools.Method(cmdCooldownType, "GizmoOnGUI",
                        new[] { typeof(Vector2), typeof(float), typeof(GizmoRenderParms) }),
                    prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(CommandCooldown_GizmoOnGUI_Prefix)));
            }
            Patch(harmony, AccessTools.Method(typeof(Command_Turret), nameof(Command_Turret.ProcessInput), new[] { typeof(Event) }),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(CommandTurret_ProcessInput_Prefix)));
            Patch(harmony, AccessTools.Method(typeof(Command), "GizmoOnGUIInt", new[] { typeof(Rect), typeof(GizmoRenderParms) }),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Command_GizmoOnGUIInt_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleTurret), "DrawAimPie"),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(VehicleTurret_DrawAimPie_Prefix)));
            Patch(harmony, AccessTools.Method(typeof(VehicleTurret), "DrawTargeter"),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(VehicleTurret_DrawTargeter_Prefix)),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(VehicleTurret_DrawTargeter_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(CompVehicleTurrets), "DevModeReloadTurret", new[] { typeof(VehicleTurret) }),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(CompVehicleTurrets_DevModeReloadTurret_Prefix)));
        }

        private static void Patch(Harmony harmony, System.Reflection.MethodBase target, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            if (target == null)
            {
                Log.Warning("[SmoothVehicles] VehicleOrderUI skipped missing patch target.");
                return;
            }
            harmony.Patch(target, prefix: prefix, postfix: postfix);
        }

        private static bool IsCtrlHeld()
        {
            Event ev = Event.current;
            if (ev != null && ev.type != EventType.Ignore && ev.type != EventType.Used)
            {
                return ev.control;
            }
            return Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        }

        private static bool IsShiftHeld()
        {
            Event ev = Event.current;
            if (ev != null && ev.type != EventType.Ignore && ev.type != EventType.Used)
            {
                return ev.shift;
            }
            return Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
        }

        private static bool IsAltHeld()
        {
            Event ev = Event.current;
            if (ev != null && ev.type != EventType.Ignore && ev.type != EventType.Used)
            {
                return ev.alt;
            }
            return Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
        }

        private static void ConsumeOrderModifiers(VehiclePawn vehicle)
        {
            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            body.ToggleCollisionMode = body.ToggleFullSpeedMode = false;
        }

        private static void ReadActiveModifiers(VehiclePawn vehicle, out bool allowCollision, out bool fullSpeed, out bool appendQueue, out bool forceReverse)
        {
            bool swap = SmoothVehicleMod.Settings.swapShiftAndCtrlModifiers;
            bool collisionKey = swap ? IsShiftHeld() : IsCtrlHeld();
            bool queueKey = swap ? IsCtrlHeld() : IsShiftHeld();
            bool fullSpeedKey = IsAltHeld();

            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            fullSpeed = fullSpeedKey || body.ToggleFullSpeedMode;
            allowCollision = collisionKey || body.ToggleCollisionMode || fullSpeed;
            forceReverse = body.ToggleReverseMode;
            appendQueue = queueKey;
        }

        // ==================== RIGHT-CLICK CONTINUOUS POSE DRAG ====================

        private static void Orientation_Init_Postfix(VehicleOrientationController __instance, List<VehiclePawn> vehicles)
        {
            ActiveOrientation = __instance;
            freePoseActive = false;
            multiPoseActive = false;
            multiVehicles.Clear();
            if (!VehiclePhysicsEngine.Enabled || vehicles == null || vehicles.Count == 0)
            {
                return;
            }

            if (vehicles.Count == 1)
            {
                VehiclePawn vehicle = vehicles[0];
                if (vehicle == null || !vehicle.Spawned || !VehiclePhysicsEngine.SupportsPhysics(vehicle))
                {
                    return;
                }

                Vector3 clickPos = RefOrientationClickPos(__instance);
                freePoseActive = true;
                freeOrigin = new Vector2(clickPos.x, clickPos.z);
                freeHasHeading = false;
                freePoseClear = true;
                freeLockedTarget = FindLockableRamTarget(vehicle.Map, vehicle, freeOrigin);

                if (VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out _, out float curHeading, out _))
                {
                    freeHeadingDeg = curHeading;
                }
                else
                {
                    freeHeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
                }
                return;
            }

            for (int i = 0; i < vehicles.Count; i++)
            {
                VehiclePawn vp = vehicles[i];
                if (vp == null || !vp.Spawned || !VehiclePhysicsEngine.SupportsPhysics(vp))
                {
                    return;
                }
            }

            Vector3 mClickPos = RefOrientationClickPos(__instance);
            multiPoseActive = true;
            multiVehicles.AddRange(vehicles);
            multiStartPos = new Vector2(mClickPos.x, mClickPos.z);
            multiEndPos = multiStartPos;
            multiIsLineDrag = false;
            multiHasManualYaw = false;
            multiManualYawOffsetDeg = 0f;
            freeLockedTarget = FindLockableRamTarget(multiVehicles[0].Map, multiVehicles[0], multiStartPos);
        }

        private static bool Orientation_ProcessInputEvents_Prefix(VehicleOrientationController __instance)
        {
            if (!multiPoseActive)
            {
                return true;
            }
            if (multiVehicles.Count <= 1 || multiVehicles[0] == null || !multiVehicles[0].Spawned)
            {
                multiPoseActive = false;
                return true;
            }
            if (KeyBindingDefOf.Cancel.KeyDownEvent)
            {
                __instance.StopTargeting();
                return false;
            }
            if (!Input.GetMouseButton(1))
            {
                if (IsMultiMapExitClick(multiVehicles[0].Map))
                {
                    multiPoseActive = false;
                    return true;
                }
                ConfirmMultiOrientation(__instance);
                return false;
            }
            if (KeyBindingDefOf.Designator_RotateLeft.KeyDownEvent)
            {
                SoundDefOf.DragSlider.PlayOneShotOnCamera();
                multiManualYawOffsetDeg -= 15f;
                multiHasManualYaw = true;
            }
            else if (KeyBindingDefOf.Designator_RotateRight.KeyDownEvent)
            {
                SoundDefOf.DragSlider.PlayOneShotOnCamera();
                multiManualYawOffsetDeg += 15f;
                multiHasManualYaw = true;
            }
            return false;
        }

        private static bool IsMultiMapExitClick(Map map)
        {
            if (map?.exitMapGrid == null) return false;
            IntVec3 clickCell = new IntVec3(
                Mathf.Clamp(Mathf.FloorToInt(multiStartPos.x), 0, map.Size.x - 1),
                0,
                Mathf.Clamp(Mathf.FloorToInt(multiStartPos.y), 0, map.Size.z - 1));
            return clickCell.InBounds(map) && map.exitMapGrid.IsExitCell(clickCell);
        }

        private static void ComputeMultiVehicleFormation(bool allowCollision, bool appendQueue)
        {
            multiAssignedDests.Clear();
            multiAssignedHeadings.Clear();
            multiAssignedClear.Clear();

            int n = multiVehicles.Count;
            if (n <= 0) return;

            Vector2[] anchors = new Vector2[n];
            float[] startHeads = new float[n];
            VehiclePhysicsProfile[] profiles = new VehiclePhysicsProfile[n];
            Vector2 groupCenter = Vector2.zero;
            float maxHalfW = 0.5f;
            float maxHalfL = 0.5f;

            for (int i = 0; i < n; i++)
            {
                VehiclePawn v = multiVehicles[i];
                VehiclePhysicsBody b = VehiclePhysicsEngine.GetBody(v);
                VehiclePhysicsEngine.ComputeLegAnchor(v, b, appendQueue, out anchors[i], out startHeads[i]);
                profiles[i] = VehiclePhysicsEngine.GetCachedProfile(v);
                groupCenter += anchors[i];
                if (profiles[i].HalfWidth > maxHalfW) maxHalfW = profiles[i].HalfWidth;
                if (profiles[i].HalfLength > maxHalfL) maxHalfL = profiles[i].HalfLength;
            }
            groupCenter /= n;

            Vector2 dragVec = multiEndPos - multiStartPos;
            float dragDist = dragVec.magnitude;
            multiIsLineDrag = dragDist >= 1.2f;

            Vector2[] rawSlots = new Vector2[n];
            float formationHeadingDeg;

            if (multiIsLineDrag)
            {
                Vector2 lineDir = dragVec / dragDist;
                // Slots are equidistant and assigned after spacing. Two wide hulls can end up adjacent.
                float yaw = multiManualYawOffsetDeg * Mathf.Deg2Rad;
                float extent = maxHalfW * Mathf.Abs(Mathf.Cos(yaw)) + maxHalfL * Mathf.Abs(Mathf.Sin(yaw));
                float minSpan = Mathf.Max(2f * extent + 1f, maxHalfL + maxHalfW + 1.5f) * (n - 1);
                Vector2 endPos = dragDist < minSpan ? multiStartPos + lineDir * Mathf.Max(0.1f, minSpan) : multiEndPos;

                for (int i = 0; i < n; i++)
                {
                    float t = n > 1 ? i / (float)(n - 1) : 0.5f;
                    rawSlots[i] = Vector2.Lerp(multiStartPos, endPos, t);
                }

                Vector2 n1 = new Vector2(-lineDir.y, lineDir.x);
                Vector2 mid = (multiStartPos + endPos) * 0.5f;
                Vector2 fwd = Vector2.Dot(n1, mid - groupCenter) >= 0f ? n1 : -n1;
                float baseHead = Mathf.Atan2(fwd.x, fwd.y) * Mathf.Rad2Deg;
                formationHeadingDeg = VehicleHeadingEngine.ClampAngle360(baseHead + multiManualYawOffsetDeg);
            }
            else
            {
                Vector2 travel = multiStartPos - groupCenter;
                float baseHead;
                if (travel.sqrMagnitude > 0.5f)
                {
                    baseHead = VehicleHeadingEngine.ClampAngle360(Mathf.Atan2(travel.x, travel.y) * Mathf.Rad2Deg);
                }
                else
                {
                    float sumSin = 0f, sumCos = 0f;
                    for (int i = 0; i < n; i++)
                    {
                        float r = startHeads[i] * Mathf.Deg2Rad;
                        sumSin += Mathf.Sin(r);
                        sumCos += Mathf.Cos(r);
                    }
                    baseHead = VehicleHeadingEngine.ClampAngle360(Mathf.Atan2(sumSin, sumCos) * Mathf.Rad2Deg);
                }
                formationHeadingDeg = VehicleHeadingEngine.ClampAngle360(baseHead + multiManualYawOffsetDeg);

                VehicleOBBCollision.ComputeObbAxes(formationHeadingDeg, out Vector2 right, out Vector2 fwd);
                int cols = n <= 4 ? n : Mathf.CeilToInt(n * 0.5f);
                int rows = Mathf.CeilToInt(n / (float)cols);
                float colSpacing = maxHalfW * 2f + 1.4f;
                float rowSpacing = maxHalfL * 2f + 2.0f;

                for (int s = 0; s < n; s++)
                {
                    int row = s / cols;
                    int col = s % cols;
                    int rowCount = (row == rows - 1 && (n % cols) != 0) ? (n % cols) : cols;
                    float colOffset = (col - (rowCount - 1) * 0.5f) * colSpacing;
                    float rowOffset = (row - (rows - 1) * 0.5f) * rowSpacing;
                    rawSlots[s] = multiStartPos + right * colOffset - fwd * rowOffset;
                }
            }

            // Squared distance preserves lateral order on a line, even when rows start at different depths.
            int[] perm = new int[n];
            for (int i = 0; i < n; i++) perm[i] = i;
            for (int iter = 0; iter < n * n; iter++)
            {
                bool improved = false;
                for (int i = 0; i < n - 1; i++)
                {
                    for (int j = i + 1; j < n; j++)
                    {
                        float curCost = (anchors[i] - rawSlots[perm[i]]).sqrMagnitude + (anchors[j] - rawSlots[perm[j]]).sqrMagnitude;
                        float swapCost = (anchors[i] - rawSlots[perm[j]]).sqrMagnitude + (anchors[j] - rawSlots[perm[i]]).sqrMagnitude;
                        if (swapCost + 0.05f < curCost)
                        {
                            int tmp = perm[i];
                            perm[i] = perm[j];
                            perm[j] = tmp;
                            improved = true;
                        }
                    }
                }
                if (!improved) break;
            }

            bool explicitHeading = multiIsLineDrag || multiHasManualYaw;
            for (int i = 0; i < n; i++)
            {
                VehiclePawn v = multiVehicles[i];
                Vector2 slot = rawSlots[perm[i]];
                float headingDeg;
                if (explicitHeading)
                {
                    headingDeg = formationHeadingDeg;
                }
                else
                {
                    Vector2 d = slot - anchors[i];
                    headingDeg = d.sqrMagnitude > 0.25f
                        ? VehicleHeadingEngine.ClampAngle360(Mathf.Atan2(d.x, d.y) * Mathf.Rad2Deg)
                        : startHeads[i];
                }

                ObbCollisionResult hit = VehicleOBBCollision.CheckPose(
                    v.Map, v, slot, headingDeg, profiles[i].HalfWidth * 0.92f, profiles[i].HalfLength * 0.92f, allowRamDestructibles: allowCollision,
                    departing: multiVehicles);
                bool clear = hit.Kind == ObbHitKind.Clear ||
                             (allowCollision && (hit.Kind == ObbHitKind.DestructibleObstacle || hit.Kind == ObbHitKind.OtherVehicle));
                if (!clear && hit.PushNormal.sqrMagnitude > 0.001f)
                {
                    Vector2 perp = new Vector2(-hit.PushNormal.y, hit.PushNormal.x);
                    Vector2[] offsets =
                    {
                        hit.PushNormal * 0.75f,
                        hit.PushNormal * 1.5f,
                        perp * 1.0f,
                        -perp * 1.0f
                    };
                    for (int oi = 0; oi < offsets.Length; oi++)
                    {
                        Vector2 cand = slot + offsets[oi];
                        ObbCollisionResult retry = VehicleOBBCollision.CheckPose(
                            v.Map, v, cand, headingDeg, profiles[i].HalfWidth * 0.92f, profiles[i].HalfLength * 0.92f, allowRamDestructibles: allowCollision,
                            departing: multiVehicles);
                        if (retry.Kind == ObbHitKind.Clear ||
                            (allowCollision && (retry.Kind == ObbHitKind.DestructibleObstacle || retry.Kind == ObbHitKind.OtherVehicle)))
                        {
                            slot = cand;
                            clear = true;
                            break;
                        }
                    }
                }

                multiAssignedDests.Add(slot);
                multiAssignedHeadings.Add(headingDeg);
                multiAssignedClear.Add(clear);
            }
        }

        private static void ConfirmMultiOrientation(VehicleOrientationController instance)
        {
            if (multiVehicles.Count == 0)
            {
                instance.StopTargeting();
                return;
            }
            ReadActiveModifiers(multiVehicles[0], out bool allowCollision, out _, out bool appendQueue, out _);
            ComputeMultiVehicleFormation(allowCollision, appendQueue);

            bool explicitHeading = multiIsLineDrag || multiHasManualYaw;
            bool warnedBlocked = false;
            bool orderedAny = false;
            for (int i = 0; i < multiVehicles.Count; i++)
            {
                VehiclePawn v = multiVehicles[i];
                if (v == null || !v.Spawned || !v.CanMoveFinal) continue;
                ReadActiveModifiers(v, out bool vCol, out bool vFull, out bool vQueue, out bool vRev);
                if (!multiAssignedClear[i] && !vCol)
                {
                    if (!warnedBlocked)
                    {
                        warnedBlocked = true;
                        Messages.Message("VF_CannotFit".Translate(v), v, MessageTypeDefOf.RejectInput, false);
                    }
                    continue;
                }
                Vector2 dest = multiAssignedDests[i];
                var leg = new VehicleNavLeg
                {
                    DestPos = dest,
                    HasDestHeading = explicitHeading,
                    DestHeadingDeg = multiAssignedHeadings[i],
                    AllowCollision = vCol,
                    FullSpeedArrival = vFull,
                    ForceReverse = vRev
                };
                if (VehiclePhysicsEngine.OrderMoveLeg(v, leg, appendQueue: vQueue, fromVfGoto: false))
                {
                    ConsumeOrderModifiers(v);
                    orderedAny = true;
                    FleckDef fleck = vFull ? FleckDefOf.FeedbackShoot : FleckDefOf.FeedbackGoto;
                    FleckMaker.Static(new Vector3(dest.x, 0f, dest.y), v.Map, fleck, 1f);
                }
            }
            if (orderedAny)
            {
                SoundDefOf.ColonistOrdered.PlayOneShotOnCamera();
            }
            instance.StopTargeting();
        }

        private static bool SnapPivot(VehiclePawn vehicle, VehiclePhysicsProfile profile, ref Vector2 origin)
        {
            if (!freeHasHeading || profile.DriveType != VehicleDriveType.Tracked) return false;
            var body = VehiclePhysicsEngine.EnsureInitialized(vehicle);
            if (body.MoveOwner == VehicleMoveOwner.VanillaVf || body.IsActiveOrCoasting ||
                (origin - body.Pos).sqrMagnitude > 1f) return false;
            origin = body.Pos;
            return true;
        }

        private static bool PivotClear(VehiclePawn vehicle, VehiclePhysicsProfile profile, Vector2 center)
        {
            float start = VehiclePhysicsEngine.GetBody(vehicle).HeadingDeg;
            float turn = Mathf.DeltaAngle(start, freeHeadingDeg);
            int steps = Mathf.Max(1, Mathf.CeilToInt(Mathf.Abs(turn) / 5f));
            for (int i = 1; i <= steps; i++)
                if (VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, center, start + turn * i / steps,
                    profile.HalfWidth, profile.HalfLength).Kind != ObbHitKind.Clear) return false;
            return true;
        }

        private static bool Orientation_TargeterUpdate_Prefix(VehicleOrientationController __instance)
        {
            if (multiPoseActive)
            {
                if (multiVehicles.Count <= 1 || multiVehicles[0] == null || !multiVehicles[0].Spawned)
                {
                    multiPoseActive = false;
                    return true;
                }
                ref float mHeld = ref RefOrientationTimeHeld(__instance);
                mHeld += Time.deltaTime;

                Vector3 mMouse = UI.MouseMapPosition();
                multiEndPos = new Vector2(mMouse.x, mMouse.z);

                ReadActiveModifiers(multiVehicles[0], out bool mAllowCollision, out bool mFullSpeed, out bool mAppendQueue, out _);
                ComputeMultiVehicleFormation(mAllowCollision, mAppendQueue);

                if (!multiIsLineDrag && !multiHasManualYaw && mHeld < 0.25f && !mAllowCollision && !mFullSpeed && !mAppendQueue)
                {
                    return false;
                }

                if (multiIsLineDrag)
                {
                    float barY = GetUnderVehicleRouteY(multiVehicles[0]);
                    GenDraw.DrawLineBetween(
                        new Vector3(multiStartPos.x, barY, multiStartPos.y),
                        new Vector3(multiEndPos.x, barY, multiEndPos.y),
                        SimpleColor.White,
                        0.12f);
                }

                bool mExplicitHeading = multiIsLineDrag || multiHasManualYaw;
                for (int i = 0; i < multiVehicles.Count; i++)
                {
                    VehiclePawn v = multiVehicles[i];
                    if (v == null || !v.Spawned) continue;
                    ReadActiveModifiers(v, out bool vAllowCol, out bool vFullSpeed, out bool vAppendQueue, out bool vForceRev);
                    VehiclePhysicsProfile prof = VehiclePhysicsEngine.GetCachedProfile(v);
                    DrawContinuousPosePreview(
                        v,
                        multiAssignedDests[i],
                        multiAssignedHeadings[i],
                        prof,
                        multiAssignedClear[i],
                        vAllowCol,
                        vFullSpeed,
                        vAppendQueue,
                        vForceRev,
                        hasExplicitHeading: mExplicitHeading,
                        lockedTarget: null);
                }
                return false;
            }

            if (!freePoseActive)
            {
                return true;
            }
            List<VehiclePawn> vehicles = RefOrientationVehicles(__instance);
            if (vehicles == null || vehicles.Count != 1)
            {
                freePoseActive = false;
                return true;
            }
            VehiclePawn vehicle = RefTargeterVehicle(__instance);
            if (vehicle == null || !vehicle.Spawned)
            {
                freePoseActive = false;
                return true;
            }

            ref float held = ref RefOrientationTimeHeld(__instance);
            held += Time.deltaTime;

            Vector3 mouseMap = UI.MouseMapPosition();
            Vector2 dragVec = new Vector2(mouseMap.x - freeOrigin.x, mouseMap.z - freeOrigin.y);
            if (dragVec.magnitude >= 0.65f)
            {
                freeHasHeading = true;
                freeHeadingDeg = VehicleHeadingEngine.ClampAngle360(Mathf.Atan2(dragVec.x, dragVec.y) * Mathf.Rad2Deg);
            }

            ReadActiveModifiers(vehicle, out bool allowCollision, out bool fullSpeed, out bool appendQueue, out bool forceReverse);

            // In Full-Speed mode (Alt or gizmo), automatically lock onto and track the clicked target!
            Thing activeLock = null;
            Vector2 previewOrigin = freeOrigin;
            if (fullSpeed && freeLockedTarget != null && !freeLockedTarget.Destroyed && freeLockedTarget.Spawned && freeLockedTarget.Map == vehicle.Map)
            {
                if (!(freeLockedTarget is Pawn lp && (lp.Dead || lp.Flying)))
                {
                    activeLock = freeLockedTarget;
                    Vector3 lp3 = activeLock.DrawPos;
                    previewOrigin = new Vector2(lp3.x, lp3.z);
                }
            }

            if (!freeHasHeading && held < 0.25f && !allowCollision && !fullSpeed && !appendQueue)
            {
                return false;
            }

            bool effectiveCollision = allowCollision || (activeLock is Building || activeLock is VehiclePawn);
            VehiclePhysicsProfile profile = VehiclePhysicsEngine.GetCachedProfile(vehicle);
            if (!effectiveCollision && !fullSpeed && !appendQueue && !forceReverse && SnapPivot(vehicle, profile, ref previewOrigin))
                freePoseClear = PivotClear(vehicle, profile, previewOrigin);
            else
            {
                ObbCollisionResult hit = VehicleOBBCollision.CheckPose(
                    vehicle.Map, vehicle, previewOrigin, freeHeadingDeg, profile.HalfWidth * 0.92f, profile.HalfLength * 0.92f, allowRamDestructibles: effectiveCollision);
                freePoseClear = activeLock != null ||
                                hit.Kind == ObbHitKind.Clear ||
                                (effectiveCollision && (hit.Kind == ObbHitKind.DestructibleObstacle || hit.Kind == ObbHitKind.OtherVehicle));
            }

            DrawContinuousPosePreview(vehicle, previewOrigin, freeHeadingDeg, profile, freePoseClear, effectiveCollision, fullSpeed, appendQueue, forceReverse, freeHasHeading, activeLock);
            return false;
        }

        private static bool Orientation_Confirm_Prefix(VehicleOrientationController __instance)
        {
            if (multiPoseActive)
            {
                if (multiVehicles.Count > 1 && multiVehicles[0] != null && multiVehicles[0].Spawned && !IsMultiMapExitClick(multiVehicles[0].Map))
                {
                    ConfirmMultiOrientation(__instance);
                    return false;
                }
                multiPoseActive = false;
                return true;
            }

            if (!freePoseActive)
            {
                return true;
            }
            List<VehiclePawn> vehicles = RefOrientationVehicles(__instance);
            VehiclePawn vehicle = RefTargeterVehicle(__instance);
            if (vehicles == null || vehicles.Count != 1 || vehicle == null || !vehicle.Spawned)
            {
                freePoseActive = false;
                return true;
            }

            Map map = vehicle.Map;
            IntVec3 clickCell = new IntVec3(
                Mathf.Clamp(Mathf.FloorToInt(freeOrigin.x), 0, map.Size.x - 1),
                0,
                Mathf.Clamp(Mathf.FloorToInt(freeOrigin.y), 0, map.Size.z - 1));

            if (map.exitMapGrid != null && map.exitMapGrid.IsExitCell(clickCell))
            {
                freePoseActive = false;
                return true;
            }

            ReadActiveModifiers(vehicle, out bool allowCollision, out bool fullSpeed, out bool appendQueue, out bool forceReverse);

            Thing activeLock = null;
            if (fullSpeed && freeLockedTarget != null && !freeLockedTarget.Destroyed && freeLockedTarget.Spawned && freeLockedTarget.Map == map)
            {
                if (!(freeLockedTarget is Pawn lp && (lp.Dead || lp.Flying)))
                {
                    activeLock = freeLockedTarget;
                    Vector3 lp3 = activeLock.DrawPos;
                    freeOrigin = new Vector2(lp3.x, lp3.z);
                }
            }

            bool effectiveCollision = allowCollision || (activeLock is Building || activeLock is VehiclePawn);
            VehiclePhysicsProfile profile = VehiclePhysicsEngine.GetCachedProfile(vehicle);
            float checkHeading = freeHeadingDeg;
            bool pivot = !effectiveCollision && !fullSpeed && !appendQueue && !forceReverse && SnapPivot(vehicle, profile, ref freeOrigin);
            if (!freeHasHeading)
            {
                Vector2 anchorPos = VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out Vector2 vpPos, out _, out _)
                    ? vpPos
                    : new Vector2(vehicle.DrawPos.x, vehicle.DrawPos.z);
                Vector2 travel = freeOrigin - anchorPos;
                if (travel.sqrMagnitude > 0.25f)
                {
                    checkHeading = VehicleHeadingEngine.ClampAngle360(Mathf.Atan2(travel.x, travel.y) * Mathf.Rad2Deg);
                }
            }

            // Validate pose: in Avoid mode reject blocked poses; in Collision mode (or Full-Speed target lock) allow ramming!
            if (pivot)
            {
                if (!PivotClear(vehicle, profile, freeOrigin))
                {
                    Messages.Message("VF_CannotFit".Translate(vehicle), vehicle, MessageTypeDefOf.RejectInput, false);
                    __instance.StopTargeting();
                    return false;
                }
            }
            else if (activeLock == null)
            {
                ObbCollisionResult hit = VehicleOBBCollision.CheckPose(
                    map, vehicle, freeOrigin, checkHeading, profile.HalfWidth * 0.92f, profile.HalfLength * 0.92f, allowRamDestructibles: effectiveCollision);
                bool poseValid = hit.Kind == ObbHitKind.Clear ||
                                 (effectiveCollision && (hit.Kind == ObbHitKind.DestructibleObstacle || hit.Kind == ObbHitKind.OtherVehicle));
                if (!poseValid)
                {
                    Vector2 nudged = freeOrigin + hit.PushNormal * 0.65f;
                    ObbCollisionResult retry = VehicleOBBCollision.CheckPose(
                        map, vehicle, nudged, checkHeading, profile.HalfWidth * 0.92f, profile.HalfLength * 0.92f, allowRamDestructibles: effectiveCollision);
                    if (retry.Kind == ObbHitKind.Clear ||
                        (effectiveCollision && (retry.Kind == ObbHitKind.DestructibleObstacle || retry.Kind == ObbHitKind.OtherVehicle)))
                    {
                        freeOrigin = nudged;
                    }
                    else
                    {
                        Messages.Message("VF_CannotFit".Translate(vehicle), vehicle, MessageTypeDefOf.RejectInput, false);
                        __instance.StopTargeting();
                        return false;
                    }
                }
            }

            var leg = new VehicleNavLeg
            {
                DestPos = freeOrigin,
                PivotInPlace = pivot,
                HasDestHeading = freeHasHeading && activeLock == null,
                DestHeadingDeg = freeHeadingDeg,
                AllowCollision = effectiveCollision,
                FullSpeedArrival = fullSpeed,
                ForceReverse = forceReverse,
                TargetThing = activeLock
            };

            if (VehiclePhysicsEngine.OrderMoveLeg(vehicle, leg, appendQueue: appendQueue, fromVfGoto: false))
            {
                ConsumeOrderModifiers(vehicle);
                FleckDef fleck = fullSpeed ? FleckDefOf.FeedbackShoot : FleckDefOf.FeedbackGoto;
                FleckMaker.Static(new Vector3(freeOrigin.x, 0f, freeOrigin.y), map, fleck, 1f);
                SoundDefOf.ColonistOrdered.PlayOneShotOnCamera();
            }

            __instance.StopTargeting();
            return false;
        }

        private static void Orientation_StopTargeting_Postfix()
        {
            ActiveOrientation = null;
            freePoseActive = false;
            freeHasHeading = false;
            freePoseClear = true;
            freeLockedTarget = null;
            multiPoseActive = false;
            multiVehicles.Clear();
            multiIsLineDrag = false;
            multiHasManualYaw = false;
            multiManualYawOffsetDeg = 0f;
            multiAssignedDests.Clear();
            multiAssignedHeadings.Clear();
            multiAssignedClear.Clear();
        }

        private static Thing FindLockableRamTarget(Map map, VehiclePawn self, Vector2 clickPos)
        {
            if (map == null || self == null) return null;
            int cx = Mathf.Clamp(Mathf.FloorToInt(clickPos.x), 0, map.Size.x - 1);
            int cz = Mathf.Clamp(Mathf.FloorToInt(clickPos.y), 0, map.Size.z - 1);

            Thing bestPawn = null;
            float bestPawnDistSq = 1.6f * 1.6f;
            Thing bestBuilding = null;

            // Search clicked cell + immediate 3x3 ring for moving pawns/vehicles; exact cell for buildings
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    IntVec3 c = new IntVec3(cx + dx, 0, cz + dz);
                    if (!c.InBounds(map)) continue;
                    var list = map.thingGrid.ThingsListAtFast(c);
                    for (int i = 0; i < list.Count; i++)
                    {
                        Thing t = list[i];
                        if (t == null || t == self || t.Destroyed || !t.Spawned) continue;

                        if (t is Pawn p && !p.Dead && !p.Flying && p.HostileTo(self))
                        {
                            Vector3 dp = p.DrawPos;
                            float dSq = (dp.x - clickPos.x) * (dp.x - clickPos.x) + (dp.z - clickPos.y) * (dp.z - clickPos.y);
                            if (dSq < bestPawnDistSq)
                            {
                                bestPawnDistSq = dSq;
                                bestPawn = p;
                            }
                        }
                        else if (dx == 0 && dz == 0 && t is Building b && bestBuilding == null &&
                                 b.def.useHitPoints && b.def.destroyable &&
                                 (b.def.passability != Traversability.Standable || b is Building_Turret || b.def.fillPercent > 0.15f))
                        {
                            bestBuilding = b;
                        }
                    }
                }
            }

            return bestPawn ?? bestBuilding;
        }

        private static void DrawTargetLockMarker(Vector2 pos, float y, SimpleColor color, float radius = 0.72f)
        {
            Vector3 n = new Vector3(pos.x, y, pos.y + radius);
            Vector3 e = new Vector3(pos.x + radius, y, pos.y);
            Vector3 s = new Vector3(pos.x, y, pos.y - radius);
            Vector3 w = new Vector3(pos.x - radius, y, pos.y);
            GenDraw.DrawLineBetween(n, e, color, 0.16f);
            GenDraw.DrawLineBetween(e, s, color, 0.16f);
            GenDraw.DrawLineBetween(s, w, color, 0.16f);
            GenDraw.DrawLineBetween(w, n, color, 0.16f);
        }

        private static SimpleColor ResolveLegColor(bool allowCollision, bool fullSpeed, bool isReverse)
        {
            if (allowCollision && fullSpeed) return SimpleColor.Red;
            if (allowCollision) return SimpleColor.Orange;
            if (fullSpeed) return SimpleColor.Yellow;
            if (isReverse) return SimpleColor.Cyan;
            return SimpleColor.Green;
        }

        private static float GetUnderVehicleRouteY(VehiclePawn vehicle)
        {
            float hullY = vehicle.DrawPos.y;
            AltitudeLayer? altLayer = vehicle.VehicleGraphic?.DataRgb?.altLayerSpawned;
            if (altLayer.HasValue)
            {
                hullY = Mathf.Min(hullY, Altitudes.AltitudeFor(altLayer.Value));
            }
            if (vehicle.VehicleDef != null)
            {
                hullY = Mathf.Min(hullY, Altitudes.AltitudeFor(vehicle.VehicleDef.altitudeLayer));
            }
            // Strictly below this vehicle's Cutout hull & 2.5D side-skirts (-0.009f) so depth test
            // cleanly renders the route underneath the vehicle, while staying above floors/filth.
            return Mathf.Max(Altitudes.AltitudeFor(AltitudeLayer.Filth) + 0.02f, hullY - 0.06f);
        }

        private static void DrawContinuousPosePreview(
            VehiclePawn vehicle,
            Vector2 center,
            float headingDeg,
            VehiclePhysicsProfile profile,
            bool isClear,
            bool allowCollision,
            bool fullSpeed,
            bool appendQueue,
            bool forceReverse,
            bool hasExplicitHeading,
            Thing lockedTarget = null)
        {
            float y = Altitudes.AltitudeFor(AltitudeLayer.Blueprint) + 0.05f;
            float routeY = GetUnderVehicleRouteY(vehicle);
            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);

            VehiclePhysicsEngine.ComputeLegAnchor(vehicle, body, appendQueue, out Vector2 startAnchor, out float startHead);

            bool willReverse = forceReverse || VehiclePhysicsEngine.ShouldAutoReverse(
                profile.DriveType, startAnchor, startHead, center, hasExplicitHeading, headingDeg, fullSpeed);

            SimpleColor lineColor = isClear ? ResolveLegColor(allowCollision, fullSpeed, willReverse) : SimpleColor.Red;

            // Preview segment line rendered cleanly underneath the corresponding vehicle hull
            GenDraw.DrawLineBetween(new Vector3(startAnchor.x, routeY, startAnchor.y), new Vector3(center.x, routeY, center.y), lineColor, 0.14f);

            // Translucent top-down vehicle silhouette (hull + turrets) at continuous (x, z, headingDeg)
            Graphic_Vehicle graphic = vehicle.VehicleGraphic;
            if (graphic != null)
            {
                Material mat = ((Graphic)graphic).MatNorth;
                Mesh mesh = ((Graphic)graphic).MeshAt(Rot4.North);
                if (mat != null && mesh != null)
                {
                    Vector3 ghostPos = new Vector3(center.x, y - 0.02f, center.y);
                    Quaternion ghostQuat = Quaternion.AngleAxis(headingDeg, Vector3.up);
                    Graphics.DrawMesh(mesh, Matrix4x4.TRS(ghostPos, ghostQuat, Vector3.one), mat, 0);

                    // Recursively render root & child turrets AND their barrel sub-graphics (TurretGraphics) on the preview ghost!
                    var turrets = vehicle.CompVehicleTurrets?.Turrets;
                    if (turrets != null && turrets.Count > 0)
                    {
                        int layerIdx = 0;
                        Quaternion hullQuat = Quaternion.AngleAxis(headingDeg, Vector3.up);
                        for (int ti = 0; ti < turrets.Count; ti++)
                        {
                            VehicleTurret t = turrets[ti];
                            if (t != null && t.attachedTo == null)
                            {
                                DrawGhostTurretRecursive(t, center, headingDeg, hullQuat, y - 0.01f, ref layerIdx);
                            }
                        }
                    }
                }
            }

            // Exact rotated OBB 4-edge footprint
            VehicleOBBCollision.GetObbCorners(center, headingDeg, profile.HalfWidth, profile.HalfLength,
                out Vector2 fl, out Vector2 fr, out Vector2 rr, out Vector2 rl);

            Vector3 vFL = new Vector3(fl.x, y, fl.y);
            Vector3 vFR = new Vector3(fr.x, y, fr.y);
            Vector3 vRR = new Vector3(rr.x, y, rr.y);
            Vector3 vRL = new Vector3(rl.x, y, rl.y);

            GenDraw.DrawLineBetween(vFL, vFR, lineColor, 0.18f);
            GenDraw.DrawLineBetween(vFR, vRR, lineColor, 0.12f);
            GenDraw.DrawLineBetween(vRR, vRL, lineColor, 0.12f);
            GenDraw.DrawLineBetween(vRL, vFL, lineColor, 0.12f);

            // Direction arrow (double arrowhead in FullSpeed mode!)
            VehicleOBBCollision.ComputeObbAxes(headingDeg, out Vector2 right, out Vector2 fwd);
            Vector2 arrowTip = center + fwd * (profile.HalfLength + 1.35f);
            Vector2 wingL = arrowTip - fwd * 0.55f - right * 0.42f;
            Vector2 wingR = arrowTip - fwd * 0.55f + right * 0.42f;

            GenDraw.DrawLineBetween(new Vector3(center.x, y, center.y), new Vector3(arrowTip.x, y, arrowTip.y), lineColor, 0.18f);
            GenDraw.DrawLineBetween(new Vector3(arrowTip.x, y, arrowTip.y), new Vector3(wingL.x, y, wingL.y), lineColor, 0.16f);
            GenDraw.DrawLineBetween(new Vector3(arrowTip.x, y, arrowTip.y), new Vector3(wingR.x, y, wingR.y), lineColor, 0.16f);

            // In FullSpeed mode, draw dashed braking-coast overshoot preview past the target (plus target lock diamond!)
            if (fullSpeed)
            {
                Vector2 dir = (center - startAnchor).sqrMagnitude > 0.2f ? (center - startAnchor).normalized : fwd;
                float coastDist = VehiclePhysicsEngine.EstimateFullSpeedCoastDistance(vehicle);
                DrawDashedLine(center, center + dir * coastDist, routeY, SimpleColor.Red, 0.65f, 0.45f, 0.14f);
                if (lockedTarget != null)
                {
                    DrawTargetLockMarker(center, y + 0.02f, SimpleColor.Red, 0.85f);
                }
            }
        }

        private static void DrawGhostTurretRecursive(
            VehicleTurret t,
            Vector2 parentWorldPos,
            float parentAngleDeg,
            Quaternion parentQuat,
            float baseY,
            ref int layerIdx)
        {
            if (t == null) return;

            Vector2 localMount = t.renderProperties != null ? t.renderProperties.OffsetFor(Rot8.North) : Vector2.zero;
            Vector3 worldMount = parentQuat * new Vector3(localMount.x, 0f, localMount.y);
            Vector2 pivotPos = new Vector2(parentWorldPos.x + worldMount.x, parentWorldPos.y + worldMount.z);

            float tAngle = parentAngleDeg + t.defaultAngleRotated;
            Quaternion tQuat = Quaternion.AngleAxis(tAngle, Vector3.up);

            if (!t.NoGraphic && t.Graphic != null)
            {
                Material tMat = ((Graphic)t.Graphic).MatNorth;
                Mesh tMesh = ((Graphic)t.Graphic).MeshAt(Rot4.North);
                if (tMat != null && tMesh != null)
                {
                    Vector3 gOff = ((Graphic)t.Graphic).DrawOffset(Rot4.North);
                    Vector3 worldGOff = tQuat * new Vector3(gOff.x, 0f, gOff.z);
                    Vector3 drawPos = new Vector3(pivotPos.x + worldGOff.x, baseY + (layerIdx++) * 0.002f, pivotPos.y + worldGOff.z);
                    Graphics.DrawMesh(tMesh, Matrix4x4.TRS(drawPos, tQuat, Vector3.one), tMat, 0);
                }
            }

            // Draw gun barrels, mantlets & sub-graphics (TurretGraphics)
            var subGraphics = t.TurretGraphics;
            if (subGraphics != null)
            {
                for (int si = 0; si < subGraphics.Count; si++)
                {
                    var drawData = subGraphics[si];
                    if (drawData?.graphic == null) continue;
                    Material sMat = ((Graphic)drawData.graphic).MatAt(Rot4.North, null);
                    Mesh sMesh = ((Graphic)drawData.graphic).MeshAt(Rot4.North);
                    if (sMat == null || sMesh == null) continue;

                    Vector3 sOff = ((Graphic)drawData.graphic).DrawOffset(Rot4.North);
                    Vector3 worldSOff = tQuat * new Vector3(sOff.x, 0f, sOff.z);
                    Vector3 sPos = new Vector3(pivotPos.x + worldSOff.x, baseY + (layerIdx++) * 0.002f, pivotPos.y + worldSOff.z);
                    Graphics.DrawMesh(sMesh, Matrix4x4.TRS(sPos, tQuat, Vector3.one), sMat, 0);
                }
            }

            // Recurse into attached child turrets (roof MGs, cupolas, ATGM launchers, etc.)
            var children = t.childTurrets;
            if (children != null)
            {
                for (int ci = 0; ci < children.Count; ci++)
                {
                    DrawGhostTurretRecursive(children[ci], pivotPos, tAngle, tQuat, baseY, ref layerIdx);
                }
            }
        }

        private static void DrawDashedLine(Vector2 from, Vector2 to, float y, SimpleColor color, float dashLen, float gapLen, float width)
        {
            Vector2 delta = to - from;
            float total = delta.magnitude;
            if (total < 0.1f) return;
            Vector2 dir = delta / total;
            float dist = 0f;
            while (dist < total)
            {
                float segEnd = Mathf.Min(total, dist + dashLen);
                Vector2 p0 = from + dir * dist;
                Vector2 p1 = from + dir * segEnd;
                GenDraw.DrawLineBetween(new Vector3(p0.x, y, p0.y), new Vector3(p1.x, y, p1.y), color, width);
                dist = segEnd + gapLen;
            }
        }

        private static void DrawTurretAimOverlay(
            VehicleTurret turret,
            Vector2 target2,
            float y,
            SimpleColor color,
            bool isHoverPreview)
        {
            if (turret == null) return;
            Vector2 muzzle2 = VehicleVfxAndAudio.GetVisualMuzzleTip(turret, out Vector2 pivot2, out Vector2 fireDir, out float barrelLen);
            Vector2 toTarget = target2 - pivot2;
            float dist = toTarget.magnitude;
            float markerRad = isHoverPreview ? 0.56f : 0.50f;
            if (dist < 0.25f)
            {
                DrawTargetLockMarker(target2, y, color, markerRad);
                return;
            }

            float targetDeg = Mathf.Atan2(toTarget.x, toTarget.y) * Mathf.Rad2Deg;
            float angErr = Mathf.Abs(Mathf.DeltaAngle(turret.TurretRotation, targetDeg));
            if (angErr <= 2.5f)
            {
                if (dist > barrelLen + 0.30f)
                {
                    DrawDashedLine(muzzle2, target2, y, color, 0.55f, 0.40f, isHoverPreview ? 0.11f : 0.10f);
                }
                DrawTargetLockMarker(target2, y, color, markerRad);
            }
            else
            {
                // Barrel still slewing or hovering off-axis: show exact muzzle bore-sight AND start target line cleanly outside barrel swing radius
                float boreLen = Mathf.Clamp(Mathf.Min(dist, 6.0f) * 0.55f, 1.8f, 4.5f);
                DrawDashedLine(muzzle2, muzzle2 + fireDir * boreLen, y, color, 0.42f, 0.30f, 0.09f);
                if (dist > barrelLen + 0.35f)
                {
                    Vector2 start2 = pivot2 + (toTarget / dist) * Mathf.Min(dist, barrelLen + 0.35f);
                    DrawDashedLine(start2, target2, y, color, 0.50f, 0.42f, isHoverPreview ? 0.10f : 0.09f);
                }
                DrawTargetLockMarker(target2, y, color, markerRad);
            }
        }

        private static bool VehicleTurret_DrawAimPie_Prefix(VehicleTurret __instance)
        {
            if (__instance == null ||
                !__instance.TargetLocked ||
                !__instance.ReadyToFire ||
                __instance.vehicle == null ||
                Find.Selector.SingleSelectedThing != __instance.vehicle)
            {
                return true;
            }

            float facing = __instance.TurretRotation;
            Vector3 pieCenter;
            if (__instance.aimPieOffset.sqrMagnitude > 0.0001f)
            {
                pieCenter = __instance.TurretLocation +
                            new Vector3(__instance.aimPieOffset.x, 0.036585368f, __instance.aimPieOffset.y).RotatedBy(facing);
            }
            else
            {
                VehicleVfxAndAudio.GetVisualMuzzleTip(__instance, out Vector2 piv, out Vector2 fDir, out float bLen);
                float off = Mathf.Min(bLen * 0.55f, 0.85f);
                pieCenter = new Vector3(
                    piv.x + fDir.x * off,
                    __instance.TurretLocation.y + 0.036585368f,
                    piv.y + fDir.y * off);
            }

            GenDraw.DrawAimPieRaw(pieCenter, facing, (int)(__instance.PrefireTickCount * 0.5f));
            return false;
        }

        private static bool VehicleTurret_DrawTargeter_Prefix(VehicleTurret __instance)
        {
            if (__instance != null &&
                (__instance.GizmoHighlighted || TurretTargeter.Turret == __instance) &&
                __instance.def != null &&
                __instance.def.turretType == TurretType.Rotatable &&
                !Mathf.Approximately(RefRestrictedTheta(__instance), 0f) &&
                __instance.attachedTo == null &&
                __instance.vehicle != null)
            {
                VehicleTurret.DrawAngleLines(
                    __instance.TurretLocation,
                    __instance.angleRestricted,
                    __instance.MinRange,
                    __instance.MaxRange,
                    RefRestrictedTheta(__instance),
                    Bootstrap.GetContinuousHullHeading(__instance.vehicle));
                return false;
            }
            return true;
        }

        private static void VehicleTurret_DrawTargeter_Postfix(VehicleTurret __instance)
        {
            if (!SmoothVehicleMod.Settings.showTurretAimRangeLines)
            {
                return;
            }
            if (VehicleAreaDestruction.IsBoxDragging ||
                __instance == null ||
                TurretTargeter.Turret != __instance ||
                __instance.vehicle == null ||
                !__instance.vehicle.Spawned)
            {
                return;
            }

            Vector3 mPos = UI.MouseMapPosition();
            float y = Altitudes.AltitudeFor(AltitudeLayer.Blueprint) + 0.05f;
            DrawTurretAimOverlay(__instance, new Vector2(mPos.x, mPos.z), y, SimpleColor.White, isHoverPreview: true);
        }

        // ==================== LIVE MULTI-LEG MAP PATH OVERLAY ====================

        private static void PatherDraw_Postfix(VehiclePathFollower __instance)
        {
            if (!VehiclePhysicsEngine.Enabled || __instance?.vehicle == null) return;
            VehiclePawn vehicle = __instance.vehicle;
            if (!vehicle.Spawned || vehicle.Faction != Faction.OfPlayer || !Find.Selector.IsSelected(vehicle))
            {
                return;
            }
            float overlayY = Altitudes.AltitudeFor(AltitudeLayer.Blueprint) + 0.03f;
            VehicleAreaDestruction.DrawSelectedVehicleQueues(vehicle, overlayY + 0.015f);

            // Draw subtle cyan "Aim Only" lines & yellow "Memorized (waiting for arc)" lines when enabled in settings
            if (SmoothVehicleMod.Settings.showTurretAimRangeLines)
            {
                var turrets = vehicle.CompVehicleTurrets?.Turrets;
                if (turrets != null)
                {
                    for (int ti = 0; ti < turrets.Count; ti++)
                    {
                        VehicleTurret t = turrets[ti];
                        if (Bootstrap.TryGetMemorizedTargetPoint(t, out Vector3 memWorld))
                        {
                            DrawTurretAimOverlay(t, new Vector2(memWorld.x, memWorld.z), overlayY + 0.01f, SimpleColor.Yellow, isHoverPreview: false);
                        }
                        else if (Bootstrap.TryGetManualAimPoint(t, out Vector3 aimWorld))
                        {
                            DrawTurretAimOverlay(t, new Vector2(aimWorld.x, aimWorld.z), overlayY + 0.01f, SimpleColor.Cyan, isHoverPreview: false);
                        }
                    }
                }
            }

            if (!VehiclePhysicsEngine.SupportsPhysics(vehicle))
            {
                return;
            }
            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            if (!body.Initialized || !body.HasActiveOrder)
            {
                return;
            }
            float routeY = GetUnderVehicleRouteY(vehicle);
            Vector2 prev = body.Pos;
            SimpleColor curCol = ResolveLegColor(
                body.CurrentLeg.AllowCollision,
                body.CurrentLeg.FullSpeedArrival,
                body.CurrentLeg.ForceReverse || body.Reversing);

            // Draw smoothed active waypoints of current leg strictly beneath the corresponding vehicle hull
            for (int i = body.WaypointIndex; i < body.Waypoints.Count; i++)
            {
                Vector2 wp = body.Waypoints[i];
                GenDraw.DrawLineBetween(new Vector3(prev.x, routeY, prev.y), new Vector3(wp.x, routeY, wp.y), curCol, 0.12f);
                prev = wp;
            }

            // Draw queued legs with their individual mode colors beneath the vehicle hull
            for (int i = 0; i < body.QueuedLegs.Count; i++)
            {
                VehicleNavLeg q = body.QueuedLegs[i];
                SimpleColor qCol = ResolveLegColor(q.AllowCollision, q.FullSpeedArrival, q.ForceReverse);
                GenDraw.DrawLineBetween(new Vector3(prev.x, routeY, prev.y), new Vector3(q.DestPos.x, routeY, q.DestPos.y), qCol, 0.12f);
                prev = q.DestPos;
            }

            // If final leg is FullSpeedArrival, show dashed overshoot coast preview
            VehicleNavLeg finalLeg = body.QueuedLegs.Count > 0 ? body.QueuedLegs[body.QueuedLegs.Count - 1] : body.CurrentLeg;
            if (finalLeg.FullSpeedArrival)
            {
                Vector2 fromPrev = body.QueuedLegs.Count > 0
                    ? (body.QueuedLegs.Count > 1 ? body.QueuedLegs[body.QueuedLegs.Count - 2].DestPos : body.CurrentLeg.DestPos)
                    : body.Pos;
                Vector2 dir = (finalLeg.DestPos - fromPrev).sqrMagnitude > 0.2f
                    ? (finalLeg.DestPos - fromPrev).normalized
                    : Vector2.up;
                float coast = VehiclePhysicsEngine.EstimateFullSpeedCoastDistance(vehicle);
                DrawDashedLine(finalLeg.DestPos, finalLeg.DestPos + dir * coast, routeY, SimpleColor.Red, 0.65f, 0.45f, 0.12f);
                if (finalLeg.TargetThing != null && !finalLeg.TargetThing.Destroyed && finalLeg.TargetThing.Spawned && finalLeg.TargetThing.Map == vehicle.Map)
                {
                    Vector3 tp = finalLeg.TargetThing.DrawPos;
                    DrawTargetLockMarker(new Vector2(tp.x, tp.z), overlayY + 0.02f, SimpleColor.Red, 0.78f);
                }
            }
        }

        // ==================== GIZMO TOGGLES & FLOAT MENU ====================

        private static void ExposeSpeedLimit(VehiclePawn __instance)
        {
            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var body = VehiclePhysicsEngine.GetBody(__instance);
                Scribe_Values.Look(ref body.SpeedLimit, "vehiclePhysicsSpeedLimit", 1f);
                body.SpeedLimit = Mathf.Clamp(body.SpeedLimit, 0.1f, 1f);
            }
        }

        private sealed class SpeedLimitGizmo(VehiclePhysicsBody body) : Gizmo_Slider
        {
            protected override string Title => "VehiclePhysics_SpeedLimit".TranslateSimple();
            protected override string GetTooltip() => "VehiclePhysics_SpeedLimitHint".TranslateSimple();
            protected override bool IsDraggable => true;
            protected override FloatRange DragRange => new FloatRange(0.1f, 1f);
            protected override float ValuePercent => body.SpeedLimit;
            protected override float Target { get => body.SpeedLimit; set => body.SpeedLimit = value; }
            protected override bool DraggingBar { get => body.DraggingSpeedLimit; set => body.DraggingSpeedLimit = value; }
        }

        private static void VehiclePawn_GetGizmos_Postfix(VehiclePawn __instance, ref IEnumerable<Gizmo> __result)
        {
            if (!VehiclePhysicsEngine.Enabled ||
                __instance == null ||
                !__instance.Spawned ||
                __instance.Faction != Faction.OfPlayer ||
                !__instance.Drafted)
            {
                return;
            }

            bool addMoveGizmos = __instance.CanMoveFinal && VehiclePhysicsEngine.SupportsPhysics(__instance);
            bool addDisembarkGizmos = !__instance.Flying && __instance.AllPawnsAboard != null && __instance.AllPawnsAboard.Count > 0;
            if (!addMoveGizmos && !addDisembarkGizmos)
            {
                return;
            }

            __result = AppendDraftedGizmos(__instance, __result, addMoveGizmos, addDisembarkGizmos);
        }

        private static IEnumerable<Gizmo> AppendDraftedGizmos(
            VehiclePawn vehicle,
            IEnumerable<Gizmo> original,
            bool addMoveGizmos,
            bool addDisembarkGizmos)
        {
            string disembarkAllLabel = "VF_DisembarkAllPawns".Translate();
            bool hasExistingDisembark = false;
            foreach (Gizmo g in original)
            {
                if (g is Command cmd && cmd.defaultLabel == disembarkAllLabel)
                {
                    hasExistingDisembark = true;
                }
                yield return g;
            }

            if (addDisembarkGizmos && !hasExistingDisembark)
            {
                bool exitBlocked = !VehicleEntityCollision.CanSafelyDisembarkNow(vehicle);
                string noExitReason = exitBlocked ? "VF_DisembarkNoExit".Translate().ToString() : null;

                var unloadAll = new Command_Action
                {
                    defaultLabel = disembarkAllLabel,
                    icon = VehicleTex.UnloadAll,
                    action = vehicle.DisembarkAll,
                    hotKey = KeyBindingDefOf.Misc2
                };
                if (exitBlocked)
                {
                    unloadAll.Disable(noExitReason);
                }
                yield return unloadAll;

                if (vehicle.handlers != null)
                {
                    foreach (VehicleRoleHandler handler in vehicle.handlers)
                    {
                        var inner = handler?.thingOwner?.InnerListForReading;
                        if (inner == null) continue;
                        for (int i = 0; i < inner.Count; i++)
                        {
                            Pawn currentPawn = inner[i];
                            if (currentPawn == null) continue;
                            var singleCmd = new Command_ActionPawnDrawer
                            {
                                defaultLabel = "VF_DisembarkSinglePawn".Translate(currentPawn.LabelShort),
                                groupable = false,
                                pawn = currentPawn,
                                action = delegate
                                {
                                    vehicle.DisembarkPawn(currentPawn);
                                }
                            };
                            if (exitBlocked)
                            {
                                singleCmd.Disable(noExitReason);
                            }
                            yield return singleCmd;
                        }
                    }
                }
            }

            if (!addMoveGizmos)
            {
                yield break;
            }

            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            bool swap = SmoothVehicleMod.Settings.swapShiftAndCtrlModifiers;
            string colKey = swap ? "Shift" : "Ctrl";
            string qKey = swap ? "Ctrl" : "Shift";

            yield return new SpeedLimitGizmo(body);
            if (Find.Selector.SingleSelectedThing == vehicle && !DrivingCompatibility.PerspectiveActive && !DirectDriving.Deployed(vehicle))
            {
                yield return new Command_Toggle
                {
                    defaultLabel = "VehiclePhysics_DirectDriving".TranslateSimple(),
                    defaultDesc = "VehiclePhysics_DirectDrivingHint".TranslateSimple(),
                    icon = vehicle.def.uiIcon,
                    isActive = () => DirectDriving.Controls(vehicle),
                    toggleAction = () => DirectDriving.Toggle(vehicle)
                };
            }

            yield return new Command_Toggle
            {
                defaultLabel = "VehiclePhysics_Collision".TranslateSimple(),
                defaultDesc = string.Format("VehiclePhysics_CollisionHint".TranslateSimple(), colKey, qKey),
                icon = Icons.Collision,
                isActive = () => body.ToggleCollisionMode,
                toggleAction = () => body.ToggleCollisionMode = !body.ToggleCollisionMode
            };

            yield return new Command_Toggle
            {
                defaultLabel = "VehiclePhysics_Full".TranslateSimple(),
                defaultDesc = "VehiclePhysics_FullHint".TranslateSimple(),
                icon = Icons.FullSpeed,
                isActive = () => body.ToggleFullSpeedMode,
                toggleAction = () => body.ToggleFullSpeedMode = !body.ToggleFullSpeedMode
            };

            yield return new Command_Toggle
            {
                defaultLabel = "VehiclePhysics_Reverse".TranslateSimple(),
                defaultDesc = "VehiclePhysics_ReverseHint".TranslateSimple(),
                icon = Icons.Reverse,
                isActive = () => body.ToggleReverseMode,
                toggleAction = () => body.ToggleReverseMode = !body.ToggleReverseMode
            };

            if (VehicleAreaDestruction.HasAnyQueuedTargets(vehicle))
            {
                yield return new Command_Action
                {
                    defaultLabel = "VehiclePhysics_ClearQueue".TranslateSimple(),
                    defaultDesc = "VehiclePhysics_ClearHint".TranslateSimple(),
                    icon = Icons.ClearQueue,
                    action = () =>
                    {
                        VehicleAreaDestruction.ClearAllQueues(vehicle);
                        SoundDefOf.CancelMode.PlayOneShotOnCamera();
                    }
                };
            }
        }

        /// <summary>
        /// O(1) instant replacement for VF's FloatMenuOptionProvider_OrderVehicle.GetSingleOption on vehicles managed
        /// by our physics engine. Eliminates per-OnGUI-frame ChunkSearch BFS and thousands of "Tried to queue null region"
        /// stack-trace log spikes when clicking unreachable areas, and properly respects Collision Mode!
        /// </summary>
        private static bool OrderVehicle_GetSingleOption_Prefix(FloatMenuContext context, ref FloatMenuOption __result)
        {
            if (!VehiclePhysicsEngine.Enabled || context == null)
            {
                return true;
            }
            if (context.IsMultiselect)
            {
                List<VehiclePawn> rawSelected = new List<VehiclePawn>();
                if (context.ValidSelectedPawns != null)
                {
                    foreach (Pawn p in context.ValidSelectedPawns)
                    {
                        if (p is VehiclePawn vp && vp.Spawned && vp.Drafted && vp.CanMoveFinal)
                        {
                            rawSelected.Add(vp);
                        }
                    }
                }
                if (rawSelected.Count == 0)
                {
                    return true;
                }
                for (int i = 0; i < rawSelected.Count; i++)
                {
                    if (!VehiclePhysicsEngine.SupportsPhysics(rawSelected[i]))
                    {
                        return true;
                    }
                }

                Map mMap = rawSelected[0].Map;
                IntVec3 mCell = context.ClickedCell;
                if (mMap != null && mCell.InBounds(mMap) && mMap.exitMapGrid != null && mMap.exitMapGrid.IsExitCell(mCell))
                {
                    return true;
                }

                List<VehiclePawn> readyVehicles = new List<VehiclePawn>(rawSelected.Count);
                for (int i = 0; i < rawSelected.Count; i++)
                {
                    VehiclePawn vp = rawSelected[i];
                    bool canMove = true;
                    List<ThingComp> vComps = vp.AllComps;
                    if (vComps != null)
                    {
                        for (int ci = 0; ci < vComps.Count; ci++)
                        {
                            if (vComps[ci] is VehicleComp vComp && !vComp.CanMove(context).Accepted)
                            {
                                canMove = false;
                                break;
                            }
                        }
                    }
                    if (canMove)
                    {
                        readyVehicles.Add(vp);
                    }
                }
                if (readyVehicles.Count == 0)
                {
                    __result = null;
                    return false;
                }

                if (mMap == null || !mCell.InBounds(mMap))
                {
                    __result = new FloatMenuOption("VF_CannotMoveToCell".Translate(readyVehicles[0].LabelCap), null);
                    return false;
                }
                TerrainDef mTerrain = mMap.terrainGrid.TerrainAt(mCell);
                if (mTerrain != null && mTerrain.passability == Traversability.Impassable)
                {
                    __result = new FloatMenuOption("VF_CannotMoveToCell".Translate(readyVehicles[0].LabelCap), null);
                    return false;
                }

                ReadActiveModifiers(readyVehicles[0], out bool mCol, out bool mFull, out bool mQueue, out _);
                string mLabel = "GoHere".Translate();
                if (mCol && mFull) mLabel += " " + "VehiclePhysics_BothSuffix".TranslateSimple();
                else if (mCol) mLabel += " " + "VehiclePhysics_ColSuffix".TranslateSimple();
                else if (mFull) mLabel += " " + "VehiclePhysics_SpeedSuffix".TranslateSimple();
                if (mQueue) mLabel += " " + "VehiclePhysics_QueueSuffix".TranslateSimple();

                List<VehiclePawn> capturedList = new List<VehiclePawn>(readyVehicles);
                __result = new FloatMenuOption(
                    mLabel,
                    () => VehicleOrientationController.StartOrienting(capturedList, mCell, mCell),
                    MenuOptionPriority.GoHere)
                {
                    isGoto = true,
                    autoTakeable = true,
                    autoTakeablePriority = 10f
                };
                return false;
            }
            if (context.FirstSelectedPawn is not VehiclePawn vehicle ||
                !vehicle.Spawned ||
                !vehicle.Drafted ||
                !vehicle.CanMoveFinal ||
                !VehiclePhysicsEngine.SupportsPhysics(vehicle))
            {
                return true;
            }

            Map map = vehicle.Map;
            IntVec3 cell = context.ClickedCell;
            if (map != null && cell.InBounds(map) && map.exitMapGrid != null && map.exitMapGrid.IsExitCell(cell))
            {
                return true;
            }

            // Preserve VF's VehicleComp.CanMove() check (e.g., out of fuel, immobilized engine)
            List<ThingComp> comps = vehicle.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] is VehicleComp vComp)
                    {
                        AcceptanceReport report = vComp.CanMove(context);
                        if (!report.Accepted)
                        {
                            if (!report.Reason.NullOrEmpty())
                            {
                                Messages.Message(report.Reason, MessageTypeDefOf.RejectInput, false);
                            }
                            __result = null;
                            return false;
                        }
                    }
                }
            }

            ReadActiveModifiers(vehicle, out bool allowCollision, out bool fullSpeed, out bool appendQueue, out bool forceReverse);

            // Only reject out-of-bounds or impassable deep water at menu stage; buildings/walls/rocks ALWAYS enter
            // click+drag orientation directly (avoid-mode preview turns red; holding Ctrl / Collision Mode turns orange-valid!)
            if (map == null || !cell.InBounds(map))
            {
                __result = new FloatMenuOption("VF_CannotMoveToCell".Translate(vehicle.LabelCap), null);
                return false;
            }
            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            if (terrain != null && terrain.passability == Traversability.Impassable)
            {
                __result = new FloatMenuOption("VF_CannotMoveToCell".Translate(vehicle.LabelCap), null);
                return false;
            }

            string label = "GoHere".Translate();
            if (allowCollision && fullSpeed) label += " " + "VehiclePhysics_BothSuffix".TranslateSimple();
            else if (allowCollision) label += " " + "VehiclePhysics_ColSuffix".TranslateSimple();
            else if (fullSpeed) label += " " + "VehiclePhysics_SpeedSuffix".TranslateSimple();
            if (appendQueue) label += " " + "VehiclePhysics_QueueSuffix".TranslateSimple();

            // Set isGoto + autoTakeable + StartOrienting identically to VF so right-click anywhere (ground, buildings,
            // walls, pawns) immediately enters smooth continuous click+drag orientation with zero popup menus!
            __result = new FloatMenuOption(
                label,
                () => VehicleOrientationController.StartOrienting(vehicle, cell, cell),
                MenuOptionPriority.GoHere)
            {
                isGoto = true,
                autoTakeable = true,
                autoTakeablePriority = 10f
            };
            return false;
        }

        private static bool OrderVehicle_VehicleCanGoto_Prefix(VehiclePawn vehicle, IntVec3 gotoLoc, ref AcceptanceReport __result)
        {
            if (!VehiclePhysicsEngine.Enabled ||
                vehicle == null ||
                !vehicle.Spawned ||
                !VehiclePhysicsEngine.SupportsPhysics(vehicle))
            {
                return true;
            }

            ReadActiveModifiers(vehicle, out bool allowCollision, out _, out _, out _);
            if (!CanPhysicsVehicleTargetCell(vehicle.Map, gotoLoc, allowCollision))
            {
                __result = "CannotGoNoPath".Translate();
                return false;
            }

            __result = true;
            return false;
        }

        private static bool CanPhysicsVehicleTargetCell(Map map, IntVec3 cell, bool allowCollision)
        {
            if (map == null || !cell.InBounds(map))
            {
                return false;
            }

            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            if (terrain != null && terrain.passability == Traversability.Impassable)
            {
                return false;
            }

            Building edifice = cell.GetEdifice(map);
            if (edifice != null && edifice.def.passability == Traversability.Impassable)
            {
                return allowCollision && edifice.def.destroyable && edifice.def.useHitPoints;
            }

            return true;
        }

        private static bool ChunkSearch_QueueNewOpenRegion_Prefix(object region)
        {
            return region != null;
        }

        private static bool BeautyDrawer_ShouldShow_Prefix(ref bool __result)
        {
            if (!VehiclePhysicsEngine.Enabled || !IsAltHeld())
            {
                return true;
            }
            if (freePoseActive || multiPoseActive || IsControllingDraftedVehicle())
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static bool IsControllingDraftedVehicle()
        {
            Selector sel = Find.Selector;
            if (sel == null) return false;
            var list = sel.SelectedObjectsListForReading;
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is VehiclePawn vp && vp.Spawned && vp.Drafted && VehiclePhysicsEngine.SupportsPhysics(vp))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Suppresses extraneous FloatMenuOptionProviders when drafted physics-managed vehicle(s) right-click
        /// onto a building, wall, cover, or pawn, so right-clicking ANYWHERE enters click+drag orientation immediately
        /// instead of popping up a context menu. Undrafted vehicles and map-exit clicks retain all native menus.
        /// </summary>
        private static bool FloatMenuProvider_GetOptions_Prefix(
            FloatMenuOptionProvider __instance,
            FloatMenuContext context,
            ref IEnumerable<FloatMenuOption> __result)
        {
            if (!VehiclePhysicsEngine.Enabled ||
                __instance is FloatMenuOptionProvider_OrderVehicle ||
                context == null)
            {
                return true;
            }
            Map map = null;
            if (context.IsMultiselect)
            {
                int count = 0;
                if (context.ValidSelectedPawns != null)
                {
                    foreach (Pawn p in context.ValidSelectedPawns)
                    {
                        if (p is not VehiclePawn vp ||
                            !vp.Spawned ||
                            !vp.Drafted ||
                            !vp.CanMoveFinal ||
                            !VehiclePhysicsEngine.SupportsPhysics(vp))
                        {
                            return true;
                        }
                        if (map == null) map = vp.Map;
                        count++;
                    }
                }
                if (count == 0)
                {
                    return true;
                }
            }
            else
            {
                if (!(context.FirstSelectedPawn is VehiclePawn vehicle) ||
                    !vehicle.Spawned ||
                    !vehicle.Drafted ||
                    !vehicle.CanMoveFinal ||
                    !VehiclePhysicsEngine.SupportsPhysics(vehicle))
                {
                    return true;
                }
                map = vehicle.Map;
            }

            IntVec3 cell = context.ClickedCell;
            if (map != null && cell.InBounds(map) && map.exitMapGrid != null && map.exitMapGrid.IsExitCell(cell))
            {
                return true;
            }

            __result = Enumerable.Empty<FloatMenuOption>();
            return false;
        }

        // ==================== TURRET GIZMO RIGHT-CLICK "AIM ONLY" (仅瞄准) ====================

        private static bool CommandCooldown_GizmoOnGUI_Prefix(
            Command_Turret __instance,
            Vector2 topLeft,
            float maxWidth,
            GizmoRenderParms parms,
            ref GizmoResult __result)
        {
            if (__instance?.turret == null || __instance.vehicle == null)
            {
                return true;
            }
            // Allow right-click "Aim Only" even when out of ammo (Disabled == true) so coaxial MGs can still be aimed!
            if (!Bootstrap.CanAimEvenWithoutAmmo(__instance.turret))
            {
                return true;
            }

            Event ev = Event.current;
            if (ev != null && ev.button == 1 && (ev.type == EventType.MouseDown || ev.type == EventType.MouseUp))
            {
                Rect mainIconRect = new Rect(topLeft.x, topLeft.y, Mathf.Min(75f, maxWidth), 75f);
                if (Mouse.IsOver(mainIconRect))
                {
                    bool trigger = ev.type == EventType.MouseDown;
                    ev.Use();
                    if (trigger)
                    {
                        BeginTurretAimOnlyTargeting(__instance.vehicle, __instance.turret);
                    }
                    __result = new GizmoResult(GizmoState.Clear);
                    return false;
                }
            }
            return true;
        }

        private static bool CommandTurret_ProcessInput_Prefix(Command_Turret __instance, Event __0)
        {
            if (__0 != null && __0.button == 1 &&
                __instance?.turret != null && __instance.vehicle != null &&
                Bootstrap.CanAimEvenWithoutAmmo(__instance.turret))
            {
                BeginTurretAimOnlyTargeting(__instance.vehicle, __instance.turret);
                return false;
            }
            return true;
        }

        private static bool Command_GizmoOnGUIInt_Prefix(Command __instance, Rect butRect, GizmoRenderParms parms, ref GizmoResult __result)
        {
            if (!(__instance is Command_Turret cmd) || cmd.turret == null || cmd.vehicle == null)
            {
                return true;
            }
            if (!Bootstrap.CanAimEvenWithoutAmmo(cmd.turret))
            {
                return true;
            }

            Event ev = Event.current;
            if (ev != null && ev.button == 1 && (ev.type == EventType.MouseDown || ev.type == EventType.MouseUp))
            {
                // Restrict to the main turret icon square so right-clicking sub-gizmos (ammo/firemode) stays unaffected
                Rect mainIconRect = new Rect(butRect.x, butRect.y, Mathf.Min(butRect.width, 75f), butRect.height);
                if (Mouse.IsOver(mainIconRect))
                {
                    bool trigger = ev.type == EventType.MouseDown;
                    ev.Use();
                    if (trigger)
                    {
                        BeginTurretAimOnlyTargeting(cmd.vehicle, cmd.turret);
                    }
                    __result = new GizmoResult(GizmoState.Clear);
                    return false;
                }
            }
            return true;
        }

        private static void BeginTurretAimOnlyTargeting(VehiclePawn vehicle, VehicleTurret turret)
        {
            if (vehicle?.Map == null || turret == null) return;

            SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
            var tp = new TargetingParameters
            {
                canTargetLocations = true,
                canTargetPawns = true,
                canTargetBuildings = true,
                canTargetItems = false,
                canTargetSelf = false
            };

            Find.Targeter.BeginTargeting(
                tp,
                action: delegate (LocalTargetInfo target)
                {
                    if (!target.IsValid || vehicle.Destroyed || !vehicle.Spawned) return;
                    Bootstrap.SetManualAimOnly(turret, target);
                    Vector3 pt = target.HasThing && target.Thing != null ? target.Thing.DrawPos : target.CenterVector3;
                    FleckMaker.Static(pt, vehicle.Map, FleckDefOf.FeedbackGoto, 1f);
                    SoundDefOf.ColonistOrdered.PlayOneShotOnCamera();
                },
                highlightAction: delegate (LocalTargetInfo hovered)
                {
                    if (!hovered.IsValid || vehicle.Destroyed || !vehicle.Spawned) return;
                    Vector3 hPos = hovered.HasThing && hovered.Thing != null ? hovered.Thing.DrawPos : hovered.CenterVector3;
                    float y = Altitudes.AltitudeFor(AltitudeLayer.Blueprint) + 0.05f;
                    DrawTurretAimOverlay(turret, new Vector2(hPos.x, hPos.z), y, SimpleColor.Cyan, isHoverPreview: true);
                },
                targetValidator: _ => true,
                caster: vehicle);
        }

        private static bool CompVehicleTurrets_DevModeReloadTurret_Prefix(CompVehicleTurrets __instance, VehicleTurret turret)
        {
            if (__instance?.Vehicle == null || turret?.def == null)
            {
                return true;
            }

            VehiclePawn vehicle = __instance.Vehicle;
            int magCap = Math.Max(1, turret.def.magazineCapacity);
            if (turret.def.ammunition == null)
            {
                turret.shellCount = magCap;
                if (RefTurretReloadTicks != null) RefTurretReloadTicks(turret) = 0;
                turret.EventRegistry?[VehicleTurretEventDefOf.Reload]?.ExecuteEvents();
                return false;
            }

            ThingDef ammoDef = null;
            if (turret.loadedAmmo != null && turret.def.ammunition.Allows(turret.loadedAmmo))
            {
                ammoDef = turret.loadedAmmo;
            }
            else if (turret.savedAmmoType != null && turret.def.ammunition.Allows(turret.savedAmmoType))
            {
                ammoDef = turret.savedAmmoType;
            }
            else
            {
                ammoDef = turret.def.ammunition.AllowedThingDefs.FirstOrDefault();
            }

            if (ammoDef == null)
            {
                return true;
            }

            turret.loadedAmmo = ammoDef;
            turret.savedAmmoType = ammoDef;
            turret.shellCount = magCap;
            if (RefTurretReloadTicks != null) RefTurretReloadTicks(turret) = 0;
            turret.EventRegistry?[VehicleTurretEventDefOf.Reload]?.ExecuteEvents();

            float cargoCap = vehicle.GetStatValue(VehicleStatDefOf.CargoCapacity);
            float remainingMass = cargoCap - MassUtility.InventoryMass(vehicle);
            float itemMass = Mathf.Max(0.0001f, ammoDef.GetStatValueAbstract(StatDefOf.Mass, null));
            int magItems = Mathf.Max(1, Mathf.CeilToInt(magCap * Mathf.Max(0.01f, turret.def.chargePerAmmoCount)));
            int desiredReserve = Mathf.Clamp(magItems * 3, 1, ammoDef.stackLimit);
            int existing = vehicle.inventory?.innerContainer != null ? vehicle.inventory.innerContainer.TotalStackCountOfDef(ammoDef) : 0;
            int maxAffordable = remainingMass > 0f ? Mathf.FloorToInt(remainingMass / itemMass) : 0;
            int toAdd = Mathf.Min(Mathf.Max(0, desiredReserve - existing), maxAffordable);
            if (toAdd > 0)
            {
                Thing reserveThing = ThingMaker.MakeThing(ammoDef, null);
                reserveThing.stackCount = toAdd;
                vehicle.AddOrTransfer(reserveThing);
            }

            if (turret.def.reloadSound != null && vehicle.Map != null)
            {
                turret.def.reloadSound.PlayOneShot(new TargetInfo(vehicle.Position, vehicle.Map));
            }

            return false;
        }
    }
}
