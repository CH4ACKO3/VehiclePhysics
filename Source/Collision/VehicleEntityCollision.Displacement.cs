using System.Collections.Generic;
using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleEntityCollision
    {
        /// <summary>
        /// Checks whether an impassable wall/rock lies directly behind the target along pushDir
        /// within checkDist cells, trapping the target against a solid barrier when struck near center.
        /// </summary>
        private static bool HasSolidBarrierBehind(Map map, Vector2 targetPos, Vector2 pushDir, float checkDist, out Building wallBuilding)
        {
            wallBuilding = null;
            if (map == null || pushDir.sqrMagnitude < 0.001f) return false;
            Vector2 dir = pushDir.normalized;
            int steps = Mathf.Max(2, Mathf.CeilToInt(checkDist / 0.5f));
            for (int s = 1; s <= steps; s++)
            {
                Vector2 probe = targetPos + dir * (checkDist * s / steps);
                IntVec3 c = new IntVec3(Mathf.FloorToInt(probe.x), 0, Mathf.FloorToInt(probe.y));
                if (!c.InBounds(map)) return true;
                TerrainDef t = map.terrainGrid.TerrainAt(c);
                if (t != null && t.passability == Traversability.Impassable) return true;
                Building ed = c.GetEdifice(map);
                if (ed != null && ed.def.passability == Traversability.Impassable)
                {
                    wallBuilding = ed;
                    return true;
                }
            }
            return false;
        }

        private static void ApplyImpactDamage(Thing target, float amount, float armorPen, Thing instigator, float scale)
        {
            if (scale > 0f)
                target.TakeDamage(new DamageInfo(DamageDefOf.Blunt, amount * scale, armorPen, -1f, instigator));
        }

        private static void ResolveWallPinCrush(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            Pawn target,
            Building backingWall,
            Vector2 travelDir,
            float closingSpeed,
            float massVehKg,
            float pawnMassKg,
            float pawnArmor,
            float vehBluntArmor,
            bool isHeavyEntity,
            Thing instigator,
            int curTick,
            out float pinReboundSpd,
            out Vector2 pinReboundNormal)
        {
            float massVehTon = massVehKg / 1000f;
            float massRatioToPawn = massVehKg / (massVehKg + pawnMassKg);
            float massRatioToVeh = pawnMassKg / (massVehKg + pawnMassKg);
            float kineticE = 0.5f * massVehTon * closingSpeed * closingSpeed;

            // Wall-Pin Crush: heavy blunt trauma + forced knockdown on first pin (never a 118-dmg 1-shot vaporize!),
            // followed by rhythmic horsepower sustained squeeze pulses if the driver keeps pressing into the wall.
            bool alreadyProne = target.Downed || IsTemporarilyKnockedDown(target, curTick) || IsCeKnockedDown(target);
            float pushForceTerm = Mathf.Pow(Mathf.Max(0.4f, massVehTon), 0.75f) * 4.5f + p.MaxAccel * 1.5f;
            float crushDmg;
            if (isHeavyEntity)
            {
                crushDmg = Mathf.Clamp((24f + pushForceTerm * 1.4f + kineticE * 1.4f) * massRatioToPawn, 24f, 145f);
            }
            else if (!alreadyProne)
            {
                // Stage 1 Wall-Pin Impact: knocks target down flat against the wall with heavy non-instant-kill trauma
                crushDmg = Mathf.Clamp((16f + pushForceTerm * 0.48f + kineticE * 0.70f) * massRatioToPawn, 16f, 42f);
            }
            else
            {
                // Stage 2 Sustained Wall Squeeze: gradual crushing while vehicle continues pushing into the wall
                crushDmg = Mathf.Clamp((12f + pushForceTerm * 0.55f + kineticE * 0.40f) * massRatioToPawn, 12f, 34f);
            }

            float pinAp = ComputeBluntArmorPen(massVehTon, closingSpeed, scaleMult: 0.95f, isTracked: p.DriveType == VehicleDriveType.Tracked);
            float pawnScale = body.Damage.PawnScale(vehicle, target);
            ApplyImpactDamage(target, crushDmg, pinAp, instigator, pawnScale);
            if (!target.Dead)
            {
                if (isHeavyEntity)
                {
                    // Heavy mechanoids / giants are NEVER auto-knocked down by wall-pinning:
                    // only stunned proportionally if the vehicle has sufficient mass & impact momentum!
                    float stunForce = closingSpeed * massRatioToPawn - pawnArmor * 0.45f;
                    if (stunForce > 1.2f)
                    {
                        int mechStun = Mathf.RoundToInt(Mathf.Clamp(22f + stunForce * 14f, 20f, 110f));
                        target.stances?.stunner?.StunFor(mechStun, instigator, addBattleLog: false);
                    }
                }
                else
                {
                    // Target capability resistance: large/armored/high-mobility units (e.g., warcaskets, bionic brutes,
                    // large animals) resist automatic wall-pin knockdown unless vehicle mass & speed overwhelm them!
                    float targetBodySize = Mathf.Max(0.2f, target.BodySize);
                    GetCachedPawnStats(target, targetBodySize, curTick, out _, out float targetMob, out _);
                    float kdResistance = Mathf.Max(0f, (targetBodySize - 1.0f) * 2.2f) + pawnArmor * 0.65f + Mathf.Max(0f, targetMob - 1.0f) * 0.8f;
                    float pinPower = (closingSpeed * 0.9f + massVehTon * 0.08f) * massRatioToPawn;

                    if (alreadyProne || pinPower >= kdResistance)
                    {
                        ApplyKnockdownState(target, instigator, curTick, 155);
                    }
                    else
                    {
                        // Strong/armored unit braces against the wall: brief stagger/stun instead of free knockdown
                        int braceStun = Mathf.RoundToInt(Mathf.Clamp(25f + pinPower * 12f, 20f, 70f));
                        target.stances?.stunner?.StunFor(braceStun, instigator, addBattleLog: false);
                    }
                }
            }

            // Transfer fraction of pin force into the backing wall (can crack weak walls!)
            if (backingWall != null && !backingWall.Destroyed && backingWall.def.useHitPoints && backingWall.def.destroyable)
            {
                float wallShock = Mathf.Clamp(crushDmg * 0.55f, 8f, 55f);
                ApplyImpactDamage(backingWall, wallShock, 0.15f, instigator, body.Damage.BuildingScale(vehicle, backingWall));
            }

            // Hull recoil against the pinned mass + wall
            if (body.Damage.hull > 0f)
            {
                float hardness = isHeavyEntity ? 1.15f : 0.35f;
                float selfDmg = Mathf.Clamp((kineticE * (0.25f + massRatioToVeh) * hardness * 2.2f) / (1f + vehBluntArmor * 1.5f), 0f, 32f);
                if (selfDmg >= 1.5f)
                {
                    vehicle.TakeDamage(new DamageInfo(DamageDefOf.Blunt, selfDmg * body.Damage.hull, 0.12f, -1f, target));
                    body.TotalSelfDamageTaken += selfDmg * body.Damage.hull;
                }
            }

            if (target.Map != null && (curTick - lastWallPinVfxTick >= 4 || curTick < lastWallPinVfxTick))
            {
                lastWallPinVfxTick = curTick;
                VfxPrimitives.EmitImpactDustBurst(target.Map, target.DrawPos, -travelDir, 1.65f, VfxPalette.StoneDebris, puffCount: 3);
            }

            body.WallPinCrushCount++;
            body.TotalDamageDealt += crushDmg * pawnScale;
            // Rhythmic 18-tick (~0.3s) sustained squeeze cadence so first pin knocks down without instant-killing
            body.RecentHitThingTicks[target.thingIDNumber] = curTick + 10;
            body.ForwardSpeed *= isHeavyEntity ? 0.14f : 0.30f;
            VehiclePhysicsEngine.ApplyImpulse(vehicle, -travelDir, Mathf.Clamp(0.22f + closingSpeed * 0.04f, 0.20f, 0.55f));
            pinReboundSpd = Mathf.Clamp(closingSpeed * 0.20f, 0.25f, 1.15f);
            pinReboundNormal = -travelDir;
        }

        private static float EstimatePawnBodyRadius(Pawn pawn)
        {
            float bs = pawn != null ? Mathf.Max(0.15f, pawn.BodySize) : 1f;
            return Mathf.Clamp(Mathf.Sqrt(bs) * 0.46f, 0.30f, 1.05f);
        }

        /// <summary>
        /// Clamps PawnTweener.tweenedPos strictly outside the vehicle's OBB + pawnRadius so RimWorld's
        /// slow visual tween lag can never let a standing/heavy pawn's sprite clip inside the vehicle hull.
        /// </summary>
        private static void ClampPawnVisualOutsideObb(
            Pawn pawn,
            Vector2 hullCenter,
            Vector2 right,
            Vector2 forward,
            float halfW,
            float halfL,
            float pawnRadius,
            Vector2 preferredDir)
        {
            if (pawn?.Drawer?.tweener == null || !pawn.Spawned || pawn.Dead) return;
            Vector3 tw = RefTweenedPos(pawn.Drawer.tweener);
            Vector2 visPos = new Vector2(tw.x, tw.z);
            Vector2 rel = visPos - hullCenter;
            float lx = Vector2.Dot(rel, right);
            float lz = Vector2.Dot(rel, forward);

            float boundW = halfW + pawnRadius;
            float boundL = halfL + pawnRadius;
            float penX = boundW - Mathf.Abs(lx);
            float penZ = boundL - Mathf.Abs(lz);
            if (penX <= 0f || penZ <= 0f)
            {
                return;
            }

            Vector2 pushed;
            if (preferredDir.sqrMagnitude > 0.001f)
            {
                Vector2 dir = preferredDir.normalized;
                float dx = Vector2.Dot(dir, right);
                float dz = Vector2.Dot(dir, forward);
                float sX = Mathf.Abs(dx) > 0.12f ? ((Mathf.Sign(dx) * (boundW + 0.08f)) - lx) / dx : 99f;
                float sZ = Mathf.Abs(dz) > 0.12f ? ((Mathf.Sign(dz) * (boundL + 0.08f)) - lz) / dz : 99f;
                float step = Mathf.Min(sX > 0.01f ? sX : 99f, sZ > 0.01f ? sZ : 99f);
                if (step < 4.0f)
                {
                    pushed = visPos + dir * step;
                }
                else
                {
                    pushed = penX <= penZ
                        ? visPos + right * ((lx >= 0f ? 1f : -1f) * (penX + 0.08f))
                        : visPos + forward * ((lz >= 0f ? 1f : -1f) * (penZ + 0.08f));
                }
            }
            else
            {
                pushed = penX <= penZ
                    ? visPos + right * ((lx >= 0f ? 1f : -1f) * (penX + 0.08f))
                    : visPos + forward * ((lz >= 0f ? 1f : -1f) * (penZ + 0.08f));
            }

            // Never visually push a pawn's sprite into or across a solid wall!
            Map map = pawn.Map;
            if (map != null)
            {
                Vector2 seg = pushed - visPos;
                float segLen = seg.magnitude;
                if (segLen > 0.05f)
                {
                    int steps = Mathf.Max(1, Mathf.CeilToInt(segLen / 0.25f));
                    Vector2 lastSafe = visPos;
                    IntVec3 prevCell = new IntVec3(
                        Mathf.Clamp(Mathf.FloorToInt(visPos.x), 1, map.Size.x - 2),
                        0,
                        Mathf.Clamp(Mathf.FloorToInt(visPos.y), 1, map.Size.z - 2));
                    for (int st = 1; st <= steps; st++)
                    {
                        Vector2 pnt = visPos + seg * (st / (float)steps);
                        IntVec3 c = new IntVec3(
                            Mathf.Clamp(Mathf.FloorToInt(pnt.x), 1, map.Size.x - 2),
                            0,
                            Mathf.Clamp(Mathf.FloorToInt(pnt.y), 1, map.Size.z - 2));
                        if (c != prevCell && IsCellStepBlocked(map, prevCell, c))
                        {
                            break;
                        }
                        prevCell = c;
                        lastSafe = pnt;
                    }
                    pushed = lastSafe;
                }
            }

            RefTweenedPos(pawn.Drawer.tweener) = new Vector3(pushed.x, tw.y, pushed.y);
        }

        /// <summary>
        /// Walks strictly in 0.25-cell increments from startPos along dir so a pushed pawn can NEVER
        /// jump across a 1-tile wall, closed door, or diagonal wall corner.
        /// Returns true only if a passable cell strictly outside the OBB is reached BEFORE hitting any wall.
        /// </summary>
        private static bool TryWalkRayClearOfObb(
            Map map,
            IntVec3 startCell,
            Vector2 startPos,
            Vector2 dir,
            float maxDist,
            Vector2 hullCenter,
            Vector2 right,
            Vector2 forward,
            float halfW,
            float halfL,
            float pawnRadius,
            out IntVec3 destCell,
            out Vector2 destPos,
            Pawn yielding = null, VehiclePawn overlap = null)
        {
            destCell = startCell;
            destPos = startPos;
            IntVec3 prevCell = startCell;

            int steps = Mathf.Max(2, Mathf.CeilToInt(maxDist / 0.25f));
            for (int i = 1; i <= steps; i++)
            {
                float s = maxDist * (i / (float)steps);
                Vector2 probe = startPos + dir * s;
                IntVec3 c = new IntVec3(
                    Mathf.Clamp(Mathf.FloorToInt(probe.x), 1, map.Size.x - 2),
                    0,
                    Mathf.Clamp(Mathf.FloorToInt(probe.y), 1, map.Size.z - 2));
                if (c != prevCell)
                {
                    if (IsCellStepBlocked(map, prevCell, c, yielding) ||
                        (yielding != null && (!c.WalkableBy(map, yielding) || c.IsForbidden(yielding) ||
                         PawnUtility.KnownDangerAt(c, map, yielding))))
                    {
                        return false;
                    }
                    if (yielding != null)
                    {
                        foreach (var thing in map.thingGrid.ThingsListAtFast(c))
                            if (thing is Pawn && thing != overlap) return false;
                    }
                    prevCell = c;
                }
                else if (IsImpassableCell(map, c))
                {
                    return false;
                }

                Vector2 cCenter = new Vector2(c.x + 0.5f, c.z + 0.5f);
                Vector2 cRel = cCenter - hullCenter;
                // A yielding pawn must clear the lane, not just the front bumper.
                if (yielding != null ? Vector2.Dot(cRel, dir) > halfW + pawnRadius && c.GetFirstPawn(map) == null :
                    Mathf.Abs(Vector2.Dot(cRel, right)) >= halfW + pawnRadius ||
                    Mathf.Abs(Vector2.Dot(cRel, forward)) >= halfL + pawnRadius)
                {
                    destCell = c;
                    destPos = cCenter;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Immediately ejects a standing/heavy entity out to the exterior edge of the vehicle's rigid OBB
        /// along pushDir so pawns cannot clip inside the hull. Returns false if an impassable wall/rock
        /// blocks ejection (indicating a physical wall-pin crush!).
        /// </summary>
        private static bool TryPushPawnClearOfHull(
            Map map,
            Pawn pawn,
            Vector2 hullCenter,
            Vector2 right,
            Vector2 forward,
            float halfW,
            float halfL,
            float pawnRadius,
            Vector2 preferredDir,
            float extraClearance,
            out Vector2 newPos,
            VehiclePawn vehicle)
        {
            // Always use the true logical cell center (never lagged DrawPos!) so ejection never snaps back inside OBB
            Vector3 logicalCenter = pawn.Position.ToVector3Shifted();
            newPos = new Vector2(logicalCenter.x, logicalCenter.z);
            if (map == null || pawn == null || !pawn.Spawned || pawn.Destroyed)
            {
                return true;
            }

            float boundW = halfW + pawnRadius + extraClearance;
            float boundL = halfL + pawnRadius + extraClearance;
            Vector2 rel = newPos - hullCenter;
            float lx = Vector2.Dot(rel, right);
            float lz = Vector2.Dot(rel, forward);

            float penX = boundW - Mathf.Abs(lx);
            float penZ = boundL - Mathf.Abs(lz);
            if (penX <= 0f || penZ <= 0f)
            {
                ClampPawnVisualOutsideObb(pawn, hullCenter, right, forward, halfW, halfL, pawnRadius, preferredDir);
                return true;
            }

            Vector2 dir = preferredDir.sqrMagnitude > 0.001f ? preferredDir.normalized : forward;
            float dxLocal = Vector2.Dot(dir, right);
            float dzLocal = Vector2.Dot(dir, forward);
            float stepX = Mathf.Abs(dxLocal) > 0.12f
                ? ((Mathf.Sign(dxLocal) * boundW) - lx) / dxLocal
                : 99f;
            float stepZ = Mathf.Abs(dzLocal) > 0.12f
                ? ((Mathf.Sign(dzLocal) * boundL) - lz) / dzLocal
                : 99f;

            float step = Mathf.Min(stepX > 0.05f ? stepX : 99f, stepZ > 0.05f ? stepZ : 99f);
            if (step > 4.8f)
            {
                if (penX <= penZ)
                {
                    dir = lx >= 0f ? right : -right;
                    step = penX + 0.25f;
                }
                else
                {
                    dir = lz >= 0f ? forward : -forward;
                    step = penZ + 0.25f;
                }
            }
            step = Mathf.Clamp(step, 0.90f, 3.8f);

            // Strictly ray-march from pawn's current cell in 0.25-cell steps so it can NEVER jump over a 1-tile wall!
            IntVec3 destCell;
            Vector2 candidate;
            bool cleared = TryWalkRayClearOfObb(
                map, pawn.Position, newPos, dir, step + 1.5f,
                hullCenter, right, forward, halfW, halfL, pawnRadius,
                out destCell, out candidate);

            if (!cleared)
            {
                // Lateral escape check only if target is near outer fender (not trapped dead-center against wall)
                if (Mathf.Abs(lx) < halfW * 0.65f)
                {
                    ClampPawnVisualOutsideObb(pawn, hullCenter, right, forward, halfW, halfL, pawnRadius * 0.85f, -forward);
                    return false;
                }
                Vector2 altDir = lx >= 0f ? right : -right;
                float altMax = Mathf.Clamp(penX + 1.25f, 1.2f, 3.2f);
                if (!TryWalkRayClearOfObb(
                        map, pawn.Position, newPos, altDir, altMax,
                        hullCenter, right, forward, halfW, halfL, pawnRadius,
                        out destCell, out candidate))
                {
                    ClampPawnVisualOutsideObb(pawn, hullCenter, right, forward, halfW, halfL, pawnRadius * 0.85f, -forward);
                    return false;
                }
                dir = altDir;
            }

            if (destCell != pawn.Position && destCell.InBounds(map))
            {
                pawn.Position = destCell;
                FinalizePawnDisplacement(pawn, preserveKnockdownJob: true);
                // Domino chain-pushing / crowded-room crush when pushed into an occupied tile (attribute to vehicle/driver, NOT victim!)
                PropagateCrowdPush(map, pawn, destCell, dir, Mathf.Max(step * 2.2f, 2.5f), vehicle, Find.TickManager?.TicksGame ?? 0, depth: 0);
            }
            // Immediately clamp visual tweenedPos outside the hull so zero frame-lag clipping can occur!
            ClampPawnVisualOutsideObb(pawn, hullCenter, right, forward, halfW, halfL, pawnRadius, dir);
            newPos = candidate;
            return true;
        }

        /// <summary>
        /// Domino crowd-pushing &amp; crowded-room crush: when a shoved pawn is forced onto an occupied cell,
        /// bystanders are chain-shoved outward (up to depth 3); if backed by a wall or packed room with no
        /// escape space, jammed pawns suffer crowd-crush blunt damage and domino-collapse knocked down!
        /// </summary>
        private static void PropagateCrowdPush(
            Map map,
            Pawn pusher,
            IntVec3 cell,
            Vector2 pushDir,
            float pushSpeed,
            VehiclePawn vehicle,
            int curTick,
            int depth)
        {
            if (map == null || !cell.InBounds(map) || depth >= 3)
            {
                return;
            }
            if (curTick != crowdPushTickStamp)
            {
                crowdPushTickStamp = curTick;
                crowdPushBudgetRemaining = 8;
                if (LastCrowdPushTickByPawn.Count > 256)
                {
                    LastCrowdPushTickByPawn.Clear();
                }
            }
            if (crowdPushBudgetRemaining <= 0)
            {
                return;
            }

            Vector2 dir = pushDir.sqrMagnitude > 0.001f ? pushDir.normalized : Vector2.up;
            int stepX = Mathf.Abs(dir.x) >= 0.35f ? (dir.x > 0f ? 1 : -1) : 0;
            int stepZ = Mathf.Abs(dir.y) >= 0.35f ? (dir.y > 0f ? 1 : -1) : 0;
            if (stepX == 0 && stepZ == 0) stepZ = 1;

            // Snapshot bystanders before mutating Position/TakeDamage (which modifies map.thingGrid.ThingsListAtFast live!)
            List<Thing> things = map.thingGrid.ThingsListAtFast(cell);
            int snapStart = ScratchCrowdPawns.Count;
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] is Pawn other && other != pusher && !other.Destroyed && other.Spawned && !other.Dead && !other.Flying && !(other is VehiclePawn))
                {
                    ScratchCrowdPawns.Add(other);
                }
            }
            int snapEnd = ScratchCrowdPawns.Count;
            for (int si = snapStart; si < snapEnd; si++)
            {
                if (crowdPushBudgetRemaining <= 0)
                {
                    break;
                }
                Pawn other = ScratchCrowdPawns[si];
                if (other == null || other.Destroyed || !other.Spawned || other.Dead || other.Position != cell)
                {
                    continue;
                }
                float pawnScale = VehiclePhysicsEngine.GetBody(vehicle).Damage.PawnScale(vehicle, other);
                if (pawnScale <= 0f) continue;
                Thing instigator = GetDriverOrVehicle(vehicle);
                if (LastCrowdPushTickByPawn.TryGetValue(other.thingIDNumber, out int prevCp) &&
                    curTick >= prevCp && curTick - prevCp < 10)
                {
                    continue;
                }
                LastCrowdPushTickByPawn[other.thingIDNumber] = curTick;
                crowdPushBudgetRemaining--;

                IntVec3 nextCell = new IntVec3(cell.x + stepX, 0, cell.z + stepZ);
                bool canEscape = nextCell.InBounds(map) && !IsCellStepBlocked(map, cell, nextCell);
                if (!canEscape)
                {
                    // Try perpendicular sidestep if straight-ahead is blocked by a wall or diagonal corner
                    IntVec3 sideA = new IntVec3(cell.x - stepZ, 0, cell.z + stepX);
                    IntVec3 sideB = new IntVec3(cell.x + stepZ, 0, cell.z - stepX);
                    if (sideA.InBounds(map) && !IsCellStepBlocked(map, cell, sideA) && !CellHasStandingPawn(map, sideA, other))
                    {
                        nextCell = sideA;
                        canEscape = true;
                    }
                    else if (sideB.InBounds(map) && !IsCellStepBlocked(map, cell, sideB) && !CellHasStandingPawn(map, sideB, other))
                    {
                        nextCell = sideB;
                        canEscape = true;
                    }
                }

                bool heavyOther = other.BodySize >= 2.0f;
                if (canEscape && depth < 2)
                {
                    bool nextOccupied = CellHasStandingPawn(map, nextCell, other);
                    other.Position = nextCell;
                    FinalizePawnDisplacement(other, preserveKnockdownJob: true);

                    if (pushSpeed >= 2.4f)
                    {
                        float dominoDmg = Mathf.Clamp(3.5f + pushSpeed * 1.4f, 4f, 14f);
                        ApplyImpactDamage(other, dominoDmg, 0.15f, instigator, pawnScale);
                    }
                    if (!heavyOther && (pushSpeed >= 3.2f || nextOccupied))
                    {
                        ApplyKnockdownState(other, instigator, curTick, 75);
                    }
                    PropagateCrowdPush(map, other, nextCell, dir, pushSpeed * 0.78f, vehicle, curTick, depth + 1);
                }
                else
                {
                    // Completely jammed in a crowded room / against a wall with NO escape tile -> crowd crush & domino knockdown!
                    float crushDmg = Mathf.Clamp(7f + pushSpeed * 2.6f, 7f, 24f);
                    ApplyImpactDamage(other, crushDmg, 0.25f, instigator, pawnScale);
                    if (!heavyOther)
                    {
                        ApplyKnockdownState(other, instigator, curTick, 105);
                    }
                    if (pusher != null && !pusher.Dead && pusher.BodySize < 2.0f)
                    {
                        ApplyKnockdownState(pusher, instigator, curTick, 85);
                    }
                }
            }
            if (snapEnd > snapStart)
            {
                ScratchCrowdPawns.RemoveRange(snapStart, snapEnd - snapStart);
            }
        }

        private static bool CellHasStandingPawn(Map map, IntVec3 cell, Pawn exclude)
        {
            if (map == null || !cell.InBounds(map)) return false;
            List<Thing> things = map.thingGrid.ThingsListAtFast(cell);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] is Pawn p && p != exclude && !p.Dead && !p.Downed && !p.Flying && !(p is VehiclePawn))
                {
                    return true;
                }
            }
            return false;
        }

        private static void PinPronePawnUnderHull(Pawn target, Thing instigator, int curTick)
        {
            if (target == null || target.Dead || target.Destroyed || !target.Spawned) return;
            // Continuously keep KnockedDown timer refreshed while underneath a vehicle so the pawn cannot stand up!
            int minUntil = curTick + 45;
            SetKnockedDownUntil(target.thingIDNumber, minUntil);
            if (!target.Downed)
            {
                if (target.stances?.stunner != null && !target.stances.stunner.Stunned)
                {
                    target.stances.stunner.StunFor(40, instigator, addBattleLog: false);
                }
                JobDef ceKd = GetCeWaitKnockdownDef();
                if (ceKd != null && target.jobs != null && target.CurJobDef != ceKd)
                {
                    try
                    {
                        Job kdJob = JobMaker.MakeJob(ceKd);
                        kdJob.expiryInterval = 50;
                        kdJob.overrideFacing = target.Rotation;
                        target.jobs.StartJob(kdJob, JobCondition.InterruptForced, resumeCurJobAfterwards: false, cancelBusyStances: true);
                        return;
                    }
                    catch { }
                }
                if (target.pather != null && target.pather.Moving)
                {
                    FinalizePawnDisplacement(target, preserveKnockdownJob: true);
                }
            }
        }

        private static bool IsImpassableCell(Map map, IntVec3 c)
        {
            if (map == null || !c.InBounds(map)) return true;
            TerrainDef t = map.terrainGrid.TerrainAt(c);
            if (t != null && t.passability == Traversability.Impassable) return true;
            Building ed = c.GetEdifice(map);
            if (ed != null)
            {
                if (ed is Building_Door door)
                {
                    if (!door.Open) return true;
                }
                else if (ed.def.passability == Traversability.Impassable || (ed.def.Fillage == FillCategory.Full && !VehicleOBBCollision.IsBridgeDeck(ed)))
                {
                    return true;
                }
            }
            List<Thing> things = map.thingGrid.ThingsListAtFast(c);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] is Building b && b != ed)
                {
                    if (b is Building_Door d && !d.Open) return true;
                    if (b.def.passability == Traversability.Impassable) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Checks whether stepping from cell `from` to adjacent cell `to` is blocked by an impassable tile,
        /// closed door, or a diagonal L-corner pinch between two impassable walls.
        /// </summary>
        private static bool IsCellStepBlocked(Map map, IntVec3 from, IntVec3 to, Pawn yielding = null)
        {
            if (IsImpassableCell(map, to)) return true;
            int dx = to.x - from.x;
            int dz = to.z - from.z;
            if (dx != 0 && dz != 0)
            {
                var a = new IntVec3(to.x, 0, from.z);
                var b = new IntVec3(from.x, 0, to.z);
                if (yielding != null)
                {
                    var pathing = map.pathing.For(yielding);
                    return PathUtility.BlocksDiagonalMovement(a.x, a.z, pathing, false) ||
                           PathUtility.BlocksDiagonalMovement(b.x, b.z, pathing, false) ||
                           IsImpassableCell(map, a) || IsImpassableCell(map, b);
                }
                return IsImpassableCell(map, a) && IsImpassableCell(map, b);
            }
            return false;
        }
    }
}
