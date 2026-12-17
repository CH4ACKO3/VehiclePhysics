using CH4AcKO3.ImmersionCore;
using UnityEngine;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public class SmoothVehicleSettings : ModSettings
    {
        public HullRenderMode defaultRenderMode = HullRenderMode.RealtimeAffine25D;
        public HullRenderMode fallbackRenderMode = HullRenderMode.RealtimeAffine25D;
        public bool enableTurretStabilizer = true;
        public bool enableTurretAutoCenter = true;
        public bool turretAutoCenterRequireNoHostiles = true;
        public float turretAutoCenterDelaySec = 5f;
        public bool enablePhysicsEngine = true;
        public bool enableArrivalHandbrakeDrift = false;
        public bool enableSuspensionRecoil = true;
        public float normalBuildingDamage = 0f;
        public float normalPawnDamage = 0f;
        public float ramBuildingDamage = 1f;
        public float ramPawnDamage = 1f;
        public bool enableRamDamage = true;
        public bool enableFriendlyCollisionDamage = true;
        public bool enableCrewCollisionDamage = true;
        public bool enableRoofCollapsePhysics = true;
        public bool enableTerrainGripPhysics = true;
        public bool enablePlantTreePhysics = true;
        public bool enableEntityCollisionPhysics = true;
        public bool enableWindDustAndExhaust = true;
        public bool replaceVanillaMuzzleFlash = true;
        public bool enableVehicleShadows = true;
        public bool showTurretAimRangeLines = false;
        public bool swapShiftAndCtrlModifiers = false;
        public bool keepHeadingOnStop = true;
        public float baseTurnRateDegPerSec = 165f;
        public int postShotHoldTicks = 60;
        public float seamHysteresisDeg = 3.5f;
        public ImmersionCoreSettings immersion = new ImmersionCoreSettings();

        public override void ExposeData()
        {
            Scribe_Values.Look(ref defaultRenderMode, "defaultRenderMode", HullRenderMode.RealtimeAffine25D);
            Scribe_Values.Look(ref fallbackRenderMode, "fallbackRenderMode", HullRenderMode.RealtimeAffine25D);
            Scribe_Values.Look(ref enableTurretStabilizer, "enableTurretStabilizer", true);
            Scribe_Values.Look(ref enableTurretAutoCenter, "enableTurretAutoCenter", true);
            Scribe_Values.Look(ref turretAutoCenterRequireNoHostiles, "turretAutoCenterRequireNoHostiles", true);
            Scribe_Values.Look(ref turretAutoCenterDelaySec, "turretAutoCenterDelaySec", 5f);
            Scribe_Values.Look(ref enablePhysicsEngine, "enablePhysicsEngine", true);
            Scribe_Values.Look(ref enableArrivalHandbrakeDrift, "enableArrivalHandbrakeDrift", false);
            Scribe_Values.Look(ref enableSuspensionRecoil, "enableSuspensionRecoil", true);
            Scribe_Values.Look(ref normalBuildingDamage, "normalBuildingDamage", 0f);
            Scribe_Values.Look(ref normalPawnDamage, "normalPawnDamage", 0f);
            Scribe_Values.Look(ref ramBuildingDamage, "ramBuildingDamage", 1f);
            Scribe_Values.Look(ref ramPawnDamage, "ramPawnDamage", 1f);
            Scribe_Values.Look(ref enableRamDamage, "enableRamDamage", true);
            Scribe_Values.Look(ref enableFriendlyCollisionDamage, "enableFriendlyCollisionDamage", true);
            Scribe_Values.Look(ref enableCrewCollisionDamage, "enableCrewCollisionDamage", true);
            Scribe_Values.Look(ref enableRoofCollapsePhysics, "enableRoofCollapsePhysics", true);
            Scribe_Values.Look(ref enableTerrainGripPhysics, "enableTerrainGripPhysics", true);
            Scribe_Values.Look(ref enablePlantTreePhysics, "enablePlantTreePhysics", true);
            Scribe_Values.Look(ref enableEntityCollisionPhysics, "enableEntityCollisionPhysics", true);
            Scribe_Values.Look(ref enableWindDustAndExhaust, "enableWindDustAndExhaust", true);
            Scribe_Values.Look(ref replaceVanillaMuzzleFlash, "replaceVanillaMuzzleFlash", true);
            Scribe_Values.Look(ref enableVehicleShadows, "enableVehicleShadows", true);
            Scribe_Values.Look(ref showTurretAimRangeLines, "showTurretAimRangeLines", false);
            Scribe_Values.Look(ref swapShiftAndCtrlModifiers, "swapShiftAndCtrlModifiers", false);
            Scribe_Values.Look(ref keepHeadingOnStop, "keepHeadingOnStop", true);
            Scribe_Values.Look(ref baseTurnRateDegPerSec, "baseTurnRateDegPerSec", 165f);
            Scribe_Values.Look(ref postShotHoldTicks, "postShotHoldTicks", 60);
            Scribe_Values.Look(ref seamHysteresisDeg, "seamHysteresisDeg", 3.5f);
            Scribe_Deep.Look(ref immersion, "immersion");
            immersion ??= new ImmersionCoreSettings();
            base.ExposeData();
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                ImmersionCoreMod.SyncSettings(immersion);
            }
        }
    }

    public class SmoothVehicleMod : Mod
    {
        public static SmoothVehicleSettings Settings { get; private set; } = new SmoothVehicleSettings();
        private Vector2 settingsScrollPos = Vector2.zero;
        private float settingsViewHeight = 560f;
        private int activeTab;

        private static readonly string[] TabLabels = { "VehiclePhysics_PhysicsTab", "VehiclePhysics_ControlsTab", "VehiclePhysics_RenderTab", "VehiclePhysics_SmokeTab", "VehiclePhysics_ModulesTab" };

        public SmoothVehicleMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<SmoothVehicleSettings>();
            Settings.immersion ??= new ImmersionCoreSettings();
            ImmersionCoreMod.Initialize(content?.RootDir, Settings.immersion);
        }

        public override string SettingsCategory() => "Vehicle Physics";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            Rect tabBarRect = new Rect(inRect.x, inRect.y, inRect.width, 32f);
            float tabW = (tabBarRect.width - 4f * (TabLabels.Length - 1)) / TabLabels.Length;
            for (int t = 0; t < TabLabels.Length; t++)
            {
                Rect btnRect = new Rect(tabBarRect.x + t * (tabW + 4f), tabBarRect.y, tabW, 30f);
                bool isCurrent = activeTab == t;
                if (isCurrent)
                {
                    Widgets.DrawBoxSolid(btnRect, new Color(0.24f, 0.30f, 0.38f, 0.95f));
                }
                if (Widgets.ButtonText(btnRect, TabLabels[t].TranslateSimple(), drawBackground: !isCurrent))
                {
                    activeTab = t;
                    settingsScrollPos = Vector2.zero;
                }
            }

            Rect bodyRect = new Rect(inRect.x, inRect.y + 38f, inRect.width, inRect.height - 38f);
            Widgets.DrawMenuSection(bodyRect);
            Rect innerRect = bodyRect.ContractedBy(12f);

            Rect viewRect = new Rect(0f, 0f, innerRect.width - 20f, Mathf.Max(innerRect.height, settingsViewHeight));
            Widgets.BeginScrollView(innerRect, ref settingsScrollPos, viewRect);

            Listing_Standard listing = new Listing_Standard();
            listing.Begin(viewRect);

            if (activeTab == 0)
            {
                DrawPhysicsTab(listing);
            }
            else if (activeTab == 1)
            {
                DrawTurretAndControlTab(listing);
            }
            else if (activeTab == 2)
            {
                DrawRenderingTab(listing);
            }
            else if (activeTab == 3)
            {
                ImmersionCoreMod.DrawOverviewTab(listing);
            }
            else
            {
                ImmersionCoreMod.DrawModulesTab(listing);
                listing.Gap(12f);
                ImmersionCoreMod.DrawProfilerTab(listing);
            }

            settingsViewHeight = listing.CurHeight + 24f;
            listing.End();
            Widgets.EndScrollView();
        }

        private static void DamageSlider(Listing_Standard listing, string key, ref float value)
        {
            listing.Label($"{key.TranslateSimple()}  {Mathf.RoundToInt(value * 100f)}%");
            value = Mathf.RoundToInt(listing.Slider(value, 0f, 1f) * 100f) / 100f;
        }

        private static void DrawPhysicsTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "VehiclePhysics_Driving".TranslateSimple());
            bool prevPhysics = Settings.enablePhysicsEngine;
            listing.CheckboxLabeled(
                "VehiclePhysics_Inertia".TranslateSimple(),
                ref Settings.enablePhysicsEngine,
                "VehiclePhysics_InertiaHint".TranslateSimple());
            if (Settings.enablePhysicsEngine != prevPhysics)
            {
                VehiclePhysicsEngine.OnPhysicsEnabledChanged(Settings.enablePhysicsEngine);
            }
            listing.CheckboxLabeled(
                "VehiclePhysics_Drift".TranslateSimple(),
                ref Settings.enableArrivalHandbrakeDrift,
                "VehiclePhysics_DriftHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Suspension".TranslateSimple(),
                ref Settings.enableSuspensionRecoil,
                "VehiclePhysics_SuspensionHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Grip".TranslateSimple(),
                ref Settings.enableTerrainGripPhysics,
                "VehiclePhysics_GripHint".TranslateSimple());

            listing.Gap(10f);
            DrawSectionHeader(listing, "VehiclePhysics_Collisions".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Damage".TranslateSimple(),
                ref Settings.enableRamDamage,
                "VehiclePhysics_DamageHint".TranslateSimple());
            DamageSlider(listing, "VehiclePhysics_NormalBuildingDamage", ref Settings.normalBuildingDamage);
            DamageSlider(listing, "VehiclePhysics_NormalPawnDamage", ref Settings.normalPawnDamage);
            DamageSlider(listing, "VehiclePhysics_RamBuildingDamage", ref Settings.ramBuildingDamage);
            DamageSlider(listing, "VehiclePhysics_RamPawnDamage", ref Settings.ramPawnDamage);
            listing.CheckboxLabeled(
                "VehiclePhysics_FriendlyDamage".TranslateSimple(),
                ref Settings.enableFriendlyCollisionDamage,
                "VehiclePhysics_FriendlyDamageHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Crew".TranslateSimple(),
                ref Settings.enableCrewCollisionDamage,
                "VehiclePhysics_CrewHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Roof".TranslateSimple(),
                ref Settings.enableRoofCollapsePhysics,
                "VehiclePhysics_RoofHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Plants".TranslateSimple(),
                ref Settings.enablePlantTreePhysics,
                "VehiclePhysics_PlantsHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Runover".TranslateSimple(),
                ref Settings.enableEntityCollisionPhysics,
                "VehiclePhysics_RunoverHint".TranslateSimple());
        }

        private static void DrawTurretAndControlTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "VehiclePhysics_Stabilization".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Stabilize".TranslateSimple(),
                ref Settings.enableTurretStabilizer,
                "VehiclePhysics_StabilizeHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Center".TranslateSimple(),
                ref Settings.enableTurretAutoCenter,
                "VehiclePhysics_CenterHint".TranslateSimple());
            if (Settings.enableTurretAutoCenter)
            {
                listing.CheckboxLabeled(
                    "VehiclePhysics_ClearOnly".TranslateSimple(),
                    ref Settings.turretAutoCenterRequireNoHostiles);
                listing.Label(string.Format("VehiclePhysics_Delay".TranslateSimple(), Settings.turretAutoCenterDelaySec.ToString("F1")));
                Settings.turretAutoCenterDelaySec = listing.Slider(Settings.turretAutoCenterDelaySec, 1f, 20f);
            }

            listing.Label(string.Format("VehiclePhysics_Hold".TranslateSimple(), Settings.postShotHoldTicks));
            Settings.postShotHoldTicks = Mathf.RoundToInt(listing.Slider(Settings.postShotHoldTicks, 0f, 180f));
            listing.CheckboxLabeled(
                "VehiclePhysics_AimLines".TranslateSimple(),
                ref Settings.showTurretAimRangeLines,
                "VehiclePhysics_AimHint".TranslateSimple());

            listing.Gap(10f);
            DrawSectionHeader(listing, "VehiclePhysics_Steering".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Facing".TranslateSimple(),
                ref Settings.keepHeadingOnStop,
                "VehiclePhysics_FacingHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Swap".TranslateSimple(),
                ref Settings.swapShiftAndCtrlModifiers,
                "VehiclePhysics_SwapHint".TranslateSimple());

            listing.Label(string.Format("VehiclePhysics_TurnRate".TranslateSimple(), Settings.baseTurnRateDegPerSec.ToString("F0")));
            Settings.baseTurnRateDegPerSec = listing.Slider(Settings.baseTurnRateDegPerSec, 60f, 360f);
        }

        private static void DrawRenderingTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "VehiclePhysics_Hull".TranslateSimple());
            listing.Label(string.Format("VehiclePhysics_Mode".TranslateSimple(), ModeLabel(Settings.defaultRenderMode)));
            if (listing.ButtonText("VehiclePhysics_ChangeMode".TranslateSimple()))
            {
                Settings.defaultRenderMode = (HullRenderMode)(((int)Settings.defaultRenderMode + 1) % 5);
            }

            listing.Gap(6f);
            listing.Label(string.Format("VehiclePhysics_Backup".TranslateSimple(), ModeLabel(Settings.fallbackRenderMode)));
            if (listing.ButtonText("VehiclePhysics_ChangeBackup".TranslateSimple()))
            {
                Settings.fallbackRenderMode = Settings.fallbackRenderMode switch
                {
                    HullRenderMode.RealtimeAffine25D => HullRenderMode.TopDown360,
                    HullRenderMode.TopDown360 => HullRenderMode.NearestRotate,
                    HullRenderMode.NearestRotate => HullRenderMode.Fixed,
                    _ => HullRenderMode.RealtimeAffine25D
                };
            }

            listing.Gap(6f);
            listing.Label(string.Format("VehiclePhysics_Seam".TranslateSimple(), Settings.seamHysteresisDeg.ToString("F1")));
            Settings.seamHysteresisDeg = listing.Slider(Settings.seamHysteresisDeg, 0f, 10f);

            listing.Gap(10f);
            DrawSectionHeader(listing, "VehiclePhysics_Effects".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Dust".TranslateSimple(),
                ref Settings.enableWindDustAndExhaust,
                "VehiclePhysics_DustHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Flash".TranslateSimple(),
                ref Settings.replaceVanillaMuzzleFlash,
                "VehiclePhysics_FlashHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Shadows".TranslateSimple(),
                ref Settings.enableVehicleShadows);
        }

        private static void DrawSectionHeader(Listing_Standard listing, string title)
        {
            GameFont oldFont = Text.Font;
            Text.Font = GameFont.Small;
            GUI.color = new Color(0.95f, 0.84f, 0.56f);
            listing.Label(title);
            GUI.color = Color.white;
            Text.Font = oldFont;
            listing.GapLine(4f);
        }

        private static string ModeLabel(HullRenderMode mode)
        {
            return mode switch
            {
                HullRenderMode.Fixed => "VehiclePhysics_Fixed".TranslateSimple(),
                HullRenderMode.TopDown360 => "VehiclePhysics_TopDown".TranslateSimple(),
                HullRenderMode.NearestRotate => "VehiclePhysics_Nearest".TranslateSimple(),
                HullRenderMode.DirectionalPack => "VehiclePhysics_Directional".TranslateSimple(),
                HullRenderMode.RealtimeAffine25D => "VehiclePhysics_Affine".TranslateSimple(),
                _ => mode.ToString()
            };
        }
    }
}
