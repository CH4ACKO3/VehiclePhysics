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
            int curTick,
            bool engineRunning)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null)
            {
                return;
            }

            using var effects = new EffectRandom(vehicle.thingIDNumber ^ curTick);
            if ((curTick & 3) == 0)
            {
                UpdateDynamicEngineAudio(vehicle, body, p, curTick);
            }

            var frame = new AtmosphereFrame(vehicle, body, p, terrain, right, forward, curTick);
            frame.Emit(engineRunning);
        }

        private ref struct AtmosphereFrame(VehiclePawn vehicle, VehiclePhysicsBody body,
            VehiclePhysicsProfile p, TerrainPhysicsSample terrain, Vector2 right, Vector2 forward, int curTick)
        {
            private Map map;
            private bool engineRunning, isElectric, vfxOn, drifting, pushingSpin, trackAsymSlip;
            private float speedMag, fwdAbs, latAbs, mobAsym, absAsym;

            internal void Emit(bool running)
            {
                map = vehicle.Map;
                isElectric = vehicle.CompFueledTravel?.Props?.electricPowered == true;
                engineRunning = running & body.EnginePowerOutput > 0.04f;

                vfxOn = SmoothVehicleMod.Settings.enableWindDustAndExhaust;

                speedMag = body.Velocity.magnitude;
                fwdAbs = Mathf.Abs(body.ForwardSpeed);
                latAbs = Mathf.Abs(body.LateralSpeed);
                drifting = latAbs > 0.72f;

                var atmo = vfxOn ? VfxPrimitives.SampleAtmosphere(map) : default;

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
                pushingSpin = engineRunning &&
                                   (body.ActivePushingTicks > 0 ||
                                    (body.HasActiveOrder && body.EnginePowerOutput > 0.70f && speedMag < 1.45f));
                mobAsym = p.MobilityAsymmetry;
                absAsym = Mathf.Abs(mobAsym);
                trackAsymSlip = absAsym > 0.14f && (speedMag > 0.45f || (engineRunning && body.HasActiveOrder));

                UpdateExhaust(atmo);
                UpdateHotBarrel();
                EmitEngineDamage();
                EmitSurfaceEffects();
                PlayMovementAudio();
            }

            private void UpdateExhaust(in WeatherAtmosphere atmo)
            {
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
            }

            private void UpdateHotBarrel()
            {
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
            }

            private void EmitEngineDamage()
            {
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
            }

            private void PlayMovementAudio()
            {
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

            private bool activeTractionSlip, isTracked, metalPivotGrind, wheeledRimScrapeMetal, stonePivotGrind;
            private bool isWetHardFloor, isLooseSurface, heavyMud;
            private bool metalSparkSurface, stoneTrackedGrind, stoneWheeledSlideSpark;
            private float windSens, lifeSec, wetSparkMult, hardAlphaScale, moveSign;
            private VfxPalette dustPal;

            private void EmitSurfaceEffects()
            {
                if (!vfxOn) return;
                activeTractionSlip = drifting || pushingSpin || trackAsymSlip;
                isTracked = p.DriveType == VehicleDriveType.Tracked;
                // Tank steel tracks pivoting hard on metal plates scuff bright sparks even without translational slip
                metalPivotGrind = terrain.IsMetalFloor && isTracked && engineRunning && Mathf.Abs(body.YawRateDeg) > 36f;
                // Wheeled vehicle with blown tire / crippled axle scraping rim against metal floor
                wheeledRimScrapeMetal = terrain.IsMetalFloor && !isTracked &&
                                             (trackAsymSlip || (p.MobilityHealth < 0.65f && (speedMag > 1.2f || pushingSpin)));
                bool isHardRockSurface = (terrain.IsHardStoneOrFloor || terrain.SurfaceKind == TerrainSurfaceKind.Paved) &&
                                         !terrain.IsMetalFloor && terrain.SnowDepth < 0.15f;
                // Steel tracks pivoting or turning hard on rock grind metallic sparks even without high lateral velocity
                stonePivotGrind = isHardRockSurface && isTracked && engineRunning && Mathf.Abs(body.YawRateDeg) > 30f;

                // D0) Shallow water wheel/track spin spray & choppy ripples when pushing or drifting in water (never dry dust!)
                if (terrain.IsWater && !terrain.IsDeepWater && activeTractionSlip && curTick - body.LastSurfaceSprayTick >= 7)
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
                if (terrain.IsWater ||
                    !(speedMag > 1.35f || activeTractionSlip || metalPivotGrind || stonePivotGrind || wheeledRimScrapeMetal)) return;

                bool isHardDryFloor = (terrain.IsHardStoneOrFloor || terrain.SurfaceKind == TerrainSurfaceKind.Paved) &&
                                      terrain.SnowDepth < 0.15f && terrain.RainRate < 0.25f;
                isWetHardFloor = (terrain.IsHardStoneOrFloor || terrain.SurfaceKind == TerrainSurfaceKind.Paved) &&
                                      terrain.SnowDepth < 0.15f && terrain.RainRate >= 0.25f;
                isLooseSurface = !terrain.IsHardStoneOrFloor &&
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
                if (!canEmitOnSurface) return;

                WeatherAtmosphere atmoSurf = VfxPrimitives.SampleAtmosphere(map);
                dustPal = (isHardDryFloor || isWetHardFloor)
                    ? VfxPalette.RoadMist
                    : VehicleDustPlumeRenderer.ResolveVfxGroundDustPalette(terrain, in atmoSurf);
                heavyMud = terrain.SurfaceKind == TerrainSurfaceKind.Mud && !isHardDryFloor && !isWetHardFloor;
                windSens = heavyMud ? 0.32f : (terrain.SurfaceKind == TerrainSurfaceKind.Snow ? 1.45f : 1.18f);
                // Longer-lived, wider horizontal ground dust trails (rain automatically dampens & shortens via RainWashout!)
                lifeSec = heavyMud ? 1.45f : (activeTractionSlip ? 3.55f : 2.95f);
                EmitSurfaceSpray(isHardRockSurface, isHardDryFloor, isBareIce);
                EmitFrontDust();
            }

            private void EmitSurfaceSpray(bool isHardRockSurface, bool isHardDryFloor, bool isBareIce)
            {
                int sprayInterval = (pushingSpin || drifting) ? 3
                    : (trackAsymSlip || metalPivotGrind || stonePivotGrind || wheeledRimScrapeMetal) ? 5
                    : (speedMag > 4.5f ? 7 : 11);
                if (curTick - body.LastSurfaceSprayTick < sprayInterval) return;
                body.LastSurfaceSprayTick = curTick;

                metalSparkSurface = terrain.IsMetalFloor && (isTracked || wheeledRimScrapeMetal);
                stoneTrackedGrind = isHardRockSurface && isTracked;
                stoneWheeledSlideSpark = isHardRockSurface && !isTracked &&
                                              ((drifting && (latAbs > 0.90f || p.MobilityHealth < 0.72f)) || trackAsymSlip);
                wetSparkMult = isWetHardFloor ? 0.50f : 1.0f;
                hardAlphaScale = (isHardDryFloor && terrain.IsMetalFloor && isTracked) ? 0.25f
                    : stoneTrackedGrind ? 0.40f
                    : isHardDryFloor ? 0.66f
                    : isBareIce ? 0.45f
                    : 1.0f;

                moveSign = body.ForwardSpeed < -0.10f ? -1f : 1f;
                if (pushingSpin) EmitWheelSpin();
                else EmitMovingTrail(sprayInterval);
            }

            private void EmitWheelSpin()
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

            private void EmitMovingTrail(int sprayInterval)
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

            private void EmitFrontDust()
            {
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
    }
}
