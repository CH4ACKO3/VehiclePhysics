using System;
using CH4AcKO3.ImmersionCore.Fx;
using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleVfxAndAudio
    {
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
            using var effects = new EffectRandom(vehicle.thingIDNumber ^ Find.TickManager.TicksGame);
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
            using var effects = new EffectRandom(vehicle.thingIDNumber ^ curTick);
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
            using var effects = new EffectRandom(vehicle.thingIDNumber ^ Find.TickManager.TicksGame);
            Vector2 muzzle2 = ComputeVisualMuzzleTip(turret, p, fireDir, impulseRating, null);
            if (!new Vector3(muzzle2.x, 0f, muzzle2.y).ToIntVec3().InBounds(vehicle.Map)) return;

            LastExactMuzzleFlashTickByVehicle[vehicle.thingIDNumber] = curTick;
            VfxPrimitives.EmitMuzzleFlash(vehicle.Map, muzzle2, fireDir, impulseRating, vehicle.thingIDNumber);
        }
    }
}
