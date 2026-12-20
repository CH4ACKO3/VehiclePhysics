using UnityEngine;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class TrackedDriver
    {
        internal static void ComputeControls(
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            TerrainPhysicsSample terrainSample,
            bool noPreBrake,
            out float throttle,
            out float brake,
            out float desiredYawRate,
            out bool overdrive,
            out bool handbrake)
        {
            throttle = 0f;
            brake = 0f;
            desiredYawRate = 0f;
            overdrive = false;
            handbrake = false;

            // After passing the Full-Speed target point, blast straight ahead at 100% overdrive throttle
            // for several cells (refreshed on every new collision!) instead of turning back or braking immediately!
            if (body.CurrentLeg.FullSpeedArrival && body.PassedFullSpeedTarget)
            {
                overdrive = true;
                throttle = body.CurrentLeg.ForceReverse ? -1f : 1f;
                desiredYawRate = 0f;
                return;
            }

            // Nose-wedged tracked vehicle auto-backoff (~1 cell) before pivoting cleanly
            if (!body.CurrentLeg.ForceReverse && body.ReverseLockTicks > 0)
            {
                body.ReverseLockTicks--;
                throttle = -0.55f;
                desiredYawRate = 0f;
                return;
            }

            // Final pose differential pivot alignment
            if (body.AligningFinalHeading && (!noPreBrake || body.CurrentLeg.PivotInPlace))
            {
                brake = 1f;
                float err = Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg);
                if (Mathf.Abs(err) <= 0.8f)
                {
                    desiredYawRate = 0f;
                }
                else
                {
                    float stopAngle = (body.YawRateDeg * body.YawRateDeg) / Mathf.Max(1f, 2f * p.MaxYawAccelDeg);
                    desiredYawRate = Mathf.Abs(err) <= stopAngle + 1.5f
                        ? Mathf.Clamp(err * 3.5f, -p.MaxYawRateDeg * 0.45f, p.MaxYawRateDeg * 0.45f)
                        : Mathf.Clamp(err * 4.5f, -p.MaxYawRateDeg, p.MaxYawRateDeg);
                }
                return;
            }

            float distToFinal = Vector2.Distance(body.Pos, body.CurrentLeg.DestPos);
            float trackedLookahead = noPreBrake
                ? Mathf.Clamp(2.2f + 0.35f * Mathf.Abs(body.ForwardSpeed), 2.2f, 4.6f)
                : Mathf.Clamp(1.6f + 0.38f * Mathf.Abs(body.ForwardSpeed), 1.6f, 4.4f);
            // Tighten lookahead along the final curved approach so the vehicle follows the Bezier tangent instead of cutting the corner early!
            if (!noPreBrake && body.CurrentLeg.HasDestHeading && distToFinal < 6.5f)
            {
                trackedLookahead = Mathf.Min(trackedLookahead, Mathf.Lerp(1.15f, 1.85f, Mathf.InverseLerp(2.0f, 6.5f, distToFinal)));
            }
            Vector2 activeTarget = body.Route.Advance(body, trackedLookahead);
            Vector2 toTarget = activeTarget - body.Pos;
            float distToWp = toTarget.magnitude;

            float targetAngle = distToWp > 0.05f
                ? Mathf.Atan2(toTarget.x, toTarget.y) * Mathf.Rad2Deg
                : body.HeadingDeg;

            float terrainBrakeGrip = terrainSample.BrakeGrip;
            float effBrakeDecel = Mathf.Max(0.6f, p.MaxBrakeDecel * terrainBrakeGrip);
            float slipExtraDist = Mathf.Abs(body.LateralSpeed) > 0.35f ? Mathf.Abs(body.LateralSpeed) * 0.45f : 0f;
            float finalHeadingErr = body.CurrentLeg.HasDestHeading
                ? Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg)
                : 0f;

            // Reverse driving mode (keeps front armor oriented forward! Full Bezier curve-in, terrain-aware braking & overshoot recovery!)
            if (body.CurrentLeg.ForceReverse)
            {
                float rearHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + 180f);
                float revErr = Mathf.DeltaAngle(rearHeading, targetAngle);
                float absRevErr = Mathf.Abs(revErr);
                bool isFinalWp = body.Route.AtLastPoint;
                bool smoothRevRollAlign = isFinalWp && body.CurrentLeg.HasDestHeading && Mathf.Abs(finalHeadingErr) <= 58f;

                // Outside arrival tolerance, keep turning until the destination is actually behind us.
                bool closeOrPassed = isFinalWp && ((distToFinal <= 0.82f) || (distToFinal <= 1.35f && absRevErr > 90f));
                if (closeOrPassed && !noPreBrake)
                {
                    // Near destination: finish small-angle heading alignment WHILE braking so reverse stops cleanly with zero micro-pivot!
                    if (smoothRevRollAlign && Mathf.Abs(finalHeadingErr) > 1.2f)
                    {
                        desiredYawRate = Mathf.Clamp(finalHeadingErr * 4.5f, -p.MaxYawRateDeg * 0.85f, p.MaxYawRateDeg * 0.85f);
                    }
                    else
                    {
                        desiredYawRate = 0f;
                    }
                    brake = 1f;
                    return;
                }

                // Reverse overshoot recovery: if slippery ground carried the reversing tank past DestPos,
                // brake and creep FORWARD straight back onto DestPos instead of spinning 360 deg!
                bool overshotRev = !noPreBrake &&
                                   isFinalWp &&
                                   distToFinal > 0.82f &&
                                   distToFinal <= 6.5f &&
                                   absRevErr > 110f &&
                                   (!body.CurrentLeg.HasDestHeading || Mathf.Abs(finalHeadingErr) <= 68f);
                if (overshotRev)
                {
                    if (body.ForwardSpeed < -0.25f)
                    {
                        brake = 1f;
                        desiredYawRate = body.CurrentLeg.HasDestHeading
                            ? Mathf.Clamp(finalHeadingErr * 3.5f, -p.MaxYawRateDeg * 0.7f, p.MaxYawRateDeg * 0.7f)
                            : 0f;
                        return;
                    }
                    float fwdRecErr = Mathf.DeltaAngle(body.HeadingDeg, targetAngle);
                    if (body.CurrentLeg.HasDestHeading && distToFinal <= 2.2f)
                    {
                        float alignBlend = Mathf.InverseLerp(2.2f, 0.75f, distToFinal);
                        desiredYawRate = Mathf.Clamp(Mathf.Lerp(fwdRecErr, finalHeadingErr, alignBlend) * 3.8f, -p.MaxYawRateDeg * 0.75f, p.MaxYawRateDeg * 0.75f);
                    }
                    else
                    {
                        desiredYawRate = Mathf.Clamp(fwdRecErr * 3.2f, -p.MaxYawRateDeg * 0.70f, p.MaxYawRateDeg * 0.70f);
                    }
                    float fwdRecSpd = Mathf.Max(0f, body.ForwardSpeed);
                    float fwdRecDesired = Mathf.Min(
                        Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.65f * Mathf.Max(0f, distToFinal - 0.15f))),
                        p.MaxReverseSpeed * 0.75f);
                    if (fwdRecSpd > fwdRecDesired + 0.12f)
                    {
                        brake = Mathf.Clamp01((fwdRecSpd - fwdRecDesired) / Mathf.Max(0.5f, effBrakeDecel * 0.35f));
                    }
                    else
                    {
                        throttle = Mathf.Clamp(distToFinal * 0.55f, 0.28f, 0.75f);
                    }
                    return;
                }

                if (smoothRevRollAlign && !noPreBrake && distToFinal <= 3.0f && absRevErr < 75f)
                {
                    float alignBlend = Mathf.InverseLerp(3.0f, 0.70f, distToFinal);
                    float destRearAngle = VehicleHeadingEngine.ClampAngle360(body.CurrentLeg.DestHeadingDeg + 180f);
                    float blendedRearAngle = Mathf.LerpAngle(targetAngle, destRearAngle, alignBlend);
                    float blendedRevErr = Mathf.DeltaAngle(rearHeading, blendedRearAngle);
                    desiredYawRate = Mathf.Clamp(blendedRevErr * 4.0f, -p.MaxYawRateDeg * 0.85f, p.MaxYawRateDeg * 0.85f);
                }
                else
                {
                    float revYawScale = isFinalWp ? Mathf.InverseLerp(0.25f, 1.25f, distToFinal) : 1f;
                    desiredYawRate = Mathf.Clamp(revErr * 3.5f * revYawScale, -p.MaxYawRateDeg * 0.75f, p.MaxYawRateDeg * 0.75f);
                }

                if (body.ForwardSpeed > 0.25f)
                {
                    brake = 1f;
                    return;
                }

                float absRevSpd = Mathf.Abs(Mathf.Min(0f, body.ForwardSpeed));
                float stopDist = (absRevSpd * absRevSpd) / Mathf.Max(0.5f, 2f * effBrakeDecel * 0.72f) + 0.24f + slipExtraDist;

                if (!noPreBrake && isFinalWp && distToFinal <= stopDist)
                {
                    float desiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.66f * Mathf.Max(0f, distToFinal - 0.12f)));
                    if (absRevSpd > desiredSpd + 0.12f)
                    {
                        brake = Mathf.Clamp01((absRevSpd - desiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.32f));
                    }
                    else if (distToFinal > 0.42f && absRevErr < 50f)
                    {
                        throttle = -Mathf.Clamp01(distToFinal * 0.55f);
                    }
                    else
                    {
                        if (!smoothRevRollAlign) desiredYawRate = 0f;
                        brake = 1f;
                    }
                }
                else
                {
                    float revGripScale = Mathf.Sqrt(Mathf.Clamp(terrainSample.LateralGripMult, 0.30f, 1.0f));
                    if (absRevErr > 65f)
                    {
                        throttle = -0.15f;
                    }
                    else if (absRevErr > 18f && (revGripScale < 0.94f || Mathf.Abs(body.LateralSpeed) > 0.35f))
                    {
                        float safeRevTurnSpd = p.MaxReverseSpeed * revGripScale * Mathf.Lerp(0.88f, 0.42f, Mathf.InverseLerp(18f, 65f, absRevErr));
                        if (absRevSpd > safeRevTurnSpd + 0.20f)
                        {
                            brake = Mathf.Clamp01((absRevSpd - safeRevTurnSpd) * 0.48f);
                        }
                        else
                        {
                            throttle = -Mathf.Lerp(0.85f, 0.32f, Mathf.InverseLerp(18f, 65f, absRevErr));
                        }
                    }
                    else
                    {
                        throttle = -0.95f;
                    }
                }
                return;
            }

            float headingErr = Mathf.DeltaAngle(body.HeadingDeg, targetAngle);
            float absErr = Mathf.Abs(headingErr);

            // FULL SPEED / INTERMEDIATE QUEUED LEG (no pre-arrival braking!)
            if (noPreBrake)
            {
                overdrive = body.CurrentLeg.FullSpeedArrival;
                desiredYawRate = Mathf.Clamp(headingErr * 4.2f, -p.MaxYawRateDeg, p.MaxYawRateDeg);
                if (absErr > 75f)
                {
                    throttle = 0.25f;
                }
                else if (absErr > 35f && !body.CurrentLeg.FullSpeedArrival)
                {
                    throttle = 0.65f; // smooth cornering for queued normal legs
                }
                else
                {
                    throttle = 1f;
                }
                return;
            }

            // STOP AT POSE
            bool isFinalStep = body.Route.AtLastPoint;
            if (VehicleDriver.UpdatePhysicalDriftInputs(body, p, isFinalStep, distToFinal, out throttle, out brake, out desiredYawRate, out handbrake))
            {
                return;
            }

            float fwdPosSpd = Mathf.Max(0f, body.ForwardSpeed);
            float brakingDist = (fwdPosSpd * fwdPosSpd) / Mathf.Max(0.5f, 2f * effBrakeDecel * 0.72f) + 0.24f + slipExtraDist;
            bool smoothRollAlign = isFinalStep && body.CurrentLeg.HasDestHeading && Mathf.Abs(finalHeadingErr) <= 58f;

            // Arrival deadband: on small-angle smooth roll-in, finish aligning heading WHILE braking so speed & heading settle together
            // (zero stop-then-pivot micro-adjustment!); on large angles (>58 deg), brake cleanly and let AligningFinalHeading pivot in place.
            if (isFinalStep && (distToFinal <= 0.82f || (distToFinal <= 1.35f && absErr > 90f) || body.CompletedArrivalDrift))
            {
                if (smoothRollAlign && Mathf.Abs(finalHeadingErr) > 1.2f && !body.CompletedArrivalDrift)
                {
                    desiredYawRate = Mathf.Clamp(finalHeadingErr * 4.5f, -p.MaxYawRateDeg * 0.90f, p.MaxYawRateDeg * 0.90f);
                }
                else
                {
                    desiredYawRate = 0f;
                }
                brake = 1f;
                return;
            }

            // Overshoot recovery: if slippery ground (sand/snow/ice) carried the tank past DestPos, brake and REVERSE straight back
            // instead of spinning a full 360-degree circle!
            bool overshotFinal = isFinalStep &&
                                 distToFinal > 0.82f &&
                                 distToFinal <= 6.5f &&
                                 absErr > 110f &&
                                 (!body.CurrentLeg.HasDestHeading || Mathf.Abs(finalHeadingErr) <= 68f);
            if (overshotFinal)
            {
                if (body.ForwardSpeed > 0.25f)
                {
                    brake = 1f;
                    desiredYawRate = body.CurrentLeg.HasDestHeading
                        ? Mathf.Clamp(finalHeadingErr * 3.5f, -p.MaxYawRateDeg * 0.7f, p.MaxYawRateDeg * 0.7f)
                        : 0f;
                    return;
                }

                float rearHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + 180f);
                float revErr = Mathf.DeltaAngle(rearHeading, targetAngle);
                if (body.CurrentLeg.HasDestHeading && distToFinal <= 2.2f)
                {
                    float alignBlend = Mathf.InverseLerp(2.2f, 0.75f, distToFinal);
                    float blendedHeadErr = Mathf.Lerp(revErr, finalHeadingErr, alignBlend);
                    desiredYawRate = Mathf.Clamp(blendedHeadErr * 3.8f, -p.MaxYawRateDeg * 0.75f, p.MaxYawRateDeg * 0.75f);
                }
                else
                {
                    desiredYawRate = Mathf.Clamp(revErr * 3.2f, -p.MaxYawRateDeg * 0.70f, p.MaxYawRateDeg * 0.70f);
                }

                float absRevSpd = Mathf.Abs(Mathf.Min(0f, body.ForwardSpeed));
                float revDesiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.65f * Mathf.Max(0f, distToFinal - 0.15f)));
                revDesiredSpd = Mathf.Min(revDesiredSpd, p.MaxReverseSpeed * 0.75f);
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

            if (smoothRollAlign && distToFinal <= 3.0f && absErr < 70f)
            {
                // Continuously blend steering from waypoint bearing into DestHeadingDeg over the final 3 cells of roll-in
                float alignBlend = Mathf.InverseLerp(3.0f, 0.70f, distToFinal);
                float blendedAngle = Mathf.LerpAngle(targetAngle, body.CurrentLeg.DestHeadingDeg, alignBlend);
                float blendedErr = Mathf.DeltaAngle(body.HeadingDeg, blendedAngle);
                desiredYawRate = Mathf.Clamp(blendedErr * 4.2f, -p.MaxYawRateDeg, p.MaxYawRateDeg);
            }
            else
            {
                float finalYawDamp = isFinalStep ? Mathf.InverseLerp(0.35f, 1.35f, distToFinal) : 1f;
                desiredYawRate = Mathf.Clamp(headingErr * 3.8f * finalYawDamp, -p.MaxYawRateDeg, p.MaxYawRateDeg);
            }

            if (isFinalStep && distToFinal <= brakingDist)
            {
                // Only skip pre-braking when the optional experimental handbrake arrival drift is enabled
                bool pendingLargeDrift = SmoothVehicleMod.Settings.enableArrivalHandbrakeDrift &&
                                         body.CurrentLeg.HasDestHeading &&
                                         Mathf.Abs(finalHeadingErr) >= 55f &&
                                         fwdPosSpd >= 2.25f &&
                                         distToFinal > 1.25f;
                if (pendingLargeDrift)
                {
                    throttle = 0.65f;
                    return;
                }

                float desiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.66f * Mathf.Max(0f, distToFinal - 0.12f)));
                if (body.ForwardSpeed > desiredSpd + 0.12f)
                {
                    brake = Mathf.Clamp01((body.ForwardSpeed - desiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.32f));
                }
                else if (distToFinal > 0.42f && absErr < 45f)
                {
                    throttle = Mathf.Clamp01(distToFinal * 0.55f);
                }
                else
                {
                    if (!smoothRollAlign) desiredYawRate = 0f;
                    brake = 1f;
                }
                return;
            }

            // Terrain-aware cornering speed cap (sand/mud/snow/ice reduce speed in turns so tracked hulls don't skate wide!)
            float gripLimitScale = Mathf.Sqrt(Mathf.Clamp(terrainSample.LateralGripMult, 0.30f, 1.0f));
            if (absErr > 78f || (body.Route.LocalDetour && !body.CurrentLeg.AllowCollision && absErr > 38f))
            {
                if (body.ForwardSpeed > 0.6f) brake = 0.85f;
                else throttle = 0f;
            }
            else if (absErr > 18f && (gripLimitScale < 0.94f || Mathf.Abs(body.LateralSpeed) > 0.35f))
            {
                float safeTurnSpd = p.MaxSpeed * gripLimitScale * Mathf.Lerp(0.88f, 0.40f, Mathf.InverseLerp(18f, 75f, absErr));
                if (body.ForwardSpeed > safeTurnSpd + 0.25f)
                {
                    brake = Mathf.Clamp01((body.ForwardSpeed - safeTurnSpd) * 0.48f);
                }
                else
                {
                    throttle = Mathf.Lerp(0.85f, 0.30f, Mathf.InverseLerp(18f, 75f, absErr));
                }
            }
            else if (absErr > 35f)
            {
                throttle = Mathf.Lerp(1f, 0.35f, (absErr - 35f) / 43f);
            }
            else
            {
                throttle = 1f;
            }
        }
    }
}
