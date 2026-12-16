using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using CH4AcKO3.ImmersionCore.Audio;
using CH4AcKO3.ImmersionCore.Modules;
using CH4AcKO3.ImmersionCore.Vfx;
using UnityEngine;
using Verse;

namespace CH4AcKO3.ImmersionCore.Fx
{
    internal struct FxClipTrackDef
    {
        public float StartSec;
        public FxTrack Track;
        public SoundDef SoundDef;
    }

    public sealed class FxClip
    {
        public readonly string ClipId;
        internal FxDecayMode DecayMode;
        internal float DecayParamA;
        internal float DecayParamB;
        internal float InitialEnergy = 1f;
        internal float StopThreshold = 0.015f;
        internal float WindDrift;
        internal Vector2 InitialVel;
        internal float MotionDrag;
        internal FxWeatherMod WeatherMod;
        internal FxClipTrackDef[] Tracks = Array.Empty<FxClipTrackDef>();

        internal FxClip(string clipId)
        {
            ClipId = clipId;
        }
    }

    /// <summary>
    /// Startup blueprint builder for reusable C# FxClips compiled once and played zero-GC via Fx.Play().
    /// </summary>
    public sealed class FxClipBuilder
    {
        private readonly FxClip clip;
        private readonly List<FxClipTrackDef> trackList = new(8);
        private float cursorSec;
        private float prevStartSec;

        internal FxClipBuilder(string clipId)
        {
            clip = new FxClip(clipId);
        }

        public FxClipBuilder Energy(float initial = 1f) { clip.InitialEnergy = Mathf.Max(0f, initial); return this; }
        public FxClipBuilder DecayExp(float halfLifeSec) { clip.DecayMode = FxDecayMode.Exponential; clip.DecayParamA = halfLifeSec; return this; }
        public FxClipBuilder DecayLinear(float durationSec) { clip.DecayMode = FxDecayMode.Linear; clip.DecayParamA = durationSec; return this; }
        public FxClipBuilder DecaySpring(float stiffness, float damping) { clip.DecayMode = FxDecayMode.Spring; clip.DecayParamA = stiffness; clip.DecayParamB = damping; return this; }
        public FxClipBuilder StopBelow(float threshold = 0.02f) { clip.StopThreshold = Mathf.Max(0.0001f, threshold); return this; }
        public FxClipBuilder Move(Vector2 vel, float drag = 0f) { clip.InitialVel = vel; clip.MotionDrag = Mathf.Max(0f, drag); return this; }
        public FxClipBuilder DriftWithWind(float weight) { clip.WindDrift = weight; return this; }

        public FxClipBuilder ModulateByWeather(
            float rainDamp = 0f,
            float coldBoost = 0f,
            float nightBoost = 0f,
            float rainCoolRate = 0f,
            float minColdFactor = 0f,
            bool localTemp = false)
        {
            clip.WeatherMod = new FxWeatherMod
            {
                RainDamp = rainDamp,
                RainCoolRate = rainCoolRate,
                ColdBoost = coldBoost,
                NightBoost = nightBoost,
                MinColdFactor = minColdFactor,
                SampleLocalTemp = localTemp
            };
            return this;
        }

        public FxClipBuilder At(float sec) { cursorSec = Mathf.Max(0f, sec); return this; }
        public FxClipBuilder With(float offsetSec = 0f) { cursorSec = Mathf.Max(0f, prevStartSec + offsetSec); return this; }

        internal FxClipBuilder AddTrack(in FxTrack t, float atSec, SoundDef soundDef = null)
        {
            prevStartSec = Mathf.Max(0f, atSec);
            trackList.Add(new FxClipTrackDef { StartSec = prevStartSec, Track = t, SoundDef = soundDef });
            return this;
        }

        public FxClip Build()
        {
            clip.Tracks = trackList.ToArray();
            FxPackLoader.RegisterClip(clip);
            return clip;
        }
    }

    /// <summary>
    /// Discovers and compiles declarative FxPacks/*.json clips once at startup for zero-GC runtime playback.
    /// </summary>
    public static class FxPackLoader
    {
        private static readonly Dictionary<string, FxClip> ClipsById = new(StringComparer.OrdinalIgnoreCase);

        public static int ClipCount => ClipsById.Count;

        public static FxClipBuilder DefineClip(string clipId) => new(clipId);

        public static void RegisterClip(FxClip clip)
        {
            if (clip == null || string.IsNullOrWhiteSpace(clip.ClipId)) return;
            ClipsById[clip.ClipId] = clip;
        }

        public static bool TryGetClip(string clipId, out FxClip clip)
        {
            if (string.IsNullOrWhiteSpace(clipId))
            {
                clip = null;
                return false;
            }
            return ClipsById.TryGetValue(clipId, out clip);
        }

        public static void DiscoverAllRunningModPacks()
        {
            try
            {
                var mods = LoadedModManager.RunningModsListForReading;
                if (mods == null) return;
                for (int i = 0; i < mods.Count; i++)
                {
                    RegisterPacksFromMod(mods[i]);
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[ImmersionCore.Fx] FxPack discovery failed: {ex.Message}");
            }
        }

        public static void RegisterPacksFromMod(ModContentPack mod)
        {
            if (mod == null || string.IsNullOrEmpty(mod.RootDir)) return;
            string root = Path.Combine(mod.RootDir, "FxPacks");
            if (!Directory.Exists(root)) return;

            try
            {
                string[] topFiles = Directory.GetFiles(root, "*.json");
                for (int i = 0; i < topFiles.Length; i++)
                {
                    LoadPackFile(topFiles[i], mod.Name);
                }
                string[] dirs = Directory.GetDirectories(root);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string fxFile = Path.Combine(dirs[i], "fx.json");
                    if (File.Exists(fxFile))
                    {
                        LoadPackFile(fxFile, mod.Name);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[ImmersionCore.Fx] Failed scanning '{root}': {ex.Message}");
            }
        }

        private static void LoadPackFile(string filePath, string modName)
        {
            try
            {
                string json = File.ReadAllText(filePath);
                int idx = 0;
                if (!(ReadJsonValue(json, ref idx) is Dictionary<string, object> root)) return;

                string modId = GetStr(root, "moduleId", "");
                if (!string.IsNullOrEmpty(modId))
                {
                    string disp = GetStr(root, "displayName", modId);
                    ImmersionModuleCategory cat = ParseEnum(GetStr(root, "category", "Custom"), ImmersionModuleCategory.Custom);
                    ImmersionModuleRegistry.Register(new SimpleImmersionModule(modId, disp, cat, defaultEnabled: true));
                }

                if (root.TryGetValue("clips", out object clipsObj) && clipsObj is List<object> clipsList)
                {
                    for (int i = 0; i < clipsList.Count; i++)
                    {
                        if (clipsList[i] is Dictionary<string, object> cd)
                        {
                            FxClip clip = CompileJsonClip(cd);
                            if (clip != null) RegisterClip(clip);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[ImmersionCore.Fx] Failed parsing '{filePath}' ({modName}): {ex.Message}");
            }
        }

        private static FxClip CompileJsonClip(Dictionary<string, object> cd)
        {
            string id = GetStr(cd, "id", "");
            if (string.IsNullOrEmpty(id)) return null;

            FxClip clip = new(id)
            {
                InitialEnergy = GetFloat(cd, "energy", 1f),
                WindDrift = GetFloat(cd, "windDrift", 0f),
                MotionDrag = GetFloat(cd, "drag", 0f)
            };

            if (cd.TryGetValue("vel", out object vObj) && vObj is List<object> vList && vList.Count >= 2)
            {
                clip.InitialVel = new Vector2(ObjToFloat(vList[0], 0f), ObjToFloat(vList[1], 0f));
            }

            if (cd.TryGetValue("decay", out object decObj) && decObj is Dictionary<string, object> dec)
            {
                string mode = GetStr(dec, "mode", "none").ToLowerInvariant();
                clip.DecayMode = mode == "exp" || mode == "exponential" ? FxDecayMode.Exponential
                    : mode == "linear" ? FxDecayMode.Linear
                    : mode == "spring" ? FxDecayMode.Spring
                    : FxDecayMode.None;
                clip.DecayParamA = clip.DecayMode == FxDecayMode.Exponential
                    ? GetFloat(dec, "halfLifeSec", 5f)
                    : (clip.DecayMode == FxDecayMode.Spring ? GetFloat(dec, "stiffness", 16f) : GetFloat(dec, "durationSec", 2f));
                clip.DecayParamB = GetFloat(dec, "damping", 4f);
                clip.StopThreshold = GetFloat(dec, "stopBelow", 0.02f);
            }

            if (cd.TryGetValue("weather", out object wObj) && wObj is Dictionary<string, object> wm)
            {
                clip.WeatherMod = new FxWeatherMod
                {
                    RainDamp = GetFloat(wm, "rainDamp", 0f),
                    RainCoolRate = GetFloat(wm, "rainCoolRate", 0f),
                    ColdBoost = GetFloat(wm, "coldBoost", 0f),
                    NightBoost = GetFloat(wm, "nightBoost", 0f),
                    MinColdFactor = GetFloat(wm, "minColdFactor", 0f),
                    SampleLocalTemp = GetBool(wm, "localTemp", false)
                };
            }

            if (cd.TryGetValue("tracks", out object trObj) && trObj is List<object> trList)
            {
                List<FxClipTrackDef> compiled = new(trList.Count);
                for (int i = 0; i < trList.Count; i++)
                {
                    if (trList[i] is Dictionary<string, object> td)
                    {
                        FxTrack t = CompileJsonTrack(td, out float startSec);
                        compiled.Add(new FxClipTrackDef { StartSec = startSec, Track = t });
                    }
                }
                clip.Tracks = compiled.ToArray();
            }
            return clip;
        }

        private static FxTrack CompileJsonTrack(Dictionary<string, object> td, out float startSec)
        {
            startSec = GetFloat(td, "at", 0f);
            FxTrackKind kind = ParseEnum(GetStr(td, "kind", "HeatShimmer"), FxTrackKind.HeatShimmer);

            FxTrack t = new()
            {
                NextTrack = -1,
                Kind = kind,
                Flags = FxTrackFlags.Active,
                DurationSec = GetFloat(td, "duration", 0f),
                RepeatCount = (int)GetFloat(td, "repeat", 0f),
                RepeatIntervalSec = GetFloat(td, "repeatInterval", 0f),
                StaggerCount = Math.Max(1, (int)GetFloat(td, "staggerCount", 1f)),
                StaggerStepSec = GetFloat(td, "staggerStep", 0f),
                StaggerJitterRadius = GetFloat(td, "jitterRadius", 0f),
                IntensityCurve = ParseCurve(td, "intensityCurve", GetFloat(td, "intensity", 1f)),
                ScaleCurve = ParseCurve(td, "scaleCurve", GetFloat(td, "scale", 1f)),
                AlphaCurve = ParseCurve(td, "alphaCurve", GetFloat(td, "alpha", 1f)),
                FreqCurve = ParseCurve(td, "freqCurve", GetFloat(td, "pitch", 1f)),
                StartSize = GetFloat(td, "startSize", GetFloat(td, "startRadius", GetFloat(td, "radius", GetFloat(td, "width", GetFloat(td, "scale", 1f))))),
                EndSize = GetFloat(td, "endSize", GetFloat(td, "endRadius", GetFloat(td, "length", GetFloat(td, "spreadMult", GetFloat(td, "strength", 2f))))),
                LifeSec = GetFloat(td, "lifeSec", 1f),
                Speed = GetFloat(td, "speed", 1f),
                WindSens = GetFloat(td, "windSens", 0.65f),
                Buoyancy = GetFloat(td, "buoyancy", 0.25f),
                DragRate = GetFloat(td, "dragRate", 1.5f),
                Stretch = GetFloat(td, "stretch", 1f),
                SpreadRad = GetFloat(td, "spreadRad", 0.5f),
                MinColdOverride = td.ContainsKey("minColdFactor") ? GetFloat(td, "minColdFactor", 0f) : -1f,
                LightColor = ParseColor(td, "color", new Color(1f, 0.72f, 0.30f, 1f)),
                LightHalfAngle = GetFloat(td, "halfAngle", 20f),
                LightAltitudeY = GetFloat(td, "altitudeY", -1f),
                FlickerFreq = GetFloat(td, "flickerFreq", 7.5f),
                FlickerAmp = GetFloat(td, "flickerAmp", 0.14f),
                DanceAmp = GetFloat(td, "danceAmp", 0f),
                FlareSize = GetFloat(td, "flareSize", 0.68f),
                Sprite = ParseEnum(GetStr(td, "sprite", "CloudBillow"), VfxSprite.CloudBillow),
                Palette = ParseEnum(GetStr(td, "palette", "DustSoil"), VfxPalette.DustSoil),
                Layer = ParseEnum(GetStr(td, "layer", "OverheadSmoke"), VfxLayer.OverheadSmoke),
                AcousticClip = ParseEnum(GetStr(td, "clip", "DistantBassThump"), AcousticClipKind.DistantBassThump),
                RefDist = GetFloat(td, "refDist", 24f),
                MaxDist = GetFloat(td, "maxDist", 110f),
                DopplerScale = GetFloat(td, "doppler", 1f),
                AudioPriority = (byte)Mathf.Clamp((int)GetFloat(td, "priority", 100f), 1, 255)
            };

            if (td.TryGetValue("vel", out object vObj) && vObj is List<object> vl && vl.Count >= 2)
            {
                t.DirLocal = new Vector2(ObjToFloat(vl[0], 0f), ObjToFloat(vl[1], 0f));
            }
            else if (td.TryGetValue("dir", out object dObj) && dObj is List<object> dl && dl.Count >= 2)
            {
                t.DirLocal = new Vector2(ObjToFloat(dl[0], 0f), ObjToFloat(dl[1], 0f));
            }

            if (td.TryGetValue("emitEvery", out object eeObj) && eeObj is Dictionary<string, object> ee)
            {
                t.EmitBaseInterval = Mathf.Max(0.016f, GetFloat(ee, "base", 0.25f));
                t.EmitIntensityScale = Mathf.Max(0f, GetFloat(ee, "intensityScale", 0f));
                t.EmitAccumSec = t.EmitBaseInterval;
            }
            if (td.TryGetValue("stagger", out object stObj) && stObj is Dictionary<string, object> st)
            {
                t.StaggerCount = Math.Max(1, (int)GetFloat(st, "count", 1f));
                t.StaggerStepSec = Mathf.Max(0f, GetFloat(st, "stepSec", 0f));
                t.StaggerJitterRadius = Mathf.Max(0f, GetFloat(st, "jitterRadius", 0f));
            }

            if (GetBool(td, "yoyo", false)) t.Flags |= FxTrackFlags.Yoyo;
            if (GetBool(td, "castWallShadows", false)) t.Flags |= FxTrackFlags.CastWallShadows;
            if (GetBool(td, "groundHugging", false)) t.Flags |= FxTrackFlags.GroundHugging;
            if (GetBool(td, "disperseGas", true)) t.Flags |= FxTrackFlags.DisperseGas;
            if (GetBool(td, "occlusion", true)) t.Flags |= FxTrackFlags.ApplyOcclusion;
            return t;
        }

        private static FxCurve4 ParseCurve(Dictionary<string, object> td, string key, float fallback)
        {
            if (td.TryGetValue(key, out object cObj) && cObj is Dictionary<string, object> cd &&
                cd.TryGetValue("stops", out object sObj) && sObj is List<object> stops && stops.Count > 0)
            {
                FxEase ease = ParseEnum(GetStr(cd, "ease", "Linear"), FxEase.Linear);
                if (stops.Count == 1 && stops[0] is List<object> p0 && p0.Count >= 2)
                {
                    return FxCurve4.Const(ObjToFloat(p0[1], fallback));
                }
                if (stops.Count == 2 && stops[0] is List<object> a0 && stops[1] is List<object> a1 && a0.Count >= 2 && a1.Count >= 2)
                {
                    return FxCurve4.Tween(ObjToFloat(a0[1], fallback), ObjToFloat(a1[1], fallback), ease);
                }
                if (stops.Count >= 3 && stops[0] is List<object> b0 && stops[1] is List<object> b1 && stops[2] is List<object> b2 &&
                    b0.Count >= 2 && b1.Count >= 2 && b2.Count >= 2)
                {
                    if (stops.Count >= 4 && stops[3] is List<object> b3 && b3.Count >= 2)
                    {
                        return FxCurve4.Keyframes(
                            ObjToFloat(b0[1], fallback), ObjToFloat(b1[0], 0.33f), ObjToFloat(b1[1], fallback),
                            ObjToFloat(b2[0], 0.66f), ObjToFloat(b2[1], fallback), ObjToFloat(b3[1], fallback), ease);
                    }
                    return FxCurve4.Keyframes(
                        ObjToFloat(b0[1], fallback), ObjToFloat(b1[0], 0.5f), ObjToFloat(b1[1], fallback),
                        ObjToFloat(b2[1], fallback), ease);
                }
            }
            return FxCurve4.Const(fallback);
        }

        private static Color ParseColor(Dictionary<string, object> d, string key, Color fallback)
        {
            if (d.TryGetValue(key, out object v) && v is List<object> list && list.Count >= 3)
            {
                return new Color(
                    ObjToFloat(list[0], fallback.r),
                    ObjToFloat(list[1], fallback.g),
                    ObjToFloat(list[2], fallback.b),
                    list.Count >= 4 ? ObjToFloat(list[3], 1f) : 1f);
            }
            return fallback;
        }

        private static T ParseEnum<T>(string text, T fallback) where T : struct
            => Enum.TryParse(text, true, out T res) ? res : fallback;

        private static string GetStr(Dictionary<string, object> d, string key, string fallback)
            => d.TryGetValue(key, out object v) && v != null ? v.ToString() : fallback;

        private static bool GetBool(Dictionary<string, object> d, string key, bool fallback)
        {
            if (!d.TryGetValue(key, out object v) || v == null) return fallback;
            if (v is bool bv) return bv;
            return bool.TryParse(v.ToString(), out bool b) ? b : fallback;
        }

        private static float GetFloat(Dictionary<string, object> d, string key, float fallback)
            => d.TryGetValue(key, out object v) ? ObjToFloat(v, fallback) : fallback;

        private static float ObjToFloat(object v, float fallback)
        {
            if (v == null) return fallback;
            if (v is double dv) return (float)dv;
            if (v is float fv) return fv;
            return float.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : fallback;
        }

        // Zero-dependency compact JSON reader
        private static void SkipWs(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        private static object ReadJsonValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) return null;
            char c = s[i];
            if (c == '{') return ReadJsonObject(s, ref i);
            if (c == '[') return ReadJsonArray(s, ref i);
            if (c == '"') return ReadJsonString(s, ref i);
            if (c == 't' && i + 4 <= s.Length) { i += 4; return true; }
            if (c == 'f' && i + 5 <= s.Length) { i += 5; return false; }
            if (c == 'n' && i + 4 <= s.Length) { i += 4; return null; }

            int start = i;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '-' || s[i] == '+' || s[i] == '.' || s[i] == 'e' || s[i] == 'E')) i++;
            string num = s.Substring(start, i - start);
            return double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) ? val : 0.0;
        }

        private static Dictionary<string, object> ReadJsonObject(string s, ref int i)
        {
            var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            i++;
            while (i < s.Length)
            {
                SkipWs(s, ref i);
                if (i >= s.Length) break;
                if (s[i] == '}') { i++; break; }
                string key = ReadJsonString(s, ref i);
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ':') i++;
                dict[key] = ReadJsonValue(s, ref i);
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') i++;
            }
            return dict;
        }

        private static List<object> ReadJsonArray(string s, ref int i)
        {
            var list = new List<object>();
            i++;
            while (i < s.Length)
            {
                SkipWs(s, ref i);
                if (i >= s.Length) break;
                if (s[i] == ']') { i++; break; }
                list.Add(ReadJsonValue(s, ref i));
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') i++;
            }
            return list;
        }

        private static string ReadJsonString(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') return "";
            i++;
            StringBuilder sb = new();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') break;
                if (c == '\\' && i < s.Length)
                {
                    char esc = s[i++];
                    sb.Append(esc switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => esc });
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
