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
        public bool enableAcousticSoundfield = true;
        public string activeAcousticBackendId = "waylith_miniaudio";
        public string activeSmokeBackendId = "legacy_particles";
        public bool enablePerfOverlay = false;
        public bool safeVanillaBypass = false;
        public List<string> disabledModuleIds = new();
        public List<string> enabledModuleIds = new();

        public void ExposeData()
        {
            Scribe_Values.Look(ref enableAtmosphereAndVfx, "enableAtmosphereAndVfx", true);
            Scribe_Values.Look(ref enableAcousticSoundfield, "enableAcousticSoundfield", true);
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

        private static readonly List<ScopeSnapshot> UiSnapshots = new(32);

        internal static void DrawOverviewTab(Listing_Standard listing)
        {
            var allModules = ImmersionModuleRegistry.AllModules;
            int enabledModules = 0;
            for (int i = 0; i < allModules.Count; i++)
            {
                if (allModules[i] != null && ImmersionModuleRegistry.IsEnabled(allModules[i].ModuleId))
                {
                    enabledModules++;
                }
            }

            Rect cardRect = listing.GetRect(72f);
            Widgets.DrawBoxSolid(cardRect, new Color(0.11f, 0.13f, 0.16f, 0.85f));
            Widgets.DrawBox(cardRect, 1);
            Rect cardInner = cardRect.ContractedBy(8f);
            Text.Font = GameFont.Small;
            Widgets.Label(new Rect(cardInner.x, cardInner.y, cardInner.width, 24f),
                string.Format("VehiclePhysics_Overview".TranslateSimple(), FxPackLoader.ClipCount, enabledModules, allModules.Count));
            GUI.color = new Color(0.75f, 0.82f, 0.88f);
            Widgets.Label(new Rect(cardInner.x, cardInner.y + 28f, cardInner.width, 24f),
                $"ImmersionCore API v{ImmersionCoreApi.ApiVersionString}");
            GUI.color = Color.white;

            listing.Gap(10f);
            DrawSectionHeader(listing, "VehiclePhysics_Systems".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Smoke".TranslateSimple(),
                ref Settings.enableAtmosphereAndVfx,
                "VehiclePhysics_SmokeHint".TranslateSimple());
            if (Settings.enableAtmosphereAndVfx)
            {
                var smokeBackends = SmokeBackendRegistry.AllBackends;
                SmokeBackendInfo curSmoke = SmokeBackendRegistry.ActiveBackend;
                listing.Gap(2f);
                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.74f, 0.86f, 0.94f);
                listing.Label(string.Format("VehiclePhysics_SmokeBackend".TranslateSimple(), VPText.Resolve(curSmoke?.DisplayName) ?? "—", VPText.Resolve(curSmoke?.StatusSummary) ?? ""));
                GUI.color = Color.white;
                Text.Font = GameFont.Small;

                for (int i = 0; i < smokeBackends.Count; i++)
                {
                    SmokeBackendInfo sb = smokeBackends[i];
                    if (sb == null) continue;
                    bool isSel = curSmoke != null && string.Equals(curSmoke.Id, sb.Id, StringComparison.OrdinalIgnoreCase);
                    string label = $"{VPText.Resolve(sb.DisplayName)}  [{VPText.Resolve(sb.StatusSummary)}]";
                    if (listing.RadioButton(label, isSel, tabIn: 16f, tooltip: VPText.Resolve(sb.Description)) && !isSel)
                    {
                        Settings.activeSmokeBackendId = sb.Id;
                        SmokeBackendRegistry.SelectBackend(sb.Id);
                    }
                }
            }

            listing.CheckboxLabeled(
                "VehiclePhysics_Listen".TranslateSimple(),
                ref Settings.enableAcousticSoundfield,
                "VehiclePhysics_ListenHint".TranslateSimple());
            SoundfieldApi.Enabled = Settings.enableAcousticSoundfield;
            if (Settings.enableAcousticSoundfield)
            {
                var backends = AcousticBackendRegistry.AllBackends;
                IAcousticBackend curBackend = AcousticBackendRegistry.ActiveBackend;
                listing.Gap(4f);
                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.74f, 0.86f, 0.94f);
                listing.Label(string.Format("VehiclePhysics_AudioBackend".TranslateSimple(), VPText.Resolve(curBackend?.DisplayName) ?? "—", VPText.Resolve(curBackend?.StatusSummary) ?? ""));
                GUI.color = Color.white;
                Text.Font = GameFont.Small;

                for (int i = 0; i < backends.Count; i++)
                {
                    IAcousticBackend b = backends[i];
                    if (b == null) continue;
                    bool isSel = curBackend != null && string.Equals(curBackend.Id, b.Id, StringComparison.OrdinalIgnoreCase);
                    string label = $"{VPText.Resolve(b.DisplayName)}  [{VPText.Resolve(b.StatusSummary)}]";
                    if (listing.RadioButton(label, isSel, tabIn: 16f, tooltip: VPText.Resolve(b.Description)) && b.IsAvailable && !isSel)
                    {
                        Settings.activeAcousticBackendId = b.Id;
                        AcousticBackendRegistry.SelectBackend(b.Id);
                    }
                }
            }

            listing.Gap(10f);
            DrawSectionHeader(listing, "VehiclePhysics_Global".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Pause".TranslateSimple(),
                ref Settings.safeVanillaBypass,
                "VehiclePhysics_PauseHint".TranslateSimple());
        }

        internal static void DrawModulesTab(Listing_Standard listing)
        {
            var modules = ImmersionModuleRegistry.AllModules;
            listing.Label(string.Format("VehiclePhysics_Loaded".TranslateSimple(), modules.Count, FxPackLoader.ClipCount));
            if (listing.ButtonText("VehiclePhysics_Retry".TranslateSimple()))
            {
                ImmersionModuleRegistry.ResetFaultedModules();
            }
            listing.Gap(6f);

            ImmersionModuleCategory[] order =
            {
                ImmersionModuleCategory.Lighting,
                ImmersionModuleCategory.HeatAndSteam,
                ImmersionModuleCategory.Audio,
                ImmersionModuleCategory.SmokeAndWeather,
                ImmersionModuleCategory.ShaderAndReflection,
                ImmersionModuleCategory.Custom
            };

            for (int ci = 0; ci < order.Length; ci++)
            {
                ImmersionModuleCategory cat = order[ci];
                bool drewHeader = false;
                for (int mi = 0; mi < modules.Count; mi++)
                {
                    IImmersionModule mod = modules[mi];
                    if (mod == null || mod.Category != cat)
                    {
                        continue;
                    }
                    if (!drewHeader)
                    {
                        DrawSectionHeader(listing, CategoryLabel(cat));
                        drewHeader = true;
                    }
                    bool en = ImmersionModuleRegistry.IsEnabled(mod.ModuleId);
                    bool faulted = ImmersionModuleRegistry.IsFaulted(mod.ModuleId);
                    bool nextEn = en;
                    string label = faulted ? string.Format("VehiclePhysics_Suspended".TranslateSimple(), VPText.Resolve(mod.DisplayName)) : $"  {VPText.Resolve(mod.DisplayName)}";
                    string tooltip = string.Format("VehiclePhysics_ModuleId".TranslateSimple(), mod.ModuleId);
                    if (mod is SimpleImmersionModule { Description: string description })
                        tooltip = VPText.Resolve(description) + "\n" + tooltip;
                    listing.CheckboxLabeled(label, ref nextEn, tooltip);
                    if (nextEn != en)
                    {
                        ImmersionModuleRegistry.SetEnabled(mod.ModuleId, nextEn);
                    }
                }
                if (drewHeader)
                {
                    listing.Gap(6f);
                }
            }
        }

        internal static void DrawProfilerTab(Listing_Standard listing)
        {
            ImmersionProfiler.CopySnapshots(UiSnapshots, out double mainMs, out double renderMs, out double workerMs);

            Rect cardRect = listing.GetRect(42f);
            Widgets.DrawBoxSolid(cardRect, new Color(0.11f, 0.13f, 0.16f, 0.85f));
            Widgets.DrawBox(cardRect, 1);
            Rect cardInner = cardRect.ContractedBy(8f);
            Text.Font = GameFont.Small;
            GUI.color = new Color(0.76f, 0.90f, 0.84f);
            Widgets.Label(new Rect(cardInner.x, cardInner.y, cardInner.width, 24f),
                string.Format("VehiclePhysics_Timings".TranslateSimple(), mainMs.ToString("F3"), renderMs.ToString("F3"), workerMs.ToString("F3")));
            GUI.color = Color.white;

            listing.Gap(8f);
            listing.CheckboxLabeled(
                "VehiclePhysics_Monitor".TranslateSimple(),
                ref Settings.enablePerfOverlay,
                "VehiclePhysics_MonitorHint".TranslateSimple());
            if (listing.ButtonText("VehiclePhysics_Reset".TranslateSimple()))
            {
                ImmersionProfiler.ResetPeaks();
            }

            listing.Gap(8f);
            DrawSectionHeader(listing, string.Format("VehiclePhysics_Breakdown".TranslateSimple(), UiSnapshots.Count));

            if (UiSnapshots.Count == 0)
            {
                GUI.color = Color.gray;
                listing.Label("VehiclePhysics_WaitMap".TranslateSimple());
                GUI.color = Color.white;
                return;
            }

            // Header row
            Rect hdr = listing.GetRect(22f);
            GameFont oldFont = Text.Font;
            Text.Font = GameFont.Tiny;
            GUI.color = new Color(0.85f, 0.85f, 0.85f);
            Widgets.Label(new Rect(hdr.x, hdr.y, hdr.width * 0.44f, 20f), "VehiclePhysics_Channel".TranslateSimple());
            Widgets.Label(new Rect(hdr.x + hdr.width * 0.44f, hdr.y, hdr.width * 0.16f, 20f), "VehiclePhysics_Domain".TranslateSimple());
            Widgets.Label(new Rect(hdr.x + hdr.width * 0.60f, hdr.y, hdr.width * 0.12f, 20f), "VehiclePhysics_Average".TranslateSimple());
            Widgets.Label(new Rect(hdr.x + hdr.width * 0.72f, hdr.y, hdr.width * 0.12f, 20f), "VehiclePhysics_Peak".TranslateSimple());
            Widgets.Label(new Rect(hdr.x + hdr.width * 0.84f, hdr.y, hdr.width * 0.16f, 20f), "VehiclePhysics_Rate".TranslateSimple());
            GUI.color = Color.white;

            for (int i = 0; i < UiSnapshots.Count; i++)
            {
                ScopeSnapshot s = UiSnapshots[i];
                Rect row = listing.GetRect(22f);
                if ((i & 1) == 0)
                {
                    Widgets.DrawBoxSolid(row, new Color(0.14f, 0.16f, 0.19f, 0.45f));
                }

                GUI.color = s.FaultCount > 0
                    ? new Color(1.0f, 0.42f, 0.36f)
                    : (s.Active ? Color.white : Color.gray);
                Widgets.Label(new Rect(row.x + 4f, row.y + 1f, row.width * 0.43f, 20f), VPText.Resolve(s.DisplayName));
                Widgets.Label(new Rect(row.x + row.width * 0.44f, row.y + 1f, row.width * 0.16f, 20f), DomainLabel(s.Domain));

                GUI.color = s.AvgMs >= 1.0
                    ? new Color(1.0f, 0.42f, 0.36f)
                    : (s.AvgMs >= 0.30 ? new Color(1.0f, 0.84f, 0.36f) : new Color(0.55f, 0.94f, 0.65f));
                Widgets.Label(new Rect(row.x + row.width * 0.60f, row.y + 1f, row.width * 0.12f, 20f), $"{s.AvgMs:F3}ms");
                GUI.color = Color.white;
                Widgets.Label(new Rect(row.x + row.width * 0.72f, row.y + 1f, row.width * 0.12f, 20f), $"{s.PeakMs:F3}ms");
                Widgets.Label(new Rect(row.x + row.width * 0.84f, row.y + 1f, row.width * 0.16f, 20f),
                    s.FaultCount > 0 ? $"{s.CallsPerSec}/s (!{s.FaultCount})" : $"{s.CallsPerSec}/s");
            }
            GUI.color = Color.white;
            Text.Font = oldFont;
        }

        private static string DomainLabel(ProfileDomain d)
        {
            return d switch
            {
                ProfileDomain.MainThread => "VehiclePhysics_Main".TranslateSimple(),
                ProfileDomain.RenderThread => "VehiclePhysics_Render".TranslateSimple(),
                ProfileDomain.WorkerThread => "VehiclePhysics_Worker".TranslateSimple(),
                ProfileDomain.EffectPack => "VehiclePhysics_Pack".TranslateSimple(),
                ProfileDomain.RenderPack => "VehiclePhysics_GraphicsPack".TranslateSimple(),
                _ => d.ToString()
            };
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

        private static string CategoryLabel(ImmersionModuleCategory cat)
        {
            return cat switch
            {
                ImmersionModuleCategory.Lighting => "VehiclePhysics_Lights".TranslateSimple(),
                ImmersionModuleCategory.HeatAndSteam => "VehiclePhysics_Steam".TranslateSimple(),
                ImmersionModuleCategory.Audio => "VehiclePhysics_Sound".TranslateSimple(),
                ImmersionModuleCategory.SmokeAndWeather => "VehiclePhysics_Weather".TranslateSimple(),
                ImmersionModuleCategory.ShaderAndReflection => "VehiclePhysics_Reflections".TranslateSimple(),
                _ => "VehiclePhysics_Extensions".TranslateSimple()
            };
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
