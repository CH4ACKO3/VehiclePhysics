using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using CH4AcKO3.ImmersionCore.Vfx;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public enum EntityCollisionOutcomeKind
    {
        None = 0,
        ShovedAside = 1,
        KnockedDown = 2,
        LaunchedFlying = 3,
        OverrunCrushed = 4,
        HeavyMechClash = 5,
        WallPinCrush = 6,
        VehicleClash = 7
    }

    internal struct ActiveKnockback
    {
        public Pawn Pawn;
        public Map Map;
        public VehiclePawn Instigator;
        public Vector2 CurrentPos;
        public Vector2 Velocity;      // cells/sec
        public float Drag;            // cells/sec^2
        public int TicksRemaining;
        public float ImpactSpeed;
        public bool HeavyLaunch;
        public float DamageScale;
    }

    /// <summary>
    /// Physical entity collision system replacing Vehicle Framework's instant-kill CheckForCollisions:
    /// - Rigid OBB anti-clipping hull ejection: standing pawns &amp; heavy mechanoids are immediately ejected
    ///   clear of the bumper/flank edge on contact (or wall-pin crushed if trapped against a wall/rock),
    ///   eliminating soft clipping inside the vehicle hull.
    /// - Two-stage Knockdown -> Overrun: dead-center / non-dodging standing hits knock targets prone first
    ///   (Stage 1), then settle undercarriage crush (Stage 2) if the vehicle continues driving over them.
    /// - Relative closing-velocity (v_rel) continuous collision: open-field hits don't double-proc while
    ///   separating, whereas chasing or wall-pinning immediately resolves realistic continuous impacts.
    /// - Automatic zero-dependency integration with:
    ///   * Ragdoll Physics (tk421storm.Ragdoll): uses native CompTossable.StartToss (PawnFlyer parabolic
    ///     airborne launch + wall-slam limb damage + battle log) and protects VehiclePawns from blast tosses.
    ///   * Combat Extended (CETeam.CombatExtended): uses native WaitKnockdown JobDef (+ PawnPosture fallback).
    /// </summary>
    internal static class VehicleEntityCollision
    {
        private struct CachedPawnStats
        {
            public int Tick;
            public float MassKg;
            public float Mobility;
            public float BluntArmor;
        }

        private static readonly List<Pawn> ScratchPawns = new(32);
        private static readonly List<Pawn> ScratchCrowdPawns = new(16);
        private static readonly List<ActiveKnockback> ActiveKnockbacks = new(32);
        // ConcurrentDictionary is safe for lock-free reads from ParallelPreRender worker threads via PawnUtility.GetPosture!
        private static readonly ConcurrentDictionary<int, int> KnockedDownUntilTick = new();
        private static int knockedDownCount;
        private static readonly List<int> ScratchExpiredIds = new(16);
        private static readonly Dictionary<int, CachedPawnStats> PawnStatsCache = new(64);
        private static readonly Dictionary<int, int> LastCrowdPushTickByPawn = new(64);
        private static int crowdPushTickStamp = -1;
        private static int crowdPushBudgetRemaining;
        private static int lastWallPinVfxTick = -999;
        private static int lastTickProcessed = -1;

        public static void ClearSessionState()
        {
            KnockedDownUntilTick.Clear();
            Interlocked.Exchange(ref knockedDownCount, 0);
            ActiveKnockbacks.Clear();
            ScratchPawns.Clear();
            ScratchCrowdPawns.Clear();
            PawnStatsCache.Clear();
            LastCrowdPushTickByPawn.Clear();
            crowdPushTickStamp = -1;
            crowdPushBudgetRemaining = 0;
            lastWallPinVfxTick = -999;
            lastTickProcessed = -1;
        }

        private static void GetCachedPawnStats(Pawn pawn, float bodySize, int curTick, out float massKg, out float mobility, out float bluntArmor)
        {
            if (pawn == null)
            {
                massKg = 65f;
                mobility = 1f;
                bluntArmor = 0f;
                return;
            }
            if (PawnStatsCache.TryGetValue(pawn.thingIDNumber, out CachedPawnStats cached) &&
                curTick >= cached.Tick && curTick - cached.Tick < 120)
            {
                massKg = cached.MassKg;
                mobility = cached.Mobility;
                bluntArmor = cached.BluntArmor;
                return;
            }

            massKg = EstimatePawnMassKg(pawn, bodySize);
            mobility = ComputePawnMobility(pawn);
            bluntArmor = GetBluntArmor(pawn);
            if (PawnStatsCache.Count > 256)
            {
                PawnStatsCache.Clear();
            }
            PawnStatsCache[pawn.thingIDNumber] = new CachedPawnStats
            {
                Tick = curTick,
                MassKg = massKg,
                Mobility = mobility,
                BluntArmor = bluntArmor
            };
        }

        private static readonly AccessTools.FieldRef<PawnTweener, Vector3> RefTweenedPos =
            AccessTools.FieldRefAccess<PawnTweener, Vector3>("tweenedPos");

        private static bool ceJobChecked;
        private static JobDef ceWaitKnockdownDef;
        private static bool ceLoaded;

        // Optional native Ragdoll Physics (tk421storm.Ragdoll) reflection cache
        private static bool ragdollAvailable;
        private static Type ragdollCompType;
        private static MethodInfo ragdollStartTossMethod;
        private static FieldInfo ragdollTossingField;
        private static FieldInfo ragdollDamageField;
        private static FieldInfo ragdollTosserIdField;

        public static bool IsRagdollPhysicsLoaded => ragdollAvailable;

        public static void ApplyPatches(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(VehiclePawn), nameof(VehiclePawn.CalculateImpactDamage)),
                postfix: new HarmonyMethod(typeof(VehicleEntityCollision), nameof(ScaleFallbackDamage)));
            var mCheck = AccessTools.Method(typeof(VehiclePawn), nameof(VehiclePawn.CheckForCollisions), new[] { typeof(float) });
            if (mCheck != null)
            {
                harmony.Patch(mCheck,
                    prefix: new HarmonyMethod(typeof(VehicleEntityCollision), nameof(CheckForCollisions_Prefix)));
            }
            else
            {
                Log.Warning("[SmoothVehicles] Could not find VehiclePawn.CheckForCollisions.");
            }

            var mPosture = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.GetPosture), new[] { typeof(Pawn) });
            if (mPosture != null)
            {
                harmony.Patch(mPosture,
                    postfix: new HarmonyMethod(typeof(VehicleEntityCollision), nameof(GetPosture_Postfix)));
            }

            var mSpawnNear = AccessTools.Method(typeof(Ext_Vehicles), nameof(Ext_Vehicles.SpawnPawnNearVehicle),
                new[] { typeof(VehiclePawn), typeof(Pawn) });
            if (mSpawnNear != null)
            {
                harmony.Patch(mSpawnNear,
                    prefix: new HarmonyMethod(typeof(VehicleEntityCollision), nameof(SpawnPawnNearVehicle_Prefix)));
            }
            else
            {
                Log.Warning("[SmoothVehicles] Could not find Ext_Vehicles.SpawnPawnNearVehicle.");
            }

            InitRagdollIntegration(harmony);
            InitCeCompatibility(harmony);
        }

        private static void InitCeCompatibility(Harmony harmony)
        {
            try
            {
                Type ceProm = AccessTools.TypeByName("CombatExtended.HediffComp_Prometheum");
                if (ceProm != null)
                {
                    ceLoaded = true;
                    // Guard CE's HediffComp_Prometheum.CompPostTickInterval when Ragdoll Physics PawnFlyer
                    // temporarily despawns a burning/prometheum-soaked pawn (Pawn.Map == null while airborne)!
                    var mTick = AccessTools.Method(ceProm, "CompPostTickInterval");
                    if (mTick != null)
                    {
                        harmony.Patch(mTick, prefix: new HarmonyMethod(typeof(VehicleEntityCollision), nameof(CePrometheum_Tick_Prefix)));
                    }
                }
                else if (AccessTools.TypeByName("CombatExtended.CollisionVertical") != null)
                {
                    ceLoaded = true;
                }
            }
            catch { }
        }

        private static bool CePrometheum_Tick_Prefix(HediffComp __instance)
        {
            return __instance?.Pawn?.Map != null && __instance.Pawn.Spawned;
        }

        /// <summary>
        /// Computes realistic blunt armor penetration scaled to vehicle mass (calibrated for RimWorld Vehicle Framework
        /// mass units where 1.8-3.5t represents a 35-65t real MBT!):
        /// - In CE, blunt armor &amp; AP are in MPa (Centipede ~40-48 MPa): light jeeps ~14-26 MPa, heavy tracked tanks ~45-75 MPa.
        /// - In Vanilla, blunt AP is in 0..2 scale.
        /// </summary>
        private static float ComputeBluntArmorPen(float massVehTon, float speed, float scaleMult = 1.0f, bool isTracked = true)
        {
            if (ceLoaded)
            {
                float driveBonus = isTracked ? 1.45f : 0.90f;
                float ceMpa = (6.0f + Mathf.Pow(Mathf.Max(0.35f, massVehTon), 0.78f) * 16.5f * driveBonus + speed * 2.4f) * scaleMult;
                return Mathf.Clamp(ceMpa, 6.0f, 80f);
            }
            float vanAp = (0.30f + Mathf.Pow(Mathf.Max(0.35f, massVehTon), 0.60f) * 0.28f * (isTracked ? 1.25f : 0.9f) + speed * 0.04f) * scaleMult;
            return Mathf.Clamp(vanAp, 0.22f, 2.0f);
        }

        private static void InitRagdollIntegration(Harmony harmony)
        {
            try
            {
                ragdollCompType = AccessTools.TypeByName("TKS_Ragdoll.CompTossable");
                if (ragdollCompType == null)
                {
                    return;
                }

                ragdollStartTossMethod = AccessTools.Method(ragdollCompType, "StartToss",
                    new[] { typeof(IntVec3), typeof(IntVec3), typeof(Thing), typeof(int) });
                ragdollTossingField = AccessTools.Field(ragdollCompType, "tossing");
                ragdollDamageField = AccessTools.Field(ragdollCompType, "damage");
                ragdollTosserIdField = AccessTools.Field(ragdollCompType, "tosserId");

                if (ragdollStartTossMethod != null)
                {
                    ragdollAvailable = true;
                    // Guard: prevent explosions from tossing multi-ton VehiclePawns into PawnFlyers!
                    harmony.Patch(ragdollStartTossMethod,
                        prefix: new HarmonyMethod(typeof(VehicleEntityCollision), nameof(Ragdoll_StartToss_Prefix)));
                    Log.Message("[SmoothVehicles] Detected Ragdoll Physics (tk421storm.Ragdoll): native airborne ragdoll vehicle launches enabled.");
                }
            }
            catch (Exception ex)
            {
                ragdollAvailable = false;
                Log.Warning("[SmoothVehicles] Ragdoll Physics integration skipped: " + ex.Message);
            }
        }

        private static bool Ragdoll_StartToss_Prefix(ThingComp __instance)
        {
            // Never allow explosion/bullet ragdoll tosses to turn a VehiclePawn into a jumping PawnFlyer
            if (__instance?.parent is VehiclePawn)
            {
                return false;
            }
            return true;
        }

        /// <summary>
        /// Launches a living pawn OR newly created corpse using Ragdoll Physics' native CompTossable.StartToss
        /// (parabolic PawnFlyer jump arc + wall-slam limb damage + battle log) when tk421storm.Ragdoll is active.
        /// </summary>
        private static bool TryLaunchThingViaRagdollPhysics(
            Thing thing,
            VehiclePawn instigator,
            Vector2 dir,
            float distanceCells,
            float wallSlamBaseDamage)
        {
            float damageScale = VehiclePhysicsEngine.GetBody(instigator).PawnDamageScale;
            if (damageScale <= 0f || !ragdollAvailable || thing == null || !thing.Spawned || thing.Destroyed || thing is VehiclePawn)
            {
                return false;
            }
            if (thing is Pawn deadP && deadP.Dead)
            {
                thing = deadP.Corpse;
                if (thing == null || !thing.Spawned || thing.Destroyed)
                {
                    return false;
                }
            }

            try
            {
                ThingComp comp = null;
                if (thing is ThingWithComps twc && twc.AllComps != null)
                {
                    List<ThingComp> comps = twc.AllComps;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        if (ragdollCompType.IsInstanceOfType(comps[i]))
                        {
                            comp = comps[i];
                            break;
                        }
                    }
                }
                if (comp == null)
                {
                    return false;
                }

                dir.Normalize();
                if (distanceCells < 0.85f)
                {
                    return false;
                }
                IntVec3 start = thing.Position;
                Vector2 start2 = new Vector2(start.x + 0.5f, start.z + 0.5f);
                Vector2 normDir = dir.sqrMagnitude > 0.0001f ? dir.normalized : Vector2.up;
                float clampedDist = Mathf.Clamp(distanceCells, 0.85f, 6.0f);
                IntVec3 dest = start;
                IntVec3 prevCell = start;
                // Strictly ray-march before invoking Ragdoll Physics so units can NEVER be tossed through/over a wall!
                int marchSteps = Mathf.Max(2, Mathf.CeilToInt(clampedDist / 0.25f));
                for (int s = 1; s <= marchSteps; s++)
                {
                    Vector2 probe = start2 + normDir * (clampedDist * (s / (float)marchSteps));
                    IntVec3 c = new IntVec3(
                        Mathf.Clamp(Mathf.FloorToInt(probe.x), 1, thing.Map.Size.x - 2),
                        0,
                        Mathf.Clamp(Mathf.FloorToInt(probe.y), 1, thing.Map.Size.z - 2));
                    if (c != prevCell)
                    {
                        if (IsCellStepBlocked(thing.Map, prevCell, c))
                        {
                            break;
                        }
                        prevCell = c;
                        dest = c;
                    }
                }

                if (dest == start)
                {
                    return false;
                }

                if (ragdollDamageField != null)
                {
                    ragdollDamageField.SetValue(comp, Mathf.Clamp(wallSlamBaseDamage, 8f, 52f) * damageScale);
                }
                if (ragdollTosserIdField != null && instigator != null)
                {
                    ragdollTosserIdField.SetValue(comp, instigator.thingIDNumber);
                }

                Thing driverOrVeh = GetDriverOrVehicle(instigator);
                ragdollStartTossMethod.Invoke(comp, new object[] { start, dest, driverOrVeh, 0 });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ProtectFriendly(VehiclePawn vehicle, Pawn target)
        {
            if (SmoothVehicleMod.Settings.enableFriendlyCollisionDamage || vehicle?.Faction == null || target?.Faction == null)
                return false;

            return vehicle.Faction == target.Faction || vehicle.Faction.RelationKindWith(target.Faction) == FactionRelationKind.Ally;
        }

        private static void ScaleFallbackDamage(Pawn pawn, VehiclePawn vehicle, ref (float pawnDamage, float vehicleDamage) __result)
        {
            if (VehiclePhysicsEngine.Enabled && !SmoothVehicleMod.Settings.enableEntityCollisionPhysics &&
                vehicle.Drafted && VehiclePhysicsEngine.SupportsPhysics(vehicle))
                __result.pawnDamage *= ProtectFriendly(vehicle, pawn) ? 0f : VehiclePhysicsEngine.GetBody(vehicle).PawnDamageScale;
        }

        private static bool CheckForCollisions_Prefix(VehiclePawn __instance)
        {
            if (VehiclePhysicsEngine.Enabled &&
                SmoothVehicleMod.Settings.enableEntityCollisionPhysics &&
                VehiclePhysicsEngine.SupportsPhysics(__instance))
            {
                return false;
            }
            return true;
        }

        public static bool CanSafelyDisembarkNow(VehiclePawn vehicle)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null)
            {
                return false;
            }
            if (TryFindSafeDisembarkCell(vehicle, out _))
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

                    score += Rand.Range(0f, 0.35f);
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

            if (vehicle.Drafted && pawn.IsColonistPlayerControlled && pawn.drafter != null && !pawn.Downed && !pawn.Dead)
            {
                pawn.drafter.Drafted = true;
            }

            if (body.Velocity.magnitude > 0.8f && spawnCell.InBounds(map))
            {
                Vector2 velDir = body.Velocity.normalized;
                VfxPrimitives.EmitImpactDustBurst(map, spawnCell.ToVector3Shifted(), -velDir, 0.9f, VfxPalette.StoneDebris, puffCount: 2);
            }

            return false;
        }

        private static void SetKnockedDownUntil(int pawnId, int untilTick)
        {
            while (true)
            {
                if (KnockedDownUntilTick.TryGetValue(pawnId, out int prev))
                {
                    if (untilTick <= prev)
                    {
                        return;
                    }
                    if (KnockedDownUntilTick.TryUpdate(pawnId, untilTick, prev))
                    {
                        return;
                    }
                }
                else if (KnockedDownUntilTick.TryAdd(pawnId, untilTick))
                {
                    Interlocked.Increment(ref knockedDownCount);
                    return;
                }
            }
        }

        private static void GetPosture_Postfix(Pawn p, ref PawnPosture __result)
        {
            if (Volatile.Read(ref knockedDownCount) == 0 || p == null || p.Dead || __result != PawnPosture.Standing)
            {
                return;
            }
            if (KnockedDownUntilTick.TryGetValue(p.thingIDNumber, out int untilTick))
            {
                int curTick = Find.TickManager?.TicksGame ?? 0;
                if (curTick < untilTick)
                {
                    __result = PawnPosture.LayingOnGroundNormal;
                }
            }
        }

        public static bool IsTemporarilyKnockedDown(Pawn pawn, int curTick)
        {
            if (Volatile.Read(ref knockedDownCount) == 0 || pawn == null)
            {
                return false;
            }
            if (KnockedDownUntilTick.TryGetValue(pawn.thingIDNumber, out int untilTick))
            {
                if (curTick < untilTick && !pawn.Dead)
                {
                    return true;
                }
                if (KnockedDownUntilTick.TryRemove(pawn.thingIDNumber, out _))
                {
                    Interlocked.Decrement(ref knockedDownCount);
                }
            }
            return false;
        }

        private static bool IsCeKnockedDown(Pawn pawn)
        {
            if (pawn?.CurJobDef == null) return false;
            JobDef kdDef = GetCeWaitKnockdownDef();
            return kdDef != null && pawn.CurJobDef == kdDef;
        }

        private static JobDef GetCeWaitKnockdownDef()
        {
            if (!ceJobChecked)
            {
                ceJobChecked = true;
                ceWaitKnockdownDef = DefDatabase<JobDef>.GetNamedSilentFail("WaitKnockdown");
            }
            return ceWaitKnockdownDef;
        }

        /// <summary>
        /// Safely finalizes a pawn displacement without freezing their JobDriver:
        /// calling pather.StopDead() with endCurrentJob=false leaves RimWorld Goto/Wander toils stuck forever
        /// waiting for a dead pather. Ending the stalled movement job (while keeping CE WaitKnockdown intact
        /// and preserving Drafted state) lets the pawn resume moving/fighting immediately!
        /// </summary>
        private static void FinalizePawnDisplacement(Pawn pawn, bool preserveKnockdownJob)
        {
            if (pawn == null || pawn.Destroyed || !pawn.Spawned || pawn.Dead)
            {
                return;
            }
            bool keepJob = preserveKnockdownJob && IsCeKnockedDown(pawn);
            pawn.Notify_Teleported(endCurrentJob: !keepJob, resetTweenedPos: false);
        }

        private static void ApplyKnockdownState(Pawn target, Thing instigator, int curTick, int durationTicks)
        {
            if (target == null || target.Dead || target.Destroyed)
            {
                return;
            }

            bool alreadyKd = IsTemporarilyKnockedDown(target, curTick) || IsCeKnockedDown(target);
            int dur = Mathf.Clamp(durationTicks, 55, 220);
            int until = curTick + dur;
            SetKnockedDownUntil(target.thingIDNumber, until);

            if (alreadyKd || !target.Spawned)
            {
                return;
            }

            target.stances?.stunner?.StunFor(Mathf.Min(dur, 110), instigator, addBattleLog: false);

            bool startedCeJob = false;
            if (!target.Downed && target.jobs != null)
            {
                JobDef ceKd = GetCeWaitKnockdownDef();
                if (ceKd != null)
                {
                    try
                    {
                        Job kdJob = JobMaker.MakeJob(ceKd);
                        kdJob.expiryInterval = dur;
                        kdJob.overrideFacing = target.Rotation;
                        target.jobs.StartJob(kdJob, JobCondition.InterruptForced, resumeCurJobAfterwards: false, cancelBusyStances: true);
                        startedCeJob = true;
                    }
                    catch { }
                }
            }
            if (!startedCeJob)
            {
                // End any active Goto/Wander job cleanly instead of bare StopDead() so pawn never freezes after recovery
                FinalizePawnDisplacement(target, preserveKnockdownJob: false);
            }
        }

        public static void TickActiveKnockbacks(int curTick)
        {
            if (lastTickProcessed == curTick)
            {
                return;
            }
            lastTickProcessed = curTick;

            if (Volatile.Read(ref knockedDownCount) > 0 && (curTick & 31) == 0)
            {
                ScratchExpiredIds.Clear();
                foreach (var kv in KnockedDownUntilTick)
                {
                    if (curTick >= kv.Value)
                    {
                        ScratchExpiredIds.Add(kv.Key);
                    }
                }
                for (int i = 0; i < ScratchExpiredIds.Count; i++)
                {
                    if (KnockedDownUntilTick.TryRemove(ScratchExpiredIds[i], out _))
                    {
                        Interlocked.Decrement(ref knockedDownCount);
                    }
                }
            }

            if (ActiveKnockbacks.Count == 0)
            {
                return;
            }

            const float dt = 1f / 60f;
            for (int i = ActiveKnockbacks.Count - 1; i >= 0; i--)
            {
                ActiveKnockback kb = ActiveKnockbacks[i];
                if (kb.Pawn == null || kb.Pawn.Destroyed || !kb.Pawn.Spawned || kb.Pawn.Map != kb.Map)
                {
                    ActiveKnockbacks.RemoveAt(i);
                    continue;
                }
                if (kb.TicksRemaining <= 0)
                {
                    FinalizePawnDisplacement(kb.Pawn, preserveKnockdownJob: true);
                    ActiveKnockbacks.RemoveAt(i);
                    continue;
                }

                kb.TicksRemaining--;
                float spd = kb.Velocity.magnitude;
                if (spd <= 0.4f)
                {
                    FinalizePawnDisplacement(kb.Pawn, preserveKnockdownJob: true);
                    ActiveKnockbacks.RemoveAt(i);
                    continue;
                }

                Vector2 delta = kb.Velocity * dt;
                float stepDist = delta.magnitude;
                int subSteps = Mathf.Max(1, Mathf.CeilToInt(stepDist / 0.28f));
                Vector2 curPos = kb.CurrentPos;
                IntVec3 curCell = kb.Pawn.Position;
                bool hitWall = false;

                for (int st = 1; st <= subSteps; st++)
                {
                    Vector2 subPos = kb.CurrentPos + delta * (st / (float)subSteps);
                    IntVec3 subCell = new IntVec3(
                        Mathf.Clamp(Mathf.FloorToInt(subPos.x), 1, kb.Map.Size.x - 2),
                        0,
                        Mathf.Clamp(Mathf.FloorToInt(subPos.y), 1, kb.Map.Size.z - 2));
                    if (subCell != curCell && IsCellStepBlocked(kb.Map, curCell, subCell))
                    {
                        hitWall = true;
                        break;
                    }
                    curPos = subPos;
                    curCell = subCell;
                }

                if (hitWall)
                {
                    if (kb.HeavyLaunch && spd > 2.2f)
                    {
                        Vector3 slamPos = kb.Pawn.DrawPos;
                        float slamDmg = Mathf.Clamp(spd * 3.8f, 6f, 40f);
                        Thing inst = GetDriverOrVehicle(kb.Instigator);
                        if (!ProtectFriendly(kb.Instigator, kb.Pawn))
                            ApplyImpactDamage(kb.Pawn, slamDmg, 0.25f, inst, kb.DamageScale);
                        if (!kb.Pawn.Dead && !kb.Pawn.Destroyed)
                        {
                            ApplyKnockdownState(kb.Pawn, inst, curTick, Mathf.RoundToInt(Mathf.Clamp(65f + spd * 10f, 65f, 165f)));
                        }
                        VfxPrimitives.EmitImpactDustBurst(kb.Map, slamPos, -kb.Velocity, 1.35f, VfxPalette.StoneDebris, puffCount: 3);
                    }
                    if (kb.Pawn.Position != curCell && curCell.InBounds(kb.Map) && !IsImpassableCell(kb.Map, curCell))
                    {
                        kb.Pawn.Position = curCell;
                    }
                    FinalizePawnDisplacement(kb.Pawn, preserveKnockdownJob: true);
                    ActiveKnockbacks.RemoveAt(i);
                    continue;
                }

                kb.CurrentPos = curPos;
                if (kb.Pawn.Position != curCell && curCell.InBounds(kb.Map))
                {
                    kb.Pawn.Position = curCell;
                    FinalizePawnDisplacement(kb.Pawn, preserveKnockdownJob: true);
                }
                // Keep visual sprite synced cleanly with fast knockback motion instead of lagging 1.5 cells behind
                if (kb.Pawn.Drawer?.tweener != null)
                {
                    Vector3 curTw = RefTweenedPos(kb.Pawn.Drawer.tweener);
                    RefTweenedPos(kb.Pawn.Drawer.tweener) = new Vector3(curPos.x, curTw.y, curPos.y);
                }

                float nextSpd = Mathf.Max(0f, spd - kb.Drag * dt);
                kb.Velocity = kb.Velocity.normalized * nextSpd;
                ActiveKnockbacks[i] = kb;
            }
        }

        private static bool TryGetActiveKnockbackVelocity(Pawn pawn, out Vector2 vel)
        {
            for (int i = 0; i < ActiveKnockbacks.Count; i++)
            {
                if (ActiveKnockbacks[i].Pawn == pawn)
                {
                    vel = ActiveKnockbacks[i].Velocity;
                    return true;
                }
            }
            vel = Vector2.zero;
            return false;
        }

        /// <summary>
        /// Computes true 2-body rigid-body momentum exchange (no fixed minimum knockback floor!):
        ///   v'_target = (1 + e) * (m_veh / (m_veh + m_target)) * v_rel
        ///   d_stop    = (v'_target)^2 / (2 * a_friction)
        ///   dv_veh    = (1 + e) * (m_target / (m_veh + m_target)) * v_rel
        /// </summary>
        private static void ComputeMomentumExchange(
            float massVehKg,
            float massTargetKg,
            float closingSpeed,
            float restitution,
            float frictionDecel,
            out float targetPostSpeed,
            out float totalStopDist,
            out float vehicleSpeedLoss)
        {
            float totalMass = Mathf.Max(1f, massVehKg + massTargetKg);
            float factor = 1f + Mathf.Clamp(restitution, 0f, 0.6f);
            targetPostSpeed = factor * (massVehKg / totalMass) * Mathf.Max(0f, closingSpeed);
            vehicleSpeedLoss = factor * (massTargetKg / totalMass) * Mathf.Max(0f, closingSpeed);
            totalStopDist = (targetPostSpeed * targetPostSpeed) / Mathf.Max(2f, 2f * frictionDecel);
        }

        private static void EnqueueKnockback(
            Pawn pawn,
            VehiclePawn instigator,
            Vector2 dir,
            float distanceCells,
            float launchSpeed,
            bool heavyLaunch)
        {
            if (pawn == null || !pawn.Spawned || pawn.Destroyed || dir.sqrMagnitude < 0.0001f || distanceCells < 0.25f)
            {
                return;
            }
            dir.Normalize();

            for (int i = ActiveKnockbacks.Count - 1; i >= 0; i--)
            {
                if (ActiveKnockbacks[i].Pawn == pawn)
                {
                    ActiveKnockbacks.RemoveAt(i);
                }
            }

            float spd = Mathf.Clamp(launchSpeed, 2.2f, 18f);
            float drag = (spd * spd) / Mathf.Max(0.45f, 2f * distanceCells);
            int maxTicks = Mathf.Clamp(Mathf.RoundToInt((spd / Mathf.Max(1f, drag)) * 60f) + 3, 5, 32);

            Vector3 dp = pawn.DrawPos;
            ActiveKnockbacks.Add(new ActiveKnockback
            {
                Pawn = pawn,
                Map = pawn.Map,
                Instigator = instigator,
                CurrentPos = new Vector2(dp.x, dp.z),
                Velocity = dir * spd,
                Drag = drag,
                TicksRemaining = maxTicks,
                ImpactSpeed = spd,
                DamageScale = VehiclePhysicsEngine.GetBody(instigator).PawnDamageScale,
                HeavyLaunch = heavyLaunch
            });
        }

        /// <summary>
        /// Immediately ejects a standing/heavy entity out to the exterior edge of the vehicle's rigid OBB
        /// along pushDir so pawns cannot clip inside the hull. Returns false if an impassable wall/rock
        /// blocks ejection (indicating a physical wall-pin crush!).
        /// </summary>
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

        /// <summary>
        /// Resolves crushing a standing or heavy entity pinned between the vehicle's hull and a solid wall/rock:
        /// applies realistic kinetic + horsepower pin-crush blunt damage, knocks/stuns target, transfers a small
        /// shock to the backing wall, and blocks/slows the hull cleanly without clipping through the pawn!
        /// </summary>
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
            Vector2 awayFromVeh,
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
            ApplyImpactDamage(target, crushDmg, pinAp, instigator, body.PawnDamageScale);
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
                ApplyImpactDamage(backingWall, wallShock, 0.15f, instigator, body.BuildingDamageScale);
            }

            // Hull recoil against the pinned mass + wall
            if (SmoothVehicleMod.Settings.enableRamDamage)
            {
                float hardness = isHeavyEntity ? 1.15f : 0.35f;
                float selfDmg = Mathf.Clamp((kineticE * (0.25f + massRatioToVeh) * hardness * 2.2f) / (1f + vehBluntArmor * 1.5f), 0f, 32f);
                if (selfDmg >= 1.5f)
                {
                    vehicle.TakeDamage(new DamageInfo(DamageDefOf.Blunt, selfDmg, 0.12f, -1f, target));
                    body.TotalSelfDamageTaken += selfDmg;
                }
            }

            if (target.Map != null && (curTick - lastWallPinVfxTick >= 4 || curTick < lastWallPinVfxTick))
            {
                lastWallPinVfxTick = curTick;
                VfxPrimitives.EmitImpactDustBurst(target.Map, target.DrawPos, -travelDir, 1.65f, VfxPalette.StoneDebris, puffCount: 3);
            }

            body.WallPinCrushCount++;
            body.TotalDamageDealt += crushDmg * body.PawnDamageScale;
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
            out Vector2 destPos)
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
                    if (IsCellStepBlocked(map, prevCell, c))
                    {
                        return false;
                    }
                    prevCell = c;
                }
                else if (IsImpassableCell(map, c))
                {
                    return false;
                }

                Vector2 cCenter = new Vector2(c.x + 0.5f, c.z + 0.5f);
                Vector2 cRel = cCenter - hullCenter;
                if (Mathf.Abs(Vector2.Dot(cRel, right)) >= halfW + pawnRadius ||
                    Mathf.Abs(Vector2.Dot(cRel, forward)) >= halfL + pawnRadius)
                {
                    destCell = c;
                    destPos = cCenter;
                    return true;
                }
            }
            return false;
        }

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
            float damageScale, VehiclePawn vehicle)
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
            }

            if (destCell != pawn.Position && destCell.InBounds(map))
            {
                pawn.Position = destCell;
                FinalizePawnDisplacement(pawn, preserveKnockdownJob: true);
                // Domino chain-pushing / crowded-room crush when pushed into an occupied tile (attribute to vehicle/driver, NOT victim!)
                PropagateCrowdPush(map, pawn, destCell, dir, Mathf.Max(step * 2.2f, 2.5f), damageScale, vehicle, Find.TickManager?.TicksGame ?? 0, depth: 0);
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
            float damageScale, VehiclePawn vehicle,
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
                if (ProtectFriendly(vehicle, other))
                    continue;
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
                        ApplyImpactDamage(other, dominoDmg, 0.15f, instigator, damageScale);
                    }
                    if (!heavyOther && (pushSpeed >= 3.2f || nextOccupied))
                    {
                        ApplyKnockdownState(other, instigator, curTick, 75);
                    }
                    PropagateCrowdPush(map, other, nextCell, dir, pushSpeed * 0.78f, damageScale, vehicle, curTick, depth + 1);
                }
                else
                {
                    // Completely jammed in a crowded room / against a wall with NO escape tile -> crowd crush & domino knockdown!
                    float crushDmg = Mathf.Clamp(7f + pushSpeed * 2.6f, 7f, 24f);
                    ApplyImpactDamage(other, crushDmg, 0.25f, instigator, damageScale);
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
                else if (ed.def.passability == Traversability.Impassable || ed.def.Fillage == FillCategory.Full)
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
        private static bool IsCellStepBlocked(Map map, IntVec3 from, IntVec3 to)
        {
            if (IsImpassableCell(map, to)) return true;
            int dx = to.x - from.x;
            int dz = to.z - from.z;
            if (dx != 0 && dz != 0)
            {
                if (IsImpassableCell(map, new IntVec3(to.x, 0, from.z)) &&
                    IsImpassableCell(map, new IntVec3(from.x, 0, to.z)))
                {
                    return true;
                }
            }
            return false;
        }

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

            if (!SmoothVehicleMod.Settings.enableEntityCollisionPhysics || !VehicleMod.settings.main.runOverPawns || vehicle?.Map == null)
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

            bool blockedByHeavy = false;
            float massVehKg = Mathf.Max(250f, p.EffectiveMassKg);
            float massVehTon = massVehKg / 1000f;
            float vehBluntArmor = GetBluntArmor(vehicle);
            Thing instigator = GetDriverOrVehicle(vehicle);
            float dirSign = body.ForwardSpeed >= 0f ? 1f : -1f;
            Vector2 travelDir = forward * dirSign;

            // Compute previous-frame OBB axes & actual proposed displacement so separating / rear-flank escape
            // motions are NEVER glued/locked by a heavy unit or vehicle pinned behind or beside the hull!
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 prevRight, out Vector2 prevFwd);
            Vector2 moveDelta = pos - body.Pos;
            float moveDeltaMag = moveDelta.magnitude;
            Vector2 moveDir = moveDeltaMag > 0.0005f ? moveDelta / moveDeltaMag : travelDir;

            for (int i = 0; i < ScratchPawns.Count; i++)
            {
                Pawn target = ScratchPawns[i];
                if (target == null || target.Destroyed || !target.Spawned || target.Dead)
                {
                    continue;
                }

                bool protectedTarget = ProtectFriendly(vehicle, target);
                bool allowCollision = ramming && !protectedTarget;

                // Vehicle-to-Vehicle momentum collision & shut-off / parked vehicle shoving
                if (target is VehiclePawn otherVeh)
                {
                    if (otherVeh.Flying)
                    {
                        continue;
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
                        continue;
                    }

                    // Separating motion check: if proposedPos moves strictly away from otherVeh, let vehicles pull apart freely!
                    Vector2 toOtherPrev = otherPos - body.Pos;
                    Vector2 toOtherNext = otherPos - pos;
                    if (moveDeltaMag > 0.0005f &&
                        toOtherNext.sqrMagnitude > toOtherPrev.sqrMagnitude + 0.0003f &&
                        Vector2.Dot(moveDir, toOtherPrev) <= 0.05f * toOtherPrev.magnitude)
                    {
                        continue;
                    }

                    bool isFriendlyVeh = protectedTarget || (vehicle.Faction != null && otherVeh.Faction == vehicle.Faction);
                    bool isHostileVeh = vehicle.Faction != null && otherVeh.Faction != null && vehicle.Faction.HostileTo(otherVeh.Faction);
                    bool overrideVeh = !isFriendlyVeh && body.OverrideCrushThingIds.Contains(otherVeh.thingIDNumber);
                    // In Avoid Mode (!allowCollision), protect friendly vehicles while ALWAYS allowing ramming/shoving hostile vehicles!
                    bool canInteract = allowCollision || overrideVeh || isHostileVeh || (!isFriendlyVeh && speed > 1.65f);
                    if (!canInteract)
                    {
                        if (protectedTarget || (isFriendlyVeh && speed > 0.35f))
                        {
                            blockedByProtected |= protectedTarget;
                            blockedByHeavy = true;
                            heavyReboundNormal = -travelDir;
                            heavyReboundSpeed = 0.08f;
                        }
                        continue;
                    }

                    if (body.RecentHitThingTicks.TryGetValue(otherVeh.thingIDNumber, out int vLast) && curTick - vLast < 4)
                    {
                        // Only block during debounce if the pushed vehicle is NOT actively rolling away ahead of us!
                        bool otherRollingAway = VehiclePhysicsEngine.TryGetVelocity(otherVeh, out _, out Vector2 otherVel) &&
                                                Vector2.Dot(otherVel, travelDir) > 0.25f;
                        if (!otherRollingAway)
                        {
                            blockedByHeavy = true;
                            if (isHostileVeh) blockedByHostile = true;
                        }
                        continue;
                    }

                    body.RecentHitThingTicks[otherVeh.thingIDNumber] = curTick;
                    VehiclePhysicsEngine.RefreshFullSpeedCharge(body);
                    bool pushedClear = ResolveVehicleToVehicleImpact(
                        vehicle, body, p, otherVeh, pos, travelDir, speed, massVehKg, vehBluntArmor, allowCollision || overrideVeh || isHostileVeh,
                        out float vReb, out Vector2 vNorm, chainDepth: 0);
                    if (!pushedClear)
                    {
                        blockedByHeavy = true;
                        if (isHostileVeh) blockedByHostile = true;
                        if (vReb > heavyReboundSpeed)
                        {
                            heavyReboundSpeed = vReb;
                            heavyReboundNormal = vNorm;
                        }
                    }
                    continue;
                }

                if (body.DisembarkGraceUntilTick.Count > 0 &&
                    body.DisembarkGraceUntilTick.TryGetValue(target.thingIDNumber, out int graceUntil))
                {
                    if (curTick < graceUntil)
                    {
                        continue;
                    }
                    body.DisembarkGraceUntilTick.Remove(target.thingIDNumber);
                }

                Vector3 tPos3 = target.Position.ToVector3Shifted();
                Vector2 tPos = new Vector2(tPos3.x, tPos3.z);
                Vector2 rel = tPos - pos;
                float localX = Vector2.Dot(rel, right);
                float localZ = Vector2.Dot(rel, forward);
                float pawnRadius = EstimatePawnBodyRadius(target);

                // Exact OBB + pawnRadius contact check (catches giant Centipedes right at bumper edge, skips far bystanders)
                if (Mathf.Abs(localX) > p.HalfWidth + pawnRadius + 0.12f ||
                    Mathf.Abs(localZ) > p.HalfLength + pawnRadius + 0.16f)
                {
                    continue;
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

                float bodySize = Mathf.Max(0.15f, target.BodySize);
                bool isKnockedDown = IsTemporarilyKnockedDown(target, curTick) || IsCeKnockedDown(target);
                bool isFriendly = protectedTarget || (vehicle.Faction != null && target.Faction == vehicle.Faction);
                bool isHostile = vehicle.Faction != null && target.Faction != null && vehicle.Faction.HostileTo(target.Faction);

                // Check debounce BEFORE expensive GetStatValue (Mass / MoveSpeed / ArmorRating_Blunt) queries!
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
                            blockedByProtected |= protectedTarget;
                            blockedByHeavy = true;
                            if (isHostile) blockedByHostile = true;
                        }
                    }
                    continue;
                }

                GetCachedPawnStats(target, bodySize, curTick, out float pawnMassKg, out float mobility, out float pawnArmor);
                float pawnHeight = VehicleCollisionPhysics.GetPhysicalHeightMeters(target);
                bool isHeavyEntity = !target.Downed && (bodySize >= 2.0f || pawnMassKg >= 180f);
                bool isProneOrDowned = target.Downed || isKnockedDown || (!isHeavyEntity && mobility <= 0.02f);

                // If pulling away from an upright/heavy unit on our flank or rear, never re-lock or re-hit it!
                if (!isProneOrDowned && separatingFromPawn)
                {
                    continue;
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
                            p.HalfWidth, p.HalfLength, pawnRadius, pawnKbVel.normalized, 0.15f, out _, body.PawnDamageScale, vehicle);
                        continue;
                    }
                    closingSpeed = vRel;
                }

                body.RecentHitThingTicks[target.thingIDNumber] = curTick;
                VehiclePhysicsEngine.RefreshFullSpeedCharge(body);

                float massRatioToPawn = massVehKg / (massVehKg + pawnMassKg);
                float massRatioToVeh = pawnMassKg / (massVehKg + pawnMassKg);
                float kineticE = 0.5f * massVehTon * closingSpeed * closingSpeed;

                // ===== DEDICATED WALL-PIN CRUSH CHECK (Standing or Heavy unit trapped between front hull & solid wall/rock) =====
                // In Avoid Mode (!allowCollision), never wall-crush friendly pawns — gently nudge/stop instead!
                bool frontPinGeometry = Mathf.Abs(localX) <= p.HalfWidth + 0.18f && Vector2.Dot(rel, travelDir) >= -p.HalfLength * 0.15f;
                if (frontPinGeometry &&
                    (!isFriendly || allowCollision) &&
                    HasSolidBarrierBehind(vehicle.Map, tPos, travelDir, isHeavyEntity ? 1.55f : 1.20f, out Building backingWall) &&
                    (allowCollision || closingSpeed >= 1.2f))
                {
                    ResolveWallPinCrush(vehicle, body, p, target, backingWall, travelDir, awayFromVeh,
                        Mathf.Max(closingSpeed, 0.6f), massVehKg, pawnMassKg, pawnArmor, vehBluntArmor,
                        isHeavyEntity, instigator, curTick, out float pReb, out Vector2 pNorm);
                    // Keep vehicle physically blocked while pinned entity survives against unbroken wall (no clipping through them!)
                    if (!target.Dead && (backingWall == null || !backingWall.Destroyed))
                    {
                        blockedByHeavy = true;
                        if (isHostile) blockedByHostile = true;
                        if (pReb > heavyReboundSpeed)
                        {
                            heavyReboundSpeed = pReb;
                            heavyReboundNormal = pNorm;
                        }
                    }
                    continue;
                }

                // ===== STAGE 2 / REGIME 1: PRONE / KNOCKED-DOWN / HEALTH-DOWNED / TINY LOW ENTITY -> MASS-SCALED CONTINUOUS CRUSH + ANTI-STANDUP =====
                if (isProneOrDowned || pawnHeight < 0.42f)
                {
                    // Only apply undercarriage overrun when actually underneath the vehicle's footprint (not merely near bumper!)
                    bool underFootprint = Mathf.Abs(localX) <= p.HalfWidth + 0.22f && Mathf.Abs(localZ) <= p.HalfLength + 0.22f;
                    if (!underFootprint)
                    {
                        continue;
                    }

                    // Strict friendly protection in Avoid Mode (!allowCollision): never crush downed/injured friendlies!
                    if (!allowCollision && isFriendly)
                    {
                        if (speed >= 0.20f)
                        {
                            TryPushPawnClearOfHull(vehicle.Map, target, pos, right, forward, p.HalfWidth, p.HalfLength, pawnRadius, sideDir, 0.25f, out _, body.PawnDamageScale, vehicle);
                            EnqueueKnockback(target, vehicle, sideDir, 1.3f, 6.5f, heavyLaunch: false);
                            body.EntityShoveCount++;
                        }
                        continue;
                    }

                    // Prevent pawn from ever standing up while pinned underneath the vehicle!
                    PinPronePawnUnderHull(target, instigator, curTick);

                    // Track/wheel lanes deal full crush; center hull belly cleanly straddles small/medium prone pawns
                    // (0 crush damage while pinned prone) and applies discounted belly scrape only to giant downed creatures.
                    float innerClearHalfW = VehicleEnvironmentPhysics.ComputeInnerBellyClearanceHalfWidth(p);
                    bool underTrackLane = Mathf.Abs(localX) >= innerClearHalfW;
                    if (!underTrackLane && bodySize <= 1.35f)
                    {
                        body.RecentHitThingTicks[target.thingIDNumber] = curTick + 8;
                        continue;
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
                            body.RecentHitThingTicks[target.thingIDNumber] = curTick + 12;
                            continue;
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
                    if (bodySize < 0.6f) crushDmg *= 0.85f;

                    float crushAp = ComputeBluntArmorPen(massVehTon, speed, scaleMult: 1.15f, isTracked: p.DriveType == VehicleDriveType.Tracked);
                    ApplyImpactDamage(target, crushDmg, crushAp, instigator, body.PawnDamageScale);
                    body.RecentHitThingTicks[target.thingIDNumber] = curTick + nextPulseExtraTicks;
                    body.EntityOverrunCount++;
                    body.TotalDamageDealt += crushDmg * body.PawnDamageScale;
                    if (speed >= 0.25f)
                    {
                        body.ForwardSpeed *= Mathf.Clamp(1f - massRatioToVeh * 0.35f, 0.84f, 0.99f);
                        VehiclePhysicsEngine.ApplyImpulse(vehicle, -travelDir, Mathf.Clamp(0.05f + massRatioToVeh * 0.25f, 0.05f, 0.20f));
                        VfxPrimitives.EmitImpactDustBurst(vehicle.Map, tPos3, travelDir, 1.05f, VfxPalette.DustSoil, puffCount: 2);
                    }
                    continue;
                }

                // Stationary vehicle doesn't initiate new standing/heavy kinetic strikes
                if (speed < 0.20f && !allowCollision)
                {
                    continue;
                }

                // ===== REGIME 2: HEAVY / GIANT STANDING ENTITY (Centipede, Diabolus, Thrumbo, Elephant) =====
                if (isHeavyEntity)
                {
                    if (!allowCollision && (isFriendly || (!isHostile && closingSpeed < 1.6f)))
                    {
                        blockedByProtected |= protectedTarget;
                        blockedByHeavy = true;
                        heavyReboundNormal = -awayFromVeh;
                        heavyReboundSpeed = isFriendly ? 0.10f : 0.25f;
                        continue;
                    }

                    // True 2-body momentum exchange for heavy mechanoids & giants (zero fixed knockback floor!):
                    // Heavy armored frames have high ground friction & bracing (a_fric ~ 22..40 c/s^2),
                    // so a full-speed MBT shoves a Centipede ~1.5..2.8 cells instead of punting it 12 cells across the map!
                    float heavyOffset = Mathf.Clamp(Mathf.Abs(localX) / Mathf.Max(0.5f, p.HalfWidth), 0f, 1f);
                    Vector2 shoveDir = isFlankContact
                        ? (sideDir * 0.88f + travelDir * 0.25f).normalized
                        : (travelDir + sideDir * (heavyOffset * 0.32f)).normalized;
                    float heavyFriction = 22f * Mathf.Clamp(bodySize / 2.5f, 0.85f, 1.85f);
                    ComputeMomentumExchange(massVehKg, pawnMassKg, closingSpeed, restitution: 0.26f, frictionDecel: heavyFriction,
                        out float mechPostSpd, out float totalMechDist, out float vehDv);
                    totalMechDist = Mathf.Min(totalMechDist, 3.6f);

                    // Rigid hull ejection with full pawnRadius clearance so giant Centipedes never overlap the front glacis!
                    bool ejected = TryPushPawnClearOfHull(vehicle.Map, target, pos, right, forward,
                        p.HalfWidth, p.HalfLength, pawnRadius, shoveDir, 0.20f, out Vector2 ejectedPos, body.PawnDamageScale, vehicle);
                    float movedDuringEject = Vector2.Distance(tPos, ejectedPos);
                    float remDist = Mathf.Max(0f, totalMechDist - movedDuringEject);

                    float pinMult = ejected ? 1.0f : 1.45f;
                    float mechDmg = Mathf.Clamp((18f + massVehTon * 4.5f + kineticE * 2.4f * massRatioToPawn * pinMult), 16f, 180f);
                    int stunTicks = Mathf.RoundToInt(Mathf.Clamp(22f + mechPostSpd * 10f, 20f, 130f));

                    float mechAp = ComputeBluntArmorPen(massVehTon, closingSpeed, scaleMult: 1.10f, isTracked: p.DriveType == VehicleDriveType.Tracked);
                    ApplyImpactDamage(target, mechDmg, mechAp, instigator, body.PawnDamageScale);
                    VehicleVfxAndAudio.PlayEntityImpactSound(vehicle, target, closingSpeed);
                    target.stances?.stunner?.StunFor(stunTicks, instigator, addBattleLog: false);
                    body.CollisionLoadBoost = Mathf.Max(body.CollisionLoadBoost, 0.68f);
                    body.ActivePushingTicks = Mathf.Max(body.ActivePushingTicks, 20);

                    if (ejected && remDist >= 0.35f)
                    {
                        Thing launchTarget = target.Dead ? (Thing)target.Corpse : target;
                        bool usedRagdoll = remDist >= 1.25f && TryLaunchThingViaRagdollPhysics(launchTarget, vehicle, shoveDir, remDist, mechDmg * 0.45f);
                        if (!usedRagdoll && !target.Dead)
                        {
                            EnqueueKnockback(target, vehicle, shoveDir, remDist, Mathf.Max(mechPostSpd, 3.5f), heavyLaunch: closingSpeed >= 3.2f);
                        }
                    }

                    float recoilMult = Mathf.Clamp(vehicle.PawnCollisionRecoilMultiplier, 0.02f, 0.5f);
                    float mechHardness = target.RaceProps?.IsMechanoid == true ? 1.25f : 0.72f;
                    float selfDmg = Mathf.Clamp(
                        kineticE * massRatioToVeh * mechHardness * 3.2f * (recoilMult / 0.1f) / (1f + vehBluntArmor * 1.4f),
                        0f,
                        45f);
                    if (selfDmg >= 1.5f && SmoothVehicleMod.Settings.enableRamDamage)
                    {
                        vehicle.TakeDamage(new DamageInfo(DamageDefOf.Blunt, selfDmg, 0.15f, -1f, target));
                        body.TotalSelfDamageTaken += selfDmg;
                    }

                    body.HeavyClashCount++;
                    body.TotalDamageDealt += mechDmg * body.PawnDamageScale;
                    // True momentum-conserving vehicle deceleration + ground-plowing impulse
                    if (ejected)
                    {
                        float nextMag = Mathf.Max(0.15f, Mathf.Abs(body.ForwardSpeed) - vehDv - (0.35f + massRatioToVeh * 1.4f));
                        body.ForwardSpeed = dirSign * nextMag;
                    }
                    else
                    {
                        body.ForwardSpeed *= 0.15f;
                    }
                    VehiclePhysicsEngine.ApplyImpulse(vehicle, -awayFromVeh, Mathf.Clamp(0.20f + massRatioToVeh * 0.9f, 0.18f, 0.58f));
                    VfxPrimitives.EmitImpactDustBurst(vehicle.Map, tPos3, awayFromVeh, 1.85f, VfxPalette.StoneDebris, puffCount: 4);

                    if (!ejected || (massVehKg < pawnMassKg * 2.2f && closingSpeed < 3.0f))
                    {
                        blockedByHeavy = true;
                        if (isHostile) blockedByHostile = true;
                        heavyReboundNormal = -awayFromVeh;
                        heavyReboundSpeed = Mathf.Clamp(closingSpeed * 0.28f, 0.40f, 1.4f);
                    }
                    continue;
                }

                // ===== STAGE 1 / REGIME 3: FRIENDLY AVOID SIDESTEP OR LOW-SPEED SHOVE / KNOCKDOWN =====
                // In Avoid Mode (!allowCollision), ALWAYS gently push/sidestep friendly pawns with ZERO damage!
                // Friendly collision damage ONLY occurs when the player explicitly enables Collision Mode (Ctrl / toggle).
                if (!allowCollision && isFriendly)
                {
                    Vector2 shoveDir = HasClearSidestepCell(vehicle.Map, tPos, sideDir)
                        ? (sideDir * 0.90f + travelDir * 0.10f).normalized
                        : (HasClearSidestepCell(vehicle.Map, tPos, -sideDir)
                            ? (-sideDir * 0.90f + travelDir * 0.10f).normalized
                            : awayFromVeh);
                    bool cleared = TryPushPawnClearOfHull(vehicle.Map, target, pos, right, forward, p.HalfWidth, p.HalfLength, pawnRadius, shoveDir, 0.35f, out _, body.PawnDamageScale, vehicle);
                    if (cleared)
                    {
                        float shoveDist = Mathf.Clamp(1.3f + speed * 0.20f, 1.2f, 2.4f);
                        EnqueueKnockback(target, vehicle, shoveDir, shoveDist, Mathf.Clamp(speed * 1.3f + 5.0f, 7.5f, 14f), heavyLaunch: false);
                        body.EntityShoveCount++;
                        body.ForwardSpeed *= 0.92f;
                    }
                    else
                    {
                        blockedByProtected |= protectedTarget;
                        blockedByHeavy = true;
                        heavyReboundNormal = -travelDir;
                        heavyReboundSpeed = 0.08f;
                    }
                    continue;
                }

                if (closingSpeed < 2.8f)
                {
                    bool canSidestep = mobility >= 0.62f && closingSpeed < (2.0f + mobility * 1.0f);
                    if (canSidestep && HasClearSidestepCell(vehicle.Map, tPos, sideDir))
                    {
                        Vector2 shoveDir = (sideDir * 0.85f + travelDir * 0.15f).normalized;
                        TryPushPawnClearOfHull(vehicle.Map, target, pos, right, forward, p.HalfWidth, p.HalfLength, pawnRadius, shoveDir, 0.25f, out _, body.PawnDamageScale, vehicle);
                        float shoveDist = Mathf.Clamp(1.25f + closingSpeed * 0.35f, 1.1f, 2.2f);
                        EnqueueKnockback(target, vehicle, shoveDir, shoveDist, Mathf.Max(speed * 1.4f + 4.0f, 6.8f), heavyLaunch: false);

                        if (!isFriendly || allowCollision)
                        {
                            float bruise = Mathf.Clamp(2.5f + closingSpeed * 2.5f * massRatioToPawn, 2f, 10f);
                            ApplyImpactDamage(target, bruise, 0.1f, instigator, body.PawnDamageScale);
                            target.stances?.stunner?.StunFor(18, instigator, addBattleLog: false);
                            body.TotalDamageDealt += bruise * body.PawnDamageScale;
                        }
                        body.EntityShoveCount++;
                        body.ForwardSpeed *= 0.96f;
                    }
                    else
                    {
                        // Sluggish / crippled / cornered -> Stage 1 Knockdown right in front of the hull!
                        float bumpDmg = Mathf.Clamp((8f + massVehTon * (2.0f + closingSpeed * 2.0f)) / (1f + pawnArmor * 0.55f), 8f, 30f);
                        bool ejected = TryPushPawnClearOfHull(vehicle.Map, target, pos, right, forward,
                            p.HalfWidth, p.HalfLength, pawnRadius, travelDir, 0.15f, out _, body.PawnDamageScale, vehicle);
                        if (!ejected) bumpDmg *= 1.6f; // Wall-pin crush!

                        ApplyImpactDamage(target, bumpDmg, 0.24f, instigator, body.PawnDamageScale);
                        ApplyKnockdownState(target, instigator, curTick, 95);
                        if (ejected && !target.Dead)
                        {
                            EnqueueKnockback(target, vehicle, (travelDir * 0.78f + sideDir * 0.22f).normalized, 0.9f, Mathf.Max(speed + 4.5f, 6.5f), heavyLaunch: false);
                        }

                        body.EntityKnockdownCount++;
                        body.TotalDamageDealt += bumpDmg * body.PawnDamageScale;
                        body.ForwardSpeed *= Mathf.Clamp(1f - massRatioToVeh * 0.45f, 0.86f, 0.98f);
                        VehiclePhysicsEngine.ApplyImpulse(vehicle, -travelDir, 0.08f);
                        VfxPrimitives.EmitImpactDustBurst(vehicle.Map, tPos3, travelDir, 0.95f, VfxPalette.DustSoil, puffCount: 2);
                    }
                    continue;
                }

                // ===== STAGE 1 / REGIME 4: NORMAL STANDING ENTITY AT MEDIUM/HIGH SPEED -> KNOCKDOWN->OVERRUN OR MOMENTUM LAUNCH =====
                bool deadCenterHit = Mathf.Abs(localX) < p.HalfWidth * 0.58f;
                if (deadCenterHit)
                {
                    // Stage 1 (Dead-Center Impact): True momentum knock-forward onto the ground ahead of tracks
                    // (higher tumble drag = 21 c/s^2 -> ~0.3..2.0c purely from speed & mass ratio, zero fixed floor!)
                    ComputeMomentumExchange(massVehKg, pawnMassKg, closingSpeed, restitution: 0.16f, frictionDecel: 21f * Mathf.Clamp(bodySize, 0.7f, 1.8f),
                        out float kdSpd, out float totalKdDist, out float vehDv);
                    totalKdDist = Mathf.Min(totalKdDist, 2.4f);

                    float bumperDmg = Mathf.Clamp(12f + kineticE * 0.48f * massRatioToPawn, 12f, 44f);
                    int kdTicks = Mathf.RoundToInt(Mathf.Clamp(95f + closingSpeed * 14f, 95f, 180f));

                    bool ejected = TryPushPawnClearOfHull(vehicle.Map, target, pos, right, forward,
                        p.HalfWidth, p.HalfLength, pawnRadius, travelDir, 0.15f, out Vector2 ejectedPos, body.PawnDamageScale, vehicle);
                    float movedDuringEject = Vector2.Distance(tPos, ejectedPos);
                    float remDist = Mathf.Max(0f, totalKdDist - movedDuringEject);
                    if (!ejected)
                    {
                        bumperDmg = Mathf.Clamp(bumperDmg * 1.45f, 20f, 56f);
                    }

                    float bumpAp = ComputeBluntArmorPen(massVehTon, closingSpeed, scaleMult: 0.85f, isTracked: p.DriveType == VehicleDriveType.Tracked);
                    ApplyImpactDamage(target, bumperDmg, bumpAp, instigator, body.PawnDamageScale);
                    VehicleVfxAndAudio.PlayEntityImpactSound(vehicle, target, closingSpeed);
                    ApplyKnockdownState(target, instigator, curTick, kdTicks);
                    if (ejected && remDist >= 0.30f)
                    {
                        Thing launchTarget = target.Dead ? (Thing)target.Corpse : target;
                        bool usedRagdoll = ragdollAvailable && remDist >= 1.15f &&
                            TryLaunchThingViaRagdollPhysics(launchTarget, vehicle, travelDir, remDist, bumperDmg * 0.6f);
                        if (!usedRagdoll && !target.Dead)
                        {
                            EnqueueKnockback(target, vehicle, travelDir, remDist, Mathf.Max(kdSpd, 3.2f), heavyLaunch: false);
                        }
                    }

                    body.EntityKnockdownCount++;
                    body.TotalDamageDealt += bumperDmg * body.PawnDamageScale;
                    body.ForwardSpeed = dirSign * Mathf.Max(0f, Mathf.Abs(body.ForwardSpeed) - vehDv);
                    VehiclePhysicsEngine.ApplyImpulse(vehicle, -travelDir, 0.11f);
                }
                else
                {
                    // High-speed bumper corner launch (撞飞):
                    // Pure 2-body momentum transfer (e = 0.22, human tumble friction a = 14.5 * bodySize c/s^2, zero fixed minimum!):
                    //   v=3 c/s -> ~0.45c | v=6 c/s -> ~1.8c | v=9 c/s -> ~4.1c | v=11 c/s -> ~5.5c (capped 6.0c)
                    float cornerOffset = Mathf.Clamp(Mathf.Abs(localX) / Mathf.Max(0.45f, p.HalfWidth), 0f, 1f);
                    Vector2 launchDir = (travelDir + sideDir * (cornerOffset * 0.34f)).normalized;
                    float humanFriction = 14.5f * Mathf.Clamp(bodySize, 0.65f, 2.0f);
                    ComputeMomentumExchange(massVehKg, pawnMassKg, closingSpeed, restitution: 0.22f, frictionDecel: humanFriction,
                        out float launchSpd, out float totalLaunchDist, out float vehDv);
                    totalLaunchDist = Mathf.Min(totalLaunchDist, 5.8f);

                    bool ejected = TryPushPawnClearOfHull(vehicle.Map, target, pos, right, forward,
                        p.HalfWidth, p.HalfLength, pawnRadius, launchDir, 0.20f, out Vector2 ejectedPos, body.PawnDamageScale, vehicle);
                    float movedDuringEject = Vector2.Distance(tPos, ejectedPos);
                    float remDist = Mathf.Max(0f, totalLaunchDist - movedDuringEject);

                    float impactDmg = Mathf.Clamp(16f + kineticE * 1.15f * massRatioToPawn, 18f, 92f);
                    if (!ejected) impactDmg = Mathf.Clamp(impactDmg * 1.45f, 28f, 115f);
                    int kdTicks = Mathf.RoundToInt(Mathf.Clamp(95f + closingSpeed * 16f, 95f, 195f));

                    float launchAp = ComputeBluntArmorPen(massVehTon, closingSpeed, scaleMult: 0.95f, isTracked: p.DriveType == VehicleDriveType.Tracked);
                    ApplyImpactDamage(target, impactDmg, launchAp, instigator, body.PawnDamageScale);
                    VehicleVfxAndAudio.PlayEntityImpactSound(vehicle, target, closingSpeed);
                    ApplyKnockdownState(target, instigator, curTick, kdTicks);

                    if (ejected && remDist >= 0.35f)
                    {
                        Thing launchTarget = target.Dead ? (Thing)target.Corpse : target;
                        bool usedRagdoll = remDist >= 1.15f && TryLaunchThingViaRagdollPhysics(launchTarget, vehicle, launchDir, remDist, Mathf.Clamp(closingSpeed * 4.2f, 12f, 44f));
                        if (!usedRagdoll && !target.Dead)
                        {
                            EnqueueKnockback(target, vehicle, launchDir, remDist, Mathf.Max(launchSpd, 4.0f), heavyLaunch: true);
                        }
                    }

                    body.EntityLaunchCount++;
                    body.TotalDamageDealt += impactDmg * body.PawnDamageScale;
                    body.ForwardSpeed = dirSign * Mathf.Max(0f, Mathf.Abs(body.ForwardSpeed) - vehDv);
                    VehiclePhysicsEngine.ApplyImpulse(vehicle, -travelDir, Mathf.Clamp(0.09f + closingSpeed * 0.015f, 0.09f, 0.24f));
                }

                VfxPrimitives.EmitImpactDustBurst(vehicle.Map, tPos3, travelDir, 1.35f, VfxPalette.DustSoil, puffCount: 3);
            }

            return blockedByHeavy;
        }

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

            Vector2 otherPos = otherBody != null
                ? otherBody.Pos
                : new Vector2(other.DrawPos.x, other.DrawPos.z);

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

                if (SmoothVehicleMod.Settings.enableRamDamage)
                {
                    VehicleCollisionPhysics.ApplyVehicleStructuralShock(other, self, dmgToOther, otherArmor, 1.15f, 1.15f, effectiveRelSpeed);
                    VehicleCollisionPhysics.ApplyVehicleStructuralShock(self, other, dmgToSelf, selfArmor, 1.15f, 1.15f, effectiveRelSpeed);
                    float v2vImpulse = (selfMassTon * impulseDvSelf) * 2.0f + dmgToSelf * 1.1f;
                    VehicleCollisionPhysics.TriggerImpactCameraShake(self, v2vImpulse, dmgToSelf, isSustainedPush: false);
                    VehicleCollisionPhysics.ApplyCrewImpactShock(other, impulseDvOther, dmgToOther, self);
                    VehicleCollisionPhysics.ApplyCrewImpactShock(self, impulseDvSelf, dmgToSelf, other);
                }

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
                selfBody.TotalDamageDealt += dmgToOther;
                selfBody.TotalSelfDamageTaken += dmgToSelf;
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
                        thirdVeh != self && thirdVeh != other && chainDepth < 2 && !ProtectFriendly(other, thirdVeh) && !ProtectFriendly(self, thirdVeh))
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
                        if (!wallRes.CanPassThrough && wallRes.VehicleSelfDamage >= 1.5f && SmoothVehicleMod.Settings.enableRamDamage)
                        {
                            float pusherRecoil = wallRes.VehicleSelfDamage * 0.42f;
                            VehicleCollisionPhysics.ApplyVehicleStructuralShock(self, other, pusherRecoil, selfArmor, 1.25f, 1.35f, shoveSpeed);
                            selfBody.TotalSelfDamageTaken += pusherRecoil;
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

        private static bool HasClearSidestepCell(Map map, Vector2 pos, Vector2 sideDir)
        {
            Vector2 probe = pos + sideDir * 1.35f;
            IntVec3 c = new IntVec3(Mathf.FloorToInt(probe.x), 0, Mathf.FloorToInt(probe.y));
            return !IsImpassableCell(map, c);
        }

        private static float EstimatePawnMassKg(Pawn pawn, float bodySize)
        {
            try
            {
                float m = pawn.GetStatValue(StatDefOf.Mass);
                if (m > 2f && !float.IsNaN(m))
                {
                    if (pawn.RaceProps?.IsMechanoid == true)
                    {
                        return Mathf.Max(m, bodySize * 110f);
                    }
                    return m;
                }
            }
            catch { }
            return bodySize * (pawn.RaceProps?.IsMechanoid == true ? 110f : 65f);
        }

        private static float ComputePawnMobility(Pawn pawn)
        {
            if (pawn == null || pawn.Downed || pawn.Dead) return 0f;
            if (pawn.stances?.stunner?.Stunned == true) return 0f;

            float movingCap = pawn.health?.capacities?.GetLevel(PawnCapacityDefOf.Moving) ?? 1f;
            if (movingCap <= 0.05f) return 0f;

            float moveSpeed = 4.6f;
            try
            {
                moveSpeed = pawn.GetStatValue(StatDefOf.MoveSpeed);
            }
            catch { }

            return Mathf.Clamp(movingCap * (moveSpeed / 4.6f), 0f, 1.6f);
        }

        private static float GetBluntArmor(Thing t)
        {
            try
            {
                return Mathf.Max(0f, t.GetStatValue(StatDefOf.ArmorRating_Blunt));
            }
            catch
            {
                return 0f;
            }
        }

        private static Thing GetDriverOrVehicle(VehiclePawn vehicle)
        {
            if (vehicle == null) return null;
            var handlers = vehicle.handlers;
            if (handlers != null)
            {
                for (int i = 0; i < handlers.Count; i++)
                {
                    var h = handlers[i];
                    if (h?.role != null && (h.role.HandlingTypes & HandlingType.Movement) != 0 &&
                        h.thingOwner != null && h.thingOwner.Count > 0)
                    {
                        return h.thingOwner.InnerListForReading[0];
                    }
                }
            }
            return vehicle;
        }

        private static void CollectPawnsInObb(
            Map map,
            VehiclePawn self,
            Vector2 center,
            float headingDeg,
            float halfW,
            float halfL,
            List<Pawn> outPawns)
        {
            outPawns.Clear();
            VehicleOBBCollision.ComputeObbAxes(headingDeg, out Vector2 right, out Vector2 forward);
            // Broad-phase OBB search expanded by max pawn radius (1.10c) so giant mechanoids are detected right at bumper edge;
            // exact per-pawn (halfW + pawnRadius, halfL + pawnRadius) check runs inside StepEntityCollisions!
            float testW = halfW + 1.15f;
            float testL = halfL + 1.20f;
            float extX = Mathf.Abs(right.x) * testW + Mathf.Abs(forward.x) * testL;
            float extZ = Mathf.Abs(right.y) * testW + Mathf.Abs(forward.y) * testL;

            int minX = Mathf.Max(0, Mathf.FloorToInt(center.x - extX));
            int maxX = Mathf.Min(map.Size.x - 1, Mathf.FloorToInt(center.x + extX));
            int minZ = Mathf.Max(0, Mathf.FloorToInt(center.y - extZ));
            int maxZ = Mathf.Min(map.Size.z - 1, Mathf.FloorToInt(center.y + extZ));

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    Vector2 d = new Vector2(x + 0.5f, z + 0.5f) - center;
                    if (Mathf.Abs(Vector2.Dot(d, right)) > testW || Mathf.Abs(Vector2.Dot(d, forward)) > testL)
                    {
                        continue;
                    }
                    IntVec3 cell = new IntVec3(x, 0, z);
                    List<Thing> things = map.thingGrid.ThingsListAtFast(cell);
                    for (int i = 0; i < things.Count; i++)
                    {
                        if (things[i] is Pawn p && p != self && !p.Destroyed && p.Spawned && !p.Flying && !outPawns.Contains(p))
                        {
                            outPawns.Add(p);
                        }
                    }
                }
            }
        }
    }
}
