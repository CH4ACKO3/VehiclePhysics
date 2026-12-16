using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal sealed class DirectionalSpritePack
    {
        public readonly int AngleCount;
        public readonly float StepDeg;
        public readonly float[] BakedAngles;
        public readonly Texture2D[] MainTextures;
        public readonly Texture2D[] MaskTextures;
        public readonly Vector2[] TurretOffsets;
        public readonly float DrawSizeMultiplier;

        public DirectionalSpritePack(
            int angleCount,
            float[] bakedAngles,
            Texture2D[] mainTextures,
            Texture2D[] maskTextures,
            Vector2[] turretOffsets,
            float drawSizeMultiplier = 1f)
        {
            AngleCount = angleCount;
            StepDeg = 360f / angleCount;
            BakedAngles = bakedAngles;
            MainTextures = mainTextures;
            MaskTextures = maskTextures;
            TurretOffsets = turretOffsets;
            DrawSizeMultiplier = drawSizeMultiplier > 0.01f ? drawSizeMultiplier : 1f;
        }
    }

    internal sealed class VehicleMaterialCache
    {
        public Material BaseMaterialRef;
        public Color CachedColorOne;
        public Color CachedColorTwo;
        public Color CachedColorThree;
        public PatternDef CachedPattern;
        public Material[] DirectionalMaterials;
        public Mesh DirectionalMesh;
    }

    /// <summary>
    /// Discovers, loads, and caches multi-angle directional sprite packs and per-vehicle RGB materials.
    /// All Unity asset loading and Material cloning runs strictly on the main thread;
    /// ParallelPreRender reads only immutable arrays.
    /// </summary>
    internal static class DirectionalSpriteRegistry
    {
        private static readonly int[] AutoDetectCounts = { 32, 16, 8 };
        private static readonly Dictionary<VehicleDef, DirectionalSpritePack> DefPacks = new();
        private static readonly ConditionalWeakTable<VehiclePawn, VehicleMaterialCache> VehicleMats = new();

        public static DirectionalSpritePack GetOrResolvePack(VehicleDef def)
        {
            if (def == null)
            {
                return null;
            }
            if (DefPacks.TryGetValue(def, out DirectionalSpritePack cached))
            {
                return cached;
            }

            DirectionalSpritePack pack = TryLoadPackMainThread(def);
            DefPacks[def] = pack;
            return pack;
        }

        private static DirectionalSpritePack TryLoadPackMainThread(VehicleDef def)
        {
            SmoothVehicleExtension ext = def.GetModExtension<SmoothVehicleExtension>();
            string prefix = !string.IsNullOrEmpty(ext?.texPathPrefix)
                ? ext.texPathPrefix
                : def.graphicData?.texPath;
            if (string.IsNullOrEmpty(prefix))
            {
                return null;
            }

            float sizeMult = ext != null && ext.drawSizeMultiplier > 0.01f ? ext.drawSizeMultiplier : 1f;

            if (ext != null && ext.angleCount >= 8)
            {
                DirectionalSpritePack explicitPack = TryLoadAngleCount(prefix, ext.angleCount, ext.angleTurretOffsets, sizeMult);
                if (explicitPack != null)
                {
                    Log.Message($"[SmoothVehicles] Loaded {explicitPack.AngleCount}-angle sprite pack for {def.defName} from '{prefix}' (scale={sizeMult:F3}).");
                    return explicitPack;
                }
            }

            for (int i = 0; i < AutoDetectCounts.Length; i++)
            {
                int count = AutoDetectCounts[i];
                DirectionalSpritePack autoPack = TryLoadAngleCount(prefix, count, ext?.angleTurretOffsets, sizeMult);
                if (autoPack != null)
                {
                    Log.Message($"[SmoothVehicles] Auto-detected {autoPack.AngleCount}-angle sprite pack for {def.defName} from '{prefix}' (scale={sizeMult:F3}).");
                    return autoPack;
                }
            }

            return null;
        }

        private static DirectionalSpritePack TryLoadAngleCount(string prefix, int count, List<Vector2> customOffsets, float drawSizeMultiplier)
        {
            float step = 360f / count;
            // Quick probe: check first non-cardinal angle (e.g. deg045 for 8, deg022/deg023 for 16)
            float probeAngle = step;
            if (FindDirectionalTexture(prefix, probeAngle, 1) == null)
            {
                return null;
            }

            float[] angles = new float[count];
            Texture2D[] mains = new Texture2D[count];
            Texture2D[] masks = new Texture2D[count];
            int foundNonCardinal = 0;

            for (int i = 0; i < count; i++)
            {
                float deg = i * step;
                angles[i] = deg;
                Texture2D tex = FindDirectionalTexture(prefix, deg, i);
                Texture2D mask = FindDirectionalMask(prefix, deg, i);

                // Allow cardinal slots (0, 90, 180, 270) to fall back to standard VF _north/_east/_south/_west
                if (tex == null)
                {
                    string cardinal = CardinalSuffix(deg);
                    if (cardinal != null)
                    {
                        tex = ContentFinder<Texture2D>.Get(prefix + cardinal, false);
                        mask ??= ContentFinder<Texture2D>.Get(prefix + cardinal + "m", false)
                              ?? ContentFinder<Texture2D>.Get(prefix + cardinal + "_m", false);
                    }
                }
                else if (CardinalSuffix(deg) == null)
                {
                    foundNonCardinal++;
                }

                if (tex == null)
                {
                    return null;
                }

                mains[i] = tex;
                masks[i] = mask;
            }

            if (foundNonCardinal == 0)
            {
                return null;
            }

            Vector2[] offsets = (customOffsets != null && customOffsets.Count == count)
                ? customOffsets.ToArray()
                : null;

            return new DirectionalSpritePack(count, angles, mains, masks, offsets, drawSizeMultiplier);
        }

        private static Texture2D FindDirectionalTexture(string prefix, float deg, int index)
        {
            int degFloor = Mathf.FloorToInt(deg);
            int degRound = Mathf.RoundToInt(deg);
            Texture2D tex = ContentFinder<Texture2D>.Get($"{prefix}_deg{degRound:D3}", false);
            if (tex != null) return tex;
            if (degFloor != degRound)
            {
                tex = ContentFinder<Texture2D>.Get($"{prefix}_deg{degFloor:D3}", false);
                if (tex != null) return tex;
            }
            return ContentFinder<Texture2D>.Get($"{prefix}_a{index:D2}", false);
        }

        private static Texture2D FindDirectionalMask(string prefix, float deg, int index)
        {
            int degFloor = Mathf.FloorToInt(deg);
            int degRound = Mathf.RoundToInt(deg);
            Texture2D mask = ContentFinder<Texture2D>.Get($"{prefix}_deg{degRound:D3}m", false)
                          ?? ContentFinder<Texture2D>.Get($"{prefix}_deg{degRound:D3}_m", false);
            if (mask != null) return mask;
            if (degFloor != degRound)
            {
                mask = ContentFinder<Texture2D>.Get($"{prefix}_deg{degFloor:D3}m", false)
                    ?? ContentFinder<Texture2D>.Get($"{prefix}_deg{degFloor:D3}_m", false);
                if (mask != null) return mask;
            }
            return ContentFinder<Texture2D>.Get($"{prefix}_a{index:D2}m", false)
                ?? ContentFinder<Texture2D>.Get($"{prefix}_a{index:D2}_m", false);
        }

        private static string CardinalSuffix(float deg)
        {
            if (Mathf.Abs(Mathf.DeltaAngle(deg, 0f)) < 0.01f) return "_north";
            if (Mathf.Abs(Mathf.DeltaAngle(deg, 90f)) < 0.01f) return "_east";
            if (Mathf.Abs(Mathf.DeltaAngle(deg, 180f)) < 0.01f) return "_south";
            if (Mathf.Abs(Mathf.DeltaAngle(deg, 270f)) < 0.01f) return "_west";
            return null;
        }

        /// <summary>
        /// Ensures per-vehicle cloned RGB materials exist and match the vehicle's current paint/pattern.
        /// MUST be called on the main thread (before ParallelPreRender).
        /// </summary>
        public static Material[] EnsureVehicleMaterialsMainThread(VehiclePawn vehicle, DirectionalSpritePack pack, out Mesh mesh)
        {
            mesh = null;
            if (vehicle == null || pack == null || vehicle.VehicleGraphic == null)
            {
                return null;
            }

            Material baseMat = ((Graphic)vehicle.VehicleGraphic).MatNorth;
            if (baseMat == null)
            {
                return null;
            }

            VehicleMaterialCache cache = VehicleMats.GetOrCreateValue(vehicle);
            if (cache.DirectionalMesh == null)
            {
                cache.DirectionalMesh = Mathf.Abs(pack.DrawSizeMultiplier - 1f) > 0.001f
                    ? MeshPool.GridPlane(((Graphic)vehicle.VehicleGraphic).drawSize * pack.DrawSizeMultiplier)
                    : ((Graphic)vehicle.VehicleGraphic).MeshAt(Rot4.North);
            }
            mesh = cache.DirectionalMesh;
            Color c1 = vehicle.DrawColor;
            Color c2 = vehicle.DrawColorTwo;
            Color c3 = vehicle.DrawColorThree;
            PatternDef pattern = vehicle.Pattern;

            if (cache.DirectionalMaterials != null &&
                ReferenceEquals(cache.BaseMaterialRef, baseMat) &&
                cache.CachedColorOne == c1 &&
                cache.CachedColorTwo == c2 &&
                cache.CachedColorThree == c3 &&
                cache.CachedPattern == pattern)
            {
                return cache.DirectionalMaterials;
            }

            Material[] mats = new Material[pack.AngleCount];
            bool hasMaskProp = baseMat.HasProperty(ShaderPropertyIDs.MaskTex);
            for (int i = 0; i < pack.AngleCount; i++)
            {
                Material m = new Material(baseMat);
                m.mainTexture = pack.MainTextures[i];
                if (hasMaskProp && pack.MaskTextures[i] != null)
                {
                    m.SetTexture(ShaderPropertyIDs.MaskTex, pack.MaskTextures[i]);
                }
                mats[i] = m;
            }

            Material[] oldMats = cache.DirectionalMaterials;
            if (oldMats != null)
            {
                for (int i = 0; i < oldMats.Length; i++)
                {
                    if (oldMats[i] != null)
                    {
                        UnityEngine.Object.Destroy(oldMats[i]);
                    }
                }
            }

            cache.BaseMaterialRef = baseMat;
            cache.CachedColorOne = c1;
            cache.CachedColorTwo = c2;
            cache.CachedColorThree = c3;
            cache.CachedPattern = pattern;
            cache.DirectionalMaterials = mats;
            return mats;
        }

        public static int SelectNearestIndexWithHysteresis(float visualHeading, float[] bakedAngles, int currentIndex, float hysteresisDeg)
        {
            int count = bakedAngles.Length;
            int bestIdx = 0;
            float bestAbs = 999f;
            for (int i = 0; i < count; i++)
            {
                float d = Mathf.Abs(Mathf.DeltaAngle(visualHeading, bakedAngles[i]));
                if (d < bestAbs)
                {
                    bestAbs = d;
                    bestIdx = i;
                }
            }

            if (currentIndex >= 0 && currentIndex < count && currentIndex != bestIdx && hysteresisDeg > 0f)
            {
                float curAbs = Mathf.Abs(Mathf.DeltaAngle(visualHeading, bakedAngles[currentIndex]));
                if (curAbs <= bestAbs + hysteresisDeg)
                {
                    return currentIndex;
                }
            }
            return bestIdx;
        }
    }
}
