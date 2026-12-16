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
                $"FxScript 预设: {FxPackLoader.ClipCount} 个    |    已启用资源包: {enabledModules}/{allModules.Count}");
            GUI.color = new Color(0.75f, 0.82f, 0.88f);
            Widgets.Label(new Rect(cardInner.x, cardInner.y + 28f, cardInner.width, 24f),
                $"ImmersionCore API v{ImmersionCoreApi.ApiVersionString}");
            GUI.color = Color.white;

            listing.Gap(10f);
            DrawSectionHeader(listing, "核心子系统");
            listing.CheckboxLabeled(
                "烟雾与粒子特效",
                ref Settings.enableAtmosphereAndVfx,
                "启用多线程粒子模拟和受屋顶、墙体遮挡的烟雾效果。");
            if (Settings.enableAtmosphereAndVfx)
            {
                var smokeBackends = SmokeBackendRegistry.AllBackends;
                SmokeBackendInfo curSmoke = SmokeBackendRegistry.ActiveBackend;
                listing.Gap(2f);
                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.74f, 0.86f, 0.94f);
                listing.Label($"当前烟雾后端: {curSmoke?.DisplayName ?? "默认"}  ({curSmoke?.StatusSummary ?? ""})");
                GUI.color = Color.white;
                Text.Font = GameFont.Small;

                for (int i = 0; i < smokeBackends.Count; i++)
                {
                    SmokeBackendInfo sb = smokeBackends[i];
                    if (sb == null) continue;
                    bool isSel = curSmoke != null && string.Equals(curSmoke.Id, sb.Id, StringComparison.OrdinalIgnoreCase);
                    string label = $"{sb.DisplayName}  [{sb.StatusSummary}]";
                    if (listing.RadioButton(label, isSel, tabIn: 16f, tooltip: sb.Description) && !isSel)
                    {
                        Settings.activeSmokeBackendId = sb.Id;
                        SmokeBackendRegistry.SelectBackend(sb.Id);
                    }
                }
            }

            listing.CheckboxLabeled(
                "空间声场与 Alt+L 格子监听",
                ref Settings.enableAcousticSoundfield,
                "启用声场模拟与渲染分离架构，支持多普勒飞掠音效及 Alt+L 监听任意格子声音。");
            SoundfieldApi.Enabled = Settings.enableAcousticSoundfield;
            if (Settings.enableAcousticSoundfield)
            {
                var backends = AcousticBackendRegistry.AllBackends;
                IAcousticBackend curBackend = AcousticBackendRegistry.ActiveBackend;
                listing.Gap(4f);
                Text.Font = GameFont.Tiny;
                GUI.color = new Color(0.74f, 0.86f, 0.94f);
                listing.Label($"当前声场后端: {curBackend?.DisplayName ?? "默认"}  ({curBackend?.StatusSummary ?? ""})");
                GUI.color = Color.white;
                Text.Font = GameFont.Small;

                for (int i = 0; i < backends.Count; i++)
                {
                    IAcousticBackend b = backends[i];
                    if (b == null) continue;
                    bool isSel = curBackend != null && string.Equals(curBackend.Id, b.Id, StringComparison.OrdinalIgnoreCase);
                    string label = $"{b.DisplayName}  [{b.StatusSummary}]";
                    if (listing.RadioButton(label, isSel, tabIn: 16f, tooltip: b.Description) && b.IsAvailable && !isSel)
                    {
                        Settings.activeAcousticBackendId = b.Id;
                        AcousticBackendRegistry.SelectBackend(b.Id);
                    }
                }
            }

            listing.Gap(10f);
            DrawSectionHeader(listing, "全局控制");
            listing.CheckboxLabeled(
                "暂停烟雾与特效（Alt+Shift+V）",
                ref Settings.safeVanillaBypass,
                "暂停烟雾和特效绘制，保留独立声场。");
        }

        internal static void DrawModulesTab(Listing_Standard listing)
        {
            var modules = ImmersionModuleRegistry.AllModules;
            listing.Label($"已加载资源包: {modules.Count} 个    |    FxScript 动态预设: {FxPackLoader.ClipCount} 个");
            if (listing.ButtonText("重试已暂停资源包"))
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
                    string label = faulted ? $"  {mod.DisplayName} [故障已暂停]" : $"  {mod.DisplayName}";
                    string tooltip = $"模块 ID: {mod.ModuleId}";
                    if (mod is SimpleImmersionModule { Description: string description })
                        tooltip = description + "\n" + tooltip;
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
                $"主线程: {mainMs:F3} ms   |   渲染线程: {renderMs:F3} ms   |   工作线程: {workerMs:F3} ms");
            GUI.color = Color.white;

            listing.Gap(8f);
            listing.CheckboxLabeled(
                "显示游戏内右上角性能监控浮窗 (快捷键 Alt+P)",
                ref Settings.enablePerfOverlay,
                "开启后在地图右上角以低开销形式实时显示各线程与各资源包耗时（4Hz 刷新，零 GC 分配）。");
            if (listing.ButtonText("重置统计峰值与均值"))
            {
                ImmersionProfiler.ResetPeaks();
            }

            listing.Gap(8f);
            DrawSectionHeader(listing, $"各模块与通道耗时明细 ({UiSnapshots.Count} 项)");

            if (UiSnapshots.Count == 0)
            {
                GUI.color = Color.gray;
                listing.Label("进入地图渲染一帧后将显示实时耗时采样。");
                GUI.color = Color.white;
                return;
            }

            // Header row
            Rect hdr = listing.GetRect(22f);
            GameFont oldFont = Text.Font;
            Text.Font = GameFont.Tiny;
            GUI.color = new Color(0.85f, 0.85f, 0.85f);
            Widgets.Label(new Rect(hdr.x, hdr.y, hdr.width * 0.44f, 20f), "模块 / 通道");
            Widgets.Label(new Rect(hdr.x + hdr.width * 0.44f, hdr.y, hdr.width * 0.16f, 20f), "所属域");
            Widgets.Label(new Rect(hdr.x + hdr.width * 0.60f, hdr.y, hdr.width * 0.12f, 20f), "平均");
            Widgets.Label(new Rect(hdr.x + hdr.width * 0.72f, hdr.y, hdr.width * 0.12f, 20f), "峰值");
            Widgets.Label(new Rect(hdr.x + hdr.width * 0.84f, hdr.y, hdr.width * 0.16f, 20f), "频次/故障");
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
                Widgets.Label(new Rect(row.x + 4f, row.y + 1f, row.width * 0.43f, 20f), s.DisplayName);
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
                ProfileDomain.MainThread => "主线程",
                ProfileDomain.RenderThread => "渲染线程",
                ProfileDomain.WorkerThread => "后台线程",
                ProfileDomain.EffectPack => "资源包",
                ProfileDomain.RenderPack => "渲染资源包",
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
                ImmersionModuleCategory.Lighting => "动态光照",
                ImmersionModuleCategory.HeatAndSteam => "热浪与雾气",
                ImmersionModuleCategory.Audio => "空间声场与音效",
                ImmersionModuleCategory.SmokeAndWeather => "烟雾与天气",
                ImmersionModuleCategory.ShaderAndReflection => "光影与水面反射",
                _ => "扩展模块"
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
                    "通用世界声场遮挡与距离衰减",
                    ImmersionModuleCategory.Audio,
                    defaultEnabled: true));
                ImmersionModuleRegistry.Register(new SimpleImmersionModule(
                    Audio.AcousticAudioRenderer.RealArtilleryAudioModuleId,
                    "火炮与弹道实录音效资源包 (CC0)",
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
                cachedHudHeader = $"ImmersionCore [烟雾与声场]  主:{mainMs:F2}ms  渲:{renderMs:F2}ms  异:{workerMs:F2}ms";

                System.Text.StringBuilder sb = new(256);
                for (int i = 0; i < HudSnapshots.Count; i++)
                {
                    ScopeSnapshot s = HudSnapshots[i];
                    if (!s.Active && s.FaultCount == 0) continue;
                    sb.Append(s.DisplayName)
                      .Append(": ")
                      .Append(s.AvgMs.ToString("F3"))
                      .Append("ms (峰值 ")
                      .Append(s.PeakMs.ToString("F2"))
                      .Append("ms)");
                    if (s.FaultCount > 0) sb.Append(" [故障:").Append(s.FaultCount).Append(']');
                    sb.AppendLine();
                }
                cachedHudLines = sb.ToString();
            }

            float w = 365f;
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
