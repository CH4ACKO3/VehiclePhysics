using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal sealed class HullHeadingState
    {
        public bool Initialized;
        public bool HoverChecked;
        public ThingComp HoverComp;
        public bool AerialChecked;
        public ThingComp AerialComp;

        public Vector3 LastPos;
        public float TargetHeading;
        public float VisualHeading;
        public float HeadingVelocity;
        public int LastUpdatedFrame = -1;
        public int LastUpdatedTick = -1;
        public int InterpolationTick = -1;
        public float RemainingFraction;
        public Vector2 DrawOffset;

        // Immutable per-frame snapshot read lock-free by ParallelPreRender worker threads
        public HullRenderMode ActiveMode = HullRenderMode.Fixed;
        public DirectionalSpritePack Pack;
        public Material[] PackMaterials;
        public Mesh PackMesh;
        public int SelectedIndex = -1;
        public float SelectedTexAngle;
        public float ResidualRotation;
        public float VisualHeadingSnapshot;
        public bool SouthDeck;
    }

    /// <summary>
    /// Smooth continuous 360-degree heading engine for VehiclePawn.
    /// Runs once per frame on the main thread before ParallelPreRender
    /// so all worker-thread renderers read lock-free immutable snapshots.
    /// </summary>
    internal static class VehicleHeadingEngine
    {
        private static readonly ConditionalWeakTable<VehiclePawn, HullHeadingState> States = new();
        private static readonly float[] CardinalAngles = { 0f, 90f, 180f, 270f };
        private static readonly AccessTools.FieldRef<TickManager, float> TickRemainder =
            AccessTools.FieldRefAccess<TickManager, float>("realTimeToTickThrough");

        private static Func<Pawn, bool> vtolAirborne;
        private static Type aerialType;
        private static Func<ThingComp, bool> aerialFlying;
        private static Type hoverCompType;
        private static Func<object, bool> hoverIsAirborneGetter;
        private static bool hoverLookupDone;

        public static void InitOptionalIntegrations()
        {
            if (hoverLookupDone) return;
            hoverLookupDone = true;
            // VTOL runs its own flight state machine without setting Pawn.Flying.
            var vtol = AccessTools.TypeByName("VTOLVehicle.VtolVehiclePawn");
            var airborne = vtol?.GetProperty("IsAirborne", BindingFlags.Instance | BindingFlags.Public)?.GetMethod;
            if (airborne?.ReturnType == typeof(bool) && airborne.GetParameters().Length == 0)
            {
                var pawn = Expression.Parameter(typeof(Pawn));
                vtolAirborne = Expression.Lambda<Func<Pawn, bool>>(
                    Expression.AndAlso(Expression.TypeIs(pawn, vtol),
                        Expression.Call(Expression.Convert(pawn, vtol), airborne)), pawn).Compile();
            }

            aerialType = AccessTools.TypeByName("AerialFramework.CompAerialState");
            var flying = aerialType?.GetProperty("IsFlying", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
            if (flying?.ReturnType == typeof(bool) && flying.GetParameters().Length == 0)
            {
                var comp = Expression.Parameter(typeof(ThingComp));
                aerialFlying = Expression.Lambda<Func<ThingComp, bool>>(
                    Expression.Call(Expression.Convert(comp, aerialType), flying), comp).Compile();
            }

            hoverCompType = AccessTools.TypeByName("VehicleRaid.CompVehicleHover");
            if (hoverCompType != null)
            {
                PropertyInfo prop = AccessTools.Property(hoverCompType, "IsAirborne");
                MethodInfo getter = prop?.GetGetMethod(true);
                if (getter != null)
                {
                    try
                    {
                        ParameterExpression objParam = Expression.Parameter(typeof(object), "obj");
                        hoverIsAirborneGetter = Expression.Lambda<Func<object, bool>>(
                            Expression.Call(Expression.Convert(objParam, hoverCompType), getter),
                            objParam).Compile();
                    }
                    catch
                    {
                        hoverIsAirborneGetter = obj => (bool)getter.Invoke(obj, null);
                    }
                }
            }
        }

        private static Func<VehiclePawn, Rot8, Vector3> mapOffset;

        internal static void PatchVehicleMapAngle(Harmony harmony)
        {
            var utility = AccessTools.TypeByName("VehicleMapFramework.VehicleMapUtility");
            if (utility == null) return;
            var angle = AccessTools.Method(utility, "get_FullAngle", new[] { typeof(VehiclePawn) });
            if (angle?.ReturnType != typeof(float) || !angle.IsStatic) return;
            harmony.Patch(angle, postfix: new HarmonyMethod(typeof(VehicleHeadingEngine), nameof(AlignVehicleMap)));

            var carrier = AccessTools.TypeByName("VehicleMapFramework.VehiclePawnWithMap");
            if (carrier == null) return;
            var offset = AccessTools.Method(utility, "OffsetFor", new[] { carrier });
            var directional = AccessTools.Method(utility, "OffsetFor", new[] { carrier, typeof(Rot8) });
            if (offset?.ReturnType != typeof(Vector3) || directional?.ReturnType != typeof(Vector3) ||
                !offset.IsStatic || !directional.IsStatic) return;
            var pawn = Expression.Parameter(typeof(VehiclePawn));
            var rot = Expression.Parameter(typeof(Rot8));
            mapOffset = Expression.Lambda<Func<VehiclePawn, Rot8, Vector3>>(
                Expression.Call(directional, Expression.Convert(pawn, carrier), rot), pawn, rot).Compile();
            harmony.Patch(offset, prefix: new HarmonyMethod(typeof(VehicleHeadingEngine), nameof(AlignMapOffset)));
        }

        // VMF's directional offsets belong to the source sprite, not the nearest logical Rot8.
        private static bool AlignMapOffset(VehiclePawn __0, ref Vector3 __result)
        {
            if (!__0.Spawned || !States.TryGetValue(__0, out var state) || !state.Initialized ||
                !TryMapHeading(__0, state, out float heading)) return true;
            Rot8 source = state.ActiveMode == HullRenderMode.NearestRotate
                ? new Rot8(Mathf.Clamp(state.SelectedIndex, 0, 3))
                : state.SouthDeck ? Rot8.South : Rot8.North;
            __result = mapOffset(__0, source).RotatedBy(heading + __0.Transform.rotation - source.AsAngle);
            return false;
        }

        private static void AlignVehicleMap(VehiclePawn __0, ref float __result)
        {
            if (!__0.Spawned) return;
            States.TryGetValue(__0, out var state);
            if (TryMapHeading(__0, state, out float heading))
                __result = ClampAngle360(__result + (heading - __0.FullRotation.AsAngle));
        }

        private static bool TryMapHeading(VehiclePawn vehicle, HullHeadingState state, out float heading)
        {
            bool ready = state?.Initialized == true;
            heading = 0f;
            if (ready && state.ActiveMode == HullRenderMode.Fixed) return false;

            // Several simulation ticks can run between render snapshots.
            if (UnityData.IsInMainThread && VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out _, out heading, out _))
                return ready || ResolveRenderMode(vehicle, out _) != HullRenderMode.Fixed;
            if (!ready || vehicle.Map != Find.CurrentMap) return false;
            heading = state.VisualHeadingSnapshot;
            return true;
        }

        public static HullHeadingState GetState(VehiclePawn vehicle)
        {
            return States.GetOrCreateValue(vehicle);
        }

        internal static bool InExternalFlight(Pawn pawn)
        {
            if (vtolAirborne?.Invoke(pawn) == true) return true;
            if (aerialFlying == null || pawn is not VehiclePawn vehicle) return false;
            var state = GetState(vehicle);
            if (!Volatile.Read(ref state.AerialChecked))
            {
                state.AerialComp = vehicle.GetComp(aerialType);
                Volatile.Write(ref state.AerialChecked, true);
            }
            return state.AerialComp != null && aerialFlying(state.AerialComp);
        }

        internal static bool IsFlying(Pawn pawn) => pawn.Flying || InExternalFlight(pawn);

        internal static bool UsesExternalPose(VehiclePawn vehicle) =>
            InExternalFlight(vehicle) || DrivingCompatibility.FpsOwns(vehicle) || IsAirborneHover(vehicle);

        public static bool IsAirborneHover(VehiclePawn vehicle)
        {
            if (vehicle == null || hoverCompType == null || hoverIsAirborneGetter == null)
            {
                return false;
            }
            HullHeadingState state = GetState(vehicle);
            if (!Volatile.Read(ref state.HoverChecked))
            {
                ThingComp found = null;
                List<ThingComp> comps = vehicle.AllComps;
                if (comps != null)
                {
                    for (int i = 0; i < comps.Count; i++)
                    {
                        ThingComp c = comps[i];
                        if (c != null && hoverCompType.IsInstanceOfType(c))
                        {
                            found = c;
                            break;
                        }
                    }
                }
                state.HoverComp = found;
                Volatile.Write(ref state.HoverChecked, true);
            }
            return state.HoverComp != null && hoverIsAirborneGetter(state.HoverComp);
        }

        internal static bool CanConfigureHull(VehicleDef def)
        {
            if (def == null || VehicleStatConverter.IsAircraft(def) || def.graphicData?.drawRotated == false ||
                VehicleStatConverter.NativeDriveType(def) == VehicleDriveType.Unsupported) return false;
            var ext = def.GetModExtension<SmoothVehicleExtension>();
            return ext?.disableSmoothHull != true && (ext?.renderMode != null || def.properties.diagonalRotation);
        }

        public static HullRenderMode ResolveRenderMode(VehiclePawn vehicle, out DirectionalSpritePack pack)
        {
            pack = null;
            if (vehicle == null || UsesExternalPose(vehicle) || !CanConfigureHull(vehicle.VehicleDef))
                return HullRenderMode.Fixed;

            HullRenderMode desired = SmoothVehicleMod.Settings.HullMode(vehicle.VehicleDef);
            if (desired == HullRenderMode.Fixed)
            {
                return HullRenderMode.Fixed;
            }

            if (desired == HullRenderMode.DirectionalPack)
            {
                pack = DirectionalSpriteRegistry.GetOrResolvePack(vehicle.VehicleDef);
                if (pack != null)
                {
                    return HullRenderMode.DirectionalPack;
                }
                desired = SmoothVehicleMod.Settings.fallbackRenderMode;
            }

            if (desired == HullRenderMode.RealtimeAffine25D && vehicle.VehicleDef.type != VehicleType.Land &&
                vehicle.VehicleDef.GetModExtension<SmoothVehicleExtension>()?.renderMode == null)
                return HullRenderMode.TopDown360;

            return desired;
        }

        // VF passes this draw location to the hull, turrets, overlays and riders together.
        // Leave DrawPos untouched: VF also uses it for shot origins during simulation.
        internal static void PrepareDraw(VehiclePawn __instance, DrawPhase phase, ref Vector3 drawLoc)
        {
            if (MultiplayerOrders.Networked || !__instance.Spawned) return;
            if (phase == DrawPhase.EnsureInitialized || (phase == DrawPhase.Draw && DebugViewSettings.singleThreadedDrawing))
                StepVehicleMainThread(__instance);
            var offset = GetState(__instance).DrawOffset;
            drawLoc.x += offset.x;
            drawLoc.z += offset.y;
            if (phase == DrawPhase.Draw) DirectDriving.FollowDrawPosition(__instance, drawLoc);
        }

        public static void StepVehicleMainThread(VehiclePawn vehicle, float? resumeYaw = null)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Destroyed)
            {
                return;
            }

            HullHeadingState state = GetState(vehicle);
            int frame = RealTime.frameCount;
            if (state.LastUpdatedFrame == frame && !resumeYaw.HasValue)
            {
                return;
            }
            state.LastUpdatedFrame = frame;
            state.DrawOffset = Vector2.zero;

            // TickManager runs until the time balance is non-positive. Its deficit
            // is the fraction of the most recent tick still ahead of render time.
            float yawOffset = 0f;
            var ticks = Find.TickManager;
            bool hasPose = VehiclePhysicsEngine.TryGetContinuousBody(vehicle, out var body);
            if (hasPose && !MultiplayerOrders.Networked && ticks != null &&
                body.LastTickSimulated == ticks.TicksGame && vehicle.stances?.stunner?.Stunned != true)
            {
                // Freeze the displayed pose on pause. A speed change must not rewind the same tick.
                bool sameTick = state.InterpolationTick == ticks.TicksGame;
                float back = ticks.Paused
                    ? (sameTick ? state.RemainingFraction : 0f)
                    : Mathf.Clamp(-TickRemainder(ticks) * 60f * ticks.TickRateMultiplier, 0f,
                        sameTick ? state.RemainingFraction : 1f);
                state.InterpolationTick = ticks.TicksGame;
                state.RemainingFraction = back;
                // VF can cache its base position before the last physics step of this frame.
                Vector3 cached = vehicle.DrawTracker.tweener.TweenedPos;
                state.DrawOffset = Vector2.Lerp(body.Pos, body.PrevPos, back) + body.SuspensionOffset
                    - new Vector2(cached.x, cached.z);
                yawOffset = Mathf.DeltaAngle(body.HeadingDeg, body.PrevHeadingDeg) * back;
            }

            HullRenderMode mode = ResolveRenderMode(vehicle, out DirectionalSpritePack pack);
            state.ActiveMode = mode;
            state.Pack = pack;

            if (mode == HullRenderMode.Fixed)
            {
                state.Initialized = true;
                state.VisualHeading = vehicle.FullRotation.AsAngle;
                state.VisualHeadingSnapshot = state.VisualHeading;
                state.ResidualRotation = 0f;
                if (!MultiplayerOrders.Networked) Bootstrap.SyncTurretsToContinuousHullMainThread(vehicle);
                return;
            }

            state.SouthDeck = false;
            if (mode == HullRenderMode.RealtimeAffine25D)
            {
                state.SouthDeck = SmoothHullRenderer.EnsureRealtimeAffineGeometryMainThread(vehicle, buildContours: true)?.UseSouthTopDeck == true;
            }
            else
            {
                if (mode == HullRenderMode.DirectionalPack && pack != null)
                {
                    state.PackMaterials = DirectionalSpriteRegistry.EnsureVehicleMaterialsMainThread(vehicle, pack, out state.PackMesh);
                    if (state.PackMaterials == null)
                    {
                        mode = SmoothVehicleMod.Settings.fallbackRenderMode;
                        state.ActiveMode = mode;
                    }
                }
            }

            if (hasPose)
            {
                state.Initialized = true;
                state.LastPos = new Vector3(body.Pos.x, 0f, body.Pos.y);
                float physHeading = body.HeadingDeg;
                state.TargetHeading = physHeading;
                state.VisualHeading = DrivePreview.Vehicle == vehicle && MultiplayerOrders.LocalInput
                    ? ClampAngle360(physHeading + DrivePreview.YawOffset) : physHeading;
                state.HeadingVelocity = 0f;
                state.LastUpdatedTick = Find.TickManager?.TicksGame ?? 0;
                PublishSnapshot(state, mode, pack, yawOffset);
                if (!MultiplayerOrders.Networked) Bootstrap.SyncTurretsToContinuousHullMainThread(vehicle);
                return;
            }

            // Use rotation-invariant center (Position -> nextCell) so 4x8 hull TrueCenter shifts on Rot4 changes
            // NEVER inject fake sideways velocity jumps into the heading controller!
            Vector3 curPos = ComputeRotationInvariantPos(vehicle);
            float logicAngle = vehicle.FullRotation.AsAngle;
            int curTick = Find.TickManager?.TicksGame ?? 0;

            if (!state.Initialized || resumeYaw.HasValue)
            {
                state.Initialized = true;
                state.LastPos = curPos;
                state.VisualHeading = state.TargetHeading = resumeYaw ?? logicAngle;
                state.HeadingVelocity = 0f;
                state.LastUpdatedTick = curTick;
                PublishSnapshot(state, mode, pack);
                return;
            }

            // Use game-tick delta when locked-step / fast, otherwise smooth real-time scaled by TickRateMultiplier
            int tickDelta = curTick - state.LastUpdatedTick;
            state.LastUpdatedTick = curTick;
            float dtGame = tickDelta > 0
                ? Mathf.Min(tickDelta / 60f, 0.25f)
                : Mathf.Min(RealTime.deltaTime * (Find.TickManager?.TickRateMultiplier ?? 1f), 0.1f);

            bool moving = vehicle.vehiclePather != null && vehicle.vehiclePather.Moving;
            SmoothVehicleExtension ext = vehicle.VehicleDef.GetModExtension<SmoothVehicleExtension>();
            bool keepOnStop = ext?.keepHeadingOnStop ?? SmoothVehicleMod.Settings.keepHeadingOnStop;
            state.LastPos = curPos;

            if (moving)
            {
                // Multi-node weighted path lookahead (cells 1..4 ahead) filters out RimWorld's 45/90 deg grid staircase
                Vector3 lookaheadDir = ComputeSmoothLookaheadDirection(vehicle, curPos);
                if (lookaheadDir.sqrMagnitude > 0.001f)
                {
                    float travelAngle = Mathf.Atan2(lookaheadDir.x, lookaheadDir.z) * Mathf.Rad2Deg;
                    if (vehicle.Reverse)
                    {
                        travelAngle += 180f;
                    }
                    state.TargetHeading = ClampAngle360(travelAngle);
                }
            }
            else if (!keepOnStop)
            {
                state.TargetHeading = logicAngle;
            }
            else
            {
                // Stationary with keepHeadingOnStop: only follow explicit stationary hull turns (e.g. pivotGun)
                if (Mathf.Abs(Mathf.DeltaAngle(state.TargetHeading, logicAngle)) > 85f)
                {
                    state.TargetHeading = logicAngle;
                }
            }

            if (dtGame > 0.00001f)
            {
                float turnRate = ext != null && ext.turnRateDegPerSec > 0f
                    ? ext.turnRateDegPerSec
                    : SmoothVehicleMod.Settings.baseTurnRateDegPerSec;
                // 2nd-order critically damped angular spring: continuous angular velocity, zero back-and-forth snap!
                float smoothTime = Mathf.Clamp(30f / Mathf.Max(turnRate, 40f), 0.14f, 0.45f);
                float nextHeading = Mathf.SmoothDampAngle(
                    state.VisualHeading,
                    state.TargetHeading,
                    ref state.HeadingVelocity,
                    smoothTime,
                    turnRate,
                    dtGame);
                state.VisualHeading = ClampAngle360(nextHeading);
            }

            PublishSnapshot(state, mode, pack);
            if (!MultiplayerOrders.Networked) Bootstrap.SyncTurretsToContinuousHullMainThread(vehicle);
        }

        private static Vector3 ComputeRotationInvariantPos(VehiclePawn vehicle)
        {
            Vector3 p0 = vehicle.Position.ToVector3Shifted();
            VehiclePathFollower pather = vehicle.vehiclePather;
            if (pather != null && pather.Moving && pather.nextCell.IsValid)
            {
                float pct = vehicle.DrawTracker?.tweener != null ? vehicle.DrawTracker.tweener.MovedPercent() : 0f;
                return Vector3.Lerp(p0, pather.nextCell.ToVector3Shifted(), Mathf.Clamp01(pct));
            }
            return p0;
        }

        private static Vector3 ComputeSmoothLookaheadDirection(VehiclePawn vehicle, Vector3 curPos)
        {
            VehiclePathFollower pather = vehicle.vehiclePather;
            if (pather == null || !pather.Moving)
            {
                return Vector3.zero;
            }
            VehiclePath path = pather.curPath;
#if !NETFRAMEWORK
            if (path != null && path.IsValid && path.NodesLeft > 0)
#else
            if (path != null && path.Found && path.NodesLeft > 0)
#endif
            {
                // Weighted lookahead across next 1..4 path cells completely eliminates grid corner staircase wobble
                Vector3 weightedSum = Vector3.zero;
                float weightTotal = 0f;
                int maxAhead = Math.Min(4, path.NodesLeft);
                for (int k = 0; k < maxAhead; k++)
                {
                    Vector3 delta = path.Peek(k).ToVector3Shifted() - curPos;
                    delta.y = 0f;
                    float distSq = delta.sqrMagnitude;
                    if (distSq > 0.16f)
                    {
                        float w = k + 1f;
                        weightedSum += delta.normalized * w;
                        weightTotal += w;
                    }
                }
                if (weightTotal > 0f && weightedSum.sqrMagnitude > 0.001f)
                {
                    return weightedSum.normalized;
                }
            }
            Vector3 toNext = pather.nextCell.ToVector3Shifted() - curPos;
            toNext.y = 0f;
            return toNext.sqrMagnitude > 0.01f ? toNext.normalized : Vector3.zero;
        }

        private static void PublishSnapshot(HullHeadingState state, HullRenderMode mode, DirectionalSpritePack pack, float yawOffset = 0f)
        {
            float vh = ClampAngle360(state.VisualHeading + yawOffset);
            state.VisualHeadingSnapshot = vh;
            float hyst = SmoothVehicleMod.Settings.seamHysteresisDeg;

            switch (mode)
            {
                case HullRenderMode.TopDown360:
                case HullRenderMode.RealtimeAffine25D:
                    state.SelectedIndex = 0;
                    state.SelectedTexAngle = 0f;
                    state.ResidualRotation = vh;
                    break;

                case HullRenderMode.NearestRotate:
                    state.SelectedIndex = DirectionalSpriteRegistry.SelectNearestIndexWithHysteresis(
                        vh, CardinalAngles, state.SelectedIndex, hyst);
                    state.SelectedTexAngle = CardinalAngles[state.SelectedIndex];
                    state.ResidualRotation = Mathf.DeltaAngle(state.SelectedTexAngle, vh);
                    break;

                case HullRenderMode.DirectionalPack:
                    if (pack != null)
                    {
                        state.SelectedIndex = DirectionalSpriteRegistry.SelectNearestIndexWithHysteresis(
                            vh, pack.BakedAngles, state.SelectedIndex, hyst);
                        state.SelectedTexAngle = pack.BakedAngles[state.SelectedIndex];
                        state.ResidualRotation = Mathf.DeltaAngle(state.SelectedTexAngle, vh);
                    }
                    break;

                default:
                    state.ResidualRotation = 0f;
                    break;
            }
        }

        public static float ClampAngle360(float angle)
        {
            angle %= 360f;
            if (angle < 0f) angle += 360f;
            return angle;
        }
    }

    /// <summary>
    /// Steps smooth hull heading on the main thread every frame before RimWorld's ParallelPreRender pass.
    /// </summary>
    public class SmoothVehicleGameComponent : GameComponent
    {
        internal SmoothVehicleSettings SessionSettings;

        public override void ExposeData()
        {
            if (!MultiplayerOrders.Active) return;
            var settings = Scribe.mode == LoadSaveMode.Saving ? SmoothVehicleMod.Settings : SessionSettings;
            Scribe_Deep.Look(ref settings, "vpSessionSettings");
            if (Scribe.mode != LoadSaveMode.Saving) SessionSettings = settings;
        }

        public SmoothVehicleGameComponent(Game game)
        {
        }

        public override void StartedNewGame()
        {
            base.StartedNewGame();
            ResetSessionCaches();
        }

        public override void LoadedGame()
        {
            base.LoadedGame();
            ResetSessionCaches();
            if (MultiplayerOrders.Active)
                foreach (var map in Find.Maps)
                    foreach (var v in VehiclePhysicsEngine.VehiclesOn(map))
                        MultiplayerOrders.RestoreMotion(v);
        }

        private static void ResetSessionCaches()
        {
            MultiplayerOrders.ResetSession();
            VehicleEntityCollision.ClearSessionState();
            VehicleEnvironmentPhysics.ClearSessionState();
            VehicleAreaDestruction.ClearSessionState();
            VehicleVfxAndAudio.ClearCaches();
            VehicleTrackMarkRenderer.ClearAll();
            VehiclePhysicsEngine.ClearSessionState();
            LongEventHandler.ExecuteWhenFinished(VehiclePhysicsEngine.WarmPathFinder);
            VehicleOrderUI.ClearSessionState();
            DirectDriving.Clear();
        }

        public override void GameComponentTick() => VehiclePhysicsEngine.ReclaimPaths();

        public override void GameComponentUpdate()
        {
            if (Current.ProgramState != ProgramState.Playing)
            {
                return;
            }
            if (MultiplayerOrders.Replica) return;
            VehiclePhysicsEngine.UpdateSearchClock(Find.TickManager.Paused);
            VehiclePhysicsEngine.PumpRoutes();
            MultiplayerOrders.UpdateSession();
            MultiplayerOrders.CheckDrivers();
            UpdateView();
        }

        // RimWorld Multiplayer can skip GameComponentUpdate on a replica.
        internal static void UpdateClient()
        {
            if (Current.ProgramState != ProgramState.Playing || !MultiplayerOrders.Replica || LongEventHandler.AnyEventNowOrWaiting) return;
            MultiplayerOrders.UpdateSession();
            UpdateView();
        }

        private static void UpdateView()
        {
            DirectDriving.Update();
            Map map = Find.CurrentMap;
            if (map?.mapPawns == null)
            {
                return;
            }

            var vehicles = VehiclePhysicsEngine.VehiclesOn(map);
            for (int i = 0; i < vehicles.Count; i++)
                VehicleHeadingEngine.StepVehicleMainThread(vehicles[i]);
        }
    }
}
