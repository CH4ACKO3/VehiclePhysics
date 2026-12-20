#if NETFRAMEWORK
using AudioFilterBehaviour = UnityEngine.Behaviour;
#endif
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using CH4AcKO3.ImmersionCore.Audio.Backends;
using CH4AcKO3.ImmersionCore.Modules;
using CH4AcKO3.VehicleTurretStabilizer;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.ImmersionCore.Audio
{
    /// <summary>
    /// Waylith 1.7 MiniAudio hardware rendering layer: synthesizes deterministic 48 kHz procedural clips once,
    /// drives zero-GC persistent AudioSource pools from AcousticFieldSimulator snapshots, and modulates active
    /// RimWorld Sustainers with cached IAudioVoice.SetLowPass reflection.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class AcousticAudioRenderer
    {
        private const int SampleRate = 48000;
        private const int FlybySlotCount = 4;
        private const int OneShotSlotCount = 12;
        private const float ProceduralMasterGain = 0.95f;
        private const float FlybyMasterGain = 0.95f;
        public const string RealArtilleryAudioModuleId = "core.real_artillery_audio";

        private struct FlybyVoiceSlot
        {
            public GameObject Go;
            public AudioSource Source;
            public AudioLowPassFilter Lpf;
            public AudioReverbFilter Reverb;
            public AudioEchoFilter Echo;
            public AcousticClipKind LoadedKind;
            public int BoundHandle;
            public bool Active;
            public bool PausedByGame;
            public bool Warmed;
            public bool ReverbEnabled;
            public bool EchoEnabled;
            public int LastLpfBucket;
            public int LastRevBucket;
            public int LastEchoBucket;
            public float LastPitch;
        }

        private struct SpatialOneShotSlot
        {
            public GameObject Go;
            public AudioSource Source;
            public AudioLowPassFilter Lpf;
            public AudioReverbFilter Reverb;
            public AudioEchoFilter Echo;
            public AcousticClipKind LoadedKind;
            public float ClipDuration;
            public float StartRealTime;
            public float LastPitch;
            public byte Priority;
            public bool Active;
            public bool PausedByGame;
            public bool Warmed;
            public bool ReverbEnabled;
            public bool EchoEnabled;
            public int LastLpfBucket;
            public int LastRevBucket;
            public int LastEchoBucket;
        }

        private struct RankedEmitter
        {
            public int EmitterIndex;
            public float Score;
            public AcousticModulation Mod;
        }

        private static readonly AccessTools.FieldRef<AudioSource, object> RefAudioSourceVoice =
            TryFieldRef<AudioSource, object>("_voice");

        private static readonly AccessTools.FieldRef<Sustainer, List<SubSustainer>> RefSubSustainers =
            TryFieldRef<Sustainer, List<SubSustainer>>("subSustainers");

        private static readonly AccessTools.FieldRef<SubSustainer, List<SampleSustainer>> RefSamples =
            TryFieldRef<SubSustainer, List<SampleSustainer>>("samples");

        private static bool waylithFiltersResolved;
        private static Func<object, bool, float, float, bool> waylithSetLowPass;
        private static Func<object, bool, float, float, float, float, bool> waylithSetEcho;
        private static Func<AudioFilterBehaviour, object, bool, bool> applyFilterBehaviour;

        private static bool initAttempted;
        private static bool audioReady;

        private readonly struct SoundAcousticProfile
        {
            public readonly byte Flags;    // bit 0 = ImmersionCore internal, bit 1 = Explosion, bit 2 = CombatOrVehicle, bit 4 = Impact
            public readonly float Power01; // Continuous log-caliber/energy scale in [0..1]

            public SoundAcousticProfile(byte flags, float power01)
            {
                Flags = flags;
                Power01 = power01;
            }
        }

        private static GameObject hostRoot;
        private static bool inFallbackOneShot;
        private static bool soundDatabaseIndexed;
        private static readonly Dictionary<SoundDef, SoundAcousticProfile> SoundProfileCache = new(128);
        private static readonly FlybyVoiceSlot[] FlybyPool = new FlybyVoiceSlot[FlybySlotCount];
        private static readonly SpatialOneShotSlot[] OneShotPool = new SpatialOneShotSlot[OneShotSlotCount];
        private static readonly RankedEmitter[] TopEmitters = new RankedEmitter[FlybySlotCount];
        private static readonly bool[] EmitterMatched = new bool[FlybySlotCount];
        private static readonly bool[] SlotKept = new bool[FlybySlotCount];

        private static AudioClip clipSubsonicWhoosh;
        private static AudioClip clipArtilleryWhistle;
        private static AudioClip clipSupersonicCrack;
        private static AudioClip clipDistantBassThump;
        private static AudioClip clipMuffledRumbleTail;
        private static AudioClip extDistantBassThump;
        private static AudioClip extHeavyHowitzerBlast;
        private static AudioClip extMuffledRumbleTail;
        private static AudioClip clipFireCrackleLoop;
        private static AudioClip clipGunshotCrackTail;
        private static AudioClip clipSubsonicBulletWhiz;
        private static AudioClip clipRicochetPing;
        private static AudioClip clipImpactThud;
        private static AudioClip clipShellCasingClink;

        private static bool lastPausedState;

        private static AccessTools.FieldRef<TInst, TField> TryFieldRef<TInst, TField>(string fieldName)
        {
            try
            {
                return AccessTools.FieldRefAccess<TInst, TField>(fieldName);
            }
            catch
            {
                return null;
            }
        }

        private static void EnsureWaylithLpfDelegate()
        {
            if (waylithFiltersResolved)
            {
                return;
            }
            waylithFiltersResolved = true;

            try
            {
                Type voiceIface = AccessTools.TypeByName("Waylith.Audio.IAudioVoice");
                if (voiceIface == null)
                {
                    return;
                }

                MethodInfo mLpf = voiceIface.GetMethod("SetLowPass", new[] { typeof(bool), typeof(float), typeof(float) });
                if (mLpf != null)
                {
                    ParameterExpression pVoice = Expression.Parameter(typeof(object), "voice");
                    ParameterExpression pEnabled = Expression.Parameter(typeof(bool), "enabled");
                    ParameterExpression pCutoff = Expression.Parameter(typeof(float), "cutoff");
                    ParameterExpression pQ = Expression.Parameter(typeof(float), "q");
                    MethodCallExpression call = Expression.Call(Expression.Convert(pVoice, voiceIface), mLpf, pEnabled, pCutoff, pQ);
                    waylithSetLowPass = Expression.Lambda<Func<object, bool, float, float, bool>>(
                        call, pVoice, pEnabled, pCutoff, pQ).Compile();
                }

                MethodInfo mEcho = voiceIface.GetMethod("SetEcho", new[] { typeof(bool), typeof(float), typeof(float), typeof(float), typeof(float) });
                if (mEcho != null)
                {
                    ParameterExpression pVoice = Expression.Parameter(typeof(object), "voice");
                    ParameterExpression pEnabled = Expression.Parameter(typeof(bool), "enabled");
                    ParameterExpression pDelay = Expression.Parameter(typeof(float), "delay");
                    ParameterExpression pFb = Expression.Parameter(typeof(float), "fb");
                    ParameterExpression pWet = Expression.Parameter(typeof(float), "wet");
                    ParameterExpression pDry = Expression.Parameter(typeof(float), "dry");
                    MethodCallExpression call = Expression.Call(Expression.Convert(pVoice, voiceIface), mEcho, pEnabled, pDelay, pFb, pWet, pDry);
                    waylithSetEcho = Expression.Lambda<Func<object, bool, float, float, float, float, bool>>(
                        call, pVoice, pEnabled, pDelay, pFb, pWet, pDry).Compile();
                }

                MethodInfo mApply = typeof(AudioFilterBehaviour).GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic);
                if (mApply != null)
                {
                    ParameterExpression pFilter = Expression.Parameter(typeof(AudioFilterBehaviour), "filter");
                    ParameterExpression pVoice = Expression.Parameter(typeof(object), "voice");
                    ParameterExpression pEnabled = Expression.Parameter(typeof(bool), "enabled");
                    MethodCallExpression call = Expression.Call(pFilter, mApply, Expression.Convert(pVoice, voiceIface), pEnabled);
                    applyFilterBehaviour = Expression.Lambda<Func<AudioFilterBehaviour, object, bool, bool>>(
                        call, pFilter, pVoice, pEnabled).Compile();
                }
            }
            catch
            {
                waylithSetLowPass = null;
                waylithSetEcho = null;
                applyFilterBehaviour = null;
            }
        }

        public static bool HasClip(AcousticClipKind kind)
        {
            return GetClip(kind) != null;
        }

        private static void EnsureInitialized()
        {
            if (initAttempted)
            {
                return;
            }
            initAttempted = true;

            EnsureWaylithLpfDelegate();

            try
            {
                clipSubsonicWhoosh = LoadOrSynthesizeClip("SubsonicWhoosh", SynthesizeSubsonicWhoosh);
                clipArtilleryWhistle = CreateClip("Acoustic_ArtilleryWhistle", SynthesizeArtilleryWhistle());
                clipSupersonicCrack = LoadOrSynthesizeClip("SupersonicCrack", SynthesizeSupersonicCrack);
                clipDistantBassThump = CreateClip("Acoustic_DistantBassThump", SynthesizeDistantBassThump());
                clipMuffledRumbleTail = CreateClip("Acoustic_MuffledRumbleTail", SynthesizeMuffledRumbleTail());
                clipSubsonicBulletWhiz = LoadOrSynthesizeClip("SubsonicBulletWhiz", SynthesizeSubsonicBulletWhiz);

                extDistantBassThump = TryLoadExternalClip("DistantBassThump");
                extHeavyHowitzerBlast = TryLoadExternalClip("HeavyHowitzerBlast");
                extMuffledRumbleTail = TryLoadExternalClip("MuffledRumbleTail");
                Log.Message($"[ImmersionCore.Audio] External CC0 artillery clips loaded: DistantBassThump={extDistantBassThump != null}, HeavyHowitzerBlast={extHeavyHowitzerBlast != null}, MuffledRumbleTail={extMuffledRumbleTail != null}");

                // Foley overlays use authentic user/pack .ogg/.wav recordings only (no synthetic fallback pollution).
                clipFireCrackleLoop = TryLoadExternalClip("FireCrackleLoop");
                clipGunshotCrackTail = TryLoadExternalClip("GunshotCrackTail");
                clipRicochetPing = TryLoadExternalClip("RicochetPing");
                clipImpactThud = TryLoadExternalClip("ImpactThud");
                clipShellCasingClink = TryLoadExternalClip("ShellCasingClink");

                if (clipSubsonicWhoosh == null || clipSupersonicCrack == null)
                {
                    audioReady = false;
                    return;
                }

                hostRoot = new GameObject("CH4AcKO3_AcousticAudioHost");
                UnityEngine.Object.DontDestroyOnLoad(hostRoot);

                for (int i = 0; i < FlybySlotCount; i++)
                {
                    InitFlybySlot(i);
                }

                for (int i = 0; i < OneShotSlotCount; i++)
                {
                    AcousticClipKind initialKind = i switch
                    {
                        0 or 1 or 2 or 3 => AcousticClipKind.SupersonicCrack,
                        4 or 5 => AcousticClipKind.DistantBassThump,
                        6 => AcousticClipKind.HeavyHowitzerBlast,
                        7 or 8 or 9 => AcousticClipKind.MuffledRumbleTail,
                        _ => AcousticClipKind.SubsonicBulletWhiz
                    };
                    InitOneShotSlot(i, initialKind);
                }

                audioReady = true;
            }
            catch
            {
                audioReady = false;
            }
        }

        private static AudioClip TryLoadExternalClip(string clipName)
        {
            try
            {
                return ContentFinder<AudioClip>.Get("ImmersionCore/Acoustics/" + clipName, false);
            }
            catch
            {
                return null;
            }
        }

        private static AudioClip LoadOrSynthesizeClip(string clipName, Func<float[]> synth)
        {
            AudioClip custom = TryLoadExternalClip(clipName);
            return custom != null ? custom : CreateClip("Acoustic_" + clipName, synth());
        }

        private static AudioClip CreateClip(string name, float[] samples)
        {
            AudioClip clip = AudioClip.Create(name, samples.Length, 1, SampleRate, false);
            if (clip != null)
            {
                clip.SetData(samples, 0);
            }
            return clip;
        }

        private static void InitFlybySlot(int index)
        {
            GameObject go = new GameObject("FlybyVoice_" + index);
            go.transform.SetParent(hostRoot.transform, false);

            AudioSource src = go.AddComponent<AudioSource>();
            AudioLowPassFilter lpf = go.AddComponent<AudioLowPassFilter>();
            AudioReverbFilter rev = go.AddComponent<AudioReverbFilter>();
            AudioEchoFilter echo = go.AddComponent<AudioEchoFilter>();
            ConfigureVoiceSource(src, lpf, rev, echo, clipSubsonicWhoosh);

            FlybyPool[index] = new FlybyVoiceSlot
            {
                Go = go,
                Source = src,
                Lpf = lpf,
                Reverb = rev,
                Echo = echo,
                LoadedKind = AcousticClipKind.SubsonicWhoosh,
                BoundHandle = 0,
                Active = false,
                PausedByGame = false,
                Warmed = WarmVoice(src),
                ReverbEnabled = false,
                EchoEnabled = false,
                LastLpfBucket = -1,
                LastRevBucket = -1,
                LastEchoBucket = -1
            };
        }

        private static void InitOneShotSlot(int index, AcousticClipKind initialKind)
        {
            GameObject go = new GameObject("OneShotVoice_" + index);
            go.transform.SetParent(hostRoot.transform, false);

            AudioSource src = go.AddComponent<AudioSource>();
            AudioLowPassFilter lpf = go.AddComponent<AudioLowPassFilter>();
            AudioReverbFilter rev = go.AddComponent<AudioReverbFilter>();
            AudioEchoFilter echo = go.AddComponent<AudioEchoFilter>();
            AudioClip clip = GetClip(initialKind);
            ConfigureVoiceSource(src, lpf, rev, echo, clip);

            OneShotPool[index] = new SpatialOneShotSlot
            {
                Go = go,
                Source = src,
                Lpf = lpf,
                Reverb = rev,
                Echo = echo,
                LoadedKind = initialKind,
                ClipDuration = clip != null ? clip.length : 0.25f,
                StartRealTime = 0f,
                LastPitch = 1f,
                Priority = 0,
                Active = false,
                PausedByGame = false,
                Warmed = WarmVoice(src),
                ReverbEnabled = false,
                EchoEnabled = false,
                LastLpfBucket = -1,
                LastRevBucket = -1,
                LastEchoBucket = -1
            };
        }

        private static void ConfigureVoiceSource(
            AudioSource src,
            AudioLowPassFilter lpf,
            AudioReverbFilter rev,
            AudioEchoFilter echo,
            AudioClip initialClip)
        {
            src.playOnAwake = false;
            src.loop = true;
            src.spatialBlend = 0f;
            src.dopplerLevel = 0f;
            src.bypassEffects = false;
            src.bypassListenerEffects = true;
            src.bypassReverbZones = true;
            src.priority = 64;
            src.volume = 0f;
            src.pitch = 1f;
            src.panStereo = 0f;
            src.clip = initialClip;

            lpf.cutoffFrequency = 22000f;
            lpf.lowpassResonanceQ = 1f;
            lpf.enabled = false;

            rev.enabled = false;
            InitReverbStaticDefaults(rev);
            rev.room = -1000f;
            rev.roomHF = -400f;
            rev.decayTime = 1.0f;
            rev.reflectionsLevel = -1200f;
            rev.reverbLevel = -800f;

            echo.enabled = false;
            echo.delay = 140f;
            echo.decayRatio = 0.35f;
            echo.wetMix = 0f;
            echo.dryMix = 1f;
        }

        private static bool WarmVoice(AudioSource src)
        {
            if (src == null || src.clip == null)
            {
                return false;
            }

            try
            {
                src.Play();
                src.Pause();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void RenderFrame()
        {
            EnsureInitialized();
            if (!audioReady)
            {
                return;
            }

            AcousticProbe probe = AcousticFieldSimulator.ActiveProbe;
            if (probe.Map == null)
            {
                if (!lastPausedState)
                {
                    PauseActiveVoices(true);
                    lastPausedState = true;
                }
                return;
            }

            if (probe.IsPaused != lastPausedState)
            {
                PauseActiveVoices(probe.IsPaused);
                lastPausedState = probe.IsPaused;
            }

            if (probe.IsPaused)
            {
                return;
            }

            UpdateOneShotPool();
            UpdateFlybyPool(probe);
        }

        public static void PlayImpulse(in AcousticImpulseState imp, in AcousticModulation mod)
        {
            if (imp.FallbackSoundDef != null)
            {
                PlayFallbackSoundDef(imp, mod);
                return;
            }

            EnsureInitialized();
            if (!audioReady || imp.ClipKind == AcousticClipKind.None)
            {
                return;
            }

            AudioClip clip = GetClip(imp.ClipKind);
            if (clip == null)
            {
                return;
            }

            float finalVol = Mathf.Clamp01(imp.BaseVolume * mod.VolumeMult * ProceduralMasterGain * Prefs.VolumeGame);
            if (finalVol <= 0.002f)
            {
                return;
            }

            int chosenIdx = SelectOneShotSlot(imp.ClipKind, imp.Priority);
            if (chosenIdx < 0)
            {
                return;
            }

            ref SpatialOneShotSlot slot = ref OneShotPool[chosenIdx];
            AudioSource src = slot.Source;
            if (src == null)
            {
                return;
            }

            float pitch = Mathf.Clamp(imp.BasePitch * mod.PitchMult, 0.45f, 1.85f);
            bool sameClip = slot.Warmed && slot.LoadedKind == imp.ClipKind && src.clip == clip;

            src.volume = finalVol;
            src.pitch = pitch;
            src.panStereo = mod.PanStereo;
            src.loop = true;
            src.spatialBlend = 0f;

            if (sameClip)
            {
                src.time = 0f;
                src.UnPause();
            }
            else
            {
                src.clip = clip;
                src.time = 0f;
                src.Play();
                slot.LoadedKind = imp.ClipKind;
                slot.ClipDuration = clip.length;
                slot.Warmed = true;
                slot.ReverbEnabled = false;
                slot.EchoEnabled = false;
                slot.LastLpfBucket = -1;
                slot.LastRevBucket = -1;
                slot.LastEchoBucket = -1;
            }

            bool isCannonBlastClip = imp.ClipKind == AcousticClipKind.DistantBassThump || imp.ClipKind == AcousticClipKind.HeavyHowitzerBlast;
            bool enableLpf = isCannonBlastClip
                ? (mod.OcclusionFactor >= 0.12f || (mod.Distance2D >= 32f && mod.LowPassHz < 19500f))
                : (imp.ApplyOcclusion || mod.LowPassHz < 19500f);

            ApplySlotFilters(
                src,
                slot.Lpf,
                slot.Reverb,
                slot.Echo,
                enableLpf,
                in mod,
                ref slot.ReverbEnabled,
                ref slot.EchoEnabled,
                ref slot.LastLpfBucket,
                ref slot.LastRevBucket,
                ref slot.LastEchoBucket);

            slot.StartRealTime = Time.realtimeSinceStartup;
            slot.LastPitch = pitch;
            slot.Priority = imp.Priority;
            slot.Active = true;
            slot.PausedByGame = false;
        }

        public static void ModulateSustainer(
            Sustainer sust,
            in AcousticModulation mod,
            float basePitchFactor,
            float baseVolumeFactor,
            bool applyLpf)
        {
            if (sust == null || sust.Ended)
            {
                return;
            }

            EnsureWaylithLpfDelegate();

            AcousticProbe probe = AcousticFieldSimulator.ActiveProbe;
            sust.info.pitchFactor = Mathf.Clamp(basePitchFactor * mod.PitchMult, 0.35f, 2.5f);

            bool nativeListener = WaylithNativeAudioBridge.IsAvailable;
            float aerialFactor = probe.IsPinnedTile ? 0f : AcousticFieldSimulator.SmoothStep01(4.5f, 14f, probe.VirtualHeight);
            bool fallback2D = !nativeListener && (probe.IsPinnedTile || aerialFactor >= 0.12f);

            if (fallback2D)
            {
                sust.info.volumeFactor = Mathf.Clamp(baseVolumeFactor * mod.VolumeMult, 0f, 2.2f);
            }
            else
            {
                // Keep Waylith/RimWorld 3D spatializer distance rolloff relative to active native listener, layering occlusion gain and gentle camera altitude rolloff cleanly.
                float occGain = Mathf.Lerp(1f, 0.28f, mod.OcclusionFactor);
                float height01 = probe.IsPinnedTile ? 0f : AcousticFieldSimulator.SmoothStep01(2.2f, 28f, probe.VirtualHeight);
                float heightGain = Mathf.Lerp(1f, 0.34f, height01);
                sust.info.volumeFactor = Mathf.Clamp(baseVolumeFactor * occGain * heightGain, 0f, 2.2f);
            }

            if (RefSubSustainers == null || RefSamples == null)
            {
                return;
            }

            List<SubSustainer> subs = RefSubSustainers(sust);
            if (subs == null)
            {
                return;
            }

            bool isWorldSound = !sust.info.IsOnCamera;
            IAcousticBackend backend = AcousticBackendRegistry.ActiveBackend;

            for (int i = 0; i < subs.Count; i++)
            {
                List<SampleSustainer> samples = RefSamples(subs[i]);
                if (samples == null)
                {
                    continue;
                }

                for (int j = 0; j < samples.Count; j++)
                {
                    AudioSource src = samples[j]?.source;
                    if (src == null)
                    {
                        continue;
                    }

                    if (isWorldSound)
                    {
                        if (fallback2D)
                        {
                            if (src.spatialBlend > 0.01f)
                            {
                                src.spatialBlend = 0f;
                            }
                            src.panStereo = mod.PanStereo;
                        }
                        else if (src.spatialBlend < 0.99f)
                        {
                            src.spatialBlend = 1f;
                        }
                    }

                    backend.ApplyVoiceDsp(src, in mod, isFreshOneShot: false, scheduleDelaySec: 0.0, applyReverbAndEcho: applyLpf);
                }
            }
        }

        private static FieldInfo fieldCeSharpPen;
        private static bool ceSharpPenChecked;
        private static FieldInfo fieldCeTurretAmmoSetStr;
        private static FieldInfo fieldCeTurretAmmoSetDef;
        private static bool ceTurretExtChecked;
        private static FieldInfo fieldCeAmmoUserSet;
        private static Type typeCeAmmoUserProps;
        private static bool ceAmmoUserChecked;

        private static float ReadCeSharpPen(ProjectileProperties props)
        {
            if (props == null || props.GetType().Name != "ProjectilePropertiesCE")
            {
                return 0f;
            }
            if (!ceSharpPenChecked)
            {
                ceSharpPenChecked = true;
                fieldCeSharpPen = props.GetType().GetField("armorPenetrationSharp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            try
            {
                return fieldCeSharpPen != null && fieldCeSharpPen.GetValue(props) is float v ? v : 0f;
            }
            catch
            {
                return 0f;
            }
        }

        private static string ReadCeTurretAmmoSetName(VehicleTurretDef td)
        {
            if (td?.modExtensions == null || td.modExtensions.Count == 0)
            {
                return null;
            }
            for (int i = 0; i < td.modExtensions.Count; i++)
            {
                DefModExtension ext = td.modExtensions[i];
                if (ext == null || ext.GetType().Name != "CETurretDataDefModExtension") continue;
                if (!ceTurretExtChecked)
                {
                    ceTurretExtChecked = true;
                    Type t = ext.GetType();
                    fieldCeTurretAmmoSetStr = t.GetField("ammoSet", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    fieldCeTurretAmmoSetDef = t.GetField("_ammoSet", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                try
                {
                    if (fieldCeTurretAmmoSetDef?.GetValue(ext) is Def d && !string.IsNullOrEmpty(d.defName))
                    {
                        return d.defName;
                    }
                    if (fieldCeTurretAmmoSetStr?.GetValue(ext) is string s && !string.IsNullOrEmpty(s))
                    {
                        return s;
                    }
                }
                catch { }
            }
            return null;
        }

        private static string ReadCeWeaponAmmoSetName(ThingDef wd)
        {
            if (wd?.comps == null || wd.comps.Count == 0)
            {
                return null;
            }
            if (!ceAmmoUserChecked)
            {
                ceAmmoUserChecked = true;
                typeCeAmmoUserProps = AccessTools.TypeByName("CombatExtended.CompProperties_AmmoUser");
                if (typeCeAmmoUserProps != null)
                {
                    fieldCeAmmoUserSet = typeCeAmmoUserProps.GetField("ammoSet", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
            }
            if (typeCeAmmoUserProps == null || fieldCeAmmoUserSet == null)
            {
                return null;
            }
            for (int i = 0; i < wd.comps.Count; i++)
            {
                CompProperties cp = wd.comps[i];
                if (cp != null && typeCeAmmoUserProps.IsInstanceOfType(cp))
                {
                    try
                    {
                        if (fieldCeAmmoUserSet.GetValue(cp) is Def d)
                        {
                            return d.defName;
                        }
                    }
                    catch { }
                }
            }
            return null;
        }

        private static void MergeSoundProfile(SoundDef sDef, byte flags, float power01)
        {
            if (sDef == null) return;
            if (!string.IsNullOrEmpty(sDef.defName) && sDef.defName.StartsWith("ImmersionCore_", StringComparison.Ordinal))
            {
                return;
            }
            if (SoundProfileCache.TryGetValue(sDef, out SoundAcousticProfile prev))
            {
                SoundProfileCache[sDef] = new SoundAcousticProfile((byte)(prev.Flags | flags), Mathf.Max(prev.Power01, power01));
            }
            else
            {
                SoundProfileCache[sDef] = new SoundAcousticProfile(flags, power01);
            }
        }

        private static float SafeGetDamageAmount(ProjectileProperties props)
        {
            if (props == null || props.damageDef == null) return 0f;
            try { return props.GetDamageAmount(null); } catch { return 0f; }
        }

        private static float SafeGetArmorPenetration(ProjectileProperties props)
        {
            if (props == null || props.damageDef == null) return 0f;
            try { return props.GetArmorPenetration(null); } catch { return 0f; }
        }

        private static float ComputeWeaponPower01(
            ThingDef projDef,
            string ammoSetName,
            string weaponDefName,
            string weaponLabel,
            bool isVehicleTurret,
            bool isRapidBurst)
        {
            float caliberMm = 0f;
            if (projDef != null)
            {
                caliberMm = VehicleAmmunition.Bore(projDef);
            }
            if (caliberMm <= 0f && !string.IsNullOrEmpty(ammoSetName))
            {
                caliberMm = VehicleAmmunition.Parse(ammoSetName, identifier: true);
            }
            if (caliberMm <= 0f && (!string.IsNullOrEmpty(weaponDefName) || !string.IsNullOrEmpty(weaponLabel)))
            {
                caliberMm = VehicleAmmunition.Parse(weaponLabel);
                if (caliberMm <= 0f) caliberMm = VehicleAmmunition.Parse(weaponDefName, identifier: true);
            }

            ProjectileProperties props = projDef?.projectile;
            if (caliberMm <= 0f && props != null)
            {
                bool isCe = props.GetType().Name == "ProjectilePropertiesCE";
                float dmg = SafeGetDamageAmount(props);
                float expRad = VehicleAmmunition.BlastRadius(props);
                float sharpPen = ReadCeSharpPen(props);
                float vanillaAp = isCe ? 0f : SafeGetArmorPenetration(props);

                float dmgEq = isCe ? Mathf.Pow(Mathf.Max(1f, dmg), 0.72f) * 1.15f : Mathf.Max(5.5f, dmg * 1.15f);
                float blastEq = expRad >= 0.6f ? expRad * 32f : 0f;
                float penEq = isCe ? Mathf.Sqrt(Mathf.Max(0f, sharpPen)) * 8.5f : vanillaAp * 45f;
                caliberMm = Mathf.Max(dmgEq, Mathf.Max(blastEq, penEq));
                if (isRapidBurst && expRad < 0.8f)
                {
                    caliberMm *= 0.75f;
                }
            }

            if (caliberMm <= 0f)
            {
                return isVehicleTurret ? 0.45f : 0.12f;
            }

            float power01 = Mathf.Clamp01(Mathf.Log(Mathf.Max(5.5f, caliberMm) / 5.5f) / Mathf.Log(125f / 5.5f));
            if (props != null && (VehicleAmmunition.BlastRadius(props) >= 1.8f || props.flyOverhead))
            {
                power01 = Mathf.Max(power01, 0.88f);
            }
            return power01;
        }

        private static void EnsureSoundDatabaseIndexed()
        {
            if (soundDatabaseIndexed)
            {
                return;
            }
            soundDatabaseIndexed = true;

            try
            {
                var damageDefs = DefDatabase<DamageDef>.AllDefsListForReading;
                for (int i = 0; i < damageDefs.Count; i++)
                {
                    DamageDef d = damageDefs[i];
                    if (d?.soundExplosion != null && (d.isExplosive || d == DamageDefOf.Bomb || d == DamageDefOf.Flame))
                    {
                        MergeSoundProfile(d.soundExplosion, 2 | 4, 1.0f);
                    }
                }

                var turretDefs = DefDatabase<VehicleTurretDef>.AllDefsListForReading;
                for (int i = 0; i < turretDefs.Count; i++)
                {
                    try
                    {
                        VehicleTurretDef td = turretDefs[i];
                        if (td?.shotSound == null) continue;
                        string ammoSetName = ReadCeTurretAmmoSetName(td);
                        bool isRapidBurst = false;
                        if (td.fireModes != null)
                        {
                            for (int f = 0; f < td.fireModes.Count; f++)
                            {
                                FireMode fm = td.fireModes[f];
                                if (fm != null && fm.shotsPerBurst.max >= 3 && fm.ticksBetweenShots <= 18)
                                {
                                    isRapidBurst = true;
                                    break;
                                }
                            }
                        }
                        float power01 = ComputeWeaponPower01(td.projectile, ammoSetName, td.defName, td.label, isVehicleTurret: true, isRapidBurst);
                        MergeSoundProfile(td.shotSound, 4, power01);
                    }
                    catch { }
                }

                var thingDefs = DefDatabase<ThingDef>.AllDefsListForReading;
                for (int i = 0; i < thingDefs.Count; i++)
                {
                    try
                    {
                        ThingDef wd = thingDefs[i];
                        if (wd?.Verbs == null || wd.Verbs.Count == 0) continue;
                        string ammoSetName = ReadCeWeaponAmmoSetName(wd);
                        for (int v = 0; v < wd.Verbs.Count; v++)
                        {
                            VerbProperties vp = wd.Verbs[v];
                            if (vp?.soundCast == null) continue;
                            bool isRapidBurst = vp.burstShotCount >= 3 && vp.ticksBetweenBurstShots <= 15;
                            float power01 = ComputeWeaponPower01(vp.defaultProjectile, ammoSetName, wd.defName, wd.label, isVehicleTurret: false, isRapidBurst);
                            MergeSoundProfile(vp.soundCast, 4, power01);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[ImmersionCore.Audio] Sound database indexing skipped: {ex.Message}");
            }
        }

        private static SoundAcousticProfile ResolveSoundProfile(SoundDef sDef)
        {
            if (sDef == null)
            {
                return default;
            }
            EnsureSoundDatabaseIndexed();
            if (SoundProfileCache.TryGetValue(sDef, out SoundAcousticProfile cached))
            {
                return cached;
            }

            byte flags = 0;
            float power01 = 0f;
            string dn = sDef.defName;
            if (!string.IsNullOrEmpty(dn))
            {
                if (dn.StartsWith("ImmersionCore_", StringComparison.Ordinal))
                {
                    flags |= 1;
                }
                else
                {
                    if (dn.IndexOf("Explosion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Bomb", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Mortar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Grenade", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Mine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Shelling", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        flags |= 2 | 4;
                        power01 = 0.95f;
                    }
                    if (dn.IndexOf("Impact", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Hit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Ricochet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Deflect", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        flags |= 16 | 4;
                    }
                    if ((flags & (2 | 16)) != 0 ||
                        dn.IndexOf("Shot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Gun", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Fire", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Cannon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Artillery", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Turret", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Vehicle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Engine", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        flags |= 4;
                        if (power01 <= 0f)
                        {
                            float cal = VehicleAmmunition.Parse(dn, identifier: true);
                            if (cal > 0f)
                            {
                                power01 = Mathf.Clamp01(Mathf.Log(Mathf.Max(5.5f, cal) / 5.5f) / Mathf.Log(125f / 5.5f));
                            }
                        }
                    }
                }
            }

            var resolved = new SoundAcousticProfile(flags, power01);
            SoundProfileCache[sDef] = resolved;
            return resolved;
        }

        internal static bool PrepareWorldOneShot(
            SubSoundDef def,
            ref SoundInfo info,
            out AcousticModulation mod,
            out double propagationDelaySec,
            out float acousticPower01)
        {
            mod = default;
            propagationDelaySec = 0.0;
            acousticPower01 = 0f;
            if (def == null || def.onCamera || info.IsOnCamera || !info.Maker.IsValid)
            {
                return false;
            }

            SoundAcousticProfile prof = ResolveSoundProfile(def.parentDef);
            if ((prof.Flags & 1) != 0)
            {
                return false;
            }

            AcousticProbe probe = AcousticFieldSimulator.ActiveProbe;
            Map map = info.Maker.Map;
            if (map == null || probe.Map == null || map != probe.Map)
            {
                return false;
            }

            bool isExplosion = (prof.Flags & 2) != 0;
            bool isBulletImpact = (prof.Flags & 16) != 0 && !isExplosion;
            bool isCombatOrVehicle = (prof.Flags & 4) != 0 || prof.Power01 >= 0.30f;
            acousticPower01 = isExplosion ? 1.0f : prof.Power01;
            float heavyT = Mathf.Clamp01((acousticPower01 - 0.32f) / 0.68f);

            float defMin = Mathf.Max(6f, def.distRange.min);
            float defMax = def.distRange.max > 1f ? def.distRange.max : 60f;
            float aerialFactor = probe.IsPinnedTile ? 0f : AcousticFieldSimulator.SmoothStep01(4.5f, 14f, probe.VirtualHeight);

            float effRef;
            float effMax;
            if (isExplosion || isCombatOrVehicle || defMax > 45f)
            {
                effRef = Mathf.Lerp(Mathf.Clamp(defMin * 1.15f, 22f, 44f), 64f, aerialFactor);
                effMax = Mathf.Max(defMax * 1.45f, 260f);
            }
            else
            {
                effRef = Mathf.Clamp(defMin * 0.9f, 8f, 22f);
                effMax = Mathf.Clamp(defMax * 1.25f, 20f, 65f);
            }

            Vector3 pos3 = info.Maker.CenterVector3;
            Vector2 posXZ = new(pos3.x, pos3.z);

            mod = AcousticBackendRegistry.ActiveBackend.EvaluateSource(
                probe,
                posXZ,
                Vector2.zero,
                Mathf.Max(0.8f, pos3.y),
                0f,
                1f,
                1f,
                effRef,
                effMax,
                true,
                isExplosion,
                out propagationDelaySec);

            if (inFallbackOneShot)
            {
                return true;
            }

            bool nativeListener = WaylithNativeAudioBridge.IsAvailable;
            float cannonBoost = 1f;
            if (heavyT > 0.01f)
            {
                float defMaxVol = def.volumeRange.max > 1f ? def.volumeRange.max : 50f;
                float targetVol = Mathf.Lerp(74f, 96f, heavyT);
                float maxBoost = Mathf.Lerp(1.35f, 2.40f, heavyT);
                if (defMaxVol < targetVol)
                {
                    cannonBoost = Mathf.Clamp(targetVol / Mathf.Max(20f, defMaxVol), 1.0f, maxBoost);
                }
            }

            if (!nativeListener && (probe.IsPinnedTile || aerialFactor >= 0.12f))
            {
                info.volumeFactor = Mathf.Clamp(info.volumeFactor * mod.VolumeMult * cannonBoost, 0f, 2.6f);
            }
            else
            {
                // Waylith native SetListener handles true 3D attenuation relative to active probe/capped aerial height;
                // layer natural wall/room occlusion, vacuum damping, and continuous power-scaled dry rolloff on top.
                float dryDistGain;
                if (isExplosion || isBulletImpact)
                {
                    dryDistGain = 1.0f;
                }
                else
                {
                    float farFloor = Mathf.Lerp(Mathf.Lerp(0.48f, 0.80f, aerialFactor), 0.86f, heavyT);
                    float rollStart = Mathf.Lerp(26f, 35f, heavyT);
                    float rollSpan = Mathf.Lerp(70f, 110f, heavyT);
                    dryDistGain = Mathf.Lerp(1.0f, farFloor, Mathf.Clamp01((mod.Distance2D - rollStart) / rollSpan));
                }
                float occFloor = isExplosion ? 0.52f : (isBulletImpact ? 0.45f : Mathf.Lerp(0.34f, 0.50f, heavyT));
                float occGain = Mathf.Lerp(1f, occFloor, mod.OcclusionFactor);
                float vacGain = mod.Vacuum01 > 0.05f ? Mathf.Lerp(1f, 0.06f, mod.Vacuum01) : 1f;
                float height01 = probe.IsPinnedTile ? 0f : AcousticFieldSimulator.SmoothStep01(2.2f, 28f, probe.VirtualHeight);
                float heightGain = isExplosion
                    ? Mathf.Lerp(1f, 0.56f, height01)
                    : (isCombatOrVehicle
                        ? Mathf.Lerp(1f, Mathf.Lerp(0.42f, 0.56f, heavyT), height01)
                        : Mathf.Lerp(1f, 0.30f, height01));
                info.volumeFactor = Mathf.Clamp(info.volumeFactor * dryDistGain * occGain * vacGain * heightGain * cannonBoost, 0f, 2.6f);
            }

            return true;
        }

        internal static void ApplyWorldOneShot(AudioSource src, in AcousticModulation mod, double scheduleDelaySec, float acousticPower01)
        {
            if (src == null)
            {
                return;
            }

            EnsureWaylithLpfDelegate();

            float heavyT = Mathf.Clamp01((acousticPower01 - 0.32f) / 0.68f);
            if (heavyT > 0.01f)
            {
                src.minDistance = Mathf.Lerp(18f, 36f, heavyT);
                src.maxDistance = Mathf.Lerp(115f, 185f, heavyT);
            }

            AcousticProbe probe = AcousticFieldSimulator.ActiveProbe;
            AcousticModulation effMod = (acousticPower01 >= 0.40f && mod.Distance3D < 32f && (probe.IsPinnedTile || probe.VirtualHeight < 8f) && mod.OcclusionFactor < 0.15f && mod.LowPassHz < 21900f)
                ? new AcousticModulation(
                    mod.PitchMult,
                    mod.VolumeMult,
                    mod.PanStereo,
                    22000f,
                    mod.Distance2D,
                    mod.Distance3D,
                    mod.OcclusionFactor,
                    mod.Environment,
                    mod.ReverbWet,
                    mod.ReverbDecaySec,
                    mod.EchoDelayMs,
                    mod.EchoWet,
                    mod.Vacuum01)
                : mod;

            bool nativeListener = WaylithNativeAudioBridge.IsAvailable;
            float aerialFactor = probe.IsPinnedTile ? 0f : AcousticFieldSimulator.SmoothStep01(4.5f, 14f, probe.VirtualHeight);
            if (!nativeListener && (probe.IsPinnedTile || aerialFactor >= 0.12f))
            {
                if (src.spatialBlend > 0.01f)
                {
                    src.spatialBlend = 0f;
                }
                src.panStereo = effMod.PanStereo;
            }

            AcousticBackendRegistry.ActiveBackend.ApplyVoiceDsp(
                src,
                in effMod,
                isFreshOneShot: true,
                scheduleDelaySec: scheduleDelaySec,
                applyReverbAndEcho: true);
        }

        public static void ResetAllVoices()
        {
            if (!audioReady)
            {
                return;
            }

            for (int i = 0; i < FlybySlotCount; i++)
            {
                ref FlybyVoiceSlot slot = ref FlybyPool[i];
                if (slot.Source != null)
                {
                    slot.Source.volume = 0f;
                    slot.Source.Pause();
                }
                slot.BoundHandle = 0;
                slot.Active = false;
                slot.PausedByGame = false;
            }

            for (int i = 0; i < OneShotSlotCount; i++)
            {
                ref SpatialOneShotSlot slot = ref OneShotPool[i];
                if (slot.Source != null)
                {
                    slot.Source.volume = 0f;
                    slot.Source.Pause();
                }
                slot.Active = false;
                slot.PausedByGame = false;
                slot.Priority = 0;
            }

            lastPausedState = false;
        }

        private static void PauseActiveVoices(bool pause)
        {
            for (int i = 0; i < FlybySlotCount; i++)
            {
                ref FlybyVoiceSlot slot = ref FlybyPool[i];
                if (!slot.Active || slot.Source == null)
                {
                    continue;
                }

                if (pause)
                {
                    slot.Source.Pause();
                    slot.PausedByGame = true;
                }
                else if (slot.PausedByGame)
                {
                    slot.Source.UnPause();
                    slot.PausedByGame = false;
                }
            }

            for (int i = 0; i < OneShotSlotCount; i++)
            {
                ref SpatialOneShotSlot slot = ref OneShotPool[i];
                if (!slot.Active || slot.Source == null)
                {
                    continue;
                }

                if (pause)
                {
                    slot.Source.Pause();
                    slot.PausedByGame = true;
                }
                else if (slot.PausedByGame)
                {
                    slot.Source.UnPause();
                    slot.PausedByGame = false;
                }
            }
        }

        private static void UpdateOneShotPool()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < OneShotSlotCount; i++)
            {
                ref SpatialOneShotSlot slot = ref OneShotPool[i];
                if (!slot.Active || slot.Source == null)
                {
                    continue;
                }

                float stopThreshold = Mathf.Max(0.05f, slot.ClipDuration - 0.02f);
                float elapsedWall = (now - slot.StartRealTime) * Mathf.Max(0.25f, slot.LastPitch);
                if (elapsedWall >= stopThreshold || (elapsedWall >= 0.08f && slot.Source.time >= stopThreshold))
                {
                    slot.Source.volume = 0f;
                    slot.Source.Pause();
                    slot.Source.time = 0f;
                    slot.Active = false;
                    slot.PausedByGame = false;
                    slot.Priority = 0;
                }
            }
        }

        private static void UpdateFlybyPool(in AcousticProbe probe)
        {
            int topCount = 0;
            int activeMapId = probe.Map.uniqueID;
            AcousticEmitterState[] emitters = AcousticFieldSimulator.MovingEmitters;

            // Pass 1: fast 2D distance pre-ranking so we evaluate room/wall occlusion ONLY on the Top 4 winning flyby emitters.
            for (int i = 0; i < AcousticFieldSimulator.MaxMovingEmitters; i++)
            {
                ref readonly AcousticEmitterState em = ref emitters[i];
                if (!em.Active || em.MapId != activeMapId || em.ClipKind == AcousticClipKind.None)
                {
                    continue;
                }

                float dx = em.PosXZ.x - probe.PosXZ.x;
                float dz = em.PosXZ.y - probe.PosXZ.y;
                float dist2DSq = dx * dx + dz * dz;
                if (dist2DSq > probe.CullRadiusSq)
                {
                    continue;
                }

                float approxDist = Mathf.Sqrt(dist2DSq);
                float approxAudible = em.BaseVolume / (1f + Mathf.Pow(approxDist / Mathf.Max(1f, em.RefDist), 1.05f));
                if (approxAudible <= 0.004f)
                {
                    continue;
                }

                float score = em.PriorityScore + approxAudible * 18f;
                if (topCount < FlybySlotCount)
                {
                    int idx = topCount++;
                    TopEmitters[idx] = new RankedEmitter { EmitterIndex = i, Score = score };
                    while (idx > 0 && TopEmitters[idx].Score > TopEmitters[idx - 1].Score)
                    {
                        (TopEmitters[idx - 1], TopEmitters[idx]) = (TopEmitters[idx], TopEmitters[idx - 1]);
                        idx--;
                    }
                }
                else if (score > TopEmitters[FlybySlotCount - 1].Score)
                {
                    int pos = FlybySlotCount - 1;
                    TopEmitters[pos] = new RankedEmitter { EmitterIndex = i, Score = score };
                    while (pos > 0 && TopEmitters[pos].Score > TopEmitters[pos - 1].Score)
                    {
                        (TopEmitters[pos - 1], TopEmitters[pos]) = (TopEmitters[pos], TopEmitters[pos - 1]);
                        pos--;
                    }
                }
            }

            // Pass 2: run full acoustic occlusion + Doppler evaluation ONLY on the top candidates.
            int keptCount = 0;
            for (int t = 0; t < topCount; t++)
            {
                int emIdx = TopEmitters[t].EmitterIndex;
                ref readonly AcousticEmitterState em = ref emitters[emIdx];
                AcousticModulation mod = AcousticFieldSimulator.EvaluatePointAtProbe(
                    probe,
                    em.PosXZ,
                    em.VelXZ,
                    em.Height,
                    em.DopplerScale,
                    0.55f,
                    1.62f,
                    em.RefDist,
                    em.MaxDist,
                    em.ClipKind != AcousticClipKind.ArtilleryWhistle && em.ClipKind != AcousticClipKind.SubsonicWhoosh && em.Height < 4.5f,
                    false);

                if (em.BaseVolume * mod.VolumeMult <= 0.004f)
                {
                    continue;
                }

                TopEmitters[keptCount++] = new RankedEmitter
                {
                    EmitterIndex = emIdx,
                    Score = TopEmitters[t].Score,
                    Mod = mod
                };
            }
            topCount = keptCount;

            for (int i = 0; i < FlybySlotCount; i++)
            {
                EmitterMatched[i] = false;
                SlotKept[i] = false;
            }

            // First pass: keep existing BoundHandle -> slot affinity so moving sounds never jump slots.
            for (int t = 0; t < topCount; t++)
            {
                int handle = emitters[TopEmitters[t].EmitterIndex].Handle;
                for (int s = 0; s < FlybySlotCount; s++)
                {
                    if (FlybyPool[s].Active && FlybyPool[s].BoundHandle == handle)
                    {
                        EmitterMatched[t] = true;
                        SlotKept[s] = true;
                        DriveFlybySlot(ref FlybyPool[s], in emitters[TopEmitters[t].EmitterIndex], in TopEmitters[t].Mod);
                        break;
                    }
                }
            }

            // Pause any slots that lost their emitter this frame.
            for (int s = 0; s < FlybySlotCount; s++)
            {
                if (!SlotKept[s] && FlybyPool[s].Active)
                {
                    if (FlybyPool[s].Source != null)
                    {
                        FlybyPool[s].Source.volume = 0f;
                        FlybyPool[s].Source.Pause();
                    }
                    FlybyPool[s].Active = false;
                    FlybyPool[s].BoundHandle = 0;
                    FlybyPool[s].PausedByGame = false;
                }
            }

            // Second pass: assign remaining top emitters to free slots (preferring matching LoadedKind).
            for (int t = 0; t < topCount; t++)
            {
                if (EmitterMatched[t])
                {
                    continue;
                }

                ref readonly AcousticEmitterState em = ref emitters[TopEmitters[t].EmitterIndex];
                int chosenSlot = -1;
                for (int s = 0; s < FlybySlotCount; s++)
                {
                    if (!FlybyPool[s].Active)
                    {
                        if (FlybyPool[s].LoadedKind == em.ClipKind)
                        {
                            chosenSlot = s;
                            break;
                        }
                        if (chosenSlot < 0)
                        {
                            chosenSlot = s;
                        }
                    }
                }

                if (chosenSlot >= 0)
                {
                    DriveFlybySlot(ref FlybyPool[chosenSlot], in em, in TopEmitters[t].Mod);
                }
            }
        }

        private static void DriveFlybySlot(
            ref FlybyVoiceSlot slot,
            in AcousticEmitterState em,
            in AcousticModulation mod)
        {
            AudioSource src = slot.Source;
            AudioClip clip = GetClip(em.ClipKind);
            if (src == null || clip == null)
            {
                return;
            }

            float finalVol = Mathf.Clamp01(em.BaseVolume * mod.VolumeMult * FlybyMasterGain * Prefs.VolumeGame);
            float rawPitch = Mathf.Clamp(em.BasePitch * mod.PitchMult, 0.45f, 1.85f);

            bool wasActive = slot.Active;
            bool sameClip = slot.Warmed && slot.LoadedKind == em.ClipKind && src.clip == clip;
            float pitch = (wasActive && !slot.PausedByGame && slot.LastPitch > 0.1f)
                ? Mathf.Lerp(slot.LastPitch, rawPitch, 0.25f)
                : rawPitch;

            src.volume = finalVol;
            src.pitch = pitch;
            src.panStereo = mod.PanStereo;
            src.loop = true;
            src.spatialBlend = 0f;

            if (!wasActive || !sameClip || slot.PausedByGame)
            {
                if (sameClip)
                {
                    if (!wasActive)
                    {
                        src.time = 0f;
                    }
                    src.UnPause();
                }
                else
                {
                    src.clip = clip;
                    src.time = 0f;
                    src.Play();
                    slot.LoadedKind = em.ClipKind;
                    slot.Warmed = true;
                    slot.ReverbEnabled = false;
                    slot.EchoEnabled = false;
                    slot.LastLpfBucket = -1;
                    slot.LastRevBucket = -1;
                    slot.LastEchoBucket = -1;
                }
            }

            ApplySlotFilters(
                src,
                slot.Lpf,
                slot.Reverb,
                slot.Echo,
                mod.LowPassHz < 19500f,
                in mod,
                ref slot.ReverbEnabled,
                ref slot.EchoEnabled,
                ref slot.LastLpfBucket,
                ref slot.LastRevBucket,
                ref slot.LastEchoBucket);

            slot.BoundHandle = em.Handle;
            slot.Active = true;
            slot.PausedByGame = false;
            slot.LastPitch = pitch;
        }

        private static int SelectOneShotSlot(AcousticClipKind kind, byte priority)
        {
            int anyFree = -1;
            int lowestIdx = -1;
            byte lowestPriority = byte.MaxValue;
            float oldestStart = float.MaxValue;

            for (int i = 0; i < OneShotSlotCount; i++)
            {
                ref readonly SpatialOneShotSlot s = ref OneShotPool[i];
                if (!s.Active)
                {
                    if (s.LoadedKind == kind)
                    {
                        return i;
                    }
                    if (anyFree < 0)
                    {
                        anyFree = i;
                    }
                    continue;
                }

                if (s.Priority < lowestPriority || (s.Priority == lowestPriority && s.StartRealTime < oldestStart))
                {
                    lowestPriority = s.Priority;
                    oldestStart = s.StartRealTime;
                    lowestIdx = i;
                }
            }

            if (anyFree >= 0)
            {
                return anyFree;
            }

            return priority >= lowestPriority ? lowestIdx : -1;
        }

        private static void PlayFallbackSoundDef(in AcousticImpulseState imp, in AcousticModulation mod)
        {
            AcousticProbe probe = AcousticFieldSimulator.ActiveProbe;
            Map map = probe.Map;
            if (map == null || imp.MapId != map.uniqueID)
            {
                return;
            }

            IntVec3 targetCell = probe.IsPinnedTile
                ? (Find.CameraDriver != null ? Find.CameraDriver.MapPosition : probe.PinnedCell)
                : new IntVec3(
                    Mathf.Clamp(Mathf.FloorToInt(imp.PosXZ.x), 0, map.Size.x - 1),
                    0,
                    Mathf.Clamp(Mathf.FloorToInt(imp.PosXZ.y), 0, map.Size.z - 1));

            if (!targetCell.InBounds(map))
            {
                return;
            }

            SoundInfo info = SoundInfo.InMap(new TargetInfo(targetCell, map), MaintenanceType.None);
            info.pitchFactor = Mathf.Clamp(imp.BasePitch * mod.PitchMult, 0.55f, 1.55f);
            info.volumeFactor = probe.IsPinnedTile
                ? Mathf.Clamp(imp.BaseVolume * mod.VolumeMult, 0.02f, 1.45f)
                : Mathf.Clamp(imp.BaseVolume * Mathf.Lerp(1f, 0.35f, mod.OcclusionFactor), 0.05f, 1.45f);

            try
            {
                inFallbackOneShot = true;
                imp.FallbackSoundDef.PlayOneShot(info);
            }
            finally
            {
                inFallbackOneShot = false;
            }
        }

        private static void ApplySlotFilters(
            AudioSource src,
            AudioLowPassFilter lpf,
            AudioReverbFilter rev,
            AudioEchoFilter echo,
            bool enableLpf,
            in AcousticModulation mod,
            ref bool reverbWasEnabled,
            ref bool echoWasEnabled,
            ref int lastLpfBucket,
            ref int lastRevBucket,
            ref int lastEchoBucket)
        {
            float clampedHz = Mathf.Clamp(mod.LowPassHz, 320f, 22000f);
            int lpfBucket = enableLpf ? 1 + Mathf.RoundToInt(clampedHz * 0.02f) : 0;

            object voice = src != null && RefAudioSourceVoice != null ? RefAudioSourceVoice(src) : null;
            if (lpfBucket != lastLpfBucket)
            {
                lastLpfBucket = lpfBucket;
                if (lpf != null)
                {
                    lpf.enabled = enableLpf;
                    if (enableLpf)
                    {
                        lpf.cutoffFrequency = clampedHz;
                        lpf.lowpassResonanceQ = 1f;
                    }
                }
                if (voice != null)
                {
                    waylithSetLowPass?.Invoke(voice, enableLpf, clampedHz, 0.707f);
                }
            }

            if (voice == null)
            {
                return;
            }

            bool enableRev = mod.ReverbWet >= 0.04f && mod.ReverbDecaySec >= 0.20f;
            int revBucket = enableRev ? 1 + (Mathf.RoundToInt(mod.ReverbWet * 25f) << 8) + Mathf.RoundToInt(mod.ReverbDecaySec * 10f) : 0;
            if (rev != null && applyFilterBehaviour != null && revBucket != lastRevBucket)
            {
                lastRevBucket = revBucket;
                if (enableRev)
                {
                    ConfigureReverbFilter(rev, mod.ReverbWet, mod.ReverbDecaySec);
                    applyFilterBehaviour(rev, voice, true);
                    reverbWasEnabled = true;
                }
                else if (reverbWasEnabled)
                {
                    rev.enabled = false;
                    applyFilterBehaviour(rev, voice, false);
                    reverbWasEnabled = false;
                }
            }

            bool enableEcho = mod.EchoWet >= 0.04f && mod.EchoDelayMs >= 10f;
            float delay = enableEcho ? Mathf.Clamp(mod.EchoDelayMs, 10f, 500f) : 120f;
            float wet = enableEcho ? Mathf.Clamp01(mod.EchoWet) : 0f;
            int echoBucket = enableEcho ? 1 + (Mathf.RoundToInt(wet * 25f) << 8) + Mathf.RoundToInt(delay * 0.25f) : 0;
            if (waylithSetEcho != null && echoBucket != lastEchoBucket)
            {
                lastEchoBucket = echoBucket;
                if (enableEcho)
                {
                    if (echo != null)
                    {
                        echo.delay = delay;
                        echo.decayRatio = 0.36f;
                        echo.wetMix = wet;
                        echo.dryMix = 1f;
                    }
                    waylithSetEcho(voice, true, delay, 0.36f, wet, 1f);
                    echoWasEnabled = true;
                }
                else if (echoWasEnabled)
                {
                    if (echo != null) echo.enabled = false;
                    waylithSetEcho(voice, false, 120f, 0.35f, 0f, 1f);
                    echoWasEnabled = false;
                }
            }
        }

        private static void InitReverbStaticDefaults(AudioReverbFilter rev)
        {
            if (rev == null) return;
            rev.dryLevel = 0f;
            rev.roomLF = 0f;
            rev.decayHFRatio = 0.62f;
            rev.reflectionsDelay = 0.012f;
            rev.reverbDelay = 0.025f;
            rev.hfReference = 5000f;
            rev.lfReference = 250f;
            rev.diffusion = 90f;
            rev.density = 95f;
        }

        private static void ConfigureReverbFilter(AudioReverbFilter rev, float wet, float decaySec)
        {
            float w = Mathf.Clamp01(wet);
            rev.room = Mathf.Lerp(-2400f, -150f, w);
            rev.roomHF = Mathf.Lerp(-800f, -250f, w);
            rev.decayTime = Mathf.Clamp(decaySec, 0.25f, 3.0f);
            rev.reflectionsLevel = Mathf.Lerp(-2000f, -280f, w);
            rev.reverbLevel = Mathf.Lerp(-1200f, 280f, w);
        }

        private static AudioClip GetClip(AcousticClipKind kind)
        {
            bool useRealArtillery = ImmersionModuleRegistry.IsEnabled(RealArtilleryAudioModuleId);
            return kind switch
            {
                AcousticClipKind.SubsonicWhoosh => clipSubsonicWhoosh,
                AcousticClipKind.ArtilleryWhistle => clipArtilleryWhistle,
                AcousticClipKind.SupersonicCrack => clipSupersonicCrack,
                AcousticClipKind.DistantBassThump => (useRealArtillery && extDistantBassThump != null) ? extDistantBassThump : clipDistantBassThump,
                AcousticClipKind.HeavyHowitzerBlast => (useRealArtillery && extHeavyHowitzerBlast != null) ? extHeavyHowitzerBlast : ((useRealArtillery && extDistantBassThump != null) ? extDistantBassThump : clipDistantBassThump),
                AcousticClipKind.MuffledRumbleTail => (useRealArtillery && extMuffledRumbleTail != null) ? extMuffledRumbleTail : clipMuffledRumbleTail,
                AcousticClipKind.FireCrackleLoop => clipFireCrackleLoop,
                AcousticClipKind.GunshotCrackTail => clipGunshotCrackTail,
                AcousticClipKind.SubsonicBulletWhiz => clipSubsonicBulletWhiz,
                AcousticClipKind.RicochetPing => clipRicochetPing,
                AcousticClipKind.ImpactThud => clipImpactThud,
                AcousticClipKind.ShellCasingClink => clipShellCasingClink,
                _ => null
            };
        }

        // ==================== DETERMINISTIC 48 KHZ PROCEDURAL SYNTHESIS ====================

        private static uint NextRng(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return state;
        }

        private static float NextWhite(ref uint state)
        {
            return (NextRng(ref state) & 0x00FFFFFFu) * (2f / 16777215f) - 1f;
        }

        private static void CrossfadeLoopSeam(float[] buf, int fadeSamples)
        {
            int n = buf.Length;
            int f = Math.Min(fadeSamples, n / 4);
            for (int i = 0; i < f; i++)
            {
                float t = i / (float)f;
                float a = Mathf.Sin(t * Mathf.PI * 0.5f);
                float b = Mathf.Cos(t * Mathf.PI * 0.5f);
                int tailIdx = n - f + i;
                float blended = buf[i] * a + buf[tailIdx] * b;
                buf[i] = blended;
                buf[tailIdx] = blended;
            }
        }

        private static void NormalizePeak(float[] buf, float targetPeak)
        {
            float peak = 0f;
            for (int i = 0; i < buf.Length; i++)
            {
                float a = Mathf.Abs(buf[i]);
                if (a > peak) peak = a;
            }
            if (peak > 1e-5f)
            {
                float scale = targetPeak / peak;
                for (int i = 0; i < buf.Length; i++)
                {
                    buf[i] *= scale;
                }
            }
        }

        private static float[] SynthesizeSubsonicWhoosh()
        {
            const int warmup = 4096;
            const int n = SampleRate * 9 / 2; // 4.5s stationary frequency-driven aerodynamic carrier for cannons/autocannons
            float[] buf = new float[n];
            uint rng = 0x51A7B3D1u;

            float b0 = 0f, b1 = 0f, b2 = 0f;
            float lp1 = 0f, lp2 = 0f, hpPrevIn = 0f, hpPrevOut = 0f;
            float rushLp = 0f;

            // Biquad 1: lower/heavier cannon & autocannon shell rush formant (460 Hz, Q = 6.5)
            float w1 = 2f * Mathf.PI * 460f / SampleRate;
            float alpha1 = Mathf.Sin(w1) / (2f * 6.5f);
            float bq1B0 = alpha1 / (1f + alpha1);
            float bq1B2 = -bq1B0;
            float bq1A1 = (-2f * Mathf.Cos(w1)) / (1f + alpha1);
            float bq1A2 = (1f - alpha1) / (1f + alpha1);
            float q1x1 = 0f, q1x2 = 0f, q1y1 = 0f, q1y2 = 0f;

            // Biquad 2: upper air-shear overtone (920 Hz, Q = 8.0)
            float w2 = 2f * Mathf.PI * 920f / SampleRate;
            float alpha2 = Mathf.Sin(w2) / (2f * 8.0f);
            float bq2B0 = alpha2 / (1f + alpha2);
            float bq2B2 = -bq2B0;
            float bq2A1 = (-2f * Mathf.Cos(w2)) / (1f + alpha2);
            float bq2A2 = (1f - alpha2) / (1f + alpha2);
            float q2x1 = 0f, q2x2 = 0f, q2y1 = 0f, q2y2 = 0f;

            for (int i = -warmup; i < n; i++)
            {
                float w = NextWhite(ref rng);

                // Paul Kellet pink noise filter
                b0 = 0.99765f * b0 + w * 0.099046f;
                b1 = 0.96300f * b1 + w * 0.2965164f;
                b2 = 0.57000f * b2 + w * 1.0526913f;
                float pink = (b0 + b1 + b2 + w * 0.1848f) * 0.25f;

                float r1 = bq1B0 * pink + bq1B2 * q1x2 - bq1A1 * q1y1 - bq1A2 * q1y2;
                q1x2 = q1x1; q1x1 = pink;
                q1y2 = q1y1; q1y1 = r1;

                float r2 = bq2B0 * pink + bq2B2 * q2x2 - bq2A1 * q2y1 - bq2A2 * q2y2;
                q2x2 = q2x1; q2x1 = pink;
                q2y2 = q2y1; q2y1 = r2;

                // Bandpass 140..1150 Hz
                float hp = 0.982f * (hpPrevOut + pink - hpPrevIn);
                hpPrevIn = pink;
                hpPrevOut = hp;
                lp1 += 0.14f * (hp - lp1);
                lp2 += 0.14f * (lp1 - lp2);

                // Low air rush (< 180 Hz)
                rushLp += 0.022f * (pink - rushLp);

                if (i >= 0)
                {
                    float carrierSine = Mathf.Sin(2f * Mathf.PI * 460f * (i / (float)SampleRate)) * 0.04f;
                    buf[i] = r1 * 2.2f + r2 * 1.1f + carrierSine + lp2 * 0.78f + rushLp * 0.50f;
                }
            }

            CrossfadeLoopSeam(buf, 4800);
            NormalizePeak(buf, 0.82f);
            return buf;
        }

        private static float[] SynthesizeArtilleryWhistle()
        {
            const int warmup = 4096;
            const int n = SampleRate * 5; // 5.0s stationary frequency-driven aerodynamic carrier (never loops over normal descent)
            float[] buf = new float[n];
            uint rng = 0x9C4E21F7u;

            // Stationary pink-noise excited aerodynamic resonant formants + pure continuous-phase carrier, zero tremolo LFO
            float b0 = 0f, b1 = 0f, b2 = 0f;
            float lp1 = 0f, lp2 = 0f, hpIn = 0f, hpOut = 0f;
            float subLp1 = 0f, subLp2 = 0f;

            // Biquad 1: primary incoming shell air-whistle formant (820 Hz, Q = 11.0)
            float w1 = 2f * Mathf.PI * 820f / SampleRate;
            float alpha1 = Mathf.Sin(w1) / (2f * 11.0f);
            float bq1B0 = alpha1 / (1f + alpha1);
            float bq1B2 = -bq1B0;
            float bq1A1 = (-2f * Mathf.Cos(w1)) / (1f + alpha1);
            float bq1A2 = (1f - alpha1) / (1f + alpha1);
            float q1x1 = 0f, q1x2 = 0f, q1y1 = 0f, q1y2 = 0f;

            // Biquad 2: upper air-shear whistle overtone (1380 Hz, Q = 13.0)
            float w2 = 2f * Mathf.PI * 1380f / SampleRate;
            float alpha2 = Mathf.Sin(w2) / (2f * 13.0f);
            float bq2B0 = alpha2 / (1f + alpha2);
            float bq2B2 = -bq2B0;
            float bq2A1 = (-2f * Mathf.Cos(w2)) / (1f + alpha2);
            float bq2A2 = (1f - alpha2) / (1f + alpha2);
            float q2x1 = 0f, q2x2 = 0f, q2y1 = 0f, q2y2 = 0f;

            for (int i = -warmup; i < n; i++)
            {
                float w = NextWhite(ref rng);

                // Paul Kellet pink noise
                b0 = 0.99765f * b0 + w * 0.099046f;
                b1 = 0.96300f * b1 + w * 0.2965164f;
                b2 = 0.57000f * b2 + w * 1.0526913f;
                float pink = (b0 + b1 + b2 + w * 0.1848f) * 0.25f;

                // Resonant aerodynamic formants excited by turbulent pink noise
                float r1 = bq1B0 * pink + bq1B2 * q1x2 - bq1A1 * q1y1 - bq1A2 * q1y2;
                q1x2 = q1x1; q1x1 = pink;
                q1y2 = q1y1; q1y1 = r1;

                float r2 = bq2B0 * pink + bq2B2 * q2x2 - bq2A1 * q2y1 - bq2A2 * q2y2;
                q2x2 = q2x1; q2x1 = pink;
                q2y2 = q2y1; q2y1 = r2;

                // Broadband shell air-tear (~220..1200 Hz)
                float hp = 0.972f * (hpOut + pink - hpIn);
                hpIn = pink;
                hpOut = hp;
                lp1 += 0.145f * (hp - lp1);
                lp2 += 0.145f * (lp1 - lp2);

                // Deep sub-air rush (<180 Hz)
                subLp1 += 0.022f * (pink - subLp1);
                subLp2 += 0.022f * (subLp1 - subLp2);

                if (i >= 0)
                {
                    float carrierSine = Mathf.Sin(2f * Mathf.PI * 820f * (i / (float)SampleRate)) * 0.06f;
                    buf[i] = r1 * 2.8f + r2 * 1.5f + carrierSine + lp2 * 0.68f + subLp2 * 0.38f;
                }
            }

            CrossfadeLoopSeam(buf, 4800);
            NormalizePeak(buf, 0.82f);
            return buf;
        }

        private static float[] SynthesizeSupersonicCrack()
        {
            const int total = 4800; // 0.10s padded
            const int active = 3360; // 0.07s crisp dry ballistic whip-crack
            float[] buf = new float[total];
            uint rng = 0x3D91E5A9u;

            float b0 = 0f, b1 = 0f, b2 = 0f;
            float hpIn = 0f, hpOut = 0f, lp1 = 0f, lp2 = 0f;

            for (int i = 0; i < active; i++)
            {
                float t = i / (float)SampleRate;

                // Crisp 1.8ms N-wave pressure snap
                float nWave = 0f;
                if (t < 0.0018f)
                {
                    float u = (t / 0.0018f) * 2f - 1f;
                    nWave = MathF.Tanh((1f - Mathf.Abs(u)) * (u < 0f ? 1f : -0.92f) * 1.15f) * 0.78f;
                }

                float w = NextWhite(ref rng);
                b0 = 0.99765f * b0 + w * 0.099046f;
                b1 = 0.96300f * b1 + w * 0.2965164f;
                b2 = 0.57000f * b2 + w * 1.0526913f;
                float pink = (b0 + b1 + b2 + w * 0.1848f) * 0.25f;

                float hp = 0.78f * (hpOut + pink - hpIn);
                hpIn = pink;
                hpOut = hp;
                lp1 += 0.28f * (hp - lp1);
                lp2 += 0.28f * (lp1 - lp2);
                float crackEnv = Mathf.Exp(-t * 88f);

                float tailFade = i > active - 480 ? (active - i) / 480f : 1f;
                buf[i] = (nWave + lp2 * crackEnv * 0.85f) * tailFade;
            }

            NormalizePeak(buf, 0.56f);
            return buf;
        }

        private static float[] SynthesizeDistantBassThump()
        {
            const int total = 21600; // 0.45s padded
            const int active = 17280; // 0.36s tight cannon blast
            float[] buf = new float[total];
            uint rng = 0x72F4A813u;

            float subPhase = 0f, brown = 0f, lp1 = 0f, lp2 = 0f;

            for (int i = 0; i < active; i++)
            {
                float t = i / (float)SampleRate;
                float attack = Mathf.Clamp01(t / 0.002f);

                // Crisp 5ms muzzle shockwave transient
                float shockCrack = 0f;
                if (t < 0.005f)
                {
                    float u = (t / 0.005f) * 2f - 1f;
                    shockCrack = MathF.Tanh((1f - Mathf.Abs(u)) * (u < 0f ? 1.25f : -1.05f) * 1.4f) * 0.65f;
                }

                // Punchy 145 -> 42 Hz heavy cannon sub-blast drop
                float subFreq = 42f + 103f * Mathf.Exp(-t * 28f);
                subPhase += 2f * Mathf.PI * subFreq / SampleRate;
                float sub = MathF.Tanh(Mathf.Sin(subPhase) * 1.35f) * Mathf.Exp(-t * 10.5f);

                // Tight mid-low explosive thump (< 420 Hz rapid decay, zero windy air hiss)
                float w = NextWhite(ref rng);
                brown = Mathf.Clamp(brown * 0.990f + w * 0.085f, -1f, 1f);
                lp1 += 0.054f * (brown - lp1);
                lp2 += 0.054f * (lp1 - lp2);
                float midThump = lp2 * Mathf.Exp(-t * 14.5f) * 2.15f;

                float tailFade = i > active - 720 ? (active - i) / 720f : 1f;
                buf[i] = (shockCrack + sub * 0.85f + midThump) * attack * tailFade;
            }

            NormalizePeak(buf, 0.92f);
            return buf;
        }

        private static float[] SynthesizeMuffledRumbleTail()
        {
            const int total = 43200; // 0.90s padded
            const int active = 39360; // 0.82s
            float[] buf = new float[total];
            uint rng = 0x6A1B4D29u;

            float brown = 0f, lp1 = 0f, lp2 = 0f;

            for (int i = 0; i < active; i++)
            {
                float t = i / (float)SampleRate;
                float w = NextWhite(ref rng);

                brown = Mathf.Clamp(brown * 0.996f + w * 0.045f, -1f, 1f);
                // 2-pole LPF ~310 Hz
                lp1 += 0.040f * (brown - lp1);
                lp2 += 0.040f * (lp1 - lp2);

                float attack = Mathf.Clamp01(t / 0.045f);
                float decay = Mathf.Exp(-t * 3.1f);
                float rollMod = 0.68f + 0.32f * Mathf.Sin(2f * Mathf.PI * 5.4f * t + Mathf.Sin(2f * Mathf.PI * 2.1f * t));
                float tailFade = i > active - 1440 ? (active - i) / 1440f : 1f;

                buf[i] = lp2 * attack * decay * rollMod * tailFade;
            }

            NormalizePeak(buf, 0.80f);
            return buf;
        }

        private static float[] SynthesizeSubsonicBulletWhiz()
        {
            const int total = 20160; // 0.42s padded
            const int active = 16800; // 0.35s
            float[] buf = new float[total];
            uint rng = 0x84E1F2A7u;

            float b0 = 0f, b1 = 0f, b2 = 0f;
            float lp1 = 0f, lp2 = 0f, hpIn = 0f, hpOut = 0f;

            for (int i = 0; i < active; i++)
            {
                float t = i / (float)SampleRate;
                float u = t / 0.35f;
                float w = NextWhite(ref rng);

                float env = Mathf.Sin(Mathf.PI * u);
                env *= env;

                b0 = 0.99765f * b0 + w * 0.099046f;
                b1 = 0.96300f * b1 + w * 0.2965164f;
                b2 = 0.57000f * b2 + w * 1.0526913f;
                float pink = (b0 + b1 + b2 + w * 0.1848f) * 0.25f;

                float hp = 0.94f * (hpOut + pink - hpIn);
                hpIn = pink;
                hpOut = hp;
                lp1 += 0.14f * (hp - lp1);
                lp2 += 0.14f * (lp1 - lp2);

                float endFade = i > active - 480 ? (active - i) / 480f : 1f;
                buf[i] = lp2 * 1.55f * env * endFade;
            }

            NormalizePeak(buf, 0.74f);
            return buf;
        }
    }
}
