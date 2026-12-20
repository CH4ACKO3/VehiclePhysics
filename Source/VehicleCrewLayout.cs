using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal sealed class VehicleCrewLayout
    {
        private static readonly ConditionalWeakTable<VehiclePawn, VehicleCrewLayout> Layouts = new();
        private readonly Dictionary<IntVec2, (VehicleRoleHandler handler, int slot)> seats = new();
        private (VehicleRoleHandler handler, int slots, HandlingType types)[] roles;

        internal static void ApplyPatch(Harmony harmony)
        {
            var select = AccessTools.DeclaredMethod(typeof(VehicleStatHandler), "TrySelectHandler",
                new[] { typeof(IntVec2), typeof(VehicleRoleHandler).MakeByRefType(), typeof(bool) });
            if (select == null) return;
            harmony.Patch(select, prefix: new HarmonyMethod(typeof(VehicleCrewLayout), nameof(SelectHandler)),
                postfix: new HarmonyMethod(typeof(VehicleCrewLayout), nameof(SkipEmptySeat)));
        }

        // Remember the cell of VF's last probe, which may be adjacent to the impact.
        // Keep it local to this hit so nested damage cannot change the selected seat.
        internal static IEnumerable<CodeInstruction> SeatHits(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var probes = new List<int>();
            LocalBuilder handler = null;
            for (int i = 2; i < code.Count; i++)
            {
                if (code[i].operand is not MethodInfo m || m.DeclaringType != typeof(VehicleStatHandler) ||
                    m.Name != "TrySelectHandler") continue;
                if (code[i - 2].operand is not LocalBuilder local || local.LocalType != typeof(VehicleRoleHandler) ||
                    (handler != null && handler != local))
                {
                    probes.Clear();
                    break;
                }
                handler = local;
                probes.Add(i - 2);
            }
            var pick = code.FindAll(c => c.operand is MethodInfo m && m.DeclaringType == typeof(GenCollection) &&
                m.Name == nameof(GenCollection.RandomElement) && m.ReturnType == typeof(Pawn) && m.GetParameters().Length == 1);
            if (pick.Count != 1 || probes.Count == 0)
            {
                Log.Warning("[Vehicle Physics] Unknown VF crew selection, keeping VF occupant choice.");
                return code;
            }
            var cell = generator.DeclareLocal(typeof(IntVec2));
            for (int i = probes.Count - 1; i >= 0; i--)
                code.InsertRange(probes[i], new[] { new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, cell) });
            int index = code.IndexOf(pick[0]);
            code[index] = CodeInstruction.Call(typeof(VehicleCrewLayout), nameof(Occupant));
            code.InsertRange(index, new[] { new CodeInstruction(OpCodes.Ldloc, handler), new CodeInstruction(OpCodes.Ldloc, cell) });
            return code;
        }

        private static int SeatIndex(VehicleRoleHandler handler, IntVec2 cell)
        {
            if (!SmoothVehicleMod.Settings.CrewLayout || handler.role.Slots <= 1) return -1;
            var vehicle = handler.vehicle;
            var box = handler.role.Hitbox;
            if (!VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out _, out _, out _)) return -1;
            if (!IsDefault(box))
            {
                // A shared compartment is not a set of individual seats.
                var cells = box?.Hitbox;
                if (cells == null || cells.Count != handler.role.Slots) return -1;
                int slot = cells.IndexOf(cell);
                return slot >= 0 && slot == cells.LastIndexOf(cell) ? slot : -1;
            }
            return !handler.role.Exposed && Layouts.TryGetValue(vehicle, out var layout) && layout.seats.TryGetValue(cell, out var seat) &&
                seat.handler == handler ? seat.slot : -1;
        }

        private static void SkipEmptySeat(IntVec2 cell, ref VehicleRoleHandler handler, ref bool __result)
        {
            if (!__result || handler == null || handler.thingOwner.Count >= handler.role.Slots ||
                SeatIndex(handler, cell) < handler.thingOwner.Count) return;
            handler = null;
            __result = false;
        }

        private static Pawn Occupant(IEnumerable<Pawn> crew, VehicleRoleHandler handler, IntVec2 cell)
        {
            int slot = SeatIndex(handler, cell);
            return slot >= 0 && slot < handler.thingOwner.Count ? handler.thingOwner.InnerListForReading[slot] : crew.RandomElement();
        }

        private static bool SelectHandler(VehiclePawn ___vehicle, IntVec2 cell, ref VehicleRoleHandler handler,
            bool exposed, ref bool __result)
        {
            var settings = SmoothVehicleMod.Settings;
            if (exposed || !settings.CrewLayout ||
                ___vehicle.handlers.NullOrEmpty() ||
                !VehiclePhysicsEngine.TryGetContinuousPose(___vehicle, out _, out _, out _)) return true;

            var layout = Layouts.GetOrCreateValue(___vehicle);
            var handlers = ___vehicle.handlers;
            bool rebuild = layout.roles?.Length != handlers.Count;
            for (int i = 0; i < handlers.Count; i++)
            {
                var role = handlers[i]?.role;
                if (role == null || role.Hitbox != role.hitbox || !IsDefault(role.hitbox)) return true;
                if (!rebuild && layout.roles[i] != (handlers[i], role.Exposed ? 0 : role.Slots, role.HandlingTypes))
                    rebuild = true;
            }

            if (rebuild) layout.Build(___vehicle);
            if (layout.seats.Count == 0) return true;
            handler = layout.seats.TryGetValue(cell, out var seat) && seat.handler.thingOwner.Count > seat.slot
                ? seat.handler : null;
            __result = handler != null;
            return false;
        }

        // An explicitly authored (0,0) must survive even though VF resolves an empty box there too.
        private static bool IsDefault(ComponentHitbox box) =>
            box != null && box.cells.NullOrEmpty() && !(box.from.IsValid && box.to.IsValid) &&
            box.side == VehicleComponentPosition.Empty && box.Hitbox is { Count: > 0 } &&
            box.Hitbox.TrueForAll(static cell => cell == IntVec2.Zero);

        private void Build(VehiclePawn vehicle)
        {
            seats.Clear();
            var hull = vehicle.VehicleDef.VehicleRect(IntVec3.Zero, Rot4.North);
            roles = new (VehicleRoleHandler, int, HandlingType)[vehicle.handlers.Count];
            for (int i = 0; i < roles.Length; i++)
            {
                var h = vehicle.handlers[i];
                roles[i] = (h, h.role.Exposed ? 0 : h.role.Slots, h.role.HandlingTypes);
            }

            var original = vehicle.VehicleDef.properties.roles;
            if (original != null && original.Exists(static r => !IsDefault(r.hitbox))) return;

            // Allocate one cell per role before filling multi-seat compartments. Empty seats stay put.
            for (int slot = 0; seats.Count < hull.Area; slot++)
            {
                int before = seats.Count;
                foreach (var (handler, slots, types) in roles)
                {
                    if (slots <= slot) continue;
                    if (seats.Count == hull.Area)
                    {
                        if (slot == 0) seats.Clear();
                        return;
                    }
                    int row = PreferredRow(handler.role.key, types, hull);
                    seats.Add(ClosestFreeCell(hull, row), (handler, slot));
                }
                if (seats.Count == before) break;
            }
        }

        private static int PreferredRow(string key, HandlingType types, CellRect hull)
        {
            if ((types & HandlingType.Movement) != 0) return (hull.maxZ + 1) / 2;
            if ((types & HandlingType.Turret) != 0 || key?.IndexOf("command", StringComparison.OrdinalIgnoreCase) >= 0 ||
                string.Equals(key, "captain", StringComparison.OrdinalIgnoreCase)) return 0;
            return (hull.minZ - 1) / 2;
        }

        private IntVec2 ClosestFreeCell(CellRect hull, int row)
        {
            int best = int.MaxValue;
            var result = IntVec2.Invalid;
            foreach (var cell in hull.Cells)
            {
                int dx = 2 * cell.x - hull.minX - hull.maxX;
                int dz = 2 * (cell.z - row);
                int distance = dx * dx + dz * dz;
                if (distance >= best || seats.ContainsKey(cell.ToIntVec2)) continue;
                best = distance;
                result = cell.ToIntVec2;
            }
            return result;
        }
    }
}
