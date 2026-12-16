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
        public bool enableRamDamage = true;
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
            Scribe_Values.Look(ref enableRamDamage, "enableRamDamage", true);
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

        private static readonly string[] TabLabels = { "物理与碰撞", "炮塔稳像与控制", "渲染与载具特效", "烟雾与声场", "模块与性能" };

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
                if (Widgets.ButtonText(btnRect, TabLabels[t], drawBackground: !isCurrent))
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

        private static void DrawPhysicsTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "运动学与驾驶物理");
            bool prevPhysics = Settings.enablePhysicsEngine;
            listing.CheckboxLabeled(
                "启用陆地载具惯性与连续运动学引擎",
                ref Settings.enablePhysicsEngine,
                "启用真实的加减速、悬挂与航向惯性积分。");
            if (Settings.enablePhysicsEngine != prevPhysics)
            {
                VehiclePhysicsEngine.OnPhysicsEnabledChanged(Settings.enablePhysicsEngine);
            }
            listing.CheckboxLabeled(
                "启用实验性到达手刹漂移 (默认关闭)",
                ref Settings.enableArrivalHandbrakeDrift,
                "关闭时小角度平滑弧线驶入、大角度到位后自旋；开启后会尝试大幅度甩尾手刹入位。");
            listing.CheckboxLabeled(
                "启用悬挂点头与开火后坐力",
                ref Settings.enableSuspensionRecoil,
                "按弹药口径与车重计算后坐力冲量、悬挂俯仰回弹与地面扬尘。");
            listing.CheckboxLabeled(
                "启用履带/轮式地形阻力与抓地差异",
                ref Settings.enableTerrainGripPhysics,
                "沙地、泥泞、雪地、冰面、涉水及雨水会动态影响打滑、阻力与最高车速。");

            listing.Gap(10f);
            DrawSectionHeader(listing, "碰撞与碾压物理");
            listing.CheckboxLabeled(
                "启用物理碰撞与高速撞击动能伤害",
                ref Settings.enableRamDamage,
                "按动能与装甲厚度结算撞墙、撞车、撞建筑的反冲伤害与镜头震动。");
            listing.CheckboxLabeled(
                "乘员碰撞伤害",
                ref Settings.enableCrewCollisionDamage,
                "关闭后，碰撞不会再使车内乘员眩晕或受伤。载具和车外目标仍按原设置结算伤害。");
            listing.CheckboxLabeled(
                "启用载具屋顶坍塌物理减伤与防卡模",
                ref Settings.enableRoofCollapsePhysics,
                "装甲车顶有效缓冲落石坍塌，避免载具被坍塌屋顶瞬间卡死。");
            listing.CheckboxLabeled(
                "启用植物/农作物履带碾压与撞树物理",
                ref Settings.enablePlantTreePhysics,
                "低矮植被仅受履带/轮胎压痕区域碾压；成熟大树按车重与速度发生撞断或阻挡反弹。");
            listing.CheckboxLabeled(
                "启用实体/物品分道碾压与二阶段压制",
                ref Settings.enableEntityCollisionPhysics,
                "站立单位依动量被撞飞或击倒；倒地小体型单位与低矮物品位于车底净空区可免遭履带直接碾碎。");
        }

        private static void DrawTurretAndControlTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "炮塔双轴稳像");
            listing.CheckboxLabeled(
                "启用炮塔双轴稳像",
                ref Settings.enableTurretStabilizer,
                "车体连续转向或行驶时保持炮塔独立稳定指向目标，并受实际转速约束。");
            listing.CheckboxLabeled(
                "行驶时启用空闲自动回正",
                ref Settings.enableTurretAutoCenter,
                "脱战且停止瞄准一段时间后，炮塔在行驶期间平滑回正到车体前方（静止时不自动回正）。");
            if (Settings.enableTurretAutoCenter)
            {
                listing.CheckboxLabeled(
                    "  仅在范围内无敌对目标时回正",
                    ref Settings.turretAutoCenterRequireNoHostiles);
                listing.Label($"  无瞄准回正延迟: {Settings.turretAutoCenterDelaySec:F1} s");
                Settings.turretAutoCenterDelaySec = listing.Slider(Settings.turretAutoCenterDelaySec, 1f, 20f);
            }

            listing.Label($"开火后稳像保持: {Settings.postShotHoldTicks} ticks");
            Settings.postShotHoldTicks = Mathf.RoundToInt(listing.Slider(Settings.postShotHoldTicks, 0f, 180f));
            listing.CheckboxLabeled(
                "显示自定义炮塔瞄准/超界记忆虚线 (默认关闭)",
                ref Settings.showTurretAimRangeLines,
                "开启后在瞄准炮塔或目标超出射界时显示额外虚线与瞄准指示（原版射程圈与射界线始终保留）。");

            listing.Gap(10f);
            DrawSectionHeader(listing, "转向与操作热键");
            listing.CheckboxLabeled(
                "停车保持当前任意朝向",
                ref Settings.keepHeadingOnStop,
                "避免载具到达终点后强制回正为四方向或原版贴图方向。");
            listing.CheckboxLabeled(
                "对调 Shift 与 Ctrl 快捷键功能",
                ref Settings.swapShiftAndCtrlModifiers,
                "默认 Ctrl=强行碰撞 / Shift=路径队列 / Alt=全速（自动包含碰撞）；勾选后改为 Shift=强行碰撞 / Ctrl=路径队列。");

            listing.Label($"平滑转向速度: {Settings.baseTurnRateDegPerSec:F0} deg/s");
            Settings.baseTurnRateDegPerSec = listing.Slider(Settings.baseTurnRateDegPerSec, 60f, 360f);
        }

        private static void DrawRenderingTab(Listing_Standard listing)
        {
            DrawSectionHeader(listing, "车体 360° 渲染与遮挡");
            listing.Label($"当前车体渲染模式: {ModeLabel(Settings.defaultRenderMode)}");
            if (listing.ButtonText("切换车体渲染模式"))
            {
                Settings.defaultRenderMode = (HullRenderMode)(((int)Settings.defaultRenderMode + 1) % 5);
            }

            listing.Gap(6f);
            listing.Label($"无多向贴图包时的回退模式: {ModeLabel(Settings.fallbackRenderMode)}");
            if (listing.ButtonText("切换回退模式"))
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
            listing.Label($"多向贴图切图迟滞防闪烁: {Settings.seamHysteresisDeg:F1} deg");
            Settings.seamHysteresisDeg = listing.Slider(Settings.seamHysteresisDeg, 0f, 10f);

            listing.Gap(10f);
            DrawSectionHeader(listing, "载具特效");
            listing.CheckboxLabeled(
                "启用动态履带甩尘、后坐扬尘与发动机尾气",
                ref Settings.enableWindDustAndExhaust,
                "联动内置 2.5D 粒子与流体烟雾引擎，按前后进方向、地形及风速生成履带泥尘、火花与散热热浪。");
            listing.CheckboxLabeled(
                "用 GPU 高清炮口焰与制退器喷焰替换原版贴图",
                ref Settings.replaceVanillaMuzzleFlash,
                "精确对齐炮管贴图炮口，附带动态火光照明。");
            listing.CheckboxLabeled(
                "启用 360° 实时载具地面投影阴影",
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
                HullRenderMode.Fixed => "Fixed (原版固定朝向)",
                HullRenderMode.TopDown360 => "TopDown360 (纯俯视 360° 旋转)",
                HullRenderMode.NearestRotate => "NearestRotate (最近贴图 + 残差旋转)",
                HullRenderMode.DirectionalPack => "DirectionalPack (离线多向贴图 + 微旋转)",
                HullRenderMode.RealtimeAffine25D => "RealtimeAffine25D (GPU 实时无限角度仿射 2.5D)",
                _ => mode.ToString()
            };
        }
    }
}
