using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleOrderUI
    {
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
                profile.DriveType, startAnchor, startHead, center, hasExplicitHeading, headingDeg, fullSpeed, allowCollision ? null : vehicle);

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

        private static void PatherDraw_Postfix(VehiclePawn ___vehicle)
        {
            if (!VehiclePhysicsEngine.Enabled || ___vehicle == null) return;
            VehiclePawn vehicle = ___vehicle;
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
            for (int i = body.Route.Index; i < body.Route.Count; i++)
            {
                Vector2 wp = body.Route[i];
                GenDraw.DrawLineBetween(new Vector3(prev.x, routeY, prev.y), new Vector3(wp.x, routeY, wp.y), curCol, 0.12f);
                prev = wp;
            }

            if (MultiplayerOrders.Replica && (body.Route.Count == 0 || body.RemoteRouteTruncated)) return;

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
                if (finalLeg.TargetThing != null && !finalLeg.TargetThing.Destroyed && finalLeg.TargetThing.Spawned && finalLeg.TargetThing.Map == vehicle.Map &&
                    !MultiplayerOrders.HiddenHere(finalLeg.TargetThing))
                {
                    Vector3 tp = finalLeg.TargetThing.DrawPos;
                    DrawTargetLockMarker(new Vector2(tp.x, tp.z), overlayY + 0.02f, SimpleColor.Red, 0.78f);
                }
            }
        }
    }
}
