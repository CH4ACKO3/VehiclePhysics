using System.Reflection;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleVfxAndAudio
    {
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
    }
}
