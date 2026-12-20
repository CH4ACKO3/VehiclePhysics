using System;
using HarmonyLib;
using UnityEngine;
using Verse;
#if !NETFRAMEWORK
using Waylith.Audio;
#endif

namespace CH4AcKO3.ImmersionCore.Audio.Backends
{
    /// <summary>
    /// Zero-allocation direct bridge to Waylith 1.7's native MiniAudio backend:
    /// controls global 3D listener coordinates, hardware ScheduleStart delay, and per-voice LPF/Reverb/Echo.
    /// </summary>
    public static class WaylithNativeAudioBridge
    {
#if NETFRAMEWORK
        public static bool IsAvailable => false;
        public static void SetNativeListener(Vector2 posXZ, float virtualHeight) { }
        public static void ApplyVoiceDspNative(AudioSource src, in AcousticModulation mod,
            bool isFreshOneShot, double scheduleDelaySec, bool applyReverbAndEcho) { }
#else
        private static readonly AccessTools.FieldRef<AudioSource, object> RefAudioSourceVoice =
            TryFieldRef<AudioSource, object>("_voice");

        private static bool toNumericsResolved;
        private static Func<Vector3, System.Numerics.Vector3> toNumericsDelegate;

        public static bool IsAvailable => AudioBackend.Current != null && AudioBackend.Current.IsInitialized;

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

        private static System.Numerics.Vector3 ConvertToNumerics(Vector3 v)
        {
            if (!toNumericsResolved)
            {
                toNumericsResolved = true;
                try
                {
                    var m = AccessTools.Method(typeof(AudioListener), "ToNumerics", new[] { typeof(Vector3) });
                    if (m != null)
                    {
                        toNumericsDelegate = (Func<Vector3, System.Numerics.Vector3>)Delegate.CreateDelegate(
                            typeof(Func<Vector3, System.Numerics.Vector3>), m);
                    }
                }
                catch
                {
                    toNumericsDelegate = null;
                }
            }

            return toNumericsDelegate != null
                ? toNumericsDelegate(v)
                : new System.Numerics.Vector3(v.x, v.y, v.z);
        }

        public static IAudioVoice TryGetVoice(AudioSource src)
        {
            if (src == null || RefAudioSourceVoice == null)
            {
                return null;
            }
            return RefAudioSourceVoice(src) as IAudioVoice;
        }

        public static void SetNativeListener(Vector2 posXZ, float virtualHeight)
        {
            AudioBackend backend = AudioBackend.Current;
            if (backend == null || !backend.IsInitialized)
            {
                return;
            }

            Vector3 forward = Vector3.forward;
            Vector3 up = Vector3.up;
            CameraDriver cam = Find.CameraDriver;
            Camera unityCam = cam?.MyCamera;
            if (unityCam != null)
            {
                Transform tr = unityCam.transform;
                if (tr != null)
                {
                    forward = tr.forward;
                    up = tr.up;
                }
            }

            Vector3 worldPos = new(posXZ.x, Mathf.Clamp(virtualHeight, 1.2f, 24f), posXZ.y);
            backend.SetListener(
                ConvertToNumerics(worldPos),
                ConvertToNumerics(forward),
                ConvertToNumerics(up));
        }

        public static void ApplyVoiceDspNative(
            AudioSource src,
            in AcousticModulation mod,
            bool isFreshOneShot,
            double scheduleDelaySec,
            bool applyReverbAndEcho)
        {
            IAudioVoice voice = TryGetVoice(src);
            if (voice == null)
            {
                return;
            }

            if (isFreshOneShot && scheduleDelaySec > 0.008 && scheduleDelaySec <= 1.25)
            {
                voice.ScheduleStart(scheduleDelaySec);
            }

            bool enableLpf = mod.LowPassHz < 19200f;
            if (enableLpf)
            {
                voice.SetLowPass(true, Mathf.Clamp(mod.LowPassHz, 320f, 22000f), 0.707f);
            }
            else
            {
                voice.SetLowPass(false, 22000f, 0.707f);
            }

            if (!applyReverbAndEcho)
            {
                return;
            }

            bool enableRev = mod.ReverbWet >= 0.04f && mod.ReverbDecaySec >= 0.20f;
            if (enableRev)
            {
                float w = Mathf.Clamp01(mod.ReverbWet);
                ReverbParams rp = ReverbParams.Default;
                rp.dryLevelMb = 0f;
                rp.roomMb = Mathf.Lerp(-2400f, -150f, w);
                rp.roomHfMb = Mathf.Lerp(-800f, -250f, w);
                rp.roomLfMb = 0f;
                rp.decayTimeSeconds = Mathf.Clamp(mod.ReverbDecaySec, 0.25f, 3.0f);
                rp.decayHfRatio = 0.62f;
                rp.reflectionsLevelMb = Mathf.Lerp(-2000f, -280f, w);
                rp.reflectionsDelaySeconds = Mathf.Clamp(mod.EchoDelayMs * 0.0005f, 0.008f, 0.06f);
                rp.reverbLevelMb = Mathf.Lerp(-1200f, 280f, w);
                rp.reverbDelaySeconds = 0.025f;
                rp.hfReferenceHz = 5000f;
                rp.lfReferenceHz = 250f;
                rp.diffusionPercent = 90f;
                rp.densityPercent = 95f;
                voice.SetReverb(true, in rp);
            }
            else
            {
                ReverbParams off = ReverbParams.Default;
                voice.SetReverb(false, in off);
            }

            bool enableEcho = mod.EchoWet >= 0.04f && mod.EchoDelayMs >= 10f;
            if (enableEcho)
            {
                voice.SetEcho(
                    true,
                    Mathf.Clamp(mod.EchoDelayMs, 10f, 500f),
                    0.32f,
                    Mathf.Clamp01(mod.EchoWet * 0.75f),
                    1f);
            }
            else
            {
                voice.SetEcho(false, 120f, 0.32f, 0f, 1f);
            }
        }
#endif
    }
}
