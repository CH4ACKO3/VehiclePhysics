using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
    internal static class SmoothHullRenderer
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

        /// <summary>
        /// Inspects the vehicle's top-down &amp; side textures once on the main thread to build contour-fitted
        /// 2.5D side-skirt (real roadwheels/tracks from MatEast/MatWest) &amp; front/rear end-cap meshes, plus a
        /// soft-feathered ground shadow. Every vertex sits strictly inside the curved/beveled hull silhouette
        /// so diagonal angles never poke out corner spikes while keeping authentic RimWorld vehicle tracks.
        /// </summary>
        public static RealtimeAffineGeometry EnsureRealtimeAffineGeometryMainThread(VehiclePawn vehicle, bool buildContours = true)
        {
            if (vehicle?.VehicleDef == null || vehicle.VehicleGraphic == null)
            {
                return null;
            }

            VehicleDef def = vehicle.VehicleDef;
            if (AffineCache.TryGetValue(def, out RealtimeAffineGeometry cached))
            {
                if (!buildContours || cached.ContoursBuilt)
                {
                    return cached;
                }
            }

            Graphic_Vehicle graphic = vehicle.VehicleGraphic;
            Vector2 drawSize = ((Graphic)graphic).drawSize;
            float drawW = Mathf.Max(drawSize.x, 0.5f);
            float drawH = Mathf.Max(drawSize.y, 0.5f);

            Material matN = ((Graphic)graphic).MatNorth;
            Material matE = ((Graphic)graphic).MatEast;
            Material matW = ((Graphic)graphic).MatWest;
            Material matS = ((Graphic)graphic).MatSouth;
            bool hasDistinctSide = matE != null && !ReferenceEquals(matE, matN);
            bool hasDistinctSouth = matS != null && !ReferenceEquals(matS, matN);

            bool useSouthDeck = hasDistinctSouth;
            Texture2D deckTex = useSouthDeck ? graphic.TexAt(Rot8.South) : graphic.TexAt(Rot8.North);
            const int sampleGrid = 128;

            var geom = cached ?? new RealtimeAffineGeometry
            {
                HasSideStrips = false,
                UseSouthTopDeck = useSouthDeck,
                MaxSideDropCells = 0f
            };
            geom.UseSouthTopDeck = useSouthDeck;

            if (!buildContours)
            {
                AffineCache[def] = geom;
                return geom;
            }

            Color32[] deckPx = ReadTexturePixels32(deckTex, sampleGrid);

            if (buildContours)
            {
                geom.ContoursBuilt = true;
                Color32[] northPx = useSouthDeck ? ReadTexturePixels32(graphic.TexAt(Rot8.North), sampleGrid) : deckPx;
                bool gotNorthUv = SampleAlphaBoundsFromPixels(northPx, sampleGrid, out float nu0, out float nv0, out float nu1, out float nv1, out _, useMedianX: true, useFlankY: true);
                float su0 = 0.25f, sv0 = 0.05f, su1 = 0.75f, sv1 = 0.95f;
                bool gotSouthUv = useSouthDeck && SampleAlphaBoundsFromPixels(deckPx, sampleGrid, out su0, out sv0, out su1, out sv1, out _, useMedianX: true, useFlankY: true);

                float leftW, rightW, rearL, frontL;
                if (useSouthDeck && gotSouthUv)
                {
                    leftW = (0.5f - su1) * drawW;
                    rightW = (0.5f - su0) * drawW;
                    rearL = (0.5f - sv1) * drawH;
                    frontL = (0.5f - sv0) * drawH;
                }
                else if (gotNorthUv)
                {
                    leftW = (nu0 - 0.5f) * drawW;
                    rightW = (nu1 - 0.5f) * drawW;
                    rearL = (nv0 - 0.5f) * drawH;
                    frontL = (nv1 - 0.5f) * drawH;
                }
                else
                {
                    leftW = -Mathf.Min(def.Size.x * 0.485f, drawW * 0.48f);
                    rightW = Mathf.Min(def.Size.x * 0.485f, drawW * 0.48f);
                    rearL = -Mathf.Min(def.Size.z * 0.49f, drawH * 0.49f);
                    frontL = Mathf.Min(def.Size.z * 0.49f, drawH * 0.49f);
                }

                float halfW = Mathf.Max(0.25f, (rightW - leftW) * 0.5f);
                float insetW = Mathf.Max(0.10f, halfW * 0.11f);
                float insetL = Mathf.Max(0.06f, (frontL - rearL) * 0.045f);

                if (hasDistinctSide)
                {
                    Texture2D eastTex = graphic.TexAt(Rot8.East);
                    Color32[] eastPx = ReadTexturePixels32(eastTex, sampleGrid);
                    bool gotEast = SampleAlphaBoundsFromPixels(eastPx, sampleGrid, out float eu0, out float ev0, out float eu1, out float ev1,
                        out float detectedEastSeamFrac, useMedianX: false, useFlankY: false, useBottomBandX: true);
                    if (!gotEast)
                    {
                        float halfL = (frontL - rearL) * 0.5f;
                        eu0 = Mathf.Clamp01(0.5f - halfL / drawW);
                        eu1 = Mathf.Clamp01(0.5f + halfL / drawW);
                        ev0 = Mathf.Clamp01(0.5f - (halfW * 1.12f) / drawH);
                        ev1 = Mathf.Clamp01(0.5f + (halfW * 1.04f) / drawH);
                        detectedEastSeamFrac = 0.12f;
                    }

                    bool eastLandscapeOnPortrait = eastTex != null && eastTex.width > eastTex.height && drawH > drawW;
                    float eastDrawW = eastLandscapeOnPortrait ? drawH : drawW;
                    float eastDrawH = eastLandscapeOnPortrait ? drawW : drawH;
                    if (!eastLandscapeOnPortrait)
                    {
                        Mesh eastMesh = ((Graphic)graphic).MeshAt(Rot4.East);
                        if (eastMesh != null && eastMesh.bounds.size.x > 0.25f && eastMesh.bounds.size.z > 0.25f)
                        {
                            eastDrawW = eastMesh.bounds.size.x;
                            eastDrawH = eastMesh.bounds.size.z;
                        }
                    }

                    float trackRearL = Mathf.Min(-0.1f, rearL + insetL);
                    float trackFrontL = Mathf.Max(0.1f, frontL - insetL);
                    if (gotEast)
                    {
                        float eastRearL = (eu0 - 0.5f) * eastDrawW;
                        float eastFrontL = (eu1 - 0.5f) * eastDrawW;
                        if (eastFrontL - eastRearL > 0.4f)
                        {
                            trackRearL = Mathf.Clamp(eastRearL, rearL + insetL * 0.6f, -0.1f);
                            trackFrontL = Mathf.Clamp(eastFrontL, 0.1f, frontL - insetL * 0.6f);
                        }
                    }

                    float eastHeightUv = Mathf.Max(0.05f, ev1 - ev0);
                    float eastHeightCells = eastHeightUv * eastDrawH;
                    float northWidthCells = halfW * 2f;
                    float excessFrac = eastHeightCells > 0.1f
                        ? Mathf.Clamp01((eastHeightCells - northWidthCells) / eastHeightCells)
                        : 0f;

                    float sideFrac = Mathf.Clamp(Mathf.Max(detectedEastSeamFrac, excessFrac * 0.90f), 0.085f, 0.175f);
                    float stripUvH = eastHeightUv * sideFrac;
                    float stripTopV = Mathf.Clamp01(ev0 + stripUvH);

                    float maxDrop = Mathf.Clamp(
                        stripUvH * eastDrawH,
                        northWidthCells * 0.085f,
                        northWidthCells * 0.165f);
                    geom.MaxSideDropCells = maxDrop;

                    // Sample exact curved/beveled hull silhouette contours directly from cached deckPx (zero extra GPU readback!)
                    SampleHullContoursFromPixels(deckPx, sampleGrid, useSouthDeck, drawW, drawH, leftW, rightW, rearL, frontL,
                        out float[] rowLeftX, out float[] rowRightX, out float[] colRearZ, out float[] colFrontZ);

                    geom.EastContourMesh = BuildContourFlankMesh(
                        isEast: true, trackRearL, trackFrontL, drawH, insetW, rightW, rowRightX,
                        eu0, eu1, ev0, stripTopV);

                    bool westFlipped = ((Graphic)graphic).WestFlipped || ReferenceEquals(matW, matE);
                    if (westFlipped)
                    {
                        geom.WestContourMesh = BuildContourFlankMesh(
                            isEast: false, trackRearL, trackFrontL, drawH, insetW, leftW, rowLeftX,
                            eu1, eu0, ev0, stripTopV);
                    }
                    else
                    {
                        Color32[] westPx = ReadTexturePixels32(graphic.TexAt(Rot8.West), sampleGrid);
                        bool gotWest = SampleAlphaBoundsFromPixels(westPx, sampleGrid, out float wu0, out float wv0, out float wu1, out float wv1,
                            out float detectedWestSeamFrac, useMedianX: false, useFlankY: false, useBottomBandX: true);
                        if (!gotWest)
                        {
                            wu0 = eu0; wu1 = eu1; wv0 = ev0; wv1 = ev1;
                            detectedWestSeamFrac = detectedEastSeamFrac;
                        }
                        float westHeightUv = Mathf.Max(0.05f, wv1 - wv0);
                        float westSideFrac = Mathf.Clamp(Mathf.Max(detectedWestSeamFrac, excessFrac * 0.90f), 0.085f, 0.175f);
                        float westTopV = Mathf.Clamp01(wv0 + westHeightUv * westSideFrac);
                        geom.WestContourMesh = BuildContourFlankMesh(
                            isEast: false, trackRearL, trackFrontL, drawH, insetW, leftW, rowLeftX,
                            wu0, wu1, wv0, westTopV);
                    }

                    // Contour-fitted Rear & Front vertical end-caps (follow the exact beveled nose/transom curve!)
                    if (matN != null && gotNorthUv)
                    {
                        float nHeightUv = Mathf.Max(0.05f, nv1 - nv0);
                        float rearBandTopV = Mathf.Clamp01(nv0 + nHeightUv * 0.080f);
                        geom.RearEndContourMesh = BuildContourEndCapMesh(
                            isRear: true, leftW + insetW, rightW - insetW, drawW, insetL, rearL, colRearZ,
                            nu0, nu1, nv0, rearBandTopV);
                    }
                    if (matS != null && gotSouthUv)
                    {
                        float sHeightUv = Mathf.Max(0.05f, sv1 - sv0);
                        float frontBandTopV = Mathf.Clamp01(sv0 + sHeightUv * 0.050f);
                        geom.FrontEndContourMesh = BuildContourEndCapMesh(
                            isRear: false, leftW + insetW, rightW - insetW, drawW, insetL, frontL, colFrontZ,
                            su0, su1, sv0, frontBandTopV);
                    }

                    geom.HasSideStrips = geom.EastContourMesh != null && geom.WestContourMesh != null;
                    Log.Message($"[SmoothVehicles] ContourAffine25D ready for {def.defName}: deck={(useSouthDeck ? "South" : "North")}, trackSpan=({trackRearL:F2}..{trackFrontL:F2}), sideFrac={sideFrac:F3}, sideDrop={maxDrop:F2}c");
                }
            }

            AffineCache[def] = geom;
            return geom;
        }

        private static Color32[] ReadTexturePixels32(Texture2D tex, int sz)
        {
            if (tex == null) return null;
            RenderTexture prev = RenderTexture.active;
            RenderTexture rt = RenderTexture.GetTemporary(sz, sz, 0, RenderTextureFormat.ARGB32);
            Texture2D tmp = null;
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                tmp = new Texture2D(sz, sz, TextureFormat.RGBA32, false);
                tmp.ReadPixels(new Rect(0, 0, sz, sz), 0, 0);
                return tmp.GetPixels32();
            }
            catch
            {
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                if (tmp != null) UnityEngine.Object.Destroy(tmp);
            }
        }

        /// <summary>
        /// Samples exact opaque silhouette left/right X per longitudinal Z row and rear/front Z per lateral X column
        /// in North-up vehicle-local coordinates, so contour-fitted side skirts and end caps hug beveled/rounded hulls
        /// cleanly without ever protruding corner spikes!
        /// </summary>
        private static void SampleHullContoursFromPixels(
            Color32[] px,
            int sz,
            bool useSouthDeck,
            float drawW,
            float drawH,
            float fallbackLeftW,
            float fallbackRightW,
            float fallbackRearL,
            float fallbackFrontL,
            out float[] rowLeftX,
            out float[] rowRightX,
            out float[] colRearZ,
            out float[] colFrontZ)
        {
            rowLeftX = new float[sz];
            rowRightX = new float[sz];
            colRearZ = new float[sz];
            colFrontZ = new float[sz];
            for (int i = 0; i < sz; i++)
            {
                rowLeftX[i] = float.NaN;
                rowRightX[i] = float.NaN;
                colRearZ[i] = float.NaN;
                colFrontZ[i] = float.NaN;
            }
            if (px == null || px.Length < sz * sz)
            {
                for (int i = 0; i < sz; i++)
                {
                    rowLeftX[i] = fallbackLeftW;
                    rowRightX[i] = fallbackRightW;
                    colRearZ[i] = fallbackRearL;
                    colFrontZ[i] = fallbackFrontL;
                }
                return;
            }

            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                int zIdx = useSouthDeck ? (sz - 1 - y) : y;
                float localZ = useSouthDeck ? (0.5f - v) * drawH : (v - 0.5f) * drawH;
                int row = y * sz;
                for (int x = 0; x < sz; x++)
                {
                    if (px[row + x].a < 32) continue;
                    float u = (x + 0.5f) / sz;
                    int xIdx = useSouthDeck ? (sz - 1 - x) : x;
                    float localX = useSouthDeck ? (0.5f - u) * drawW : (u - 0.5f) * drawW;

                    if (float.IsNaN(rowLeftX[zIdx]) || localX < rowLeftX[zIdx]) rowLeftX[zIdx] = localX;
                    if (float.IsNaN(rowRightX[zIdx]) || localX > rowRightX[zIdx]) rowRightX[zIdx] = localX;
                    if (float.IsNaN(colRearZ[xIdx]) || localZ < colRearZ[xIdx]) colRearZ[xIdx] = localZ;
                    if (float.IsNaN(colFrontZ[xIdx]) || localZ > colFrontZ[xIdx]) colFrontZ[xIdx] = localZ;
                }
            }
        }

        private static float LookupContour(float[] arr, float localCoord, float spanCells, float fallback)
        {
            if (arr == null || arr.Length == 0 || spanCells <= 0.1f) return fallback;
            float norm = Mathf.Clamp01(localCoord / spanCells + 0.5f);
            int c = Mathf.Clamp(Mathf.RoundToInt(norm * (arr.Length - 1)), 0, arr.Length - 1);
            // Fixed 5-sample median around index (zero-alloc, no unsafe) to ignore stubs & alpha notches
            float s0 = 0f, s1 = 0f, s2 = 0f, s3 = 0f, s4 = 0f;
            int cnt = 0;
            for (int d = -2; d <= 2; d++)
            {
                int idx = Mathf.Clamp(c + d, 0, arr.Length - 1);
                float val = arr[idx];
                if (!float.IsNaN(val))
                {
                    switch (cnt)
                    {
                        case 0: s0 = val; break;
                        case 1: s1 = val; break;
                        case 2: s2 = val; break;
                        case 3: s3 = val; break;
                        default: s4 = val; break;
                    }
                    cnt++;
                }
            }
            if (cnt == 0) return fallback;
            if (cnt == 1) return s0;
            if (cnt == 2) return (s0 + s1) * 0.5f;
            if (s0 > s1) { float t = s0; s0 = s1; s1 = t; }
            if (cnt >= 4 && s2 > s3) { float t = s2; s2 = s3; s3 = t; }
            if (s0 > s2) { float t = s0; s0 = s2; s2 = t; }
            if (cnt == 3) return s1 < s2 ? s1 : s2;
            if (cnt == 4)
            {
                if (s1 > s3) { float t = s1; s1 = s3; s3 = t; }
                return (s1 + s2) * 0.5f;
            }
            // Median of 5 without allocations
            if (s1 > s4) { float t = s1; s1 = s4; s4 = t; }
            if (s1 > s3) { float t = s1; s1 = s3; s3 = t; }
            if (s1 > s2) { float t = s1; s1 = s2; s2 = t; }
            return s2;
        }

        private static float ComputeSpanMedian(float[] arr, int count)
        {
            float[] copy = new float[count];
            Array.Copy(arr, copy, count);
            Array.Sort(copy, 0, count);
            return copy[count >> 1];
        }

        private static Mesh BuildContourFlankMesh(
            bool isEast,
            float trackRearL,
            float trackFrontL,
            float drawH,
            float insetW,
            float medianEdgeX,
            float[] rowEdgeX,
            float uStart,
            float uEnd,
            float vBot,
            float vTop)
        {
            const int segs = 10;
            int n = segs + 1;
            Vector3[] verts = new Vector3[n * 2];
            Vector2[] uvs = new Vector2[n * 2];
            int[] tris = new int[segs * 6];

            float[] rawXs = new float[n];
            for (int s = 0; s < n; s++)
            {
                float t = s / (float)segs;
                float lz = isEast ? Mathf.Lerp(trackRearL, trackFrontL, t) : Mathf.Lerp(trackFrontL, trackRearL, t);
                rawXs[s] = LookupContour(rowEdgeX, lz, drawH, medianEdgeX);
            }
            float spanMedianX = ComputeSpanMedian(rawXs, n);
            float clampEdgeX = isEast ? Mathf.Min(medianEdgeX, spanMedianX) : Mathf.Max(medianEdgeX, spanMedianX);

            for (int s = 0; s < n; s++)
            {
                float t = s / (float)segs;
                // East runs Rear -> Front (left-to-right when sinT > 0); West runs Front -> Rear (left-to-right when sinT < 0)
                float lz = isEast ? Mathf.Lerp(trackRearL, trackFrontL, t) : Mathf.Lerp(trackFrontL, trackRearL, t);
                float rawX = isEast ? Mathf.Min(rawXs[s], clampEdgeX) : Mathf.Max(rawXs[s], clampEdgeX);
                float lx = isEast ? Mathf.Max(0.05f, rawX - insetW) : Mathf.Min(-0.05f, rawX + insetW);

                // Smoothly taper vertical track height at very front/rear ends (matches angled tank idler/sprocket & eliminates corner spikes!)
                float tipDist = Mathf.Min(t, 1f - t);
                float tipProfile = Mathf.Lerp(0.58f, 1.0f, Mathf.Clamp01(tipDist / 0.18f));
                float u = Mathf.Lerp(uStart, uEnd, t);

                // Local Y encodes world -Z drop: +0.08 tucks top slightly North under opaque deck; -tipProfile drops bottom South!
                verts[s * 2] = new Vector3(lx, -tipProfile, lz);     // bottom of track/wheel
                verts[s * 2 + 1] = new Vector3(lx, 0.08f, lz);       // top of skirt tucked under hull outline
                uvs[s * 2] = new Vector2(u, vBot);
                uvs[s * 2 + 1] = new Vector2(u, vTop);
            }

            for (int s = 0; s < segs; s++)
            {
                int b0 = s * 2;
                int t0 = b0 + 1;
                int b1 = (s + 1) * 2;
                int t1 = b1 + 1;
                int ti = s * 6;
                tris[ti] = b0;
                tris[ti + 1] = t0;
                tris[ti + 2] = t1;
                tris[ti + 3] = b0;
                tris[ti + 4] = t1;
                tris[ti + 5] = b1;
            }

            Mesh mesh = new Mesh
            {
                name = isEast ? "SmoothVehicle_EastContourSkirt" : "SmoothVehicle_WestContourSkirt",
                vertices = verts,
                uv = uvs,
                triangles = tris
            };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildContourEndCapMesh(
            bool isRear,
            float leftX,
            float rightX,
            float drawW,
            float insetL,
            float medianEdgeZ,
            float[] colEdgeZ,
            float uStart,
            float uEnd,
            float vBot,
            float vTop)
        {
            const int segs = 8;
            int n = segs + 1;
            Vector3[] verts = new Vector3[n * 2];
            Vector2[] uvs = new Vector2[n * 2];
            int[] tris = new int[segs * 6];

            float[] rawZs = new float[n];
            for (int s = 0; s < n; s++)
            {
                float t = s / (float)segs;
                float lx = isRear ? Mathf.Lerp(leftX, rightX, t) : Mathf.Lerp(rightX, leftX, t);
                rawZs[s] = LookupContour(colEdgeZ, lx, drawW, medianEdgeZ);
            }
            float spanMedianZ = ComputeSpanMedian(rawZs, n);
            float clampEdgeZ = isRear ? Mathf.Max(medianEdgeZ, spanMedianZ) : Mathf.Min(medianEdgeZ, spanMedianZ);

            for (int s = 0; s < n; s++)
            {
                float t = s / (float)segs;
                // Rear runs Left -> Right (left-to-right when cosT > 0); Front runs Right -> Left (left-to-right when cosT < 0)
                float lx = isRear ? Mathf.Lerp(leftX, rightX, t) : Mathf.Lerp(rightX, leftX, t);
                float rawZ = isRear ? Mathf.Max(rawZs[s], clampEdgeZ) : Mathf.Min(rawZs[s], clampEdgeZ);
                float lz = isRear ? Mathf.Min(-0.05f, rawZ + insetL) : Mathf.Max(0.05f, rawZ - insetL);

                float tipDist = Mathf.Min(t, 1f - t);
                float tipProfile = Mathf.Lerp(0.62f, 1.0f, Mathf.Clamp01(tipDist / 0.22f));
                float u = Mathf.Lerp(uStart, uEnd, t);

                verts[s * 2] = new Vector3(lx, -tipProfile, lz);
                verts[s * 2 + 1] = new Vector3(lx, 0.08f, lz);
                uvs[s * 2] = new Vector2(u, vBot);
                uvs[s * 2 + 1] = new Vector2(u, vTop);
            }

            for (int s = 0; s < segs; s++)
            {
                int b0 = s * 2;
                int t0 = b0 + 1;
                int b1 = (s + 1) * 2;
                int t1 = b1 + 1;
                int ti = s * 6;
                tris[ti] = b0;
                tris[ti + 1] = t0;
                tris[ti + 2] = t1;
                tris[ti + 3] = b0;
                tris[ti + 4] = t1;
                tris[ti + 5] = b1;
            }

            Mesh mesh = new Mesh
            {
                name = isRear ? "SmoothVehicle_RearContourCap" : "SmoothVehicle_FrontContourCap",
                vertices = verts,
                uv = uvs,
                triangles = tris
            };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static bool SampleAlphaBoundsFromPixels(Color32[] pixels, int grid, out float u0, out float v0, out float u1, out float v1,
            out float detectedSideFrac, bool useMedianX = false, bool useFlankY = false, bool useBottomBandX = false)
        {
            u0 = 0f; v0 = 0f; u1 = 1f; v1 = 1f;
            detectedSideFrac = 0.125f;
            if (pixels == null || pixels.Length < grid * grid)
            {
                return false;
            }
            int minX = grid, maxX = -1, minY = grid, maxY = -1;
            List<int> rowMinXs = useMedianX ? new List<int>(grid) : null;
            List<int> rowMaxXs = useMedianX ? new List<int>(grid) : null;
            int[] rowMinArr = useBottomBandX ? new int[grid] : null;
            int[] rowMaxArr = useBottomBandX ? new int[grid] : null;
            float[] rowLum = useBottomBandX ? new float[grid] : null;
            int[] rowCnt = useBottomBandX ? new int[grid] : null;
            if (useBottomBandX)
            {
                for (int y = 0; y < grid; y++) { rowMinArr[y] = grid; rowMaxArr[y] = -1; }
            }
            int[] colMinY = useFlankY ? new int[grid] : null;
            int[] colMaxY = useFlankY ? new int[grid] : null;
            if (useFlankY)
            {
                for (int x = 0; x < grid; x++)
                {
                    colMinY[x] = grid;
                    colMaxY[x] = -1;
                }
            }

            const float inv255 = 1f / 255f;
            for (int y = 0; y < grid; y++)
            {
                int row = y * grid;
                int rMinX = grid, rMaxX = -1;
                float lumSum = 0f;
                int lumCnt = 0;
                for (int x = 0; x < grid; x++)
                {
                    Color32 px = pixels[row + x];
                    if (px.a > 20)
                    {
                        if (x < rMinX) rMinX = x;
                        if (x > rMaxX) rMaxX = x;
                        if (useBottomBandX)
                        {
                            lumSum += (0.299f * px.r + 0.587f * px.g + 0.114f * px.b) * inv255;
                            lumCnt++;
                        }
                        if (useFlankY)
                        {
                            if (y < colMinY[x]) colMinY[x] = y;
                            if (y > colMaxY[x]) colMaxY[x] = y;
                        }
                    }
                }
                if (rMaxX >= rMinX)
                {
                    if (rMinX < minX) minX = rMinX;
                    if (rMaxX > maxX) maxX = rMaxX;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    if (useMedianX)
                    {
                        rowMinXs.Add(rMinX);
                        rowMaxXs.Add(rMaxX);
                    }
                    if (useBottomBandX)
                    {
                        rowMinArr[y] = rMinX;
                        rowMaxArr[y] = rMaxX;
                        rowCnt[y] = lumCnt;
                        rowLum[y] = lumCnt > 0 ? lumSum / lumCnt : 0f;
                    }
                }
            }
            if (maxX < minX || maxY < minY)
            {
                return false;
            }
            if (useBottomBandX && maxY > minY + 6)
            {
                // Auto-detect exact seam between dark vertical tracks/wheels/lower-skirt and bright top-deck!
                int span = maxY - minY + 1;
                float deckSum = 0f;
                int deckN = 0;
                int dLo = minY + Mathf.RoundToInt(span * 0.30f);
                int dHi = Mathf.Min(maxY, minY + Mathf.RoundToInt(span * 0.70f));
                for (int y = dLo; y <= dHi; y++)
                {
                    if (rowCnt[y] > 4) { deckSum += rowLum[y]; deckN++; }
                }
                float deckLum = deckN > 0 ? deckSum / deckN : 0.5f;

                float darkSum = 0f;
                int darkN = 0;
                int tHi = Mathf.Min(maxY, minY + Mathf.Max(2, Mathf.RoundToInt(span * 0.07f)));
                for (int y = minY + 1; y <= tHi; y++)
                {
                    if (rowCnt[y] > 4) { darkSum += rowLum[y]; darkN++; }
                }
                float darkBase = darkN > 0 ? darkSum / darkN : 0.10f;

                float seamFrac = 0.125f;
                if (deckLum - darkBase >= 0.10f)
                {
                    float thresh = darkBase + (deckLum - darkBase) * 0.65f;
                    int yStart = minY + Mathf.Max(2, Mathf.RoundToInt(span * 0.05f));
                    int yEnd = Mathf.Min(maxY, minY + Mathf.Max(4, Mathf.RoundToInt(span * 0.20f)));
                    for (int y = yStart; y <= yEnd; y++)
                    {
                        if (rowCnt[y] > 4 && rowLum[y] >= thresh)
                        {
                            seamFrac = Mathf.Max(2, y - minY) / (float)span;
                            break;
                        }
                    }
                }
                detectedSideFrac = Mathf.Clamp(seamFrac, 0.085f, 0.165f);

                // Measure horizontal track/wheel bounds STRICTLY inside the detected track band
                // so upper front fenders (T80BVM), rear fuel drums (ZTQ-62), or exhaust pipes never pad or shift the strip!
                int bandTop = Mathf.Min(maxY, minY + Mathf.Max(3, Mathf.RoundToInt(span * detectedSideFrac)));
                int bMinX = grid, bMaxX = -1;
                for (int y = minY; y <= bandTop; y++)
                {
                    if (rowMaxArr[y] >= rowMinArr[y])
                    {
                        if (rowMinArr[y] < bMinX) bMinX = rowMinArr[y];
                        if (rowMaxArr[y] > bMaxX) bMaxX = rowMaxArr[y];
                    }
                }
                if (bMaxX > bMinX + 6)
                {
                    minX = bMinX;
                    maxX = bMaxX;
                }
            }
            if (useMedianX && rowMinXs.Count >= 6)
            {
                rowMinXs.Sort();
                rowMaxXs.Sort();
                // Median flank bounds ignore localized protruding louvers/mirrors/antennas
                minX = rowMinXs[rowMinXs.Count / 2];
                maxX = rowMaxXs[rowMaxXs.Count / 2];
            }
            if (useFlankY && maxX > minX + 6)
            {
                // Measure front/rear Y specifically along the outer track/wheel flank bands
                // so a protruding center rear fuel-drum/engine-box never makes the side-skirt overhang behind the tracks
                int band = Mathf.Max(2, (maxX - minX) / 5);
                List<int> flankMinYs = new List<int>(band * 2 + 4);
                List<int> flankMaxYs = new List<int>(band * 2 + 4);
                for (int x = minX; x <= Mathf.Min(maxX, minX + band); x++)
                {
                    if (colMaxY[x] >= colMinY[x])
                    {
                        flankMinYs.Add(colMinY[x]);
                        flankMaxYs.Add(colMaxY[x]);
                    }
                }
                for (int x = Mathf.Max(minX, maxX - band); x <= maxX; x++)
                {
                    if (colMaxY[x] >= colMinY[x])
                    {
                        flankMinYs.Add(colMinY[x]);
                        flankMaxYs.Add(colMaxY[x]);
                    }
                }
                if (flankMinYs.Count >= 4)
                {
                    flankMinYs.Sort();
                    flankMaxYs.Sort();
                    minY = flankMinYs[flankMinYs.Count / 2];
                    maxY = flankMaxYs[flankMaxYs.Count / 2];
                }
            }
            u0 = minX / (float)grid;
            u1 = (maxX + 1) / (float)grid;
            v0 = minY / (float)grid;
            v1 = (maxY + 1) / (float)grid;
            return true;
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
                float drop = geom.MaxSideDropCells * edgeTaper;
                if (drop >= 0.02f)
                {
                    Mesh flankMesh = sinT > 0f ? geom.EastContourMesh : geom.WestContourMesh;
                    Material flankMat = sinT > 0f ? ((Graphic)graphic).MatEast : ((Graphic)graphic).MatWest;
                    if (flankMesh != null && flankMat != null)
                    {
                        DrawContourExtrusionMesh(flankMesh, flankMat, center, skirtY, sinT, cosT, drop);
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
            Mesh mesh, Material mat, Vector3 center, float y, float sinT, float cosT, float drop)
        {
            Matrix4x4 m = Matrix4x4.identity;
            m.SetColumn(0, new Vector4(cosT, 0f, -sinT, 0f));       // local X rotated clockwise by deg
            m.SetColumn(1, new Vector4(0f, 0.0001f, drop, 0f));     // local Y -> world +Z * drop (non-singular det > 0)
            m.SetColumn(2, new Vector4(sinT, 0f, cosT, 0f));        // local Z rotated clockwise by deg
            m.SetColumn(3, new Vector4(center.x, y, center.z, 1f)); // hull center
            Graphics.DrawMesh(mesh, m, mat, 0);
        }

        private static bool TryGetSmoothRootOffset(VehicleTurret turret, out Vector2 smoothOffset)
        {
            smoothOffset = Vector2.zero;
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
            smoothOffset = ComputeSmoothTurretOffset(turret, state, mode, state.VisualHeadingSnapshot);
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
            if (!TryGetSmoothRootOffset(__instance, out Vector2 offset))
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

        private static bool OverlayDrawer_RenderForbiddenOverlay_Prefix(Thing t)
        {
            if (t == null || !t.Spawned || t.Map == null || t.def?.category != ThingCategory.Item)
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
            if (__instance == null || !__instance.Spawned || __instance.Map == null || __instance.def?.category != ThingCategory.Item)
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
