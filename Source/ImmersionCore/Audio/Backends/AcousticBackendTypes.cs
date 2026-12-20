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
        private static readonly IAcousticBackend[] Backends =
        {
            new WaylithMiniAudioBackend(),
            new RaycastSoundPhysicsBackend(),
            new SteamAudioBackend()
        };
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

            foreach (var backend in Backends)
                if (backend.Kind != AcousticBackendKind.SteamAudio) InitializeBackend(backend);
            ResolveActiveBackend();
        }

        private static void InitializeBackend(IAcousticBackend backend)
        {
            try
            {
                backend.Initialize(modRootDir);
            }
            catch (Exception ex)
            {
                Log.Warning($"[ImmersionCore.Audio] Backend '{backend.Id}' init failed: {ex.Message}");
            }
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
            if (initialized) ResolveActiveBackend();
            else EnsureInitialized();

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
            foreach (var backend in Backends) backend.Reset();
        }

        private static void ResolveActiveBackend()
        {
            var selected = Array.Find(Backends, b => string.Equals(b.Id, selectedBackendId, StringComparison.OrdinalIgnoreCase));
            // Keep the legacy slot visible, but load the optional library only on explicit selection.
            if (selected?.Kind == AcousticBackendKind.SteamAudio) InitializeBackend(selected);
            activeBackend = selected?.IsAvailable == true ? selected : Array.Find(Backends, b => b.IsAvailable) ?? Backends[0];
        }
    }
}
