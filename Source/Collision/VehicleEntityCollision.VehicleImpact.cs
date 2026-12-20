using CH4AcKO3.ImmersionCore.Vfx;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleEntityCollision
    {
        private static bool ResolveVehicleToVehicleImpact(
            VehiclePawn self,
            VehiclePhysicsBody selfBody,
            VehiclePhysicsProfile selfProf,
            VehiclePawn other,
            Vector2 selfProposedPos,
            Vector2 travelDir,
            float selfSpeed,
            float selfMassKg,
            float selfArmor,
            bool allowCollision,
            out float selfReboundSpd,
            out Vector2 pushNormal,
            int chainDepth = 0)
        {
            selfReboundSpd = 0f;
            VehiclePhysicsBody otherBody = VehiclePhysicsEngine.SupportsPhysics(other)
                ? VehiclePhysicsEngine.EnsureInitialized(other)
                : null;

            Vector2 otherPos;
            if (otherBody != null) otherPos = otherBody.Pos;
            else
            {
                Vector3 center = other.TrueCenter();
                otherPos = new Vector2(center.x, center.z);
            }

            Vector2 delta = selfBody.Pos - otherPos;
            pushNormal = delta.sqrMagnitude > 0.001f ? delta.normalized : -travelDir;
            Vector2 pushDir = -pushNormal; // Points from self -> other

            VehiclePhysicsProfile otherProf = VehiclePhysicsEngine.GetCachedProfile(other);
            float otherMassKg = Mathf.Max(250f, otherProf.EffectiveMassKg > 1f ? otherProf.EffectiveMassKg : other.GetStatValue(VehicleStatDefOf.Mass));
            float otherArmor = GetBluntArmor(other);

            Vector2 otherVel = otherBody != null ? otherBody.Velocity : Vector2.zero;
            float relClosing = Mathf.Max(0f, Vector2.Dot(selfBody.Velocity - otherVel, pushDir));
            float effectiveRelSpeed = Mathf.Max(relClosing, selfSpeed * 0.45f);

            float totalMass = selfMassKg + otherMassKg;
            float selfRatio = otherMassKg / totalMass;
            float otherRatio = selfMassKg / totalMass;

            bool otherUnpowered = !other.Drafted || !other.CanMoveFinal || (otherBody != null && !otherBody.HasActiveOrder);
            float selfMassTon = selfMassKg / 1000f;
            float otherMassTon = otherMassKg / 1000f;

            // Compute off-center corner lever arm for realistic chassis pivot/spin torque!
            Vector2 bumperContact = selfProposedPos + travelDir * selfProf.HalfLength;
            Vector2 lever = bumperContact - otherPos;
            // In CW-from-North coordinates, cross(lever, pushDir) with sign flipped rotates CW when pushing left-front / right-rear
            float crossZ = -(lever.x * pushDir.y - lever.y * pushDir.x);

            if (effectiveRelSpeed > 1.65f)
            {
                // High-speed 2-body kinetic collision: momentum exchange + angular spin + CE/VF-safe collision damage + camera shake
                float restitution = 0.20f;
                float impulseDvOther = (1f + restitution) * effectiveRelSpeed * otherRatio;
                float impulseDvSelf = (1f + restitution) * effectiveRelSpeed * selfRatio;

                float selfArmorNorm = ceLoaded ? Mathf.Clamp(selfArmor / 28f, 0f, 3f) : Mathf.Clamp(selfArmor, 0f, 3f);
                float otherArmorNorm = ceLoaded ? Mathf.Clamp(otherArmor / 28f, 0f, 3f) : Mathf.Clamp(otherArmor, 0f, 3f);
                float relE = 0.5f * (selfMassTon * otherMassTon / Mathf.Max(0.4f, selfMassTon + otherMassTon)) * effectiveRelSpeed * effectiveRelSpeed;

                // Localized primary contact damage (scaled realistically so minor bumps dent armor rather than blowing up fuel/ammo!)
                // ApplyVehicleStructuralShock routes primary hit to the contact cell and spreads mild trace vibration across exterior chassis.
                float dmgToOther = Mathf.Clamp(Mathf.Pow(relE, 0.72f) * 3.2f * (0.45f + otherRatio) / (1f + otherArmorNorm * 0.65f), 2.5f, 72f);
                float dmgToSelf = Mathf.Clamp(Mathf.Pow(relE, 0.72f) * 2.5f * (0.45f + selfRatio) / (1f + selfArmorNorm * 0.65f), 1.5f, 56f);

                VehicleCollisionPhysics.ApplyVehicleStructuralShock(other, self, dmgToOther, otherArmor, 1.15f, 1.15f, effectiveRelSpeed);
                VehicleCollisionPhysics.ApplyVehicleStructuralShock(self, other, dmgToSelf, selfArmor, 1.15f, 1.15f, effectiveRelSpeed);
                float v2vImpulse = (selfMassTon * impulseDvSelf) * 2.0f + dmgToSelf * 1.1f;
                VehicleCollisionPhysics.TriggerImpactCameraShake(self, v2vImpulse, dmgToSelf, isSustainedPush: false);
                VehicleCollisionPhysics.ApplyCrewImpactShock(other, impulseDvOther, dmgToOther, self);
                VehicleCollisionPhysics.ApplyCrewImpactShock(self, impulseDvSelf, dmgToSelf, other);

                VehicleVfxAndAudio.PlayVehicleCrashSound(self, new Vector3(bumperContact.x, 0f, bumperContact.y), effectiveRelSpeed, heavy: effectiveRelSpeed >= 4.0f || dmgToOther >= 25f);
                if (effectiveRelSpeed >= 2.2f)
                {
                    Vector2 sparkDir = new Vector2(-pushDir.y, pushDir.x) * (Rand.Bool ? 1f : -1f) - pushDir * 0.45f;
                    VfxPrimitives.EmitDirectionalSparks(
                        self.Map, bumperContact, sparkDir * Mathf.Clamp(effectiveRelSpeed * 1.15f, 2.5f, 6.5f),
                        count: effectiveRelSpeed >= 4.0f ? 9 : 5, spreadRad: 0.95f, sizeScale: 1.05f);
                }

                selfBody.CollisionLoadBoost = Mathf.Max(selfBody.CollisionLoadBoost, Mathf.Clamp(0.45f + effectiveRelSpeed * 0.08f, 0.45f, 0.85f));
                selfBody.ActivePushingTicks = Mathf.Max(selfBody.ActivePushingTicks, 18);

                if (otherBody != null)
                {
                    VehicleOBBCollision.ComputeObbAxes(otherBody.HeadingDeg, out Vector2 oRight, out Vector2 oFwd);
                    Vector2 impulseVel = pushDir * Mathf.Clamp(impulseDvOther * 1.15f, 0.6f, 8.5f);
                    otherBody.ForwardSpeed += Vector2.Dot(impulseVel, oFwd);
                    otherBody.LateralSpeed += Vector2.Dot(impulseVel, oRight);
                    float yawImpulse = Mathf.Clamp(crossZ * effectiveRelSpeed * otherRatio * 28f, -110f, 110f);
                    otherBody.YawRateDeg = Mathf.Clamp(otherBody.YawRateDeg + yawImpulse, -140f, 140f);
                    otherBody.PassiveCoastTicks = Mathf.Max(otherBody.PassiveCoastTicks, 38);
                    otherBody.PassiveChainForceTicks = Mathf.Max(otherBody.PassiveChainForceTicks, 32);
                    otherBody.BrakingToHalt = !otherBody.HasActiveOrder;
                    VehiclePhysicsEngine.ApplyImpulse(other, pushDir, Mathf.Clamp(0.20f + impulseDvOther * 0.08f, 0.20f, 0.55f));
                }

                selfBody.HeavyClashCount++;
                selfBody.TotalDamageDealt += dmgToOther * VehiclePhysicsEngine.GetBody(other).Damage.hull;
                selfBody.TotalSelfDamageTaken += dmgToSelf * selfBody.Damage.hull;
                selfReboundSpd = Mathf.Clamp(impulseDvSelf * 0.55f, 0.25f, 2.1f);
                VfxPrimitives.EmitImpactDustBurst(self.Map, other.DrawPos, pushDir, 2.0f, VfxPalette.StoneDebris, puffCount: 4);
                return false;
            }

            // Low-speed sustained shoving / bulldozing (e.g. pushing a shut-off, out-of-fuel, or parked vehicle out of the way!)
            if (otherBody != null && (allowCollision || otherUnpowered))
            {
                float selfTraction = selfProf.DriveType == VehicleDriveType.Tracked ? 1.55f : 0.95f;
                float pushForce = selfMassTon * Mathf.Max(1.0f, selfProf.MaxAccel) * selfTraction;
                float resistForce = otherMassTon * (otherUnpowered ? 0.58f : 1.45f) * 1.6f;

                if (pushForce >= resistForce * 0.42f)
                {
                    float pushRatio = Mathf.Clamp(pushForce / Mathf.Max(0.4f, pushForce + resistForce), 0.20f, 0.88f);
                    float shoveSpeed = Mathf.Clamp(Mathf.Max(selfSpeed, 1.25f) * pushRatio * 1.15f, 0.45f, 3.6f);

                    // Check what lies behind the pushed vehicle using our unified OBB + collision model!
                    // Deep water is fluid (NEVER blocks pushing a vehicle into water OR rescuing a bogged vehicle back to shore!).
                    Vector2 nudgedOtherPos = otherBody.Pos + pushDir * Mathf.Clamp(shoveSpeed * 0.08f, 0.06f, 0.20f);
                    ObbCollisionResult behindHit = VehicleOBBCollision.CheckPose(
                        other.Map, other, nudgedOtherPos, otherBody.HeadingDeg,
                        otherProf.HalfWidth * 0.94f, otherProf.HalfLength * 0.94f, allowRamDestructibles: allowCollision);

                    bool behindIsWater = behindHit.Kind == ObbHitKind.ImpassableTerrain &&
                                         other.Map != null &&
                                         behindHit.HitCell.InBounds(other.Map) &&
                                         other.Map.terrainGrid.TerrainAt(behindHit.HitCell)?.IsWater == true;

                    bool blockedBehind = behindHit.Kind != ObbHitKind.Clear &&
                                         !behindIsWater &&
                                         !(behindHit.Kind == ObbHitKind.OtherVehicle && behindHit.HitThing == self);

                    // Unified Chain Resolution:
                    // 1) If another vehicle C is behind B -> recursively chain-push C (up to depth 2)!
                    if (blockedBehind && behindHit.Kind == ObbHitKind.OtherVehicle && behindHit.HitThing is VehiclePawn thirdVeh &&
                        thirdVeh != self && thirdVeh != other && chainDepth < 2 && !ProtectVehicle(other, thirdVeh) && !ProtectVehicle(self, thirdVeh))
                    {
                        bool thirdMoved = ResolveVehicleToVehicleImpact(
                            other, otherBody, otherProf, thirdVeh, nudgedOtherPos, pushDir, shoveSpeed,
                            otherMassKg + selfMassKg * 0.65f, otherArmor, allowCollision,
                            out _, out _, chainDepth + 1);
                        if (thirdMoved)
                        {
                            blockedBehind = false;
                        }
                    }

                    // 2) If a wall/rock/destructible building is behind B -> run the EXACT same unified ResolveSustainedPush
                    //    (anisotropic wall propagation, unexposed rock sink, localized+chassis shock on B, engine strain on A!)
                    if (blockedBehind && allowCollision && behindHit.HitThing is Building behindWall &&
                        !behindWall.Destroyed && behindWall.def.destroyable && behindWall.def.useHitPoints)
                    {
                        CollisionImpactOutcome wallRes = VehicleCollisionPhysics.ResolveSustainedPush(
                            other, otherProf, behindWall, behindHit.PushNormal,
                            applyDamage: true,
                            simultaneousHitCount: 1,
                            externalPushForce: pushForce * 0.85f,
                            activePusher: self);

                        otherBody.TotalSelfDamageTaken += wallRes.VehicleSelfDamage;
                        selfBody.TotalDamageDealt += wallRes.TargetDamage;

                        // Active pusher A also absorbs reaction compression from sandwiching B against an unyielding wall/rock
                        if (!wallRes.CanPassThrough && wallRes.VehicleSelfDamage >= 1.5f && selfBody.Damage.hull > 0f)
                        {
                            float pusherRecoil = wallRes.VehicleSelfDamage * 0.42f;
                            VehicleCollisionPhysics.ApplyVehicleStructuralShock(self, other, pusherRecoil, selfArmor, 1.25f, 1.35f, shoveSpeed);
                            selfBody.TotalSelfDamageTaken += pusherRecoil * selfBody.Damage.hull;
                        }

                        if (wallRes.CanPassThrough)
                        {
                            // Soft wall/fence behind B shattered -> B immediately passes right through!
                            blockedBehind = false;
                        }
                    }

                    if (!blockedBehind)
                    {
                        VehicleOBBCollision.ComputeObbAxes(otherBody.HeadingDeg, out Vector2 oRight, out Vector2 oFwd);
                        Vector2 pushVel = pushDir * shoveSpeed;
                        otherBody.ForwardSpeed = Mathf.Lerp(otherBody.ForwardSpeed, Vector2.Dot(pushVel, oFwd), 0.65f);
                        otherBody.LateralSpeed = Mathf.Lerp(otherBody.LateralSpeed, Vector2.Dot(pushVel, oRight), 0.65f);
                        float pushYaw = Mathf.Clamp(crossZ * shoveSpeed * pushRatio * 20f, -55f, 55f);
                        otherBody.YawRateDeg = Mathf.Clamp(otherBody.YawRateDeg + pushYaw * 0.35f, -75f, 75f);
                        otherBody.Pos = nudgedOtherPos;
                        otherBody.PassiveCoastTicks = Mathf.Max(otherBody.PassiveCoastTicks, 26);
                        if (allowCollision)
                        {
                            otherBody.PassiveChainForceTicks = Mathf.Max(otherBody.PassiveChainForceTicks, 22);
                        }
                        otherBody.BrakingToHalt = !otherBody.HasActiveOrder;
                        VehiclePhysicsEngine.SyncDiscreteVehicleState(other, otherBody);

                        // Slow the pushing vehicle realistically to match the heavy shoving load, while keeping it moving smoothly!
                        selfBody.ActivePushingTicks = 24;
                        selfBody.CollisionLoadBoost = Mathf.Max(selfBody.CollisionLoadBoost, 0.72f);
                        float dirSign = selfBody.ForwardSpeed >= 0f ? 1f : -1f;
                        selfBody.ForwardSpeed = dirSign * Mathf.Min(Mathf.Abs(selfBody.ForwardSpeed), shoveSpeed * 1.05f);
                        if (Rand.Chance(0.25f))
                        {
                            VfxPrimitives.EmitImpactDustBurst(self.Map, other.DrawPos, pushDir, 1.05f, VfxPalette.DustSoil, puffCount: 2);
                        }
                        return true; // Successfully shoved other vehicle forward -> do not stop pusher!
                    }
                }
            }

            selfReboundSpd = Mathf.Clamp(selfSpeed * 0.20f, 0.15f, 0.85f);
            return false;
        }
    }
}
