using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Vehicles;
using CH4AcKO3.ImmersionCore;
using UnityEngine;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal sealed class CollisionDamage
    {
        public float friendly, hostile = 1f, neutral;
        public float friendlyBuilding, otherBuilding;
        public float allowedItem, forbiddenItem;
        public float hull, crew;
        private readonly float defaultScale;

        public CollisionDamage(float defaultScale)
        {
            this.defaultScale = defaultScale;
            friendlyBuilding = otherBuilding = allowedItem = forbiddenItem = hull = defaultScale;
        }

        public void Expose(string prefix, bool legacyDamage)
        {
            Scribe_Values.Look(ref friendly, prefix + "FriendlyPawn", 0f);
            Scribe_Values.Look(ref hostile, prefix + "HostilePawn", 1f);
            Scribe_Values.Look(ref neutral, prefix + "NeutralPawn", 0f);
            Scribe_Values.Look(ref otherBuilding, prefix + "BuildingDamage", defaultScale);
            Scribe_Values.Look(ref friendlyBuilding, prefix + "FriendlyBuilding", otherBuilding);
            if (!legacyDamage) friendlyBuilding = otherBuilding = 0f;
            Scribe_Values.Look(ref allowedItem, prefix + "AllowedItem", defaultScale);
            Scribe_Values.Look(ref forbiddenItem, prefix + "ForbiddenItem", defaultScale);
            Scribe_Values.Look(ref hull, prefix + "Hull", legacyDamage ? defaultScale : 0f);
            Scribe_Values.Look(ref crew, prefix + "Crew", 0f);
        }

        private static bool Friendly(VehiclePawn vehicle, Thing target)
        {
            Faction faction = vehicle.Faction;
            return faction != null && target.Faction != null &&
                (target.Faction == faction || faction.RelationKindWith(target.Faction) == FactionRelationKind.Ally);
        }

        public float PawnScale(VehiclePawn vehicle, Pawn pawn)
        {
            if (pawn.HostileTo(vehicle)) return hostile;
            return Friendly(vehicle, pawn) ? friendly : neutral;
        }

        public float BuildingScale(VehiclePawn vehicle, Thing target) =>
            Friendly(vehicle, target) ? friendlyBuilding : otherBuilding;
    }

    internal enum DriveMode { Auto, Wheeled, Tracked, Disabled }

    public class SmoothVehicleSettings : ModSettings
    {
        private DriveMode wheeledDrive, trackedDrive;
        private Dictionary<string, DriveMode> driveModes = new();

        internal DriveMode DriveSetting(VehicleDef def, VehicleDriveType group)
        {
            if (group == VehicleDriveType.Unsupported) return DriveMode.Disabled;
            if (def != null && driveModes.Count != 0 &&
                driveModes.TryGetValue(VehicleMapBridge.SettingsModel(def).defName, out var mode)) return mode;
            return group == VehicleDriveType.Wheeled ? wheeledDrive : trackedDrive;
        }

        internal bool HasDriveOverride(VehicleDef def) => driveModes.ContainsKey(VehicleMapBridge.SettingsModel(def).defName);

        internal void SetDrive(VehicleDef def, VehicleDriveType group, DriveMode? value)
        {
            def = VehicleMapBridge.SettingsModel(def);
            DriveMode before = DriveSetting(def, group);
            if (def != null)
            {
                if (value.HasValue) driveModes[def.defName] = value.Value;
                else driveModes.Remove(def.defName);
            }
            else if (group == VehicleDriveType.Wheeled) wheeledDrive = value ?? DriveMode.Auto;
            else trackedDrive = value ?? DriveMode.Auto;

            DriveMode after = DriveSetting(def, group);
            if (!PhysicsActive || before == after) return;
            VehiclePhysicsEngine.OnPhysicsEnabledChanged(after != DriveMode.Disabled, candidate =>
                (def != null ? VehicleMapBridge.SettingsModel(candidate) == def :
                    VehicleStatConverter.NativeDriveType(candidate) == group && !HasDriveOverride(candidate)) &&
                VehicleStatConverter.ResolveDrive(candidate, group, before) != VehicleStatConverter.ResolveDrive(candidate, group, after),
                before != DriveMode.Disabled && after != DriveMode.Disabled);
        }

        internal void ResetModel(VehicleDef def)
        {
            def = VehicleMapBridge.SettingsModel(def);
            vehicleModes.Remove(def.defName);
            SetDrive(def, VehicleStatConverter.NativeDriveType(def), null);
        }

        private void ExposeDriveSettings()
        {
            bool wheelsAsTracks = false, wheelsEnabled = true, tracksEnabled = true;
            Dictionary<string, bool> oldOverrides = null;
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                Scribe_Values.Look(ref wheelsAsTracks, "wheelsAsTracks", false);
                Scribe_Values.Look(ref wheelsEnabled, "wheeledPhysics", true);
                Scribe_Values.Look(ref tracksEnabled, "trackedPhysics", true);
                Scribe_Collections.Look(ref oldOverrides, "vehiclePhysics", LookMode.Value, LookMode.Value);
            }

            DriveMode oldDrive = wheelsAsTracks ? DriveMode.Tracked : DriveMode.Auto;
            Scribe_Values.Look(ref wheeledDrive, "wheeledDrive", wheelsEnabled ? oldDrive : DriveMode.Disabled);
            Scribe_Values.Look(ref trackedDrive, "trackedDrive", tracksEnabled ? DriveMode.Auto : DriveMode.Disabled);
            Scribe_Collections.Look(ref driveModes, "driveModes", LookMode.Value, LookMode.Value);
            driveModes ??= new();
            if (oldOverrides != null)
                foreach (var pair in oldOverrides)
                    driveModes.TryAdd(pair.Key, pair.Value ? oldDrive : DriveMode.Disabled);
        }

        public HullRenderMode wheeledMode = HullRenderMode.TopDown360;
        public Dictionary<string, HullRenderMode> vehicleModes = new();

        public HullRenderMode HullMode(VehicleDef def)
        {
            if (vehicleModes.Count != 0 &&
                vehicleModes.TryGetValue(VehicleMapBridge.SettingsModel(def).defName, out HullRenderMode mode)) return mode;
            return def.GetModExtension<SmoothVehicleExtension>()?.renderMode ??
                (VehicleStatConverter.NativeDriveType(def) == VehicleDriveType.Wheeled ? wheeledMode : defaultRenderMode);
        }

        public HullRenderMode defaultRenderMode = HullRenderMode.RealtimeAffine25D;
        public HullRenderMode fallbackRenderMode = HullRenderMode.RealtimeAffine25D;
        public bool enableTurretStabilizer = true;
        // Only the preset owns this snapshot. Gameplay always reads the editable values.
        private Dictionary<string, float> beforeHardcore;
        internal bool Hardcore => beforeHardcore != null;

        internal void SetHardcore(bool enabled)
        {
            if (enabled == Hardcore) return;
            if (enabled) beforeHardcore = new();
            void Option(string key, ref bool value)
            {
                if (enabled)
                {
                    beforeHardcore[key] = value ? 1f : 0f;
                    value = true;
                }
                else if (value && beforeHardcore.TryGetValue(key, out float previous)) value = previous != 0f;
            }
            void Damage(string key, ref float value)
            {
                if (enabled)
                {
                    beforeHardcore[key] = value;
                    value = 1f;
                }
                else if (value == 1f && beforeHardcore.TryGetValue(key, out float previous)) value = previous;
            }

            Option(nameof(enablePhysicsEngine), ref enablePhysicsEngine);
            Option(nameof(enableEntityCollisionPhysics), ref enableEntityCollisionPhysics);
            Option(nameof(enableEffectiveArmor), ref enableEffectiveArmor);
            Option(nameof(enableArmorRicochet), ref enableArmorRicochet);
            Option(nameof(enableArmorNormalization), ref enableArmorNormalization);
            Option(nameof(enableArmorOvermatch), ref enableArmorOvermatch);
            Option(nameof(enableArmorScreens), ref enableArmorScreens);
            Option(nameof(enableArmorSpall), ref enableArmorSpall);
            Option(nameof(enableCrewLayout), ref enableCrewLayout);
            Option(nameof(enableCrewEffects), ref enableCrewEffects);
            Option(nameof(enableCrewEfficiency), ref enableCrewEfficiency);
            Damage("normalHostilePawn", ref normal.hostile);
            Damage("normalHull", ref normal.hull);
            Damage("normalCrew", ref normal.crew);
            Damage("ramHostilePawn", ref ram.hostile);
            Damage("ramHull", ref ram.hull);
            Damage("ramCrew", ref ram.crew);
            if (!enabled) beforeHardcore = null;
        }

        public bool enableCrewEffects;
        public bool enableCrewEfficiency;
        internal bool CrewEfficiency => enableCrewEfficiency;
        internal bool PhysicsActive => enablePhysicsEngine;
        internal bool EntityCollisionActive => enableEntityCollisionPhysics;
        internal bool EffectiveArmor => enableEffectiveArmor;
        internal bool ArmorRicochet => enableArmorRicochet;
        internal bool ArmorNormalization => enableArmorNormalization;
        internal bool ArmorOvermatch => enableArmorOvermatch;
        internal bool ArmorScreens => enableArmorScreens;
        internal bool ArmorSpall => enableArmorSpall;
        internal bool CrewLayout => enableCrewLayout;
        internal bool CrewEffects => enableCrewEffects;

        public bool enableEffectiveArmor;
        public bool enableArmorRicochet = true;
        public bool enableArmorNormalization = true;
        public bool enableArmorOvermatch = true;
        public bool enableArmorScreens = true;
        public bool enableArmorSpall;
        public bool enableCrewLayout;
        public bool enableTurretAutoCenter = true;
        public bool turretAutoCenterRequireNoHostiles = true;
        public float turretAutoCenterDelaySec = 5f;
        public bool enablePhysicsEngine = true;
        public bool enableArrivalHandbrakeDrift = false;
        public bool enableSuspensionRecoil = true;
        internal readonly CollisionDamage normal = new(0f);
        internal readonly CollisionDamage ram = new(1f);
        public bool enableRoofCollapsePhysics = true;
        public bool enableTerrainEffects = true;
        public bool TerrainGripActive => enableTerrainEffects && enableTerrainGripPhysics;
        public bool enableTerrainGripPhysics = true;
        public float groundFriction = 1f;
        public float defaultSpeed = 1f;
        public bool ignoreSpeedZonesDuringThreat;
        public bool enablePlantTreePhysics = true;
        public bool enableEntityCollisionPhysics = true;
        public bool enableWindDustAndExhaust = true;
        public bool replaceVanillaMuzzleFlash = true;
        public bool enableVehicleShadows = true;
        public bool showTurretAimRangeLines = false;
        public bool swapShiftAndCtrlModifiers = false;
        public bool alwaysDraftOnManualExit;
        internal const int MinBrakeTicks = 24, DefaultBrakeTicks = 36, MaxBrakeTicks = 60;
        internal int brakeAfterTicks = DefaultBrakeTicks;
        internal const int MinReleaseTicks = 72, DefaultReleaseTicks = 90, MaxReleaseTicks = 180;
        internal int releaseAfterTicks = DefaultReleaseTicks;
        public bool keepHeadingOnStop = true;
        public float baseTurnRateDegPerSec = 165f;
        public int postShotHoldTicks = 60;
        public float seamHysteresisDeg = 3.5f;
        public ImmersionCoreSettings immersion = new ImmersionCoreSettings();

        public override void ExposeData()
        {
            ExposeDriveSettings();
            Scribe_Values.Look(ref brakeAfterTicks, "brakeAfterTicks", DefaultBrakeTicks);
            Scribe_Values.Look(ref releaseAfterTicks, "releaseAfterTicks", DefaultReleaseTicks);
            brakeAfterTicks = Mathf.Clamp(brakeAfterTicks, MinBrakeTicks, MaxBrakeTicks);
            releaseAfterTicks = Mathf.Clamp(releaseAfterTicks, MinReleaseTicks, MaxReleaseTicks);
            Scribe_Values.Look(ref wheeledMode, "wheeledMode", HullRenderMode.TopDown360);
            Scribe_Collections.Look(ref vehicleModes, "vehicleModes", LookMode.Value, LookMode.Value);
            vehicleModes ??= new();
            Scribe_Values.Look(ref defaultRenderMode, "defaultRenderMode", HullRenderMode.RealtimeAffine25D);
            Scribe_Values.Look(ref fallbackRenderMode, "fallbackRenderMode", HullRenderMode.RealtimeAffine25D);
            Scribe_Values.Look(ref enableTurretStabilizer, "enableTurretStabilizer", true);
            bool legacyHardcore = false;
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                Scribe_Values.Look(ref legacyHardcore, "hardcore", false);
            Scribe_Collections.Look(ref beforeHardcore, "beforeHardcore", LookMode.Value, LookMode.Value);
            Scribe_Values.Look(ref enableCrewEffects, "enableCrewEffects", false);
            Scribe_Values.Look(ref enableCrewEfficiency, "enableCrewEfficiency", false);
            Scribe_Values.Look(ref enableEffectiveArmor, "enableEffectiveArmor", false);
            Scribe_Values.Look(ref enableArmorRicochet, "enableArmorRicochet", true);
            Scribe_Values.Look(ref enableArmorNormalization, "enableArmorNormalization", true);
            Scribe_Values.Look(ref enableArmorOvermatch, "enableArmorOvermatch", true);
            Scribe_Values.Look(ref enableArmorScreens, "enableArmorScreens", true);
            Scribe_Values.Look(ref enableArmorSpall, "enableArmorSpall", false);
            Scribe_Values.Look(ref enableCrewLayout, "enableCrewLayout", false);
            Scribe_Values.Look(ref enableTurretAutoCenter, "enableTurretAutoCenter", true);
            Scribe_Values.Look(ref turretAutoCenterRequireNoHostiles, "turretAutoCenterRequireNoHostiles", true);
            Scribe_Values.Look(ref turretAutoCenterDelaySec, "turretAutoCenterDelaySec", 5f);
            Scribe_Values.Look(ref enablePhysicsEngine, "enablePhysicsEngine", true);
            Scribe_Values.Look(ref enableArrivalHandbrakeDrift, "enableArrivalHandbrakeDrift", false);
            Scribe_Values.Look(ref enableSuspensionRecoil, "enableSuspensionRecoil", true);
            bool legacyDamage = true;
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                Scribe_Values.Look(ref legacyDamage, "enableRamDamage", true);
            normal.Expose("normal", legacyDamage);
            ram.Expose("ram", legacyDamage);
            Scribe_Values.Look(ref enableRoofCollapsePhysics, "enableRoofCollapsePhysics", true);
            Scribe_Values.Look(ref enableTerrainEffects, "enableTerrainEffects", true);
            Scribe_Values.Look(ref enableTerrainGripPhysics, "enableTerrainGripPhysics", true);
            Scribe_Values.Look(ref groundFriction, "groundFriction", 1f);
            groundFriction = Mathf.Clamp(groundFriction, 0.5f, 3f);
            Scribe_Values.Look(ref defaultSpeed, "defaultSpeed", 1f);
            defaultSpeed = Mathf.Clamp(defaultSpeed, 0.1f, 1f);
            Scribe_Values.Look(ref ignoreSpeedZonesDuringThreat, "ignoreSpeedZonesDuringThreat");
            Scribe_Values.Look(ref enablePlantTreePhysics, "enablePlantTreePhysics", true);
            Scribe_Values.Look(ref enableEntityCollisionPhysics, "enableEntityCollisionPhysics", true);
            if (legacyHardcore) SetHardcore(true);
            Scribe_Values.Look(ref enableWindDustAndExhaust, "enableWindDustAndExhaust", true);
            Scribe_Values.Look(ref replaceVanillaMuzzleFlash, "replaceVanillaMuzzleFlash", true);
            Scribe_Values.Look(ref enableVehicleShadows, "enableVehicleShadows", true);
            Scribe_Values.Look(ref showTurretAimRangeLines, "showTurretAimRangeLines", false);
            Scribe_Values.Look(ref swapShiftAndCtrlModifiers, "swapShiftAndCtrlModifiers", false);
            Scribe_Values.Look(ref alwaysDraftOnManualExit, "alwaysDraftOnManualExit", false);
            Scribe_Values.Look(ref keepHeadingOnStop, "keepHeadingOnStop", true);
            Scribe_Values.Look(ref baseTurnRateDegPerSec, "baseTurnRateDegPerSec", 165f);
            Scribe_Values.Look(ref postShotHoldTicks, "postShotHoldTicks", 60);
            Scribe_Values.Look(ref seamHysteresisDeg, "seamHysteresisDeg", 3.5f);
            Scribe_Deep.Look(ref immersion, "immersion");
            immersion ??= new ImmersionCoreSettings();
            base.ExposeData();
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                ImmersionCoreMod.Initialize(immersion);
            }
        }
    }

    public partial class SmoothVehicleMod : Mod
    {
        private static SmoothVehicleSettings local = new();
        public static SmoothVehicleSettings Settings => MultiplayerOrders.Active
            ? Current.Game?.GetComponent<SmoothVehicleGameComponent>()?.SessionSettings ?? local : local;
        private Vector2 settingsScrollPos = Vector2.zero;
        private float settingsViewHeight = 560f;
        private int activeTab;

        private static readonly string[] TabLabels = { "VehiclePhysics_PhysicsTab", "VehiclePhysics_ControlsTab",
            "VehiclePhysics_ImpactTab", "VehiclePhysics_ArmorTab", "VehiclePhysics_VehiclesTab", "VehiclePhysics_SmokeTab", "VehiclePhysics_MultiplayerTab" };
        private static bool MultiplayerInstalled => ModsConfig.IsActive("rwmt.multiplayer") || ModsConfig.IsActive("rimworld.multiplayer");
        private static int MultiplayerTab => TabLabels.Length - 1;

        public SmoothVehicleMod(ModContentPack content) : base(content)
        {
            local = GetSettings<SmoothVehicleSettings>();
            if (MultiplayerInstalled) MultiplayerPreferences.Load();
            Settings.immersion ??= new ImmersionCoreSettings();
            ImmersionCoreMod.Initialize(Settings.immersion);
        }

        public override string SettingsCategory() => "Vehicle Physics";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            bool inSession = MultiplayerOrders.Networked;
            int tabCount = inSession || MultiplayerInstalled ? TabLabels.Length : MultiplayerTab;
            if (inSession && activeTab != MultiplayerTab) SelectTab(MultiplayerTab);
            if (activeTab >= tabCount) SelectTab(0);
            Rect tabBarRect = new Rect(inRect.x, inRect.y, inRect.width, 32f);
            float tabW = (tabBarRect.width - 4f * (tabCount - 1)) / tabCount;
            for (int t = 0; t < tabCount; t++)
            {
                Rect btnRect = new Rect(tabBarRect.x + t * (tabW + 4f), tabBarRect.y, tabW, 30f);
                string title = TabLabels[t].TranslateSimple();
                if (inSession && t != MultiplayerTab)
                    TooltipHandler.TipRegion(btnRect, "VehiclePhysics_SessionSettings".TranslateSimple());
                else if (Text.CalcSize(title).x > tabW - 10f)
                    TooltipHandler.TipRegion(btnRect, title);
                title = title.Truncate(tabW - 10f);
                if (activeTab == t || inSession)
                {
                    var oldColor = GUI.color;
                    if (activeTab == t) Widgets.DrawBoxSolid(btnRect, new Color(0.24f, 0.30f, 0.38f, 0.95f));
                    else GUI.color = Color.gray;
                    TextAnchor old = Text.Anchor;
                    Text.Anchor = TextAnchor.MiddleCenter;
                    Widgets.Label(btnRect, title);
                    Text.Anchor = old;
                    GUI.color = oldColor;
                }
                else if (Widgets.ButtonText(btnRect, title))
                    SelectTab(t);
            }

            Rect bodyRect = new Rect(inRect.x, inRect.y + 38f, inRect.width, inRect.height - 38f);
            Widgets.DrawMenuSection(bodyRect);
            Rect innerRect = bodyRect.ContractedBy(12f);

            Rect viewRect = new Rect(0f, 0f, innerRect.width - 20f, Mathf.Max(innerRect.height, settingsViewHeight));
            Widgets.BeginScrollView(innerRect, ref settingsScrollPos, viewRect);

            Listing_Standard listing = new Listing_Standard();
            // Keep long vehicle lists in one column while measuring the scroll content.
            listing.Begin(new Rect(0f, 0f, viewRect.width, 100000f));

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
                DrawCollisionTab(listing);
            }
            else if (activeTab == 3)
            {
                DrawArmorTab(listing);
            }
            else if (activeTab == 4)
            {
                DrawVehiclesTab(listing);
            }
            else if (activeTab == MultiplayerTab)
            {
                DrawMultiplayerTab(listing, inSession);
            }
            else
            {
                DrawRenderingTab(listing);
                ImmersionCoreMod.DrawEffects(listing);
            }

            settingsViewHeight = listing.CurHeight + 24f;
            listing.End();
            Widgets.EndScrollView();
        }

        private void SelectTab(int tab)
        {
            activeTab = tab;
            settingsScrollPos = Vector2.zero;
            settingsViewHeight = 0f;
        }

        private static Rect DamageColumn(Rect row, int index)
        {
            float width = row.width * 0.32f;
            return new Rect(row.xMax - (2 - index) * width + 6f, row.y, width - 12f, row.height);
        }

        private static void DamageSlider(Rect rect, ref float value)
        {
            Rect label = new Rect(rect.xMax - 62f, rect.y, 62f, rect.height);
            rect.width -= 66f;
            // log(1 + 8x) maps factors 0, 1 and 10 to 0, 0.5 and 1.
            float position = Mathf.Log(1f + 8f * Mathf.Clamp(value, 0f, 10f), 81f);
            float next = Widgets.HorizontalSlider(rect, position, 0f, 1f, true);
            if (next != position)
            {
                if (Mathf.Abs(next - 0.5f) < 0.009f) next = 0.5f;
                value = Mathf.RoundToInt((Mathf.Pow(81f, next) - 1f) * 12.5f) / 100f;
            }
            Widgets.Label(label, Mathf.RoundToInt(value * 100f) + "%");
        }

        private static void DamageRow(Listing_Standard listing, string key, ref float normal, ref float ram)
        {
            string label = key.TranslateSimple();
            Rect row = listing.GetRect(Mathf.Max(32f, Text.CalcHeight(label, listing.ColumnWidth * 0.36f) + 4f));
            TextAnchor old = Text.Anchor;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(row.LeftPart(0.36f), label);
            Text.Anchor = TextAnchor.MiddleRight;
            DamageSlider(DamageColumn(row, 0), ref normal);
            DamageSlider(DamageColumn(row, 1), ref ram);
            Text.Anchor = old;
        }

        private static void DrawPhysicsTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "VehiclePhysics_Driving".TranslateSimple());
            bool prevPhysics = Settings.PhysicsActive;
            bool hardcore = Settings.Hardcore;
            listing.CheckboxLabeled("VehiclePhysics_Hardcore".TranslateSimple(), ref hardcore,
                "VehiclePhysics_HardcoreHint".TranslateSimple());
            if (hardcore != Settings.Hardcore) Settings.SetHardcore(hardcore);
            if (hardcore) listing.Label("VehiclePhysics_HardcoreHint".TranslateSimple());
            listing.CheckboxLabeled("VehiclePhysics_Inertia".TranslateSimple(), ref Settings.enablePhysicsEngine, "VehiclePhysics_InertiaHint".TranslateSimple());
            if (Settings.PhysicsActive != prevPhysics)
            {
                VehiclePhysicsEngine.OnPhysicsEnabledChanged(Settings.PhysicsActive);
            }
            listing.Label("VehiclePhysics_DefaultSpeed".TranslateSimple() + "  " + Settings.defaultSpeed.ToStringPercent());
            Settings.defaultSpeed = Mathf.Round(listing.Slider(Settings.defaultSpeed, 0.1f, 1f) * 20f) / 20f;
            listing.CheckboxLabeled("VehiclePhysics_IgnoreSpeedZones".TranslateSimple(), ref Settings.ignoreSpeedZonesDuringThreat,
                "VehiclePhysics_IgnoreSpeedZonesHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Drift".TranslateSimple(),
                ref Settings.enableArrivalHandbrakeDrift,
                "VehiclePhysics_DriftHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Suspension".TranslateSimple(),
                ref Settings.enableSuspensionRecoil,
                "VehiclePhysics_SuspensionHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_TerrainEffects".TranslateSimple(),
                ref Settings.enableTerrainEffects,
                "VehiclePhysics_TerrainEffectsHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Grip".TranslateSimple(),
                ref Settings.enableTerrainGripPhysics,
                "VehiclePhysics_GripHint".TranslateSimple());
            listing.Label("VehiclePhysics_GroundFriction".TranslateSimple() + "  " + Settings.groundFriction.ToStringPercent());
            Settings.groundFriction = Mathf.Round(listing.Slider(Settings.groundFriction, 0.5f, 3f) * 20f) / 20f;
        }

        private static void DrawCollisionTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "VehiclePhysics_Collisions".TranslateSimple());
            CollisionDamage normal = Settings.normal, ram = Settings.ram;
            string ramLabel = "VehiclePhysics_Ramming".TranslateSimple();
            Rect header = listing.GetRect(Mathf.Max(30f, Text.CalcHeight(ramLabel, listing.ColumnWidth * 0.32f - 12f) + 4f));
            TextAnchor old = Text.Anchor;
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(DamageColumn(header, 0), "VehiclePhysics_Normal".TranslateSimple());
            Widgets.Label(DamageColumn(header, 1), ramLabel);
            Text.Anchor = old;
            DamageRow(listing, "VehiclePhysics_FriendlyPawn", ref normal.friendly, ref ram.friendly);
            DamageRow(listing, "VehiclePhysics_HostilePawn", ref normal.hostile, ref ram.hostile);
            DamageRow(listing, "VehiclePhysics_NeutralPawn", ref normal.neutral, ref ram.neutral);
            listing.GapLine(4f);
            DamageRow(listing, "VehiclePhysics_FriendlyBuilding", ref normal.friendlyBuilding, ref ram.friendlyBuilding);
            DamageRow(listing, "VehiclePhysics_OtherBuilding", ref normal.otherBuilding, ref ram.otherBuilding);
            listing.GapLine(4f);
            DamageRow(listing, "VehiclePhysics_AllowedItem", ref normal.allowedItem, ref ram.allowedItem);
            DamageRow(listing, "VehiclePhysics_ForbiddenItem", ref normal.forbiddenItem, ref ram.forbiddenItem);
            listing.GapLine(4f);
            DamageRow(listing, "VehiclePhysics_HullDamage", ref normal.hull, ref ram.hull);
            DamageRow(listing, "VehiclePhysics_Crew", ref normal.crew, ref ram.crew);
            listing.GapLine();
            listing.CheckboxLabeled(
                "VehiclePhysics_Roof".TranslateSimple(),
                ref Settings.enableRoofCollapsePhysics,
                "VehiclePhysics_RoofHint".TranslateSimple());
            listing.CheckboxLabeled(
                "VehiclePhysics_Plants".TranslateSimple(),
                ref Settings.enablePlantTreePhysics,
                "VehiclePhysics_PlantsHint".TranslateSimple());
            listing.CheckboxLabeled("VehiclePhysics_Runover".TranslateSimple(), ref Settings.enableEntityCollisionPhysics, "VehiclePhysics_RunoverHint".TranslateSimple());
        }

        private static void DrawArmorTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "VehiclePhysics_Armor".TranslateSimple());
            listing.CheckboxLabeled("VehiclePhysics_EffectiveArmor".TranslateSimple(), ref Settings.enableEffectiveArmor, "VehiclePhysics_EffectiveArmorHint".TranslateSimple());
            if (Settings.EffectiveArmor)
            {
                listing.CheckboxLabeled("VehiclePhysics_ArmorRicochet".TranslateSimple(), ref Settings.enableArmorRicochet);
                if (VehicleAmmunition.HasCE)
                {
                    listing.CheckboxLabeled("VehiclePhysics_ArmorNormalization".TranslateSimple(), ref Settings.enableArmorNormalization);
                    listing.CheckboxLabeled("VehiclePhysics_ArmorOvermatch".TranslateSimple(), ref Settings.enableArmorOvermatch);
                    listing.CheckboxLabeled("VehiclePhysics_ArmorScreens".TranslateSimple(), ref Settings.enableArmorScreens);
                    listing.CheckboxLabeled("VehiclePhysics_ArmorSpall".TranslateSimple(), ref Settings.enableArmorSpall, "VehiclePhysics_SpallHint".TranslateSimple());
                }
            }

            listing.Gap(10f);
            DrawSectionHeader(listing, "VehiclePhysics_ArmorCrew".TranslateSimple());
            listing.CheckboxLabeled("VehiclePhysics_CrewLayout".TranslateSimple(), ref Settings.enableCrewLayout, "VehiclePhysics_CrewLayoutHint".TranslateSimple());
            listing.CheckboxLabeled("VehiclePhysics_CrewEffects".TranslateSimple(), ref Settings.enableCrewEffects, "VehiclePhysics_CrewEffectsHint".TranslateSimple());
            listing.CheckboxLabeled("VehiclePhysics_CrewEfficiency".TranslateSimple(), ref Settings.enableCrewEfficiency, "VehiclePhysics_CrewEfficiencyHint".TranslateSimple());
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
            listing.CheckboxLabeled("VehiclePhysics_DraftOnExit".TranslateSimple(), ref Settings.alwaysDraftOnManualExit);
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

        private List<IGrouping<ModContentPack, VehicleDef>> modelGroups;
        private readonly HashSet<ModContentPack> expandedMods = new();
        private readonly HashSet<ModContentPack> collapsedMatches = new();
        private readonly List<VehicleDef> matchingModels = new();
        private string modelFilter = "";
        private bool modifiedOnly;

        public override void WriteSettings()
        {
            if (!MultiplayerOrders.Networked) base.WriteSettings();
            MultiplayerPreferences.Save();
            expandedMods.Clear();
            collapsedMatches.Clear();
            modelFilter = "";
            modifiedOnly = false;
            if (activeTab == 4) settingsScrollPos = Vector2.zero;
        }

        private void DrawVehiclesTab(Listing_Standard listing)
        {
            Rect search = listing.GetRect(34f);
            Widgets.Label(search.LeftPart(0.22f), "VehiclePhysics_FindModel".TranslateSimple());
            string previousFilter = modelFilter;
            bool previousModifiedOnly = modifiedOnly;
            modelFilter = Widgets.TextField(new Rect(search.x + search.width * 0.22f, search.y, search.width * 0.47f, 30f), modelFilter);
            Widgets.CheckboxLabeled(search.RightPart(0.29f), "VehiclePhysics_ModifiedOnly".TranslateSimple(), ref modifiedOnly);
            if (previousFilter != modelFilter || previousModifiedOnly != modifiedOnly)
            {
                collapsedMatches.Clear();
                settingsScrollPos = Vector2.zero;
            }
            listing.GapLine();
            DrawVehicleRow(listing, "VehiclePhysics_Model".TranslateSimple(), VehicleDriveType.Unsupported, null);
            DrawVehicleRow(listing, "VehiclePhysics_WheelsGroup".TranslateSimple(), VehicleDriveType.Wheeled, null);
            DrawVehicleRow(listing, "VehiclePhysics_TracksGroup".TranslateSimple(), VehicleDriveType.Tracked, null);
            listing.GapLine();

            modelGroups ??= DefDatabase<VehicleDef>.AllDefsListForReading
                .Where(def => VehicleMapBridge.SettingsModel(def) == def &&
                    VehicleStatConverter.NativeDriveType(def) != VehicleDriveType.Unsupported)
                .OrderBy(def => def.label).ThenBy(def => def.defName)
                .GroupBy(def => def.modContentPack).OrderBy(group => group.Key?.Name).ToList();
            bool filtering = modifiedOnly || !modelFilter.NullOrEmpty();
            foreach (var group in modelGroups)
            {
                ModContentPack mod = group.Key;
                bool matchMod = modelFilter.NullOrEmpty() || Matches(mod?.Name) || Matches(mod?.PackageId);
                matchingModels.Clear();
                foreach (VehicleDef def in group)
                {
                    if (modifiedOnly && !Settings.HasDriveOverride(def) && !Settings.vehicleModes.ContainsKey(def.defName)) continue;
                    if (matchMod || Matches(def.defName) || Matches(def.label)) matchingModels.Add(def);
                }
                if (matchingModels.Count == 0 || !DrawModHeader(listing, mod, matchingModels.Count, filtering)) continue;
                foreach (VehicleDef def in matchingModels)
                    DrawVehicleRow(listing, def.LabelCap, VehicleStatConverter.NativeDriveType(def), def);
            }

            listing.GapLine();
            Rect fallback = listing.GetRect(34f);
            Widgets.Label(fallback.LeftPart(0.46f), "VehiclePhysics_Backup".TranslateSimple());
            DrawHullButton(fallback.RightPart(0.53f), null, VehicleDriveType.Unsupported, Settings.fallbackRenderMode);
            listing.Label(string.Format("VehiclePhysics_Seam".TranslateSimple(), Settings.seamHysteresisDeg.ToString("F1")));
            Settings.seamHysteresisDeg = listing.Slider(Settings.seamHysteresisDeg, 0f, 10f);
        }

        private bool DrawModHeader(Listing_Standard listing, ModContentPack mod, int count, bool filtering)
        {
            // Filtering starts expanded and leaves the unfiltered list untouched.
            var toggled = filtering ? collapsedMatches : expandedMods;
            bool expanded = filtering ? !toggled.Contains(mod) : toggled.Contains(mod);
            Rect row = listing.GetRect(32f);
            Widgets.DrawLightHighlight(row);
            Widgets.DrawHighlightIfMouseover(row);
            GUI.DrawTexture(new Rect(row.x + 6f, row.y + 8f, 16f, 16f), expanded ? TexButton.Collapse : TexButton.Reveal);
            string name = mod?.Name ?? "RimWorld";
            Rect title = new Rect(row.x + 30f, row.y, row.width - 90f, row.height);
            var old = Text.Anchor;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(title, name.Truncate(title.width));
            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(row.ContractedBy(6f, 0f), count.ToString());
            Text.Anchor = old;
            TooltipHandler.TipRegion(row, name + "\n" + mod?.PackageId);
            if (Widgets.ButtonInvisible(row))
            {
                if (!toggled.Add(mod)) toggled.Remove(mod);
                expanded = !expanded;
            }
            listing.Gap(3f);
            return expanded;
        }

        private bool Matches(string text) => text?.IndexOf(modelFilter, System.StringComparison.OrdinalIgnoreCase) >= 0;

        private static void DrawVehicleRow(Listing_Standard listing, string label, VehicleDriveType group, VehicleDef def)
        {
            Rect row = listing.GetRect(34f);
            float width = row.width - 88f;
            Rect name = new Rect(row.x, row.y + 4f, width * 0.30f - 6f, 26f);
            Rect drive = new Rect(row.x + width * 0.30f, row.y, width * 0.32f - 6f, 30f);
            Rect hull = new Rect(row.x + width * 0.62f, row.y, width * 0.38f - 6f, 30f);
            Widgets.Label(name, label.Truncate(name.width));
            if (group == VehicleDriveType.Unsupported)
            {
                var old = Text.Anchor;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(drive, "VehiclePhysics_DriveType".TranslateSimple());
                Widgets.Label(hull, "VehiclePhysics_Hull".TranslateSimple());
                Text.Anchor = old;
                return;
            }

            if (def != null)
                TooltipHandler.TipRegion(name, label + "\n" + def.modContentPack?.Name + "\n" + def.defName);
            DrawDriveButton(drive, def, group);
            if (def == null || VehicleHeadingEngine.CanConfigureHull(def))
            {
                HullRenderMode mode = def != null ? Settings.HullMode(def) :
                    group == VehicleDriveType.Wheeled ? Settings.wheeledMode : Settings.defaultRenderMode;
                DrawHullButton(hull, def, group, mode);
            }
            else
            {
                var old = Text.Anchor;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(hull, ModeLabel(HullRenderMode.Fixed));
                Text.Anchor = old;
            }

            Rect reset = new Rect(row.xMax - 88f, row.y, 88f, 30f);
            bool wheels = group == VehicleDriveType.Wheeled;
            bool modified = def != null
                ? Settings.HasDriveOverride(def) || Settings.vehicleModes.ContainsKey(def.defName)
                : Settings.DriveSetting(null, group) != DriveMode.Auto || (wheels
                    ? Settings.wheeledMode != HullRenderMode.TopDown360
                    : Settings.defaultRenderMode != HullRenderMode.RealtimeAffine25D);
            if (!modified || !Widgets.ButtonText(reset, "Reset".TranslateSimple().Truncate(reset.width - 8f))) return;
            if (def != null) Settings.ResetModel(def);
            else
            {
                Settings.SetDrive(null, group, DriveMode.Auto);
                if (wheels) Settings.wheeledMode = HullRenderMode.TopDown360;
                else Settings.defaultRenderMode = HullRenderMode.RealtimeAffine25D;
            }
        }

        private static bool ModeButton(Rect rect, string text, bool inherited)
        {
            if (inherited) text = "VehiclePhysics_Inherited".TranslateSimple() + " · " + text;
            TooltipHandler.TipRegion(rect, text);
            return Widgets.ButtonText(rect, text.Truncate(rect.width - 34f) + "  ▾");
        }

        private static string DriveLabel(DriveMode mode) => mode switch
        {
            DriveMode.Wheeled => "VehiclePhysics_Wheeled".TranslateSimple(),
            DriveMode.Tracked => "VehiclePhysics_Tracked".TranslateSimple(),
            DriveMode.Disabled => "VehiclePhysics_DisablePhysics".TranslateSimple(),
            _ => "VehiclePhysics_AutoDrive".TranslateSimple()
        };

        private static void DrawDriveButton(Rect rect, VehicleDef def, VehicleDriveType group)
        {
            DriveMode mode = Settings.DriveSetting(def, group);
            bool inherited = def != null && !Settings.HasDriveOverride(def);
            string current = DriveLabel(mode);
            if (mode != DriveMode.Disabled && (inherited || def == null || (mode == DriveMode.Tracked && VehicleStatConverter.IsAircraft(def))))
                current = DriveLabel(VehicleStatConverter.ResolveDrive(def, group, mode) == VehicleDriveType.Tracked
                    ? DriveMode.Tracked : DriveMode.Wheeled);
            if (!ModeButton(rect, current, inherited)) return;

            var options = new List<FloatMenuOption>();
            if (def != null)
                options.Add(new FloatMenuOption("VehiclePhysics_Inherit".TranslateSimple(), () => Settings.SetDrive(def, group, null)));
            foreach (DriveMode choice in System.Enum.GetValues(typeof(DriveMode)))
            {
                if (VehicleStatConverter.IsAircraft(def) && choice is DriveMode.Tracked or DriveMode.Wheeled) continue;
                options.Add(new FloatMenuOption(DriveLabel(choice), () => Settings.SetDrive(def, group, choice)));
            }
            Find.WindowStack.Add(new FloatMenu(options));
        }

        private static void DrawHullButton(Rect rect, VehicleDef def, VehicleDriveType drive, HullRenderMode mode)
        {
            if (!ModeButton(rect, ModeLabel(mode), def != null && !Settings.vehicleModes.ContainsKey(def.defName))) return;

            var options = new List<FloatMenuOption>();
            if (def != null)
                options.Add(new FloatMenuOption("VehiclePhysics_Inherit".TranslateSimple(), () => Settings.vehicleModes.Remove(def.defName)));
            foreach (HullRenderMode choice in System.Enum.GetValues(typeof(HullRenderMode)))
            {
                if (drive == VehicleDriveType.Unsupported && choice == HullRenderMode.DirectionalPack) continue;
                options.Add(new FloatMenuOption(ModeLabel(choice), () =>
                {
                    if (def != null) Settings.vehicleModes[def.defName] = choice;
                    else if (drive == VehicleDriveType.Wheeled) Settings.wheeledMode = choice;
                    else if (drive == VehicleDriveType.Tracked) Settings.defaultRenderMode = choice;
                    else Settings.fallbackRenderMode = choice;
                }));
            }
            Find.WindowStack.Add(new FloatMenu(options));
        }

        private static void DrawRenderingTab(Listing_Standard listing)
        {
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

        internal static void DrawSectionHeader(Listing_Standard listing, string title)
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
