using System;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class CrewDraftState
    {
        internal static void ApplyPatches(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(VehiclePawn), nameof(VehiclePawn.TryAddPawn),
                    new[] { typeof(Pawn), typeof(VehicleRoleHandler) }),
                prefix: new HarmonyMethod(typeof(CrewDraftState), nameof(BeforeBoarding)),
                postfix: new HarmonyMethod(typeof(CrewDraftState), nameof(AfterBoarding)));
        }

        internal static void Expose(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            if (Scribe.mode == LoadSaveMode.Saving && body.DraftedBeforeBoarding != null)
            {
                var crew = vehicle.AllPawnsAboard;
                foreach (int id in body.DraftedBeforeBoarding.Keys.ToArray())
                    if (!crew.Any(p => p.thingIDNumber == id)) body.DraftedBeforeBoarding.Remove(id);
            }
            Scribe_Collections.Look(ref body.DraftedBeforeBoarding, "vpCrewDrafted", LookMode.Value, LookMode.Value);
        }

        private static void BeforeBoarding(Pawn pawn, out bool? __state)
        {
            __state = pawn?.drafter != null && pawn.Spawned && pawn.IsColonistPlayerControlled
                ? pawn.Drafted : null;
        }

        private static void AfterBoarding(VehiclePawn __instance, Pawn pawn, bool __result, bool? __state)
        {
            if (!__result || !__state.HasValue || !__instance.AllPawnsAboard.Contains(pawn)) return;
            var body = VehiclePhysicsEngine.GetBody(__instance);
            (body.DraftedBeforeBoarding ??= new())[pawn.thingIDNumber] = __state.Value;
        }

        internal static Action ManualAction(VehiclePawn vehicle, int pawnId) =>
            MultiplayerOrders.LocalAction(() => Disembark(vehicle, pawnId, SmoothVehicleMod.Settings.alwaysDraftOnManualExit));

        internal static Action WrapManualAction(VehiclePawn vehicle, int pawnId, Action original)
        {
            if (original == null) return null;
            if (MultiplayerOrders.Networked)
            {
                // Only VF's own buttons can be represented by our synchronized vehicle/pawn IDs.
                // Other mods retain their own callback and synchronization.
                bool native = pawnId < 0 ? original == vehicle.DisembarkAll :
                    original.GetInvocationList().Length == 1 && original.Method.DeclaringType?.DeclaringType == typeof(VehiclePawn);
                return native ? ManualAction(vehicle, pawnId) : original;
            }

            if (!SmoothVehicleMod.Settings.alwaysDraftOnManualExit) return original;
            return () => RunManualExit(vehicle, pawnId, SmoothVehicleMod.Settings.alwaysDraftOnManualExit, original);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Disembark(VehiclePawn vehicle, int pawnId, bool draft)
        {
            if (MultiplayerOrders.ForwardDisembark(vehicle, pawnId)) return;
            if (MultiplayerOrders.Owns(vehicle)) RunManualExit(vehicle, pawnId, draft, null);
        }

        private static void RunManualExit(VehiclePawn vehicle, int pawnId, bool draft, Action original)
        {
            var body = VehiclePhysicsEngine.GetBody(vehicle);
            bool previous = body.DraftOnExit;
            body.DraftOnExit = draft;
            try
            {
                if (original != null) original();
                else if (pawnId < 0) vehicle.DisembarkAll();
                else if (vehicle.AllPawnsAboard.Find(p => p.thingIDNumber == pawnId) is { } pawn)
                    vehicle.DisembarkPawn(pawn);
            }
            finally { body.DraftOnExit = previous; }
        }

        // Runs after both VF's native placement and our physics placement.
        internal static void RestoreDraftAfterExit(VehiclePawn vehicle, Pawn pawn)
        {
            if (vehicle?.Spawned != true || pawn?.Spawned != true) return;
            var body = VehiclePhysicsEngine.GetBody(vehicle);
            bool wasDrafted = false;
            bool known = body.DraftedBeforeBoarding?.Remove(pawn.thingIDNumber, out wasDrafted) == true;
            if (VehiclePhysicsEngine.Enabled && (known || body.DraftOnExit) && pawn.IsColonistPlayerControlled &&
                pawn.drafter != null && !pawn.Downed && !pawn.Dead)
            {
                pawn.drafter.Drafted = body.DraftOnExit || wasDrafted;
            }
        }
    }
}
