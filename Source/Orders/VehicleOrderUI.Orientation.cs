using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleOrderUI
    {
        // ==================== RIGHT-CLICK CONTINUOUS POSE DRAG ====================

        // Only local VP menu actions can start a free pose. A VF replay on the
        // server has an authoritative cell but its clickPos is the host cursor.
        private static bool localOrientation;

        private static void StartLocalOrientation(System.Action start)
        {
            localOrientation = true;
            try { start(); }
            finally { localOrientation = false; }
        }

        private static void Orientation_Init_Postfix(VehicleOrientationController __instance, List<VehiclePawn> vehicles, IntVec3 cell, IntVec3 clickCell)
        {
            ActiveOrientation = __instance;
            freePoseActive = false;
            multiPoseActive = false;
            multiVehicles.Clear();
            if (!VehiclePhysicsEngine.Enabled || vehicles == null || vehicles.Count == 0 ||
                (MultiplayerOrders.HostAuthoritative && !localOrientation) ||
                (vehicles[0]?.Map is Map map && clickCell.InBounds(map) && map.exitMapGrid.IsExitCell(clickCell)))
            {
                return;
            }

            if (vehicles.Count == 1)
            {
                VehiclePawn vehicle = vehicles[0];
                if (vehicle == null || !vehicle.Spawned || !VehiclePhysicsEngine.CanDriveTo(vehicle, cell))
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

            bool crossesFloor = false;
            for (int i = 0; i < vehicles.Count; i++)
            {
                VehiclePawn vp = vehicles[i];
                if (vp == null || !vp.Spawned || !VehiclePhysicsEngine.SupportsPhysics(vp) || VehicleMapBridge.CrossesMap(vp))
                {
                    return;
                }
                crossesFloor |= VehicleMapBridge.CrossesFloor(vp, cell);
            }

            // Use the destination resolved on the selected floor, not a projected cursor on another band.
            Vector3 mClickPos = crossesFloor ? cell.ToVector3Shifted() : RefOrientationClickPos(__instance);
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
                if (MultiplayerOrders.Submit(v, leg, vQueue))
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
                if (!MultiplayerOrders.HiddenHere(freeLockedTarget) && !(freeLockedTarget is Pawn lp && (lp.Dead || VehicleHeadingEngine.IsFlying(lp))))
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
                if (!MultiplayerOrders.HiddenHere(freeLockedTarget) && !(freeLockedTarget is Pawn lp && (lp.Dead || VehicleHeadingEngine.IsFlying(lp))))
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

            if (MultiplayerOrders.Submit(vehicle, leg, appendQueue))
            {
                ConsumeOrderModifiers(vehicle);
                FleckDef fleck = fullSpeed ? FleckDefOf.FeedbackShoot : FleckDefOf.FeedbackGoto;
                FleckMaker.Static(new Vector3(freeOrigin.x, 0f, freeOrigin.y), map, fleck, 1f);
                SoundDefOf.ColonistOrdered.PlayOneShotOnCamera();
            }

            __instance.StopTargeting();
            return false;
        }

        private static void Orientation_StopTargeting_Postfix() => ClearSessionState();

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
                        if (t == null || t == self || t.Destroyed || !t.Spawned || MultiplayerOrders.HiddenHere(t)) continue;

                        if (t is Pawn p && !p.Dead && !VehicleHeadingEngine.IsFlying(p) && p.HostileTo(self))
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
                                 VehicleOBBCollision.IsPhysicalObstacle(b))
                        {
                            bestBuilding = b;
                        }
                    }
                }
            }

            return bestPawn ?? bestBuilding;
        }
    }
}
