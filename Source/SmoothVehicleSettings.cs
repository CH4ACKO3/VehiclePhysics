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

    public class SmoothVehicleSettings : ModSettings
    {
        public bool wheelsAsTracks;
        public HullRenderMode wheeledMode = HullRenderMode.TopDown360;
        public Dictionary<string, HullRenderMode> vehicleModes = new();

        public HullRenderMode HullMode(VehicleDef def)
        {
            if (vehicleModes.TryGetValue(def.defName, out HullRenderMode mode)) return mode;
            return def.GetModExtension<SmoothVehicleExtension>()?.renderMode ??
                (VehicleStatConverter.NativeDriveType(def) == VehicleDriveType.Wheeled ? wheeledMode : defaultRenderMode);
        }

        public HullRenderMode defaultRenderMode = HullRenderMode.RealtimeAffine25D;
        public HullRenderMode fallbackRenderMode = HullRenderMode.RealtimeAffine25D;
        public bool enableTurretStabilizer = true;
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
            Scribe_Values.Look(ref wheelsAsTracks, "wheelsAsTracks", false);
            Scribe_Values.Look(ref wheeledMode, "wheeledMode", HullRenderMode.TopDown360);
            Scribe_Collections.Look(ref vehicleModes, "vehicleModes", LookMode.Value, LookMode.Value);
            vehicleModes ??= new();
            Scribe_Values.Look(ref defaultRenderMode, "defaultRenderMode", HullRenderMode.RealtimeAffine25D);
            Scribe_Values.Look(ref fallbackRenderMode, "fallbackRenderMode", HullRenderMode.RealtimeAffine25D);
            Scribe_Values.Look(ref enableTurretStabilizer, "enableTurretStabilizer", true);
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

        private static readonly string[] TabLabels = { "VehiclePhysics_PhysicsTab", "VehiclePhysics_ControlsTab",
            "VehiclePhysics_ImpactTab", "VehiclePhysics_TextureTab", "VehiclePhysics_SmokeTab" };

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
                string title = TabLabels[t].TranslateSimple();
                if (activeTab == t)
                {
                    Widgets.DrawBoxSolid(btnRect, new Color(0.24f, 0.30f, 0.38f, 0.95f));
                    TextAnchor old = Text.Anchor;
                    Text.Anchor = TextAnchor.MiddleCenter;
                    Widgets.Label(btnRect, title);
                    Text.Anchor = old;
                }
                else if (Widgets.ButtonText(btnRect, title))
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
                DrawTextureTab(listing);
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
            listing.CheckboxLabeled("VehiclePhysics_WheelsAsTracks".TranslateSimple(), ref Settings.wheelsAsTracks);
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

        private List<VehicleDef> models;
        private string modelFilter = "";

        private void DrawTextureTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "VehiclePhysics_Hull".TranslateSimple());
            DrawMode(listing, "VehiclePhysics_WheelsGroup".TranslateSimple(), Settings.wheeledMode, null, VehicleDriveType.Wheeled);
            DrawMode(listing, "VehiclePhysics_TracksGroup".TranslateSimple(), Settings.defaultRenderMode, null, VehicleDriveType.Tracked);
            listing.GapLine();
            DrawMode(listing, "VehiclePhysics_Backup".TranslateSimple(), Settings.fallbackRenderMode, null, VehicleDriveType.Unsupported);
            listing.Gap(6f);
            listing.Label(string.Format("VehiclePhysics_Seam".TranslateSimple(), Settings.seamHysteresisDeg.ToString("F1")));
            Settings.seamHysteresisDeg = listing.Slider(Settings.seamHysteresisDeg, 0f, 10f);

            listing.GapLine();
            Rect search = listing.GetRect(32f);
            Widgets.Label(search.LeftPart(0.18f), "VehiclePhysics_FindModel".TranslateSimple());
            modelFilter = Widgets.TextField(search.RightPart(0.82f), modelFilter);
            models ??= DefDatabase<VehicleDef>.AllDefsListForReading
                .Where(VehicleHeadingEngine.CanConfigureHull)
                .OrderBy(def => def.label).ThenBy(def => def.defName).ToList();
            foreach (VehicleDef def in models)
            {
                if (!modelFilter.NullOrEmpty() &&
                    def.defName.IndexOf(modelFilter, System.StringComparison.OrdinalIgnoreCase) < 0 &&
                    (def.label ?? "").IndexOf(modelFilter, System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                DrawMode(listing, def.LabelCap, Settings.HullMode(def), def, VehicleStatConverter.NativeDriveType(def));
            }
        }

        private static void DrawMode(Listing_Standard listing, string label, HullRenderMode mode, VehicleDef def, VehicleDriveType drive)
        {
            Rect row = listing.GetRect(34f);
            float split = row.width * 0.39f;
            Rect name = new Rect(row.x, row.y + 4f, split - 6f, 26f);
            Widgets.Label(name, label.Truncate(name.width));
            string current = ModeLabel(mode);
            if (def != null)
            {
                string group = (drive == VehicleDriveType.Wheeled ? "VehiclePhysics_WheelsGroup" : "VehiclePhysics_TracksGroup").TranslateSimple();
                TooltipHandler.TipRegion(name, label + " (" + group + ")\n" + def.defName);
                if (!Settings.vehicleModes.ContainsKey(def.defName)) current = group + " · " + current;
            }
            Rect button = new Rect(row.x + split, row.y, row.width - split, 30f);
            TooltipHandler.TipRegion(button, current);
            if (!Widgets.ButtonText(button, current.Truncate(button.width - 36f) + "  ▾")) return;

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
