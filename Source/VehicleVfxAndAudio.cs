using System;
using System.Collections.Generic;
using System.Reflection;
using CH4AcKO3.ImmersionCore.Fx;
using CH4AcKO3.ImmersionCore.Vfx;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    /// <summary>
    /// Zero-GC, zero-hot-reflection visual effects and procedural/detail audio controller for vehicles:
    /// 1) Cannon / autocannon firing recoil impulse (hull velocity + suspension rock + broadside yaw) and muzzle blast ground dust.
    /// 2) Load-responsive diesel/petrol exhaust smoke + damaged-engine dark smoke &amp; sparks.
    /// 3) Surface &amp; weather spray VFX (snow plumes, mud clods, sand clouds, wet rain spray).
    /// 4) Dynamic pitch/volume modulation of each vehicle's active VF engine sustainers based on live EnginePowerOutput &amp; engine health.
    /// 5) Rate-limited material-aware detail one-shot audio (metal/wood/stone/flesh collisions, sustained bulldoze grind, water splashes, drift skid, damaged track clanks).
    /// </summary>
    internal static class VehicleVfxAndAudio
    {
        // Fast zero-reflection FieldRef into VF's VehicleSustainers
        private static readonly AccessTools.FieldRef<VehicleSustainers, List<Sustainer>> RefActiveSustainers =
            TryFieldRef<VehicleSustainers, List<Sustainer>>("activeSustainers");

        private static readonly Dictionary<ThingDef, float> ProjectileImpulseCache = new();
        private static readonly Dictionary<int, int> LastSfxTickByVehicle = new();
        private static readonly Dictionary<int, int> LastSkidSfxTickByVehicle = new();
        private static readonly Dictionary<int, int> LastSplashSfxTickByVehicle = new();
        private static readonly Dictionary<int, int> LastClankSfxTickByVehicle = new();
        private static readonly Dictionary<int, int> LastFireDustTickByVehicle = new();
        private static readonly Dictionary<int, int> LastExactMuzzleFlashTickByVehicle = new();

        private static bool soundsResolved;
        private static SoundDef sfxMetalHit;
        private static SoundDef sfxMetalBreak;
        private static SoundDef sfxMetalScrape;
        private static SoundDef sfxMetalClank;
        private static SoundDef sfxStoneHit;
        private static SoundDef sfxStoneBreak;
        private static SoundDef sfxWoodHit;
        private static SoundDef sfxWoodBreak;
        private static SoundDef sfxTreeChop;
        private static SoundDef sfxFleshBash;
        private static SoundDef sfxWaterSplash;
        private static SoundDef sfxWaterPlunge;
        private static SoundDef sfxDirtSkid;
        private static SoundDef sfxSnowSkid;
        private static SoundDef sfxGroundSkid;
        private static SoundDef sfxSparkSputter;

        private static AccessTools.FieldRef<TInst, TField> TryFieldRef<TInst, TField>(string fieldName)
        {
            try
            {
                return AccessTools.FieldRefAccess<TInst, TField>(fieldName);
            }
            catch
            {
                return null;
            }
        }

        private static SoundDef ResolveOneShot(params string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                SoundDef def = DefDatabase<SoundDef>.GetNamedSilentFail(names[i]);
                if (def != null && !def.sustain)
                {
                    return def;
                }
            }
            return null;
        }

        private static void EnsureSoundsResolved()
        {
            if (soundsResolved) return;
            soundsResolved = true;

            sfxMetalHit = ResolveOneShot("MeleeHit_Metal_Blunt", "Pawn_Melee_Punch_HitBuilding_Metal", "BulletImpact_Metal");
            sfxMetalBreak = ResolveOneShot("BuildingDestroyed_Metal_Medium", "BuildingDestroyed_Metal_Small") ?? sfxMetalHit;
            sfxMetalScrape = ResolveOneShot("MeleeHit_Metal_Sharp", "Metal_Drop", "BulletImpact_Metal") ?? sfxMetalHit;
            sfxMetalClank = ResolveOneShot("Metal_Drop", "HorseshoeImpact", "MeleeHit_Metal_Blunt") ?? sfxMetalHit;

            sfxStoneHit = ResolveOneShot("StoneImpact", "MeleeHit_Stone", "ChunkRock_Drop");
            sfxStoneBreak = ResolveOneShot("BuildingDestroyed_Stone_Medium", "BuildingDestroyed_Stone_Small") ?? sfxStoneHit;

            sfxWoodHit = ResolveOneShot("MeleeHit_Wood", "Pawn_Melee_Punch_HitBuilding_Wood", "Wood_Drop");
            sfxWoodBreak = ResolveOneShot("BuildingDestroyed_Wood_Medium", "BuildingDestroyed_Wood_Small") ?? sfxWoodHit;
            sfxTreeChop = ResolveOneShot("Harvest_Tree_Finish", "BuildingDestroyed_Wood_Medium") ?? sfxWoodHit;

            sfxFleshBash = ResolveOneShot("Pawn_Melee_BigBash_HitPawn", "MeleeHit_Unarmed", "BulletImpact_Flesh");

            sfxWaterSplash = ResolveOneShot("EmergeFromWater", "Foam_Impact", "Bridge_CollapseWater");
            sfxWaterPlunge = ResolveOneShot("Bridge_CollapseWater", "EmergeFromWater") ?? sfxWaterSplash;

            sfxGroundSkid = ResolveOneShot("BulletImpact_Ground", "Stone_Drop", "ChunkRock_Drop");
            sfxDirtSkid = ResolveOneShot("BulletImpact_Ground", "ChunkRock_Drop") ?? sfxGroundSkid;
            sfxSnowSkid = ResolveOneShot("Designate_ZoneAdd_RemoveSnow", "Foam_Impact", "BulletImpact_Ground") ?? sfxGroundSkid;

            sfxSparkSputter = ResolveOneShot("BulletImpact_Metal", "Metal_Drop") ?? sfxMetalClank;
        }

        private static void PlayOneShot(SoundDef def, Map map, Vector3 pos, float volume, float pitch)
        {
            if (def == null || def.sustain || map == null || map != Find.CurrentMap) return;
            IntVec3 cell = pos.ToIntVec3();
            if (!cell.InBounds(map)) return;
            SoundInfo info = SoundInfo.InMap(new TargetInfo(cell, map), MaintenanceType.None);
            info.volumeFactor = Mathf.Clamp(volume, 0.08f, 1.35f);
            info.pitchFactor = Mathf.Clamp(pitch, 0.45f, 1.65f);
            def.PlayOneShot(info);
        }

        // ==================== 1. TURRET FIRING RECOIL & MUZZLE BLAST DUST ====================

        /// <summary>
        /// Computes calibrated weapon recoil impulse (cached per projectile ThingDef, zero per-shot reflection)
        /// and applies both real hull momentum kick + suspension rock + directional muzzle blast ground dust.
        /// </summary>
        public static void OnTurretFired(VehicleTurret turret)
        {
            VehiclePawn vehicle = turret?.vehicle;
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null || !VehiclePhysicsEngine.SupportsPhysics(vehicle))
            {
                return;
            }

            VehiclePhysicsBody body = VehiclePhysicsEngine.EnsureInitialized(vehicle);
            VehiclePhysicsProfile p = VehiclePhysicsEngine.GetCachedProfile(vehicle);

            // Resolve exact horizontal world firing vector:
            // Prefer exact turret -> target vector when valid; fallback to turret.TurretRotation (which ALREADY includes attachedTo!).
            Vector2 fireDir = Vector2.zero;
            if (turret.targetInfo.IsValid)
            {
                Vector3 tLoc = turret.TurretLocation;
                Vector3 tgtPos = turret.targetInfo.HasThing && turret.targetInfo.Thing != null && !turret.targetInfo.Thing.Destroyed
                    ? turret.targetInfo.Thing.DrawPos
                    : turret.targetInfo.CenterVector3;
                Vector2 toTgt = new Vector2(tgtPos.x - tLoc.x, tgtPos.z - tLoc.z);
                if (toTgt.sqrMagnitude > 0.01f)
                {
                    fireDir = toTgt.normalized;
                }
            }
            if (fireDir.sqrMagnitude < 0.01f)
            {
                float rad = turret.TurretRotation * Mathf.Deg2Rad;
                fireDir = new Vector2(Mathf.Sin(rad), Mathf.Cos(rad));
            }
            Vector2 recoilDir = -fireDir;

            // Real physical momentum recoil from ammo caliber & muzzle velocity divided by true vehicle mass!
            float impulseRating = EstimateTurretRecoilImpulse(turret);
            float massTon = Mathf.Max(0.35f, p.EffectiveMassKg / 1000f);

            // 1) Hydraulic suspension recoil & smooth rebound (calibrated with real caliber^2.35 momentum / vehicle mass + mount stiction deadzone):
            //    - 7.62mm / 12.7mm MG on 15-50t tank/IFV -> below suspension stiction deadzone (ZERO hull rock!)
            //    - 12.7mm / 14.5mm HMG on 1.5t technical/jeep -> subtle micro-jitter (~0.10..0.22 c/s)
            //    - 30mm autocannon on 18t IFV -> crisp rhythmic punch (~0.30..0.55 c/s)
            //    - 105-125mm MBT main gun -> weighty realistic rock-back (~1.5..2.3 c/s, ~0.10..0.15 cell kick)
            //    - 152mm SPH howitzer -> heavy suspension rock-back (~2.4..3.1 c/s)
            float suspMult = Mathf.Lerp(1.32f, 1.0f, p.SuspensionHealth);
            float massScaleSusp = Mathf.Pow(massTon / 25f, 0.78f);
            float springVel = (impulseRating * 0.42f) / Mathf.Max(0.18f, massScaleSusp) * suspMult;
            // Mechanical turret-mount / suspension static stiction deadzone: tiny MG rounds never rock heavy armored hulls!
            if (springVel < 0.085f)
            {
                springVel = 0f;
            }
            else
            {
                springVel = Mathf.Clamp(springVel, 0f, 3.3f);
            }
            int throttleDip = springVel >= 0.95f ? Mathf.RoundToInt(Mathf.Clamp(springVel * 2.4f, 3f, 9f)) : 0;
            if (springVel > 0f)
            {
                VehiclePhysicsEngine.ApplyDirectRecoilImpulse(vehicle, recoilDir, springVel, throttleDip);
            }

            // 2) Real rigid-body recoil impulse with Static Friction vs Kinetic Sliding:
            //    - Parked with brakes / driving normally with grip: static tire/track friction holds the chassis in place
            //      (only suspension rocks & rebounds!) unless extreme gun-to-weight recoil or slick ice/mud breaks static grip.
            //    - Already sliding / drifting (or once static grip breaks): full kinetic momentum Δv = Impulse / Mass
            //      deflects the vehicle's true world trajectory & yaw rate!
            float massScaleDv = Mathf.Pow(massTon / 20f, 0.95f);
            float rawDv = (impulseRating * 0.16f) / Mathf.Max(0.12f, massScaleDv);
            if (SmoothVehicleMod.Settings.enableSuspensionRecoil && springVel > 0f && rawDv >= 0.05f && !body.BoggedInDeepWater)
            {
                TerrainPhysicsSample surf = VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, body.Pos, p.DriveType);
                float grip = Mathf.Clamp(surf.LateralGripMult, 0.25f, 1.25f);
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 right, out Vector2 forward);

                float rawFwd = Vector2.Dot(recoilDir, forward) * rawDv;
                float rawLat = Vector2.Dot(recoilDir, right) * rawDv;
                bool isTracked = p.DriveType == VehicleDriveType.Tracked;
                bool isAlreadySliding = body.DriftPhase != ArrivalDriftPhase.None || Mathf.Abs(body.LateralSpeed) >= 0.65f;
                bool isParked = !body.HasActiveOrder && Mathf.Abs(body.ForwardSpeed) < 0.25f && !isAlreadySliding;

                float appliedFwd = 0f;
                float appliedLat = 0f;

                if (isAlreadySliding)
                {
                    // Static traction is already broken -> kinetic sliding regime: recoil genuinely deflects the sliding trajectory!
                    appliedFwd = Mathf.Clamp(rawFwd * 1.05f, -2.4f, 2.4f);
                    appliedLat = Mathf.Clamp(rawLat * 0.95f, -2.4f, 2.4f);
                }
                else if (isParked)
                {
                    // Parking brakes + static ground friction hold the hull unless recoil exceeds static grip (e.g. heavy 152mm or slick ice)
                    float staticBrakeFwd = (isTracked ? 0.95f : 0.78f) * grip;
                    float staticGripLat = (isTracked ? 1.15f : 0.95f) * grip;
                    if (Mathf.Abs(rawFwd) > staticBrakeFwd)
                    {
                        appliedFwd = Mathf.Sign(rawFwd) * Mathf.Clamp(Mathf.Abs(rawFwd) - staticBrakeFwd, 0f, 1.6f);
                    }
                    if (Mathf.Abs(rawLat) > staticGripLat)
                    {
                        appliedLat = Mathf.Sign(rawLat) * Mathf.Clamp(Mathf.Abs(rawLat) - staticGripLat, 0f, 1.4f);
                    }
                }
                else
                {
                    // Rolling normally with full grip: wheels/tracks roll freely along longitudinal axis (subtle speed check),
                    // while static lateral grip holds the heading straight unless extreme broadside recoil breaks traction!
                    appliedFwd = Mathf.Clamp(rawFwd * 0.45f, -1.2f, 1.2f);
                    float staticGripLat = (isTracked ? 1.10f : 0.90f) * grip;
                    if (Mathf.Abs(rawLat) > staticGripLat)
                    {
                        appliedLat = Mathf.Sign(rawLat) * Mathf.Clamp(Mathf.Abs(rawLat) - staticGripLat, 0f, 1.6f);
                    }
                }

                float appliedMag = Mathf.Sqrt(appliedFwd * appliedFwd + appliedLat * appliedLat);
                if (appliedMag >= 0.03f)
                {
                    body.ForwardSpeed += appliedFwd;
                    body.LateralSpeed += appliedLat;
                    body.Velocity = forward * body.ForwardSpeed + right * body.LateralSpeed;

                    // Broadside firing while sliding (or breaking lateral grip) imparts real yaw torque
                    float broadside = Mathf.Abs(Vector2.Dot(fireDir, right));
                    if (broadside > 0.30f && (isAlreadySliding || Mathf.Abs(appliedLat) > 0.05f))
                    {
                        float yawSign = Vector2.Dot(fireDir, right) >= 0f ? -1f : 1f;
                        float yawScale = isAlreadySliding ? 20f : 13f;
                        body.YawRateDeg += yawSign * Mathf.Clamp(appliedMag * yawScale * broadside, 1.2f, 18f);
                    }

                    if (isParked && appliedMag >= 0.06f)
                    {
                        body.BrakingToHalt = true;
                    }
                }
            }

            // 3) Muzzle blast gunsmoke + asymmetric recoil-side hull ground dust (wind-driven!)
            SpawnMuzzleBlastDust(vehicle, body, turret, p, fireDir, impulseRating);
        }

        private static float EstimateTurretRecoilImpulse(VehicleTurret turret)
        {
            if (turret?.def == null) return 0.5f;

            ThingDef projDef = turret.ProjectileDef;
            ThingDef ammoDef = turret.loadedAmmo;
            ThingDef cacheKey = projDef ?? ammoDef;
            float baseImpulse = 0f;

            if (cacheKey != null)
            {
                if (!ProjectileImpulseCache.TryGetValue(cacheKey, out baseImpulse))
                {
                    baseImpulse = ComputeCaliberMomentumImpulseUncached(projDef, ammoDef, turret.def);
                    ProjectileImpulseCache[cacheKey] = baseImpulse;
                }
            }
            else
            {
                // Even if ProjectileDef & loadedAmmo are null, check turretDef name for caliber or MG keywords
                // BEFORE falling back to reloadTimer (an MG belt reloadTimer of 4-6s is NOT a cannon!).
                baseImpulse = ComputeCaliberMomentumImpulseUncached(null, null, turret.def);
            }

            // Rapid burst autocannons & MGs have damped per-round impulse vs single-shot heavy cannons
            FireMode fm = turret.CurrentFireMode;
            if (fm != null && fm.shotsPerBurst.max > 1 && fm.ticksBetweenShots <= 10)
            {
                baseImpulse *= 0.72f;
            }

            return Mathf.Clamp(baseImpulse, 0.004f, 10.5f);
        }

        private static float ComputeCaliberMomentumImpulseUncached(ThingDef projDef, ThingDef ammoDef, VehicleTurretDef turretDef)
        {
            string ammoText = ((projDef?.defName ?? "") + " " + (ammoDef?.defName ?? "") + " " +
                               (projDef?.label ?? "") + " " + (ammoDef?.label ?? "")).ToLowerInvariant();
            string turretText = ((turretDef?.defName ?? "") + " " + (turretDef?.label ?? "")).ToLowerInvariant();
            string combinedText = ammoText + " " + turretText;

            // Recoilless / guided missiles / rockets vent exhaust rearward -> minimal recoil impulse!
            bool isRecoillessOrMissile =
                combinedText.Contains("missile") ||
                combinedText.Contains("atgm") ||
                combinedText.Contains("rocket") ||
                combinedText.Contains("rpg") ||
                combinedText.Contains("atgm_tow") ||
                combinedText.Contains("tow_") ||
                combinedText.Contains("_tow") ||
                combinedText.Contains("bgm-71") ||
                combinedText.Contains("bgm71") ||
                combinedText.Contains("kornet") ||
                combinedText.Contains("javelin") ||
                combinedText.Contains("recoilless");

            // Parse caliber from actual projectile/ammo FIRST so a coax MG named "T90M_125mm_Coax" never inherits 125mm!
            float caliberMm = ParseCaliberMm(ammoText);
            if (caliberMm <= 0f)
            {
                caliberMm = ParseCaliberMm(turretText);
            }
            float speed = projDef?.projectile != null ? Mathf.Max(15f, projDef.projectile.speed) : 85f;
            float velFactor = Mathf.Clamp(speed / 105f, 0.45f, 1.45f);

            if (caliberMm > 0f)
            {
                // Realistic projectile momentum scaling (~caliber^2.35, normalized to 80mm = 2.8 units):
                // -   5.56mm -> 0.005   -   7.62mm -> 0.011   -  12.7mm -> 0.036   -  14.5mm -> 0.050
                // -  20mm    -> 0.11    -  30mm    -> 0.28    -  37mm   -> 0.46    -  57mm   -> 1.26
                // -  75mm    -> 2.40    -  88mm    -> 3.50    - 105mm   -> 5.30    - 120mm   -> 7.25
                // - 125mm    -> 7.95    - 152mm    -> 10.5
                float raw = 2.8f * Mathf.Pow(caliberMm / 80f, 2.35f) * velFactor;
                if (isRecoillessOrMissile)
                {
                    raw *= 0.20f;
                }
                return Mathf.Clamp(raw, 0.004f, 10.5f);
            }

            // Small-arms / support MG keyword detection when no caliber number appears in defName/label
            bool isSmallArmsMg =
                combinedText.Contains("machinegun") ||
                combinedText.Contains("machine_gun") ||
                combinedText.Contains("coax") ||
                combinedText.Contains("support") ||
                combinedText.Contains("besa") ||
                combinedText.Contains("browning") ||
                combinedText.Contains("pkt") ||
                combinedText.Contains("pkm") ||
                combinedText.Contains("m240") ||
                combinedText.Contains("mg34") ||
                combinedText.Contains("mg42") ||
                combinedText.Contains("mg3") ||
                combinedText.Contains("_mg") ||
                combinedText.Contains("mg_") ||
                combinedText.Contains("lmg") ||
                combinedText.Contains("mmg") ||
                combinedText.Contains("hmg") ||
                combinedText.Contains("minigun") ||
                combinedText.Contains("rifle") ||
                combinedText.Contains("smg") ||
                combinedText.Contains("pistol");
            if (isSmallArmsMg)
            {
                bool isHeavyMg = combinedText.Contains("hmg") || combinedText.Contains("heavy") || combinedText.Contains("dshk") || combinedText.Contains("m2hb") || combinedText.Contains("nsvt") || combinedText.Contains("kord") || combinedText.Contains("kpvt");
                return isHeavyMg ? 0.042f : 0.011f;
            }

            // Fallback when caliber is not stated in defName/label: estimate from damage, blast radius & CE penetration
            if (projDef?.projectile == null)
            {
                return turretDef != null
                    ? Mathf.Clamp(turretDef.chargePerAmmoCount * 0.30f + turretDef.reloadTimer * 0.06f, 0.02f, 2.2f)
                    : 0.25f;
            }
            float dmg = projDef.projectile.GetDamageAmount((Thing)null);
            float expRad = projDef.projectile.explosionRadius;
            bool looksLikeSmallArms = dmg <= 26f && expRad < 0.4f;
            float cePenBonus = 0f;
            if (!looksLikeSmallArms)
            {
                try
                {
                    FieldInfo fPen = projDef.projectile.GetType().GetField("armorPenetrationSharp");
                    if (fPen != null && fPen.GetValue(projDef.projectile) is float sharpPen && sharpPen > 0f)
                    {
                        cePenBonus = Mathf.Sqrt(sharpPen) * 0.14f;
                    }
                }
                catch { }
            }

            float dmgTerm = looksLikeSmallArms
                ? dmg * 0.00065f
                : Mathf.Pow(Mathf.Max(1f, dmg), 0.65f) * 0.12f;
            float blastTerm = expRad > 0.4f ? Mathf.Clamp(expRad * 0.52f, 0f, 3.6f) : 0f;
            float fallback = (dmgTerm + blastTerm + cePenBonus) * velFactor;
            if (isRecoillessOrMissile)
            {
                fallback *= 0.20f;
            }
            return Mathf.Clamp(fallback, 0.006f, 9.5f);
        }

        internal static float ParseCaliberMm(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0f;
            s = s.ToLowerInvariant();

            int len = s.Length;

            // PASS 1 (Highest priority): "<bore>x<case>" cartridge notation (e.g. "75x350mmR" -> 75mm, "7.92x57mm" -> 7.92mm, "30x165mm" -> 30mm).
            // Use case length to disambiguate decimal-less CE tank shells ("762x385", "762x539" -> 76.2mm) from small arms ("762x54", "556x45", "75x54", "57x28").
            float bestBore = 0f;
            for (int i = 0; i < len; i++)
            {
                if (s[i] < '0' || s[i] > '9') continue;
                int start = i;
                bool hasDot = false;
                while (i < len && ((s[i] >= '0' && s[i] <= '9') || (!hasDot && s[i] == '.')))
                {
                    if (s[i] == '.') hasDot = true;
                    i++;
                }
                bool isCartridgeX = i + 1 < len && s[i] == 'x' && s[i + 1] >= '0' && s[i + 1] <= '9';
                if (!isCartridgeX) continue;

                string numStr = s.Substring(start, i - start);
                if (!float.TryParse(numStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float val))
                {
                    continue;
                }

                int caseStart = i + 1;
                int caseEnd = caseStart;
                bool caseDot = false;
                while (caseEnd < len && ((s[caseEnd] >= '0' && s[caseEnd] <= '9') || (!caseDot && s[caseEnd] == '.')))
                {
                    if (s[caseEnd] == '.') caseDot = true;
                    caseEnd++;
                }
                float caseLen = 0f;
                if (caseEnd > caseStart)
                {
                    float.TryParse(s.Substring(caseStart, caseEnd - caseStart), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out caseLen);
                }

                if (!hasDot && val >= 400f && val <= 999f)
                {
                    val *= caseLen >= 150f ? 0.1f : 0.01f;
                }
                else if (!hasDot && (val == 127f || val == 145f) && caseLen < 250f)
                {
                    val *= 0.1f;
                }
                else if (!hasDot && val >= 50f && val <= 89f && caseLen > 0f && caseLen < 80f)
                {
                    val *= 0.1f;
                }

                if (val >= 4f && val <= 460f && val > bestBore)
                {
                    bestBore = val;
                }
            }
            if (bestBore > 0f)
            {
                return bestBore;
            }

            // Common named cartridges without explicit "<bore>x<case>" notation
            if (s.Contains("50bmg") || s.Contains("50cal")) return 12.7f;
            if (s.Contains("8mmmauser")) return 7.92f;
            if (s.Contains("303british") || s.Contains(".303") || s.Contains("_303")) return 7.70f;
            if (s.Contains("308win") || s.Contains("3006") || s.Contains("30-06") || s.Contains("30carbine") || s.Contains("30cal")) return 7.62f;
            if (s.Contains("223rem")) return 5.56f;
            if (s.Contains("9mm") || s.Contains("45acp")) return 9.0f;
            if (s.Contains("12gauge")) return 18.5f;

            // PASS 2: Standalone "<number>mm" (ignoring any "<case>mm" immediately preceded by 'x')
            float bestMm = 0f;
            for (int i = 0; i < len; i++)
            {
                if (s[i] < '0' || s[i] > '9') continue;
                int start = i;
                if (start > 0 && s[start - 1] == 'x') continue;
                bool hasDot = false;
                while (i < len && ((s[i] >= '0' && s[i] <= '9') || (!hasDot && s[i] == '.')))
                {
                    if (s[i] == '.') hasDot = true;
                    i++;
                }
                bool isMm = i + 1 < len && s[i] == 'm' && s[i + 1] == 'm';
                if (!isMm) continue;

                string numStr = s.Substring(start, i - start);
                if (!float.TryParse(numStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float val))
                {
                    continue;
                }
                if (val >= 4f && val <= 460f && val > bestMm)
                {
                    bestMm = val;
                }
            }
            return bestMm;
        }

        public static Vector2 GetVisualMuzzleTip(
            VehicleTurret turret,
            out Vector2 pivot2,
            out Vector2 fireDir,
            out float barrelLen)
        {
            if (turret == null)
            {
                pivot2 = Vector2.zero;
                fireDir = Vector2.up;
                barrelLen = 0f;
                return Vector2.zero;
            }
            float rad = turret.TurretRotation * Mathf.Deg2Rad;
            fireDir = new Vector2(Mathf.Sin(rad), Mathf.Cos(rad));
            VehiclePhysicsProfile p = turret.vehicle != null
                ? VehiclePhysicsEngine.GetCachedProfile(turret.vehicle)
                : default;
            float imp = EstimateTurretRecoilImpulse(turret);
            return ComputeVisualMuzzleTipCore(turret, p, fireDir, imp, null, out pivot2, out barrelLen);
        }

        private static Vector2 ComputeVisualMuzzleTip(
            VehicleTurret turret,
            VehiclePhysicsProfile p,
            Vector2 fireDir,
            float impulseRating,
            Vector3? vfExactLoc = null)
        {
            return ComputeVisualMuzzleTipCore(turret, p, fireDir, impulseRating, vfExactLoc, out _, out _);
        }

        private static Vector2 ComputeVisualMuzzleTipCore(
            VehicleTurret turret,
            VehiclePhysicsProfile p,
            Vector2 fireDir,
            float impulseRating,
            Vector3? vfExactLoc,
            out Vector2 pivot2,
            out float barrelLen)
        {
            Vector3 pivot3 = turret.TurretLocation;
            pivot2 = new Vector2(pivot3.x, pivot3.z);

            float maxBarrelVisualRadius = 0f;
            if (turret.def?.graphicData != null && turret.def.graphicData.drawSize.y > 0.5f)
            {
                maxBarrelVisualRadius = Mathf.Max(maxBarrelVisualRadius, turret.def.graphicData.drawSize.y * 0.50f);
            }
            if (turret.def?.graphics != null)
            {
                for (int i = 0; i < turret.def.graphics.Count; i++)
                {
                    var gd = turret.def.graphics[i];
                    if (gd?.graphicData != null && gd.graphicData.drawSize.y > 0.5f)
                    {
                        maxBarrelVisualRadius = Mathf.Max(maxBarrelVisualRadius, gd.graphicData.drawSize.y * 0.50f);
                    }
                }
            }

            // Look for first non-casing muzzle mote offset (some defs like Cromwell put absolute pivot-to-muzzle offset here!).
            Vector3 nonCasingMoteOff = Vector3.zero;
            bool hasNonCasingMoteOff = false;
            var motes = turret.def?.motes;
            if (motes != null)
            {
                for (int i = 0; i < motes.Count; i++)
                {
                    var mp = motes[i];
                    if (mp == null || mp.offset.sqrMagnitude <= 0.0001f) continue;
                    string dn = mp.moteDef?.defName;
                    if (dn != null &&
                        (dn.IndexOf("Casing", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         dn.IndexOf("Brass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         dn.IndexOf("Eject", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        continue;
                    }
                    nonCasingMoteOff = mp.offset;
                    hasNonCasingMoteOff = true;
                    break;
                }
            }

            Vector2 muzzle2;
            if (hasNonCasingMoteOff && Mathf.Abs(nonCasingMoteOff.z) >= 0.85f)
            {
                // Absolute pivot-to-muzzle offset (e.g. RT_Cromwell_Turret offset=(0,0,3)): do NOT double-add projectileOffset!
                barrelLen = Mathf.Max(0.35f, nonCasingMoteOff.z);
                Vector3 rotMoteOff = new Vector3(nonCasingMoteOff.x, 0f, nonCasingMoteOff.z).RotatedBy(turret.TurretRotation);
                muzzle2 = pivot2 + new Vector2(rotMoteOff.x, rotMoteOff.z);
            }
            else
            {
                barrelLen = 0f;
                if (turret.def != null && turret.def.projectileOffset > 0.05f)
                {
                    barrelLen = turret.def.projectileOffset;
                }
                else if (vfExactLoc.HasValue)
                {
                    float projected = Vector2.Dot(new Vector2(vfExactLoc.Value.x, vfExactLoc.Value.z) - pivot2, fireDir);
                    if (projected > 0.15f)
                    {
                        barrelLen = Mathf.Clamp(projected, 0.35f, 4.2f);
                    }
                }
                if (barrelLen <= 0.05f)
                {
                    float halfL = p.HalfLength > 0.2f ? p.HalfLength : 1.5f;
                    barrelLen = Mathf.Clamp(halfL * 0.85f + impulseRating * 0.16f, 1.1f, 3.4f);
                }
                if (maxBarrelVisualRadius > 0.6f && barrelLen > maxBarrelVisualRadius)
                {
                    barrelLen = maxBarrelVisualRadius;
                }

                muzzle2 = pivot2 + fireDir * barrelLen;
                if (hasNonCasingMoteOff)
                {
                    Vector3 rotMoteOff = new Vector3(nonCasingMoteOff.x, 0f, nonCasingMoteOff.z).RotatedBy(turret.TurretRotation);
                    muzzle2 += new Vector2(rotMoteOff.x, rotMoteOff.z);
                }
            }

            var shiftList = turret.def?.projectileShifting;
            if (shiftList != null && shiftList.Count > 0)
            {
                Vector2 right = new Vector2(fireDir.y, -fireDir.x);
                if (vfExactLoc.HasValue)
                {
                    float maxShift = 0f;
                    for (int i = 0; i < shiftList.Count; i++)
                    {
                        float absShift = Mathf.Abs(shiftList[i]);
                        if (absShift > maxShift) maxShift = absShift;
                    }
                    maxShift = Mathf.Min(maxShift, 1.25f);
                    if (maxShift > 0.001f)
                    {
                        float lat = Mathf.Clamp(
                            Vector2.Dot(new Vector2(vfExactLoc.Value.x, vfExactLoc.Value.z) - pivot2, right),
                            -maxShift, maxShift);
                        muzzle2 += right * lat;
                    }
                }
                else if (shiftList.Count == 1 && Mathf.Abs(shiftList[0]) > 0.001f)
                {
                    muzzle2 += right * Mathf.Clamp(shiftList[0], -1.25f, 1.25f);
                }
            }
            return muzzle2;
        }

        private static void SpawnMuzzleBlastDust(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehicleTurret turret,
            VehiclePhysicsProfile p,
            Vector2 fireDir,
            float impulseRating)
        {
            Map map = vehicle.Map;
            if (map == null || !SmoothVehicleMod.Settings.enableWindDustAndExhaust) return;

            Vector3 turretLoc = turret.TurretLocation;
            Vector2 muzzle2 = ComputeVisualMuzzleTip(turret, p, fireDir, impulseRating, null);
            Vector3 muzzle3 = new Vector3(muzzle2.x, Altitudes.AltitudeFor(AltitudeLayer.MoteOverhead), muzzle2.y);

            if (!muzzle3.ToIntVec3().InBounds(map)) return;

            // Muzzle flash itself is emitted at VF's exact barrel tip in InitTurretMotes_Prefix (or FireTurret_Postfix fallback).
            // Rifle-caliber MGs (5.56 / 7.62 / 7.92 / .303 -> impulse <= 0.018) produce ZERO recoil dust;
            // Heavy MGs & small-caliber autocannons (12.7mm / 14.5mm / 20mm+ -> impulse >= 0.028) produce subtle, light dust!
            if (impulseRating < 0.028f) return;

            // Rate-limit firing ground dust per vehicle so rapid-fire HMGs/autocannons don't stack overlapping clouds on every round
            int curTick = Find.TickManager?.TicksGame ?? 0;
            int minDustGap = impulseRating >= 1.5f ? 8 : (impulseRating >= 0.25f ? 18 : 26);
            if (LastFireDustTickByVehicle.TryGetValue(vehicle.thingIDNumber, out int lastDustTick) &&
                curTick >= lastDustTick &&
                curTick - lastDustTick < minDustGap)
            {
                return;
            }
            LastFireDustTickByVehicle[vehicle.thingIDNumber] = curTick;

            Vector2 hullCenter = body != null && body.Initialized
                ? body.Pos
                : new Vector2(turretLoc.x, turretLoc.z);
            float hullHead = body != null && body.Initialized
                ? body.HeadingDeg
                : vehicle.FullRotation.AsAngle;
            VehicleOBBCollision.ComputeObbAxes(hullHead, out Vector2 hullRight, out Vector2 hullFwd);

            Vector2 recoilDir = -fireDir;
            Vector2 side = new Vector2(fireDir.y, -fireDir.x);

            // Compute exact distance from hull center to the opposite (recoil-side) edge of the vehicle OBB
            float projFwd = Mathf.Abs(Vector2.Dot(recoilDir, hullFwd));
            float projRight = Mathf.Abs(Vector2.Dot(recoilDir, hullRight));
            float oppEdgeDist = projFwd * p.HalfLength + projRight * p.HalfWidth;
            float oppEdgeHalfSpan = projFwd * p.HalfWidth + projRight * p.HalfLength;

            Vector2 recoilEdgeCenter = hullCenter + recoilDir * (oppEdgeDist * 0.88f);
            TerrainPhysicsSample surf = VehicleEnvironmentPhysics.SampleTerrainPhysics(map, recoilEdgeCenter, p.DriveType);
            bool isSmallCaliber = impulseRating < 0.28f;
            float mainSize = isSmallCaliber
                ? Mathf.Clamp(0.42f + Mathf.Pow(impulseRating, 0.55f) * 0.72f, 0.44f, 0.82f)
                : Mathf.Clamp(0.80f + Mathf.Pow(impulseRating, 0.72f) * 0.42f, 0.85f, 2.8f);

            // Forward propellant gunsmoke puff right at the muzzle (crisp medium puff, still clearly subordinate to recoil-side dust)
            VfxPrimitives.EmitThermalSmoke(
                map, muzzle2, fireDir * (isSmallCaliber ? 1.20f : (1.65f + Mathf.Min(impulseRating, 6f) * 0.28f)),
                startSize: mainSize * 0.44f, spreadMult: isSmallCaliber ? 2.05f : 2.40f,
                lifeSec: isSmallCaliber ? 0.90f : 1.40f,
                peakAlpha: isSmallCaliber ? 0.20f : 0.34f,
                palette: VfxPalette.ExhaustIdle, buoyancy: 0.15f, windSensitivity: 1.22f, dragRate: 2.1f,
                emitterId: vehicle.thingIDNumber);

            // Declarative FxScript hot gun-barrel thermal plume & cold-weather condensation steam
            if (body != null && impulseRating >= 0.25f)
            {
                int barrelAnchorId = unchecked(vehicle.thingIDNumber * 397 ^ (turret.key?.GetHashCode() ?? 17) ^ 0x5B21);
                body.LastHotBarrelTurret = turret;
                body.LastHotBarrelAnchorId = barrelAnchorId;
                FxScript.UpdateAnchor(barrelAnchorId, map, muzzle2, turret.TurretRotation);
                FxScript.Play("core.hot_barrel_cold_steam", map, muzzle2, new FxPlayArgs
                {
                    FollowTarget = vehicle,
                    AnchorId = barrelAnchorId,
                    DedupKey = barrelAnchorId,
                    EmitterId = vehicle.thingIDNumber,
                    IntensityScale = Mathf.Clamp(0.55f + impulseRating * 0.14f, 0.55f, 1.25f),
                    SizeScale = Mathf.Clamp(0.75f + impulseRating * 0.08f, 0.75f, 1.35f)
                });
            }

            // Heavy cannon blast shockwave physically blasts nearby GPU dust/smoke AND RimWorld GasGrid smoke outward!
            if (impulseRating >= 1.2f)
            {
                float blastRad = Mathf.Clamp(2.8f + Mathf.Pow(impulseRating, 0.45f) * 1.35f, 3.0f, 6.2f);
                float blastStr = Mathf.Clamp(3.5f + impulseRating * 1.4f, 4.0f, 16.0f);
                FxScript.Create(map, muzzle2, emitterId: vehicle.thingIDNumber)
                  .RadialBlast(blastRad, blastStr, 0.24f, disperseGas: true);
            }

            // Keep WeatherAtmosphere ready for terrain dust palette lookup below
            WeatherAtmosphere atmo = VfxPrimitives.SampleAtmosphere(map);
            Vector2 muzzleWaterSample = muzzle2 + fireDir * 0.85f;
            TerrainPhysicsSample muzzleSurf = VehicleEnvironmentPhysics.SampleTerrainPhysics(map, muzzleWaterSample, p.DriveType);
            if (muzzleSurf.IsWater && impulseRating >= 0.10f)
            {
                float blastEnd = Mathf.Clamp(2.4f + mainSize * 1.95f, 2.6f, 8.2f);
                float blastAlpha = Mathf.Clamp(0.18f + impulseRating * 0.022f, 0.18f, 0.31f);
                VehicleDustPlumeRenderer.EmitWaterRipple(
                    map, muzzleWaterSample, fireDir * 0.25f,
                    startSize: Mathf.Clamp(0.55f + mainSize * 0.32f, 0.65f, 1.8f),
                    endSize: blastEnd,
                    lifeSec: Mathf.Clamp(1.85f + impulseRating * 0.14f, 1.85f, 2.90f),
                    peakAlpha: blastAlpha,
                    delaySec: 0.02f);
                if (impulseRating >= 1.2f)
                {
                    VehicleDustPlumeRenderer.EmitWaterRipple(
                        map, muzzleWaterSample, fireDir * 0.18f,
                        startSize: Mathf.Clamp(0.45f + mainSize * 0.24f, 0.55f, 1.4f),
                        endSize: blastEnd * 0.80f,
                        lifeSec: Mathf.Clamp(1.65f + impulseRating * 0.12f, 1.65f, 2.55f),
                        peakAlpha: blastAlpha * 0.72f,
                        delaySec: 0.20f);
                }
                FleckMaker.WaterSplash(new Vector3(muzzleWaterSample.x, 0f, muzzleWaterSample.y), map, Mathf.Clamp(mainSize * 1.05f, 1.0f, 3.0f), 2.8f);
            }

            // Vehicle standing/wading in water: hull recoil rocks the water surface with subtle concentric shockwave ripples!
            TerrainPhysicsSample hullSurf = VehicleEnvironmentPhysics.SampleTerrainPhysics(map, hullCenter, p.DriveType);
            if (surf.IsWater || hullSurf.IsWater)
            {
                if (impulseRating >= 0.12f)
                {
                    float hullSpan = Mathf.Max(p.HalfWidth, p.HalfLength) * 2f;
                    Vector2 rippleOrigin = hullSurf.IsWater ? hullCenter : recoilEdgeCenter;
                    float recoilEnd = Mathf.Clamp(hullSpan * 1.50f + mainSize * 1.65f, 3.4f, 9.2f);
                    float recoilAlpha = Mathf.Clamp(0.19f + impulseRating * 0.020f, 0.19f, 0.32f);
                    VehicleDustPlumeRenderer.EmitWaterRipple(
                        map, rippleOrigin, recoilDir * 0.16f,
                        startSize: Mathf.Clamp(hullSpan * 0.78f, 1.2f, 3.8f),
                        endSize: recoilEnd,
                        lifeSec: Mathf.Clamp(2.05f + impulseRating * 0.14f, 2.05f, 3.10f),
                        peakAlpha: recoilAlpha);
                    if (impulseRating >= 0.90f)
                    {
                        VehicleDustPlumeRenderer.EmitWaterRipple(
                            map, recoilEdgeCenter, recoilDir * 0.24f,
                            startSize: Mathf.Clamp(hullSpan * 0.60f, 1.0f, 2.9f),
                            endSize: recoilEnd * 0.82f,
                            lifeSec: Mathf.Clamp(1.85f + impulseRating * 0.12f, 1.85f, 2.75f),
                            peakAlpha: recoilAlpha * 0.72f,
                            delaySec: 0.20f);
                    }
                    FleckMaker.WaterSplash(new Vector3(recoilEdgeCenter.x, 0f, recoilEdgeCenter.y), map, mainSize * 1.05f, 2.8f);
                }
                return;
            }

            // Asymmetric ground dust:
            // Primary source is the OPPOSITE side of the hull (recoilDir = -fireDir); respect whether the ground
            // actually has loose dust/sand/snow/mud vs bare solid stone/concrete/metal floor!
            bool isHardDrySurface = (surf.IsHardStoneOrFloor || surf.SurfaceKind == TerrainSurfaceKind.Paved) && surf.SnowDepth < 0.15f;
            VfxPalette dustPal = isHardDrySurface
                ? VfxPalette.RoadMist
                : VehicleDustPlumeRenderer.ResolveVfxGroundDustPalette(surf, in atmo);
            bool skipGroundDust = isHardDrySurface && surf.RainRate < 0.2f && impulseRating < 2.6f;
            if (!skipGroundDust)
            {
                float pavedScale = isHardDrySurface ? (surf.RainRate > 0.25f ? 0.55f : 0.32f) : 1.0f;
                // Wider, longer-lived ground-hugging blast carpet + subtle lofting downwind haze (auto-dampened by rain via RainWashout!)
                float blastLife = surf.SurfaceKind == TerrainSurfaceKind.Mud ? 1.85f : 3.95f;
                float windSens = surf.SurfaceKind == TerrainSurfaceKind.Mud ? 0.32f : 1.25f;

                if (impulseRating >= 1.4f)
                {
                    float intensity = Mathf.Clamp01((impulseRating - 1.2f) / 6.2f);
                    float s0 = mainSize * 1.02f;
                    float spreadBase = Mathf.Lerp(3.60f, 4.65f, intensity);

                    // LAYER 1 — Fast ground-hugging shockwave dust streaks whipping out horizontally from under the hull
                    int streakCount = impulseRating >= 4.2f ? 6 : 4;
                    for (int i = 0; i < streakCount; i++)
                    {
                        float t = Rand.Range(-0.92f, 0.92f);
                        float depthJitter = Rand.Range(-0.22f, 0.30f);
                        Vector2 emitPos = recoilEdgeCenter + side * (t * oppEdgeHalfSpan * 0.85f) + recoilDir * depthJitter;
                        float fanAngle = t * 0.65f + Rand.Range(-0.24f, 0.24f);
                        Vector2 dir = (recoilDir + side * fanAngle).normalized;
                        float spd = Mathf.Lerp(2.75f, 4.75f, intensity) * Rand.Range(0.76f, 1.24f);
                        float szScale = Rand.Range(0.68f, 1.12f);
                        VfxPrimitives.EmitGroundDust(
                            map, emitPos, dir * spd,
                            startSize: s0 * 0.68f * szScale,
                            spreadMult: spreadBase * Rand.Range(0.90f, 1.15f),
                            lifeSec: blastLife * Rand.Range(0.72f, 1.04f),
                            peakAlpha: Mathf.Lerp(0.48f, 0.72f, intensity) * pavedScale * Rand.Range(0.82f, 1.12f),
                            palette: dustPal,
                            sprite: Rand.Chance(0.62f) ? VfxSprite.CloudWisp : VfxSprite.GranularGrit,
                            groundHugging: true,
                            windSensitivity: windSens * Rand.Range(0.85f, 1.18f),
                            dragRate: Rand.Range(2.0f, 2.9f),
                            stretch: Rand.Range(1.55f, 2.15f),
                            delaySec: Rand.Range(0f, 0.045f),
                            subtleLift: 0.02f);
                    }

                    // LAYER 2 — Wide staggered turbulent carpet rolling outward horizontally (half GroundHug, half gentle MidPlume)
                    int billowCount = impulseRating >= 4.5f ? 9 : 6;
                    for (int i = 0; i < billowCount; i++)
                    {
                        float t = Rand.Range(-0.98f, 0.98f);
                        float depthJitter = Rand.Range(-0.42f, 0.22f);
                        Vector2 emitPos = recoilEdgeCenter + side * (t * oppEdgeHalfSpan * 0.92f) + recoilDir * depthJitter;
                        float fanAngle = t * 0.78f + Rand.Range(-0.30f, 0.30f);
                        Vector2 dir = (recoilDir + side * fanAngle).normalized;
                        float spd = Mathf.Lerp(1.45f, 2.85f, intensity) * Rand.Range(0.65f, 1.30f);
                        float szScale = Rand.Range(0.70f, 1.32f);
                        bool lowLayer = (i & 1) == 0;
                        VfxSprite sp = Rand.Chance(0.45f) ? VfxSprite.VortexSwirl
                            : (Rand.Chance(0.62f) ? VfxSprite.CloudBillow : VfxSprite.GranularGrit);
                        VfxPrimitives.EmitGroundDust(
                            map, emitPos, dir * spd,
                            startSize: s0 * szScale,
                            spreadMult: spreadBase * Rand.Range(0.98f, 1.22f),
                            lifeSec: blastLife * Rand.Range(0.92f, 1.36f),
                            peakAlpha: Mathf.Lerp(0.44f, 0.68f, intensity) * pavedScale * Rand.Range(0.78f, 1.14f),
                            palette: dustPal,
                            sprite: sp,
                            groundHugging: lowLayer,
                            windSensitivity: windSens * (lowLayer ? 0.95f : 1.35f),
                            dragRate: Rand.Range(1.20f, 1.85f),
                            stretch: Rand.Range(1.12f, 1.44f),
                            delaySec: Rand.Range(0.03f, 0.11f),
                            subtleLift: lowLayer ? 0.02f : 0.10f);
                    }

                    // LAYER 3 — Wide lingering downwind veil drifting horizontally across the battlefield
                    int hazeCount = impulseRating >= 4.0f ? 4 : 3;
                    for (int i = 0; i < hazeCount; i++)
                    {
                        float t = Rand.Range(-0.78f, 0.78f);
                        Vector2 emitPos = recoilEdgeCenter + side * (t * oppEdgeHalfSpan * 0.75f) + recoilDir * Rand.Range(0.18f, 0.65f);
                        Vector2 dir = (recoilDir + side * Rand.Range(-0.48f, 0.48f)).normalized;
                        VfxPrimitives.EmitGroundDust(
                            map, emitPos, dir * Rand.Range(0.95f, 1.80f),
                            startSize: s0 * Rand.Range(1.02f, 1.38f),
                            spreadMult: spreadBase * Rand.Range(1.12f, 1.32f),
                            lifeSec: blastLife * Rand.Range(1.20f, 1.55f),
                            peakAlpha: Mathf.Lerp(0.24f, 0.38f, intensity) * pavedScale,
                            palette: dustPal,
                            sprite: VfxSprite.CloudWisp,
                            groundHugging: false,
                            windSensitivity: windSens * Rand.Range(1.45f, 1.85f),
                            dragRate: Rand.Range(0.90f, 1.35f),
                            stretch: Rand.Range(1.08f, 1.30f),
                            delaySec: Rand.Range(0.08f, 0.18f),
                            subtleLift: 0.12f);
                    }

                    // LAYER 4 — Crisp muzzle-brake side wisps beneath the barrel (subordinate to opposite-side recoil dust)
                    float muzzleA = Mathf.Lerp(0.18f, 0.28f, intensity) * pavedScale;
                    Vector2 underMuzzle = muzzle2 - fireDir * Rand.Range(0.28f, 0.52f);
                    for (int sgn = -1; sgn <= 1; sgn += 2)
                    {
                        Vector2 mPos = underMuzzle + side * (sgn * Rand.Range(0.32f, 0.68f));
                        Vector2 mVel = side * (sgn * Rand.Range(1.25f, 1.95f)) + recoilDir * Rand.Range(0.25f, 0.65f);
                        VfxPrimitives.EmitGroundDust(
                            map, mPos, mVel,
                            startSize: s0 * Rand.Range(0.42f, 0.58f),
                            spreadMult: 2.55f,
                            lifeSec: blastLife * Rand.Range(0.55f, 0.82f),
                            peakAlpha: muzzleA * Rand.Range(0.80f, 1.10f),
                            palette: dustPal,
                            sprite: VfxSprite.CloudWisp,
                            groundHugging: true,
                            windSensitivity: windSens,
                            dragRate: Rand.Range(1.9f, 2.5f),
                            stretch: Rand.Range(1.40f, 1.80f),
                            delaySec: Rand.Range(0f, 0.03f),
                            subtleLift: 0.03f);
                    }
                }
                else if (isSmallCaliber)
                {
                    // Subtle recoil dust for 12.7mm / 14.5mm / 20-25mm weapons on the opposite hull side
                    int lightCount = impulseRating >= 0.10f ? 3 : 2;
                    float lightA = Mathf.Clamp(Mathf.Lerp(0.22f, 0.34f, Mathf.Clamp01(impulseRating / 0.26f)) * pavedScale, 0.12f, 0.34f);
                    for (int i = 0; i < lightCount; i++)
                    {
                        float t = Rand.Range(-0.75f, 0.75f);
                        Vector2 emitPos = recoilEdgeCenter + side * (t * oppEdgeHalfSpan * 0.65f) + recoilDir * Rand.Range(-0.14f, 0.18f);
                        Vector2 dir = (recoilDir + side * (t * 0.50f + Rand.Range(-0.22f, 0.22f))).normalized;
                        VfxPrimitives.EmitGroundDust(
                            map, emitPos, dir * Rand.Range(0.75f, 1.50f),
                            startSize: mainSize * Rand.Range(0.62f, 0.90f),
                            spreadMult: Rand.Range(2.90f, 3.55f),
                            lifeSec: Rand.Range(1.55f, 2.35f),
                            peakAlpha: lightA * Rand.Range(0.80f, 1.10f),
                            palette: dustPal,
                            sprite: i == 0 ? VfxSprite.GranularGrit : VfxSprite.CloudWisp,
                            groundHugging: true,
                            windSensitivity: windSens * Rand.Range(0.95f, 1.30f),
                            dragRate: Rand.Range(1.7f, 2.4f),
                            stretch: Rand.Range(1.16f, 1.48f),
                            delaySec: Rand.Range(0f, 0.04f),
                            subtleLift: 0.03f);
                    }
                }
                else
                {
                    // Light/medium autocannon (30-57mm): stronger organic recoil-side horizontal dust carpet
                    float lightA = 0.46f * pavedScale;
                    for (int i = 0; i < 5; i++)
                    {
                        float t = Rand.Range(-0.85f, 0.85f);
                        Vector2 emitPos = recoilEdgeCenter + side * (t * oppEdgeHalfSpan * 0.78f) + recoilDir * Rand.Range(-0.18f, 0.24f);
                        Vector2 dir = (recoilDir + side * (t * 0.62f + Rand.Range(-0.24f, 0.24f))).normalized;
                        VfxSprite sp = (i & 3) switch
                        {
                            0 => VfxSprite.GranularGrit,
                            1 => VfxSprite.CloudBillow,
                            2 => VfxSprite.VortexSwirl,
                            _ => VfxSprite.CloudWisp
                        };
                        VfxPrimitives.EmitGroundDust(
                            map, emitPos, dir * Rand.Range(1.30f, 2.45f),
                            startSize: mainSize * Rand.Range(0.76f, 1.12f),
                            spreadMult: Rand.Range(3.25f, 3.95f),
                            lifeSec: Rand.Range(2.05f, 3.15f),
                            peakAlpha: lightA * Rand.Range(0.78f, 1.14f),
                            palette: dustPal,
                            sprite: sp,
                            groundHugging: i < 3,
                            windSensitivity: windSens * Rand.Range(0.95f, 1.38f),
                            dragRate: Rand.Range(1.4f, 2.1f),
                            stretch: Rand.Range(1.22f, 1.65f),
                            delaySec: Rand.Range(0f, 0.06f),
                            subtleLift: i < 3 ? 0.03f : 0.10f);
                    }
                }
            }
        }

        // ==================== 2. ENGINE EXHAUST, DAMAGE SMOKE/SPARKS & SURFACE/WEATHER SPRAY ====================

        /// <summary>
        /// Called every physics tick (for both moving and stationary drafted vehicles) to drive:
        /// - Load-scaled combustion exhaust plumes
        /// - Damaged engine/drivetrain dark smoke &amp; sparks
        /// - Dynamic VF engine sustainer pitch/volume modulation
        /// - Snow/mud/sand/rain wheel/track spray &amp; drift/clank detail SFX
        /// </summary>
        public static void TickVehicleAtmosphere(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            TerrainPhysicsSample terrain,
            Vector2 right,
            Vector2 forward,
            int curTick)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null)
            {
                return;
            }

            // A) Dynamic engine audio modulation on active VF sustainers
            if ((curTick & 3) == 0)
            {
                UpdateDynamicEngineAudio(vehicle, body, p, curTick);
            }

            Map map = vehicle.Map;
            bool isElectric = vehicle.CompFueledTravel?.Props?.electricPowered == true;
            bool engineRunning = vehicle.Drafted && vehicle.CanMoveFinal && !body.BoggedInDeepWater &&
                                 (vehicle.CompFueledTravel == null || !vehicle.CompFueledTravel.EmptyTank) &&
                                 body.EnginePowerOutput > 0.04f;

            bool vfxOn = SmoothVehicleMod.Settings.enableWindDustAndExhaust;

            float speedMag = body.Velocity.magnitude;
            float fwdAbs = Mathf.Abs(body.ForwardSpeed);
            float latAbs = Mathf.Abs(body.LateralSpeed);
            bool drifting = latAbs > 0.72f;

            WeatherAtmosphere atmo = vfxOn ? VfxPrimitives.SampleAtmosphere(map) : default;

            // Global aerodynamic wake & RimWorld GasGrid smoke parting!
            // Moving vehicles physically split & swirl GPU dust/smoke AND native BlindSmoke/ToxGas/RotStink clouds!
            if (vfxOn && speedMag > 0.75f)
            {
                VfxPrimitives.RegisterMovingBodyDisturber(
                    map, vehicle.thingIDNumber, body.Pos, body.Velocity, right, forward, p.HalfWidth, p.HalfLength);
                if ((curTick & 1) == 0 && speedMag > 1.05f)
                {
                    VfxPrimitives.DisperseMapGasForBody(
                        map, vehicle.thingIDNumber, body.Pos, body.Velocity, right, forward, p.HalfWidth, p.HalfLength);
                }
            }
            // Track/wheel spin while pushing hard against a wall, rock, tree, or heavy vehicle at low speed!
            bool pushingSpin = engineRunning &&
                               (body.ActivePushingTicks > 0 ||
                                (body.HasActiveOrder && body.EnginePowerOutput > 0.70f && speedMag < 1.45f));
            // Asymmetric track/wheel damage drag causing pull & extra slip on both the crippled and overworked sides
            float mobAsym = p.MobilityAsymmetry;
            float absAsym = Mathf.Abs(mobAsym);
            bool trackAsymSlip = absAsym > 0.14f && (speedMag > 0.45f || (engineRunning && body.HasActiveOrder));

            // B) Distinct Engine Exhaust Plume, Residual Shutdown Heat Shimmer & Cold-Weather Condensation Steam:
            float sideSignExhaust = (vehicle.thingIDNumber & 1) == 0 ? 0.42f : -0.42f;
            Vector2 exhaust2 = body.Pos - forward * (p.HalfLength * 0.96f) + right * (p.HalfWidth * sideSignExhaust);
            float strainBoost = (pushingSpin ? 0.52f : 0f) +
                                (drifting ? Mathf.Clamp(latAbs * 0.20f, 0.20f, 0.42f) : 0f) +
                                (trackAsymSlip ? Mathf.Clamp01(absAsym) * 0.42f : 0f);
            float load = body.EnginePowerOutput + strainBoost;

            if (!isElectric)
            {
                if (engineRunning)
                {
                    float targetHeat = Mathf.Clamp(0.45f + load * 0.42f, 0.45f, 1.0f);
                    float rampRate = body.EngineThermalHeat < targetHeat ? 0.14f : 0.05f;
                    body.EngineThermalHeat = Mathf.MoveTowards(body.EngineThermalHeat, targetHeat, rampRate * (1f / 60f));
                }
                else
                {
                    float coolSpeed = vfxOn
                        ? Mathf.Lerp(0.028f, 0.052f, Mathf.Clamp01(atmo.RainRate * 0.60f + atmo.ColdFactor * 0.40f))
                        : 0.036f;
                    body.EngineThermalHeat = Mathf.Max(0f, body.EngineThermalHeat - coolSpeed * (1f / 60f));
                }
            }

            if (vfxOn && engineRunning && !isElectric)
            {
                float baseLoad = body.EnginePowerOutput; // 0.12 idle .. 0.55 cruise .. 1.65 overdrive/bulldoze
                int exhaustInterval = load >= 1.30f ? 4
                    : load >= 0.95f ? 5
                    : load >= 0.68f ? 7
                    : load >= 0.35f ? 9
                    : 11;

                if (curTick - body.LastExhaustTick >= exhaustInterval)
                {
                    body.LastExhaustTick = curTick;
                    Vector2 ejectVel = -forward * (0.48f + Mathf.Min(load, 1.9f) * 0.62f) + body.Velocity * 0.25f + Rand.InsideUnitCircle * 0.15f;

                    bool heavySoot = load >= 1.08f || pushingSpin || (trackAsymSlip && baseLoad >= 0.55f) || (drifting && baseLoad >= 0.72f);
                    float startSz = Mathf.Lerp(0.32f, 0.92f, Mathf.Clamp01((load - 0.10f) / 1.55f));
                    float spreadMult = heavySoot ? 3.25f : 2.65f;
                    float life = heavySoot ? Rand.Range(2.45f, 3.25f) : Rand.Range(1.75f, 2.30f);
                    float alpha = heavySoot
                        ? Mathf.Lerp(0.26f, 0.48f, Mathf.Clamp01((load - 0.95f) / 0.85f))
                        : Mathf.Lerp(0.09f, 0.22f, Mathf.Clamp01((load - 0.10f) / 0.95f));
                    VfxSprite primarySprite = (curTick % 3) switch
                    {
                        0 => VfxSprite.CloudWisp,
                        1 => VfxSprite.VortexSwirl,
                        _ => VfxSprite.CloudBillow
                    };

                    VfxPrimitives.EmitThermalSmoke(
                        map, exhaust2 + Rand.InsideUnitCircle * 0.08f, ejectVel,
                        startSize: startSz, spreadMult: spreadMult,
                        lifeSec: life, peakAlpha: alpha,
                        palette: heavySoot ? VfxPalette.ExhaustHeavy : VfxPalette.ExhaustIdle,
                        buoyancy: heavySoot ? 0.22f : 0.26f,
                        windSensitivity: 1.34f, dragRate: 1.50f,
                        spriteOverride: primarySprite,
                        emitterId: vehicle.thingIDNumber);

                    bool stationaryIdle = speedMag < 0.35f;
                    if (stationaryIdle || (heavySoot && (pushingSpin || (drifting && latAbs > 1.25f) || (trackAsymSlip && absAsym > 0.35f))))
                    {
                        VfxPrimitives.EmitThermalSmoke(
                            map, exhaust2 + Rand.InsideUnitCircle * 0.16f,
                            ejectVel * Rand.Range(0.70f, 1.15f) + right * Rand.Range(-0.24f, 0.24f),
                            startSize: startSz * 0.88f, spreadMult: spreadMult * 1.14f,
                            lifeSec: life * 1.12f, peakAlpha: Mathf.Min(0.46f, alpha * 0.78f),
                            palette: heavySoot ? VfxPalette.ExhaustHeavy : VfxPalette.ExhaustIdle,
                            buoyancy: 0.20f, windSensitivity: 1.46f, dragRate: 1.40f, delaySec: 0.055f,
                            spriteOverride: VfxSprite.CloudWisp,
                            emitterId: vehicle.thingIDNumber);
                    }
                }
            }

            // Declarative FxScript engine-deck residual heat shimmer & cold-weather condensation steam
            if (vfxOn && !isElectric)
            {
                int engineAnchorId = unchecked(vehicle.thingIDNumber ^ 0x3E71A5);
                float heatSide = (vehicle.thingIDNumber & 1) == 0 ? 0.35f : -0.35f;
                Vector2 deckPos = body.Pos - forward * (p.HalfLength * 0.62f) + right * (p.HalfWidth * heatSide);
                Vector2 anchorPos = engineRunning ? exhaust2 : deckPos;

                if (engineRunning && body.EngineThermalHeat > 0.15f)
                {
                    FxScript.UpdateAnchor(engineAnchorId, map, anchorPos, body.HeadingDeg);
                    if (!FxScript.TryRefreshDedup(engineAnchorId, body.EngineThermalHeat))
                    {
                        FxScript.Create(map, anchorPos, dedupKey: engineAnchorId, emitterId: vehicle.thingIDNumber)
                          .FollowAnchor(engineAnchorId, owner: vehicle)
                          .Energy(body.EngineThermalHeat).DecayExp(halfLifeSec: 12.5f).StopBelow(0.10f)
                          .ModulateByWeather(rainDamp: 0.75f, coldBoost: 0.35f, rainCoolRate: 1.65f, localTemp: true)
                          .HeatPlume(
                              Vector2.up, speed: 0.30f,
                              width: Mathf.Clamp(0.85f + p.HalfWidth * 0.55f, 0.9f, 2.0f),
                              length: Mathf.Clamp(1.45f + p.HalfWidth * 0.85f, 1.5f, 3.1f),
                              lifeSec: 1.45f, intensity: 0.72f, windSens: 0.65f, layer: VfxLayer.OverheadGlow)
                              .EmitEvery(0.32f, intensityScaledInterval: 0.68f)
                          .With().ColdSteam(
                              new Vector2(0f, 0.24f),
                              scale: Mathf.Clamp(0.65f + p.HalfWidth * 0.45f, 0.70f, 1.55f),
                              intensity: 0.92f)
                              .EmitEvery(0.28f, intensityScaledInterval: 0.65f);
                    }
                }
                else if (!engineRunning && speedMag > 0.08f)
                {
                    FxScript.UpdateAnchor(engineAnchorId, map, anchorPos, body.HeadingDeg);
                }
            }

            // Keep active hot-barrel FxScript anchor aligned to rotating turret muzzle while cooling
            if (body.LastHotBarrelTurret != null && body.LastHotBarrelAnchorId != 0)
            {
                if (FxScript.TryRefreshDedup(body.LastHotBarrelAnchorId, -1f))
                {
                    Vector2 tip2 = GetVisualMuzzleTip(body.LastHotBarrelTurret, out _, out _, out _);
                    FxScript.UpdateAnchor(body.LastHotBarrelAnchorId, map, tip2, body.LastHotBarrelTurret.TurretRotation);
                }
                else
                {
                    body.LastHotBarrelTurret = null;
                    body.LastHotBarrelAnchorId = 0;
                }
            }

            // C) Damaged Engine / Drivetrain oily black smoke & intermittent sparks (cohesive rolling column!)
            if (p.EngineHealth < 0.72f && (engineRunning || vehicle.Drafted))
            {
                float dmgSev = Mathf.Clamp01((0.72f - p.EngineHealth) / 0.62f);
                int smokeInterval = Mathf.RoundToInt(Mathf.Lerp(11f, 5f, dmgSev));
                if (curTick - body.LastDamageSmokeTick >= smokeInterval)
                {
                    body.LastDamageSmokeTick = curTick;
                    Vector2 engPos2 = body.Pos - forward * (p.HalfLength * 0.42f) + Rand.InsideUnitCircle * (p.HalfWidth * 0.30f);
                    Vector3 engPos3 = new Vector3(engPos2.x, Altitudes.AltitudeFor(AltitudeLayer.MoteOverhead), engPos2.y);

                    if (vfxOn)
                    {
                        float startSz = Mathf.Lerp(0.52f, 1.08f, dmgSev);
                        float life = Mathf.Lerp(2.7f, 4.2f, dmgSev);
                        Vector2 driftVel = body.Velocity * 0.20f + Rand.InsideUnitCircle * 0.20f;
                        VfxPrimitives.EmitThermalSmoke(
                            map, engPos2, driftVel,
                            startSize: startSz, spreadMult: 3.35f,
                            lifeSec: life,
                            peakAlpha: Mathf.Lerp(0.28f, 0.48f, dmgSev),
                            palette: VfxPalette.EngineDamage,
                            buoyancy: 0.30f, windSensitivity: 1.38f, dragRate: 1.45f,
                            spriteOverride: Rand.Chance(0.55f) ? VfxSprite.VortexSwirl : VfxSprite.CloudBillow);
                        VfxPrimitives.EmitThermalSmoke(
                            map, engPos2 + Rand.InsideUnitCircle * 0.18f,
                            driftVel * 0.85f + right * Rand.Range(-0.18f, 0.18f),
                            startSize: startSz * 0.90f, spreadMult: 3.85f,
                            lifeSec: life * 1.15f,
                            peakAlpha: Mathf.Lerp(0.20f, 0.36f, dmgSev),
                            palette: VfxPalette.EngineDamage,
                            buoyancy: 0.24f, windSensitivity: 1.56f, dragRate: 1.25f,
                            delaySec: 0.055f,
                            spriteOverride: VfxSprite.CloudWisp);
                    }

                    // Severe engine damage (< 42%) throws occasional incandescent electrical/mechanical sparks & sputter sound
                    if (p.EngineHealth < 0.42f && engPos3.ToIntVec3().InBounds(map) && Rand.Chance(0.28f + dmgSev * 0.32f))
                    {
                        VfxPrimitives.EmitDirectionalSparks(
                            map, engPos2, body.Velocity * 0.35f + Rand.InsideUnitCircle.normalized * 2.6f,
                            count: Rand.RangeInclusive(3, 5), spreadRad: 1.35f, sizeScale: 0.85f);
                        if (engineRunning && Rand.Chance(0.35f))
                        {
                            EnsureSoundsResolved();
                            PlayDetailAudioRateLimited(LastClankSfxTickByVehicle, vehicle.thingIDNumber, curTick, 45,
                                sfxSparkSputter, map, engPos3, 0.24f, Rand.Range(0.55f, 0.78f));
                        }
                    }
                }
            }

            // D) Terrain-Aware Ground Dust, Slip/Push Rooster-Tails, Broken-Track Drag & Hard-Surface / Metal Sparks
            bool activeTractionSlip = drifting || pushingSpin || trackAsymSlip;
            bool isTracked = p.DriveType == VehicleDriveType.Tracked;
            // Tank steel tracks pivoting hard on metal plates scuff bright sparks even without translational slip
            bool metalPivotGrind = terrain.IsMetalFloor && isTracked && engineRunning && Mathf.Abs(body.YawRateDeg) > 36f;
            // Wheeled vehicle with blown tire / crippled axle scraping rim against metal floor
            bool wheeledRimScrapeMetal = terrain.IsMetalFloor && !isTracked &&
                                         (trackAsymSlip || (p.MobilityHealth < 0.65f && (speedMag > 1.2f || pushingSpin)));
            bool isHardRockSurface = (terrain.IsHardStoneOrFloor || terrain.SurfaceKind == TerrainSurfaceKind.Paved) &&
                                     !terrain.IsMetalFloor && terrain.SnowDepth < 0.15f;
            // Steel tracks pivoting or turning hard on rock grind metallic sparks even without high lateral velocity
            bool stonePivotGrind = isHardRockSurface && isTracked && engineRunning && Mathf.Abs(body.YawRateDeg) > 30f;

            // D0) Shallow water wheel/track spin spray & choppy ripples when pushing or drifting in water (never dry dust!)
            if (vfxOn && terrain.IsWater && !terrain.IsDeepWater && activeTractionSlip && curTick - body.LastSurfaceSprayTick >= 7)
            {
                body.LastSurfaceSprayTick = curTick;
                float sgn = ((curTick / 7) & 1) == 0 ? 1f : -1f;
                Vector2 wPos = body.Pos - forward * (p.HalfLength * 0.72f) + right * (sgn * p.HalfWidth * 0.76f);
                FleckMaker.WaterSplash(new Vector3(wPos.x, 0f, wPos.y), map, pushingSpin ? 2.1f : 1.7f, 2.8f);
                VehicleDustPlumeRenderer.EmitWaterRipple(
                    map, wPos, -forward * 0.22f + right * (sgn * 0.18f),
                    startSize: Mathf.Clamp(p.HalfWidth * 0.80f, 0.75f, 1.9f),
                    endSize: Mathf.Clamp(p.HalfWidth * 2.2f + 1.6f, 3.0f, 5.6f),
                    lifeSec: 1.95f,
                    peakAlpha: pushingSpin ? 0.24f : 0.20f,
                    stretch: 1.15f,
                    rotDeg: body.HeadingDeg);
            }

            if (vfxOn && !terrain.IsWater && (speedMag > 1.35f || activeTractionSlip || metalPivotGrind || stonePivotGrind || wheeledRimScrapeMetal))
            {
                // Strictly respect whether the underlying floor can actually produce loose dust/spray!
                bool isHardDryFloor = (terrain.IsHardStoneOrFloor || terrain.SurfaceKind == TerrainSurfaceKind.Paved) &&
                                      terrain.SnowDepth < 0.15f && terrain.RainRate < 0.25f;
                bool isWetHardFloor = (terrain.IsHardStoneOrFloor || terrain.SurfaceKind == TerrainSurfaceKind.Paved) &&
                                      terrain.SnowDepth < 0.15f && terrain.RainRate >= 0.25f;
                bool isLooseSurface = !terrain.IsHardStoneOrFloor &&
                                      (terrain.SurfaceKind == TerrainSurfaceKind.Snow ||
                                       terrain.SurfaceKind == TerrainSurfaceKind.Mud ||
                                       terrain.SurfaceKind == TerrainSurfaceKind.Sand ||
                                       (terrain.SurfaceKind == TerrainSurfaceKind.Normal && terrain.RainRate < 0.35f));
                bool isBareIce = terrain.SurfaceKind == TerrainSurfaceKind.Ice && terrain.SnowDepth < 0.15f;

                // Determine if surface produces visible particles in current driving state
                bool canEmitOnSurface = (isLooseSurface && (speedMag > 2.1f || activeTractionSlip || terrain.SurfaceKind != TerrainSurfaceKind.Normal)) ||
                                        (isWetHardFloor && (speedMag > 2.0f || activeTractionSlip || metalPivotGrind || stonePivotGrind || wheeledRimScrapeMetal)) ||
                                        (isHardDryFloor && (activeTractionSlip || metalPivotGrind || stonePivotGrind || wheeledRimScrapeMetal)) ||
                                        (isBareIce && activeTractionSlip);

                if (canEmitOnSurface)
                {
                    WeatherAtmosphere atmoSurf = VfxPrimitives.SampleAtmosphere(map);
                    VfxPalette dustPal = (isHardDryFloor || isWetHardFloor)
                        ? VfxPalette.RoadMist
                        : VehicleDustPlumeRenderer.ResolveVfxGroundDustPalette(terrain, in atmoSurf);
                    bool heavyMud = terrain.SurfaceKind == TerrainSurfaceKind.Mud && !isHardDryFloor && !isWetHardFloor;
                    float windSens = heavyMud ? 0.32f : (terrain.SurfaceKind == TerrainSurfaceKind.Snow ? 1.45f : 1.18f);
                    // Longer-lived, wider horizontal ground dust trails (rain automatically dampens & shortens via RainWashout!)
                    float lifeSec = heavyMud ? 1.45f : (activeTractionSlip ? 3.55f : 2.95f);

                    // D1) Full-perimeter hull-hugging track/wheel wake dust, drift plumes, pushing rooster-tails & metal sparks!
                    int sprayInterval = (pushingSpin || drifting) ? 3
                        : (trackAsymSlip || metalPivotGrind || stonePivotGrind || wheeledRimScrapeMetal) ? 5
                        : (speedMag > 4.5f ? 7 : 11);

                    if (curTick - body.LastSurfaceSprayTick >= sprayInterval)
                    {
                        body.LastSurfaceSprayTick = curTick;

                        bool metalSparkSurface = terrain.IsMetalFloor && (isTracked || wheeledRimScrapeMetal);
                        bool stoneTrackedGrind = isHardRockSurface && isTracked;
                        bool stoneWheeledSlideSpark = isHardRockSurface && !isTracked &&
                                                      ((drifting && (latAbs > 0.90f || p.MobilityHealth < 0.72f)) || trackAsymSlip);
                        float wetSparkMult = isWetHardFloor ? 0.50f : 1.0f;
                        float hardAlphaScale = (isHardDryFloor && terrain.IsMetalFloor && isTracked) ? 0.25f
                            : stoneTrackedGrind ? 0.40f
                            : isHardDryFloor ? 0.66f
                            : isBareIce ? 0.45f
                            : 1.0f;

                        float moveSign = body.ForwardSpeed < -0.10f ? -1f : 1f;

                        if (pushingSpin)
                        {
                            // Both drive tracks/wheels dig & spin vigorously along the full hull flanks, heaviest at the trailing drive end!
                            bool sparkedAny = false;
                            for (int sgn = -1; sgn <= 1; sgn += 2)
                            {
                                // 1) Heavy trailing corner / drive-sprocket rooster-tail spreading wide horizontally
                                Vector2 spinPos = body.Pos - forward * (moveSign * p.HalfLength * Rand.Range(0.48f, 0.94f))
                                                           + right * (sgn * p.HalfWidth * Rand.Range(0.80f, 0.98f));
                                Vector2 spinVel = -forward * (moveSign * Rand.Range(1.65f, 3.05f))
                                                  + right * (sgn * Rand.Range(0.75f, 1.65f));
                                float sSz = Mathf.Clamp(0.58f + p.HalfWidth * 0.26f, 0.58f, 1.38f) * Rand.Range(0.82f, 1.18f);
                                float sAlpha = Mathf.Clamp(0.44f * hardAlphaScale, 0.10f, 0.52f);
                                bool lowLayer = Rand.Chance(0.60f);

                                VfxPrimitives.EmitGroundDust(
                                    map, spinPos, spinVel,
                                    startSize: sSz,
                                    spreadMult: heavyMud ? 1.85f : 3.45f,
                                    lifeSec: lifeSec * Rand.Range(0.88f, 1.25f),
                                    peakAlpha: sAlpha,
                                    palette: dustPal,
                                    sprite: Rand.Chance(0.50f) ? VfxSprite.GranularGrit : VfxSprite.VortexSwirl,
                                    groundHugging: lowLayer,
                                    windSensitivity: windSens * (lowLayer ? 0.95f : 1.35f),
                                    dragRate: heavyMud ? 3.1f : 1.65f,
                                    stretch: Rand.Range(1.30f, 1.72f),
                                    subtleLift: lowLayer ? 0.02f : 0.10f,
                                    emitterId: vehicle.thingIDNumber);

                                // 2) Ground-hugging side-skirt dust apron billowing outward along mid-track
                                if (isLooseSurface && Rand.Chance(0.75f))
                                {
                                    Vector2 skirtPos = body.Pos + forward * (p.HalfLength * Rand.Range(-0.55f, 0.55f))
                                                                + right * (sgn * p.HalfWidth * Rand.Range(0.82f, 1.00f));
                                    Vector2 skirtVel = right * (sgn * Rand.Range(0.85f, 1.70f))
                                                       - forward * (moveSign * Rand.Range(0.35f, 0.95f));
                                    VfxPrimitives.EmitGroundDust(
                                        map, skirtPos, skirtVel,
                                        startSize: sSz * 0.76f,
                                        spreadMult: 3.15f,
                                        lifeSec: lifeSec * Rand.Range(0.80f, 1.15f),
                                        peakAlpha: sAlpha * 0.70f,
                                        palette: dustPal,
                                        sprite: Rand.Chance(0.52f) ? VfxSprite.CloudWisp : VfxSprite.CloudBillow,
                                        groundHugging: true,
                                        windSensitivity: windSens * 1.10f,
                                        dragRate: 1.85f,
                                        stretch: Rand.Range(1.12f, 1.44f),
                                        subtleLift: 0.03f,
                                        emitterId: vehicle.thingIDNumber);
                                }

                                if (metalSparkSurface && Rand.Chance(0.88f * wetSparkMult))
                                {
                                    int burst = isWetHardFloor ? 3 : Rand.RangeInclusive(5, 8);
                                    Vector2 sparkVel = -forward * (moveSign * Rand.Range(3.2f, 5.4f)) + right * (sgn * Rand.Range(1.2f, 2.4f));
                                    VfxPrimitives.EmitDirectionalSparks(map, spinPos, sparkVel, burst, spreadRad: 0.52f, sizeScale: 1.05f);
                                    sparkedAny = true;
                                }
                                else if (stoneTrackedGrind && Rand.Chance(0.75f * wetSparkMult))
                                {
                                    Vector2 sparkVel = -forward * (moveSign * Rand.Range(2.6f, 4.4f)) + right * (sgn * Rand.Range(0.9f, 2.0f));
                                    VfxPrimitives.EmitDirectionalSparks(map, spinPos, sparkVel, Rand.RangeInclusive(4, 7), spreadRad: 0.56f, sizeScale: 0.92f);
                                    sparkedAny = true;
                                }
                            }

                            if (sparkedAny)
                            {
                                EnsureSoundsResolved();
                                PlayDetailAudioRateLimited(LastClankSfxTickByVehicle, vehicle.thingIDNumber, curTick, 24,
                                    sfxSparkSputter, map, new Vector3(body.Pos.x, 0f, body.Pos.y), 0.20f, Rand.Range(0.92f, 1.22f));
                            }
                        }
                        else
                        {
                            // Continuous hull-hugging track/wheel dust: spans full flanks, densest at trailing end
                            // (flips cleanly between rear & front corners depending on forward vs reverse!), billowing horizontally outward!
                            float sideSign = ((curTick / sprayInterval) & 1) == 0 ? 1f : -1f;
                            if (drifting) sideSign = -Mathf.Sign(body.LateralSpeed);
                            else if (trackAsymSlip && Rand.Chance(0.70f)) sideSign = mobAsym > 0f ? 1f : -1f; // Favor damaged dragging side!

                            bool isMidSkirt = !drifting && Rand.Chance(0.38f);
                            float longFrac = isMidSkirt
                                ? Rand.Range(-0.52f, 0.56f)
                                : -moveSign * Rand.Range(0.46f, 0.96f);

                            Vector2 wheelPos2 = body.Pos + forward * (p.HalfLength * longFrac)
                                                         + right * (sideSign * p.HalfWidth * Rand.Range(0.80f, 0.98f));
                            if (!((metalPivotGrind || stonePivotGrind) && !activeTractionSlip))
                            {
                                Vector2 outward = right * (sideSign * (drifting ? Rand.Range(1.25f, 2.25f)
                                    : (isMidSkirt ? Rand.Range(0.70f, 1.40f)
                                    : (trackAsymSlip ? Rand.Range(0.80f, 1.45f) : Rand.Range(0.62f, 1.20f)))));
                                Vector2 wakeBack = -forward * (moveSign * (isMidSkirt ? Rand.Range(0.22f, 0.60f) : Rand.Range(0.65f, 1.45f)));
                                Vector2 kickVel = -body.Velocity * 0.14f + outward + wakeBack;

                                float asymBonus = trackAsymSlip ? absAsym * 0.42f : 0f;
                                float zoneSizeScale = isMidSkirt ? 0.80f : 1.0f;
                                float startSz = Mathf.Clamp((0.52f + speedMag * 0.10f + (drifting ? latAbs * 0.22f : 0f) + asymBonus) * zoneSizeScale, 0.44f, 1.66f);
                                float spreadMult = heavyMud ? 1.80f : (drifting ? 3.65f : (isMidSkirt ? 3.10f : 3.45f));
                                float baseA = drifting ? 0.50f
                                    : trackAsymSlip ? Mathf.Lerp(0.34f, 0.48f, absAsym)
                                    : (terrain.SurfaceKind == TerrainSurfaceKind.Normal ? 0.26f : 0.36f);
                                if (isMidSkirt) baseA *= 0.78f;
                                float peakA = Mathf.Clamp(baseA * hardAlphaScale, 0.09f, 0.54f);

                                VfxSprite chosenShape = heavyMud ? VfxSprite.GranularGrit
                                    : isMidSkirt ? (Rand.Chance(0.55f) ? VfxSprite.CloudWisp : VfxSprite.CloudBillow)
                                    : (Rand.Chance(0.38f) ? VfxSprite.GranularGrit : (Rand.Chance(0.55f) ? VfxSprite.VortexSwirl : VfxSprite.CloudBillow));
                                // Majority hugs the ground beneath/beside tracks; ~30% lofts gently into wind-carried mid-layer haze
                                bool lowLayer = isMidSkirt || Rand.Chance(0.68f);

                                VfxPrimitives.EmitGroundDust(
                                    map, wheelPos2, kickVel,
                                    startSize: startSz,
                                    spreadMult: spreadMult,
                                    lifeSec: lifeSec * Rand.Range(0.88f, 1.28f),
                                    peakAlpha: peakA,
                                    palette: dustPal,
                                    sprite: chosenShape,
                                    groundHugging: lowLayer,
                                    windSensitivity: windSens * (lowLayer ? 0.95f : 1.40f),
                                    dragRate: heavyMud ? 3.4f : (lowLayer ? 1.55f : 1.20f),
                                    stretch: (drifting || trackAsymSlip || isMidSkirt) ? Rand.Range(1.22f, 1.62f) : Rand.Range(1.06f, 1.30f),
                                    subtleLift: lowLayer ? 0.02f : 0.10f,
                                    emitterId: vehicle.thingIDNumber);
                            }

                            if (metalSparkSurface && (drifting || trackAsymSlip || metalPivotGrind || wheeledRimScrapeMetal))
                            {
                                float baseChance = (drifting || trackAsymSlip) ? 0.84f : (wheeledRimScrapeMetal ? 0.65f : 0.52f);
                                if (Rand.Chance(baseChance * wetSparkMult))
                                {
                                    int burst = (!isWetHardFloor && (drifting || trackAsymSlip)) ? Rand.RangeInclusive(4, 7) : Rand.RangeInclusive(2, 4);
                                    Vector2 tangentVel = -body.Velocity * 0.45f - forward * (moveSign * 2.6f) + right * (sideSign * 1.9f);
                                    VfxPrimitives.EmitDirectionalSparks(map, wheelPos2, tangentVel, burst, spreadRad: 0.55f, sizeScale: 0.95f);
                                    if (drifting || trackAsymSlip)
                                    {
                                        EnsureSoundsResolved();
                                        PlayDetailAudioRateLimited(LastClankSfxTickByVehicle, vehicle.thingIDNumber, curTick, 28,
                                            sfxSparkSputter, map, new Vector3(wheelPos2.x, 0f, wheelPos2.y), 0.18f, Rand.Range(0.90f, 1.25f));
                                    }
                                }
                            }
                            else if (stoneTrackedGrind && (drifting || trackAsymSlip || stonePivotGrind))
                            {
                                float rockChance = drifting ? 0.85f : (trackAsymSlip ? 0.65f : 0.50f);
                                if (Rand.Chance(rockChance * wetSparkMult))
                                {
                                    int burst = drifting ? Rand.RangeInclusive(4, 7) : Rand.RangeInclusive(3, 5);
                                    Vector2 tangentVel = -body.Velocity * 0.42f - forward * (moveSign * 2.6f) + right * (sideSign * 1.85f);
                                    VfxPrimitives.EmitDirectionalSparks(map, wheelPos2, tangentVel, burst, spreadRad: 0.55f, sizeScale: 0.92f);
                                    if (drifting || trackAsymSlip)
                                    {
                                        EnsureSoundsResolved();
                                        PlayDetailAudioRateLimited(LastClankSfxTickByVehicle, vehicle.thingIDNumber, curTick, 28,
                                            sfxSparkSputter, map, new Vector3(wheelPos2.x, 0f, wheelPos2.y), 0.15f, Rand.Range(0.95f, 1.28f));
                                    }
                                }
                            }
                            else if (stoneWheeledSlideSpark && Rand.Chance(0.45f * wetSparkMult))
                            {
                                Vector2 tangentVel = -body.Velocity * 0.36f - forward * (moveSign * 2.1f) + right * (sideSign * 1.4f);
                                VfxPrimitives.EmitDirectionalSparks(map, wheelPos2, tangentVel, Rand.RangeInclusive(2, 4), spreadRad: 0.55f, sizeScale: 0.78f);
                            }
                        }
                    }

                    // D2) Leading-Edge Track Throw + Outward Flank Spray (随前进/倒车自动切换主导端，紧贴履带向外扩散)
                    if (p.DriveType == VehicleDriveType.Tracked && isLooseSurface && (fwdAbs > 1.6f || pushingSpin || trackAsymSlip))
                    {
                        int frontInterval = (pushingSpin || drifting) ? 6 : (fwdAbs > 4.5f ? 8 : 13);
                        if (curTick - body.LastFrontDustTick >= frontInterval)
                        {
                            body.LastFrontDustTick = curTick;
                            float moveSign = body.ForwardSpeed < -0.10f ? -1f : 1f;
                            float sideSign = trackAsymSlip && Rand.Chance(0.65f)
                                ? (mobAsym > 0f ? 1f : -1f)
                                : (((curTick / frontInterval) & 1) == 0 ? 1f : -1f);
                            // Hug the leading track run (55%..96% toward travel front) and billow horizontally outward past the fender
                            Vector2 frontTrackPos = body.Pos + forward * (moveSign * p.HalfLength * Rand.Range(0.55f, 0.96f))
                                                             + right * (sideSign * p.HalfWidth * Rand.Range(0.82f, 0.98f));
                            Vector2 flingVel = forward * (moveSign * (0.80f + fwdAbs * 0.44f))
                                               + right * (sideSign * (0.85f + fwdAbs * 0.20f));
                            float startSz = Mathf.Clamp(0.40f + fwdAbs * 0.08f + (activeTractionSlip ? 0.16f : 0f), 0.40f, 1.12f);

                            VfxPrimitives.EmitGroundDust(
                                map, frontTrackPos, flingVel,
                                startSize: startSz,
                                spreadMult: heavyMud ? 1.80f : 3.20f,
                                lifeSec: heavyMud ? 1.25f : 2.55f,
                                peakAlpha: (terrain.SurfaceKind == TerrainSurfaceKind.Normal ? 0.24f : 0.34f) * (activeTractionSlip ? 1.22f : 1.0f),
                                palette: dustPal,
                                sprite: Rand.Chance(0.65f) ? VfxSprite.GranularGrit : VfxSprite.CloudWisp,
                                groundHugging: true,
                                windSensitivity: windSens,
                                dragRate: 1.80f,
                                stretch: Rand.Range(1.15f, 1.48f),
                                subtleLift: 0.03f,
                                emitterId: vehicle.thingIDNumber);
                        }
                    }
                }
            }

            // E) Drift/Skid audio & Damaged-Track metallic clank audio
            if (drifting && speedMag > 1.8f && !terrain.IsWater)
            {
                EnsureSoundsResolved();
                SoundDef skidDef = terrain.SurfaceKind == TerrainSurfaceKind.Snow ? sfxSnowSkid
                    : terrain.SurfaceKind == TerrainSurfaceKind.Paved ? sfxGroundSkid
                    : sfxDirtSkid;
                float vol = Mathf.Clamp(0.16f + (latAbs - 0.70f) * 0.12f, 0.16f, 0.40f);
                float pitch = terrain.SurfaceKind == TerrainSurfaceKind.Paved
                    ? Rand.Range(1.18f, 1.42f)
                    : Rand.Range(0.75f, 0.98f);
                PlayDetailAudioRateLimited(LastSkidSfxTickByVehicle, vehicle.thingIDNumber, curTick, 18,
                    skidDef, map, new Vector3(body.Pos.x, 0f, body.Pos.y), vol, pitch);
            }

            if (p.MobilityHealth < 0.58f && speedMag > 0.9f)
            {
                EnsureSoundsResolved();
                int clankCd = Mathf.RoundToInt(Mathf.Lerp(42f, 18f, Mathf.Clamp01(speedMag / 6f)));
                float vol = Mathf.Lerp(0.18f, 0.36f, 1f - p.MobilityHealth);
                PlayDetailAudioRateLimited(LastClankSfxTickByVehicle, vehicle.thingIDNumber, curTick, clankCd,
                    sfxMetalClank, map, new Vector3(body.Pos.x, 0f, body.Pos.y), vol, Rand.Range(0.62f, 0.88f));
            }
        }

        // ==================== 3. DYNAMIC ENGINE SUSTAINER MODULATION ====================

        private static void UpdateDynamicEngineAudio(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            int curTick)
        {
            if (CH4AcKO3.ImmersionCore.Audio.SoundfieldApi.Enabled)
            {
                return;
            }
            if (vehicle?.sustainers == null || RefActiveSustainers == null)
            {
                return;
            }

            List<Sustainer> active = RefActiveSustainers(vehicle.sustainers);
            if (active == null || active.Count == 0)
            {
                return;
            }

            float load = Mathf.Clamp(body.EnginePowerOutput, 0f, 1.65f);
            float spdFrac = Mathf.Clamp01(Mathf.Abs(body.ForwardSpeed) / Mathf.Max(1.5f, p.MaxSpeed));

            // Pitch rises naturally with RPM/load (idle ~0.82, cruise ~1.02, overdrive/bulldoze ~1.26)
            float targetPitch = Mathf.Clamp(0.80f + load * 0.24f + spdFrac * 0.14f, 0.72f, 1.34f);
            float targetVol = Mathf.Clamp(0.70f + load * 0.26f, 0.58f, 1.24f);

            // Damaged engine (< 45%): rhythmic rough misfire wobble in engine RPM!
            if (p.EngineHealth < 0.45f)
            {
                float wobble = Mathf.Sin(curTick * 0.42f + vehicle.thingIDNumber) * (0.45f - p.EngineHealth) * 0.34f;
                targetPitch = Mathf.Clamp(targetPitch + wobble, 0.58f, 1.30f);
            }

            for (int i = 0; i < active.Count; i++)
            {
                Sustainer sust = active[i];
                if (sust == null || sust.Ended) continue;

                sust.info.pitchFactor = targetPitch;
                sust.info.volumeFactor = targetVol;
            }
        }

        // ==================== 4. MATERIAL COLLISION, BULLDOZE & WATER DETAIL AUDIO ====================

        public static void PlayObstacleImpactSound(
            VehiclePawn vehicle,
            Thing target,
            float impactSpeed,
            bool destroyed,
            bool sustainedPush)
        {
            if (vehicle?.Map == null || target == null) return;
            EnsureSoundsResolved();

            int curTick = Find.TickManager?.TicksGame ?? 0;
            int minGap = destroyed ? 4 : (sustainedPush ? 20 : 8);

            SoundDef chosen;
            float basePitch;
            ClassifyTargetAudio(target, destroyed, sustainedPush, out chosen, out basePitch);
            if (chosen == null) return;

            float vol = sustainedPush
                ? Mathf.Clamp(0.24f + impactSpeed * 0.08f, 0.22f, 0.42f)
                : (destroyed
                    ? Mathf.Clamp(0.55f + impactSpeed * 0.09f, 0.55f, 1.05f)
                    : Mathf.Clamp(0.30f + impactSpeed * 0.10f, 0.28f, 0.90f));
            float pitch = basePitch * Rand.Range(0.90f, 1.10f);

            PlayDetailAudioRateLimited(LastSfxTickByVehicle, vehicle.thingIDNumber, curTick, minGap,
                chosen, vehicle.Map, target.DrawPos, vol, pitch);
        }

        public static void PlayVehicleCrashSound(VehiclePawn vehicle, Vector3 pos, float relSpeed, bool heavy)
        {
            if (vehicle?.Map == null) return;
            EnsureSoundsResolved();

            int curTick = Find.TickManager?.TicksGame ?? 0;
            SoundDef def = heavy ? sfxMetalBreak : sfxMetalHit;
            float vol = Mathf.Clamp(0.32f + relSpeed * 0.11f, 0.30f, 1.05f);
            float pitch = heavy ? Rand.Range(0.68f, 0.86f) : Rand.Range(0.82f, 1.04f);

            PlayDetailAudioRateLimited(LastSfxTickByVehicle, vehicle.thingIDNumber, curTick, 10,
                def, vehicle.Map, pos, vol, pitch);
        }

        public static void PlayEntityImpactSound(VehiclePawn vehicle, Pawn target, float closingSpeed)
        {
            if (vehicle?.Map == null || target == null) return;
            EnsureSoundsResolved();

            int curTick = Find.TickManager?.TicksGame ?? 0;
            bool isMech = target.RaceProps?.IsMechanoid == true;
            SoundDef def = isMech ? sfxMetalHit : sfxFleshBash;
            float vol = Mathf.Clamp(0.26f + closingSpeed * 0.09f, 0.24f, 0.85f);
            float pitch = isMech ? Rand.Range(0.75f, 0.96f) : Rand.Range(0.85f, 1.08f);

            PlayDetailAudioRateLimited(LastSfxTickByVehicle, vehicle.thingIDNumber, curTick, 10,
                def, vehicle.Map, target.DrawPos, vol, pitch);
        }

        public static void PlayWaterSplashSound(VehiclePawn vehicle, Vector3 pos, float speed, bool deepPlunge)
        {
            if (vehicle?.Map == null) return;
            EnsureSoundsResolved();

            int curTick = Find.TickManager?.TicksGame ?? 0;
            SoundDef def = deepPlunge ? sfxWaterPlunge : sfxWaterSplash;
            int minGap = deepPlunge ? 16 : 24;
            float vol = deepPlunge
                ? Mathf.Clamp(0.45f + speed * 0.07f, 0.45f, 0.85f)
                : Mathf.Clamp(0.18f + speed * 0.06f, 0.18f, 0.48f);
            float pitch = deepPlunge ? Rand.Range(0.72f, 0.92f) : Rand.Range(0.88f, 1.15f);

            PlayDetailAudioRateLimited(LastSplashSfxTickByVehicle, vehicle.thingIDNumber, curTick, minGap,
                def, vehicle.Map, pos, vol, pitch);
        }

        private static void ClassifyTargetAudio(
            Thing target,
            bool destroyed,
            bool sustainedPush,
            out SoundDef sound,
            out float pitch)
        {
            if (target is Plant pl && pl.def?.plant?.IsTree == true)
            {
                sound = destroyed ? sfxTreeChop : sfxWoodHit;
                pitch = destroyed ? 0.82f : (sustainedPush ? 0.70f : 0.92f);
                return;
            }

            if (target is VehiclePawn)
            {
                sound = sustainedPush ? sfxMetalScrape : (destroyed ? sfxMetalBreak : sfxMetalHit);
                pitch = sustainedPush ? 0.68f : 0.80f;
                return;
            }

            ThingDef stuff = target.Stuff;
            bool isMetal = (stuff != null && stuff.stuffProps?.categories?.Contains(StuffCategoryDefOf.Metallic) == true) ||
                           (target.def?.defName != null &&
                            (target.def.defName.IndexOf("Steel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             target.def.defName.IndexOf("Metal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             target.def.defName.IndexOf("Pipe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             target.def.defName.IndexOf("Barricade", StringComparison.OrdinalIgnoreCase) >= 0));
            bool isWood = stuff != null && stuff.stuffProps?.categories?.Contains(StuffCategoryDefOf.Woody) == true;

            if (isMetal)
            {
                sound = sustainedPush ? sfxMetalScrape : (destroyed ? sfxMetalBreak : sfxMetalHit);
                pitch = sustainedPush ? 0.66f : 0.85f;
            }
            else if (isWood)
            {
                sound = destroyed ? sfxWoodBreak : sfxWoodHit;
                pitch = sustainedPush ? 0.72f : 0.95f;
            }
            else
            {
                // Stone / natural rock / concrete / sandbag / masonry
                sound = destroyed ? sfxStoneBreak : sfxStoneHit;
                pitch = sustainedPush ? 0.62f : 0.82f;
            }
        }

        private static void PlayDetailAudioRateLimited(
            Dictionary<int, int> cache,
            int vehicleId,
            int curTick,
            int cooldownTicks,
            SoundDef def,
            Map map,
            Vector3 pos,
            float volume,
            float pitch)
        {
            if (def == null) return;
            if (cache.TryGetValue(vehicleId, out int lastTick) && curTick >= lastTick && curTick - lastTick < cooldownTicks)
            {
                return;
            }
            cache[vehicleId] = curTick;
            PlayOneShot(def, map, pos, volume, pitch);
        }

        /// <summary>
        /// Called directly from VehicleTurret.InitTurretMotes(Vector3 loc) with Vehicle Framework's EXACT barrel tip!
        /// Replaces VF/RimThunder's pastel cartoon muzzle-flash blob with our procedural supersonic MuzzleJet GPU flash.
        /// </summary>
        public static void OnExactTurretMuzzleFlash(VehicleTurret turret, Vector3 exactMuzzleLoc)
        {
            VehiclePawn vehicle = turret?.vehicle;
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null || !SmoothVehicleMod.Settings.enableWindDustAndExhaust)
            {
                return;
            }
            Map map = vehicle.Map;

            int curTick = Find.TickManager?.TicksGame ?? 0;
            float impulseRating = EstimateTurretRecoilImpulse(turret);
            if (impulseRating < 0.008f) return;

            VehiclePhysicsProfile p = VehiclePhysicsEngine.GetCachedProfile(vehicle);
            float rad = turret.TurretRotation * Mathf.Deg2Rad;
            Vector2 fireDir = new Vector2(Mathf.Sin(rad), Mathf.Cos(rad));
            Vector2 muzzle2 = ComputeVisualMuzzleTip(turret, p, fireDir, impulseRating, exactMuzzleLoc);
            IntVec3 cell = new Vector3(muzzle2.x, 0f, muzzle2.y).ToIntVec3();
            if (!cell.InBounds(map)) return;

            LastExactMuzzleFlashTickByVehicle[vehicle.thingIDNumber] = curTick;
            VfxPrimitives.EmitMuzzleFlash(map, muzzle2, fireDir, impulseRating, vehicle.thingIDNumber);
        }

        /// <summary>
        /// Fallback invoked in FireTurret_Postfix ONLY if a turret did not invoke InitTurretMotes this tick.
        /// </summary>
        public static void OnTurretFireFallbackFlash(VehicleTurret turret)
        {
            VehiclePawn vehicle = turret?.vehicle;
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null || !SmoothVehicleMod.Settings.enableWindDustAndExhaust)
            {
                return;
            }
            int curTick = Find.TickManager?.TicksGame ?? 0;
            if (LastExactMuzzleFlashTickByVehicle.TryGetValue(vehicle.thingIDNumber, out int lastT) && lastT == curTick)
            {
                return;
            }
            float impulseRating = EstimateTurretRecoilImpulse(turret);
            if (impulseRating < 0.008f) return;

            VehiclePhysicsProfile p = VehiclePhysicsEngine.GetCachedProfile(vehicle);
            float rad = turret.TurretRotation * Mathf.Deg2Rad;
            Vector2 fireDir = new Vector2(Mathf.Sin(rad), Mathf.Cos(rad));
            Vector2 muzzle2 = ComputeVisualMuzzleTip(turret, p, fireDir, impulseRating, null);
            if (!new Vector3(muzzle2.x, 0f, muzzle2.y).ToIntVec3().InBounds(vehicle.Map)) return;

            LastExactMuzzleFlashTickByVehicle[vehicle.thingIDNumber] = curTick;
            VfxPrimitives.EmitMuzzleFlash(vehicle.Map, muzzle2, fireDir, impulseRating, vehicle.thingIDNumber);
        }

        public static void ClearCaches()
        {
            LastSfxTickByVehicle.Clear();
            LastSkidSfxTickByVehicle.Clear();
            LastSplashSfxTickByVehicle.Clear();
            LastClankSfxTickByVehicle.Clear();
            LastFireDustTickByVehicle.Clear();
            LastExactMuzzleFlashTickByVehicle.Clear();
        }
    }
}
