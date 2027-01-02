using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleEntityCollision
    {
        internal static bool DueForIdleCheck(VehiclePawn vehicle, int tick) =>
            ((tick + vehicle.thingIDNumber) & 7) == 0;

        public static bool StepEntityCollisions(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            Vector2 pos,
            float headingDeg,
            Vector2 right,
            Vector2 forward,
            int curTick,
            out float heavyReboundSpeed,
            out Vector2 heavyReboundNormal,
            out bool blockedByHostile,
            out bool blockedByProtected)
        {
            heavyReboundSpeed = 0f;
            heavyReboundNormal = -forward;
            blockedByHostile = false;
            blockedByProtected = false;

            if (!SmoothVehicleMod.Settings.EntityCollisionActive || !VehicleMod.settings.main.runOverPawns || vehicle?.Map == null)
            {
                return false;
            }

            float speed = Mathf.Abs(body.ForwardSpeed);
            bool ramming = body.HasActiveOrder && body.CurrentLeg.AllowCollision;
            // Also tick under-hull pinning & static weight crush even when a vehicle is parked on top of a prone pawn!
            if (speed < 0.20f && !ramming)
            {
                if (!DueForIdleCheck(vehicle, curTick))
                {
                    return false;
                }
            }

            CollectPawnsInObb(vehicle.Map, vehicle, pos, headingDeg, p.HalfWidth, p.HalfLength, ScratchPawns);
            if (ScratchPawns.Count == 0)
            {
                return false;
            }

            var contacts = new EntityContacts(vehicle, body, p, pos, headingDeg, right, forward, curTick, speed);
            contacts.Resolve(ramming);
            heavyReboundSpeed = contacts.ReboundSpeed;
            heavyReboundNormal = contacts.ReboundNormal;
            blockedByHostile = contacts.Hostile;
            blockedByProtected = contacts.Protected;
            return contacts.Blocked;
        }

        // VF advances in whole cells on a ramp route. Check the new footprint before it commits the step.
        internal static bool ClearRampStep(VehiclePawn vehicle, VehiclePhysicsBody body, IntVec3 next, int tick)
        {
            var map = vehicle.Map;
            var current = vehicle.OccupiedRect();
            var footprint = GenAdj.OccupiedRect(next, vehicle.Rotation, vehicle.def.size);
            foreach (var cell in footprint)
            {
                if (current.Contains(cell) || !cell.InBounds(map)) continue;
                var things = map.thingGrid.ThingsListAtFast(cell);
                for (int i = things.Count - 1; i >= 0; i--)
                {
                    if (things[i] is not Pawn pawn || pawn is VehiclePawn || pawn.Dead || body.Damage.PawnScale(vehicle, pawn) > 0f)
                        continue;
                    float heading = vehicle.Rotation.AsAngle;
                    VehicleOBBCollision.ComputeObbAxes(heading, out var right, out var forward);
                    var center = new Vector2((footprint.minX + footprint.maxX + 1) * 0.5f, (footprint.minZ + footprint.maxZ + 1) * 0.5f);
                    var start = new Vector2(cell.x + 0.5f, cell.z + 0.5f);
                    var contacts = new EntityContacts(vehicle, body, VehiclePhysicsEngine.GetCachedProfile(vehicle),
                        center, heading, right, forward, tick, 0f);
                    var side = Vector2.Dot(start - center, right) >= 0f ? right : -right;
                    if (!contacts.TryYield(pawn, start, side, EstimatePawnBodyRadius(pawn))) return false;
                }
            }
            return true;
        }

        private ref struct EntityContacts(VehiclePawn vehicle, VehiclePhysicsBody body, VehiclePhysicsProfile p,
            Vector2 pos, float headingDeg, Vector2 right, Vector2 forward, int curTick, float speed)
        {
            internal float ReboundSpeed;
            internal Vector2 ReboundNormal;
            internal bool Hostile, Protected, Blocked;

            private float massVehKg, massVehTon, vehBluntArmor, dirSign, moveDeltaMag;
            private Thing instigator;
            private Vector2 travelDir, prevRight, prevFwd, moveDir;

            internal void Resolve(bool ramming)
            {
                ReboundNormal = -forward;
                massVehKg = Mathf.Max(250f, p.EffectiveMassKg);
                massVehTon = massVehKg / 1000f;
                vehBluntArmor = GetBluntArmor(vehicle);
                instigator = GetDriverOrVehicle(vehicle);
                dirSign = body.ForwardSpeed >= 0f ? 1f : -1f;
                travelDir = forward * dirSign;

                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out prevRight, out prevFwd);
                Vector2 moveDelta = pos - body.Pos;
                moveDeltaMag = moveDelta.magnitude;
                moveDir = moveDeltaMag > 0.0005f ? moveDelta / moveDeltaMag : travelDir;

                for (int i = 0; i < ScratchPawns.Count; i++)
                {
                    Pawn target = ScratchPawns[i];
                    if (target == null || target.Destroyed || !target.Spawned || target.Dead)
                    {
                        continue;
                    }

                    float pawnScale = target is VehiclePawn ? (ProtectVehicle(vehicle, target) ? 0f : 1f)
                        : body.Damage.PawnScale(vehicle, target);
                    bool protectedTarget = pawnScale <= 0f;
                    bool allowCollision = ramming && !protectedTarget;

                    if (target is VehiclePawn otherVeh)
                        ResolveVehicle(otherVeh, protectedTarget);
                    else
                        ResolvePawn(target, pawnScale, protectedTarget, allowCollision);
                }
            }

            private void ResolveVehicle(VehiclePawn otherVeh, bool protectedTarget)
            {
                if (VehicleHeadingEngine.IsFlying(otherVeh))
                {
                    return;
                }

                // Exact 2D SAT OBB-vs-OBB test using zero-stat O(1) hull extents (eliminates thin-air phantom hits & per-tick stat queries!)
                Vector2 otherPos;
                float otherHead;
                if (!VehiclePhysicsEngine.TryGetContinuousPose(otherVeh, out otherPos, out otherHead, out _))
                {
                    Vector3 otc = otherVeh.TrueCenter();
                    otherPos = new Vector2(otc.x, otc.z);
                    otherHead = VehicleHeadingEngine.ClampAngle360(otherVeh.FullRotation.AsAngle);
                }
                VehicleStatConverter.GetHullHalfExtents(otherVeh.VehicleDef, out float oHw, out float oHl);

                if (!VehicleOBBCollision.IntersectsObb(
                    pos, headingDeg, p.HalfWidth * 0.94f, p.HalfLength * 0.94f,
                    otherPos, otherHead, oHw * 0.94f, oHl * 0.94f,
                    out _, out _))
                {
                    return;
                }

                // Separating motion check: if proposedPos moves strictly away from otherVeh, let vehicles pull apart freely!
                Vector2 toOtherPrev = otherPos - body.Pos;
                Vector2 toOtherNext = otherPos - pos;
                if (moveDeltaMag > 0.0005f &&
                    toOtherNext.sqrMagnitude > toOtherPrev.sqrMagnitude + 0.0003f &&
                    Vector2.Dot(moveDir, toOtherPrev) <= 0.05f * toOtherPrev.magnitude)
                {
                    return;
                }

                if (protectedTarget)
                {
                    Protected = Blocked = true;
                    ReboundNormal = -travelDir;
                    ReboundSpeed = 0.08f;
                    return;
                }

                if (body.RecentHitThingTicks.TryGetValue(otherVeh.thingIDNumber, out int vLast) && curTick - vLast < 4)
                {
                    // Only block during debounce if the pushed vehicle is NOT actively rolling away ahead of us!
                    bool otherRollingAway = VehiclePhysicsEngine.TryGetVelocity(otherVeh, out _, out Vector2 otherVel) &&
                                            Vector2.Dot(otherVel, travelDir) > 0.25f;
                    if (!otherRollingAway)
                    {
                        Blocked = true;
                        Hostile = true;
                    }
                    return;
                }

                body.RecentHitThingTicks[otherVeh.thingIDNumber] = curTick;
                VehiclePhysicsEngine.RefreshFullSpeedCharge(body);
                bool pushedClear = ResolveVehicleToVehicleImpact(
                    vehicle, body, p, otherVeh, pos, travelDir, speed, massVehKg, vehBluntArmor, true,
                    out float vReb, out Vector2 vNorm, chainDepth: 0);
                if (!pushedClear)
                {
                    Blocked = true;
                    Hostile = true;
                    if (vReb > ReboundSpeed)
                    {
                        ReboundSpeed = vReb;
                        ReboundNormal = vNorm;
                    }
                }
            }

            private void ResolvePawn(Pawn target, float pawnScale, bool protectedTarget, bool allowCollision)
            {
                if (body.DisembarkGraceUntilTick.Count > 0 &&
                    body.DisembarkGraceUntilTick.TryGetValue(target.thingIDNumber, out int graceUntil))
                {
                    if (curTick < graceUntil)
                    {
                        return;
                    }
                    body.DisembarkGraceUntilTick.Remove(target.thingIDNumber);
                }

                Vector3 tPos3 = target.Position.ToVector3Shifted();
                Vector2 tPos = new Vector2(tPos3.x, tPos3.z);
                Vector2 rel = tPos - pos;
                float localX = Vector2.Dot(rel, right);
                float localZ = Vector2.Dot(rel, forward);
                float pawnRadius = EstimatePawnBodyRadius(target);

                // Give pedestrians room to step aside before VF occupies the next row of cells.
                float frontGap = Mathf.Abs(localZ) - p.HalfLength - pawnRadius;
                bool approaching = protectedTarget && speed >= 0.20f && Vector2.Dot(rel, travelDir) > 0f;
                if (Mathf.Abs(localX) > p.HalfWidth + pawnRadius + 0.12f ||
                    frontGap > (approaching ? 0.75f : 0.16f))
                {
                    return;
                }

                Vector2 sideDir = localX >= 0f ? right : -right;
                Vector2 awayFromVeh = rel.sqrMagnitude > 0.001f ? rel.normalized : travelDir;

                // Rigid-body separating constraint: compare previous vs proposed OBB penetration.
                // Never block or re-strike a standing/heavy unit that the vehicle is actively pulling AWAY from
                // (or that sits behind the hull's trailing half while the vehicle drives forward into open ground)!
                Vector2 prevRel = tPos - body.Pos;
                float prevLx = Vector2.Dot(prevRel, prevRight);
                float prevLz = Vector2.Dot(prevRel, prevFwd);
                float prevPen = Mathf.Min((p.HalfWidth + pawnRadius) - Mathf.Abs(prevLx),
                                          (p.HalfLength + pawnRadius) - Mathf.Abs(prevLz));
                float penXNow = (p.HalfWidth + pawnRadius) - Mathf.Abs(localX);
                float penZNow = (p.HalfLength + pawnRadius) - Mathf.Abs(localZ);
                float nextPen = Mathf.Min(penXNow, penZNow);
                float approachDot = Vector2.Dot(moveDir, awayFromVeh);
                float alongTravel = Vector2.Dot(rel, travelDir);
                bool separatingFromPawn = (nextPen <= prevPen + 0.006f && approachDot <= 0.16f) ||
                                          (alongTravel < -p.HalfLength * 0.22f && approachDot < 0.05f);
                bool isFlankContact = penXNow < penZNow;

                // Parked vehicles also run contact checks. Only yield to an approaching hull.
                if (protectedTarget)
                {
                    if (separatingFromPawn || nextPen <= prevPen) return;
                    if (TryYield(target, tPos, sideDir, pawnRadius))
                    {
                        body.ForwardSpeed *= 0.92f;
                    }
                    else if (frontGap <= 0.16f)
                    {
                        Protected = Blocked = true;
                        ReboundNormal = -travelDir;
                        ReboundSpeed = 0.08f;
                    }
                    return;
                }

                // Check debounce BEFORE expensive GetStatValue (Mass / MoveSpeed / ArmorRating_Blunt) queries!
                float bodySize = Mathf.Max(0.15f, target.BodySize);
                bool isKnockedDown = IsTemporarilyKnockedDown(target, curTick) || IsCeKnockedDown(target);
                bool inDebounce = body.RecentHitThingTicks.TryGetValue(target.thingIDNumber, out int lastTick) && curTick - lastTick < 8;
                if (inDebounce)
                {
                    bool quickProne = target.Downed || isKnockedDown;
                    if (quickProne && Mathf.Abs(localX) <= p.HalfWidth + 0.15f && Mathf.Abs(localZ) <= p.HalfLength + 0.15f)
                    {
                        PinPronePawnUnderHull(target, instigator, curTick);
                    }
                    else if (!quickProne && !separatingFromPawn && nextPen > 0.02f)
                    {
                        float offR = Mathf.Clamp(Mathf.Abs(localX) / Mathf.Max(0.45f, p.HalfWidth), 0f, 1f);
                        Vector2 sepDir = isFlankContact
                            ? (sideDir * 0.88f + travelDir * 0.25f).normalized
                            : (travelDir + sideDir * (offR * 0.35f)).normalized;
                        ClampPawnVisualOutsideObb(target, pos, right, forward, p.HalfWidth, p.HalfLength, pawnRadius, sepDir);
                        if (bodySize >= 2.0f && nextPen > 0.15f)
                        {
                            Blocked = true;
                            Hostile = true;
                        }
                    }
                    return;
                }

                GetCachedPawnStats(target, bodySize, curTick, out float pawnMassKg, out float mobility, out float pawnArmor);
                float pawnHeight = VehicleCollisionPhysics.GetPhysicalHeightMeters(target);
                bool isHeavyEntity = !target.Downed && (bodySize >= 2.0f || pawnMassKg >= 180f);
                bool isProneOrDowned = target.Downed || isKnockedDown || (!isHeavyEntity && mobility <= 0.02f);

                // If pulling away from an upright/heavy unit on our flank or rear, never re-lock or re-hit it!
                if (!isProneOrDowned && separatingFromPawn)
                {
                    return;
                }

                // Relative closing velocity check: separating targets skip phantom re-hits;
                // chasing or wall-pinned targets immediately engage continuous collision with real v_rel!
                bool hasActiveKb = TryGetActiveKnockbackVelocity(target, out Vector2 pawnKbVel);
                float closingSpeed = speed;
                if (hasActiveKb && !isProneOrDowned)
                {
                    float vRel = Vector2.Dot(body.Velocity - pawnKbVel, travelDir);
                    if (vRel <= 0.45f)
                    {
                        TryPushPawnClearOfHull(vehicle.Map, target, pos, right, forward,
                            p.HalfWidth, p.HalfLength, pawnRadius, pawnKbVel.normalized, 0.15f, out _, vehicle);
                        return;
                    }
                    closingSpeed = vRel;
                }

                body.RecentHitThingTicks[target.thingIDNumber] = curTick;
                VehiclePhysicsEngine.RefreshFullSpeedCharge(body);

                float massRatioToPawn = massVehKg / (massVehKg + pawnMassKg);
                float massRatioToVeh = pawnMassKg / (massVehKg + pawnMassKg);
                float kineticE = 0.5f * massVehTon * closingSpeed * closingSpeed;

                bool frontPinGeometry = Mathf.Abs(localX) <= p.HalfWidth + 0.18f && Vector2.Dot(rel, travelDir) >= -p.HalfLength * 0.15f;
                if (frontPinGeometry &&
                    HasSolidBarrierBehind(vehicle.Map, tPos, travelDir, isHeavyEntity ? 1.55f : 1.20f, out Building backingWall) &&
                    (allowCollision || closingSpeed >= 1.2f))
                {
                    ResolveWallPinCrush(vehicle, body, p, target, backingWall, travelDir,
                        Mathf.Max(closingSpeed, 0.6f), massVehKg, pawnMassKg, pawnArmor, vehBluntArmor,
                        isHeavyEntity, instigator, curTick, out float pReb, out Vector2 pNorm);
                    // Keep vehicle physically blocked while pinned entity survives against unbroken wall (no clipping through them!)
                    if (!target.Dead && (backingWall == null || !backingWall.Destroyed))
                    {
                        Blocked = true;
                        Hostile = true;
                        if (pReb > ReboundSpeed)
                        {
                            ReboundSpeed = pReb;
                            ReboundNormal = pNorm;
                        }
                    }
                    return;
                }

                var impact = new PawnImpact
                {
                    Target = target,
                    PawnScale = pawnScale,
                    WorldPosition = tPos3,
                    Position = tPos,
                    LocalX = localX,
                    LocalZ = localZ,
                    PawnRadius = pawnRadius,
                    SideDir = sideDir,
                    AwayFromVehicle = awayFromVeh,
                    IsFlankContact = isFlankContact,
                    BodySize = bodySize,
                    PawnMassKg = pawnMassKg,
                    ClosingSpeed = closingSpeed,
                    MassRatioToPawn = massRatioToPawn,
                    MassRatioToVehicle = massRatioToVeh,
                    KineticEnergy = kineticE,
                    Mobility = mobility,
                    PawnArmor = pawnArmor,
                };
                if (isProneOrDowned || pawnHeight < 0.42f)
                    ResolveUnderHull(impact);
                else if (speed < 0.20f && !allowCollision)
                    return;
                else if (isHeavyEntity)
                    ResolveHeavyPawn(impact);
                else if (closingSpeed < 2.8f)
                    ResolveLowSpeedShove(impact);
                else
                    ResolveImpact(impact);
            }

            private struct PawnImpact
            {
                internal Pawn Target;
                internal float PawnScale, LocalX, LocalZ, PawnRadius, BodySize, PawnMassKg, ClosingSpeed, MassRatioToPawn, MassRatioToVehicle, KineticEnergy, Mobility, PawnArmor;
                internal bool IsFlankContact;
                internal Vector3 WorldPosition;
                internal Vector2 Position, SideDir, AwayFromVehicle;
            }

            private void ResolveUnderHull(in PawnImpact impact)
            {
                // Only apply undercarriage overrun when actually underneath the vehicle's footprint (not merely near bumper!)
                bool underFootprint = Mathf.Abs(impact.LocalX) <= p.HalfWidth + 0.22f && Mathf.Abs(impact.LocalZ) <= p.HalfLength + 0.22f;
                if (!underFootprint)
                {
                    return;
                }

                // Prevent pawn from ever standing up while pinned underneath the vehicle!
                PinPronePawnUnderHull(impact.Target, instigator, curTick);

                // Track/wheel lanes deal full crush; center hull belly cleanly straddles small/medium prone pawns
                // (0 crush damage while pinned prone) and applies discounted belly scrape only to giant downed creatures.
                float innerClearHalfW = VehicleEnvironmentPhysics.ComputeInnerBellyClearanceHalfWidth(p);
                bool underTrackLane = Mathf.Abs(impact.LocalX) >= innerClearHalfW;
                if (!underTrackLane && impact.BodySize <= 1.35f)
                {
                    body.RecentHitThingTicks[impact.Target.thingIDNumber] = curTick + 8;
                    return;
                }

                // Nonlinear vehicle-mass ground pressure scaling (native RimWorld/CE armor handles mitigation via crushAp;
                // no manual double-dividing by CE MPa armor!):
                //   1.1t Jeep  -> 10..22/pulse  | 15t Light Tank -> 65..95/pulse
                //   36t ZTZ-59 -> 125..160/pulse | 60t M1A2      -> 160..195/pulse
                float weightPressure = Mathf.Pow(Mathf.Max(0.4f, massVehTon), 0.75f) * 8.5f;
                float crushDmg;
                int nextPulseExtraTicks;
                if (speed < 0.25f)
                {
                    // Parked / stationary weight pinning: weight rests on tracks/wheels, not the center belly!
                    if (!underTrackLane || massVehTon < 2.5f)
                    {
                        body.RecentHitThingTicks[impact.Target.thingIDNumber] = curTick + 12;
                        return;
                    }
                    crushDmg = Mathf.Clamp(weightPressure * 0.52f, 14f, 88f);
                    nextPulseExtraTicks = 14; // ~0.37s per static weight crush pulse
                }
                else
                {
                    // Rolling continuous undercarriage crush (full under tracks/wheels, 0.30x belly scrape for giant bodies > 1.35)
                    crushDmg = Mathf.Clamp(weightPressure + massVehTon * speed * 1.15f, 12f, 195f);
                    if (!underTrackLane)
                    {
                        crushDmg = Mathf.Clamp(crushDmg * 0.30f, 5f, 55f);
                        nextPulseExtraTicks = 12;
                    }
                    else
                    {
                        nextPulseExtraTicks = 4; // 8 + 4 = 12 ticks (~0.20s) continuous rolling crush
                    }
                }
                if (impact.BodySize < 0.6f) crushDmg *= 0.85f;

                float crushAp = ComputeBluntArmorPen(massVehTon, speed, scaleMult: 1.15f, isTracked: p.DriveType == VehicleDriveType.Tracked);
                ApplyImpactDamage(impact.Target, crushDmg, crushAp, instigator, impact.PawnScale);
                body.RecentHitThingTicks[impact.Target.thingIDNumber] = curTick + nextPulseExtraTicks;
                body.EntityOverrunCount++;
                body.TotalDamageDealt += crushDmg * impact.PawnScale;
                if (speed >= 0.25f)
                {
                    body.ForwardSpeed *= Mathf.Clamp(1f - impact.MassRatioToVehicle * 0.35f, 0.84f, 0.99f);
                    VehiclePhysicsEngine.ApplyImpulse(vehicle, -travelDir, Mathf.Clamp(0.05f + impact.MassRatioToVehicle * 0.25f, 0.05f, 0.20f));
                    VfxPrimitives.EmitImpactDustBurst(vehicle.Map, impact.WorldPosition, travelDir, 1.05f, VfxPalette.DustSoil, puffCount: 2);
                }
            }

            private void ResolveHeavyPawn(in PawnImpact impact)
            {
                // True 2-body momentum exchange for heavy mechanoids & giants (zero fixed knockback floor!):
                // Heavy armored frames have high ground friction & bracing (a_fric ~ 22..40 c/s^2),
                // so a full-speed MBT shoves a Centipede ~1.5..2.8 cells instead of punting it 12 cells across the map!
                float heavyOffset = Mathf.Clamp(Mathf.Abs(impact.LocalX) / Mathf.Max(0.5f, p.HalfWidth), 0f, 1f);
                Vector2 shoveDir = impact.IsFlankContact
                    ? (impact.SideDir * 0.88f + travelDir * 0.25f).normalized
                    : (travelDir + impact.SideDir * (heavyOffset * 0.32f)).normalized;
                float heavyFriction = 22f * Mathf.Clamp(impact.BodySize / 2.5f, 0.85f, 1.85f);
                ComputeMomentumExchange(massVehKg, impact.PawnMassKg, impact.ClosingSpeed, restitution: 0.26f, frictionDecel: heavyFriction,
                    out float mechPostSpd, out float totalMechDist, out float vehDv);
                totalMechDist = Mathf.Min(totalMechDist, 3.6f);

                // Rigid hull ejection with full impact.PawnRadius clearance so giant Centipedes never overlap the front glacis!
                bool ejected = TryPushPawnClearOfHull(vehicle.Map, impact.Target, pos, right, forward,
                    p.HalfWidth, p.HalfLength, impact.PawnRadius, shoveDir, 0.20f, out Vector2 ejectedPos, vehicle);
                float movedDuringEject = Vector2.Distance(impact.Position, ejectedPos);
                float remDist = Mathf.Max(0f, totalMechDist - movedDuringEject);

                float pinMult = ejected ? 1.0f : 1.45f;
                float mechDmg = Mathf.Clamp((18f + massVehTon * 4.5f + impact.KineticEnergy * 2.4f * impact.MassRatioToPawn * pinMult), 16f, 180f);
                int stunTicks = Mathf.RoundToInt(Mathf.Clamp(22f + mechPostSpd * 10f, 20f, 130f));

                float mechAp = ComputeBluntArmorPen(massVehTon, impact.ClosingSpeed, scaleMult: 1.10f, isTracked: p.DriveType == VehicleDriveType.Tracked);
                ApplyImpactDamage(impact.Target, mechDmg, mechAp, instigator, impact.PawnScale);
                VehicleVfxAndAudio.PlayEntityImpactSound(vehicle, impact.Target, impact.ClosingSpeed);
                impact.Target.stances?.stunner?.StunFor(stunTicks, instigator, addBattleLog: false);
                body.CollisionLoadBoost = Mathf.Max(body.CollisionLoadBoost, 0.68f);
                body.ActivePushingTicks = Mathf.Max(body.ActivePushingTicks, 20);

                if (ejected && remDist >= 0.35f)
                {
                    Thing launchTarget = impact.Target.Dead ? (Thing)impact.Target.Corpse : impact.Target;
                    bool usedRagdoll = remDist >= 1.25f && TryLaunchThingViaRagdollPhysics(launchTarget, vehicle, shoveDir, remDist, mechDmg * 0.45f, impact.PawnScale);
                    if (!usedRagdoll && !impact.Target.Dead)
                    {
                        EnqueueKnockback(impact.Target, vehicle, shoveDir, remDist, Mathf.Max(mechPostSpd, 3.5f), heavyLaunch: impact.ClosingSpeed >= 3.2f);
                    }
                }

                float recoilMult = Mathf.Clamp(vehicle.PawnCollisionRecoilMultiplier, 0.02f, 0.5f);
                float mechHardness = impact.Target.RaceProps?.IsMechanoid == true ? 1.25f : 0.72f;
                float selfDmg = Mathf.Clamp(
                    impact.KineticEnergy * impact.MassRatioToVehicle * mechHardness * 3.2f * (recoilMult / 0.1f) / (1f + vehBluntArmor * 1.4f),
                    0f,
                    45f);
                if (selfDmg >= 1.5f && body.Damage.hull > 0f)
                {
                    vehicle.TakeDamage(new DamageInfo(DamageDefOf.Blunt, selfDmg * body.Damage.hull, 0.15f, -1f, impact.Target));
                    body.TotalSelfDamageTaken += selfDmg * body.Damage.hull;
                }

                body.HeavyClashCount++;
                body.TotalDamageDealt += mechDmg * impact.PawnScale;
                // True momentum-conserving vehicle deceleration + ground-plowing impulse
                if (ejected)
                {
                    float nextMag = Mathf.Max(0.15f, Mathf.Abs(body.ForwardSpeed) - vehDv - (0.35f + impact.MassRatioToVehicle * 1.4f));
                    body.ForwardSpeed = dirSign * nextMag;
                }
                else
                {
                    body.ForwardSpeed *= 0.15f;
                }
                VehiclePhysicsEngine.ApplyImpulse(vehicle, -impact.AwayFromVehicle, Mathf.Clamp(0.20f + impact.MassRatioToVehicle * 0.9f, 0.18f, 0.58f));
                VfxPrimitives.EmitImpactDustBurst(vehicle.Map, impact.WorldPosition, impact.AwayFromVehicle, 1.85f, VfxPalette.StoneDebris, puffCount: 4);

                if (!ejected || (massVehKg < impact.PawnMassKg * 2.2f && impact.ClosingSpeed < 3.0f))
                {
                    Blocked = true;
                    Hostile = true;
                    ReboundNormal = -impact.AwayFromVehicle;
                    ReboundSpeed = Mathf.Clamp(impact.ClosingSpeed * 0.28f, 0.40f, 1.4f);
                }
            }

            internal bool TryYield(Pawn pawn, Vector2 start, Vector2 side, float radius)
            {
                if (pawn.Downed || pawn.BodySize >= 2f || !CanYield(pawn) ||
                    IsTemporarilyKnockedDown(pawn, curTick) || IsCeKnockedDown(pawn) ||
                    (body.RecentHitThingTicks.TryGetValue(pawn.thingIDNumber, out int last) && curTick - last < 8))
                    return false;
                GetCachedPawnStats(pawn, Mathf.Max(0.15f, pawn.BodySize), curTick, out float mass, out float movement, out _);
                if (movement <= 0.02f || mass >= 180f ||
                    (!StepAside(pawn, start, side, radius) && !StepAside(pawn, start, -side, radius)))
                    return false;
                body.RecentHitThingTicks[pawn.thingIDNumber] = curTick;
                body.EntityShoveCount++;
                return true;
            }

            private bool CanYield(Pawn pawn)
            {
                if (pawn.pather == null || pawn.stances?.FullBodyBusy != false) return false;
                if (pawn.GetPosture() == PawnPosture.Standing)
                    return pawn.pather.Moving || pawn.CurJobDef == JobDefOf.Wait_Wander ||
                           (pawn.CurJobDef == JobDefOf.Wait && !pawn.CurJob.playerForced);

                return pawn.RaceProps.Animal && pawn.Faction == null && pawn.HostFaction == null &&
                       pawn.CurJobDef == JobDefOf.LayDown && !pawn.CurJob.targetA.HasThing &&
                       !pawn.CurJob.playerForced && !pawn.CurJob.forceSleep && !pawn.Awake() &&
                       !pawn.HostileTo(vehicle) && !HealthAIUtility.ShouldSeekMedicalRest(pawn);
            }

            private bool StepAside(Pawn pawn, Vector2 start, Vector2 side, float radius)
            {
                // VF may already register the bumper on the pawn's row when restarting.
                var overlap = vehicle.OccupiedRect().Contains(pawn.Position) ? vehicle : null;
                if (!TryWalkRayClearOfObb(vehicle.Map, pawn.Position, start, side, 3f,
                        pos, right, forward, p.HalfWidth, p.HalfLength, radius + 0.12f,
                        out IntVec3 cell, out _, pawn, overlap))
                    return false;

                // Release the old sleeping spot only after finding a safe exit.
                if (pawn.GetPosture() != PawnPosture.Standing)
                    RestUtility.WakeUp(pawn, startNewJob: false);
                pawn.Position = cell;
                pawn.pather.ResetToCurrentPosition();
                ClampPawnVisualOutsideObb(pawn, pos, right, forward, p.HalfWidth, p.HalfLength, radius, side);
                return true;
            }

            private void ResolveLowSpeedShove(in PawnImpact impact)
            {
                bool canSidestep = impact.Mobility >= 0.62f && impact.ClosingSpeed < (2.0f + impact.Mobility * 1.0f);
                if (canSidestep && HasClearSidestepCell(vehicle.Map, impact.Position, impact.SideDir))
                {
                    Vector2 shoveDir = (impact.SideDir * 0.85f + travelDir * 0.15f).normalized;
                    TryPushPawnClearOfHull(vehicle.Map, impact.Target, pos, right, forward, p.HalfWidth, p.HalfLength, impact.PawnRadius, shoveDir, 0.25f, out _, vehicle);
                    float shoveDist = Mathf.Clamp(1.25f + impact.ClosingSpeed * 0.35f, 1.1f, 2.2f);
                    EnqueueKnockback(impact.Target, vehicle, shoveDir, shoveDist, Mathf.Max(speed * 1.4f + 4.0f, 6.8f), heavyLaunch: false);

                    float bruise = Mathf.Clamp(2.5f + impact.ClosingSpeed * 2.5f * impact.MassRatioToPawn, 2f, 10f);
                    ApplyImpactDamage(impact.Target, bruise, 0.1f, instigator, impact.PawnScale);
                    impact.Target.stances?.stunner?.StunFor(18, instigator, addBattleLog: false);
                    body.TotalDamageDealt += bruise * impact.PawnScale;
                    body.EntityShoveCount++;
                    body.ForwardSpeed *= 0.96f;
                }
                else
                {
                    // Sluggish / crippled / cornered -> Stage 1 Knockdown right in front of the hull!
                    float bumpDmg = Mathf.Clamp((8f + massVehTon * (2.0f + impact.ClosingSpeed * 2.0f)) / (1f + impact.PawnArmor * 0.55f), 8f, 30f);
                    bool ejected = TryPushPawnClearOfHull(vehicle.Map, impact.Target, pos, right, forward,
                        p.HalfWidth, p.HalfLength, impact.PawnRadius, travelDir, 0.15f, out _, vehicle);
                    if (!ejected) bumpDmg *= 1.6f; // Wall-pin crush!

                    ApplyImpactDamage(impact.Target, bumpDmg, 0.24f, instigator, impact.PawnScale);
                    ApplyKnockdownState(impact.Target, instigator, curTick, 95);
                    if (ejected && !impact.Target.Dead)
                    {
                        EnqueueKnockback(impact.Target, vehicle, (travelDir * 0.78f + impact.SideDir * 0.22f).normalized, 0.9f, Mathf.Max(speed + 4.5f, 6.5f), heavyLaunch: false);
                    }

                    body.EntityKnockdownCount++;
                    body.TotalDamageDealt += bumpDmg * impact.PawnScale;
                    body.ForwardSpeed *= Mathf.Clamp(1f - impact.MassRatioToVehicle * 0.45f, 0.86f, 0.98f);
                    VehiclePhysicsEngine.ApplyImpulse(vehicle, -travelDir, 0.08f);
                    VfxPrimitives.EmitImpactDustBurst(vehicle.Map, impact.WorldPosition, travelDir, 0.95f, VfxPalette.DustSoil, puffCount: 2);
                }
            }

            private void ResolveImpact(in PawnImpact impact)
            {
                bool deadCenterHit = Mathf.Abs(impact.LocalX) < p.HalfWidth * 0.58f;
                if (deadCenterHit)
                {
                    // Stage 1 (Dead-Center Impact): True momentum knock-forward onto the ground ahead of tracks
                    // (higher tumble drag = 21 c/s^2 -> ~0.3..2.0c purely from speed & mass ratio, zero fixed floor!)
                    ComputeMomentumExchange(massVehKg, impact.PawnMassKg, impact.ClosingSpeed, restitution: 0.16f, frictionDecel: 21f * Mathf.Clamp(impact.BodySize, 0.7f, 1.8f),
                        out float kdSpd, out float totalKdDist, out float vehDv);
                    totalKdDist = Mathf.Min(totalKdDist, 2.4f);

                    float bumperDmg = Mathf.Clamp(12f + impact.KineticEnergy * 0.48f * impact.MassRatioToPawn, 12f, 44f);
                    int kdTicks = Mathf.RoundToInt(Mathf.Clamp(95f + impact.ClosingSpeed * 14f, 95f, 180f));

                    bool ejected = TryPushPawnClearOfHull(vehicle.Map, impact.Target, pos, right, forward,
                        p.HalfWidth, p.HalfLength, impact.PawnRadius, travelDir, 0.15f, out Vector2 ejectedPos, vehicle);
                    float movedDuringEject = Vector2.Distance(impact.Position, ejectedPos);
                    float remDist = Mathf.Max(0f, totalKdDist - movedDuringEject);
                    if (!ejected)
                    {
                        bumperDmg = Mathf.Clamp(bumperDmg * 1.45f, 20f, 56f);
                    }

                    float bumpAp = ComputeBluntArmorPen(massVehTon, impact.ClosingSpeed, scaleMult: 0.85f, isTracked: p.DriveType == VehicleDriveType.Tracked);
                    ApplyImpactDamage(impact.Target, bumperDmg, bumpAp, instigator, impact.PawnScale);
                    VehicleVfxAndAudio.PlayEntityImpactSound(vehicle, impact.Target, impact.ClosingSpeed);
                    ApplyKnockdownState(impact.Target, instigator, curTick, kdTicks);
                    if (ejected && remDist >= 0.30f)
                    {
                        Thing launchTarget = impact.Target.Dead ? (Thing)impact.Target.Corpse : impact.Target;
                        bool usedRagdoll = ragdollAvailable && remDist >= 1.15f &&
                            TryLaunchThingViaRagdollPhysics(launchTarget, vehicle, travelDir, remDist, bumperDmg * 0.6f, impact.PawnScale);
                        if (!usedRagdoll && !impact.Target.Dead)
                        {
                            EnqueueKnockback(impact.Target, vehicle, travelDir, remDist, Mathf.Max(kdSpd, 3.2f), heavyLaunch: false);
                        }
                    }

                    body.EntityKnockdownCount++;
                    body.TotalDamageDealt += bumperDmg * impact.PawnScale;
                    body.ForwardSpeed = dirSign * Mathf.Max(0f, Mathf.Abs(body.ForwardSpeed) - vehDv);
                    VehiclePhysicsEngine.ApplyImpulse(vehicle, -travelDir, 0.11f);
                }
                else
                {
                    // High-speed bumper corner launch (撞飞):
                    // Pure 2-body momentum transfer (e = 0.22, human tumble friction a = 14.5 * impact.BodySize c/s^2, zero fixed minimum!):
                    //   v=3 c/s -> ~0.45c | v=6 c/s -> ~1.8c | v=9 c/s -> ~4.1c | v=11 c/s -> ~5.5c (capped 6.0c)
                    float cornerOffset = Mathf.Clamp(Mathf.Abs(impact.LocalX) / Mathf.Max(0.45f, p.HalfWidth), 0f, 1f);
                    Vector2 launchDir = (travelDir + impact.SideDir * (cornerOffset * 0.34f)).normalized;
                    float humanFriction = 14.5f * Mathf.Clamp(impact.BodySize, 0.65f, 2.0f);
                    ComputeMomentumExchange(massVehKg, impact.PawnMassKg, impact.ClosingSpeed, restitution: 0.22f, frictionDecel: humanFriction,
                        out float launchSpd, out float totalLaunchDist, out float vehDv);
                    totalLaunchDist = Mathf.Min(totalLaunchDist, 5.8f);

                    bool ejected = TryPushPawnClearOfHull(vehicle.Map, impact.Target, pos, right, forward,
                        p.HalfWidth, p.HalfLength, impact.PawnRadius, launchDir, 0.20f, out Vector2 ejectedPos, vehicle);
                    float movedDuringEject = Vector2.Distance(impact.Position, ejectedPos);
                    float remDist = Mathf.Max(0f, totalLaunchDist - movedDuringEject);

                    float impactDmg = Mathf.Clamp(16f + impact.KineticEnergy * 1.15f * impact.MassRatioToPawn, 18f, 92f);
                    if (!ejected) impactDmg = Mathf.Clamp(impactDmg * 1.45f, 28f, 115f);
                    int kdTicks = Mathf.RoundToInt(Mathf.Clamp(95f + impact.ClosingSpeed * 16f, 95f, 195f));

                    float launchAp = ComputeBluntArmorPen(massVehTon, impact.ClosingSpeed, scaleMult: 0.95f, isTracked: p.DriveType == VehicleDriveType.Tracked);
                    ApplyImpactDamage(impact.Target, impactDmg, launchAp, instigator, impact.PawnScale);
                    VehicleVfxAndAudio.PlayEntityImpactSound(vehicle, impact.Target, impact.ClosingSpeed);
                    ApplyKnockdownState(impact.Target, instigator, curTick, kdTicks);

                    if (ejected && remDist >= 0.35f)
                    {
                        Thing launchTarget = impact.Target.Dead ? (Thing)impact.Target.Corpse : impact.Target;
                        bool usedRagdoll = remDist >= 1.15f && TryLaunchThingViaRagdollPhysics(launchTarget, vehicle, launchDir, remDist, Mathf.Clamp(impact.ClosingSpeed * 4.2f, 12f, 44f), impact.PawnScale);
                        if (!usedRagdoll && !impact.Target.Dead)
                        {
                            EnqueueKnockback(impact.Target, vehicle, launchDir, remDist, Mathf.Max(launchSpd, 4.0f), heavyLaunch: true);
                        }
                    }

                    body.EntityLaunchCount++;
                    body.TotalDamageDealt += impactDmg * impact.PawnScale;
                    body.ForwardSpeed = dirSign * Mathf.Max(0f, Mathf.Abs(body.ForwardSpeed) - vehDv);
                    VehiclePhysicsEngine.ApplyImpulse(vehicle, -travelDir, Mathf.Clamp(0.09f + impact.ClosingSpeed * 0.015f, 0.09f, 0.24f));
                }

                VfxPrimitives.EmitImpactDustBurst(vehicle.Map, impact.WorldPosition, travelDir, 1.35f, VfxPalette.DustSoil, puffCount: 3);
            }
        }
    }
}
