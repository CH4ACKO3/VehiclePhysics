using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace CH4AcKO3.ImmersionCore.Audio.Backends
{
    public enum AcousticBackendKind : byte
    {
        WaylithMiniAudio = 0,
        RaycastSoundPhysics = 1,
        SteamAudio = 2
    }

    public interface IAcousticBackend
    {
        AcousticBackendKind Kind { get; }
        string Id { get; }
        string DisplayName { get; }
        string Description { get; }
        string StatusSummary { get; }
        bool IsAvailable { get; }

        void Initialize(string modRootDir);
        void OnFrameUpdate(in AcousticProbe probe, float dt);
        void OnSyncNativeListener(in AcousticProbe probe);

        AcousticModulation EvaluateSource(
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
            out double propagationDelaySec);

        void ApplyVoiceDsp(
            AudioSource src,
            in AcousticModulation mod,
            bool isFreshOneShot,
            double scheduleDelaySec,
            bool applyReverbAndEcho);

        void Reset();
    }

    public static class AcousticBackendRegistry
    {
        private static readonly IAcousticBackend[] Backends = new IAcousticBackend[3];
        private static bool initialized;
        private static string modRootDir = string.Empty;
        private static string selectedBackendId = "waylith_miniaudio";
        private static IAcousticBackend activeBackend;

        public static IReadOnlyList<IAcousticBackend> AllBackends
        {
            get
            {
                EnsureInitialized();
                return Backends;
            }
        }

        public static string SelectedBackendId => selectedBackendId;

        public static IAcousticBackend ActiveBackend
        {
            get
            {
                EnsureInitialized();
                return activeBackend ?? Backends[0];
            }
        }

        public static void SetModRootDirectory(string rootDir)
        {
            if (!string.IsNullOrEmpty(rootDir))
            {
                modRootDir = rootDir;
            }
        }

        public static void EnsureInitialized()
        {
            if (initialized)
            {
                return;
            }
            initialized = true;

            Backends[0] = new WaylithMiniAudioBackend();
            Backends[1] = new RaycastSoundPhysicsBackend();
            Backends[2] = new SteamAudioBackend();

            for (int i = 0; i < Backends.Length; i++)
            {
                try
                {
                    Backends[i].Initialize(modRootDir);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[ImmersionCore.Audio] Backend '{Backends[i].Id}' init failed: {ex.Message}");
                }
            }

            ResolveActiveBackend();
            Log.Message(
                $"[ImmersionCore.Audio] Acoustic backends ready (Active={activeBackend?.Id}): " +
                $"available: {Backends[0].Id}={Backends[0].IsAvailable}, {Backends[1].Id}={Backends[1].IsAvailable}, {Backends[2].Id}={Backends[2].IsAvailable}");
        }

        public static void SelectBackend(string id)
        {
            string nextId = string.IsNullOrEmpty(id) ? "waylith_miniaudio" : id;
            if (string.Equals(selectedBackendId, nextId, StringComparison.OrdinalIgnoreCase) && activeBackend != null)
            {
                return;
            }

            IAcousticBackend prev = activeBackend;
            selectedBackendId = nextId;
            EnsureInitialized();
            ResolveActiveBackend();

            if (prev != null && prev != activeBackend)
            {
                prev.Reset();
            }
        }

        public static void ResetAll()
        {
            if (!initialized)
            {
                return;
            }
            for (int i = 0; i < Backends.Length; i++)
            {
                Backends[i]?.Reset();
            }
        }

        private static void ResolveActiveBackend()
        {
            for (int i = 0; i < Backends.Length; i++)
            {
                IAcousticBackend b = Backends[i];
                if (b != null && string.Equals(b.Id, selectedBackendId, StringComparison.OrdinalIgnoreCase) && b.IsAvailable)
                {
                    activeBackend = b;
                    return;
                }
            }

            for (int i = 0; i < Backends.Length; i++)
            {
                if (Backends[i] != null && Backends[i].IsAvailable)
                {
                    activeBackend = Backends[i];
                    return;
                }
            }

            activeBackend = Backends[0];
        }
    }
}
