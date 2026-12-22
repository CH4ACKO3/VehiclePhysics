using System;
using System.Collections.Concurrent;
using HarmonyLib;
using RimWorld;
using SmashTools;
using SmashTools.Rendering;
using UnityEngine;
using Vehicles;
using Vehicles.Rendering;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal sealed class RealtimeAffineGeometry
    {
        public bool ContoursBuilt;
        public bool HasSideStrips;
        public bool WheelFlanks;
        public bool UseSouthTopDeck;
        public float MaxSideDropCells;
        public Mesh EastContourMesh;
        public Mesh WestContourMesh;
        public Mesh RearEndContourMesh;
        public Mesh FrontEndContourMesh;
    }

    /// <summary>
    /// Integrates VehicleHeadingEngine into VehicleRenderer (including GPU RealtimeAffine25D rendering)
    /// and unifies root turret, barrel sub-graphics (TurretDrawData), and child turret pivot positioning.
    /// Zero reflection overhead on hot paths; zero pre-baked textures required in RealtimeAffine25D mode.
    /// </summary>
    internal static partial class SmoothHullRenderer
    {
        private static readonly AccessTools.FieldRef<VehicleRenderer, VehiclePawn> RefRendererVehicle =
            AccessTools.FieldRefAccess<VehicleRenderer, VehiclePawn>("vehicle");
        private static readonly AccessTools.FieldRef<VehicleRenderer, PreRenderResults> RefRendererResults =
            AccessTools.FieldRefAccess<VehicleRenderer, PreRenderResults>("results");

        private static readonly ConcurrentDictionary<VehicleDef, RealtimeAffineGeometry> AffineCache = new();

        private static Type typeTurretDrawData;
        private static AccessTools.FieldRef<object, VehicleTurret> refDrawDataTurret;
        private static AccessTools.FieldRef<object, Graphic_Turret> refDrawDataGraphic;
        private static Material depthForbiddenMat;
        private static bool triedResolveForbiddenMat;

        public static void ApplyPatches(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(VehiclePawn), nameof(VehiclePawn.DynamicDrawPhaseAt)),
                prefix: new HarmonyMethod(typeof(VehicleHeadingEngine), nameof(VehicleHeadingEngine.PrepareDraw)));

            var mParallel = AccessTools.Method(typeof(VehicleRenderer), "ParallelGetPreRenderResults",
                new[] { typeof(TransformData).MakeByRefType(), typeof(bool) });
            if (mParallel != null)
            {
                harmony.Patch(mParallel,
                    prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(ParallelGetPreRenderResults_Prefix)));
            }
            else
            {
                Log.Warning("[SmoothVehicles] Could not find VehicleRenderer.ParallelGetPreRenderResults.");
            }

            harmony.Patch(AccessTools.Method(typeof(GraphicOverlay), nameof(GraphicOverlay.DynamicDrawPhaseAt)),
                prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(UpgradeOverlay_Prefix)),
                postfix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(UpgradeOverlay_Postfix)));

            // Hook VehicleRenderer.Draw (main thread) to submit the 2-triangle GPU-sheared side-skirt quad
            var mDraw = AccessTools.Method(typeof(VehicleRenderer), "Draw");
            if (mDraw != null)
            {
                harmony.Patch(mDraw,
                    prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(VehicleRenderer_Draw_Prefix)));
            }

            // Patch BOTH DrawPosition overloads + TurretDrawData.DrawOffset so turret, barrel & roof MG stay 100% locked
            var mDrawPos2 = AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.DrawPosition),
                new[] { typeof(Rot8), typeof(float) });
            if (mDrawPos2 != null)
            {
                harmony.Patch(mDrawPos2,
                    prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(TurretDrawPosition2_Prefix)));
            }

            var mDrawPos1 = AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.DrawPosition),
                new[] { typeof(Rot8) });
            if (mDrawPos1 != null)
            {
                harmony.Patch(mDrawPos1,
                    prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(TurretDrawPosition1_Prefix)));
            }

            // Also patch TurretOffset(Rot8) because VehicleTurret.TurretLocation calls TurretOffset for root turrets!
            var mTurretOffset = AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.TurretOffset),
                new[] { typeof(Rot8) });
            if (mTurretOffset != null)
            {
                harmony.Patch(mTurretOffset,
                    prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(TurretDrawPosition1_Prefix)));
            }

            typeTurretDrawData = AccessTools.Inner(typeof(VehicleTurret), "TurretDrawData");
            if (typeTurretDrawData != null)
            {
                refDrawDataTurret = AccessTools.FieldRefAccess<VehicleTurret>(typeTurretDrawData, "turret");
                refDrawDataGraphic = AccessTools.FieldRefAccess<Graphic_Turret>(typeTurretDrawData, "graphic");
                var mSubOffset = AccessTools.Method(typeTurretDrawData, "DrawOffset",
                    new[] { typeof(Rot8), typeof(float), typeof(float) });
                if (mSubOffset != null)
                {
                    harmony.Patch(mSubOffset,
                        prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(TurretDrawData_DrawOffset_Prefix)));
                }
            }

            // Patch VehicleRoleHandler.DynamicDrawPhaseAt so visible open-top crew / passengers smoothly rotate 360 deg
            // locked to their exact hull seats instead of snapping every 45 deg!
            var mRoleDraw = AccessTools.Method(typeof(VehicleRoleHandler), nameof(VehicleRoleHandler.DynamicDrawPhaseAt),
                new[] { typeof(DrawPhase), typeof(TransformData).MakeByRefType(), typeof(bool) });
            if (mRoleDraw != null)
            {
                harmony.Patch(mRoleDraw,
                    prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(RoleHandler_DynamicDrawPhaseAt_Prefix)));
            }

            // Ground Fire altitude below vehicle hulls (burning vehicles/pawns remain on top of parent!)
            var mAttachDrawPos = AccessTools.PropertyGetter(typeof(AttachableThing), nameof(AttachableThing.DrawPos));
            if (mAttachDrawPos != null)
            {
                harmony.Patch(mAttachDrawPos,
                    postfix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(AttachableThing_DrawPos_Postfix)));
            }

            // Occlude item Forbidden-X overlay behind vehicles while keeping items selectable
            var mRenderForbidden = AccessTools.Method(typeof(OverlayDrawer), "RenderForbiddenOverlay", new[] { typeof(Thing) });
            if (mRenderForbidden != null)
            {
                harmony.Patch(mRenderForbidden,
                    prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(OverlayDrawer_RenderForbiddenOverlay_Prefix)));
            }

            // Suppress floating 2D stack count labels on unselected items tucked underneath a vehicle hull
            var mThingGui = AccessTools.Method(typeof(Thing), nameof(Thing.DrawGUIOverlay));
            if (mThingGui != null)
            {
                harmony.Patch(mThingGui,
                    prefix: new HarmonyMethod(typeof(SmoothHullRenderer), nameof(Thing_DrawGUIOverlay_Prefix)));
            }
        }

        private static bool UsesSouthDeck(VehiclePawn vehicle, HullRenderMode mode) =>
            mode == HullRenderMode.RealtimeAffine25D &&
            AffineCache.TryGetValue(vehicle.VehicleDef, out RealtimeAffineGeometry geom) &&
            geom.UseSouthTopDeck && ((Graphic)vehicle.VehicleGraphic).MatSouth != null;

        private static void UpgradeOverlay_Prefix(GraphicOverlay __instance, ref TransformData transformData,
            out TransformData? __state)
        {
            __state = null;
            VehiclePawn vehicle = __instance.Vehicle;
            if (vehicle == null || !vehicle.Spawned ||
                !vehicle.DrawTracker.overlayRenderer.ExtraOverlays.Contains(__instance))
                return;

            HullHeadingState state = VehicleHeadingEngine.GetState(vehicle);
            if (!state.Initialized || state.ActiveMode == HullRenderMode.Fixed)
                return;

            // VF shares the same transform with all renderers. Keep its own overlay animation and draw offsets.
            __state = transformData;
            if (state.ActiveMode == HullRenderMode.NearestRotate)
                transformData = new TransformData(transformData.position, new Rot8(Mathf.Clamp(state.SelectedIndex, 0, 3)),
                    transformData.rotation + state.ResidualRotation);
            else if (UsesSouthDeck(vehicle, state.ActiveMode))
                transformData = new TransformData(transformData.position, Rot8.South,
                    transformData.rotation + state.VisualHeadingSnapshot + 180f);
            else
                transformData = new TransformData(transformData.position, Rot8.North,
                    transformData.rotation + state.VisualHeadingSnapshot);
        }

        private static void UpgradeOverlay_Postfix(ref TransformData transformData, TransformData? __state)
        {
            if (__state.HasValue)
                transformData = __state.Value;
        }

        private static bool ParallelGetPreRenderResults_Prefix(
            VehicleRenderer __instance,
            ref TransformData transformData,
            bool forceDraw,
            ref PreRenderResults __result)
        {
            VehiclePawn vehicle = RefRendererVehicle(__instance);
            if (vehicle == null || !vehicle.Spawned)
            {
                return true;
            }

            HullHeadingState state = VehicleHeadingEngine.GetState(vehicle);
            HullRenderMode mode = state.ActiveMode;
            if (!state.Initialized || mode == HullRenderMode.Fixed)
            {
                return true;
            }

            Graphic_Vehicle graphic = vehicle.VehicleGraphic;
            if (graphic == null)
            {
                return true;
            }

            Material mat = null;
            Mesh mesh = null;
            float drawRotation = 0f;
            Rot8 drawOffsetRot = Rot8.North;
            float deckLiftZ = 0f;

            if (mode == HullRenderMode.TopDown360 || mode == HullRenderMode.RealtimeAffine25D)
            {
                if (UsesSouthDeck(vehicle, mode))
                {
                    mat = ((Graphic)graphic).MatSouth;
                    mesh = ((Graphic)graphic).MeshAt(Rot4.South);
                    drawRotation = state.VisualHeadingSnapshot + 180f + transformData.rotation;
                    drawOffsetRot = Rot8.South;
                }
                else
                {
                    mat = ((Graphic)graphic).MatNorth;
                    mesh = ((Graphic)graphic).MeshAt(Rot4.North);
                    drawRotation = state.VisualHeadingSnapshot + transformData.rotation;
                    drawOffsetRot = Rot8.North;
                }
            }
            else if (mode == HullRenderMode.NearestRotate)
            {
                int idx = Mathf.Clamp(state.SelectedIndex, 0, 3);
                Rot8 cardinalRot = new Rot8(idx);
                mat = graphic.MatAtFull(cardinalRot);
                mesh = graphic.MeshAtFull(cardinalRot);
                drawRotation = state.ResidualRotation + transformData.rotation;
                drawOffsetRot = cardinalRot;
            }
            else if (mode == HullRenderMode.DirectionalPack &&
                     state.PackMaterials != null &&
                     state.SelectedIndex >= 0 &&
                     state.SelectedIndex < state.PackMaterials.Length)
            {
                mat = state.PackMaterials[state.SelectedIndex];
                mesh = state.PackMesh ?? ((Graphic)graphic).MeshAt(Rot4.North);
                drawRotation = state.ResidualRotation + transformData.rotation;
                drawOffsetRot = Rot8.North;
            }
            else
            {
                return true;
            }

            if (mat == null || mesh == null)
            {
                return true;
            }

            Quaternion quat = Quaternion.AngleAxis(drawRotation, Vector3.up);
            if (graphic.data != null && graphic.data.addTopAltitudeBias)
            {
                quat *= Quaternion.Euler(Vector3.left * 2f);
            }

            Vector3 pos = transformData.position;
            AltitudeLayer? altLayer = graphic.DataRgb?.altLayerSpawned;
            if (altLayer.HasValue)
            {
                pos.y = Altitudes.AltitudeFor(altLayer.Value);
            }

            Vector3 drawOff = graphic.DrawOffsetFull(drawOffsetRot);
            if (drawOff.sqrMagnitude > 0.000001f)
            {
                pos += Quaternion.AngleAxis(drawRotation, Vector3.up) * drawOff;
            }
            pos.z += deckLiftZ;

            __result = new PreRenderResults
            {
                valid = true,
                draw = true,
                mesh = mesh,
                material = mat,
                position = pos,
                quaternion = quat
            };
            return false;
        }

        /// <summary>
        /// Draws the real-time GPU-sheared 2.5D side-skirt & road-wheel quad right underneath MatNorth
        /// at ANY continuous angle [0, 360) with zero texture seams, zero pre-baked PNGs, and native RGB camo.
        /// </summary>
        private static void VehicleRenderer_Draw_Prefix(VehicleRenderer __instance)
        {
            VehiclePawn vehicle = RefRendererVehicle(__instance);
            if (vehicle == null || !vehicle.Spawned)
            {
                return;
            }

            HullHeadingState state = VehicleHeadingEngine.GetState(vehicle);
            if (!state.Initialized)
            {
                return;
            }

            PreRenderResults res = RefRendererResults(__instance);
            if (!res.valid || !res.draw)
            {
                return;
            }

            bool needContours = state.ActiveMode == HullRenderMode.RealtimeAffine25D;
            if (!AffineCache.TryGetValue(vehicle.VehicleDef, out RealtimeAffineGeometry geom) || (needContours && !geom.ContoursBuilt))
            {
                geom = EnsureRealtimeAffineGeometryMainThread(vehicle, buildContours: needContours);
            }
            if (geom == null)
            {
                return;
            }

            if (state.ActiveMode != HullRenderMode.RealtimeAffine25D || !geom.HasSideStrips || vehicle.Flying)
            {
                return;
            }

            Graphic_Vehicle graphic = vehicle.VehicleGraphic;
            if (graphic == null)
            {
                return;
            }

            float deg = state.VisualHeadingSnapshot + (vehicle.Transform?.rotation ?? 0f);
            Vector3 center = res.position;
            float rad = deg * Mathf.Deg2Rad;
            float sinT = Mathf.Sin(rad);
            float cosT = Mathf.Cos(rad);
            float absSin = Mathf.Abs(sinT);
            float absCos = Mathf.Abs(cosT);
            float skirtY = center.y - 0.008f;

            // 2A. Contour-fitted authentic MatEast / MatWest roadwheel & track flank (zero corner spikes!)
            if (absSin >= 0.04f)
            {
                float uEdge = Mathf.Clamp01((absSin - 0.04f) / 0.22f);
                float edgeTaper = uEdge * uEdge * (3f - 2f * uEdge);
                float drop = geom.MaxSideDropCells * (geom.WheelFlanks ? Mathf.Sqrt(absSin) * edgeTaper : edgeTaper);
                if (drop >= 0.02f)
                {
                    Mesh flankMesh = sinT > 0f ? geom.EastContourMesh : geom.WestContourMesh;
                    Material flankMat = sinT > 0f ? ((Graphic)graphic).MatEast : ((Graphic)graphic).MatWest;
                    if (flankMesh != null && flankMat != null)
                    {
                        DrawContourExtrusionMesh(flankMesh, flankMat, center, skirtY, sinT, cosT, drop, geom.WheelFlanks);
                    }
                }
            }

            // 2B. Contour-fitted Rear / Front vertical thickness end-cap (solid 3D hull at 0 deg / 180 deg too!)
            if (absCos >= 0.05f)
            {
                float uEnd = Mathf.Clamp01((absCos - 0.05f) / 0.22f);
                float endTaper = uEnd * uEnd * (3f - 2f * uEnd);
                float endY = skirtY - 0.001f;

                if (cosT > 0f && geom.RearEndContourMesh != null)
                {
                    Material rearMat = ((Graphic)graphic).MatNorth;
                    float rearDrop = geom.MaxSideDropCells * 0.65f * endTaper;
                    if (rearMat != null && rearDrop >= 0.02f)
                    {
                        DrawContourExtrusionMesh(geom.RearEndContourMesh, rearMat, center, endY, sinT, cosT, rearDrop);
                    }
                }
                else if (cosT < 0f && geom.FrontEndContourMesh != null)
                {
                    Material frontMat = ((Graphic)graphic).MatSouth;
                    float frontDrop = geom.MaxSideDropCells * 0.42f * endTaper;
                    if (frontMat != null && frontDrop >= 0.02f)
                    {
                        DrawContourExtrusionMesh(geom.FrontEndContourMesh, frontMat, center, endY, sinT, cosT, frontDrop);
                    }
                }
            }
        }

        /// <summary>
        /// Single non-singular 4x4 GPU projection matrix mapping static contour-mesh local (lx, ly, lz) ->
        /// rotated world XZ plus pure world-South vertical extrusion (0, 0, ly * drop). Zero allocations!
        /// </summary>
        private static void DrawContourExtrusionMesh(
            Mesh mesh, Material mat, Vector3 center, float y, float sinT, float cosT, float drop, bool wheels = false)
        {
            Matrix4x4 m = Matrix4x4.identity;
            m.SetColumn(0, new Vector4(cosT, 0f, -sinT, 0f));       // local X rotated clockwise by deg
            // Keep wheel hubs on their axles through a turn.
            m.SetColumn(1, wheels
                ? new Vector4(-cosT * sinT * drop, 0.0001f, sinT * sinT * drop, 0f)
                : new Vector4(0f, 0.0001f, drop, 0f));
            m.SetColumn(2, new Vector4(sinT, 0f, cosT, 0f));        // local Z rotated clockwise by deg
            m.SetColumn(3, new Vector4(center.x, y, center.z, 1f)); // hull center
            Graphics.DrawMesh(mesh, m, mat, 0);
        }

        private static bool TryGetSmoothRootOffset(VehicleTurret turret, out Vector2 smoothOffset, bool render = true)
        {
            smoothOffset = Vector2.zero;
            // TurretLocation also runs during simulation, independently of the last rendered frame.
            if (MultiplayerOrders.Active && !MultiplayerOrders.Interface) return false;
            if (turret == null || turret.attachedTo != null || turret.vehicle == null || !turret.vehicle.Spawned)
            {
                return false;
            }
            HullHeadingState state = VehicleHeadingEngine.GetState(turret.vehicle);
            HullRenderMode mode = state.ActiveMode;
            if (!state.Initialized || mode == HullRenderMode.Fixed)
            {
                return false;
            }
            smoothOffset = ComputeSmoothTurretOffset(turret, state, mode,
                render ? state.VisualHeadingSnapshot : state.VisualHeading);
            return true;
        }

        private static bool TurretDrawPosition2_Prefix(
            VehicleTurret __instance,
            Rot8 rot,
            float rotation,
            ref Vector3 __result)
        {
            if (!TryGetSmoothRootOffset(__instance, out Vector2 offset))
            {
                return true;
            }

            Graphic_Turret graphic = __instance.Graphic;
            Vector3 gOff = graphic != null ? ((Graphic)graphic).DrawOffset(Rot4.North) : Vector3.zero;
            Vector2 worldXZ = new Vector2(gOff.x + offset.x, gOff.z + offset.y);
            if (Mathf.Abs(rotation) > 0.0001f)
            {
                worldXZ = worldXZ.RotatePointClockwise(rotation);
            }

            __result = new Vector3(worldXZ.x, gOff.y + __instance.DrawLayerOffset, worldXZ.y);
            return false;
        }

        private static bool TurretDrawPosition1_Prefix(
            VehicleTurret __instance,
            Rot8 rot,
            ref Vector3 __result)
        {
            if (!TryGetSmoothRootOffset(__instance, out Vector2 offset, render: false))
            {
                return true;
            }

            Graphic_Turret graphic = __instance.Graphic;
            Vector3 gOff = graphic != null ? ((Graphic)graphic).DrawOffset(Rot4.North) : Vector3.zero;
            Vector2 worldXZ = new Vector2(gOff.x + offset.x, gOff.z + offset.y);
            float hullTransformRot = __instance.vehicle.Transform?.rotation ?? 0f;
            if (Mathf.Abs(hullTransformRot) > 0.0001f)
            {
                worldXZ = worldXZ.RotatePointClockwise(hullTransformRot);
            }

            __result = new Vector3(worldXZ.x, gOff.y + __instance.DrawLayerOffset, worldXZ.y);
            return false;
        }

        private static bool TurretDrawData_DrawOffset_Prefix(
            object __instance,
            Rot8 rot,
            float parentRotation,
            float rotation,
            ref Vector3 __result)
        {
            if (refDrawDataTurret == null || refDrawDataGraphic == null)
            {
                return true;
            }
            VehicleTurret turret = refDrawDataTurret(__instance);
            if (!TryGetSmoothRootOffset(turret, out Vector2 smoothOffset))
            {
                return true;
            }

            Graphic_Turret subGraphic = refDrawDataGraphic(__instance);
            Vector3 gOff = subGraphic != null ? ((Graphic)subGraphic).DrawOffset(Rot4.North) : Vector3.zero;
            Vector2 rotatedGraphicOff = new Vector2(gOff.x, gOff.z).RotatePointClockwise(parentRotation);
            Vector2 total = new Vector2(rotatedGraphicOff.x + smoothOffset.x, rotatedGraphicOff.y + smoothOffset.y);
            if (Mathf.Abs(rotation) > 0.0001f)
            {
                total = total.RotatePointClockwise(rotation);
            }

            __result = new Vector3(total.x, gOff.y + turret.DrawLayerOffset, total.y);
            return false;
        }

        internal static Vector2 ComputeSmoothTurretOffset(
            VehicleTurret turret,
            HullHeadingState state,
            HullRenderMode mode,
            float visualHeading)
        {
            var rp = turret.renderProperties;
            if (rp == null)
            {
                return Vector2.zero;
            }

            if (mode == HullRenderMode.TopDown360 || mode == HullRenderMode.RealtimeAffine25D || mode == HullRenderMode.DirectionalPack)
            {
                if (mode == HullRenderMode.DirectionalPack &&
                    state.Pack?.TurretOffsets != null &&
                    state.SelectedIndex >= 0 &&
                    state.SelectedIndex < state.Pack.TurretOffsets.Length)
                {
                    return state.Pack.TurretOffsets[state.SelectedIndex].RotatePointClockwise(state.ResidualRotation);
                }

                Vector2 baseRotated;
                if (mode == HullRenderMode.RealtimeAffine25D &&
                    turret.vehicle?.VehicleDef != null &&
                    AffineCache.TryGetValue(turret.vehicle.VehicleDef, out RealtimeAffineGeometry geom) &&
                    geom.UseSouthTopDeck)
                {
                    baseRotated = rp.OffsetFor(Rot8.South).RotatePointClockwise(visualHeading - 180f);
                    return baseRotated;
                }

                baseRotated = rp.OffsetFor(Rot8.North).RotatePointClockwise(visualHeading);
                if (mode == HullRenderMode.DirectionalPack)
                {
                    float sinV = Mathf.Sin(visualHeading * Mathf.Deg2Rad);
                    baseRotated.y += 0.14f * sinV * sinV;
                }
                return baseRotated;
            }

            // NearestRotate fallback
            float rad = visualHeading * Mathf.Deg2Rad;
            float c = Mathf.Cos(rad);
            float s = Mathf.Sin(rad);
            float wN = c > 0f ? c * c : 0f;
            float wS = c < 0f ? c * c : 0f;
            float wE = s > 0f ? s * s : 0f;
            float wW = s < 0f ? s * s : 0f;

            Vector2 oN = rp.OffsetFor(Rot8.North);
            Vector2 oE = rp.OffsetFor(Rot8.East);
            Vector2 oS = rp.OffsetFor(Rot8.South);
            Vector2 oW = rp.OffsetFor(Rot8.West);

            return oN * wN + oE * wE + oS * wS + oW * wW;
        }
        private static bool RoleHandler_DynamicDrawPhaseAt_Prefix(
            VehicleRoleHandler __instance,
            DrawPhase phase,
            ref TransformData transformData,
            bool forceDraw)
        {
            VehiclePawn vehicle = __instance?.vehicle;
            if (vehicle == null || !vehicle.Spawned || __instance.role?.PawnRenderer == null || __instance.thingOwner == null || __instance.thingOwner.Count == 0)
            {
                return true;
            }

            HullHeadingState state = VehicleHeadingEngine.GetState(vehicle);
            if (!state.Initialized || (state.ActiveMode != HullRenderMode.TopDown360 && state.ActiveMode != HullRenderMode.RealtimeAffine25D))
            {
                return true;
            }

            float deg = VehicleHeadingEngine.ClampAngle360(state.VisualHeadingSnapshot + transformData.rotation);
            Vehicles.PawnOverlayRenderer overlay = __instance.role.PawnRenderer;

            // Sample North-up canonical local seat offset & altitude, then rotate smoothly by continuous 360-deg hull heading!
            Vector3 northOff = overlay.DrawOffsetFor(Rot8.North);
            Vector3 rotatedOff = new Vector3(northOff.x, 0f, northOff.z).RotatedBy(deg);
            rotatedOff.y = northOff.y;

            Vector3 seatPos = transformData.position + rotatedOff;

            Rot4 pawnRot = overlay.RotFor(Rot8.FromAngle(deg));
            var list = __instance.thingOwner.InnerListForReading;
            for (int i = 0; i < list.Count; i++)
            {
                Pawn p = list[i];
                if (p != null && !p.Destroyed)
                {
                    p.Drawer.renderer.DynamicDrawPhaseAt(phase, seatPos, pawnRot, neverAimWeapon: false);
                }
            }
            return false;
        }

        private static void AttachableThing_DrawPos_Postfix(AttachableThing __instance, ref Vector3 __result)
        {
            // Keep ground fires strictly below vehicle hulls (7.317), while fires attached to burning vehicles/pawns stay on top!
            if (__instance is Fire fire && fire.parent == null && fire.Spawned)
            {
                __result.y = Altitudes.AltitudeFor(AltitudeLayer.ItemImportant) + 0.08f;
            }
        }

        // Both overlay hooks run once per visible item. Share the footprint cache's
        // frame boundary so an empty map only needs one vehicle lookup.
        private static int overlayFrame = -1, overlayMap = -1;
        private static bool hasVehicles;
        private static bool HasVehicleOverlays(Map map)
        {
            int frame = RealTime.frameCount;
            if (overlayFrame != frame || overlayMap != map.uniqueID)
            {
                overlayFrame = frame;
                overlayMap = map.uniqueID;
                hasVehicles = VehiclePhysicsEngine.VehiclesOn(map).Count != 0;
            }
            return hasVehicles;
        }

        private static bool OverlayDrawer_RenderForbiddenOverlay_Prefix(Thing t)
        {
            if (t == null || !t.Spawned || t.Map == null || t.def?.category != ThingCategory.Item ||
                !HasVehicleOverlays(t.Map))
            {
                return true;
            }
            if (Find.Selector != null && Find.Selector.IsSelected(t))
            {
                return true;
            }
            Vector3 dp = t.DrawPos;
            if (!VehiclePhysicsEngine.IsPointCoveredByAnyVehicle(t.Map, dp.x, dp.z, padding: 0.20f))
            {
                return true;
            }

            if (!triedResolveForbiddenMat)
            {
                triedResolveForbiddenMat = true;
                try
                {
                    Material srcMat = AccessTools.Field(typeof(OverlayDrawer), "ForbiddenMat")?.GetValue(null) as Material;
                    Texture tex = srcMat != null ? srcMat.mainTexture : ContentFinder<Texture2D>.Get("Things/Special/ForbiddenOverlay", false);
                    if (tex != null)
                    {
                        depthForbiddenMat = new Material(ShaderDatabase.Transparent)
                        {
                            mainTexture = tex,
                            color = srcMat != null ? srcMat.color : Color.white
                        };
                    }
                }
                catch { }
            }

            if (depthForbiddenMat == null)
            {
                return false;
            }

            Vector3 drawPos = dp;
            drawPos.y = dp.y + 0.04f; // ~6.625, strictly below vehicle hulls (7.317) and depth-tested!
            drawPos.z -= (t.RotatedSize.z == 1 ? 0.3f : t.RotatedSize.z * 0.3f);
            Graphics.DrawMesh(MeshPool.plane05, Matrix4x4.TRS(drawPos, Quaternion.identity, Vector3.one), depthForbiddenMat, 0);
            return false;
        }

        private static bool Thing_DrawGUIOverlay_Prefix(Thing __instance)
        {
            if (__instance == null || !__instance.Spawned || __instance.Map == null || __instance.def?.category != ThingCategory.Item ||
                !HasVehicleOverlays(__instance.Map))
            {
                return true;
            }
            if (Find.Selector != null && Find.Selector.IsSelected(__instance))
            {
                return true;
            }
            Vector3 dp = __instance.DrawPos;
            return !VehiclePhysicsEngine.IsPointCoveredByAnyVehicle(__instance.Map, dp.x, dp.z, padding: 0.12f);
        }
    }
}
