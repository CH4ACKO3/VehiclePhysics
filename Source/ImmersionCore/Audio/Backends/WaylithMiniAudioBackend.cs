using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.ImmersionCore.Audio.Backends
{
    /// <summary>
    /// Default acoustic backend backed by Waylith 1.7's native MiniAudio engine,
    /// combining 3D listener synchronization, hardware ScheduleStart delay, per-voice DSP,
    /// and optional world AudioSource pool expansion.
    /// </summary>
    public sealed class WaylithMiniAudioBackend : IAcousticBackend
    {
        private const int ExpandedWorldPoolSize = 96;

        private static readonly AccessTools.FieldRef<AudioSourcePoolWorld, List<AudioSource>> RefSourcesWorld =
            TrySourcesWorldFieldRef();

        private static bool poolExpanded;

        public AcousticBackendKind Kind => AcousticBackendKind.WaylithMiniAudio;

        public string Id => "waylith_miniaudio";

        public string DisplayName => "Waylith MiniAudio（默认）";

        public string Description =>
            "直接调用 Waylith 1.7 原生 MiniAudio 引擎：接管全局 SetListener 高度/探针、硬件 ScheduleStart 声速延迟、原生 SetReverb/LPF/Echo 与世界声道池扩容。";

        public bool IsAvailable => true;

        public string StatusSummary => WaylithNativeAudioBridge.IsAvailable
            ? "就绪 · MiniAudio"
            : "回退模式";

        public void Initialize(string modRootDir)
        {
        }

        public void OnFrameUpdate(in AcousticProbe probe, float dt)
        {
        }

        public void OnSyncNativeListener(in AcousticProbe probe)
        {
            float h = Mathf.Min(probe.VirtualHeight, 22f);
            WaylithNativeAudioBridge.SetNativeListener(probe.PosXZ, h);
        }

        public AcousticModulation EvaluateSource(
            in AcousticProbe probe,
            Vector2 worldPos,
            Vector2 worldVel,
            float height,
            float dopplerScale,
            float minPitch,
            float maxPitch,
            float refDist,
            float maxDist,
            bool computeOcclusion,
            bool isExplosionOrImpact,
            out double propagationDelaySec)
        {
            propagationDelaySec = (isExplosionOrImpact && !probe.IsPinnedTile && Vector2.Distance(probe.PosXZ, worldPos) > 24f)
                ? AcousticFieldSimulator.ComputePropagationDelay(
                    probe,
                    worldPos,
                    AcousticFieldSimulator.DefaultSpeedOfSound,
                    16f,
                    0.32f)
                : 0.0;

            return AcousticFieldSimulator.EvaluatePointAtProbe(
                probe,
                worldPos,
                worldVel,
                height,
                dopplerScale,
                minPitch,
                maxPitch,
                refDist,
                maxDist,
                computeOcclusion,
                isExplosionOrImpact);
        }

        public void ApplyVoiceDsp(
            AudioSource src,
            in AcousticModulation mod,
            bool isFreshOneShot,
            double scheduleDelaySec,
            bool applyReverbAndEcho)
        {
            WaylithNativeAudioBridge.ApplyVoiceDspNative(
                src,
                in mod,
                isFreshOneShot,
                scheduleDelaySec,
                applyReverbAndEcho);
        }

        public void Reset()
        {
        }

        /// <summary>
        /// Expands RimWorld's world one-shot AudioSource pool to 96 voices when compatible audio mods allow it.
        /// </summary>
        public static void ApplyOptionalPoolExpansion(Harmony harmony)
        {
            if (poolExpanded || harmony == null)
            {
                return;
            }

            AcousticModCompat.ScanRunningMods();
            if (AcousticModCompat.HasBulletSounds)
            {
                return;
            }

            try
            {
                ConstructorInfo ctor = typeof(AudioSourcePoolWorld).GetConstructor(Type.EmptyTypes);
                MethodInfo postfix = AccessTools.Method(typeof(WaylithMiniAudioBackend), nameof(AudioSourcePoolWorld_Ctor_Postfix));
                if (ctor == null || postfix == null)
                {
                    return;
                }

                harmony.Patch(ctor, postfix: new HarmonyMethod(postfix));
                poolExpanded = true;
            }
            catch (Exception ex)
            {
                Log.Warning($"[ImmersionCore.Audio] Failed to patch AudioSourcePoolWorld pool expansion: {ex.Message}");
            }
        }

        private static void AudioSourcePoolWorld_Ctor_Postfix(AudioSourcePoolWorld __instance)
        {
            if (__instance == null || RefSourcesWorld == null)
            {
                return;
            }

            try
            {
                List<AudioSource> sourcesWorld = RefSourcesWorld(__instance);
                if (sourcesWorld == null || sourcesWorld.Count <= 0 || sourcesWorld.Count >= ExpandedWorldPoolSize)
                {
                    return;
                }

                AudioSource first = sourcesWorld[0];
                if (first == null)
                {
                    return;
                }

                Transform parentTransform = first.transform.parent;

                // Verse.Sound.AudioSourcePoolWorld.NumSourcesWorld is a compile-time const (Literal = 32),
                // so only the runtime sourcesWorld list is expanded.
                // Each AudioSource needs its own GameObject so AudioSourceMaker does not warn.
                while (sourcesWorld.Count < ExpandedWorldPoolSize)
                {
                    GameObject child = new GameObject("ImmersionCore_WorldAudioSource_" + sourcesWorld.Count);
                    if (parentTransform != null)
                    {
                        child.transform.SetParent(parentTransform, false);
                    }
                    else
                    {
                        UnityEngine.Object.DontDestroyOnLoad(child);
                    }

                    AudioSource extra = AudioSourceMaker.NewAudioSourceOn(child);
                    if (extra == null)
                    {
                        UnityEngine.Object.Destroy(child);
                        break;
                    }
                    sourcesWorld.Add(extra);
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[ImmersionCore.Audio] World AudioSource pool expansion failed: {ex.Message}");
            }
        }

        private static AccessTools.FieldRef<AudioSourcePoolWorld, List<AudioSource>> TrySourcesWorldFieldRef()
        {
            try
            {
                return AccessTools.FieldRefAccess<AudioSourcePoolWorld, List<AudioSource>>("sourcesWorld");
            }
            catch
            {
                return null;
            }
        }
    }
}
