using System;
using System.Collections.Generic;
using CH4AcKO3.ImmersionCore.Vfx;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public enum TerrainSurfaceKind
    {
        Normal = 0,
        Paved = 1,
        Mud = 2,
        Sand = 3,
        Snow = 4,
        Ice = 5,
        Water = 6
    }

    public readonly struct TerrainPhysicsSample
    {
        public readonly float RollingDragMult;
        public readonly float LateralGripMult;
        public float BrakeGrip => Mathf.Clamp(LateralGripMult, 0.55f, 1.15f) * SmoothVehicleMod.Settings.groundFriction;
        public float CornerGrip => Mathf.Clamp(LateralGripMult, 0.28f, 1.15f) * SmoothVehicleMod.Settings.groundFriction;
        public readonly float MaxSpeedMult;
        public readonly bool IsWater;
        public readonly bool IsDeepWater;
        public readonly TerrainSurfaceKind SurfaceKind;
        public readonly float SnowDepth;
        public readonly float RainRate;
        public readonly bool IsHardStoneOrFloor;
        public readonly bool IsMetalFloor;

        public TerrainPhysicsSample(
            float rollingDragMult,
            float lateralGripMult,
            float maxSpeedMult,
            bool isWater = false,
            bool isDeepWater = false,
            TerrainSurfaceKind surfaceKind = TerrainSurfaceKind.Normal,
            float snowDepth = 0f,
            float rainRate = 0f,
            bool isHardStoneOrFloor = false,
            bool isMetalFloor = false)
        {
            RollingDragMult = rollingDragMult;
            LateralGripMult = lateralGripMult;
            MaxSpeedMult = maxSpeedMult;
            IsWater = isWater;
            IsDeepWater = isDeepWater;
            SurfaceKind = surfaceKind;
            SnowDepth = snowDepth;
            RainRate = rainRate;
            IsHardStoneOrFloor = isHardStoneOrFloor;
            IsMetalFloor = isMetalFloor;
        }
    }

    /// <summary>
    /// Physical environmental interactions for land tracked and wheeled vehicles:
    /// 1) Roof collapse adaptation (armor-mitigated thin roof damage + boulder crush &amp; anti-clip rubble for thick mountain roofs).
    /// 2) Tracked vs Wheeled terrain drag, top-speed scaling, and lateral grip/drift on roads, mud, marsh, water, snow, and sand.
    /// 3) Plant &amp; tree resistance, crop/bush overrunning, and tree trunk impact deceleration + light hull scratch damage.
    /// </summary>
    internal static class VehicleEnvironmentPhysics
    {
        private static readonly List<Plant> ScratchPlants = new(48);
        private static readonly List<Thing> ScratchItems = new(32);

        internal static void ClearSessionState()
        {
            ScratchPlants.Clear();
            ScratchItems.Clear();
        }

        private readonly struct TerrainClassInfo
        {
            public readonly bool IsWater;
            public readonly bool IsDeepWater;
            public readonly bool IsMudOrMarsh;
            public readonly bool IsIce;
            public readonly bool IsSand;
            public readonly bool IsPavedBase;
            public readonly bool IsHardStoneBase;
            public readonly bool IsMetalBase;

            public TerrainClassInfo(TerrainDef t)
            {
                IsWater = t.IsWater;
                IsDeepWater = IsWater && t.passability == Traversability.Impassable;
                string dn = t.defName ?? "";
                IsMudOrMarsh = dn.IndexOf("Mud", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               dn.IndexOf("Marsh", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               dn.IndexOf("Swamp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               dn.IndexOf("Mossy", StringComparison.OrdinalIgnoreCase) >= 0;
                IsIce = dn.IndexOf("Ice", StringComparison.OrdinalIgnoreCase) >= 0;
                IsSand = dn.IndexOf("Sand", StringComparison.OrdinalIgnoreCase) >= 0 &&
                         dn.IndexOf("Sandstone", StringComparison.OrdinalIgnoreCase) < 0;

                bool excludedFromMetal =
                    dn.IndexOf("Concrete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dn.IndexOf("Paved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dn.IndexOf("Asphalt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dn.IndexOf("Carpet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dn.IndexOf("Wood", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dn.IndexOf("Straw", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dn.IndexOf("Hay", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dn.IndexOf("Stone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dn.IndexOf("Flagstone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dn.IndexOf("Brick", StringComparison.OrdinalIgnoreCase) >= 0;

                bool nameMetal = !excludedFromMetal &&
                    (dn.IndexOf("Metal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Steel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Plasteel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Sterile", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("SilverTile", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("GoldTile", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Uranium", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Iron", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Alloy", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Grate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Hull", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Plate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Bioferrite", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Substructure", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Mechanoid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Titanium", StringComparison.OrdinalIgnoreCase) >= 0);

                bool costMetal = false;
                if (!nameMetal && !excludedFromMetal && t.costList != null && t.costList.Count > 0)
                {
                    bool allMetal = true;
                    for (int i = 0; i < t.costList.Count; i++)
                    {
                        ThingDef td = t.costList[i]?.thingDef;
                        if (td?.stuffProps?.categories == null || !td.stuffProps.categories.Contains(StuffCategoryDefOf.Metallic))
                        {
                            allMetal = false;
                            break;
                        }
                    }
                    costMetal = allMetal;
                }

                IsMetalBase = !IsWater && !IsMudOrMarsh && !IsIce && !IsSand && (nameMetal || costMetal);

                IsPavedBase = !IsWater && !IsMudOrMarsh && !IsIce && !IsSand &&
                              (IsMetalBase || t.pathCost <= 1 || t.layerable ||
                               dn.IndexOf("Concrete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               dn.IndexOf("Paved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               dn.IndexOf("Asphalt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               dn.IndexOf("Tile", StringComparison.OrdinalIgnoreCase) >= 0);
                IsHardStoneBase = IsPavedBase || IsMetalBase ||
                                  (!IsWater && !IsMudOrMarsh && !IsIce && !IsSand &&
                                   (dn.IndexOf("_Rough", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("_Smooth", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("Stone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("Rock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("Granite", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("Marble", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("Slate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("Limestone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("Sandstone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("Basalt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    dn.IndexOf("Bridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    (t.fertility <= 0.01f && dn.IndexOf("Gravel", StringComparison.OrdinalIgnoreCase) < 0)));
            }
        }

        private static readonly Dictionary<TerrainDef, TerrainClassInfo> TerrainClassCache = new();
        private static readonly bool HasCombatExtended =
            AccessTools.TypeByName("CombatExtended.CE_Utility") != null;

        private static TerrainClassInfo GetTerrainClassInfo(TerrainDef t)
        {
            if (!TerrainClassCache.TryGetValue(t, out TerrainClassInfo info))
            {
                info = new TerrainClassInfo(t);
                TerrainClassCache[t] = info;
            }
            return info;
        }

        public static void ApplyPatches(Harmony harmony)
        {
            var mDropPhaseOne = AccessTools.Method(typeof(RoofCollapserImmediate), "DropRoofInCellPhaseOne",
                new[] { typeof(IntVec3), typeof(Map), typeof(List<Thing>) });
            if (mDropPhaseOne != null)
            {
                harmony.Patch(mDropPhaseOne,
                    prefix: new HarmonyMethod(typeof(VehicleEnvironmentPhysics), nameof(DropRoofInCellPhaseOne_Prefix)));
            }
            else
            {
                Log.Warning("[SmoothVehicles] Could not find RoofCollapserImmediate.DropRoofInCellPhaseOne.");
            }
        }

        // ==================== 1. ROOF COLLAPSE ADAPTATION ====================

        private static bool DropRoofInCellPhaseOne_Prefix(IntVec3 c, Map map, List<Thing> outCrushedThings)
        {
            if (!VehiclePhysicsEngine.Enabled || !SmoothVehicleMod.Settings.enableRoofCollapsePhysics || map == null || !c.InBounds(map))
            {
                return true;
            }

            RoofDef roofDef = map.roofGrid.RoofAt(c);
            if (roofDef == null)
            {
                return true;
            }

            // Check if any supported land VehiclePawn occupies cell c
            VehiclePawn hitVehicle = null;
            List<Thing> things = map.thingGrid.ThingsListAtFast(c);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] is VehiclePawn vp && !vp.Destroyed && VehiclePhysicsEngine.SupportsPhysics(vp))
                {
                    hitVehicle = vp;
                    break;
                }
            }

            if (hitVehicle == null)
            {
                return true; // No supported vehicle at this cell -> run 100% vanilla roof collapse
            }

            // Preserve normal roof crush on any external non-vehicle pawns or items also in this cell
            for (int i = things.Count - 1; i >= 0; i--)
            {
                Thing t = things[i];
                if (t == null || t == hitVehicle || t.Destroyed || !t.Spawned) continue;
                if (t is Pawn p && !(p is VehiclePawn))
                {
                    float pDmg = roofDef.isThickRoof ? 99999f : 40f;
                    p.TakeDamage(new DamageInfo(DamageDefOf.Crush, pDmg, 0f, -1f));
                    outCrushedThings?.Add(p);
                }
            }

            float rawBluntArmor = 0f;
            try
            {
                rawBluntArmor = Mathf.Max(0f, hitVehicle.GetStatValue(StatDefOf.ArmorRating_Blunt));
            }
            catch { }
            float bluntArmor = rawBluntArmor > 4f ? Mathf.Clamp(rawBluntArmor / 28f, 0f, 3f) : Mathf.Clamp(rawBluntArmor, 0f, 3f);

            Vector3 cellPos3 = c.ToVector3Shifted();

            if (!roofDef.isThickRoof)
            {
                // Constructed roof / thin rock roof: realistic top-deck armor mitigation + suspension jolt
                float dmg = Mathf.Clamp(48f / (1f + bluntArmor * 0.35f), 18f, 48f);
                float ap = HasCombatExtended ? 45f : 0.55f;
                hitVehicle.TryTakeDamage(new DamageInfo(DamageDefOf.Crush, dmg, ap, -1f), c, out _);
                VehiclePhysicsEngine.ApplyImpulse(hitVehicle, Rand.InsideUnitCircle, 0.22f);
                VfxPrimitives.EmitImpactDustBurst(map, cellPos3, Rand.InsideUnitCircle, 1.6f, VfxPalette.StoneDebris, puffCount: 4);
            }
            else
            {
                // Thick mountain roof: severe physical boulder impact + top-down structural deformation shock + rubble chunks
                // Clear roof on this collapsed vehicle cell to avoid infinite collapse loop & solid CollapsedRocks clipping inside hull
                float dmg = Mathf.Clamp(620f / (1f + bluntArmor * 0.25f), 320f, 620f);
                float ap = HasCombatExtended ? 420f : 1.85f;
                hitVehicle.TryTakeDamage(new DamageInfo(DamageDefOf.Crush, dmg * 0.65f, ap, -1f), c, out _);
                DamageInfo structInfo = new DamageInfo(DamageDefOf.Crush, dmg * 0.35f, ap, -1f);
                structInfo.SetIgnoreArmor(true);
                hitVehicle.TryTakeDamage(structInfo, c, out _);

                VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(hitVehicle);
                if (body.Initialized)
                {
                    body.ForwardSpeed *= 0.25f;
                    body.TotalSelfDamageTaken += dmg;
                }
                VehiclePhysicsEngine.ApplyImpulse(hitVehicle, Rand.InsideUnitCircle, 0.55f);
                VfxPrimitives.EmitImpactDustBurst(map, cellPos3, Rand.InsideUnitCircle, 2.4f, VfxPalette.StoneDebris, puffCount: 6);

                map.roofGrid.SetRoof(c, null);
                if (c.GetFirstItem(map) == null)
                {
                    ThingDef chunkDef = DefDatabase<ThingDef>.GetNamedSilentFail("ChunkGranite")
                        ?? DefDatabase<ThingDef>.GetNamedSilentFail("ChunkSandstone");
                    if (chunkDef != null)
                    {
                        GenSpawn.Spawn(chunkDef, c, map);
                    }
                }
                FilthMaker.TryMakeFilth(c, map, ThingDefOf.Filth_RubbleRock, 2);
            }

            return false;
        }

        // ==================== 2. TERRAIN RESISTANCE & GRIP (TRACKED VS WHEELED) ====================

        public static TerrainPhysicsSample SampleTerrainPhysics(Map map, Vector2 pos, VehicleDriveType driveType)
        {
            if (map == null)
            {
                return new TerrainPhysicsSample(1f, 1f, 1f);
            }

            IntVec3 cell = new IntVec3(
                Mathf.Clamp(Mathf.FloorToInt(pos.x), 0, map.Size.x - 1),
                0,
                Mathf.Clamp(Mathf.FloorToInt(pos.y), 0, map.Size.z - 1));

            TerrainDef t = map.terrainGrid.TerrainAt(cell);
            if (t == null)
            {
                return new TerrainPhysicsSample(1f, 1f, 1f);
            }

            float snowDepth = map.snowGrid != null ? map.snowGrid.GetDepth(cell) : 0f;
            float rainRate = map.weatherManager != null ? Mathf.Clamp01(map.weatherManager.RainRate) : 0f;
            TerrainClassInfo tc = GetTerrainClassInfo(t);
            bool isWater = tc.IsWater;
            bool isDeepWater = tc.IsDeepWater;
            bool isMudOrMarsh = tc.IsMudOrMarsh;
            bool isIce = tc.IsIce;
            bool isSand = tc.IsSand;
            bool isPavedRoad = tc.IsPavedBase && snowDepth < 0.2f;
            bool isHardStoneOrFloor = tc.IsHardStoneBase && snowDepth < 0.15f;
            bool isMetalFloor = tc.IsMetalBase && snowDepth < 0.15f;

            TerrainSurfaceKind surfKind = isWater ? TerrainSurfaceKind.Water
                : isIce ? TerrainSurfaceKind.Ice
                : snowDepth >= 0.22f ? TerrainSurfaceKind.Snow
                : isMudOrMarsh ? TerrainSurfaceKind.Mud
                : isSand ? TerrainSurfaceKind.Sand
                : isPavedRoad ? TerrainSurfaceKind.Paved
                : (rainRate > 0.35f && !isHardStoneOrFloor ? TerrainSurfaceKind.Mud : TerrainSurfaceKind.Normal);

            if (isPavedRoad)
            {
                // Rain makes paved asphalt/concrete noticeably slicker (lower cornering grip -> wet powerslides!)
                float wetGrip = driveType == VehicleDriveType.Wheeled
                    ? Mathf.Lerp(1.22f, 0.84f, rainRate)
                    : Mathf.Lerp(1.08f, 0.90f, rainRate);
                float wetDrag = driveType == VehicleDriveType.Wheeled
                    ? Mathf.Lerp(0.62f, 0.72f, rainRate)
                    : Mathf.Lerp(0.82f, 0.88f, rainRate);
                return new TerrainPhysicsSample(
                    rollingDragMult: wetDrag,
                    lateralGripMult: wetGrip,
                    maxSpeedMult: driveType == VehicleDriveType.Wheeled ? Mathf.Lerp(1.06f, 0.98f, rainRate) : 1.00f,
                    isWater: false,
                    isDeepWater: false,
                    surfaceKind: TerrainSurfaceKind.Paved,
                    snowDepth: snowDepth,
                    rainRate: rainRate,
                    isHardStoneOrFloor: true,
                    isMetalFloor: isMetalFloor);
            }

            // Compute continuous off-road harshness severity in [0..1]
            float severity = Mathf.Clamp01(t.pathCost / 28f);
            if (isDeepWater) severity = Mathf.Max(severity, 0.95f);
            else if (isWater) severity = Mathf.Clamp(Mathf.Max(severity * 0.75f, 0.58f), 0.48f, 0.68f);
            if (isMudOrMarsh) severity = Mathf.Max(severity, 0.78f);
            if (isSand) severity = Mathf.Max(severity, 0.42f);
            if (snowDepth > 0.15f) severity = Mathf.Max(severity, Mathf.Clamp01(snowDepth * 0.90f));
            // Rain turns bare dirt/grass softer and slicker
            if (!isWater && !isIce && !isHardStoneOrFloor && rainRate > 0.05f)
            {
                severity = Mathf.Clamp01(severity + rainRate * 0.24f);
            }

            if (isIce)
            {
                // Low rolling resistance, very low lateral grip (slippery! Even slicker in rain/sleet)
                float wetIceGrip = Mathf.Lerp(1.0f, 0.80f, rainRate);
                return driveType == VehicleDriveType.Wheeled
                    ? new TerrainPhysicsSample(0.60f, 0.28f * wetIceGrip, 0.85f, false, false, TerrainSurfaceKind.Ice, snowDepth, rainRate)
                    : new TerrainPhysicsSample(0.78f, 0.55f * wetIceGrip, 0.92f, false, false, TerrainSurfaceKind.Ice, snowDepth, rainRate);
            }

            float drySoil = (t.defName == "Soil" || t.defName == "SoilRich") && surfKind == TerrainSurfaceKind.Normal
                ? (1f - Mathf.InverseLerp(0f, 0.35f, rainRate)) * (1f - Mathf.InverseLerp(0f, 0.15f, snowDepth))
                : 0f;

            if (driveType == VehicleDriveType.Wheeled)
            {
                float drag = Mathf.Lerp(1.02f, 2.85f, severity) * (1f + 0.10f * drySoil);
                float grip = Mathf.Lerp(0.96f, 0.34f, severity) * Mathf.Lerp(1.0f, 0.84f, rainRate) * (1f + 0.15f * drySoil);
                float maxSpd = Mathf.Lerp(0.95f, 0.54f, severity);
                return new TerrainPhysicsSample(drag, grip, maxSpd, isWater, isDeepWater, surfKind, snowDepth, rainRate, isHardStoneOrFloor, isMetalFloor);
            }
            else
            {
                // Tracked vehicles keep strong off-road traction & lower mud/snow bog-down
                float drag = Mathf.Lerp(0.94f, 1.58f, severity) * (1f + 0.10f * drySoil);
                float grip = Mathf.Lerp(1.04f, 0.78f, severity) * Mathf.Lerp(1.0f, 0.92f, rainRate) * (1f + 0.05f * drySoil);
                float maxSpd = Mathf.Lerp(1.00f, 0.78f, severity);
                return new TerrainPhysicsSample(drag, grip, maxSpd, isWater, isDeepWater, surfKind, snowDepth, rainRate, isHardStoneOrFloor, isMetalFloor);
            }
        }

        // ==================== 3. PLANTS & TREES RESISTANCE, CRUSHING & TREE IMPACT ====================

        /// <summary>
        /// Evaluates foliage resistance and applies physical overrun damage to low plants/crops/bushes
        /// and wall-like trunk collision to trees: felled trees are passed through with realistic speed loss,
        /// while surviving sturdy trees (Growth >= 0.45) physically block &amp; rebound the vehicle.
        /// Returns an additional foliage drag multiplier (>= 0) for the current tick.
        /// </summary>
        internal static float ComputeInnerBellyClearanceHalfWidth(VehiclePhysicsProfile p)
        {
            if (p.HalfWidth <= 0.72f)
            {
                return 0f;
            }
            return p.DriveType == VehicleDriveType.Tracked ? p.HalfWidth * 0.44f : p.HalfWidth * 0.54f;
        }

        public static event Action<VehiclePawn, Plant, float, bool> OnPlantCrushed;

        private static void ApplySilentPlantCrushDamage(Plant plant, float dmg)
        {
            if (plant == null || plant.Destroyed || dmg <= 0f)
            {
                return;
            }
            int dmgInt = Mathf.Max(1, Mathf.RoundToInt(dmg));
            int nextHp = plant.HitPoints - dmgInt;
            if (nextHp <= 0)
            {
                plant.Destroy(DestroyMode.KillFinalize);
            }
            else
            {
                plant.HitPoints = nextHp;
            }
        }

        public static float ProcessPlantsAndTrees(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            Vector2 pos,
            float headingDeg,
            Vector2 forward,
            int curTick,
            out bool blockedBySurvivingTree,
            out float treeReboundSpeed,
            out Vector2 treeReboundNormal)
        {
            blockedBySurvivingTree = false;
            treeReboundSpeed = 0f;
            treeReboundNormal = -forward;

            if (!SmoothVehicleMod.Settings.enablePlantTreePhysics || vehicle?.Map == null)
            {
                return 0f;
            }

            float speed = Mathf.Abs(body.ForwardSpeed);
            bool allowCollisionPush = body.HasActiveOrder && body.CurrentLeg.AllowCollision;
            if (speed < 0.20f && !allowCollisionPush)
            {
                return 0f;
            }

            CollectPlantsInObb(vehicle.Map, pos, headingDeg, p.HalfWidth, p.HalfLength, ScratchPlants);
            if (ScratchPlants.Count == 0)
            {
                return 0f;
            }

            VehicleOBBCollision.ComputeObbAxes(headingDeg, out Vector2 right, out _);
            float innerClearHalfW = ComputeInnerBellyClearanceHalfWidth(p);

            float massTon = Mathf.Max(0.30f, p.EffectiveMassKg / 1000f);
            float bluntArmor = 0f;
            bool bluntArmorResolved = false;

            float foliageDragAccum = 0f;

            for (int i = 0; i < ScratchPlants.Count; i++)
            {
                Plant plant = ScratchPlants[i];
                if (plant == null || plant.Destroyed || !plant.Spawned || plant.def?.plant == null)
                {
                    continue;
                }

                float growth = Mathf.Clamp(plant.Growth, 0.1f, 1f);
                bool isMatureTree = plant.def.plant.IsTree && growth >= 0.45f;

                if (!isMatureTree)
                {
                    // Grass / flowers / crops / bushes / young saplings (Growth < 0.45):
                    // Track/wheel lanes deal full crush damage; center hull belly preserves low ground-cover or applies discounted scrape.
                    Vector3 plantPos = plant.DrawPos;
                    float absLat = Mathf.Abs(Vector2.Dot(new Vector2(plantPos.x - pos.x, plantPos.z - pos.y), right));
                    bool underTrackLane = absLat >= innerClearHalfW;

                    float saplingBonus = plant.def.plant.IsTree ? 0.08f : 0f;
                    float plantDensity = Mathf.Clamp(plant.def.fillPercent * 0.65f + 0.03f + saplingBonus, 0.02f, 0.25f) * growth;
                    foliageDragAccum += plantDensity * (p.DriveType == VehicleDriveType.Wheeled ? 0.20f : 0.08f) * (underTrackLane ? 1.0f : 0.28f);

                    if (!plant.def.destroyable)
                    {
                        continue;
                    }

                    if (underTrackLane)
                    {
                        if (!body.RecentHitThingTicks.TryGetValue(plant.thingIDNumber, out int lastHit) || curTick - lastHit >= 8)
                        {
                            body.RecentHitThingTicks[plant.thingIDNumber] = curTick;
                            float crushDmg = Mathf.Clamp(massTon * (10f + speed * 6.5f), 10f, 95f);
                            ApplySilentPlantCrushDamage(plant, crushDmg);
                            OnPlantCrushed?.Invoke(vehicle, plant, speed, plant.Destroyed || !plant.Spawned);
                            body.PlantCrushCount++;
                            if (plant.Destroyed && Rand.Chance(0.30f))
                            {
                                VfxPrimitives.EmitImpactDustBurst(vehicle.Map, plantPos, forward, 0.78f, VfxPalette.WoodDebris, puffCount: 2);
                            }
                        }
                    }
                    else
                    {
                        bool lowClearancePlant = !plant.def.plant.IsTree && plant.def.fillPercent <= 0.20f && growth < 0.75f;
                        if (!lowClearancePlant &&
                            (!body.RecentHitThingTicks.TryGetValue(plant.thingIDNumber, out int lastHit) || curTick - lastHit >= 18))
                        {
                            body.RecentHitThingTicks[plant.thingIDNumber] = curTick;
                            float bellyDmg = Mathf.Clamp(massTon * (2.2f + speed * 1.4f) * 0.22f, 2f, 14f);
                            ApplySilentPlantCrushDamage(plant, bellyDmg);
                            OnPlantCrushed?.Invoke(vehicle, plant, speed, plant.Destroyed || !plant.Spawned);
                            if (plant.Destroyed)
                            {
                                body.PlantCrushCount++;
                                if (Rand.Chance(0.18f))
                                {
                                    VfxPrimitives.EmitImpactDustBurst(vehicle.Map, plantPos, forward, 0.56f, VfxPalette.WoodDebris, puffCount: 1);
                                }
                            }
                        }
                    }
                }
                else
                {
                    if (!bluntArmorResolved)
                    {
                        bluntArmorResolved = true;
                        try
                        {
                            bluntArmor = Mathf.Max(0f, vehicle.GetStatValue(StatDefOf.ArmorRating_Blunt));
                        }
                        catch { }
                    }
                    // Mature tree (Growth >= 0.45): wall-like trunk collision — tanks snap normal trees cleanly with realistic
                    // momentum loss, while light wheeled cars slow down or get stopped by thick/ancient trunks.
                    foliageDragAccum += (p.DriveType == VehicleDriveType.Tracked ? 0.12f : 0.22f) * growth;

                    Vector3 tPos3 = plant.DrawPos;
                    Vector2 toObs = new Vector2(tPos3.x - pos.x, tPos3.z - pos.y);
                    Vector2 moveDir = body.Velocity.sqrMagnitude > 0.0004f
                        ? body.Velocity.normalized
                        : (body.HasActiveOrder && body.CurrentLeg.ForceReverse ? -forward : forward);
                    if (Vector2.Dot(moveDir, toObs) <= 0.02f)
                    {
                        continue;
                    }
                    Vector2 toVehicle = -toObs;
                    Vector2 pushNormal = toVehicle.sqrMagnitude > 0.001f ? toVehicle.normalized : -forward;

                    if (body.RecentHitThingTicks.TryGetValue(plant.thingIDNumber, out int lastHit) && curTick - lastHit < 10)
                    {
                        blockedBySurvivingTree = true;
                        treeReboundNormal = pushNormal;
                        continue;
                    }
                    body.RecentHitThingTicks[plant.thingIDNumber] = curTick;

                    // Trees NEVER abort a vehicle's move order (even in normal mode): at low speed, continuously
                    // bulldoze through surviving mature trees with engine horsepower until they snap!
                    bool allowTreePush = body.HasActiveOrder || allowCollisionPush || body.OverrideCrushThingIds.Contains(plant.thingIDNumber);
                    if (allowTreePush && speed <= 1.6f)
                    {
                        CollisionImpactOutcome pushRes = VehicleCollisionPhysics.ResolveSustainedPush(vehicle, p, plant, pushNormal, applyDamage: true, simultaneousHitCount: 1);
                        OnPlantCrushed?.Invoke(vehicle, plant, speed, pushRes.TargetDestroyed);
                        body.TreeImpactCount++;
                        VehiclePhysicsEngine.RefreshFullSpeedCharge(body);
                        body.TotalDamageDealt += pushRes.TargetDamage;
                        body.TotalSelfDamageTaken += pushRes.VehicleSelfDamage;
                        if (pushRes.CanPassThrough)
                        {
                            VehiclePhysicsEngine.ApplyImpulse(vehicle, pushNormal, 0.10f);
                        }
                        else
                        {
                            blockedBySurvivingTree = true;
                            treeReboundSpeed = 0f;
                            treeReboundNormal = pushNormal;
                            VehiclePhysicsEngine.ApplyImpulse(vehicle, pushNormal, 0.04f);
                        }
                        if (pushRes.TargetDestroyed)
                        {
                            EmitTreeFellVfx(vehicle.Map, tPos3, -pushNormal, Mathf.Clamp(plant.Growth * (plant.MaxHitPoints / 160f), 0.5f, 2.2f));
                        }
                        else
                        {
                            VfxPrimitives.EmitImpactDustBurst(vehicle.Map, tPos3, -pushNormal, 1.15f, VfxPalette.WoodDebris, puffCount: 2);
                        }
                        continue;
                    }

                    float hpFactor = Mathf.Clamp(plant.MaxHitPoints / 160f, 0.35f, 2.8f);
                    float trunkStrength = growth * hpFactor;

                    float kineticE = 0.5f * massTon * speed * speed;
                    float crushTorque = massTon * Mathf.Max(1.0f, speed) * (p.DriveType == VehicleDriveType.Tracked ? 7.8f : 3.6f);
                    float treeDmg = Mathf.Clamp((kineticE * 13.5f + crushTorque * 6.0f) / Mathf.Pow(Mathf.Max(0.45f, trunkStrength), 0.30f), 22f, 800f);

                    float hpBefore = Mathf.Max(1f, plant.HitPoints);
                    if (plant.def.destroyable)
                    {
                        plant.TakeDamage(new DamageInfo(DamageDefOf.Blunt, treeDmg, 0.2f, -1f, vehicle));
                    }
                    OnPlantCrushed?.Invoke(vehicle, plant, speed, plant.Destroyed || !plant.Spawned);
                    body.TreeImpactCount++;
                    VehiclePhysicsEngine.RefreshFullSpeedCharge(body);

                    if (body.Damage.hull > 0f)
                    {
                        float armorNorm = bluntArmor > 4f ? Mathf.Clamp(bluntArmor / 28f, 0f, 3f) : Mathf.Clamp(bluntArmor, 0f, 3f);
                        float selfDmg = Mathf.Clamp(
                            (kineticE * 0.24f + trunkStrength * 3.0f) * growth / (1f + armorNorm * 0.85f),
                            0f,
                            14f);
                        if (selfDmg >= 1.5f)
                        {
                            VehicleCollisionPhysics.ApplyVehicleStructuralShock(vehicle, plant, selfDmg, bluntArmor, 0.60f, 1.0f, speed);
                            body.TotalSelfDamageTaken += selfDmg * body.Damage.hull;
                        }
                        VehicleCollisionPhysics.TriggerImpactCameraShake(vehicle, Mathf.Min(treeDmg, hpBefore), selfDmg, isSustainedPush: false);
                    }

                    if (plant.Destroyed || !plant.Spawned)
                    {
                        // Mature tree felled: realistic momentum loss (heavy tanks lose ~8-20%, light cars lose ~25-45%)
                        float energyAbsorb = Mathf.Clamp01(hpBefore / Mathf.Max(1f, treeDmg));
                        float massScale = Mathf.Clamp(1.05f / Mathf.Pow(massTon, 0.60f), 0.22f, 1.45f);
                        float driveReduction = p.DriveType == VehicleDriveType.Tracked ? 0.68f : 1.0f;
                        float speedDropFrac = Mathf.Clamp((0.05f + 0.24f * trunkStrength * (0.35f + 0.65f * energyAbsorb)) * massScale * driveReduction, 0.04f, 0.52f);
                        body.ForwardSpeed *= Mathf.Sqrt(Mathf.Max(0.20f, 1f - speedDropFrac));
                        VehiclePhysicsEngine.ApplyImpulse(vehicle, pushNormal, Mathf.Clamp(0.08f + trunkStrength * 0.10f * driveReduction, 0.06f, 0.30f));
                        EmitTreeFellVfx(vehicle.Map, tPos3, -pushNormal, trunkStrength);
                    }
                    else
                    {
                        // Mature tree survived impact -> physically block & rebound
                        blockedBySurvivingTree = true;
                        float reb = Mathf.Clamp(speed * 0.16f, 0.25f, 1.25f);
                        if (reb > treeReboundSpeed)
                        {
                            treeReboundSpeed = reb;
                            treeReboundNormal = pushNormal;
                        }
                        VfxPrimitives.EmitImpactDustBurst(vehicle.Map, tPos3, -pushNormal, 1.55f, VfxPalette.WoodDebris, puffCount: 4);
                    }
                }
            }

            return Mathf.Clamp(foliageDragAccum, 0f, 0.55f);
        }

        private static void EmitTreeFellVfx(Map map, Vector3 pos, Vector2 pushDir, float trunkStrength)
        {
            if (map == null || map != Find.CurrentMap) return;
            float scale = Mathf.Clamp(0.85f + trunkStrength * 0.35f, 0.85f, 1.55f);
            Vector2 dir = pushDir.sqrMagnitude > 0.001f ? pushDir.normalized : Rand.InsideUnitCircle.normalized;
            Vector2 pos2 = new Vector2(pos.x, pos.z);

            VfxPrimitives.EmitDebrisBurst(map, pos, dir, scale, VfxPalette.WoodDebris, count: trunkStrength >= 1.1f ? 4 : 3);

            for (int i = 0; i < 2; i++)
            {
                Vector2 v = dir * Rand.Range(0.35f, 0.90f) + Rand.InsideUnitCircle * 0.42f;
                VfxPrimitives.EmitGroundDust(
                    map,
                    pos2 + Rand.InsideUnitCircle * 0.28f,
                    v,
                    startSize: Mathf.Clamp(0.75f * scale, 0.65f, 1.30f),
                    spreadMult: 2.35f,
                    lifeSec: Rand.Range(1.8f, 2.6f),
                    peakAlpha: Rand.Range(0.16f, 0.24f),
                    palette: i == 0 ? VfxPalette.WoodDebris : VfxPalette.BlindSmoke,
                    sprite: i == 0 ? VfxSprite.CloudBillow : VfxSprite.CloudWisp,
                    groundHugging: false,
                    windSensitivity: 1.15f,
                    dragRate: 1.45f,
                    stretch: 1.18f,
                    subtleLift: 0.08f);
            }

            SmokeFieldSimulator.InjectSmokeSplat(map, pos2, dir * 0.6f, radius: 1.05f, density: 0.22f, channel: 1);
        }

        private static void CollectPlantsInObb(
            Map map,
            Vector2 center,
            float headingDeg,
            float halfW,
            float halfL,
            List<Plant> outPlants)
        {
            outPlants.Clear();
            VehicleOBBCollision.ComputeObbAxes(headingDeg, out Vector2 right, out Vector2 forward);
            float testW = halfW + 0.15f;
            float testL = halfL + 0.20f;
            float extX = Mathf.Abs(right.x) * testW + Mathf.Abs(forward.x) * testL;
            float extZ = Mathf.Abs(right.y) * testW + Mathf.Abs(forward.y) * testL;

            int minX = Mathf.Max(0, Mathf.FloorToInt(center.x - extX));
            int maxX = Mathf.Min(map.Size.x - 1, Mathf.FloorToInt(center.x + extX));
            int minZ = Mathf.Max(0, Mathf.FloorToInt(center.y - extZ));
            int maxZ = Mathf.Min(map.Size.z - 1, Mathf.FloorToInt(center.y + extZ));

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    Vector2 d = new Vector2(x + 0.5f, z + 0.5f) - center;
                    if (Mathf.Abs(Vector2.Dot(d, right)) > testW || Mathf.Abs(Vector2.Dot(d, forward)) > testL)
                    {
                        continue;
                    }
                    IntVec3 cell = new IntVec3(x, 0, z);
                    List<Thing> things = map.thingGrid.ThingsListAtFast(cell);
                    for (int i = 0; i < things.Count; i++)
                    {
                        if (things[i] is Plant pl && !pl.Destroyed && pl.Spawned && !outPlants.Contains(pl))
                        {
                            outPlants.Add(pl);
                        }
                    }
                }
            }
        }

        // ==================== 4. GROUND ITEM & CHUNK CRUSHING ====================

        /// <summary>
        /// Applies mass-, speed-, drive-type-, and material-scaled crushing damage to ground items
        /// (meals, medicine, gear, weapons, shells/explosives, corpses, stone/slag chunks) rolled directly under the hull.
        /// Returns additional bump/rolling drag from stone/slag chunks.
        /// </summary>
        public static float ProcessItemsUnderHull(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            Vector2 pos,
            float headingDeg,
            Vector2 forward,
            int curTick,
            out bool blockedByChunk,
            out float chunkReboundSpeed,
            out Vector2 chunkReboundNormal)
        {
            blockedByChunk = false;
            chunkReboundSpeed = 0f;
            chunkReboundNormal = -forward;

            if (vehicle?.Map == null)
            {
                return 0f;
            }

            float speed = Mathf.Abs(body.ForwardSpeed);
            bool allowCollision = body.HasActiveOrder && body.CurrentLeg.AllowCollision;
            if (speed < (allowCollision ? 0.14f : 0.28f))
            {
                return 0f;
            }

            CollectItemsInObb(vehicle.Map, pos, headingDeg, p.HalfWidth * 0.94f, p.HalfLength * 0.94f, ScratchItems);
            if (ScratchItems.Count == 0)
            {
                return 0f;
            }

            VehicleOBBCollision.ComputeObbAxes(headingDeg, out Vector2 right, out _);
            float innerClearHalfW = ComputeInnerBellyClearanceHalfWidth(p);

            float massTon = Mathf.Max(0.30f, p.EffectiveMassKg / 1000f);
            float basePressure = Mathf.Pow(massTon, 0.65f) * (p.DriveType == VehicleDriveType.Tracked ? 8.0f : 5.6f);
            float speedMult = Mathf.Clamp(0.65f + speed * 0.15f, 0.65f, 1.85f);
            float modeMult = allowCollision ? 1.25f : 1.0f;

            float chunkDragAccum = 0f;

            for (int i = 0; i < ScratchItems.Count; i++)
            {
                Thing item = ScratchItems[i];
                if (item == null || item.Destroyed || !item.Spawned)
                {
                    continue;
                }

                float itemScale = item.IsForbidden(Faction.OfPlayer) ? body.Damage.forbiddenItem : body.Damage.allowedItem;
                Vector3 itemPos = item.DrawPos;
                float absLat = Mathf.Abs(Vector2.Dot(new Vector2(itemPos.x - pos.x, itemPos.z - pos.y), right));
                bool underTrackLane = absLat >= innerClearHalfW;

                bool isChunk = IsStoneOrSlagChunk(item);
                bool wheeledBlockedByChunk = isChunk &&
                                             p.DriveType == VehicleDriveType.Wheeled &&
                                             VehicleCollisionPhysics.IsWallLikeHeight(VehicleCollisionPhysics.GetPhysicalHeightMeters(item), p.DriveType);
                if (wheeledBlockedByChunk)
                {
                    Vector2 moveDir = body.Velocity.sqrMagnitude > 0.0004f
                        ? body.Velocity.normalized
                        : (body.HasActiveOrder && body.CurrentLeg.ForceReverse ? -forward : forward);
                    Vector2 toObs = new Vector2(itemPos.x - pos.x, itemPos.z - pos.y);
                    if (Vector2.Dot(moveDir, toObs) <= 0.02f)
                    {
                        continue;
                    }
                }
                if (!underTrackLane)
                {
                    bool giantCorpse = item is Corpse corpse && corpse.InnerPawn != null && corpse.InnerPawn.BodySize > 1.35f;
                    if (!isChunk && !giantCorpse)
                    {
                        // Normal ground items pass cleanly underneath the center hull belly with zero crush damage.
                        continue;
                    }
                    if (isChunk)
                    {
                        chunkDragAccum += p.DriveType == VehicleDriveType.Wheeled ? 0.22f : 0.04f;
                    }

                    int minInterval = 20;
                    if (body.RecentHitThingTicks.TryGetValue(item.thingIDNumber, out int lastBellyHit) && curTick - lastBellyHit < minInterval)
                    {
                        if (wheeledBlockedByChunk)
                        {
                            blockedByChunk = true;
                            Vector2 away = pos - new Vector2(itemPos.x, itemPos.z);
                            chunkReboundNormal = away.sqrMagnitude > 0.001f ? away.normalized : -forward;
                        }
                        continue;
                    }
                    body.RecentHitThingTicks[item.thingIDNumber] = curTick;

                    float bellyVuln = GetItemCrushVulnerability(item, isChunk);
                    float bellyScale = giantCorpse ? 0.30f : (wheeledBlockedByChunk ? 0.35f : 0.20f);
                    float bellyDmg = Mathf.Clamp(basePressure * speedMult * modeMult * bellyVuln * bellyScale, 1f, 60f);
                    bellyDmg *= itemScale;
                    if (bellyDmg > 0f) item.TakeDamage(new DamageInfo(DamageDefOf.Crush, bellyDmg, 0f, -1f, vehicle));
                    body.TotalDamageDealt += bellyDmg;

                    if (wheeledBlockedByChunk && !item.Destroyed && item.Spawned)
                    {
                        blockedByChunk = true;
                        Vector2 away = pos - new Vector2(itemPos.x, itemPos.z);
                        Vector2 pushNorm = away.sqrMagnitude > 0.001f ? away.normalized : -forward;
                        float reb = Mathf.Clamp(speed * 0.18f, 0.25f, 1.20f);
                        if (reb >= chunkReboundSpeed)
                        {
                            chunkReboundSpeed = reb;
                            chunkReboundNormal = pushNorm;
                        }
                        if (!allowCollision)
                        {
                            body.LastBlockedThingIds.Add(item.thingIDNumber);
                        }
                        if (body.Damage.hull > 0f && speed >= 1.2f)
                        {
                            float bluntArmor = 0f;
                            try { bluntArmor = Mathf.Max(0f, vehicle.GetStatValue(StatDefOf.ArmorRating_Blunt)); } catch { }
                            float armorNorm = bluntArmor > 4f ? Mathf.Clamp(bluntArmor / 28f, 0f, 3f) : Mathf.Clamp(bluntArmor, 0f, 3f);
                            float selfDmg = Mathf.Clamp((0.5f * massTon * speed * speed * 0.65f + 2.5f) / (1f + armorNorm * 0.65f), 1.5f, 22f);
                            VehicleCollisionPhysics.ApplyVehicleStructuralShock(vehicle, item, selfDmg, bluntArmor, 1.55f, 1.15f, speed);
                            body.TotalSelfDamageTaken += selfDmg * body.Damage.hull;
                            VehicleCollisionPhysics.TriggerImpactCameraShake(vehicle, massTon * speed * 1.4f + selfDmg, selfDmg, isSustainedPush: false);
                        }
                        VfxPrimitives.EmitImpactDustBurst(vehicle.Map, itemPos, forward, 1.0f, VfxPalette.StoneDebris, puffCount: 2);
                    }
                    else if (isChunk)
                    {
                        VehiclePhysicsEngine.ApplyImpulse(vehicle, -forward, Mathf.Clamp(0.02f + speed * 0.006f, 0.02f, 0.06f));
                    }
                    continue;
                }

                if (isChunk)
                {
                    chunkDragAccum += p.DriveType == VehicleDriveType.Wheeled ? 0.22f : 0.08f;
                }

                if (body.RecentHitThingTicks.TryGetValue(item.thingIDNumber, out int lastHit) && curTick - lastHit < 12)
                {
                    if (wheeledBlockedByChunk)
                    {
                        blockedByChunk = true;
                        Vector2 away = pos - new Vector2(itemPos.x, itemPos.z);
                        chunkReboundNormal = away.sqrMagnitude > 0.001f ? away.normalized : -forward;
                    }
                    continue;
                }
                body.RecentHitThingTicks[item.thingIDNumber] = curTick;

                float vuln = GetItemCrushVulnerability(item, isChunk);
                float dmg = Mathf.Clamp(basePressure * speedMult * modeMult * vuln, 2f, 260f);

                dmg *= itemScale;
                if (dmg > 0f) item.TakeDamage(new DamageInfo(DamageDefOf.Crush, dmg, 0f, -1f, vehicle));
                body.TotalDamageDealt += dmg;

                if (wheeledBlockedByChunk && !item.Destroyed && item.Spawned)
                {
                    // Wheeled vehicles (0.55m clearance) physically collide with surviving 0.70m boulders/stone chunks!
                    blockedByChunk = true;
                    Vector2 away = pos - new Vector2(itemPos.x, itemPos.z);
                    Vector2 pushNorm = away.sqrMagnitude > 0.001f ? away.normalized : -forward;
                    float reb = Mathf.Clamp(speed * 0.18f, 0.25f, 1.20f);
                    if (reb >= chunkReboundSpeed)
                    {
                        chunkReboundSpeed = reb;
                        chunkReboundNormal = pushNorm;
                    }

                    if (!allowCollision)
                    {
                        body.LastBlockedThingIds.Add(item.thingIDNumber);
                    }

                    if (body.Damage.hull > 0f && speed >= 1.2f)
                    {
                        float bluntArmor = 0f;
                        try { bluntArmor = Mathf.Max(0f, vehicle.GetStatValue(StatDefOf.ArmorRating_Blunt)); } catch { }
                        float armorNorm = bluntArmor > 4f ? Mathf.Clamp(bluntArmor / 28f, 0f, 3f) : Mathf.Clamp(bluntArmor, 0f, 3f);
                        float selfDmg = Mathf.Clamp((0.5f * massTon * speed * speed * 0.65f + 2.5f) / (1f + armorNorm * 0.65f), 1.5f, 22f);
                        VehicleCollisionPhysics.ApplyVehicleStructuralShock(vehicle, item, selfDmg, bluntArmor, 1.55f, 1.15f, speed);
                        body.TotalSelfDamageTaken += selfDmg * body.Damage.hull;
                        VehicleCollisionPhysics.TriggerImpactCameraShake(vehicle, massTon * speed * 1.4f + selfDmg, selfDmg, isSustainedPush: false);
                    }
                    VfxPrimitives.EmitImpactDustBurst(vehicle.Map, itemPos, forward, 1.15f, VfxPalette.StoneDebris, puffCount: 3);
                }
                else if (isChunk)
                {
                    VehiclePhysicsEngine.ApplyImpulse(vehicle, -forward, Mathf.Clamp(0.03f + speed * 0.01f, 0.03f, 0.10f));
                    VfxPrimitives.EmitImpactDustBurst(vehicle.Map, itemPos, forward, 0.90f, VfxPalette.StoneDebris, puffCount: 2);
                }
                else if (item.Destroyed && Rand.Chance(0.45f))
                {
                    VfxPrimitives.EmitImpactDustBurst(vehicle.Map, itemPos, forward, 0.80f, VfxPalette.StoneDebris, puffCount: 2);
                }
            }

            return Mathf.Clamp(chunkDragAccum, 0f, 0.65f);
        }

        internal static bool IsStoneOrSlagChunk(Thing item)
        {
            var cats = item.def?.thingCategories;
            if (cats == null) return false;
            for (int i = 0; i < cats.Count; i++)
            {
                if (cats[i] == ThingCategoryDefOf.Chunks || cats[i] == ThingCategoryDefOf.StoneChunks)
                {
                    return true;
                }
            }
            return false;
        }

        private static float GetItemCrushVulnerability(Thing item, bool isChunk)
        {
            if (isChunk) return 0.40f;
            if (item is Corpse) return 1.00f;

            ThingDef def = item.def;
            if (def != null)
            {
                if (def.IsMetal) return 0.38f;
                var cats = def.thingCategories;
                if (cats != null)
                {
                    for (int i = 0; i < cats.Count; i++)
                    {
                        if (cats[i] == ThingCategoryDefOf.StoneBlocks)
                        {
                            return 0.42f;
                        }
                    }
                }
                if (def.defName == "Uranium" || def.defName == "Plasteel" || def.defName == "Jade")
                {
                    return 0.35f;
                }
            }

            if (item.Stuff != null && item.Stuff.IsMetal)
            {
                return 0.68f;
            }

            return 1.15f;
        }

        private static void CollectItemsInObb(
            Map map,
            Vector2 center,
            float headingDeg,
            float halfW,
            float halfL,
            List<Thing> outItems)
        {
            outItems.Clear();
            VehicleOBBCollision.ComputeObbAxes(headingDeg, out Vector2 right, out Vector2 forward);
            float extX = Mathf.Abs(right.x) * halfW + Mathf.Abs(forward.x) * halfL;
            float extZ = Mathf.Abs(right.y) * halfW + Mathf.Abs(forward.y) * halfL;

            int minX = Mathf.Max(0, Mathf.FloorToInt(center.x - extX));
            int maxX = Mathf.Min(map.Size.x - 1, Mathf.FloorToInt(center.x + extX));
            int minZ = Mathf.Max(0, Mathf.FloorToInt(center.y - extZ));
            int maxZ = Mathf.Min(map.Size.z - 1, Mathf.FloorToInt(center.y + extZ));

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    Vector2 d = new Vector2(x + 0.5f, z + 0.5f) - center;
                    if (Mathf.Abs(Vector2.Dot(d, right)) > halfW || Mathf.Abs(Vector2.Dot(d, forward)) > halfL)
                    {
                        continue;
                    }
                    IntVec3 cell = new IntVec3(x, 0, z);
                    List<Thing> things = map.thingGrid.ThingsListAtFast(cell);
                    for (int i = 0; i < things.Count; i++)
                    {
                        Thing t = things[i];
                        if (t != null &&
                            !t.Destroyed &&
                            t.Spawned &&
                            t.def != null &&
                            t.def.category == ThingCategory.Item &&
                            t.def.useHitPoints &&
                            t.def.destroyable &&
                            !outItems.Contains(t))
                        {
                            outItems.Add(t);
                        }
                    }
                }
            }
        }
    }
}
