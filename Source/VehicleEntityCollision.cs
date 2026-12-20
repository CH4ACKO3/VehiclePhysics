using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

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
    internal static partial class VehicleEntityCollision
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
                    prefix: new HarmonyMethod(typeof(VehicleEntityCollision), nameof(SpawnPawnNearVehicle_Prefix)),
                    postfix: new HarmonyMethod(typeof(CrewDraftState), nameof(CrewDraftState.RestoreDraftAfterExit)));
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
            float wallSlamBaseDamage, float damageScale)
        {
            if (!ragdollAvailable || thing == null || !thing.Spawned || thing.Destroyed || thing is VehiclePawn)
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

        private static bool ProtectVehicle(VehiclePawn vehicle, Pawn target)
        {
            return vehicle == null || target == null || !target.HostileTo(vehicle);
        }

        private static void ScaleFallbackDamage(Pawn pawn, VehiclePawn vehicle, ref (float pawnDamage, float vehicleDamage) __result)
        {
            if (VehiclePhysicsEngine.Enabled &&
                VehiclePhysicsEngine.SupportsPhysics(vehicle))
            {
                CollisionDamage damage = VehiclePhysicsEngine.GetBody(vehicle).Damage;
                __result.pawnDamage *= pawn is VehiclePawn other
                    ? (ProtectVehicle(vehicle, other) ? 0f : VehiclePhysicsEngine.GetBody(other).Damage.hull)
                    : damage.PawnScale(vehicle, pawn);
                __result.vehicleDamage *= damage.hull;
            }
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
