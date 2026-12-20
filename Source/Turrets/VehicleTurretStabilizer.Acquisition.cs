using System;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class Bootstrap
    {
        private static bool HasHostileInRange(VehicleTurret turret, TurretStabilizerState state, int curTick)
        {
            if (curTick - state.LastHostileCheckTick < 60)
            {
                return state.CachedHostileInRange;
            }
            state.LastHostileCheckTick = curTick;
            state.CachedHostileInRange = false;

            VehiclePawn vehicle = turret.vehicle;
            Map map = vehicle?.Map;
            if (map == null || vehicle.Faction == null)
            {
                return false;
            }

            float maxRange = Mathf.Clamp(turret.MaxRange > 1f ? turret.MaxRange : 32f, 18f, 60f);
            float maxRangeSq = maxRange * maxRange;
            IntVec3 origin = vehicle.Position;

            var targets = VehicleMapBridge.Targets(vehicle);
            if (targets != null)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    if (target == null || target.ThreatDisabled(vehicle)) continue;
                    Thing th = target.Thing;
                    if (th == null || !th.Spawned || th.Destroyed || !VehicleMapBridge.OnMap(th, map)) continue;
                    if (th.Position.Fogged(th.Map)) continue;
                    if ((VehicleMapBridge.Cell(th, map) - origin).LengthHorizontalSquared <= maxRangeSq)
                    {
                        state.CachedHostileInRange = true;
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool TryPreAcquireNextAutoTarget(VehicleTurret turret, TurretStabilizerState state, int curTick)
        {
            if (turret == null || !turret.AutoTarget || turret.targetInfo.IsValid || turret.TurretDisabled || turret.ComponentDisabled)
            {
                return false;
            }
            // Only needed while reloading / cooling down (when ReadyToFire, VF's own ScanForTarget handles acquisition)
            if (!IsReloadingOrCoolingDown(turret))
            {
                return false;
            }
            if (curTick - state.LastAutoPreScanTick < 15)
            {
                return false;
            }
            state.LastAutoPreScanTick = curTick;

            VehiclePawn vehicle = turret.vehicle;
            Map map = vehicle?.Map;
            if (map == null || vehicle.Faction == null)
            {
                return false;
            }

            var targets = VehicleMapBridge.Targets(vehicle);
            if (targets == null || targets.Count == 0)
            {
                return false;
            }

            Vector3 turretLoc = turret.TurretLocation;
            IntVec3 turretCell = turretLoc.ToIntVec3();
            if (!turretCell.InBounds(map))
            {
                turretCell = vehicle.Position;
            }

            float maxR = turret.MaxRange > 1f ? turret.MaxRange : 45f;
            float minR = Mathf.Max(0f, turret.MinRange);
            float maxRSq = maxR * maxR;
            float minRSq = minR * minR;
            bool flyOverhead = turret.def?.projectile?.projectile?.flyOverhead ?? false;

            Thing bestTarget = null;
            float bestScore = float.MaxValue;

            for (int i = 0; i < targets.Count; i++)
            {
                var atk = targets[i];
                if (atk == null || atk.ThreatDisabled(vehicle)) continue;
                Thing th = atk.Thing;
                if (th == null || !th.Spawned || th.Destroyed || !VehicleMapBridge.OnMap(th, map)) continue;
                if (th.Position.Fogged(th.Map)) continue;
                if (th is Pawn p && (p.Dead || p.Downed)) continue;

                Vector3 pos = th.DrawPos;
                float distSq = (pos - turretLoc).MagnitudeHorizontalSquared();
                if (distSq > maxRSq || distSq < minRSq) continue;
                if (!turret.AngleBetween(pos)) continue;

                // Score-prune BEFORE expensive GenSight.LineOfSight raycast!
                float anglePenalty = Mathf.Abs(Mathf.DeltaAngle(turret.TurretRotation, turretLoc.AngleToPoint(pos))) * 0.08f;
                float score = distSq + anglePenalty * anglePenalty;
                if (score >= bestScore) continue;
                if (!flyOverhead && !VehicleMapBridge.CanSee(turretCell, th, map)) continue;

                bestScore = score;
                bestTarget = th;
            }

            if (bestTarget != null)
            {
                turret.SetTarget(new LocalTargetInfo(bestTarget));
                return true;
            }
            return false;
        }

        private static bool IsCoaxialChildTurret(VehicleTurret child)
        {
            if (child == null || child.attachedTo == null)
            {
                return false;
            }
            if (child.def != null && child.def.turretType == TurretType.Static)
            {
                return true;
            }
            if (child.angleRestricted != Vector2.zero && Mathf.Abs(Mathf.DeltaAngle(0f, child.defaultAngleRotated)) <= 35f)
            {
                return true;
            }
            if (!string.IsNullOrEmpty(child.key) && child.key.IndexOf("coax", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            if (child.def != null &&
                ((!string.IsNullOrEmpty(child.def.defName) && child.def.defName.IndexOf("coax", StringComparison.OrdinalIgnoreCase) >= 0) ||
                 (!string.IsNullOrEmpty(child.def.label) && (child.def.label.IndexOf("coax", StringComparison.OrdinalIgnoreCase) >= 0 || child.def.label.Contains("同轴")))))
            {
                return true;
            }
            return false;
        }

        private static bool IsRestrictedAttachedChildTurret(VehicleTurret child)
        {
            return IsCoaxialChildTurret(child) || (child != null && child.attachedTo != null && child.angleRestricted != Vector2.zero);
        }

        private static bool TryGetActiveChildTargetPos(VehicleTurret child, int curTick, out Vector3 targetPos)
        {
            targetPos = Vector3.zero;
            if (child == null || child.ComponentDisabled || !child.IsTargetable)
            {
                return false;
            }
            if (child.targetInfo.IsValid && !child.TurretDisabled)
            {
                targetPos = child.targetInfo.HasThing && child.targetInfo.Thing != null && !child.targetInfo.Thing.Destroyed
                    ? child.targetInfo.Thing.DrawPos
                    : child.targetInfo.CenterVector3;
                return true;
            }
            if (TryGetMemorizedTargetPoint(child, out targetPos))
            {
                return true;
            }
            if (TryGetManualAimPoint(child, out targetPos))
            {
                return true;
            }
            TurretStabilizerState childState = GetState(child);
            if (TurretTargeter.Turret == child && childState.HasLastTargetPos)
            {
                targetPos = childState.LastTargetWorldPos;
                return true;
            }
            int childHold = Mathf.Max(SmoothVehicleMod.Settings.postShotHoldTicks, 90);
            if (childState.HasLastTargetPos && (IsReloadingOrCoolingDown(child) || (curTick - childState.LastAimTick < childHold && child.HasAmmo)))
            {
                targetPos = childState.LastTargetWorldPos;
                return true;
            }
            return false;
        }

        private static bool HasActiveAttachedRestrictedOrCoaxialChild(
            VehicleTurret parent,
            int curTick,
            out bool shouldSlewCoaxial,
            out Vector3 coaxialTargetPos)
        {
            shouldSlewCoaxial = false;
            coaxialTargetPos = Vector3.zero;
            var turrets = parent?.vehicle?.CompVehicleTurrets?.Turrets;
            if (turrets == null || turrets.Count < 2)
            {
                return false;
            }
            bool foundNonCoax = false;
            for (int i = 0; i < turrets.Count; i++)
            {
                VehicleTurret child = turrets[i];
                if (child == null || child.attachedTo != parent || !IsRestrictedAttachedChildTurret(child))
                {
                    continue;
                }
                if (!TryGetActiveChildTargetPos(child, curTick, out Vector3 pos))
                {
                    continue;
                }
                if (IsCoaxialChildTurret(child))
                {
                    shouldSlewCoaxial = true;
                    coaxialTargetPos = pos;
                    return true;
                }
                foundNonCoax = true;
            }
            return foundNonCoax;
        }

        /// <summary>
        /// When a main turret runs out of shells, automatically slews it to bring an attached coaxial/child weapon
        /// onto either the child's memorized arc-blocked target or (if child AutoTarget is on) the closest hostile.
        /// </summary>
        private static bool TrySlewParentForCoaxialChild(VehicleTurret parent, TurretStabilizerState parentState, int curTick, int tickDelta)
        {
            var turrets = parent?.vehicle?.CompVehicleTurrets?.Turrets;
            if (turrets == null || turrets.Count < 2)
            {
                return false;
            }

            // 1. First check if any attached child turret has an active or memorized target
            VehicleTurret autoChild = null;
            for (int i = 0; i < turrets.Count; i++)
            {
                VehicleTurret child = turrets[i];
                if (child == null || child.attachedTo != parent || child.ComponentDisabled || !child.IsTargetable) continue;
                if (!child.HasAmmo && !IsReloadingOrCoolingDown(child)) continue;

                if (TryGetMemorizedTargetPoint(child, out Vector3 memPos))
                {
                    parentState.LastTargetWorldPos = memPos;
                    parentState.HasLastTargetPos = true;
                    parentState.LastAimTick = curTick;
                    SlewTurretTowardWorldPos(parent, memPos, tickDelta);
                    return true;
                }
                if (child.targetInfo.IsValid)
                {
                    Vector3 tPos = child.targetInfo.HasThing && child.targetInfo.Thing != null && !child.targetInfo.Thing.Destroyed
                        ? child.targetInfo.Thing.DrawPos
                        : child.targetInfo.CenterVector3;
                    parentState.LastTargetWorldPos = tPos;
                    parentState.HasLastTargetPos = true;
                    parentState.LastAimTick = curTick;
                    SlewTurretTowardWorldPos(parent, tPos, tickDelta);
                    return true;
                }
                if (child.AutoTarget && autoChild == null)
                {
                    autoChild = child;
                }
            }

            // 2. If an attached child has AutoTarget enabled (and ammo), slew the empty main turret toward the closest hostile!
            if (autoChild == null)
            {
                return false;
            }
            if (curTick - parentState.LastAutoPreScanTick >= 20)
            {
                parentState.LastAutoPreScanTick = curTick;
                VehiclePawn vehicle = parent.vehicle;
                Map map = vehicle?.Map;
                if (map != null && vehicle.Faction != null)
                {
                    var targets = VehicleMapBridge.Targets(vehicle);
                    if (targets != null && targets.Count > 0)
                    {
                        Vector3 origin = autoChild.TurretLocation;
                        IntVec3 originCell = origin.ToIntVec3();
                        if (!originCell.InBounds(map)) originCell = vehicle.Position;
                        float maxR = autoChild.MaxRange > 1f ? autoChild.MaxRange : 36f;
                        float maxRSq = maxR * maxR;
                        Thing best = null;
                        float bestSq = float.MaxValue;
                        for (int i = 0; i < targets.Count; i++)
                        {
                            var atk = targets[i];
                            if (atk == null || atk.ThreatDisabled(vehicle)) continue;
                            Thing th = atk.Thing;
                            if (th == null || !th.Spawned || th.Destroyed || !VehicleMapBridge.OnMap(th, map) || th.Position.Fogged(th.Map)) continue;
                            if (th is Pawn p && (p.Dead || p.Downed)) continue;
                            float dSq = (th.DrawPos - origin).MagnitudeHorizontalSquared();
                            if (dSq > maxRSq || dSq >= bestSq) continue;
                            if (!parent.AngleBetween(th.DrawPos)) continue;
                            if (!VehicleMapBridge.CanSee(originCell, th, map)) continue;
                            bestSq = dSq;
                            best = th;
                        }
                        if (best != null)
                        {
                            parentState.LastTargetWorldPos = best.DrawPos;
                            parentState.HasLastTargetPos = true;
                            parentState.LastAimTick = curTick;
                        }
                    }
                }
            }

            if (parentState.HasLastTargetPos && curTick - parentState.LastAimTick <= 45)
            {
                SlewTurretTowardWorldPos(parent, parentState.LastTargetWorldPos, tickDelta);
                return true;
            }
            return false;
        }
    }
}
