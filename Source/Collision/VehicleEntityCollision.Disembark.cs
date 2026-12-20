using CH4AcKO3.ImmersionCore.Vfx;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI.Group;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleEntityCollision
    {
        public static bool CanSafelyDisembarkNow(VehiclePawn vehicle)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null)
            {
                return false;
            }
            if (VehiclePhysicsEngine.SupportsPhysics(vehicle) && TryFindSafeDisembarkCell(vehicle, out _))
            {
                return true;
            }
            foreach (IntVec3 cell in vehicle.SurroundingCells)
            {
                if (cell.InBounds(vehicle.Map) && cell.Walkable(vehicle.Map))
                {
                    return true;
                }
            }
            return false;
        }

        public static bool TryFindSafeDisembarkCell(VehiclePawn vehicle, out IntVec3 bestCell)
        {
            bestCell = IntVec3.Invalid;
            Map map = vehicle?.Map;
            if (vehicle == null || !vehicle.Spawned || map == null)
            {
                return false;
            }

            Vector2 pos;
            float headingDeg;
            if (!VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out pos, out headingDeg, out _))
            {
                Vector3 tc = vehicle.TrueCenter();
                pos = new Vector2(tc.x, tc.z);
                headingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
            }

            VehicleOBBCollision.ComputeObbAxes(headingDeg, out Vector2 right, out Vector2 forward);
            VehiclePhysicsProfile p = VehiclePhysicsEngine.GetCachedProfile(vehicle);
            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            Vector2 vel = body.Velocity;
            float speed = vel.magnitude;
            Vector2 moveDir = speed > 0.001f ? vel / speed : forward;

            int scanR = Mathf.CeilToInt(Mathf.Max(p.HalfWidth, p.HalfLength) + 2.5f);
            int centerX = Mathf.Clamp(Mathf.FloorToInt(pos.x), 0, map.Size.x - 1);
            int centerZ = Mathf.Clamp(Mathf.FloorToInt(pos.y), 0, map.Size.z - 1);
            int minX = Mathf.Max(0, centerX - scanR);
            int maxX = Mathf.Min(map.Size.x - 1, centerX + scanR);
            int minZ = Mathf.Max(0, centerZ - scanR);
            int maxZ = Mathf.Min(map.Size.z - 1, centerZ + scanR);

            float bestScore = float.MaxValue;
            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    IntVec3 cell = new IntVec3(x, 0, z);
                    if (!cell.InBounds(map) || !cell.Standable(map) || IsImpassableCell(map, cell))
                    {
                        continue;
                    }

                    Vector2 cellCenter = new Vector2(x + 0.5f, z + 0.5f);
                    Vector2 rel = cellCenter - pos;
                    float localX = Vector2.Dot(rel, right);
                    float localZ = Vector2.Dot(rel, forward);

                    if (Mathf.Abs(localX) <= p.HalfWidth + 0.35f &&
                        Mathf.Abs(localZ) <= p.HalfLength + 0.35f)
                    {
                        continue;
                    }

                    float edgeDist = Mathf.Max(0f, Mathf.Abs(localX) - p.HalfWidth) +
                                     Mathf.Max(0f, Mathf.Abs(localZ) - p.HalfLength);
                    float score = edgeDist;

                    if (CellHasStandingPawn(map, cell, null))
                    {
                        score += 6f;
                    }

                    if (speed > 0.5f && rel.sqrMagnitude > 0.0001f)
                    {
                        Vector2 toCellNorm = rel.normalized;
                        float fwdDot = Vector2.Dot(toCellNorm, moveDir);
                        if (fwdDot > 0.25f)
                        {
                            score += 40f + fwdDot * 30f;
                        }
                        if (Mathf.Abs(localX) > p.HalfWidth + 0.35f &&
                            Mathf.Abs(localZ) <= p.HalfLength + 0.55f)
                        {
                            score -= 1.5f;
                        }
                        else if (fwdDot < -0.25f)
                        {
                            score -= 1.0f;
                        }
                    }

                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestCell = cell;
                    }
                }
            }

            return bestCell.IsValid;
        }

        private static bool SpawnPawnNearVehicle_Prefix(VehiclePawn vehicle, Pawn pawn)
        {
            if (!VehiclePhysicsEngine.Enabled ||
                vehicle == null ||
                !vehicle.Spawned ||
                vehicle.Map == null ||
                pawn == null ||
                pawn.Spawned ||
                !VehiclePhysicsEngine.SupportsPhysics(vehicle))
            {
                return true;
            }

            Map map = vehicle.Map;
            if (!TryFindSafeDisembarkCell(vehicle, out IntVec3 spawnCell))
            {
                spawnCell = vehicle.Position;
            }

            GenSpawn.Spawn(pawn, spawnCell, vehicle.MapHeld, WipeMode.Vanish);
            if (!spawnCell.Standable(map))
            {
                pawn.pather?.TryRecoverFromUnwalkablePosition(false);
            }
            if (vehicle.lord != null)
            {
                pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ForcedToJoinOtherLord);
                vehicle.lord.AddPawn(pawn);
            }

            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            int curTick = Find.TickManager?.TicksGame ?? 0;
            if (body.DisembarkGraceUntilTick.Count > 32)
            {
                ScratchExpiredIds.Clear();
                foreach (var kv in body.DisembarkGraceUntilTick)
                {
                    if (curTick >= kv.Value || curTick < kv.Value - 180)
                    {
                        ScratchExpiredIds.Add(kv.Key);
                    }
                }
                for (int i = 0; i < ScratchExpiredIds.Count; i++)
                {
                    body.DisembarkGraceUntilTick.Remove(ScratchExpiredIds[i]);
                }
            }
            body.DisembarkGraceUntilTick[pawn.thingIDNumber] = curTick + 90;

            if (body.Velocity.magnitude > 0.8f && spawnCell.InBounds(map))
            {
                Vector2 velDir = body.Velocity.normalized;
                VfxPrimitives.EmitImpactDustBurst(map, spawnCell.ToVector3Shifted(), -velDir, 0.9f, VfxPalette.StoneDebris, puffCount: 2);
            }

            return false;
        }
    }
}
