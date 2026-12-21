using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using CH4AcKO3.ImmersionCore.Vfx;

namespace CH4AcKO3.ImmersionCore
{
    public sealed class ImmersionCoreSettings : IExposable
    {
        public bool enableAtmosphereAndVfx = true;
        public string activeSmokeBackendId = "legacy_particles";
        public bool safeVanillaBypass = false;
        public List<string> disabledModuleIds = new();

        public void ExposeData()
        {
            Scribe_Values.Look(ref enableAtmosphereAndVfx, "enableAtmosphereAndVfx", true);
            Scribe_Values.Look(ref activeSmokeBackendId, "activeSmokeBackendId", "legacy_particles");
            Scribe_Values.Look(ref safeVanillaBypass, "safeVanillaBypass", false);
            Scribe_Collections.Look(ref disabledModuleIds, "disabledModuleIds", LookMode.Value);
            disabledModuleIds ??= new List<string>();
        }

        internal bool Active => enableAtmosphereAndVfx && !safeVanillaBypass;

        internal bool IsEnabled(string id)
        {
            foreach (string disabled in disabledModuleIds)
                if (string.Equals(disabled, id, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        internal bool IsActive(string id) => Active && IsEnabled(id);
    }

    internal static class ImmersionCoreMod
    {
        public static ImmersionCoreSettings Settings { get; private set; } = new();

        internal static void Initialize(ImmersionCoreSettings settings)
        {
            Settings = settings ?? new ImmersionCoreSettings();
            SmokeBackendRegistry.SelectBackend(Settings.activeSmokeBackendId);
        }

        internal static void DrawEffects(Listing_Standard listing)
        {
            listing.CheckboxLabeled("VehiclePhysics_Smoke".TranslateSimple(), ref Settings.enableAtmosphereAndVfx);
            DrawEffect(listing, BallisticImpactVfxPack.ModuleId, "VehiclePhysics_Impact");
            DrawEffect(listing, ExplosionVfxPack.ModuleId, "VehiclePhysics_Blast");
            DrawEffect(listing, ArmorRicochetVfxPack.ModuleId, "VehiclePhysics_Ricochet");
            listing.CheckboxLabeled("VehiclePhysics_Pause".TranslateSimple(), ref Settings.safeVanillaBypass);
            listing.Gap(10f);
            VehicleTurretStabilizer.SmoothVehicleMod.DrawSectionHeader(listing, "VehiclePhysics_Sound".TranslateSimple());
            string notice = "VehiclePhysics_BulletSoundsNotice".TranslateSimple();
            Rect noticeRect = listing.GetRect(Text.CalcHeight(notice, listing.ColumnWidth));
            Widgets.DrawHighlightIfMouseover(noticeRect);
            Widgets.Label(noticeRect, notice);
            if (Widgets.ButtonInvisible(noticeRect))
                Application.OpenURL("https://steamcommunity.com/sharedfiles/filedetails/?id=3806470380");
        }

        private static void DrawEffect(Listing_Standard listing, string id, string key)
        {
            bool enabled = Settings.IsEnabled(id);
            bool next = enabled;
            listing.CheckboxLabeled(key.TranslateSimple(), ref next, (key + "Hint").TranslateSimple());
            if (next == enabled) return;
            if (next) Settings.disabledModuleIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            else Settings.disabledModuleIds.Add(id);
        }
    }

    [StaticConstructorOnStartup]
    internal static class ImmersionCoreBootstrap
    {
        private const string HarmonyId = "CH4AcKO3.ImmersionCore";

        static ImmersionCoreBootstrap()
        {
            try
            {
                var harmony = new Harmony(HarmonyId);
                ImmersionCoreLifecycle.ApplyPatches(harmony);
                VfxPrimitives.ApplyPatches(harmony);
                BallisticImpactVfxPack.ApplyPatches(harmony);
                ExplosionVfxPack.ApplyPatches(harmony);
                ArmorRicochetVfxPack.ApplyPatches(harmony);

                var mUiRoot = AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI));
                if (mUiRoot != null)
                {
                    harmony.Patch(mUiRoot, postfix: new HarmonyMethod(typeof(ImmersionCoreBootstrap), nameof(HandlePauseShortcut)));
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[Vehicle Physics] Visual effects initialization failed: {ex}");
            }
        }

        private static void HandlePauseShortcut()
        {
            Event ev = Event.current;
            if (ev == null || ev.type != EventType.KeyDown || !ev.alt || !ev.shift ||
                ev.keyCode != KeyCode.V || Find.CurrentMap == null) return;

            var settings = ImmersionCoreMod.Settings;
            settings.safeVanillaBypass = !settings.safeVanillaBypass;
            string key = settings.safeVanillaBypass ? "ImmersionCore_SafeBypassOn" : "ImmersionCore_SafeBypassOff";
            Messages.Message(key.Translate(), MessageTypeDefOf.NeutralEvent, false);
            ev.Use();
        }
    }
}
