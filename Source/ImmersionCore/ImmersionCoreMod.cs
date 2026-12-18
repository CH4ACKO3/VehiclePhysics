using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using CH4AcKO3.ImmersionCore.Audio;
using CH4AcKO3.ImmersionCore.Audio.Backends;
using CH4AcKO3.ImmersionCore.Fx;
using CH4AcKO3.ImmersionCore.Modules;
using CH4AcKO3.ImmersionCore.Profiling;
using CH4AcKO3.ImmersionCore.Vfx;

namespace CH4AcKO3.ImmersionCore
{
    public sealed class ImmersionCoreSettings : IExposable
    {
        public bool enableAtmosphereAndVfx = true;
        public bool enableAcousticSoundfield;
        public string activeAcousticBackendId = "waylith_miniaudio";
        public string activeSmokeBackendId = "legacy_particles";
        public bool enablePerfOverlay = false;
        public bool safeVanillaBypass = false;
        public List<string> disabledModuleIds = new();
        public List<string> enabledModuleIds = new();

        public void ExposeData()
        {
            Scribe_Values.Look(ref enableAtmosphereAndVfx, "enableAtmosphereAndVfx", true);
            Scribe_Values.Look(ref enableAcousticSoundfield, "enableAcousticSoundfield", false);
            Scribe_Values.Look(ref activeAcousticBackendId, "activeAcousticBackendId", "waylith_miniaudio");
            Scribe_Values.Look(ref activeSmokeBackendId, "activeSmokeBackendId", "legacy_particles");
            Scribe_Values.Look(ref enablePerfOverlay, "enablePerfOverlay", false);
            Scribe_Values.Look(ref safeVanillaBypass, "safeVanillaBypass", false);
            Scribe_Collections.Look(ref disabledModuleIds, "disabledModuleIds", LookMode.Value);
            disabledModuleIds ??= new List<string>();
            Scribe_Collections.Look(ref enabledModuleIds, "enabledModuleIds", LookMode.Value);
            enabledModuleIds ??= new List<string>();
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                ImmersionCoreMod.SyncSettings(this);
            }
        }
    }

    public static class ImmersionCoreMod
    {
        public static ImmersionCoreSettings Settings { get; private set; } = new();

        internal static void Initialize(string modRootDir, ImmersionCoreSettings settings)
        {
            Settings = settings ?? new ImmersionCoreSettings();
            SoundfieldApi.Enabled = Settings.enableAcousticSoundfield;
            AcousticBackendRegistry.SetModRootDirectory(modRootDir);
            AcousticBackendRegistry.SelectBackend(Settings.activeAcousticBackendId);
            SmokeBackendRegistry.SelectBackend(Settings.activeSmokeBackendId);
        }

        internal static void SyncSettings(ImmersionCoreSettings reloaded)
        {
            if (reloaded != null)
            {
                Settings = reloaded;
                SoundfieldApi.Enabled = reloaded.enableAcousticSoundfield;
            }
        }

        internal static void DrawEffects(Listing_Standard listing)
        {
            listing.CheckboxLabeled("VehiclePhysics_Smoke".TranslateSimple(), ref Settings.enableAtmosphereAndVfx);
            DrawEffectOptions(listing, false);
            listing.CheckboxLabeled("VehiclePhysics_Pause".TranslateSimple(), ref Settings.safeVanillaBypass,
                "VehiclePhysics_PauseHint".TranslateSimple());
            listing.Gap(10f);
            DrawSectionHeader(listing, "VehiclePhysics_Sound".TranslateSimple());
            string notice = "VehiclePhysics_BulletSoundsNotice".TranslateSimple();
            Rect noticeRect = listing.GetRect(Text.CalcHeight(notice, listing.ColumnWidth));
            Widgets.DrawHighlightIfMouseover(noticeRect);
            Widgets.Label(noticeRect, notice);
            if (Widgets.ButtonInvisible(noticeRect))
                Application.OpenURL("https://steamcommunity.com/sharedfiles/filedetails/?id=3806470380");
            listing.CheckboxLabeled("VehiclePhysics_Listen".TranslateSimple(), ref Settings.enableAcousticSoundfield);
            SoundfieldApi.Enabled = Settings.enableAcousticSoundfield;
            DrawEffectOptions(listing, true);
        }

        private static void DrawEffectOptions(Listing_Standard listing, bool audio)
        {
            foreach (var mod in ImmersionModuleRegistry.AllModules)
            {
                if (mod == null || (mod.Category == ImmersionModuleCategory.Audio) != audio) continue;
                if (!audio && mod.ModuleId != BallisticImpactVfxPack.ModuleId &&
                    mod.ModuleId != ExplosionVfxPack.ModuleId && mod.ModuleId != ArmorRicochetVfxPack.ModuleId) continue;
                bool enabled = ImmersionModuleRegistry.IsEnabled(mod.ModuleId);
                bool next = enabled;
                listing.CheckboxLabeled(VPText.Resolve(mod.DisplayName), ref next);
                if (next != enabled) ImmersionModuleRegistry.SetEnabled(mod.ModuleId, next);
            }
        }

        private static void DrawSectionHeader(Listing_Standard listing, string title)
        {
            TextAnchor oldAnchor = Text.Anchor;
            GameFont oldFont = Text.Font;
            Text.Font = GameFont.Small;
            GUI.color = new Color(0.95f, 0.84f, 0.56f);
            listing.Label(title);
            GUI.color = Color.white;
            Text.Font = oldFont;
            Text.Anchor = oldAnchor;
            listing.GapLine(4f);
        }

    }

    [StaticConstructorOnStartup]
    public static class ImmersionCoreBootstrap
    {
        private const string HarmonyId = "CH4AcKO3.ImmersionCore";

        static ImmersionCoreBootstrap()
        {
            try
            {
                FxPackLoader.DiscoverAllRunningModPacks();

                ImmersionModuleRegistry.Register(BallisticImpactVfxPack.CreateModule());
                ImmersionModuleRegistry.Register(ExplosionVfxPack.CreateModule());
                ImmersionModuleRegistry.Register(ArmorRicochetVfxPack.CreateModule());
                ImmersionModuleRegistry.Register(new SimpleImmersionModule(
                    "core.world_spatial_audio",
                    "VehiclePhysics_Occlusion",
                    ImmersionModuleCategory.Audio,
                    defaultEnabled: true));
                ImmersionModuleRegistry.Register(new SimpleImmersionModule(
                    Audio.AcousticAudioRenderer.RealArtilleryAudioModuleId,
                    "VehiclePhysics_Recorded",
                    ImmersionModuleCategory.Audio,
                    defaultEnabled: true));

                var harmony = new Harmony(HarmonyId);
                ImmersionCoreLifecycle.ApplyPatches(harmony);
                VfxPrimitives.ApplyPatches(harmony);
                BallisticImpactVfxPack.ApplyPatches(harmony);
                ExplosionVfxPack.ApplyPatches(harmony);
                ArmorRicochetVfxPack.ApplyPatches(harmony);
                SoundfieldApi.ApplyPatches(harmony);

                var mUiRoot = AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI));
                if (mUiRoot != null)
                {
                    harmony.Patch(mUiRoot, postfix: new HarmonyMethod(typeof(ImmersionCoreBootstrap), nameof(UIRootPlay_ProfilerOverlay_Postfix)));
                }

                SoundfieldApi.Enabled = ImmersionCoreMod.Settings.enableAcousticSoundfield;
                Log.Message($"[ImmersionCore] Initialized API v{ImmersionCoreApi.ApiVersionString} Smoke/VFX and Acoustic Soundfield (fxClips={FxPackLoader.ClipCount}, modules={ImmersionModuleRegistry.AllModules.Count}).");
            }
            catch (Exception ex)
            {
                Log.Error($"[ImmersionCore] Startup initialization failed: {ex}");
            }
        }

        private static readonly List<ScopeSnapshot> HudSnapshots = new(32);
        private static float lastHudSampleTime = -10f;
        private static string cachedHudHeader = "";
        private static string cachedHudLines = "";
        private static float cachedHudWidth = 365f;

        private static void UIRootPlay_ProfilerOverlay_Postfix()
        {
            if (Find.CurrentMap == null)
            {
                return;
            }
            Event ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown && ev.alt)
            {
                if (ev.keyCode == KeyCode.P)
                {
                    ImmersionCoreMod.Settings.enablePerfOverlay = !ImmersionCoreMod.Settings.enablePerfOverlay;
                    ev.Use();
                }
                else if (ev.shift && ev.keyCode == KeyCode.V)
                {
                    ImmersionCoreMod.Settings.safeVanillaBypass = !ImmersionCoreMod.Settings.safeVanillaBypass;
                    string key = ImmersionCoreMod.Settings.safeVanillaBypass
                        ? "ImmersionCore_SafeBypassOn"
                        : "ImmersionCore_SafeBypassOff";
                    Messages.Message(key.Translate(), MessageTypeDefOf.NeutralEvent, false);
                    ev.Use();
                }
            }
            if (!ImmersionCoreMod.Settings.enablePerfOverlay)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (now - lastHudSampleTime >= 0.25f)
            {
                lastHudSampleTime = now;
                ImmersionProfiler.CopySnapshots(HudSnapshots, out double mainMs, out double renderMs, out double workerMs);
                cachedHudHeader = string.Format("VehiclePhysics_Hud".TranslateSimple(), mainMs.ToString("F2"), renderMs.ToString("F2"), workerMs.ToString("F2"));

                System.Text.StringBuilder sb = new(256);
                for (int i = 0; i < HudSnapshots.Count; i++)
                {
                    ScopeSnapshot s = HudSnapshots[i];
                    if (!s.Active && s.FaultCount == 0) continue;
                    sb.Append(VPText.Resolve(s.DisplayName))
                      .Append(": ")
                      .Append(s.AvgMs.ToString("F3"))
                      .Append("VehiclePhysics_PeakPrefix".TranslateSimple() + " ")
                      .Append(s.PeakMs.ToString("F2"))
                      .Append("ms)");
                    if (s.FaultCount > 0) sb.Append(" " + "VehiclePhysics_ErrorPrefix".TranslateSimple()).Append(s.FaultCount).Append(']');
                    sb.AppendLine();
                }
                cachedHudLines = sb.ToString();
                GameFont font = Text.Font;
                try
                {
                    Text.Font = GameFont.Tiny;
                    float width = Mathf.Max(Text.CalcSize(cachedHudHeader).x, Text.CalcSize(cachedHudLines).x);
                    cachedHudWidth = Mathf.Max(365f, Mathf.Ceil(width + 20f));
                }
                finally
                {
                    Text.Font = font;
                }
            }

            float w = Mathf.Min(cachedHudWidth, UI.screenWidth - 28f);
            float lineCount = 2f;
            for (int i = 0; i < cachedHudLines.Length; i++)
            {
                if (cachedHudLines[i] == '\n') lineCount++;
            }
            float h = 28f + lineCount * 16f;
            Rect box = new(UI.screenWidth - w - 14f, 44f, w, h);

            GameFont prevFont = Text.Font;
            Color prevColor = GUI.color;
            try
            {
                Widgets.DrawBoxSolidWithOutline(
                    box,
                    new Color(0.05f, 0.07f, 0.09f, 0.84f),
                    new Color(0.32f, 0.62f, 0.86f, 0.72f),
                    1);
                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.82f, 0.94f, 1.0f);
                Widgets.Label(new Rect(box.x + 8f, box.y + 5f, box.width - 16f, 18f), cachedHudHeader);
                GUI.color = new Color(0.86f, 0.88f, 0.90f);
                Widgets.Label(new Rect(box.x + 8f, box.y + 23f, box.width - 16f, box.height - 26f), cachedHudLines);
            }
            finally
            {
                Text.Font = prevFont;
                GUI.color = prevColor;
            }
        }
    }
}
