using System;
using System.Collections.Generic;
using System.Reflection;
using CH4AcKO3.ImmersionCore.Vfx;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public struct CollisionImpactOutcome
    {
        public bool TargetDestroyed;
        public bool CanPassThrough;
        public float SpeedRetainedFactor;
        public float ReboundSpeed;
        public float TargetDamage;
        public float VehicleSelfDamage;
        public float HeightCoupling; // 0 = pure undercarriage overrun, 1 = full frontal wall impact
    }

    /// <summary>
    /// Continuous physics-based vehicle collision &amp; overrun solver.
    /// Reads Combat Extended cover/collision height (CollisionVertical) when CE is loaded,
    /// falling back smoothly to RimWorld FillCategory / fillPercent / pawn BodySize.
    /// Computes smooth transitions across obstacle height, material hardness, remaining HP,
    /// vehicle effective mass, normal impact velocity, and vehicle blunt armor.
    /// </summary>
    internal static class VehicleCollisionPhysics
    {
        private static bool ceLookupDone;
        private static bool ceLoaded;
        private static ConstructorInfo ceCollisionVerticalCtor;
        private static PropertyInfo ceCollisionVerticalMaxProp;
        // Zero-reflection hot-path cache: static building/plant/item heights from CE CollisionVertical are constant per ThingDef!
        private static readonly Dictionary<ThingDef, float> CeDefHeightCache = new(128);

        // Crew impact shock hediff & optional medical-mod concussion/fracture integration (cached once, zero hard dependency)
        private static bool crewHediffsResolved;
        private static HediffDef hediffImpactShock;
        private static HediffDef hediffOptionalConcussion;
        private static HediffDef hediffOptionalFracture;

        /// <summary>
        /// Public extensibility hook fired whenever a seated crew member experiences a significant G-force collision jolt.
        /// Args: (crewPawn, vehicle, gLoad). Medical/injury bridge mods can subscribe directly.
        /// </summary>
        public static event Action<Pawn, VehiclePawn, float> OnCrewImpactShock;

        private struct StructuralNeighbor
        {
            public Building Building;
            public IntVec3 Cell;
            public float SinkWeight;
            public float DamageRetention;
            public bool IsUnexposedRock;
        }

        private static readonly StructuralNeighbor[] ScratchNeighbors = new StructuralNeighbor[24];
        private static readonly bool[] ScratchRing1Structural = new bool[9]; // 3x3 grid for (dx+1) + (dz+1)*3
        private static readonly Action<VehicleStatHandler> DelegateRecalcHealth =
            AccessTools.Method(typeof(VehicleStatHandler), "RecalculateHealthPercent") is MethodInfo mRecalc
                ? AccessTools.MethodDelegate<Action<VehicleStatHandler>>(mRecalc)
                : null;

        public static void InitOptionalCeIntegration()
        {
            if (ceLookupDone) return;
            ceLookupDone = true;
            try
            {
                Type cvType = AccessTools.TypeByName("CombatExtended.CollisionVertical");
                if (cvType != null)
                {
                    ceLoaded = true;
                    ceCollisionVerticalCtor = cvType.GetConstructor(new[] { typeof(Thing) });
                    ceCollisionVerticalMaxProp = cvType.GetProperty("Max", BindingFlags.Public | BindingFlags.Instance);
                    if (ceCollisionVerticalCtor != null && ceCollisionVerticalMaxProp != null)
                    {
                        Log.Message("[SmoothVehicles] Combat Extended CollisionVertical height integration enabled.");
                    }
                }
            }
            catch
            {
                ceCollisionVerticalCtor = null;
                ceCollisionVerticalMaxProp = null;
            }
        }

        /// <summary>
        /// Returns physical obstacle height in meters [0.10 .. 2.20], matching CE's CollisionVertical scale
        /// (Full wall/rock = 2.0m, partial cover = fillPercent * 1.75m, standing human = 1.75m, downed = 0.30m).
        /// </summary>
        public static float GetPhysicalHeightMeters(Thing thing)
        {
            if (thing == null) return 0f;

            // Zero-reflection fast path for Pawns (matches CE CollisionVertical scale exactly without reflection/boxing!)
            if (thing is Pawn pawn)
            {
                float baseH = Mathf.Clamp(pawn.BodySize * 1.75f, 0.45f, 2.40f);
                if (pawn.Downed || pawn.Dead)
                {
                    return Mathf.Min(0.32f, baseH * 0.25f);
                }
                return baseH;
            }

            ThingDef def = thing.def;
            if (def == null) return 0.5f;

            // Plants grow dynamically -> compute directly without reflection
            if (thing is Plant plant)
            {
                return Mathf.Clamp(plant.Growth * (def.plant?.visualSizeRange.max ?? 1.2f) * 0.9f, 0.15f, 1.85f);
            }

            // Cached CE CollisionVertical lookup per ThingDef (runs reflection at most ONCE per def for entire session!)
            if (ceCollisionVerticalCtor != null && ceCollisionVerticalMaxProp != null)
            {
                if (CeDefHeightCache.TryGetValue(def, out float cachedH))
                {
                    return cachedH;
                }
                float resolvedH = -1f;
                try
                {
                    object cv = ceCollisionVerticalCtor.Invoke(new object[] { thing });
                    if (cv != null)
                    {
                        float h = (float)ceCollisionVerticalMaxProp.GetValue(cv, null);
                        if (h > 0.01f && !float.IsNaN(h))
                        {
                            resolvedH = Mathf.Clamp(h, 0.10f, 2.50f);
                        }
                    }
                }
                catch { }
                if (resolvedH < 0f)
                {
                    resolvedH = def.Fillage == FillCategory.Full
                        ? 2.0f
                        : (def.fillPercent > 0.01f ? Mathf.Clamp(def.fillPercent * 1.75f, 0.15f, 1.95f) : 0.25f);
                }
                CeDefHeightCache[def] = resolvedH;
                return resolvedH;
            }

            if (def.Fillage == FillCategory.Full)
            {
                return 2.0f;
            }
            if (def.fillPercent > 0.01f)
            {
                return Mathf.Clamp(def.fillPercent * 1.75f, 0.15f, 1.95f);
            }
            return 0.25f;
        }

        /// <summary>
        /// Estimates the physical height of a vehicle in meters (cached per VehicleDef when CE is loaded, zero reflection on hot path).
        /// </summary>
        public static float GetVehicleHeightMeters(VehiclePawn vehicle, VehiclePhysicsProfile profile)
        {
            if (vehicle?.def != null && ceCollisionVerticalCtor != null && ceCollisionVerticalMaxProp != null)
            {
                if (CeDefHeightCache.TryGetValue(vehicle.def, out float cachedVh))
                {
                    return cachedVh;
                }
                try
                {
                    object cv = ceCollisionVerticalCtor.Invoke(new object[] { vehicle });
                    if (cv != null)
                    {
                        float h = (float)ceCollisionVerticalMaxProp.GetValue(cv, null);
                        if (h > 0.4f && !float.IsNaN(h))
                        {
                            float clamped = Mathf.Clamp(h, 1.0f, 3.2f);
                            CeDefHeightCache[vehicle.def] = clamped;
                            return clamped;
                        }
                    }
                }
                catch { }
            }

            float massTon = Mathf.Max(0.3f, profile.EffectiveMassKg / 1000f);
            float baseH = profile.DriveType == VehicleDriveType.Tracked ? 1.85f : 1.48f;
            float sizeBonus = Mathf.Clamp(Mathf.Log(massTon + 1f) * 0.36f, 0f, 0.85f);
            if (vehicle?.def != null && vehicle.def.fillPercent > 0.1f)
            {
                baseH = Mathf.Lerp(baseH, vehicle.def.fillPercent * 1.95f, 0.35f);
            }
            float fallback = Mathf.Clamp(baseH + sizeBonus, 1.15f, 3.0f);
            return fallback;
        }

        /// <summary>
        /// Computes vehicle undercarriage climb/overrun clearance height (meters).
        /// Tracked tanks climb significantly higher low obstacles than wheeled vehicles.
        /// </summary>
        public static float GetVehicleClearanceMeters(VehiclePawn vehicle, VehiclePhysicsProfile profile)
        {
            float vehH = GetVehicleHeightMeters(vehicle, profile);
            return profile.DriveType == VehicleDriveType.Tracked
                ? Mathf.Clamp(vehH * 0.34f, 0.58f, 0.95f)
                : Mathf.Clamp(vehH * 0.28f, 0.38f, 0.68f);
        }

        /// <summary>
        /// Real-world vertical obstacle crossing (vertical step) height thresholds in meters:
        ///   - Tracked: 0.95m (crosses sandbags 0.79m / chunks 0.70m / fences; collides with >=0.95m turrets/walls)
        ///   - Wheeled: 0.55m (crosses low fences/grass/downed pawns; collides with 0.79m sandbags/chunks/walls)
        /// </summary>
        public const float TrackedWallHeightThresholdMeters = 0.95f;
        public const float WheeledWallHeightThresholdMeters = 0.55f;

        /// <summary>
        /// Returns true if a non-wall obstacle exceeds the fixed wall-like height threshold for the vehicle's drive type.
        /// </summary>
        public static bool IsWallLikeHeight(float targetHeightM, VehicleDriveType driveType)
        {
            float threshold = driveType == VehicleDriveType.Tracked
                ? TrackedWallHeightThresholdMeters
                : WheeledWallHeightThresholdMeters;
            return targetHeightM >= threshold;
        }

        /// <summary>
        /// Applies continuous sustained bulldoze / engine-horsepower push damage to a wall, tall structure,
        /// natural rock, or mature tree while pressing against it in Collision Mode (or when another vehicle
        /// is pushed into the wall via externalPushForce), with unified anisotropic load propagation into
        /// backing walls/unexposed rock, localized+chassis wear, and engine strain on the active pusher.
        /// </summary>
        public static CollisionImpactOutcome ResolveSustainedPush(
            VehiclePawn vehicle,
            VehiclePhysicsProfile profile,
            Thing target,
            Vector2 pushNormal,
            bool applyDamage,
            int simultaneousHitCount = 1,
            float externalPushForce = -1f,
            VehiclePawn activePusher = null)
        {
            CollisionImpactOutcome outcome = new CollisionImpactOutcome
            {
                SpeedRetainedFactor = 0.25f,
                CanPassThrough = false,
                HeightCoupling = 1f
            };
            if (vehicle == null || target == null || target.Destroyed)
            {
                outcome.CanPassThrough = true;
                return outcome;
            }

            float massTon = Mathf.Max(0.30f, profile.EffectiveMassKg / 1000f);
            float driveTraction = profile.DriveType == VehicleDriveType.Tracked ? 1.48f : 0.85f;
            float ownPushForce = massTon * Mathf.Max(0.6f, profile.MaxAccel) * driveTraction;
            float pushForce = externalPushForce > 0f ? Mathf.Max(ownPushForce * 0.25f, externalPushForce) : ownPushForce;
            float hardness = GetMaterialHardness(target);
            bool isNaturalRock = IsNaturalRock(target);
            VehiclePawn forceSource = activePusher ?? vehicle;
            float vfMult = target is Building ? Mathf.Clamp(forceSource.BuildingCollisionMultiplier, 0.5f, 3.0f) : 1.0f;

            float multiDiv = Mathf.Max(1f, Mathf.Sqrt(simultaneousHitCount));
            float rawPushDmg = (pushForce * 4.4f * vfMult) / (Mathf.Pow(hardness, 0.95f) * multiDiv);
            // Solid rock heavily resists low-speed bulldoze grinding (cannot effortlessly chew through mountains!)
            if (isNaturalRock)
            {
                rawPushDmg *= 0.22f;
            }
            rawPushDmg = Mathf.Clamp(rawPushDmg, 0f, 75f);

            Vector2 impactDir = pushNormal.sqrMagnitude > 0.0001f ? (-pushNormal).normalized : Vector2.up;
            float directDmg = AnalyzeStructuralSupport(
                target, impactDir, rawPushDmg, out int neighborCount, out float totalSink, out float backingRigidity);

            float armorNorm = GetNormalizedVehicleBluntArmor(vehicle, out float rawBluntArmor);
            float recoilScale = Mathf.Clamp(vehicle.BuildingCollisionRecoilMultiplier, 0.04f, 0.6f) / 0.10f;

            // Sustained pushing: gentle on soft wood/trees, real hull/track/drivetrain wear on stone & solid rock!
            float effectiveMassForWear = externalPushForce > 0f ? Mathf.Max(massTon, externalPushForce / 3.5f) : massTon;
            float wearBase = (2.2f + Mathf.Pow(effectiveMassForWear, 0.55f) * 1.45f) * hardness * hardness * backingRigidity * (0.45f + 0.55f * recoilScale);
            float selfDmg = wearBase / (multiDiv * (1f + armorNorm * 0.55f));
            if (hardness < 0.75f && !isNaturalRock)
            {
                selfDmg *= 0.30f; // Wood walls/trees cause only mild wear
            }
            selfDmg = Mathf.Clamp(selfDmg, 0f, 24f / Mathf.Sqrt(multiDiv));

            outcome.VehicleSelfDamage = selfDmg * VehiclePhysicsEngine.GetBody(vehicle).Damage.hull;

            if (applyDamage)
            {
                float ap = Mathf.Clamp(0.20f + effectiveMassForWear * 0.05f, 0.20f, 0.85f);
                outcome.TargetDamage = ApplyStructuralDamageWithPropagation(
                    forceSource, target, rawPushDmg, directDmg, neighborCount, totalSink, ap);

                if (selfDmg >= 0.75f)
                {
                    ApplyVehicleStructuralShock(vehicle, target, selfDmg, rawBluntArmor, hardness, backingRigidity, 1.0f);
                }

                // Sustained high-torque pushing against unyielding walls/rock puts mild thermal & mechanical wear on the active pusher's Engine/Transmission!
                if (!target.Destroyed && target.Spawned && hardness >= 0.95f && backingRigidity >= 1.15f)
                {
                    float engineStrain = Mathf.Clamp((hardness * backingRigidity * 0.25f) / multiDiv, 0.08f, 0.75f);
                    ApplySustainedEngineStrain(forceSource, target, engineStrain);
                }

                // Subtle micro-rumble only when sustained push actually grinds hard material or breaks it
                float pushImpulse = (target.Destroyed ? 14f : 0f) + selfDmg * 0.85f;
                TriggerImpactCameraShake(forceSource, pushImpulse, selfDmg, isSustainedPush: true);
            }

            bool destroyed = target.Destroyed || !target.Spawned;
            outcome.TargetDestroyed = destroyed;
            outcome.CanPassThrough = destroyed;
            return outcome;
        }

        /// <summary>
        /// Smoothstep height coupling factor in [0, 1]:
        ///   0.0 = low obstacle smoothly crushed beneath tracks/wheels
        ///   0.5 = mid-height cover (sandbags/barricades) transitional climb/crush
        ///   1.0 = tall vertical wall/rock/turret full frontal collision
        /// </summary>
        public static float ComputeHeightCoupling(float targetHeightM, float vehicleClearanceM)
        {
            float low = vehicleClearanceM * 0.55f;
            float high = vehicleClearanceM * 1.65f;
            float t = Mathf.Clamp01((targetHeightM - low) / Mathf.Max(0.15f, high - low));
            return t * t * (3f - 2f * t);
        }

        public static bool IsNaturalRock(Thing thing)
        {
            return thing?.def?.building != null && thing.def.building.isNaturalRock;
        }

        /// <summary>
        /// Estimates structural material hardness coefficient (affects both resistance to breaching and recoil damage to vehicle).
        /// </summary>
        public static float GetMaterialHardness(Thing thing)
        {
            if (thing == null) return 0.5f;
            if (thing is Pawn pawn)
            {
                if (pawn.RaceProps?.IsMechanoid == true) return 1.10f;
                return 0.35f;
            }

            ThingDef def = thing.def;
            if (def?.building != null && def.building.isNaturalRock)
            {
                return 2.35f;
            }

            ThingDef stuff = thing.Stuff;
            if (stuff?.stuffProps?.categories != null)
            {
                var cats = stuff.stuffProps.categories;
                if (cats.Contains(StuffCategoryDefOf.Metallic))
                {
                    string dn = stuff.defName ?? "";
                    if (dn.IndexOf("Plasteel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Uranium", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return 1.75f;
                    }
                    return 1.35f;
                }
                if (cats.Contains(StuffCategoryDefOf.Stony)) return 1.28f;
                if (cats.Contains(StuffCategoryDefOf.Woody)) return 0.60f;
                if (cats.Contains(StuffCategoryDefOf.Fabric) || cats.Contains(StuffCategoryDefOf.Leathery)) return 0.38f;
            }

            if (thing is Plant) return 0.45f;
            if (def != null && def.passability == Traversability.Impassable) return 1.10f;
            return 0.65f;
        }

        /// <summary>
        /// Resolves a continuous physical collision/overrun interaction between a moving vehicle and a target Thing.
        /// Applies kinetic damage with anisotropic structural propagation into backing walls/unexposed rock,
        /// real CE/VF-safe recoil shock damage to vehicle components, and damage-scaled camera shake.
        /// </summary>
        public static CollisionImpactOutcome ResolveImpact(
            VehiclePawn vehicle,
            VehiclePhysicsProfile profile,
            Thing target,
            Vector2 vehicleVelocity,
            Vector2 pushNormal,
            bool applyDamage,
            int simultaneousHitCount = 1)
        {
            CollisionImpactOutcome outcome = new CollisionImpactOutcome
            {
                SpeedRetainedFactor = 1f,
                CanPassThrough = true
            };

            if (vehicle == null || target == null || target.Destroyed)
            {
                return outcome;
            }

            float targetHeight = GetPhysicalHeightMeters(target);
            float clearance = GetVehicleClearanceMeters(vehicle, profile);
            float etaH = ComputeHeightCoupling(targetHeight, clearance);
            float hardness = GetMaterialHardness(target);
            bool isNaturalRock = IsNaturalRock(target);
            outcome.HeightCoupling = etaH;

            float speed = vehicleVelocity.magnitude;
            // Closing speed along contact normal (pushNormal points from obstacle -> vehicle)
            float normalSpeed = Mathf.Max(0f, -Vector2.Dot(vehicleVelocity, pushNormal));
            float effectiveContactSpeed = Mathf.Lerp(speed, Mathf.Max(normalSpeed, speed * 0.35f), etaH);

            float massTon = Mathf.Max(0.25f, profile.EffectiveMassKg / 1000f);
            float kineticE = 0.5f * massTon * effectiveContactSpeed * effectiveContactSpeed;
            float overrunBias = (1f - etaH) * (1f - etaH);
            float crushE = overrunBias * massTon * Mathf.Max(0.75f, speed) * 3.8f;
            float totalE = kineticE * (0.58f + 0.42f * etaH) + crushE;

            float vfMult = target is Building ? Mathf.Clamp(vehicle.BuildingCollisionMultiplier, 0.5f, 3.0f) : 1.0f;
            float targetBluntArmor = 0f;
            try
            {
                targetBluntArmor = Mathf.Max(0f, target.GetStatValue(StatDefOf.ArmorRating_Blunt));
            }
            catch { }
            float targetArmorNorm = ceLoaded ? Mathf.Clamp(targetBluntArmor / 25f, 0f, 3f) : Mathf.Clamp(targetBluntArmor, 0f, 3f);

            float rawTargetDmg = (totalE * 4.8f * vfMult) / (Mathf.Pow(hardness, 0.72f) * (1f + targetArmorNorm * 0.50f));
            if (isNaturalRock)
            {
                rawTargetDmg *= 0.48f; // Solid mountain rock resists blunt ramming far better than built walls
            }

            if (target is Pawn)
            {
                rawTargetDmg = Mathf.Clamp(rawTargetDmg * 0.55f, 6f, 220f);
            }
            else
            {
                rawTargetDmg = Mathf.Clamp(rawTargetDmg, 0f, 900f);
            }

            // Anisotropic structural load propagation (rear-aligned walls take most share; unexposed rock absorbs most!)
            Vector2 impactDir = pushNormal.sqrMagnitude > 0.0001f ? (-pushNormal).normalized : Vector2.up;
            float directDmg = AnalyzeStructuralSupport(
                target, impactDir, rawTargetDmg, out int neighborCount, out float totalSink, out float backingRigidity);

            float hpBefore = target.def != null && target.def.useHitPoints ? Mathf.Max(1f, target.HitPoints) : 120f;
            if (target is Pawn) hpBefore = 90f;

            // How much of the impact energy failed to shatter the surface cell and instead rebounded into the vehicle hull
            float energyRatio = Mathf.Clamp01(hpBefore / Mathf.Max(1f, directDmg));

            float armorNorm = GetNormalizedVehicleBluntArmor(vehicle, out float rawVehicleBluntArmor);
            float recoilScale = Mathf.Clamp(vehicle.BuildingCollisionRecoilMultiplier, 0.04f, 0.6f) / 0.10f;
            float multiCellDiv = Mathf.Max(1f, simultaneousHitCount);
            float absorbedE = kineticE * Mathf.Clamp01(energyRatio * 0.85f + 0.15f);

            // Real structural crash shock into vehicle hull/tracks/engine (CE-normalized armor: never zeroed out!)
            float selfDmg = (Mathf.Pow(Mathf.Max(0f, absorbedE), 0.72f) * etaH * etaH * hardness * backingRigidity * 1.45f * (0.45f + 0.55f * recoilScale))
                            / (multiCellDiv * (1f + armorNorm * 0.55f));
            selfDmg = Mathf.Clamp(selfDmg, 0f, 115f / Mathf.Sqrt(multiCellDiv));

            outcome.VehicleSelfDamage = selfDmg * VehiclePhysicsEngine.GetBody(vehicle).Damage.hull;

            if (applyDamage)
            {
                float armorPen = Mathf.Clamp(0.25f + massTon * 0.10f + effectiveContactSpeed * 0.04f, 0.25f, 1.2f);
                outcome.TargetDamage = ApplyStructuralDamageWithPropagation(
                    vehicle, target, rawTargetDmg, directDmg, neighborCount, totalSink, armorPen);

                if (selfDmg >= 1.25f)
                {
                    ApplyVehicleStructuralShock(vehicle, target, selfDmg, rawVehicleBluntArmor, hardness, backingRigidity, effectiveContactSpeed);
                }

                // Camera shake & crew G-force shock scale with true kinetic impact impulse (mass * deltaV) + hull shock!
                float speedLossEst = effectiveContactSpeed * (1f - Mathf.Sqrt(Mathf.Max(0.08f, 1f - Mathf.Clamp01(energyRatio * (0.14f + 0.72f * etaH)))));
                float impulseScore = massTon * speedLossEst * 2.2f + selfDmg * 1.4f;
                TriggerImpactCameraShake(vehicle, impulseScore, selfDmg, isSustainedPush: false);
                if (speedLossEst >= 1.5f || selfDmg >= 12f)
                {
                    ApplyCrewImpactShock(vehicle, speedLossEst, selfDmg, target);
                }
            }

            bool destroyed = target.Destroyed || !target.Spawned;
            outcome.TargetDestroyed = destroyed;

            bool impassableBuilding = target is Building b &&
                                      (b.def.passability == Traversability.Impassable ||
                                       (b is Building_Door d && !d.Open && !d.CanPhysicallyPass(vehicle)));
            bool tallNonWall = (target is Building || (target is Pawn pawn && pawn.BodySize >= 1.5f)) &&
                               IsWallLikeHeight(targetHeight, profile.DriveType);
            bool tallBlocking = impassableBuilding || tallNonWall;
            bool canPass = destroyed || !tallBlocking;
            outcome.CanPassThrough = canPass;

            if (canPass)
            {
                float massAdvantage = Mathf.Clamp(1.35f / Mathf.Sqrt(massTon), 0.48f, 1.65f);
                float absorbFrac = Mathf.Clamp(energyRatio * (0.14f + 0.72f * etaH) * Mathf.Pow(hardness, 0.45f) * massAdvantage, 0.03f, 0.88f);
                outcome.SpeedRetainedFactor = Mathf.Sqrt(Mathf.Max(0.08f, 1f - absorbFrac));
                outcome.ReboundSpeed = 0f;
            }
            else
            {
                float restitution = Mathf.Clamp(0.14f + 0.08f * hardness, 0.14f, 0.34f);
                outcome.SpeedRetainedFactor = 0f;
                outcome.ReboundSpeed = Mathf.Clamp(normalSpeed * restitution, 0.35f, 2.4f);
            }

            return outcome;
        }

        // ==================== ANISOTROPIC STRUCTURAL LOAD PROPAGATION ====================

        private static bool IsStructuralWallOrRock(Building b)
        {
            return b != null &&
                   !b.Destroyed &&
                   b.Spawned &&
                   b.def != null &&
                   b.def.useHitPoints &&
                   b.def.destroyable &&
                   (b.def.passability == Traversability.Impassable || b.def.Fillage == FillCategory.Full);
        }

        private static bool IsUnexposedRockCell(Map map, IntVec3 cell, Building b)
        {
            if (b?.def?.building == null || !b.def.building.isNaturalRock || map == null)
            {
                return false;
            }
            if (map.fogGrid != null && map.fogGrid.IsFogged(cell))
            {
                return true;
            }
            // Also treat rock completely sealed on all 4 cardinal sides by solid walls/rock as unexposed deep bedrock
            for (int i = 0; i < 4; i++)
            {
                IntVec3 adj = cell + GenAdj.CardinalDirections[i];
                if (!adj.InBounds(map)) continue;
                Building adjB = adj.GetEdifice(map);
                if (!IsStructuralWallOrRock(adjB))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Analyzes connected structural walls/rock in a 2-cell anisotropic cone behind the hit cell along impactDir.
        /// Rear-aligned backing walls carry the largest share of stress; unexposed mountain rock absorbs most of the
        /// impact energy into bedrock mass while raising backingRigidity (increasing vehicle recoil shock).
        /// Zero heap allocations (writes into static ScratchNeighbors buffer).
        /// </summary>
        private static float AnalyzeStructuralSupport(
            Thing target,
            Vector2 impactDir,
            float rawTotalDmg,
            out int neighborCount,
            out float totalSink,
            out float backingRigidity)
        {
            neighborCount = 0;
            totalSink = 1f;
            backingRigidity = 0.85f;

            if (!(target is Building originBld) || !IsStructuralWallOrRock(originBld) || target.Map == null || rawTotalDmg <= 0.1f)
            {
                return rawTotalDmg;
            }

            Map map = target.Map;
            IntVec3 origin = target.Position;
            Array.Clear(ScratchRing1Structural, 0, ScratchRing1Structural.Length);

            float wSelf = IsNaturalRock(originBld) ? 1.15f : 1.0f;
            float neighborSinkSum = 0f;

            // Pass 1: Direct 8-connected Ring-1 structural neighbors
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    IntVec3 c = new IntVec3(origin.x + dx, 0, origin.z + dz);
                    if (!c.InBounds(map)) continue;
                    Building b = c.GetEdifice(map);
                    if (b == null || b == originBld || !IsStructuralWallOrRock(b)) continue;

                    ScratchRing1Structural[(dx + 1) + (dz + 1) * 3] = true;
                    TryAccumulateNeighbor(map, c, b, dx, dz, impactDir, ref neighborCount, ref neighborSinkSum);
                }
            }

            // Pass 2: Connected Ring-2 structural neighbors (must connect through a Ring-1 solid wall/rock — no jumping air gaps!)
            for (int dz = -2; dz <= 2; dz++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    if (Mathf.Abs(dx) <= 1 && Mathf.Abs(dz) <= 1) continue;
                    int px = Mathf.Clamp(dx, -1, 1);
                    int pz = Mathf.Clamp(dz, -1, 1);
                    bool connected = ScratchRing1Structural[(px + 1) + (pz + 1) * 3];
                    if (!connected && Mathf.Abs(dx) == 2 && Mathf.Abs(dz) == 1)
                    {
                        connected = ScratchRing1Structural[(px + 1) + 1 * 3];
                    }
                    else if (!connected && Mathf.Abs(dz) == 2 && Mathf.Abs(dx) == 1)
                    {
                        connected = ScratchRing1Structural[1 + (pz + 1) * 3];
                    }
                    if (!connected) continue;

                    IntVec3 c = new IntVec3(origin.x + dx, 0, origin.z + dz);
                    if (!c.InBounds(map)) continue;
                    Building b = c.GetEdifice(map);
                    if (b == null || b == originBld || !IsStructuralWallOrRock(b)) continue;

                    TryAccumulateNeighbor(map, c, b, dx, dz, impactDir, ref neighborCount, ref neighborSinkSum);
                }
            }

            totalSink = wSelf + neighborSinkSum;
            backingRigidity = Mathf.Clamp(0.85f + neighborSinkSum * 0.34f, 0.85f, 2.85f);
            return rawTotalDmg * (wSelf / totalSink);
        }

        private static void TryAccumulateNeighbor(
            Map map,
            IntVec3 cell,
            Building b,
            int dx,
            int dz,
            Vector2 impactDir,
            ref int neighborCount,
            ref float neighborSinkSum)
        {
            if (neighborCount >= ScratchNeighbors.Length) return;

            float dist = Mathf.Sqrt(dx * dx + dz * dz);
            float align = (dx * impactDir.x + dz * impactDir.y) / dist;
            if (align < -0.25f)
            {
                return; // Ahead of the contact plane — does not brace the impact
            }

            // Strongly anisotropic: rear-aligned cells (align -> +1) take the most stress; lateral cells (align ~ 0) take mild shear
            float wAng = align >= 0f
                ? (0.20f + 1.05f * align * align)
                : (0.20f * (1f + align / 0.25f));
            float wDist = 1f / Mathf.Pow(dist, 1.35f);
            float wBase = wAng * wDist;

            bool unexposedRock = IsUnexposedRockCell(map, cell, b);
            bool exposedRock = !unexposedRock && IsNaturalRock(b);

            float sinkWeight;
            float retention;
            if (unexposedRock)
            {
                // Unexposed deep mountain rock acts as a massive geological sink and absorbs almost all routed energy!
                sinkWeight = wBase * 5.20f;
                retention = 0f;
            }
            else if (exposedRock)
            {
                sinkWeight = wBase * 1.75f;
                retention = 0.55f;
            }
            else
            {
                // Constructed wall: transfers anisotropic structural stress to rear/adjacent wall segments
                sinkWeight = wBase * 0.90f;
                retention = 0.85f;
            }

            neighborSinkSum += sinkWeight;
            ScratchNeighbors[neighborCount++] = new StructuralNeighbor
            {
                Building = b,
                Cell = cell,
                SinkWeight = sinkWeight,
                DamageRetention = retention,
                IsUnexposedRock = unexposedRock
            };
        }

        private static float ApplyStructuralDamageWithPropagation(
            VehiclePawn vehicle,
            Thing primaryTarget,
            float rawTotalDmg,
            float directDmg,
            int neighborCount,
            float totalSink,
            float armorPen)
        {
            CollisionDamage damage = VehiclePhysicsEngine.GetBody(vehicle).Damage;
            if (primaryTarget is Building)
            {
                float scale = damage.BuildingScale(vehicle, primaryTarget);
                if (scale <= 0f) return 0f;
                directDmg *= scale;
            }
            float totalDealt = 0f;

            if (directDmg >= 1.0f && primaryTarget != null && !primaryTarget.Destroyed && primaryTarget.def != null && primaryTarget.def.destroyable)
            {
                primaryTarget.TakeDamage(new DamageInfo(DamageDefOf.Blunt, directDmg, armorPen, -1f, vehicle));
                totalDealt += directDmg;
            }

            if (neighborCount <= 0 || totalSink <= 0.01f)
            {
                return totalDealt;
            }

            for (int i = 0; i < neighborCount; i++)
            {
                StructuralNeighbor n = ScratchNeighbors[i];
                if (n.IsUnexposedRock || n.DamageRetention <= 0.01f || n.Building == null || n.Building.Destroyed || !n.Building.Spawned)
                {
                    continue; // Unexposed bedrock absorbs its energy share silently into the mountain mass
                }

                float spreadDmg = rawTotalDmg * (n.SinkWeight / totalSink) * n.DamageRetention * damage.BuildingScale(vehicle, n.Building);
                if (spreadDmg < 1.5f)
                {
                    continue;
                }

                n.Building.TakeDamage(new DamageInfo(DamageDefOf.Blunt, spreadDmg, armorPen * 0.8f, -1f, vehicle));
                totalDealt += spreadDmg;

                if (spreadDmg >= 12f && vehicle.Map != null && Rand.Chance(0.45f))
                {
                    VfxPrimitives.EmitImpactDustBurst(vehicle.Map, n.Building.DrawPos, Rand.InsideUnitCircle, 1.0f, VfxPalette.StoneDebris, puffCount: 2);
                }
            }

            return totalDealt;
        }

        // ==================== CE/VF-SAFE VEHICLE SELF-DAMAGE & DAMAGE-SCALED CAMERA SHAKE ====================

        private static float GetNormalizedVehicleBluntArmor(VehiclePawn vehicle, out float rawArmor)
        {
            rawArmor = 0f;
            try
            {
                rawArmor = Mathf.Max(0f, vehicle.GetStatValue(StatDefOf.ArmorRating_Blunt));
            }
            catch { }
            return ceLoaded
                ? Mathf.Clamp(rawArmor / 28f, 0f, 3.0f)
                : Mathf.Clamp(rawArmor, 0f, 3.0f);
        }

        /// <summary>
        /// Routes physical crash/grinding shock into the vehicle's front contact hitbox cell with CE/VF-calibrated
        /// structural penetration so heavy rock/wall slams visibly damage front armor, hull, tracks, and drivetrain
        /// instead of being silently deflected to 0 by ballistic MPa armor ratings.
        /// </summary>
        public static void ApplyVehicleStructuralShock(
            VehiclePawn vehicle,
            Thing obstacle,
            float selfDmg,
            float rawVehicleBluntArmor,
            float obstacleHardness,
            float backingRigidity,
            float impactSpeed)
        {
            if (vehicle == null || vehicle.Destroyed || !vehicle.Spawned) return;
            selfDmg *= VehiclePhysicsEngine.GetBody(vehicle).Damage.hull;
            if (selfDmg < 0.75f)
            {
                return;
            }

            // Compute highest component blunt armor so solid rock/wall crash shock isn't zeroed by VF's ReduceDamageFromArmor
            float maxCompArmor = rawVehicleBluntArmor;
            var comps = vehicle.statHandler?.components;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    VehicleComponent c = comps[i];
                    if (c == null || c.Health <= 0f) continue;
                    float ca = c.ArmorRating(DamageDefOf.Blunt.armorCategory, out _);
                    if (ca > maxCompArmor) maxCompArmor = ca;
                }
            }

            // Soft wood/plant brushes use low AP (heavy armor shrugs them off); hard walls/rock transmit real crash shock!
            float shockAp;
            if (obstacleHardness >= 0.95f)
            {
                float bypassFactor = Mathf.Clamp(0.85f + backingRigidity * 0.20f, 0.95f, 1.45f);
                shockAp = Mathf.Max(ceLoaded ? 16f : 0.65f, maxCompArmor * bypassFactor);
            }
            else
            {
                shockAp = ceLoaded
                    ? Mathf.Clamp(4f + impactSpeed * 1.4f, 4f, 18f)
                    : Mathf.Clamp(0.22f + impactSpeed * 0.05f, 0.22f, 0.65f);
            }

            // Use DamageDefOf.Blunt (hediffSkin=Bruise, hediffSolid=Crack) instead of DamageDefOf.Crush (whose vanilla hediffSkin is Cut!).
            // Route structural collision impact directly to the directional exterior hull/bumper/track component facing the obstacle so
            // wall collisions never randomly pierce into crew seats and inflict cut wounds; crew G-shock & blunt trauma are handled by ApplyCrewImpactShock!
            var dinfo = new DamageInfo(DamageDefOf.Blunt, selfDmg, shockAp, -1f, obstacle);

            VehicleComponentPosition impactSide = VehicleComponentPosition.Front;
            if (obstacle != null && obstacle.Spawned)
            {
                Vector2 vehPos;
                float headingDeg;
                if (VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out Vector2 vp, out float hDeg, out _))
                {
                    vehPos = vp;
                    headingDeg = hDeg;
                }
                else
                {
                    vehPos = new Vector2(vehicle.TrueCenter().x, vehicle.TrueCenter().z);
                    headingDeg = vehicle.FullRotation.AsAngle;
                }
                VehicleOBBCollision.ComputeObbAxes(headingDeg, out Vector2 vRight, out Vector2 vFwd);
                Vector3 obsPos3 = obstacle.DrawPos;
                Vector2 rel = new Vector2(obsPos3.x, obsPos3.z) - vehPos;
                float fwdDot = Vector2.Dot(rel, vFwd);
                float rightDot = Vector2.Dot(rel, vRight);
                if (Mathf.Abs(fwdDot) >= Mathf.Abs(rightDot) * 0.85f)
                {
                    impactSide = fwdDot >= 0f ? VehicleComponentPosition.Front : VehicleComponentPosition.Back;
                }
                else
                {
                    impactSide = rightDot >= 0f ? VehicleComponentPosition.Right : VehicleComponentPosition.Left;
                }
            }

            VehicleComponent primaryComp = PickImpactComponent(comps, impactSide);
            bool primaryIsDrivetrain = IsDrivetrainComponent(primaryComp);
            DamageInfo primaryDinfo = primaryIsDrivetrain
                ? new DamageInfo(dinfo.Def, dinfo.Amount * 0.35f, dinfo.ArmorPenetrationInt, dinfo.Angle, dinfo.Instigator)
                : dinfo;
            float dealtPrimary = 0f;
            if (primaryComp != null)
            {
                float beforeHp = primaryComp.Health;
                primaryComp.TakeDamage(vehicle, ref primaryDinfo, ignoreArmor: false);
                dealtPrimary = Mathf.Max(0f, beforeHp - primaryComp.Health);
                if (vehicle.Destroyed || !vehicle.Spawned)
                {
                    return;
                }
                DelegateRecalcHealth?.Invoke(vehicle.statHandler);
                vehicle.Notify_TookDamage();
            }

            // Fallback: if extreme modded armor still deflected a hard wall/rock impact to ~0, apply structural vibration directly
            if (obstacleHardness >= 0.95f && selfDmg >= 2.0f && dealtPrimary < selfDmg * 0.20f && primaryComp != null && primaryComp.Health > 0f && !vehicle.Destroyed && vehicle.Spawned)
            {
                float fallbackDmg = selfDmg * (primaryIsDrivetrain ? 0.22f : 0.65f);
                var fallbackDinfo = new DamageInfo(DamageDefOf.Blunt, fallbackDmg, shockAp, -1f, obstacle);
                primaryComp.TakeDamage(vehicle, ref fallbackDinfo, ignoreArmor: true);
                if (vehicle.Destroyed || !vehicle.Spawned)
                {
                    return;
                }
                DelegateRecalcHealth?.Invoke(vehicle.statHandler);
                vehicle.Notify_TookDamage();
            }

            // Secondary chassis-wide shock propagation (both active ramming & being hit):
            // Contact cell takes the primary highest damage above; remaining shock diffuses lightly across
            // the whole vehicle (external hull/tracks/wheels + mild drivetrain rattle on severe slams),
            // while protecting internal fuel/ammo racks and keeping drivetrain components operational.
            if (selfDmg >= 4.5f && comps != null && comps.Count > 1 && !vehicle.Destroyed && vehicle.Spawned)
            {
                float spreadBudget = Mathf.Clamp(selfDmg * 0.24f, 1.0f, 18f);
                float weightSum = 0f;
                for (int i = 0; i < comps.Count; i++)
                {
                    VehicleComponent c = comps[i];
                    if (c?.props == null || c.Health <= 1.5f) continue;
                    string k = c.props.key ?? "";
                    if (k.IndexOf("Fuel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        k.IndexOf("Ammo", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }
                    bool isExt = c.props.depth == VehicleComponent.VehiclePartDepth.External;
                    bool isDrivetrain = IsDrivetrainComponent(c);
                    if (!isExt)
                    {
                        if (isDrivetrain ? selfDmg < 32f : selfDmg < 26f) continue;
                    }
                    weightSum += isExt ? 1.0f : (isDrivetrain ? 0.10f : 0.20f);
                }

                if (weightSum > 0.01f)
                {
                    int spreadHits = 0;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        VehicleComponent c = comps[i];
                        if (c?.props == null || c.Health <= 1.5f) continue;
                        string k = c.props.key ?? "";
                        if (k.IndexOf("Fuel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            k.IndexOf("Ammo", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            continue;
                        }
                        bool isExt = c.props.depth == VehicleComponent.VehiclePartDepth.External;
                        bool isDrivetrain = IsDrivetrainComponent(c);
                        if (!isExt)
                        {
                            if (isDrivetrain ? selfDmg < 32f : selfDmg < 26f) continue;
                        }

                        float w = isExt ? 1.0f : (isDrivetrain ? 0.10f : 0.20f);
                        float chip = isDrivetrain
                            ? Mathf.Clamp(spreadBudget * (w / weightSum), 0.2f, 1.0f)
                            : Mathf.Clamp(spreadBudget * (w / weightSum), 0.5f, 5.5f);
                        if (c.Health - chip <= 1f) continue;
                        // Use SetHealth directly for secondary trace vibration so VF doesn't fire DamageTaken/PatherFailed 10x in 1 tick!
                        c.SetHealth(Mathf.Max(1f, c.Health - chip));
                        spreadHits++;
                    }
                    if (spreadHits > 0)
                    {
                        DelegateRecalcHealth?.Invoke(vehicle.statHandler);
                    }
                }
            }
        }

        private static bool IsDrivetrainComponent(VehicleComponent c)
        {
            if (c?.props == null) return false;
            string k = c.props.key ?? "";
            string lbl = c.props.label ?? "";
            return k.IndexOf("Engine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   k.IndexOf("Motor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   k.IndexOf("Transmission", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   k.IndexOf("Gearbox", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   lbl.IndexOf("engine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   lbl.IndexOf("motor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   lbl.IndexOf("transmission", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   lbl.IndexOf("gearbox", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static VehicleComponent PickImpactComponent(List<VehicleComponent> comps, VehicleComponentPosition side)
        {
            if (comps == null || comps.Count == 0) return null;

            VehicleComponent best = null;
            float bestScore = float.NegativeInfinity;
            for (int i = 0; i < comps.Count; i++)
            {
                VehicleComponent c = comps[i];
                if (c?.props == null || c.Health <= 0f) continue;

                string k = c.props.key ?? "";
                if (k.IndexOf("Fuel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    k.IndexOf("Ammo", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                bool isExt = c.props.depth == VehicleComponent.VehiclePartDepth.External;
                float score = isExt ? 35f : 2f;
                if (IsDrivetrainComponent(c))
                {
                    score -= 18f;
                }
                if (c.props.hitbox != null && c.props.hitbox.side == side)
                {
                    score += 20f;
                }
                else if (c.props.hitbox != null && c.props.hitbox.side == VehicleComponentPosition.Body)
                {
                    score += 6f;
                }

                // Prefer bumpers, armor plates, tracks, and wheels on impact faces
                if (side == VehicleComponentPosition.Front &&
                    (k.IndexOf("Front", StringComparison.OrdinalIgnoreCase) >= 0 || k.IndexOf("Bumper", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    score += 8f;
                }
                else if (side == VehicleComponentPosition.Back &&
                         (k.IndexOf("Rear", StringComparison.OrdinalIgnoreCase) >= 0 || k.IndexOf("Back", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    score += 8f;
                }
                else if ((side == VehicleComponentPosition.Left || side == VehicleComponentPosition.Right) &&
                         (k.IndexOf("Track", StringComparison.OrdinalIgnoreCase) >= 0 || k.IndexOf("Wheel", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    score += 7f;
                }

                // Small random tie-break so consecutive hits spread naturally across front armor + front wheels/tracks
                score += Rand.Range(0f, 3.5f);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = c;
                }
            }
            return best;
        }

        /// <summary>
        /// Applies gradual mechanical/overheat strain to Engine / Gearbox / Transmission components when continuously
        /// stalling at full torque against an unyielding wall or solid rock face.
        /// </summary>
        private static void ApplySustainedEngineStrain(VehiclePawn vehicle, Thing obstacle, float strainDmg)
        {
            strainDmg *= VehiclePhysicsEngine.GetBody(vehicle).Damage.hull;
            var comps = vehicle?.statHandler?.components;
            if (comps == null || comps.Count == 0 || strainDmg <= 0.1f)
            {
                return;
            }

            VehicleComponent engineComp = null;
            for (int i = 0; i < comps.Count; i++)
            {
                VehicleComponent c = comps[i];
                if (c?.props == null || c.Health <= 0f) continue;
                string k = c.props.key ?? "";
                string lbl = c.props.label ?? "";
                if (k.IndexOf("Engine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    k.IndexOf("Transmission", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    k.IndexOf("Gearbox", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    lbl.IndexOf("engine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    lbl.IndexOf("transmission", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    engineComp = c;
                    if (k.IndexOf("Engine", StringComparison.OrdinalIgnoreCase) >= 0) break;
                }
            }

            if (engineComp == null)
            {
                return;
            }

            if (engineComp.Health - strainDmg > 0.5f)
            {
                engineComp.SetHealth(engineComp.Health - strainDmg);
                DelegateRecalcHealth?.Invoke(vehicle.statHandler);
            }
            else
            {
                // Final breakdown blow triggers native VF breakdown/disable events cleanly once
                var dinfo = new DamageInfo(DamageDefOf.Blunt, strainDmg + 1f, 99f, -1f, obstacle);
                engineComp.TakeDamage(vehicle, ref dinfo, ignoreArmor: true);
                DelegateRecalcHealth?.Invoke(vehicle.statHandler);
                vehicle.Notify_TookDamage();
            }
        }

        /// <summary>
        /// Triggers restrained camera shake scaled strictly by impact impulse &amp; hull shock.
        /// Silent on minor bumps; very faint micro-vibration on sustained bulldozing; crisp controlled thump on heavy high-speed slams.
        /// </summary>
        public static void TriggerImpactCameraShake(VehiclePawn vehicle, float impulseScore, float selfDamage, bool isSustainedPush)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Map != Find.CurrentMap)
            {
                return;
            }
            if (Find.CameraDriver?.shaker == null || !Find.CameraDriver.CurrentViewRect.ExpandedBy(6).Contains(vehicle.Position))
            {
                return;
            }

            if (isSustainedPush)
            {
                // Sustained grinding should feel like a subtle rumble, never a violent screen jerk
                float sustainScore = impulseScore + selfDamage * 0.6f;
                if (sustainScore < 4.0f)
                {
                    return;
                }
                float sustainMag = Mathf.Clamp(Mathf.Sqrt((sustainScore - 3.0f) / 140f) * 0.14f, 0.015f, 0.065f);
                Find.CameraDriver.shaker.DoShake(sustainMag);
                return;
            }

            if (impulseScore < 10f)
            {
                return;
            }

            float shakeMag = Mathf.Clamp(Mathf.Sqrt((impulseScore - 8f) / 260f) * 0.34f, 0.025f, 0.42f);
            Find.CameraDriver.shaker.DoShake(shakeMag);
        }

        // ==================== CREW G-FORCE IMPACT SHOCK & MEDICAL MOD INTEGRATION ====================

        private static void EnsureCrewShockHediffsResolved()
        {
            if (crewHediffsResolved) return;
            crewHediffsResolved = true;

            hediffImpactShock = DefDatabase<HediffDef>.GetNamedSilentFail("SmoothVehicle_ImpactShock");

            // Auto-detect optional medical/injury mods' concussion & fracture hediffs without any hard dependency
            string[] concussionCandidates = { "Concussion", "MildConcussion", "SevereConcussion", "BrainConcussion", "MSE_Concussion" };
            for (int i = 0; i < concussionCandidates.Length; i++)
            {
                hediffOptionalConcussion = DefDatabase<HediffDef>.GetNamedSilentFail(concussionCandidates[i]);
                if (hediffOptionalConcussion != null) break;
            }

            string[] fractureCandidates = { "Fracture", "BoneFracture", "CrackedBone", "MSE_Fracture" };
            for (int i = 0; i < fractureCandidates.Length; i++)
            {
                hediffOptionalFracture = DefDatabase<HediffDef>.GetNamedSilentFail(fractureCandidates[i]);
                if (hediffOptionalFracture != null) break;
            }
        }

        /// <summary>
        /// Applies physically scaled deceleration / G-force shock to all seated crew &amp; passengers aboard a vehicle:
        /// - Light jolts (&lt; 2.2 G): absorbed by seats/harnesses (no effect).
        /// - Moderate shocks (2.2..4.8 G): non-injury SmoothVehicle_ImpactShock debuff (brief disorientation/daze).
        /// - Heavy crashes (4.8..7.5 G): severe shock, brief stun, minor blunt bruise on soft vehicles.
        /// - Extreme crashes (&gt;= 6.0 G): real blunt trauma + optional medical-mod concussion/fracture integration.
        /// </summary>
        public static void ApplyCrewImpactShock(VehiclePawn vehicle, float deltaVCellsPerSec, float hullSelfDmg, Thing obstacle)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Destroyed)
            {
                return;
            }

            float crewScale = VehiclePhysicsEngine.GetBody(vehicle).Damage.crew;
            if (crewScale <= 0f) return;
            var crew = vehicle.AllPawnsAboard;
            if (crew == null || crew.Count == 0)
            {
                return;
            }

            VehiclePhysicsProfile prof = VehiclePhysicsEngine.GetCachedProfile(vehicle);
            float massTon = Mathf.Max(0.25f, prof.EffectiveMassKg / 1000f);
            float armorNorm = GetNormalizedVehicleBluntArmor(vehicle, out _);

            // Heavier armored military vehicles with harnesses/helmets dampen G-load ~25-35% better than unarmored cars/bikes
            float cabinDamping = 1f / (1f + Mathf.Min(0.45f, armorNorm * 0.16f + (prof.DriveType == VehicleDriveType.Tracked ? 0.12f : 0f)));
            float gLoad = (Mathf.Max(0f, deltaVCellsPerSec) * 1.15f + (hullSelfDmg / Mathf.Sqrt(massTon)) * 0.14f) * cabinDamping;
            if (gLoad < 2.2f)
            {
                return;
            }

            EnsureCrewShockHediffsResolved();
            float shockSevDelta = Mathf.Clamp((gLoad - 2.0f) * 0.115f, 0.08f, 0.55f) * crewScale;

            for (int i = 0; i < crew.Count; i++)
            {
                Pawn p = crew[i];
                if (p == null || p.Dead || p.Destroyed || p.health == null) continue;

                // 1. Apply/stack non-injury Impact Shock hediff (dizziness / reduced sight & manipulation, recovers cleanly)
                if (hediffImpactShock != null)
                {
                    Hediff existing = p.health.hediffSet?.GetFirstHediffOfDef(hediffImpactShock);
                    if (existing != null)
                    {
                        existing.Severity = Mathf.Min(1.0f, existing.Severity + shockSevDelta * 0.85f);
                    }
                    else
                    {
                        Hediff h = HediffMaker.MakeHediff(hediffImpactShock, p);
                        h.Severity = Mathf.Min(1f, shockSevDelta);
                        p.health.AddHediff(h);
                    }
                }

                // 2. Brief disorientation stun on heavy crashes (gLoad >= 4.2 G)
                if (gLoad >= 4.2f && p.stances?.stunner != null)
                {
                    int stunTicks = Mathf.RoundToInt(Mathf.Clamp((gLoad - 3.6f) * 28f, 30f, 125f) * crewScale);
                    p.stances.stunner.StunFor(stunTicks, obstacle ?? vehicle, addBattleLog: false, showMote: false);
                }

                // 3. Real blunt trauma ONLY on severe high-G crashes (gLoad >= 5.2 G)
                if (gLoad >= 5.2f)
                {
                    float crewBlunt = Mathf.Clamp((gLoad - 4.8f) * 2.6f, 2f, 16f) * crewScale;
                    p.TakeDamage(new DamageInfo(DamageDefOf.Blunt, crewBlunt, 0.10f, -1f, obstacle ?? vehicle));
                }

                // 4. Automatic optional integration with medical mods (concussion / fracture) on extreme G crashes (>= 6.2 G)
                if (gLoad >= 6.2f)
                {
                    float extChance = Mathf.Clamp01((gLoad - 5.8f) * 0.16f * crewScale);
                    if (hediffOptionalConcussion != null && Rand.Chance(extChance))
                    {
                        BodyPartRecord brain = p.health.hediffSet?.GetBrain();
                        if (brain != null && !p.health.hediffSet.HasHediff(hediffOptionalConcussion, brain))
                        {
                            p.health.AddHediff(hediffOptionalConcussion, brain);
                        }
                    }
                    if (hediffOptionalFracture != null && gLoad >= 7.2f && Rand.Chance(extChance * 0.75f))
                    {
                        BodyPartRecord limb = p.health.hediffSet?.GetNotMissingParts()
                            ?.RandomElementByWeightWithFallback(bp => bp.depth == BodyPartDepth.Inside && bp.def.IsSolid(bp, p.health.hediffSet.hediffs) ? 1f : 0f, null);
                        if (limb != null)
                        {
                            p.health.AddHediff(hediffOptionalFracture, limb);
                        }
                    }
                }

                OnCrewImpactShock?.Invoke(p, vehicle, gLoad);
            }
        }
    }
}
