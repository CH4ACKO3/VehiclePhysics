#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using System.Threading;
using System.Threading.Tasks;
using Vehicles;
using Verse;
using Verse.AI;

namespace System.Runtime.CompilerServices { internal static class IsExternalInit { } }

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class LegacyDelegateExtensions
    {
        public static T CreateDelegate<T>(this MethodInfo method) where T : Delegate =>
            (T)method.CreateDelegate(typeof(T));
    }

    public static partial class Bootstrap
    {
        private static IEnumerable<CodeInstruction> LegacyHaltButton(IEnumerable<CodeInstruction> instructions) =>
            instructions.MethodReplacer(AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.SetTarget), new[] { typeof(LocalTargetInfo) }),
                AccessTools.Method(typeof(Bootstrap), nameof(LegacySetTarget)));

        private static void LegacySetTarget(VehicleTurret turret, LocalTargetInfo target)
        {
            if (target.IsValid) { turret.SetTarget(target); return; }
            if (MultiplayerOrders.Interface) { MultiplayerOrders.Halt(turret.vehicle, MultiplayerOrders.Index(turret)); return; }
            VehicleAreaDestruction.ClearQueue(turret);
            ClearManualAimOnly(turret);
            ClearTargetWithoutMemory(turret);
        }
    }

    internal sealed class LegacyPathRequest : IDisposable
    {
        private readonly Task<VehiclePath> task;
        internal LegacyPathRequest(VehiclePathFinder finder, VehiclePawn vehicle, IntVec3 end, bool breach)
        {
            var start = vehicle.Position;
            var parms = TraverseParms.For(vehicle, Danger.Deadly, breach ? TraverseMode.PassAllDestroyableThings : TraverseMode.ByPawn);
            task = Task.Run(() => finder.FindPath(start, end, parms, CancellationToken.None));
        }

        internal bool IsCompleted => task.IsCompleted;
        internal VehiclePath GetPath() => task.Status == TaskStatus.RanToCompletion ? task.Result : null;
        public void Dispose()
        {
            if (task.IsFaulted) Log.Warning("[VehiclePhysics] Route failed: " + task.Exception);
            else if (task.Status == TaskStatus.RanToCompletion) task.Result?.Dispose();
        }
    }
}
#endif
