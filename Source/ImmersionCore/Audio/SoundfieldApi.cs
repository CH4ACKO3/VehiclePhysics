using System;
using System.Collections.Generic;
using System.Reflection;
using CH4AcKO3.ImmersionCore.Audio.Backends;
using CH4AcKO3.ImmersionCore.Modules;
using CH4AcKO3.ImmersionCore.Profiling;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.ImmersionCore.Audio
{
    /// <summary>
    /// Public facade &amp; RimWorld lifecycle driver for the decoupled acoustic simulation and Waylith audio renderer.
    /// </summary>
    public static class SoundfieldApi
    {
        private static readonly List<Action<float>> FrameListeners = new(8);
        private static readonly Action<AcousticImpulseState, AcousticModulation> DispatchImpulseDelegate = OnImpulseReady;

        private struct OneShotPatchState
        {
            public bool Apply;
            public float AcousticPower01;
            public AcousticModulation Mod;
            public double DelaySec;
        }

        private static bool patchesApplied;
        private static int lastUpdateFrame = -1;
        private static float lastUpdateRealTime;
        private static readonly int ScopeSoundfield =
            ImmersionProfiler.RegisterScope("core.soundfield", "VehiclePhysics_Mixer", ProfileDomain.MainThread);

        private static IntVec3 cachedPillCell = IntVec3.Invalid;
        private static string cachedPillText = string.Empty;

        public static bool Enabled { get; set; } = true;

        public static AcousticProbe ActiveProbe => AcousticFieldSimulator.ActiveProbe;

        public static void ApplyPatches(Harmony harmony)
        {
            if (patchesApplied || harmony == null)
            {
                return;
            }
            patchesApplied = true;

            MethodInfo mSoundRootUpdate = AccessTools.Method(typeof(SoundRoot), nameof(SoundRoot.Update));
            if (mSoundRootUpdate != null)
            {
                harmony.Patch(mSoundRootUpdate, postfix: new HarmonyMethod(typeof(SoundfieldApi), nameof(SoundRoot_Update_Postfix)));
            }

            MethodInfo mMapInterfaceUpdate = AccessTools.Method(typeof(MapInterface), nameof(MapInterface.MapInterfaceUpdate));
            if (mMapInterfaceUpdate != null)
            {
                harmony.Patch(mMapInterfaceUpdate, postfix: new HarmonyMethod(typeof(SoundfieldApi), nameof(MapInterface_Update_Postfix)));
            }

            MethodInfo mUiRootOnGui = AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI));
            if (mUiRootOnGui != null)
            {
                harmony.Patch(mUiRootOnGui, postfix: new HarmonyMethod(typeof(SoundfieldApi), nameof(UIRootPlay_OnGUI_Postfix)));
            }

            MethodInfo mTryMakeAndPlay = AccessTools.Method(
                typeof(SampleOneShot),
                nameof(SampleOneShot.TryMakeAndPlay),
                new[] { typeof(SubSoundDef), typeof(AudioClip), typeof(SoundInfo) });
            if (mTryMakeAndPlay != null)
            {
                harmony.Patch(
                    mTryMakeAndPlay,
                    prefix: new HarmonyMethod(typeof(SoundfieldApi), nameof(SampleOneShot_TryMakeAndPlay_Prefix)),
                    postfix: new HarmonyMethod(typeof(SoundfieldApi), nameof(SampleOneShot_TryMakeAndPlay_Postfix)));
            }

            MethodInfo mAudioListenerSync = AccessTools.Method(typeof(AudioListener), "SyncToBackend");
            if (mAudioListenerSync != null)
            {
                harmony.Patch(
                    mAudioListenerSync,
                    postfix: new HarmonyMethod(typeof(SoundfieldApi), nameof(AudioListener_SyncToBackend_Postfix)));
            }

            WaylithMiniAudioBackend.ApplyOptionalPoolExpansion(harmony);
            BallisticAcousticPack.ApplyPatches(harmony);
        }

        public static void RegisterFrameListener(Action<float> listener)
        {
            if (listener != null && !FrameListeners.Contains(listener))
            {
                FrameListeners.Add(listener);
            }
        }

        public static int SubmitMovingEmitter(
            int handle,
            Map map,
            Vector2 posXZ,
            Vector2 velXZ,
            float height,
            AcousticClipKind clipKind,
            float baseVolume,
            float basePitch,
            float refDist,
            float maxDist,
            float dopplerScale,
            float priorityScore,
            float ttlRealSec)
        {
            if (!Enabled)
            {
                return 0;
            }

            return AcousticFieldSimulator.SubmitMovingEmitter(
                handle, map, posXZ, velXZ, height, clipKind,
                baseVolume, basePitch, refDist, maxDist, dopplerScale, priorityScore, ttlRealSec);
        }

        public static void ReleaseMovingEmitter(int handle)
        {
            AcousticFieldSimulator.ReleaseMovingEmitter(handle);
        }

        public static void TriggerBlastDucking(Map map, Vector2 sourcePos, float power01)
        {
            if (Enabled)
            {
                AcousticFieldSimulator.TriggerBlastDucking(map, sourcePos, power01);
            }
        }

        public static void EmitAcousticImpulse(
            Map map,
            Vector2 posXZ,
            float height,
            AcousticClipKind clipKind,
            float baseVolume,
            float basePitch,
            float refDist,
            float maxDist,
            float delaySec,
            bool applyOcclusion = true,
            byte priority = 100)
        {
            if (!Enabled)
            {
                return;
            }

            AcousticFieldSimulator.EmitAcousticImpulse(
                map, posXZ, height, clipKind, baseVolume, basePitch, refDist, maxDist, delaySec, applyOcclusion, priority);
        }

        public static void EmitDelayedSoundDef(
            Map map,
            Vector2 posXZ,
            SoundDef soundDef,
            float baseVolume,
            float basePitch,
            float refDist,
            float maxDist,
            float delaySec,
            bool applyOcclusion = true,
            byte priority = 90)
        {
            if (!Enabled)
            {
                return;
            }

            AcousticFieldSimulator.EmitDelayedSoundDef(
                map, posXZ, soundDef, baseVolume, basePitch, refDist, maxDist, delaySec, applyOcclusion, priority);
        }

        public static void EmitGunshotAcoustics(
            Map map,
            Vector2 muzzlePos,
            ThingDef weaponDef,
            ThingDef projDef,
            float speedCellsPerSec,
            int burstShotCount,
            int ticksBetweenShots,
            int casterId,
            bool checkHardFloor = true)
        {
            BallisticAcousticPack.EmitGunshotAcoustics(
                map, muzzlePos, weaponDef, projDef, speedCellsPerSec, burstShotCount, ticksBetweenShots, casterId, checkHardFloor);
        }

        public static void EmitBallisticImpact(
            Map map,
            Vector2 impactPos,
            Thing hitThing,
            ThingDef projDef,
            Vector2 velXZ,
            bool blockedByShield)
        {
            BallisticAcousticPack.EmitBallisticImpact(map, impactPos, hitThing, projDef, velXZ, blockedByShield);
        }

        public static void RegisterExternalProjectile(
            Thing thing,
            Map map,
            ThingDef projDef,
            Vector2 posXZ,
            Vector2 velXZ,
            float height,
            bool isArtillery = false)
        {
            BallisticAcousticPack.RegisterExternalProjectile(thing, map, projDef, posXZ, velXZ, height, isArtillery);
        }

        public static void ModulateSustainerAtProbe(
            Sustainer sust,
            Vector2 worldPosXZ,
            Vector2 worldVelXZ,
            float height,
            float basePitchFactor,
            float baseVolumeFactor,
            float dopplerScale = 1f,
            float refDist = 26f,
            float maxDist = 110f,
            bool applyLpf = true)
        {
            if (!Enabled || sust == null || sust.Ended)
            {
                return;
            }

            AcousticProbe probe = AcousticFieldSimulator.ActiveProbe;
            if (probe.Map == null)
            {
                return;
            }

            AcousticModulation mod = AcousticBackendRegistry.ActiveBackend.EvaluateSource(
                probe,
                worldPosXZ,
                worldVelXZ,
                height,
                dopplerScale,
                0.65f,
                1.45f,
                refDist,
                maxDist,
                true,
                false,
                out _);

            AcousticAudioRenderer.ModulateSustainer(sust, mod, basePitchFactor, baseVolumeFactor, applyLpf);
        }

        public static void SetPinnedTileProbe(Map map, IntVec3 cell) => AcousticFieldSimulator.SetPinnedTileProbe(map, cell);

        public static void ClearPinnedProbe() => AcousticFieldSimulator.ClearPinnedProbe();

        public static void ToggleProbeAtMouseCell() => AcousticFieldSimulator.ToggleProbeAtMouseCell();

        [DebugAction("SmoothVehicles", "Pin/Clear Acoustic Probe", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void DebugActionToggleProbe()
        {
            ToggleProbeAtMouseCell();
        }

        public static void ResetAllVoices()
        {
            BallisticAcousticPack.Reset();
            AcousticFieldSimulator.ResetAll();
            AcousticBackendRegistry.ResetAll();
            AcousticAudioRenderer.ResetAllVoices();
            cachedPillCell = IntVec3.Invalid;
            cachedPillText = string.Empty;
        }

        private static void UpdateFrame()
        {
            if (!Enabled)
            {
                return;
            }

            int frame = Time.frameCount;
            if (frame == lastUpdateFrame)
            {
                return;
            }
            lastUpdateFrame = frame;

            float now = Time.realtimeSinceStartup;
            float dt = lastUpdateRealTime > 0f ? Mathf.Clamp(now - lastUpdateRealTime, 0f, 0.1f) : Time.unscaledDeltaTime;
            lastUpdateRealTime = now;

            long t0 = ImmersionProfiler.Begin();
            AcousticFieldSimulator.Step(dt, DispatchImpulseDelegate);
            AcousticBackendRegistry.ActiveBackend.OnFrameUpdate(ActiveProbe, dt);

            for (int i = 0; i < FrameListeners.Count; i++)
            {
                FrameListeners[i]?.Invoke(dt);
            }

            AcousticAudioRenderer.RenderFrame();
            ImmersionProfiler.End(ScopeSoundfield, t0);
        }

        private static void OnImpulseReady(AcousticImpulseState imp, AcousticModulation mod)
        {
            AcousticAudioRenderer.PlayImpulse(imp, mod);
        }

        private static void SoundRoot_Update_Postfix()
        {
            UpdateFrame();
        }

        private static void MapInterface_Update_Postfix()
        {
            if (Enabled && Find.CurrentMap != null && ActiveProbe.IsPinnedTile)
            {
                AcousticFieldSimulator.DrawPinnedProbeOverlay();
            }
        }

        private static void AudioListener_SyncToBackend_Postfix()
        {
            if (!Enabled)
            {
                return;
            }

            AcousticProbe probe = ActiveProbe;
            if (probe.Map != null)
            {
                AcousticBackendRegistry.ActiveBackend.OnSyncNativeListener(in probe);
            }
        }

        private static bool SampleOneShot_TryMakeAndPlay_Prefix(
            SubSoundDef def,
            ref SoundInfo info,
            out OneShotPatchState __state)
        {
            __state = default;
            if (!Enabled || !ImmersionModuleRegistry.IsEnabled("core.world_spatial_audio") ||
                AcousticModCompat.BulletSoundsHandlesShot)
            {
                return true;
            }

            __state.Apply = AcousticAudioRenderer.PrepareWorldOneShot(def, ref info, out __state.Mod, out __state.DelaySec, out __state.AcousticPower01);
            return true;
        }

        private static void SampleOneShot_TryMakeAndPlay_Postfix(
            SampleOneShot __result,
            OneShotPatchState __state)
        {
            if (__state.Apply && __result != null && __result.source != null && Enabled)
            {
                AcousticAudioRenderer.ApplyWorldOneShot(__result.source, in __state.Mod, __state.DelaySec, __state.AcousticPower01);
            }
        }

        private static void UIRootPlay_OnGUI_Postfix()
        {
            if (!Enabled || Find.CurrentMap == null)
            {
                return;
            }

            Event ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown)
            {
                if (ev.alt && ev.keyCode == KeyCode.L)
                {
                    ToggleProbeAtMouseCell();
                    ev.Use();
                }
                else if (ev.keyCode == KeyCode.Escape && ActiveProbe.IsPinnedTile)
                {
                    ClearPinnedProbe();
                }
            }

            AcousticProbe probe = ActiveProbe;
            if (!probe.IsPinnedTile || probe.Map != Find.CurrentMap)
            {
                return;
            }

            if (cachedPillCell != probe.PinnedCell || string.IsNullOrEmpty(cachedPillText))
            {
                cachedPillCell = probe.PinnedCell;
                cachedPillText = $"Acoustic Probe: ({cachedPillCell.x}, {cachedPillCell.z}) [Alt+L to release]";
            }

            GameFont prevFont = Text.Font;
            TextAnchor prevAnchor = Text.Anchor;
            Color prevColor = GUI.color;
            try
            {
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleCenter;

                Vector2 textSize = Text.CalcSize(cachedPillText);
                float width = textSize.x + 26f;
                float height = 28f;
                Rect pillRect = new((UI.screenWidth - width) * 0.5f, 44f, width, height);

                Widgets.DrawBoxSolidWithOutline(
                    pillRect,
                    new Color(0.06f, 0.11f, 0.13f, 0.88f),
                    new Color(0.18f, 0.96f, 0.86f, 0.85f),
                    1);
                GUI.color = new Color(0.84f, 0.98f, 0.96f, 1f);
                Widgets.Label(pillRect, cachedPillText);
            }
            finally
            {
                Text.Font = prevFont;
                Text.Anchor = prevAnchor;
                GUI.color = prevColor;
            }
        }
    }
}
