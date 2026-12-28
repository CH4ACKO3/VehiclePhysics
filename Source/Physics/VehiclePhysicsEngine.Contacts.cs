using System.Collections.Generic;
using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class VehiclePhysicsEngine
    {
        private ref partial struct MotionStep
        {
            internal bool TryResolveContacts(bool passiveChain)
            {
                if (!CanAttemptMove(out bool clearPose)) return false;

                bool blockedByTree = false;
                bool blockedByChunk = false;
                float treeReboundSpd = 0f;
                Vector2 treeReboundNormal = -forward;
                if (SmoothVehicleMod.Settings.enableTerrainEffects &&
                    (curTick - body.LastPlantCheckTick >= 2 || Mathf.Abs(body.ForwardSpeed) > 1.5f))
                {
                    body.LastPlantCheckTick = curTick;
                    float plantDrag = VehicleEnvironmentPhysics.ProcessPlantsAndTrees(
                        vehicle, body, p, proposedPos, nextHeading, forward, curTick,
                        out blockedByTree, out treeReboundSpd, out treeReboundNormal);
                    float itemDrag = VehicleEnvironmentPhysics.ProcessItemsUnderHull(
                        vehicle, body, p, proposedPos, nextHeading, forward, curTick,
                        out blockedByChunk, out float chunkRebSpd, out Vector2 chunkRebNormal);
                    if (blockedByChunk && chunkRebSpd >= treeReboundSpd)
                    {
                        treeReboundSpd = chunkRebSpd;
                        treeReboundNormal = chunkRebNormal;
                    }
                    body.LastFoliageDrag = plantDrag + itemDrag;
                }

                bool blockedByHeavyEntity = VehicleEntityCollision.StepEntityCollisions(
                    vehicle, body, p, proposedPos, nextHeading, right, forward, curTick,
                    out float heavyReboundSpd, out Vector2 heavyReboundNormal, out bool blockedByHostileEntity, out bool blockedByProtected);

                if (blockedByProtected && body.HasActiveOrder && !body.CurrentLeg.AllowCollision &&
                    !body.CurrentLeg.FullSpeedArrival && body.CurrentLeg.TargetThing == null)
                {
                    // The entity pass can catch a turning corner missed by the grid broad phase.
                    body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = 0f;
                    body.Velocity = Vector2.zero;
                    body.YieldUntil = curTick + 6;
                    VehicleTraffic.StartWait(body, curTick);
                    return false;
                }

                bool allowCollision = (body.HasActiveOrder && body.CurrentLeg.AllowCollision) || passiveChain;
                HashSet<int> overrideIds = body.OverrideCrushThingIds.Count > 0 ? body.OverrideCrushThingIds : null;
                ObbCollisionResult hit = clearPose ? default : VehicleOBBCollision.CheckPose(
                    vehicle.Map, vehicle, proposedPos, nextHeading, p.HalfWidth, p.HalfLength,
                    allowRamDestructibles: allowCollision, overrideCrushIds: overrideIds, checkGatePassage: !allowCollision);

                if (!allowCollision && (body.HasActiveOrder || manual) && hit.HitThing is Building_Door gate &&
                    gate.def.defName == "AVG_AdaptiveVehicleGate" && gate.PawnCanOpen(vehicle) && !gate.IsForbiddenToPass(vehicle))
                {
                    if (!gate.Open) gate.StartManualOpenBy(vehicle);
                    if (gate.Open)
                    {
                        body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = 0f;
                        body.Velocity = Vector2.zero;
                        return false;
                    }
                }

                bool blockedBySurvivingTall = blockedByTree || blockedByChunk || blockedByHeavyEntity;
                float reboundSpd = (blockedByTree || blockedByChunk) ? treeReboundSpd : 0f;
                Vector2 reboundNormal = (blockedByTree || blockedByChunk) ? treeReboundNormal : hit.PushNormal;
                if (blockedByHeavyEntity && heavyReboundSpd >= reboundSpd)
                {
                    reboundSpd = heavyReboundSpd;
                    reboundNormal = heavyReboundNormal;
                }

                bool canActivelyPush = (body.HasActiveOrder || manual) && vehicle.Drafted && vehicle.CanMoveFinal;
                bool hasMotion = body.Velocity.sqrMagnitude > 0.06f; // speed > ~0.25 c/s
                bool hasOverrideContact = canActivelyPush && overrideIds != null &&
                                          (hit.Kind == ObbHitKind.DestructibleObstacle ||
                                           (hit.HitThing != null && overrideIds.Contains(hit.HitThing.thingIDNumber)));
                // Parked vehicles must not take damage from stationary overlaps.
                bool runCollisionSolver = hasMotion ||
                                          (canActivelyPush && (allowCollision || hasOverrideContact) && (hit.Kind == ObbHitKind.DestructibleObstacle || body.HasActiveOrder));
                bool blockedByWall = false, protectedWall = false;
                if (runCollisionSolver)
                {
                    ProcessContinuousPhysicsCollisions(
                        vehicle, body, p, proposedPos, nextHeading, forward, curTick,
                        allowAllDestructibles: allowCollision,
                        canActivelyPush: canActivelyPush,
                        overrideCrushIds: overrideIds,
                        out blockedByWall, out protectedWall, out float wallRebSpd, out Vector2 wallRebNormal);

                    if (blockedByWall)
                    {
                        blockedBySurvivingTall = true;
                        if (wallRebSpd > reboundSpd)
                        {
                            reboundSpd = wallRebSpd;
                            reboundNormal = wallRebNormal;
                        }
                    }

                    if (!blockedBySurvivingTall && hit.Kind == ObbHitKind.DestructibleObstacle && (hit.HitThing == null || hit.HitThing.Destroyed))
                    {
                        hit = VehicleOBBCollision.CheckPose(
                            vehicle.Map, vehicle, proposedPos, nextHeading, p.HalfWidth, p.HalfLength,
                            allowRamDestructibles: allowCollision, overrideCrushIds: overrideIds, checkGatePassage: !allowCollision);
                    }
                }

                bool enteringOrInDeepWater = CanEnterWater(hit, allowCollision);
                bool isHostileOtherVeh = hit.Kind == ObbHitKind.OtherVehicle &&
                                         hit.HitThing is VehiclePawn hov && hov.HostileTo(vehicle);
                bool shovingOtherVehicle = isHostileOtherVeh && !blockedBySurvivingTall;
                Vector2 intendedDir = body.HasActiveOrder && body.CurrentLeg.ForceReverse ? -forward : forward;
                bool separatingEscape = false;
                bool separatingFull = false;
                if (hit.Kind != ObbHitKind.Clear && !blockedBySurvivingTall && (proposedPos - body.Pos).sqrMagnitude > 1e-8f)
                {
                    separatingFull = VehicleOBBCollision.IsStrictlySeparatingMove(
                        vehicle.Map, vehicle, body.Pos, body.HeadingDeg, proposedPos, nextHeading,
                        p.HalfWidth, p.HalfLength, allowCollision, overrideIds);
                    bool separatingTransOnly = !separatingFull &&
                                               Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg, nextHeading)) > 0.01f &&
                                               VehicleOBBCollision.IsStrictlySeparatingMove(
                                                   vehicle.Map, vehicle, body.Pos, body.HeadingDeg, proposedPos, body.HeadingDeg,
                                                   p.HalfWidth, p.HalfLength, allowCollision, overrideIds);
                    separatingEscape = separatingFull || separatingTransOnly;
                }

                if ((hit.Kind == ObbHitKind.Clear || separatingEscape || shovingOtherVehicle || enteringOrInDeepWater) && !blockedBySurvivingTall)
                {
                    Advance(enteringOrInDeepWater, shovingOtherVehicle, separatingEscape, separatingFull);
                }
                else if (body.HasActiveOrder &&
                         ((allowCollision && (blockedByProtected || hit.Kind == ObbHitKind.IndestructibleWall)) ||
                          (blockedByWall && protectedWall) ||
                          (hit.HitThing is Building wall && hit.Kind == ObbHitKind.DestructibleObstacle &&
                           body.Damage.BuildingScale(vehicle, wall) <= 0f)))
                {
                    // End the order at contact and let CheckOrderCompletion emit MoveStop.
                    OrderBrakeStop(vehicle);
                    body.BrakingToHalt = true;
                    body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = 0f;
                    body.Velocity = Vector2.zero;
                }
                else if ((allowCollision || hasOverrideContact || blockedByTree || blockedByHostileEntity || isHostileOtherVeh) &&
                         (blockedBySurvivingTall || hit.Kind == ObbHitKind.DestructibleObstacle || hit.Kind == ObbHitKind.OtherVehicle) &&
                         (blockedBySurvivingTall || Vector2.Dot(intendedDir, -hit.PushNormal) > 0.05f))
                {
                    Push(reboundSpd, reboundNormal);
                }
                else if (blockedByChunk || blockedByHeavyEntity)
                {
                    Rebound(reboundSpd, reboundNormal);
                }
                else
                {
                    ResolveSlide(hit, reboundNormal, blockedBySurvivingTall, allowCollision, overrideIds);
                }

                if (!SmoothVehicleMod.Settings.EntityCollisionActive &&
                    VehicleMod.settings.main.runOverPawns &&
                    (allowCollision || Mathf.Abs(body.ForwardSpeed) > 2.2f) &&
                    curTick - body.LastCollisionCheckTick >= 6)
                {
                    body.LastCollisionCheckTick = curTick;
                    vehicle.CheckForCollisions(Mathf.Abs(body.ForwardSpeed));
                }
                return true;
            }

            private bool CanAttemptMove(out bool clearPose)
            {
                clearPose = false;
                // A newly placed wall or a vehicle entering from the side can invalidate a plan between checks.
                if (body.HasActiveOrder && !body.CurrentLeg.AllowCollision && !body.CurrentLeg.FullSpeedArrival)
                {
                    var contact = VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, proposedPos, nextHeading,
                        p.HalfWidth, p.HalfLength, checkGatePassage: true);
                    clearPose = contact.Kind == ObbHitKind.Clear;
                    if (contact.Kind != ObbHitKind.Clear && contact.HitThing is not Building_Door &&
                        !VehicleOBBCollision.IsStrictlySeparatingMove(vehicle.Map, vehicle, body.Pos, body.HeadingDeg,
                            proposedPos, nextHeading, p.HalfWidth, p.HalfLength, false, null))
                    {
                        body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = 0f;
                        body.Velocity = Vector2.zero;
                        VehicleTraffic.StartWait(body, curTick);
                        if (body.ParkingGear != 0 || body.CurrentLeg.PivotInPlace)
                        {
                            AbortParking(vehicle, body);
                            return false;
                        }
                        if (!body.WaitingForRoute && p.DriveType == VehicleDriveType.Tracked)
                        {
                            Vector2 obstacle = new Vector2(contact.HitCell.x + 0.5f, contact.HitCell.z + 0.5f);
                            if (contact.HitThing is VehiclePawn other && TryGetContinuousPose(other, out var center, out _, out _))
                                obstacle = center;
                            if (VehicleTraffic.TryClearTurn(vehicle, body, obstacle, curTick, contact.HitThing is Building)) return false;
                        }
                        if (p.DriveType == VehicleDriveType.Wheeled && !body.WaitingForRoute && body.BackoffTicks == 0 &&
                            !body.CurrentLeg.ForceReverse && body.CurrentLeg.TargetThing == null && controls.Throttle > 0f &&
                            contact.Kind != ObbHitKind.OtherVehicle && !body.RetriedApproach)
                        {
                            body.RetriedApproach = true;
                            body.BackoffTicks = 88;
                            body.NextSafetyCheck = 0;
                            return false;
                        }
                        body.BackoffTicks = 0;
                        body.PullForward = false;
                        if (!body.WaitingForRoute)
                        {
                            body.WaitingForRoute = true;
                            body.NextRouteCheck = body.NextReplan = curTick + (body.RetriedApproach ? 30 : 5);
                        }
                        return false;
                    }
                }
                return true;
            }

            private bool CanEnterWater(ObbCollisionResult hit, bool allowCollision)
            {
                if (!SmoothVehicleMod.Settings.TerrainGripActive || hit.Kind != ObbHitKind.ImpassableTerrain ||
                    vehicle.Map == null || !hit.HitCell.InBounds(vehicle.Map) ||
                    vehicle.Map.terrainGrid.TerrainAt(hit.HitCell)?.IsWater != true) return false;

                return body.BoggedInDeepWater || passiveCoasting || allowCollision || body.CurrentLeg.FullSpeedArrival ||
                    Mathf.Abs(body.LateralSpeed) > 0.55f || Mathf.Abs(body.ForwardSpeed) > 1.2f;
            }

            private void Advance(bool enteringOrInDeepWater, bool shovingOtherVehicle, bool separatingEscape, bool separatingFull)
            {
                if (enteringOrInDeepWater && !separatingEscape)
                {
                    body.Pos = Vector2.Lerp(body.Pos, proposedPos, passiveCoasting ? 0.90f : 0.78f);
                    if (!passiveCoasting)
                    {
                        body.ForwardSpeed *= 0.90f;
                        body.LateralSpeed *= 0.88f;
                    }
                    if (curTick - body.LastSplashTick >= 6 && vehicle.Map != null)
                    {
                        body.LastSplashTick = curTick;
                        float span = Mathf.Max(p.HalfWidth, p.HalfLength) * 2f;
                        FleckMaker.WaterSplash(new Vector3(body.Pos.x, 0f, body.Pos.y), vehicle.Map, 3.0f, 3.4f);
                        VfxPrimitives.EmitWaterRipple(vehicle.Map, body.Pos, Vector2.zero, span * 0.70f, span * 2.05f, 2.35f, 0.24f);
                    }
                }
                else
                {
                    body.Pos = (shovingOtherVehicle && !separatingEscape) ? Vector2.Lerp(body.Pos, proposedPos, 0.55f) : proposedPos;
                }
                if (separatingEscape && !separatingFull)
                {
                    body.YawRateDeg *= 0.4f;
                }
                else
                {
                    body.HeadingDeg = nextHeading;
                }
                body.StuckTicks = 0;

                float movedDist = Vector2.Distance(body.Pos, body.PrevPos);
                float yawDeltaRad = Mathf.Abs(Mathf.DeltaAngle(body.PrevHeadingDeg, body.HeadingDeg)) * Mathf.Deg2Rad;
                float trackArcDist = movedDist + yawDeltaRad * Mathf.Max(p.HalfWidth, p.HalfLength * 0.72f);
                if (trackArcDist > 0.005f)
                {
                    VehicleTrackMarkRenderer.TryEmitVehicleMarks(vehicle, body, p, terrainSample, right, forward, trackArcDist, yawDeltaRad, curTick);
                }
            }

            private void Push(float reboundSpd, Vector2 reboundNormal)
            {
                float signDir = body.ForwardSpeed >= 0f ? 1f : -1f;
                float speedAbsNow = Mathf.Abs(body.ForwardSpeed);
                if (speedAbsNow > 1.8f && reboundSpd > 0.1f)
                {
                    // High-speed initial impact: absorb shock with a slight jolt, slow down to pushing speed, and stay engaged
                    body.ForwardSpeed = signDir * Mathf.Min(0.45f, speedAbsNow * 0.15f);
                    ApplyImpulse(vehicle, reboundNormal, Mathf.Clamp(0.22f + reboundSpd * 0.16f, 0.22f, 0.58f));
                    SpawnDust(vehicle, body.Pos + forward * (signDir * p.HalfLength), 2.3f);
                }
                else
                {
                    // Sustained low-speed bulldoze push: hold firmly against obstacle while engine torque grinds it down
                    body.ForwardSpeed = signDir * 0.25f;
                    body.LateralSpeed *= 0.25f;
                    body.YawRateDeg *= 0.35f;
                    if (curTick % 12 == 0)
                    {
                        ApplyImpulse(vehicle, reboundNormal, 0.045f);
                        SpawnDust(vehicle, body.Pos + forward * (signDir * p.HalfLength), 1.35f);
                    }
                }
            }

            private void Rebound(float reboundSpd, Vector2 reboundNormal)
            {
                float signDir = body.ForwardSpeed >= 0f ? 1f : -1f;
                float reb = reboundSpd > 0.1f ? reboundSpd : Mathf.Clamp(Mathf.Abs(body.ForwardSpeed) * 0.18f, 0.30f, 1.45f);
                body.Pos += reboundNormal * 0.08f;
                body.ForwardSpeed = -signDir * reb;
                body.LateralSpeed *= 0.25f;
                body.YawRateDeg *= 0.25f;
                ApplyImpulse(vehicle, reboundNormal, Mathf.Clamp(0.20f + reb * 0.15f, 0.20f, 0.50f));
                SpawnDust(vehicle, body.Pos + forward * (signDir * p.HalfLength), 2.0f);
                body.HasActiveOrder = false;
                body.QueuedLegs.Clear();
                body.BrakingToHalt = true;
            }

            private void ResolveSlide(ObbCollisionResult hit, Vector2 reboundNormal, bool blockedBySurvivingTall,
                bool allowCollision, HashSet<int> overrideIds)
            {
                Vector2 pushNorm = hit.PushNormal.sqrMagnitude > 0.001f
                    ? hit.PushNormal
                    : (reboundNormal.sqrMagnitude > 0.001f ? reboundNormal : -forward);
                Vector2 tangent = new Vector2(-pushNorm.y, pushNorm.x);
                float slideSpeed = Vector2.Dot(body.Velocity, tangent) * 0.65f;
                Vector2 slidePos = body.Pos + tangent * (slideSpeed * FixedDt) + pushNorm * 0.03f;
                // Compute slide CheckPose ONCE and reuse for both wall-scrape damage & tangential slide!
                bool hasSlideOffset = (slidePos - body.Pos).sqrMagnitude > 0.0004f;
                ObbCollisionResult slideHit = hasSlideOffset
                    ? VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, slidePos, body.HeadingDeg, p.HalfWidth, p.HalfLength, false)
                    : new ObbCollisionResult { Kind = ObbHitKind.IndestructibleWall };
                bool willSlide = hasSlideOffset && slideHit.Kind == ObbHitKind.Clear && !blockedBySurvivingTall;
                ApplyScrapeDamage(hit, pushNorm, willSlide);

                if (willSlide)
                {
                    body.Pos = slidePos;
                    body.ForwardSpeed *= 0.72f;
                    body.YawRateDeg *= 0.5f;
                    body.StuckTicks++;
                }
                else
                {
                    if (hit.HitThing != null && hit.HitThing.def != null && hit.HitThing.def.destroyable &&
                        !(hit.HitThing is VehiclePawn hv1 && !hv1.HostileTo(vehicle)))
                    {
                        body.LastBlockedThingIds.Add(hit.HitThing.thingIDNumber);
                    }
                    if (Mathf.Abs(body.ForwardSpeed) > 1.5f)
                    {
                        ApplyImpulse(vehicle, pushNorm, Mathf.Min(0.4f, Mathf.Abs(body.ForwardSpeed) * 0.06f));
                        SpawnDust(vehicle, body.Pos + forward * p.HalfLength, 1.4f);
                    }
                    body.ForwardSpeed = 0f;
                    body.LateralSpeed = 0f;
                    body.Velocity = Vector2.zero;
                    body.DriftPhase = ArrivalDriftPhase.None;
                    body.DriftFlickTicks = 0;
                    body.YawRateDeg *= 0.3f;
                    body.StuckTicks += 2;
                }

                if (p.DriveType == VehicleDriveType.Tracked &&
                    body.HasActiveOrder &&
                    !body.CurrentLeg.ForceReverse &&
                    !allowCollision &&
                    body.StuckTicks >= 16 &&
                    body.ReverseLockTicks <= 0 &&
                    Vector2.Dot(pushNorm, forward) < -0.35f)
                {
                    Vector2 backTestPos = body.Pos - forward * 0.25f;
                    ObbCollisionResult backHit = VehicleOBBCollision.CheckPose(
                        vehicle.Map, vehicle, backTestPos, body.HeadingDeg, p.HalfWidth, p.HalfLength, false, overrideIds);
                    if (backHit.Kind == ObbHitKind.Clear ||
                        VehicleOBBCollision.IsStrictlySeparatingMove(
                            vehicle.Map, vehicle, body.Pos, body.HeadingDeg, backTestPos, body.HeadingDeg,
                            p.HalfWidth, p.HalfLength, false, overrideIds))
                    {
                        body.ReverseLockTicks = 28;
                        body.StuckTicks = 0;
                    }
                }

                if (body.StuckTicks > 70 && body.HasActiveOrder)
                {
                    if (hit.HitThing != null && hit.HitThing.def != null && hit.HitThing.def.destroyable &&
                        !(hit.HitThing is VehiclePawn hv2 && !hv2.HostileTo(vehicle)))
                    {
                        body.LastBlockedThingIds.Add(hit.HitThing.thingIDNumber);
                    }
                    OrderBrakeStop(vehicle);
                }
            }

            private void ApplyScrapeDamage(ObbCollisionResult hit, Vector2 pushNorm, bool willSlide)
            {
                float scrapeSpeed = Mathf.Abs(body.ForwardSpeed);
                if (scrapeSpeed > 1.0f &&
                    hit.HitThing is Building wallBld &&
                    !wallBld.Destroyed &&
                    !(wallBld is Building_Door) &&
                    (!body.RecentHitThingTicks.TryGetValue(wallBld.thingIDNumber, out int wLast) || curTick - wLast >= 12))
                {
                    body.RecentHitThingTicks[wallBld.thingIDNumber] = curTick;
                    float massTon = Mathf.Max(0.3f, p.EffectiveMassKg / 1000f);
                    float hardness = VehicleCollisionPhysics.GetMaterialHardness(wallBld);
                    float rawArmor = 0f;
                    try { rawArmor = Mathf.Max(0f, vehicle.GetStatValue(StatDefOf.ArmorRating_Blunt)); } catch { }
                    float armorNorm = rawArmor > 4f ? Mathf.Clamp(rawArmor / 28f, 0f, 3f) : Mathf.Clamp(rawArmor, 0f, 3f);

                    float normalSpd = Mathf.Max(0f, -Vector2.Dot(body.Velocity, pushNorm));
                    float effSpd = willSlide ? Mathf.Max(normalSpd, scrapeSpeed * 0.42f) : Mathf.Max(normalSpd, scrapeSpeed * 0.80f);
                    float ke = 0.5f * massTon * effSpd * effSpd;

                    float selfScrape = Mathf.Clamp((Mathf.Pow(ke, 0.70f) * hardness * (willSlide ? 0.85f : 1.35f)) / (1f + armorNorm * 0.55f), 1.5f, willSlide ? 16f : 38f);
                    float wallScrape = Mathf.Clamp((ke * (willSlide ? 1.4f : 2.6f)) / Mathf.Pow(hardness, 0.7f), 2f, willSlide ? 24f : 60f);
                    if (VehicleCollisionPhysics.IsNaturalRock(wallBld)) wallScrape *= 0.25f;

                    wallScrape *= body.Damage.BuildingScale(vehicle, wallBld);
                    if (wallScrape >= 2f && wallBld.def.destroyable && wallBld.def.useHitPoints)
                    {
                        wallBld.TakeDamage(new DamageInfo(DamageDefOf.Blunt, wallScrape, 0.25f, -1f, vehicle));
                    }
                    VehicleCollisionPhysics.ApplyVehicleStructuralShock(vehicle, wallBld, selfScrape, rawArmor, hardness, willSlide ? 0.95f : 1.35f, effSpd);
                    body.TotalSelfDamageTaken += selfScrape * body.Damage.hull;
                    VehicleCollisionPhysics.TriggerImpactCameraShake(vehicle, massTon * effSpd * 1.3f + selfScrape, selfScrape, isSustainedPush: false);
                    if (!willSlide && effSpd >= 2.2f)
                    {
                        VehicleCollisionPhysics.ApplyCrewImpactShock(vehicle, effSpd, selfScrape, wallBld);
                    }
                }
            }
        }

        private static void ProcessContinuousPhysicsCollisions(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            Vector2 pos,
            float headingDeg,
            Vector2 forward,
            int curTick,
            bool allowAllDestructibles,
            bool canActivelyPush,
            HashSet<int> overrideCrushIds,
            out bool blockedBySurvivingTall, out bool protectedWall,
            out float maxReboundSpd,
            out Vector2 bestReboundNormal)
        {
            blockedBySurvivingTall = protectedWall = false;
            maxReboundSpd = 0f;
            bestReboundNormal = -forward;

            VehicleOBBCollision.CollectRamImpactsInObb(
                vehicle.Map, vehicle, pos, headingDeg, p.HalfWidth, p.HalfLength, ScratchCollisionTargets);

            if (ScratchCollisionTargets.Count == 0)
            {
                return;
            }

            Vector2 intendedDir = body.HasActiveOrder && body.CurrentLeg.ForceReverse ? -forward : forward;

            for (int i = 0; i < ScratchCollisionTargets.Count; i++)
            {
                Thing target = ScratchCollisionTargets[i];
                if (target == null || target.Destroyed || !target.Spawned)
                {
                    continue;
                }
                bool isImpassableBld = target is Building ib &&
                                       (VehicleOBBCollision.BlocksVehicle(ib, vehicle.VehicleDef) || ib is Building_Door);
                if (isImpassableBld && !allowAllDestructibles && (overrideCrushIds == null || !overrideCrushIds.Contains(target.thingIDNumber)))
                {
                    continue;
                }

                Vector3 tPos3 = target.DrawPos;
                Vector2 toTarget = new Vector2(tPos3.x, tPos3.z) - pos;
                Vector2 toTargetDir = toTarget.sqrMagnitude > 0.001f ? toTarget.normalized : intendedDir;
                Vector2 pushNormal = -toTargetDir;

                // Directional closing-contact check:
                // - A stationary, stalled, engine-dead, or backing-away vehicle NEVER takes/deals phantom overlap damage!
                // - Active low-speed sustained pushing only engages targets ahead of the vehicle's intended travel direction.
                float closingIntoTarget = Vector2.Dot(body.Velocity, toTargetDir);
                float alignWithThrust = Vector2.Dot(toTargetDir, intendedDir);
                bool validLowSpeedPush = canActivelyPush && alignWithThrust > 0.12f;
                if (!validLowSpeedPush && closingIntoTarget <= 0.25f)
                {
                    continue;
                }

                if (body.RecentHitThingTicks.TryGetValue(target.thingIDNumber, out int lastTick) && curTick - lastTick < 12)
                {
                    // Still check if a recently hit surviving wall or tall non-wall obstacle physically blocks the hull
                    if (target is Building tb &&
                        (VehicleOBBCollision.BlocksVehicle(tb, vehicle.VehicleDef) ||
                         VehicleCollisionPhysics.IsWallLikeHeight(VehicleCollisionPhysics.GetPhysicalHeightMeters(tb), p.DriveType)))
                    {
                        if (!allowAllDestructibles && target.def != null && target.def.destroyable)
                        {
                            body.LastBlockedThingIds.Add(target.thingIDNumber);
                        }
                        blockedBySurvivingTall = true;
                        protectedWall |= body.Damage.BuildingScale(vehicle, target) <= 0f;
                    }
                    continue;
                }
                body.RecentHitThingTicks[target.thingIDNumber] = curTick;

                float curSpdAbs = Mathf.Abs(body.ForwardSpeed);
                bool isWallOrTall = target is Building bld &&
                                    (VehicleOBBCollision.BlocksVehicle(bld, vehicle.VehicleDef) ||
                                     VehicleCollisionPhysics.IsWallLikeHeight(VehicleCollisionPhysics.GetPhysicalHeightMeters(bld), p.DriveType));

                // Low-speed sustained horsepower pushing (STRICTLY requires active engine thrust!) vs kinetic impact
                CollisionImpactOutcome res;
                bool isSustainedPush = false;
                if (isWallOrTall && curSpdAbs <= 1.6f)
                {
                    if (!validLowSpeedPush)
                    {
                        blockedBySurvivingTall = true;
                        protectedWall |= body.Damage.BuildingScale(vehicle, target) <= 0f;
                        continue;
                    }
                    isSustainedPush = true;
                    body.ActivePushingTicks = 24;
                    body.CollisionLoadBoost = Mathf.Max(body.CollisionLoadBoost, 0.72f);
                    res = VehicleCollisionPhysics.ResolveSustainedPush(vehicle, p, target, pushNormal, applyDamage: true, simultaneousHitCount: ScratchCollisionTargets.Count);
                }
                else
                {
                    res = VehicleCollisionPhysics.ResolveImpact(vehicle, p, target, body.Velocity, pushNormal, applyDamage: true, simultaneousHitCount: ScratchCollisionTargets.Count);
                    float impactSurge = Mathf.Clamp(0.42f + (1f - res.SpeedRetainedFactor) * 0.72f, 0.42f, 0.85f);
                    body.CollisionLoadBoost = Mathf.Max(body.CollisionLoadBoost, impactSurge);
                    body.ActivePushingTicks = Mathf.Max(body.ActivePushingTicks, 18);
                }

                VehicleVfxAndAudio.PlayObstacleImpactSound(vehicle, target, curSpdAbs, res.TargetDestroyed, isSustainedPush);

                body.CollisionImpactCount++;
                body.TotalDamageDealt += res.TargetDamage;
                body.TotalSelfDamageTaken += res.VehicleSelfDamage;
                RefreshFullSpeedCharge(body);
                if (res.TargetDestroyed)
                {
                    body.BreachedObstacleCount++;
                }

                if (res.CanPassThrough)
                {
                    body.ForwardSpeed *= res.SpeedRetainedFactor;
                    body.LateralSpeed *= res.SpeedRetainedFactor;
                    Vector2 rightSync = new Vector2(forward.y, -forward.x);
                    body.Velocity = forward * body.ForwardSpeed + rightSync * body.LateralSpeed;
                    float kick = Mathf.Clamp(0.06f + res.HeightCoupling * 0.34f, 0.06f, 0.48f);
                    ApplyImpulse(vehicle, pushNormal, kick);
                    SpawnDust(vehicle, new Vector2(tPos3.x, tPos3.z), Mathf.Lerp(1.0f, 2.6f, res.HeightCoupling));
                }
                else
                {
                    // If a tall passable obstacle (e.g. 0.88m ancient pipe hit by wheeled car) stopped us in Avoid Mode,
                    // remember it so clicking again smoothly crushes/clears it!
                    if (!allowAllDestructibles && target.def != null && target.def.destroyable)
                    {
                        body.LastBlockedThingIds.Add(target.thingIDNumber);
                    }
                    blockedBySurvivingTall = true;
                    protectedWall |= body.Damage.BuildingScale(vehicle, target) <= 0f;
                    if (res.ReboundSpeed > maxReboundSpd)
                    {
                        maxReboundSpd = res.ReboundSpeed;
                        bestReboundNormal = pushNormal;
                    }
                    SpawnDust(vehicle, new Vector2(tPos3.x, tPos3.z), 2.5f);
                }
            }
        }

        /// <summary>
        /// Refreshes Full-Speed post-pass throttle distance whenever a new physical impact occurs,
        /// keeping full overdrive power active for several cells past EVERY consecutive collision!
        /// </summary>
        internal static void RefreshFullSpeedCharge(VehiclePhysicsBody body)
        {
            if (body != null && body.HasActiveOrder && body.CurrentLeg.FullSpeedArrival)
            {
                // Repeated contact may extend the distance, never the post-pass timeout.
                body.FullSpeedPostPassDist = 0f;
            }
        }

        private static void SpawnDust(VehiclePawn vehicle, Vector2 worldPos, float size)
        {
            if (vehicle?.Map == null) return;
            Vector3 loc = new Vector3(worldPos.x, 0f, worldPos.y);
            if (!loc.ToIntVec3().InBounds(vehicle.Map)) return;
            Vector2 away = Bodies.TryGetValue(vehicle, out VehiclePhysicsBody b) && b.Initialized
                ? (worldPos - b.Pos)
                : Rand.InsideUnitCircle;
            int puffs = size >= 2.0f ? 4 : (size >= 1.3f ? 3 : 2);
            VfxPrimitives.EmitImpactDustBurst(vehicle.Map, loc, away, size * 0.85f, VfxPalette.StoneDebris, puffs);
        }
    }
}
