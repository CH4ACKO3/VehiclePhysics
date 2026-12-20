using System;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class VehiclePhysicsEngine
    {
        private static void StepBodyTick(VehiclePawn vehicle, VehiclePhysicsBody body, int curTick)
        {
            Job gotoJob = body.HasActiveOrder && body.FromVfGotoJob && IsMoveJob(vehicle.CurJobDef) ? vehicle.CurJob : null;
            RefreshProfileIfNeeded(vehicle, body);
            VehiclePhysicsProfile p = body.Profile;
            if (p.DriveType == VehicleDriveType.Unsupported)
            {
                body.DropPlan();
                body.HasActiveOrder = false;
                body.BrakingToHalt = false;
                return;
            }

            if (body.HasActiveOrder) UpdateRoute(vehicle, body, curTick);
            body.PrevPos = body.Pos;
            body.PrevHeadingDeg = body.HeadingDeg;

            if (body.HasActiveOrder && body.CurrentLeg.TargetThing != null && !body.PassedFullSpeedTarget)
                UpdateMovingTarget(vehicle, body);

            bool manual = DirectDriving.Controls(vehicle);
            bool passiveCoasting = !manual && !body.HasActiveOrder && body.PassiveCoastTicks > 0;
            if (body.PassiveCoastTicks > 0) body.PassiveCoastTicks--;
            bool passiveChain = !body.HasActiveOrder && body.PassiveChainForceTicks > 0;
            if (body.PassiveChainForceTicks > 0) body.PassiveChainForceTicks--;
            if (body.ActivePushingTicks > 0) body.ActivePushingTicks--;
            if (body.CollisionLoadBoost > 0f) body.CollisionLoadBoost = Mathf.Max(0f, body.CollisionLoadBoost - 0.025f);
            if (body.RecoilThrottleDipTicks > 0) body.RecoilThrottleDipTicks--;

            // Braking and cornering use the terrain under the vehicle at the start of the tick.
            float prevFwdSpeed = body.ForwardSpeed;
            TerrainPhysicsSample terrainSample = !SmoothVehicleMod.Settings.enableTerrainEffects
                ? new TerrainPhysicsSample(1f, 1f, 1f)
                : SmoothVehicleMod.Settings.enableTerrainGripPhysics
                ? VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, body.Pos, p.DriveType)
                : new TerrainPhysicsSample(VehicleOBBCollision.SampleTerrainDragMultiplier(vehicle.Map, body.Pos, vehicle.VehicleDef), 1f, 1f);
            body.CachedStationaryTerrain = terrainSample;
            body.LastStationaryTerrainTick = curTick;

            var controls = VehicleDriver.ComputeControls(vehicle, body, terrainSample, curTick, manual, passiveCoasting);
            var step = new MotionStep(vehicle, body, p, terrainSample, controls, curTick, manual, passiveCoasting);
            step.Integrate(prevFwdSpeed);
            if (!step.TryResolveContacts(passiveChain)) return;

            StepSuspensionSpring(body, FixedDt);
            IntVec3 beforeMove = vehicle.Position;
            SyncDiscreteVehicleState(vehicle, body);
            if (body.HandbrakeCells >= 0 && body.BrakingToHalt && beforeMove != vehicle.Position)
                body.HandbrakeCells++;

            body.LastRouteCell = vehicle.Position;
            body.LastRoutePos = body.Pos;
            body.LastRouteSpeed = body.ForwardSpeed;
            if (!body.HasActiveOrder) body.DropPlan();
            if (body.HasActiveOrder && body.WaitingForRoute) return;

            if (body.HasActiveOrder && body.ParkingGear == 0 && p.DriveType == VehicleDriveType.Wheeled &&
                !body.CurrentLeg.FullSpeedArrival && body.CurrentLeg.TargetThing == null &&
                !body.CurrentLeg.AllowCollision && body.DriftPhase == ArrivalDriftPhase.None &&
                body.Route.IsStalled(body, curTick))
            {
                if (body.RetriedApproach) OrderBrakeStop(vehicle);
                else
                {
                    VehicleTraffic.StartWait(body, curTick);
                    body.RetriedApproach = true;
                    body.WaitingForRoute = true;
                    body.NextRouteCheck = body.NextReplan = curTick + 1;
                }
            }

            // A blocked route can end the physics order without completing the VF job.
            if (gotoJob != null && !body.HasActiveOrder && vehicle.CurJob == gotoJob)
            {
                vehicle.vehiclePather.PatherFailed();
                return;
            }

            if (manual && DirectDriving.Controls(vehicle))
            {
                body.BrakingToHalt = false;
                NotifyMoving(vehicle, body, body.InMotion);
                return;
            }
            CheckOrderCompletion(vehicle, body);
        }

        private static void StepSuspensionSpring(VehiclePhysicsBody body, float dt)
        {
            const float stiffness = 62f;
            const float damping = 11.0f;
            Vector2 acc = -stiffness * body.SuspensionOffset - damping * body.SuspensionVel;
            body.SuspensionVel += acc * dt;
            body.SuspensionOffset += body.SuspensionVel * dt;
            if (body.SuspensionOffset.sqrMagnitude > 0.25f)
            {
                body.SuspensionOffset = body.SuspensionOffset.normalized * 0.5f;
            }
            if (body.SuspensionOffset.sqrMagnitude < 0.000004f && body.SuspensionVel.sqrMagnitude < 0.00004f)
            {
                body.SuspensionOffset = Vector2.zero;
                body.SuspensionVel = Vector2.zero;
            }
        }

        internal static void SyncDiscreteVehicleState(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            Map map = vehicle.Map;
            if (map == null) return;

            Rot8 nearestRot8 = Rot8.FromAngle(body.HeadingDeg);
            IntVec3 cell = new IntVec3(Mathf.FloorToInt(body.Pos.x), 0, Mathf.FloorToInt(body.Pos.y));
            // Position registers the old rotation first, then FullRotation registers the new one.
            if (vehicle.Position == cell && vehicle.FullRotation == nearestRot8) return;
            // Reserve the extra cell on either side for even sizes, including VF reverse rotation.
            IntVec2 size = vehicle.def.size;
            Rot4 next = nearestRot8.IsValid ? (Rot4)nearestRot8 : vehicle.Rotation;
            bool horizontal = vehicle.Rotation.IsHorizontal || next.IsHorizontal;
            bool vertical = !vehicle.Rotation.IsHorizontal || !next.IsHorizontal;
            int marginX = Math.Max(horizontal ? size.z : 0, vertical ? size.x : 0) / 2;
            int marginZ = Math.Max(horizontal ? size.x : 0, vertical ? size.z : 0) / 2;
            cell.x = Mathf.Clamp(cell.x, marginX, map.Size.x - 1 - marginX);
            cell.z = Mathf.Clamp(cell.z, marginZ, map.Size.z - 1 - marginZ);

            if (vehicle.Position != cell)
            {
                CellRect oldRect = GenAdj.OccupiedRect(vehicle);
                vehicle.Position = cell;
                if (vehicle.vehiclePather != null)
                {
                    vehicle.vehiclePather.nextCell = cell;
                }
                CellRect newRect = GenAdj.OccupiedRect(vehicle);
#if !NETFRAMEWORK
                foreach (IntVec3 c in new CellRectOverlap(oldRect, newRect))
#else
                foreach (IntVec3 c in oldRect.AllCellsNoRepeat(newRect))
#endif
                {
                    if (c.InBounds(map))
                    {
                        map.pathing.RecalculatePerceivedPathCostAt(c);
                    }
                }
            }

            if (nearestRot8.IsValid && vehicle.FullRotation != nearestRot8)
            {
                vehicle.FullRotation = nearestRot8;
            }
        }
    }
}
