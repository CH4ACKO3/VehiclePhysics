using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using UnityEngine;
using Vehicles;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class VehiclePhysicsEngine
    {
        internal static void PreviewMotion(VehiclePawn v, VehiclePhysicsBody scratch, int tick, DrivingControls controls)
        {
            var step = new MotionStep(v, scratch, scratch.Profile, scratch.CachedStationaryTerrain, controls, tick, true, false);
            step.Preview();
        }

        // One tick's proposed pose. Keep the profile and terrain snapshots local to this step.
        private ref partial struct MotionStep
        {
            private const float OverdriveSpeed = 1.18f;
            private const float ReverseTolerance = 1.05f;
            private readonly VehiclePawn vehicle;
            private readonly VehiclePhysicsBody body;
#if NETFRAMEWORK
            private readonly VehiclePhysicsProfile p;
            private readonly TerrainPhysicsSample terrainSample;
#else
            private readonly ref readonly VehiclePhysicsProfile p;
            private readonly ref readonly TerrainPhysicsSample terrainSample;
#endif
            private readonly int curTick;
            private readonly bool manual;
            private readonly bool passiveCoasting;
            private DrivingControls controls;
            private float nextHeading;
            private Vector2 right, forward, proposedPos;

            internal MotionStep(VehiclePawn vehicle, VehiclePhysicsBody body, in VehiclePhysicsProfile profile,
                in TerrainPhysicsSample terrain, DrivingControls controls, int tick, bool manual, bool passiveCoasting)
            {
                this.vehicle = vehicle;
                this.body = body;
#if NETFRAMEWORK
                p = profile;
                terrainSample = terrain;
#else
                p = ref profile;
                terrainSample = ref terrain;
#endif
                this.controls = controls;
                curTick = tick;
                this.manual = manual;
                this.passiveCoasting = passiveCoasting;
            }

            internal void Integrate(float prevFwdSpeed)
            {
                UpdateSubmersion();
                if (!SmoothVehicleMod.Settings.enableTerrainEffects) body.LastFoliageDrag = 0f;
                float friction = SmoothVehicleMod.Settings.groundFriction;
                float totalDragMult = terrainSample.RollingDragMult + body.LastFoliageDrag;
                float engineTopSpeed = (controls.Overdrive ? p.MaxSpeed * OverdriveSpeed : p.MaxSpeed) * terrainSample.MaxSpeedMult;

                ApplyWaterFlow();
                AdvanceMotion(friction, totalDragMult, engineTopSpeed);

                float realLongAccelForPower = (body.ForwardSpeed - prevFwdSpeed) / FixedDt;
                bool engineRunning = UpdateMovingEnginePower(vehicle, body, p, controls.Throttle, controls.Brake, controls.Overdrive, totalDragMult, realLongAccelForPower, engineTopSpeed);
                body.Velocity = forward * body.ForwardSpeed + right * body.LateralSpeed;
                proposedPos = body.Pos + body.Velocity * FixedDt;

                if ((curTick & 63) == 0)
                {
                    body.PruneRecentHitsIfLarge(curTick);
                }

                // Load-responsive exhaust, damaged-engine smoke/sparks, snow/mud/rain spray & dynamic engine audio
                VehicleVfxAndAudio.TickVehicleAtmosphere(vehicle, body, p, terrainSample, right, forward, curTick, engineRunning);
                EmitWake();
                if (SmoothVehicleMod.Settings.enableSuspensionRecoil)
                {
                    float realLongAccel = (body.ForwardSpeed - prevFwdSpeed) / FixedDt;
                    if (Mathf.Abs(realLongAccel) > 1.2f)
                    {
                        body.SuspensionVel -= forward * (realLongAccel * 0.009f);
                    }
                }
            }

            private void AdvanceMotion(float friction, float drag, float topSpeed)
            {
                UpdateHeading();
                UpdateForwardSpeed(friction, drag, topSpeed);
                UpdateLateralSpeed(friction);
            }

            // The preview owns its scratch body. Never run contacts, effects or game callbacks here.
            internal void Preview()
            {
                AdvanceMotion(SmoothVehicleMod.Settings.groundFriction,
                    terrainSample.RollingDragMult + body.LastFoliageDrag, p.MaxSpeed * terrainSample.MaxSpeedMult);
                body.Velocity = forward * body.ForwardSpeed + right * body.LateralSpeed;
                body.Pos += body.Velocity * FixedDt;
                body.HeadingDeg = nextHeading;
            }

            private void UpdateSubmersion()
            {
                if (terrainSample.IsDeepWater || (body.BoggedInDeepWater && !SmoothVehicleMod.Settings.TerrainGripActive &&
                    VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, body.Pos, p.DriveType).IsDeepWater))
                {
                    if (!body.BoggedInDeepWater)
                    {
                        body.BoggedInDeepWater = true;
                        if (body.HasActiveOrder) body.BrakingToHalt = true;
                        body.HasActiveOrder = false;
                        body.DriftPhase = ArrivalDriftPhase.None;
                        body.QueuedLegs.Clear();
                        body.OverrideCrushThingIds.Clear();
                        if (vehicle.Map != null)
                        {
                            Vector3 wp3 = new Vector3(body.Pos.x, 0f, body.Pos.y);
                            float span = Mathf.Max(p.HalfWidth, p.HalfLength) * 2f;
                            FleckMaker.WaterSplash(wp3, vehicle.Map, 3.8f, 4.0f);
                            VfxPrimitives.EmitWaterRipple(vehicle.Map, body.Pos, Vector2.zero, span * 0.72f, span * 2.40f, 2.65f, 0.29f);
                            VfxPrimitives.EmitWaterRipple(vehicle.Map, body.Pos, Vector2.zero, span * 0.58f, span * 1.95f, 2.35f, 0.22f, delaySec: 0.22f);
                            VehicleVfxAndAudio.PlayWaterSplashSound(vehicle, wp3, Mathf.Abs(body.ForwardSpeed), deepPlunge: true);
                        }
                    }
                    controls.Throttle = 0f;
                    if (!passiveCoasting)
                    {
                        controls.Brake = 0.75f;
                    }
                }
                else if (body.BoggedInDeepWater)
                {
                    body.BoggedInDeepWater = false;
                }
            }

            private void ApplyWaterFlow()
            {
                if (terrainSample.IsWater && body.DriftPhase != ArrivalDriftPhase.None)
                {
                    body.DriftPhase = ArrivalDriftPhase.None;
                    body.DriftFlickTicks = 0;
                    controls.HandbrakeDrift = false;
                }

                // Flowing river current push (WaterMovingShallow / WaterMovingChestDeep):
                // Scaled gently by mass & riverbed traction, capped strictly below engine thrust so vehicles can ALWAYS
                // drive upstream (just noticeably slower upstream than downstream, with subtle sideways drift when crossing).
                if (terrainSample.IsWater && vehicle.Map?.waterInfo != null &&
                    (body.HasActiveOrder || body.BoggedInDeepWater || body.Velocity.sqrMagnitude > 0.04f))
                {
                    Vector3 flow3 = vehicle.Map.waterInfo.GetWaterMovement(new Vector3(body.Pos.x, 0f, body.Pos.y));
                    if (flow3.sqrMagnitude > 0.0001f)
                    {
                        VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 wRight, out Vector2 wFwd);
                        Vector2 rawFlow = new Vector2(flow3.x, flow3.z);
                        float rawMag = rawFlow.magnitude;
                        if (rawMag > 1.35f)
                        {
                            rawFlow *= 1.35f / rawMag;
                        }
                        float massTon = Mathf.Max(0.25f, p.EffectiveMassKg / 1000f);
                        float driveResist = p.DriveType == VehicleDriveType.Tracked ? 0.55f : 0.85f;
                        float flowAccelScale = Mathf.Clamp((0.85f * driveResist) / Mathf.Pow(massTon, 0.52f), 0.08f, 0.72f);
                        Vector2 flowAccel = rawFlow * flowAccelScale;
                        if (!terrainSample.IsDeepWater)
                        {
                            float maxShallowPush = Mathf.Max(0.18f, p.MaxAccel * 0.24f);
                            float pushMag = flowAccel.magnitude;
                            if (pushMag > maxShallowPush)
                            {
                                flowAccel *= maxShallowPush / pushMag;
                            }
                        }
                        body.ForwardSpeed += Vector2.Dot(flowAccel, wFwd) * FixedDt;
                        body.LateralSpeed += Vector2.Dot(flowAccel, wRight) * FixedDt;
                    }
                }
            }

            private void UpdateHeading()
            {
                float asymPullDegPerSec = 0f;
                float asym = p.MobilityAsymmetry;
                if (!passiveCoasting && Mathf.Abs(asym) > 0.08f && Mathf.Abs(body.ForwardSpeed) > 0.35f)
                {
                    float spdSign = Mathf.Sign(body.ForwardSpeed);
                    float pullStrength = p.DriveType == VehicleDriveType.Tracked ? 26f : 18f;
                    asymPullDegPerSec = -asym * spdSign * Mathf.Clamp(Mathf.Abs(body.ForwardSpeed) / 3.5f, 0.25f, 1.15f) * pullStrength;
                }

                if (passiveCoasting)
                {
                    body.YawRateDeg = Mathf.MoveTowards(body.YawRateDeg, 0f, 115f * FixedDt);
                }
                else if (p.DriveType == VehicleDriveType.Tracked)
                {
                    float turnSideHealth = controls.YawRate >= 0f ? p.LeftMobilityHealth : p.RightMobilityHealth;
                    float effectiveDesiredYaw = controls.YawRate * Mathf.Lerp(0.45f, 1.0f, turnSideHealth) + asymPullDegPerSec;
                    float maxDvYaw = p.MaxYawAccelDeg * (controls.HandbrakeDrift ? 1.55f : 1.0f) * FixedDt;
                    body.YawRateDeg = Mathf.MoveTowards(body.YawRateDeg, effectiveDesiredYaw, maxDvYaw);
                }
                else
                {
                    float maxSteerStep = p.SteerSlewDegPerSec * (controls.HandbrakeDrift ? 1.6f : 1.0f) * FixedDt;
                    body.SteerAngleDeg = Mathf.MoveTowards(body.SteerAngleDeg, Mathf.Clamp(controls.Steering, -p.MaxSteerDeg, p.MaxSteerDeg), maxSteerStep);
                    // Under handbrake drift, use world speed so the tail swings freely even while wheels slip sideways
                    float steerSpeedRef = controls.HandbrakeDrift ? Mathf.Max(body.ForwardSpeed, body.Velocity.magnitude * 0.85f) : body.ForwardSpeed;
                    float omegaRad = (steerSpeedRef / Mathf.Max(0.8f, p.Wheelbase)) * Mathf.Tan(body.SteerAngleDeg * Mathf.Deg2Rad);
                    float maxYawCap = controls.HandbrakeDrift ? p.MaxYawRateDeg * 1.45f : p.MaxYawRateDeg;
                    float omegaDeg = Mathf.Clamp(omegaRad * Mathf.Rad2Deg * (controls.HandbrakeDrift ? 1.35f : 1f) + asymPullDegPerSec, -maxYawCap, maxYawCap);
                    float maxDvYaw = p.MaxYawAccelDeg * (controls.HandbrakeDrift ? 1.6f : 1.0f) * FixedDt;
                    body.YawRateDeg = Mathf.MoveTowards(body.YawRateDeg, omegaDeg, maxDvYaw);
                }

                nextHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + body.YawRateDeg * FixedDt);
                VehicleOBBCollision.ComputeObbAxes(nextHeading, out right, out forward);

                // Project carried momentum into the new hull frame during a slide.
                bool wasSliding = controls.HandbrakeDrift || Mathf.Abs(body.LateralSpeed) > 0.72f;
                if (wasSliding && !passiveCoasting && body.Velocity.sqrMagnitude > 0.04f)
                {
                    float worldCarry = controls.HandbrakeDrift ? 0.92f : 0.45f;
                    Vector2 carriedWorldVel = body.Velocity;
                    float projFwd = Vector2.Dot(carriedWorldVel, forward);
                    float projLat = Vector2.Dot(carriedWorldVel, right);
                    body.ForwardSpeed = Mathf.Lerp(body.ForwardSpeed, projFwd, worldCarry);
                    body.LateralSpeed = Mathf.Lerp(body.LateralSpeed, projLat, worldCarry);
                }
            }

            private void UpdateForwardSpeed(float friction, float totalDragMult, float maxSpd)
            {
                float maxRevSpd = p.MaxReverseSpeed * terrainSample.MaxSpeedMult;
                float thrustScale = controls.Overdrive ? 1.28f : 1f;
                float top = p.MaxSpeed * terrainSample.MaxSpeedMult;
                float braking = p.MaxBrakeDecel * terrainSample.BrakeGrip;
                float unrestricted = body.ForwardSpeed < 0f ? ReverseTolerance : controls.Overdrive ? OverdriveSpeed : 1f;
                float speedLimit = passiveCoasting ? unrestricted : SpeedZones.DrivingLimit(vehicle, body, body.Pos,
                    forward, body.ForwardSpeed < 0f ? maxRevSpd : top, braking, unrestricted);
                if (speedLimit < unrestricted)
                {
                    // Ease down to a lower setting without cancelling momentum in one tick.
                    float decel = braking * FixedDt;
                    maxSpd = Mathf.Min(maxSpd, Mathf.Max(top * speedLimit, body.ForwardSpeed - decel));
                    maxRevSpd = Mathf.Min(maxRevSpd, Mathf.Max(maxRevSpd * Mathf.Min(1f, speedLimit), -body.ForwardSpeed - decel));
                }
                float accelCmd = 0f;
                if (controls.Brake > 0.01f)
                {
                    float brakeGrip = terrainSample.BrakeGrip * (controls.HandbrakeDrift ? 0.78f : 1.0f);
                    float decel = p.MaxBrakeDecel * controls.Brake * brakeGrip;
                    if (Mathf.Abs(body.ForwardSpeed) <= decel * FixedDt)
                    {
                        body.ForwardSpeed = 0f;
                    }
                    else
                    {
                        accelCmd -= Mathf.Sign(body.ForwardSpeed) * decel;
                    }
                }
                else if (Mathf.Abs(controls.Throttle) > 0.01f)
                {
                    float limit = controls.Throttle > 0f ? maxSpd : maxRevSpd;
                    float dir = Mathf.Sign(controls.Throttle);
                    if (dir * body.ForwardSpeed < limit)
                    {
                        float sputterMult = 1f;
                        if (p.EngineHealth < 0.38f)
                        {
                            float wave = Mathf.Sin(curTick * 0.34f + vehicle.thingIDNumber * 1.7f);
                            if (wave < -0.35f)
                            {
                                sputterMult = Mathf.Lerp(0.32f, 0.85f, p.EngineHealth / 0.38f);
                            }
                        }
                        if (body.RecoilThrottleDipTicks > 0)
                        {
                            sputterMult *= 0.25f;
                        }
                        accelCmd += controls.Throttle * p.MaxAccel * thrustScale * sputterMult *
                            VehicleCrewEffects.DrivingRate(vehicle) * Mathf.Clamp(terrainSample.LateralGripMult, 0.65f, 1.10f);
                    }
                }

                if (Mathf.Abs(body.ForwardSpeed) > 0.001f)
                {
                    float rollingDrag = Mathf.Abs(controls.Throttle) <= 0.05f
                        ? terrainSample.RollingDragMult * friction + body.LastFoliageDrag
                        : totalDragMult;
                    float drag = (p.RollingDrag * rollingDrag) + p.QuadDrag * body.ForwardSpeed * body.ForwardSpeed;
                    if (Mathf.Abs(controls.Throttle) > 0.05f && controls.Brake <= 0.01f && vehicle.CanMoveFinal)
                    {
                        float activeLimit = controls.Throttle > 0f ? maxSpd : maxRevSpd;
                        if (Mathf.Sign(controls.Throttle) * body.ForwardSpeed < activeLimit * 0.65f)
                        {
                            drag = Mathf.Min(drag, Mathf.Abs(accelCmd) * 0.55f);
                        }
                    }
                    float dragDv = drag * FixedDt;
                    if (controls.Brake > 0.01f && Mathf.Abs(body.ForwardSpeed) <= dragDv + Mathf.Abs(accelCmd) * FixedDt)
                    {
                        body.ForwardSpeed = 0f;
                        accelCmd = 0f;
                    }
                    else if (Mathf.Abs(accelCmd) < 0.05f && Mathf.Abs(body.ForwardSpeed) <= dragDv)
                    {
                        body.ForwardSpeed = 0f;
                    }
                    else
                    {
                        accelCmd -= Mathf.Sign(body.ForwardSpeed) * drag;
                    }
                }

                body.ForwardSpeed += accelCmd * FixedDt;
                float clampMaxFwd = passiveCoasting ? Mathf.Max(maxSpd, 10f) : maxSpd;
                float clampMaxRev = passiveCoasting ? Mathf.Max(maxRevSpd, 10f) : maxRevSpd * (speedLimit < unrestricted ? 1f : ReverseTolerance);
                body.ForwardSpeed = Mathf.Clamp(body.ForwardSpeed, -clampMaxRev, clampMaxFwd);
                body.Reversing = body.ForwardSpeed < -0.15f;
            }

            private void UpdateLateralSpeed(float friction)
            {
                float speedAbsForDrift = Mathf.Abs(body.ForwardSpeed);
                if (!passiveCoasting && !controls.HandbrakeDrift && speedAbsForDrift > 1.6f && Mathf.Abs(body.YawRateDeg) > 10f)
                {
                    float omegaRad = body.YawRateDeg * Mathf.Deg2Rad;
                    float centAcc = -body.ForwardSpeed * omegaRad;
                    float gripLimit = (p.DriveType == VehicleDriveType.Wheeled ? WheelGripLimit : 3.55f) * terrainSample.LateralGripMult * friction;
                    float excessCent = Mathf.Abs(centAcc) - gripLimit;
                    if (excessCent > 0f)
                    {
                        float slipGain = p.DriveType == VehicleDriveType.Wheeled ? 1.55f : 1.15f;
                        body.LateralSpeed = Mathf.Clamp(
                            body.LateralSpeed + Mathf.Sign(centAcc) * excessCent * slipGain * FixedDt,
                            -5.5f,
                            5.5f);
                    }
                }

                // Kinetic sliding lateral friction (lowered when handbrake-locked or already drifting)
                bool isDrifting = controls.HandbrakeDrift || Mathf.Abs(body.LateralSpeed) > 0.65f;
                float latFrictionMult = passiveCoasting ? 0.35f : (controls.HandbrakeDrift ? 0.44f : (isDrifting ? 0.54f : 1.0f));
                float latDamp = p.LateralFriction * latFrictionMult * terrainSample.LateralGripMult * friction * FixedDt;
                if (Mathf.Abs(body.LateralSpeed) <= latDamp) body.LateralSpeed = 0f;
                else body.LateralSpeed -= Mathf.Sign(body.LateralSpeed) * latDamp;
            }

            private void EmitWake()
            {
                if (terrainSample.IsWater && vehicle.Map != null)
                {
                    float spdSq = body.Velocity.sqrMagnitude;
                    float yawAbs = Mathf.Abs(body.YawRateDeg);
                    bool movingOrTurning = spdSq > 0.08f || yawAbs > 16f;

                    Vector2 riverDrift = Vector2.zero;
                    if (vehicle.Map.waterInfo != null)
                    {
                        Vector3 flow3 = vehicle.Map.waterInfo.GetWaterMovement(new Vector3(body.Pos.x, 0f, body.Pos.y));
                        riverDrift = new Vector2(flow3.x, flow3.z) * 0.55f;
                    }

                    if (movingOrTurning)
                    {
                        float spd = Mathf.Sqrt(spdSq);
                        int splashInterval = spd > 4.0f ? 7 : (spd > 1.8f ? 10 : 14);
                        if (curTick - body.LastSplashTick >= splashInterval)
                        {
                            body.LastSplashTick = curTick;
                            float hullSpan = Mathf.Max(p.HalfWidth, p.HalfLength) * 2f;
                            float moveSign = body.ForwardSpeed < -0.15f ? -1f : 1f;
                            float sideSign = ((curTick / splashInterval) & 1) == 0 ? 1f : -1f;

                            // Bow wave expanding concentric ripple (forms a natural Kelvin V-wake as the hull advances!)
                            Vector2 bowPos = body.Pos + forward * (moveSign * p.HalfLength * 0.65f);
                            float bowStart = Mathf.Clamp(p.HalfWidth * 1.18f, 0.95f, 2.5f);
                            float bowEnd = Mathf.Clamp(hullSpan * 1.38f + spd * 0.48f, 2.7f, 7.2f);
                            float bowLife = Mathf.Clamp(1.95f + spd * 0.16f, 1.95f, 2.85f);
                            float bowAlpha = Mathf.Clamp(0.16f + spd * 0.022f + (yawAbs > 24f ? 0.03f : 0f), 0.16f, 0.26f);
                            VfxPrimitives.EmitWaterRipple(
                                vehicle.Map, bowPos, riverDrift + body.Velocity * 0.05f,
                                bowStart, bowEnd, bowLife, bowAlpha);

                            // Alternating flank / stern wake ripple expanding outward from each side
                            Vector2 flankPos = body.Pos - forward * (moveSign * p.HalfLength * 0.25f) + right * (sideSign * p.HalfWidth * 0.72f);
                            float flankStart = Mathf.Clamp(p.HalfWidth * 0.78f, 0.72f, 1.85f);
                            float flankEnd = Mathf.Clamp(hullSpan * 1.12f + spd * 0.38f, 2.3f, 5.8f);
                            VfxPrimitives.EmitWaterRipple(
                                vehicle.Map, flankPos, riverDrift + right * (sideSign * 0.14f),
                                flankStart, flankEnd, bowLife * 0.94f, bowAlpha * 0.80f, delaySec: 0.08f);

                            // 3D splash droplets + water wade sound
                            float splashSize = Mathf.Clamp(1.1f + spd * 0.35f + p.HalfWidth * 0.45f, 1.2f, 3.6f);
                            float splashVel = Mathf.Clamp(1.4f + spd * 0.45f, 1.4f, 4.5f);
                            Vector2 sp = body.Pos + right * (sideSign * p.HalfWidth * 0.72f) + forward * (moveSign * p.HalfLength * 0.42f);
                            Vector3 sp3 = new Vector3(sp.x, 0f, sp.y);
                            FleckMaker.WaterSplash(sp3, vehicle.Map, splashSize, splashVel);
                            VehicleVfxAndAudio.PlayWaterSplashSound(vehicle, sp3, spd, deepPlunge: terrainSample.IsDeepWater);
                        }
                    }
                    else if (riverDrift.sqrMagnitude > 0.015f && curTick - body.LastSplashTick >= 36)
                    {
                        // Gentle downstream wake rings when parked in a flowing river
                        body.LastSplashTick = curTick;
                        float hullSpan = Mathf.Max(p.HalfWidth, p.HalfLength) * 2f;
                        VfxPrimitives.EmitWaterRipple(
                            vehicle.Map, body.Pos, riverDrift * 0.88f,
                            hullSpan * 0.68f, hullSpan * 1.52f, 2.65f, 0.13f);
                    }
                }
            }
        }
    }
}
