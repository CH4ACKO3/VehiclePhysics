using System;
using System.Collections.Generic;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class SmoothHullRenderer
    {
        /// <summary>
        /// Cache side geometry from the vehicle's own textures on the main thread.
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

                if (def.type == VehicleType.Land && VehicleStatConverter.NativeDriveType(def) == VehicleDriveType.Wheeled)
                {
                    geom.UseSouthTopDeck = false;
                    if (hasDistinctSide && matW != null && (useSouthDeck ? gotSouthUv : gotNorthUv))
                        BuildWheelFlanks(graphic, geom, deckTex, deckPx, useSouthDeck, sampleGrid, leftW, rightW, rearL, frontL);
                }
                else if (hasDistinctSide)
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

        private readonly record struct WheelBand(float Start, float End, float Bottom, float Top,
            float Diameter, int Count, float First, float Last, float Margin);

        private const float WheelOverlap = 0.18f;

        private static void BuildWheelFlanks(Graphic_Vehicle graphic, RealtimeAffineGeometry geom,
            Texture2D deck, Color32[] deckPx, bool south, int size, float left, float right, float rear, float front)
        {
            Texture2D east = graphic.TexAt(Rot8.East);
            Texture2D west = graphic.TexAt(Rot8.West);
            if (east == null || west == null || east == deck || west == deck ||
                east == graphic.TexAt(Rot8.North) || west == graphic.TexAt(Rot8.North)) return;

            bool flipEast = ((Graphic)graphic).EastFlipped;
            bool flipWest = ((Graphic)graphic).WestFlipped || (east == west && !flipEast);
            WheelBand a = FindWheelBand(ReadTexturePixels32(east, size), size);
            if (a.Count < 2) return;
            WheelBand b = east == west ? a : FindWheelBand(ReadTexturePixels32(west, size), size);
            if (a.Count != b.Count) return;

            // Reject unrelated silhouettes, allowing for asymmetric bumpers and spare tires.
            float rearEast = flipEast ? 1f - a.Last : a.First;
            float rearWest = flipWest ? b.First : 1f - b.Last;
            float frontEast = flipEast ? 1f - a.First : a.Last;
            float frontWest = flipWest ? b.Last : 1f - b.First;
            if (Mathf.Abs(rearEast - rearWest) > 0.12f || Mathf.Abs(frontEast - frontWest) > 0.12f) return;

            Vector2 drawSize = ((Graphic)graphic).drawSize;
            float width = right - left;
            float length = front - rear;
            float tire = (a.Diameter + b.Diameter) * length * 0.5f;
            // An open chassis exposes both rear treads. Anchor their sidewalls
            // half a tire diameter from the trailing edge, ignoring the frame.
            bool OpenFrame(float depth)
            {
                float v = (rear + depth * tire) / drawSize.y;
                int row = Mathf.Clamp((int)((0.5f + (south ? -v : v)) * size), 0, size - 1) * size;
                bool Solid(float t)
                {
                    float u = Mathf.Lerp(left, right, t) / drawSize.x;
                    int x = Mathf.Clamp((int)((0.5f + (south ? -u : u)) * size), 0, size - 1);
                    return deckPx[row + x].a >= 96;
                }
                return Solid(0.10f) && !Solid(0.25f) && !Solid(0.75f) && Solid(0.90f);
            }

            if (OpenFrame(0.25f) && OpenFrame(0.75f))
            {
                float axle = (rearEast + rearWest) * 0.5f;
                float offset = (tire * 0.5f - axle * length) / (1f - axle);
                if (Mathf.Abs(offset) <= tire * 0.20f) rear += offset;
            }
            // The sample grid is square even for wide side sprites. Don't stretch a
            // shallow strip into a second body panel below the deck's own trim.
            static float Aspect(WheelBand band, Texture2D texture) =>
                (band.Top - band.Bottom) * texture.height / ((band.End - band.Start) * texture.width);
            float sourceHeight = Mathf.Min(Aspect(a, east), Aspect(b, west)) * length;
            geom.MaxSideDropCells = Mathf.Min(sourceHeight / (1f + WheelOverlap),
                Mathf.Clamp(tire * 0.62f, width * 0.20f, width * 0.33f));
            SampleHullContoursFromPixels(deckPx, size, south, drawSize.x, drawSize.y, left, right, rear, front,
                out var leftEdge, out var rightEdge, out _, out _);
            // Fit the wheel plane to the tires, not the widest part of the cab.
            float AxleEdge(float[] contour, float edge, float first, float last, float sign)
            {
                float x0 = LookupContour(contour, Mathf.Lerp(rear, front, first), drawSize.y, edge);
                float x1 = LookupContour(contour, Mathf.Lerp(rear, front, last), drawSize.y, edge);
                return edge - sign * Mathf.Clamp(Mathf.Max(sign * (edge - x0), sign * (edge - x1)),
                    drawSize.x / size, width * 0.08f);
            }
            geom.EastContourMesh = WheelMesh(a, AxleEdge(rightEdge, right, rearEast, frontEast, 1f), rear, front, flipEast);
            geom.WestContourMesh = WheelMesh(b, AxleEdge(leftEdge, left, rearWest, frontWest, -1f), front, rear, flipWest);
            geom.UseSouthTopDeck = south;
            geom.WheelFlanks = geom.HasSideStrips = true;
        }

        // Scan just above ground, before the fenders and steps join the tire silhouettes.
        private static WheelBand FindWheelBand(Color32[] pixels, int size)
        {
            if (!SampleAlphaBoundsFromPixels(pixels, size, out float u0, out float bottom, out float u1, out float top, out _))
                return default;
            float length = (u1 - u0) * size;
            float height = (top - bottom) * size;
            if (height < 12 || length < 24) return default;

            // Low skirts may join the middle tires even this close to the ground.
            int y = Mathf.FloorToInt(bottom * size + height * 0.045f);
            var band = ScanWheelRow(pixels, size, u0, u1, bottom, height, y);
            if (band.Count != 0) return band;
            int lower = Mathf.FloorToInt(bottom * size + height * 0.02f);
            return lower < y ? ScanWheelRow(pixels, size, u0, u1, bottom, height, lower) : default;
        }

        private static WheelBand ScanWheelRow(Color32[] pixels, int size, float u0, float u1, float bottom, float height, int y)
        {
            float length = (u1 - u0) * size;
            var runs = new List<(float center, int width)>();
            int longest = 0;
            int start = -1;
            for (int x = 0; x <= size; x++)
            {
                if (x < size && pixels[y * size + x].a >= 96)
                {
                    if (start < 0) start = x;
                    continue;
                }
                if (start < 0) continue;
                int width = x - start;
                if (width >= 3 && width >= length * 0.045f)
                {
                    runs.Add((((x + start) * 0.5f - u0 * size) / length, width));
                    longest = Math.Max(longest, width);
                }
                start = -1;
            }
            if (longest > length * 0.38f) return default;
            runs.RemoveAll(r => r.width < longest * 0.63f);
            if (runs.Count < 2 || runs[^1].center - runs[0].center < 0.32f) return default;
            float diameter = longest * 1.28f;
            float band = Mathf.Clamp(diameter * 0.72f, height * 0.17f, height * 0.34f);
            // A low scan cuts a shorter chord through each tire. Keep more of its rim.
            float margin = diameter / length * (y - bottom * size < height * 0.03f ? 1f : 0.65f);
            return new WheelBand(u0, u1, bottom, bottom + band / size, diameter / length,
                runs.Count, runs[0].center, runs[^1].center, margin);
        }

        // A common ground line keeps wheels level and steps straight, even under mirrors.
        private static Mesh WheelMesh(WheelBand band, float edge, float start, float end, bool flip)
        {
            // Crop overhanging bumpers without shifting the axle positions.
            float lo = Mathf.Max(0f, band.First - band.Margin);
            float hi = Mathf.Min(1f, band.Last + band.Margin);
            float u0 = Mathf.Lerp(band.Start, band.End, lo);
            float u1 = Mathf.Lerp(band.Start, band.End, hi);
            if (flip)
            {
                (u0, u1) = (u1, u0);
                (lo, hi) = (1f - hi, 1f - lo);
            }
            (start, end) = (Mathf.Lerp(start, end, lo), Mathf.Lerp(start, end, hi));
            var mesh = new Mesh
            {
                name = "SmoothVehicle_Wheels",
                vertices = new[] { new Vector3(edge, -1f, start), new Vector3(edge, WheelOverlap, start),
                    new Vector3(edge, -1f, end), new Vector3(edge, WheelOverlap, end) },
                uv = new[] { new Vector2(u0, band.Bottom), new Vector2(u0, band.Top),
                    new Vector2(u1, band.Bottom), new Vector2(u1, band.Top) },
                triangles = new[] { 0, 1, 3, 0, 3, 2 }
            };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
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
    }
}
