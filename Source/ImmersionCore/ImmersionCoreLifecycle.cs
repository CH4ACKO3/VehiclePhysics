using System;
using System.Reflection;
using System.Threading;
using CH4AcKO3.ImmersionCore.Audio;
using CH4AcKO3.ImmersionCore.Fx;
using CH4AcKO3.ImmersionCore.Vfx;
using HarmonyLib;
using Verse;
using Verse.Profile;

namespace CH4AcKO3.ImmersionCore
{
    /// <summary>
    /// Centralized session and map lifecycle coordinator for ImmersionCore subsystems.
    /// Increments a monotonic session token on save load / new game / world clear and
    /// purges map-scoped pools cleanly when individual maps are deinited.
    /// </summary>
    public static class ImmersionCoreLifecycle
    {
        private static int sessionId = 1;
        private static bool patchesApplied;

        public static int SessionId => Volatile.Read(ref sessionId);

        internal static void ApplyPatches(Harmony harmony)
        {
            if (patchesApplied || harmony == null)
            {
                return;
            }
            patchesApplied = true;

            MethodInfo mInitNewGame = AccessTools.Method(typeof(Game), nameof(Game.InitNewGame));
            if (mInitNewGame != null)
            {
                harmony.Patch(mInitNewGame, postfix: new HarmonyMethod(typeof(ImmersionCoreLifecycle), nameof(OnSessionReset)));
            }

            MethodInfo mLoadGame = AccessTools.Method(typeof(Game), nameof(Game.LoadGame));
            if (mLoadGame != null)
            {
                harmony.Patch(mLoadGame, postfix: new HarmonyMethod(typeof(ImmersionCoreLifecycle), nameof(OnSessionReset)));
            }

            MethodInfo mClearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (mClearAll != null)
            {
                harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(ImmersionCoreLifecycle), nameof(OnSessionReset)));
            }

            MethodInfo mMapDeinit = AccessTools.Method(typeof(MapDeiniter), nameof(MapDeiniter.Deinit), new[] { typeof(Map), typeof(bool) });
            if (mMapDeinit != null)
            {
                harmony.Patch(mMapDeinit, postfix: new HarmonyMethod(typeof(ImmersionCoreLifecycle), nameof(OnMapDeinit)));
            }
        }

        public static void OnSessionReset()
        {
            Interlocked.Increment(ref sessionId);
            VfxPrimitives.ClearAll();
            SmokeFieldSimulator.Reset();
            BallisticImpactVfxPack.Reset();
            ExplosionVfxPack.Reset();
            ArmorRicochetVfxPack.Reset();
            SoundfieldApi.ResetAllVoices();
            BallisticAcousticPack.Reset();
        }

        public static void OnMapDeinit(Map map)
        {
            if (map == null)
            {
                return;
            }

            int mapId = map.uniqueID;
            FxEngine.ClearMap(mapId);
            VfxPrimitives.ClearMap(mapId);
            SmokeFieldSimulator.ClearMap(mapId);
            BallisticImpactVfxPack.ClearMap(mapId);
            ExplosionVfxPack.ClearMap(mapId);
            ArmorRicochetVfxPack.ClearMap(mapId);
            CH4AcKO3.VehicleTurretStabilizer.VehicleTrackMarkRenderer.ClearMap(map);
        }
    }
}
