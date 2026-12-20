using UnityEngine;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class WheeledDriver
    {
        // Three alternating arcs rotate a wheeled hull around its parking spot.
        private static void AlignWheels(VehiclePhysicsBody body, VehiclePhysicsProfile p, float error,
            float decel, float grip, out float throttle, out float brake, out float steer)
        {
            int phase = Mathf.Abs(body.ParkingGear);
            float gear = Mathf.Sign(body.ParkingGear) * (phase == 2 ? -1f : 1f);
            float remaining = body.ParkingArcLeft;
            steer = gear * Mathf.Sign(error) * p.MaxSteerDeg;
            throttle = 0f;
            brake = 1f;
            float speed = Mathf.Abs(body.ForwardSpeed);
            if (remaining <= 1f)
            {
                if (speed < 0.05f && phase < 3) body.ParkingGear += (int)Mathf.Sign(body.ParkingGear);
                return;
            }
            if (Mathf.Abs(body.SteerAngleDeg - steer) > 3f) return;
            float distance = remaining * Mathf.Deg2Rad * p.MinTurnRadius;
            // Longer wheelbases can cover more ground at the same yaw rate.
            float parkingSpeed = Mathf.Clamp(p.MinTurnRadius * 0.25f, VehiclePhysicsEngine.BaseParkingSpeed, 3f);
            if (parkingSpeed > VehiclePhysicsEngine.BaseParkingSpeed)
                parkingSpeed = Mathf.Min(parkingSpeed, Mathf.Sqrt(VehiclePhysicsEngine.WheelGripLimit * grip * p.MinTurnRadius));
            float limit = Mathf.Min(parkingSpeed, Mathf.Sqrt(2f * decel * distance));
            if (speed < limit)
            {
                brake = 0f;
                throttle = gear * 0.5f;
            }
        }

        internal static void ComputeControls(
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            TerrainPhysicsSample terrainSample,
            bool noPreBrake,
            out float throttle,
            out float brake,
            out float desiredSteerDeg,
            out bool overdrive,
            out bool handbrake)
        {
            throttle = 0f;
            brake = 0f;
            desiredSteerDeg = 0f;
            overdrive = false;
            handbrake = false;

            // After passing the Full-Speed target point, blast straight ahead at 100% overdrive throttle
            // for several cells (refreshed on every new collision!) instead of turning back or braking immediately!
            if (body.CurrentLeg.FullSpeedArrival && body.PassedFullSpeedTarget)
            {
                overdrive = true;
                throttle = body.CurrentLeg.ForceReverse ? -1f : 1f;
                desiredSteerDeg = 0f;
                return;
            }

            float distToFinal = Vector2.Distance(body.Pos, body.CurrentLeg.DestPos);
            float speedAbs = Mathf.Abs(body.ForwardSpeed);
            float lookahead = Mathf.Clamp(2.1f + 0.42f * speedAbs, 1.9f, 7.2f);
            if (!noPreBrake && body.CurrentLeg.HasDestHeading && distToFinal < 7.0f)
            {
                lookahead = Mathf.Min(lookahead, Mathf.Lerp(1.45f, 2.25f, Mathf.InverseLerp(2.0f, 7.0f, distToFinal)));
            }
            Vector2 targetPt = body.Route.Advance(body, lookahead);

            Vector2 toTarget = targetPt - body.Pos;
            float distToTarget = toTarget.magnitude;
            bool isFinalLeg = body.Route.AtLastPoint;

            float targetAngle = distToTarget > 0.05f
                ? Mathf.Atan2(toTarget.x, toTarget.y) * Mathf.Rad2Deg
                : body.HeadingDeg;

            float terrainBrakeGrip = terrainSample.BrakeGrip;
            float effBrakeDecel = Mathf.Max(0.6f, p.MaxBrakeDecel * terrainBrakeGrip);
            float terrainLatGrip = terrainSample.CornerGrip;
            float wheelFinalHeadingErr = body.CurrentLeg.HasDestHeading
                ? Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg)
                : 0f;

            if (body.ParkingGear != 0)
            {
                AlignWheels(body, p, wheelFinalHeadingErr, effBrakeDecel, terrainLatGrip, out throttle, out brake, out desiredSteerDeg);
                return;
            }

            // Explicit or Auto-detected Reverse Driving for Wheeled Ackermann!
            // Includes smooth Bezier curve-in, terminal heading blend, terrain-aware braking/cornering & overshoot creep-forward!
            if (body.CurrentLeg.ForceReverse)
            {
                float rearHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + 180f);
                float rearAlphaDeg = Mathf.DeltaAngle(rearHeading, targetAngle);
                float absRearAlpha = Mathf.Abs(rearAlphaDeg);

                if (!noPreBrake && isFinalLeg)
                {
                    if (distToFinal <= 0.98f || (distToFinal <= 1.55f && absRearAlpha > 80f))
                    {
                        brake = 1f;
                        desiredSteerDeg = 0f;
                        return;
                    }

                    // Reverse overshoot recovery: if sand/snow carried the reversing car past DestPos,
                    // brake and gently Ackermann-drive FORWARD back into DestPos instead of looping!
                    bool overshotRev = distToFinal > 0.98f &&
                                       distToFinal <= 7.5f &&
                                       absRearAlpha > 110f &&
                                       (absRearAlpha > 150f || !body.CurrentLeg.HasDestHeading || Mathf.Abs(wheelFinalHeadingErr) <= 68f);
                    if (overshotRev)
                    {
                        if (body.ForwardSpeed < -0.25f)
                        {
                            brake = 1f;
                            desiredSteerDeg = 0f;
                            return;
                        }
                        float fwdAlpha = Mathf.DeltaAngle(body.HeadingDeg, targetAngle);
                        float curvFwd = (2f * Mathf.Sin(fwdAlpha * Mathf.Deg2Rad)) / Mathf.Max(1.6f, distToFinal);
                        desiredSteerDeg = Mathf.Clamp(Mathf.Atan(p.Wheelbase * curvFwd) * Mathf.Rad2Deg, -p.MaxSteerDeg, p.MaxSteerDeg);

                        float fwdSpd = Mathf.Max(0f, body.ForwardSpeed);
                        float fwdDesired = Mathf.Min(
                            Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.65f * Mathf.Max(0f, distToFinal - 0.15f))),
                            p.MaxReverseSpeed * 0.78f);
                        if (fwdSpd > fwdDesired + 0.12f)
                        {
                            brake = Mathf.Clamp01((fwdSpd - fwdDesired) / Mathf.Max(0.5f, effBrakeDecel * 0.35f));
                        }
                        else
                        {
                            throttle = Mathf.Clamp(distToFinal * 0.55f, 0.28f, 0.75f);
                        }
                        return;
                    }
                }

                if (body.ForwardSpeed > 0.30f)
                {
                    brake = 1f;
                    desiredSteerDeg = 0f;
                    return;
                }

                // Smooth terminal heading blend while backing into the final 2.8 cells on small angles
                if (!noPreBrake && isFinalLeg && body.CurrentLeg.HasDestHeading && distToFinal <= 2.8f && Mathf.Abs(wheelFinalHeadingErr) <= 55f)
                {
                    float alignBlend = Mathf.InverseLerp(2.8f, 0.75f, distToFinal);
                    float destRearAngle = VehicleHeadingEngine.ClampAngle360(body.CurrentLeg.DestHeadingDeg + 180f);
                    float blendedRear = Mathf.LerpAngle(targetAngle, destRearAngle, alignBlend);
                    rearAlphaDeg = Mathf.DeltaAngle(rearHeading, blendedRear);
                    absRearAlpha = Mathf.Abs(rearAlphaDeg);
                }

                float ldRev = Mathf.Max(1.6f, distToTarget);
                float revCurv;
                if (absRearAlpha > 80f)
                {
                    // Reverse Ackermann: negative steer swings rear clockwise (same sign as -rearAlpha)
                    desiredSteerDeg = -Mathf.Sign(rearAlphaDeg == 0f ? 1f : rearAlphaDeg) * p.MaxSteerDeg;
                    revCurv = Mathf.Tan(p.MaxSteerDeg * Mathf.Deg2Rad) / Mathf.Max(0.8f, p.Wheelbase);
                }
                else
                {
                    revCurv = (2f * Mathf.Sin(rearAlphaDeg * Mathf.Deg2Rad)) / ldRev;
                    desiredSteerDeg = Mathf.Clamp(-Mathf.Atan(p.Wheelbase * revCurv) * Mathf.Rad2Deg, -p.MaxSteerDeg, p.MaxSteerDeg);
                }

                float absRevCurv = Mathf.Abs(revCurv);
                float revCornerMaxSpd = absRevCurv > 0.02f
                    ? Mathf.Sqrt((p.LateralFriction * terrainLatGrip * 0.54f) / absRevCurv)
                    : p.MaxReverseSpeed;
                revCornerMaxSpd = Mathf.Clamp(revCornerMaxSpd, p.MaxReverseSpeed * 0.28f, p.MaxReverseSpeed);

                float absRevSpd = Mathf.Abs(Mathf.Min(0f, body.ForwardSpeed));
                float revSlipExtra = Mathf.Abs(body.LateralSpeed) > 0.35f ? Mathf.Abs(body.LateralSpeed) * 0.50f : 0f;
                float stopDist = (absRevSpd * absRevSpd) / Mathf.Max(0.5f, 2f * effBrakeDecel * 0.70f) + 0.26f + revSlipExtra;
                bool passedDest = isFinalLeg && absRearAlpha > 100f && distToFinal < 1.55f;
                if (passedDest || (!noPreBrake && isFinalLeg && distToFinal <= stopDist))
                {
                    float desiredSpd = passedDest
                        ? 0f
                        : Mathf.Min(Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.64f * Mathf.Max(0f, distToFinal - 0.12f))), revCornerMaxSpd);
                    if (absRevSpd > desiredSpd + 0.12f)
                    {
                        brake = Mathf.Clamp01((absRevSpd - desiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.32f));
                    }
                    else if (!passedDest && distToFinal > 0.35f)
                    {
                        throttle = -Mathf.Clamp01(distToFinal * 0.52f);
                    }
                    else
                    {
                        brake = 1f;
                    }
                }
                else if (absRevSpd > revCornerMaxSpd + 0.25f)
                {
                    brake = Mathf.Clamp01((absRevSpd - revCornerMaxSpd) * 0.48f);
                }
                else
                {
                    throttle = -Mathf.Clamp01((revCornerMaxSpd - absRevSpd) * 0.6f + 0.35f);
                }
                return;
            }

            float alphaDeg = Mathf.DeltaAngle(body.HeadingDeg, targetAngle);
            float absAlpha = Mathf.Abs(alphaDeg);

            if (!noPreBrake && isFinalLeg)
            {
                if (VehicleDriver.UpdatePhysicalDriftInputs(body, p, isFinalLeg, distToFinal, out throttle, out brake, out desiredSteerDeg, out handbrake))
                {
                    return;
                }
                // Generous arrival deadband for Wheeled vehicles: park cleanly without K-turn shuffling!
                float stopRadius = body.CurrentLeg.HasDestHeading && !body.CurrentLeg.AllowCollision ? 0.72f : 0.98f;
                if (distToFinal <= stopRadius || (distToFinal <= 1.55f && absAlpha > 80f) || body.CompletedArrivalDrift)
                {
                    brake = 1f;
                    desiredSteerDeg = 0f;
                    return;
                }

                // Overshoot straight-back reverse recovery: if sand/snow/ice carried the car past DestPos,
                // brake and smoothly Ackermann-reverse straight back instead of looping a full circle!
                bool overshotFinal = distToFinal > 0.98f &&
                                     distToFinal <= 7.5f &&
                                     absAlpha > 110f &&
                                     (!body.CurrentLeg.HasDestHeading || Mathf.Abs(wheelFinalHeadingErr) <= 68f);
                if (overshotFinal)
                {
                    if (body.ForwardSpeed > 0.25f)
                    {
                        brake = 1f;
                        desiredSteerDeg = 0f;
                        return;
                    }

                    float rearHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + 180f);
                    float rearAlphaDeg = Mathf.DeltaAngle(rearHeading, targetAngle);
                    float ldRev = Mathf.Max(1.6f, distToFinal);
                    float curvRev = (2f * Mathf.Sin(rearAlphaDeg * Mathf.Deg2Rad)) / ldRev;
                    desiredSteerDeg = Mathf.Clamp(-Mathf.Atan(p.Wheelbase * curvRev) * Mathf.Rad2Deg, -p.MaxSteerDeg, p.MaxSteerDeg);

                    float absRevSpd = Mathf.Abs(Mathf.Min(0f, body.ForwardSpeed));
                    float revDesiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.65f * Mathf.Max(0f, distToFinal - 0.15f)));
                    revDesiredSpd = Mathf.Min(revDesiredSpd, p.MaxReverseSpeed * 0.78f);
                    if (absRevSpd > revDesiredSpd + 0.12f)
                    {
                        brake = Mathf.Clamp01((absRevSpd - revDesiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.35f));
                    }
                    else
                    {
                        throttle = -Mathf.Clamp(distToFinal * 0.55f, 0.28f, 0.78f);
                    }
                    return;
                }
            }

            // Leave a reversing turn only when the forward arc fits.
            if (body.ReverseLockTicks > 0)
            {
                bool fits = !isFinalLeg || distToFinal >= 2f * p.MinTurnRadius * Mathf.Sin(absAlpha * Mathf.Deg2Rad);
                if (absAlpha < 46f && fits)
                    body.ReverseLockTicks = 0;
                else if (fits || absAlpha >= 72f)
                    body.ReverseLockTicks--;
            }
            if (body.ReverseLockTicks == 0 &&
                ((absAlpha > 105f && distToTarget < Mathf.Max(13.5f, p.MinTurnRadius * 2f)) ||
                 (!noPreBrake && isFinalLeg && absAlpha > 72f && distToFinal < p.MinTurnRadius * 1.65f)))
                body.ReverseLockTicks = 75;

            if (body.ReverseLockTicks > 0)
            {
                if (body.ForwardSpeed > 0.35f)
                {
                    brake = 1f;
                    desiredSteerDeg = 0f;
                }
                else
                {
                    desiredSteerDeg = -Mathf.Sign(alphaDeg == 0f ? 1f : alphaDeg) * p.MaxSteerDeg;
                    float stopDist = (body.ForwardSpeed * body.ForwardSpeed) / Mathf.Max(0.5f, 2f * p.MaxBrakeDecel * 0.8f) + 0.25f;
                    if (!noPreBrake && isFinalLeg && distToFinal < stopDist && absAlpha > 140f)
                    {
                        brake = 1f;
                    }
                    else
                    {
                        throttle = -0.90f;
                    }
                }
                return;
            }

            // Pure Pursuit steering with smooth terminal heading alignment on small-angle roll-in
            float alignDistance = body.Route.Count == 1 ? 4.2f : 2.8f;
            if (!noPreBrake && isFinalLeg && body.CurrentLeg.HasDestHeading && distToFinal <= alignDistance && Mathf.Abs(wheelFinalHeadingErr) <= 55f)
            {
                float alignBlend = Mathf.InverseLerp(alignDistance, 0.75f, distToFinal);
                float blendedAngle = Mathf.LerpAngle(targetAngle, body.CurrentLeg.DestHeadingDeg, alignBlend);
                alphaDeg = Mathf.DeltaAngle(body.HeadingDeg, blendedAngle);
                absAlpha = Mathf.Abs(alphaDeg);
            }

            float ld = Mathf.Max(1.4f, distToTarget);
            // Steer into the outgoing segment before a distant waypoint pulls us wide of the corner.
            if (!body.CurrentLeg.AllowCollision && !body.CurrentLeg.FullSpeedArrival &&
                body.CurrentLeg.TargetThing == null && (body.Route.LocalDetour || !isFinalLeg))
                ld = Mathf.Min(ld, Mathf.Max(lookahead, p.MinTurnRadius));
            if (body.EnteringQueuedTurn)
            {
                if (absAlpha < 12f)
                    body.EnteringQueuedTurn = false;
                else
                    ld = Mathf.Min(ld, lookahead);
            }
            float curvature;
            if (absAlpha > 82f)
            {
                desiredSteerDeg = Mathf.Sign(alphaDeg == 0f ? 1f : alphaDeg) * p.MaxSteerDeg;
                curvature = Mathf.Tan(p.MaxSteerDeg * Mathf.Deg2Rad) / Mathf.Max(0.8f, p.Wheelbase);
            }
            else
            {
                float alphaRad = alphaDeg * Mathf.Deg2Rad;
                curvature = (2f * Mathf.Sin(alphaRad)) / ld;
                float steerRad = Mathf.Atan(p.Wheelbase * curvature);
                desiredSteerDeg = Mathf.Clamp(steerRad * Mathf.Rad2Deg, -p.MaxSteerDeg, p.MaxSteerDeg);
            }

            if (body.CurrentLeg.FullSpeedArrival)
            {
                overdrive = true;
                throttle = 1f;
                return;
            }

            float absCurv = Mathf.Abs(curvature);
            float cornerMaxSpd = absCurv > 0.02f
                ? Mathf.Sqrt((p.LateralFriction * terrainLatGrip * 0.54f) / absCurv)
                : p.MaxSpeed;
            cornerMaxSpd = Mathf.Clamp(cornerMaxSpd, p.MaxSpeed * 0.24f, p.MaxSpeed);
            // Limit cornering by the same lateral acceleration that starts tire slip.
            if (absCurv > 0.02f)
                cornerMaxSpd = Mathf.Min(cornerMaxSpd, Mathf.Sqrt(VehiclePhysicsEngine.WheelGripLimit * terrainLatGrip / absCurv));

            if (isFinalLeg && !noPreBrake && body.Route.Count == 1 && body.CurrentLeg.HasDestHeading &&
                distToFinal < 10f && Mathf.Abs(wheelFinalHeadingErr) > 10f)
                cornerMaxSpd = Mathf.Min(cornerMaxSpd, 4f);

            if (!noPreBrake)
            {
                float fwdPos = Mathf.Max(0f, body.ForwardSpeed);
                float slipExtra = Mathf.Abs(body.LateralSpeed) > 0.35f ? Mathf.Abs(body.LateralSpeed) * 0.55f : 0f;
                float brakingDist = (fwdPos * fwdPos) / Mathf.Max(0.5f, 2f * effBrakeDecel * 0.70f) + 0.26f + slipExtra;

                if (isFinalLeg && distToFinal <= brakingDist)
                {
                    // Only skip pre-braking when the optional experimental handbrake arrival drift is enabled
                    bool pendingLargeDrift = SmoothVehicleMod.Settings.enableArrivalHandbrakeDrift &&
                                             body.CurrentLeg.HasDestHeading &&
                                             Mathf.Abs(wheelFinalHeadingErr) >= 55f &&
                                             fwdPos >= 2.05f &&
                                             distToFinal > 1.25f;
                    if (pendingLargeDrift)
                    {
                        throttle = 0.65f;
                        return;
                    }

                    float desiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.64f * Mathf.Max(0f, distToFinal - 0.12f)));
                    desiredSpd = Mathf.Min(desiredSpd, cornerMaxSpd);
                    if (body.ForwardSpeed > desiredSpd + 0.12f)
                    {
                        brake = Mathf.Clamp01((body.ForwardSpeed - desiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.32f));
                    }
                    else if (distToFinal > 0.25f)
                    {
                        throttle = Mathf.Clamp01(distToFinal * 0.52f);
                    }
                    else
                    {
                        brake = 1f;
                    }
                    return;
                }
            }

            if (body.ForwardSpeed > cornerMaxSpd + 0.35f)
            {
                brake = Mathf.Clamp01((body.ForwardSpeed - cornerMaxSpd) * 0.45f);
            }
            else
            {
                throttle = Mathf.Clamp01((cornerMaxSpd - body.ForwardSpeed) * 0.6f + 0.35f);
            }
        }
    }
}
