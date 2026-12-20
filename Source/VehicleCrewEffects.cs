using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class VehicleCrewEffects
    {
        internal static void ApplyPatches(Harmony harmony)
        {
            Bootstrap.PatchMethod(harmony, AccessTools.Method(typeof(Pawn_HealthTracker), "MakeUndowned"),
                postfix: new HarmonyMethod(typeof(VehicleCrewEffects), nameof(RefreshOnRecovery)));
            Bootstrap.PatchMethod(harmony, AccessTools.Method(typeof(VehiclePawn), "TickHandlers"),
                postfix: new HarmonyMethod(typeof(VehicleCrewEffects), nameof(TickCrewStuns)));
            Bootstrap.PatchMethod(harmony, AccessTools.PropertyGetter(typeof(VehiclePawn), nameof(VehiclePawn.HasEnoughOperators)),
                postfix: new HarmonyMethod(typeof(VehicleCrewEffects), nameof(CheckDriver)));
            Bootstrap.PatchMethod(harmony, AccessTools.PropertyGetter(typeof(VehicleTurret), nameof(VehicleTurret.IsManned)),
                postfix: new HarmonyMethod(typeof(VehicleCrewEffects), nameof(CheckGunner)));
            Bootstrap.PatchMethod(harmony, AccessTools.PropertyGetter(typeof(VehicleTurret), nameof(VehicleTurret.WarmupTicks)),
                postfix: new HarmonyMethod(typeof(VehicleCrewEffects), nameof(AimTime)));
            Bootstrap.PatchMethod(harmony, AccessTools.PropertyGetter(typeof(VehicleTurret), nameof(VehicleTurret.MaxTicks)),
                postfix: new HarmonyMethod(typeof(VehicleCrewEffects), nameof(ReloadTime)));
            Bootstrap.PatchMethod(harmony, AccessTools.Method(typeof(VehicleTurret), "TurretReloadTick"),
                prefix: new HarmonyMethod(typeof(VehicleCrewEffects), nameof(PauseReload)));
        }

        private static bool Active(VehiclePawn vehicle) =>
            SmoothVehicleMod.Settings.CrewEffects && Supported(vehicle);

        private static bool Supported(VehiclePawn vehicle) =>
            vehicle?.Spawned == true &&
            !vehicle.handlers.NullOrEmpty() && VehiclePhysicsEngine.SupportsPhysics(vehicle);

        // VF can recache permissions before the pawn's downed flag is cleared.
        private static void RefreshOnRecovery(Pawn ___pawn)
        {
            if (___pawn.ParentHolder is VehicleRoleHandler h && Active(h.vehicle))
                h.vehicle.CompVehicleTurrets?.RecacheTurretPermissions();
        }

        private static readonly AccessTools.FieldRef<StunHandler, bool> ShowMote =
            AccessTools.FieldRefAccess<StunHandler, bool>("showStunMote");
        private static readonly AccessTools.FieldRef<StunHandler, bool> FromEmp =
            AccessTools.FieldRefAccess<StunHandler, bool>("stunFromEMP");

        // Unspawned crew skip StanceTrackerTick. Advance the timer without spawning map effects.
        private static void TickCrewStuns(VehiclePawn __instance)
        {
            var crew = __instance.AllPawnsAboard;
            if (crew.Count == 0 || !Active(__instance)) return;
            for (int i = 0; i < crew.Count; i++)
            {
                Pawn pawn = crew[i];
                if (pawn.Spawned || pawn.Dead) continue;
                var stun = pawn.stances?.stunner;
                if (stun == null) continue;
                // Vanilla also advances adaptation after recovery and releases rotation locks.
                if (stun.StunTicksLeft <= 0)
                {
                    stun.StunHandlerTick();
                    if (stun.StunFromEMP) FromEmp(stun) = false;
                    continue;
                }
                bool show = ShowMote(stun), emp = FromEmp(stun);
                ShowMote(stun) = FromEmp(stun) = false;
                try { stun.StunHandlerTick(); }
                finally
                {
                    ShowMote(stun) = show;
                    FromEmp(stun) = emp;
                }
            }
        }

        // VF checks downing, manipulation, consciousness and role restrictions. Stun and
        // sight can change between VF's crew events, including in the middle of a burst.
        private static bool Staffed(VehicleRoleHandler handler)
        {
            int needed = handler.role.SlotsToOperate;
            if (needed <= 0) return true;
            var crew = handler.thingOwner.InnerListForReading;
            for (int i = 0; i < crew.Count; i++)
            {
                Pawn pawn = crew[i];
                if (pawn.stances?.stunner?.Stunned == true || !handler.CanOperateRole(pawn) ||
                    pawn.health.capacities.GetLevel(PawnCapacityDefOf.Sight) <= 0f) continue;
                if (--needed == 0) return true;
            }
            return false;
        }

        private static void CheckDriver(VehiclePawn __instance, ref bool __result)
        {
            if (!__result || !Active(__instance) || VehicleMod.settings.debug.debugDraftAnyVehicle ||
                (__instance.MovementPermissions & VehiclePermissions.Autonomous) != 0) return;
            foreach (var h in __instance.handlers)
            {
                if ((h.role.HandlingTypes & HandlingType.Movement) == 0 || Staffed(h)) continue;
                __result = false;
                return;
            }
        }

        private static bool Operates(VehicleRoleHandler h, VehicleTurret turret)
        {
            if ((h.role.HandlingTypes & HandlingType.Turret) == 0) return false;
            var ids = h.role.TurretIds;
            return ids != null && (ids.Contains(turret.key) ||
                (!turret.groupKey.NullOrEmpty() && ids.Contains(turret.groupKey)));
        }

        // Use the best qualified crew needed for the station. Spare crew cannot slow it down.
        private static float Rate(VehicleRoleHandler h, bool reload)
        {
            int needed = h.role.SlotsToOperate;
            var crew = h.thingOwner.InnerListForReading;
            if (needed <= 0 || crew.Count < needed) return 1f;
            float best = 0f;
            int qualified = 0;
            System.Span<float> rates = needed == 1 ? default : crew.Count <= 32 ? stackalloc float[crew.Count] : new float[crew.Count];
            for (int i = 0; i < crew.Count; i++)
            {
                Pawn pawn = crew[i];
                if (!h.CanOperateRole(pawn) || (SmoothVehicleMod.Settings.CrewEffects && pawn.stances?.stunner?.Stunned == true)) continue;
                var capacities = pawn.health.capacities;
                float sight = capacities.GetLevel(PawnCapacityDefOf.Sight);
                if (sight <= 0f) continue;
                float rate = Mathf.Min(1f, capacities.GetLevel(PawnCapacityDefOf.Manipulation));
                if (!reload) rate = Mathf.Min(rate, sight);
                if (needed == 1)
                {
                    best = Mathf.Max(best, rate);
                    if (best >= 1f) return 1f;
                }
                else
                {
                    int slot = qualified++;
                    while (slot > 0 && rates[slot - 1] > rate)
                    {
                        rates[slot] = rates[slot - 1];
                        slot--;
                    }
                    rates[slot] = rate;
                }
            }
            if (needed == 1) return best > 0f ? best : 1f;
            if (qualified < needed) return 1f; // The separate incapacity option handles missing crew.
            return rates[qualified - needed];
        }

        internal static float DrivingRate(VehiclePawn vehicle)
        {
            if (!SmoothVehicleMod.Settings.CrewEfficiency || !Supported(vehicle) ||
                VehicleMod.settings.debug.debugDraftAnyVehicle ||
                (vehicle.MovementPermissions & VehiclePermissions.Autonomous) != 0) return 1f;
            float rate = 1f;
            foreach (var h in vehicle.handlers)
                if ((h.role.HandlingTypes & HandlingType.Movement) != 0)
                    rate = Mathf.Min(rate, Rate(h, false));
            return rate;
        }

        private static void AimTime(VehicleTurret __instance, ref int __result) =>
            AdjustDuration(__instance, ref __result, false);

        private static void ReloadTime(VehicleTurret __instance, ref int __result) =>
            AdjustDuration(__instance, ref __result, true);

        // VF starts each timer with its own calculated duration, including crew-count bonuses.
        private static void AdjustDuration(VehicleTurret turret, ref int ticks, bool reload)
        {
            if (ticks <= 0 || !SmoothVehicleMod.Settings.CrewEfficiency || !Supported(turret.vehicle) ||
                VehicleMod.settings.debug.debugShootAnyTurret) return;
            float rate = 1f;
            foreach (var h in turret.vehicle.handlers)
                if (Operates(h, turret)) rate = Mathf.Min(rate, Rate(h, reload));
            if (rate > 0f && rate < 1f) ticks = Mathf.CeilToInt(ticks / rate);
        }

        internal static bool Blocked(VehicleTurret turret)
        {
            if (!Active(turret.vehicle) || VehicleMod.settings.debug.debugShootAnyTurret) return false;
            foreach (var h in turret.vehicle.handlers)
                if (Operates(h, turret) && !Staffed(h)) return true;
            return false;
        }

        private static void CheckGunner(VehicleTurret __instance, ref bool __result)
        {
            if (__result && Blocked(__instance)) __result = false;
        }

        private static bool PauseReload(VehicleTurret __instance, ref bool __result)
        {
            if (__instance.ReloadTicks <= 0 || !Blocked(__instance)) return true;
            __result = true; // Keep the turret ticking so reloading resumes when the crew recovers.
            return false;
        }

        internal static string Inspect(VehiclePawn vehicle)
        {
            if (!Active(vehicle)) return null;
            string missing = null;
            foreach (var h in vehicle.handlers)
            {
                if (h.role.HandlingTypes == HandlingType.None || h.thingOwner.Count == 0 || Staffed(h)) continue;
                missing = missing == null ? h.role.label : missing + ", " + h.role.label;
            }
            return missing == null ? null : "VehiclePhysics_CrewUnavailable".Translate(missing).ToString();
        }
    }
}
