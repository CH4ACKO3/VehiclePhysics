using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class VehicleArmorOrientation
    {
        internal const float ParallelTolerance = 0.0001f;

        // CE has a sub-cell impact point, but only passes a grid cell on to VF.
        private struct Impact
        {
            internal VehiclePawn target;
            internal Thing bullet;
            internal Vector3 point, direction;
            internal bool topEntry;
            internal float floor, beforeScreen;
        }

        [ThreadStatic] private static Impact impact;

        public static void ApplyPatches(Harmony harmony)
        {
            try
            {
                harmony.Patch(AccessTools.Method(typeof(VehicleStatHandler), "ApplyDamageToComponent"),
                    transpiler: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(AdjustPath)));
                harmony.Patch(AccessTools.Method(typeof(VehicleStatHandler), "HitPawn"),
                    prefix: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(AdjustCrewDirection)),
                    transpiler: new HarmonyMethod(typeof(VehicleCrewLayout), nameof(VehicleCrewLayout.SeatHits)));
                VehicleCrewLayout.ApplyPatch(harmony);
                PatchArmorRating(harmony, typeof(VehicleComponent), nameof(VehicleComponent.ReduceDamageFromArmor));

                var bullet = AccessTools.TypeByName("CombatExtended.BulletCE");
                if (bullet == null)
                {
                    VehicleRicochet.Install(harmony, typeof(Bullet));
                    harmony.Patch(AccessTools.DeclaredMethod(typeof(Bullet), "Impact"),
                        prefix: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(BeginVanillaImpact)),
                        finalizer: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(EndImpact)));
                    return;
                }
                var armor = AccessTools.TypeByName("CombatExtended.Compatibility.VehiclesCompat.VehicleArmorPatch");
                if (armor != null)
                {
                    harmony.Patch(AccessTools.DeclaredMethod(armor, "ApplyDamageCE"),
                        transpiler: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(AdjustPath)));
                    PatchArmorRating(harmony, armor, "HitComponent");
                }

                VehicleAmmunition.ReadAmmunition(bullet);
                VehicleRicochet.Install(harmony, bullet);
                harmony.Patch(AccessTools.DeclaredMethod(bullet, "Impact", new[] { typeof(Thing) }),
                    prefix: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(BeginImpact)),
                    finalizer: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(EndImpact)));
                var rework = AccessTools.TypeByName("VehicleDamageRework.CE.CEVehicleArmor");
                if (rework != null) PatchDamageRework(harmony, rework);
            }
            catch (Exception ex)
            {
                Log.Warning("[Vehicle Physics] Could not patch armor orientation: " + ex.Message);
            }
        }

        // VDR optionally replaces CE's entire damage pass. Keep its component and spall rules.
        private static void PatchDamageRework(Harmony harmony, Type rework)
        {
            var hit = AccessTools.DeclaredMethod(rework, "HitComponent");
            var args = hit?.GetParameters();
            if (hit?.ReturnType != typeof(bool) || args.Length < 3 || args[1].ParameterType != typeof(VehicleComponent) ||
                args[2].ParameterType != typeof(DamageInfo).MakeByRefType()) return;
            harmony.Patch(hit, prefix: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(CheckRework)),
                transpiler: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(AdjustRating)));
            var apply = AccessTools.DeclaredMethod(rework, "ApplyDamageInternal");
            if (apply?.IsStatic == true && apply.GetParameters() is [{ ParameterType: var stats }, { ParameterType: var damage }, ..]
                && stats == typeof(VehicleStatHandler) && damage == typeof(DamageInfo).MakeByRefType())
                harmony.Patch(apply, transpiler: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(AdjustReworkDirection)));
        }

        private static bool CheckRework(VehicleComponent __1, ref DamageInfo __2, ref bool __result) =>
            CheckCe(__1, ref __2, ref __result);

        private static IEnumerable<CodeInstruction> AdjustReworkDirection(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var op in instructions)
            {
                yield return op;
                if (op.operand is MethodInfo m && m.DeclaringType?.FullName == "VehicleDamageRework.VFAccess" &&
                    m.Name == "WorldToLocalDir" && m.ReturnType == typeof(Vector2))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(VehicleStatHandler), "vehicle"));
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return CodeInstruction.Call(typeof(VehicleArmorOrientation), nameof(ReworkDirection));
                }
            }
        }

        private static Vector2 ReworkDirection(Vector2 original, VehiclePawn vehicle, ref DamageInfo hit)
        {
            if (!SmoothVehicleMod.Settings.EffectiveArmor || !Directed(hit) ||
                !VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out _, out float yaw, out _)) return original;
            VehicleOBBCollision.ComputeObbAxes(hit.Angle - yaw, out _, out var forward);
            return forward;
        }

        private static void BeginImpact(Thing __instance, Thing __0, Vector3 ___exactPosition, Vector3 ___LastPos,
            Vector3 ___velocity, out Impact __state)
        {
            __state = impact;
            impact = default;
            if (__0 is not VehiclePawn vehicle) return;
            impact.target = vehicle;
            impact.bullet = __instance;
            impact.point = ___exactPosition;
            if (!SmoothVehicleMod.Settings.EffectiveArmor) return;
            var delta = ___exactPosition - ___LastPos;
            impact.direction = (delta.sqrMagnitude > 0f ? delta : ___velocity).normalized;
            if (impact.direction.y >= 0f || !VehicleRicochet.TryBounds(vehicle, out var bounds)) return;
            impact.floor = bounds.min.y;
            impact.topEntry = ___LastPos.y > bounds.max.y && Mathf.Abs(___exactPosition.y - bounds.max.y) <= ParallelTolerance;
        }

        internal static float HorizontalFraction(VehiclePawn vehicle, DamageInfo hit) =>
            impact.target == vehicle && impact.bullet?.def == hit.Weapon && impact.direction != Vector3.zero
                ? impact.direction.MagnitudeHorizontal() : 1f;

        internal static void BeforeScreen(VehiclePawn vehicle, DamageInfo hit)
        {
            if (impact.target == vehicle && impact.bullet?.def == hit.Weapon) impact.beforeScreen = hit.Amount;
        }

        internal static bool RoofHit(VehicleComponent part) =>
            impact.topEntry && part != null && part.vehicle == impact.target &&
            part.Depth == VehicleComponent.VehiclePartDepth.External &&
            (part.props.tags?.Contains("VP_Roof") == true ||
             part.props.key?.StartsWith("Roof", StringComparison.OrdinalIgnoreCase) == true);

        private static void BeginVanillaImpact(Bullet __instance, Thing __0, out Impact __state)
        {
            __state = impact;
            if (__0 is VehiclePawn vehicle && SmoothVehicleMod.Settings.EffectiveArmor)
                impact = new Impact { target = vehicle, bullet = __instance, point = __instance.ExactPosition };
            else impact = default;
        }

        private static void EndImpact(Impact __state) => impact = __state;

        private static bool Directed(DamageInfo hit) => hit.Def?.isRanged == true && !hit.Def.isExplosive
            && hit.Weapon?.projectile?.flyOverhead != true && hit.Angle >= 0f && hit.Angle <= 360f;

        private static void AdjustCrewDirection(VehiclePawn ___vehicle, DamageInfo dinfo, ref Rot4 dir)
        {
            if (dir.IsValid && Directed(dinfo) && VehiclePhysicsEngine.TryGetContinuousPose(___vehicle, out _, out float yaw, out _))
                dir = Rot4.FromAngleFlat(VehicleHeadingEngine.ClampAngle360(dinfo.Angle - yaw));
        }

        // The component dictionary is shared. Filter a corner's competing plates for this hit only.
        internal struct Faces
        {
            internal IntVec2 entry, exit, current, behind;
            internal bool entered, inside;
            internal bool topEntry;
            internal float bearing;
            internal VehicleComponentPosition incoming, outgoing;
            private List<VehicleComponent> entryParts;

            public List<VehicleComponent> At(IntVec2 cell, List<VehicleComponent> components)
            {
                if (incoming == VehicleComponentPosition.Empty) return components;
                // A grazing shot can enter and leave through different faces of one cell.
                bool exitPass = inside && cell == exit;
                if (!exitPass && cell != entry) return components;
                // Keep the true entry cell even when its roof is unarmored.
                if (topEntry && !inside)
                    return entryParts = components.FindAll(static p =>
                        p.Depth != VehicleComponent.VehiclePartDepth.External || RoofHit(p));
                var face = exitPass ? outgoing : incoming;
                List<VehicleComponent> filtered = null;
                for (int i = 0; i < components.Count; i++)
                {
                    var part = components[i];
                    if (part.Depth != VehicleComponent.VehiclePartDepth.External) continue;
                    var side = part.props.hitbox?.side;
                    var selected = face;
                    if (VehicleArmorRules.TurretYaw(part, out float turretYaw))
                        selected = (VehicleComponentPosition)(1 + Rot4.FromAngleFlat(Mathf.Repeat(bearing +
                            (exitPass ? 0f : 180f) - turretYaw, 360f)).AsInt);
                    if ((exitPass && face == VehicleComponentPosition.Empty) ||
                        (side is >= VehicleComponentPosition.Front and <= VehicleComponentPosition.Left && side != selected) ||
                        (exitPass && entryParts?.Contains(part) == true))
                    {
                        filtered ??= new List<VehicleComponent>(components);
                        filtered.Remove(part);
                    }
                }
                var result = filtered ?? components;
                if (!inside) entryParts = result;
                return result;
            }

            internal static bool IsPanel(VehicleComponent component) =>
                component.Depth == VehicleComponent.VehiclePartDepth.External &&
                (RoofHit(component) ||
                 (component.props.hitbox?.side is >= VehicleComponentPosition.Front and <= VehicleComponentPosition.Left &&
                  component.props.categories?.Count is not > 0 && component.props.tags?.Contains("VP_Screen") != true));
        }

        // Only change the rating read during damage resolution. UI stats, upgrade values
        // and CE's separate component-health check must retain their original units.
        private static void PatchArmorRating(Harmony harmony, Type type, string name)
        {
            var method = AccessTools.DeclaredMethod(type, name);
            if (method == null) return;
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(VehicleArmorOrientation),
                type == typeof(VehicleComponent) ? nameof(CheckVanilla) : nameof(CheckCe)),
                transpiler: new HarmonyMethod(typeof(VehicleArmorOrientation), nameof(AdjustRating)));
        }

        private static IEnumerable<CodeInstruction> AdjustRating(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            var rating = AccessTools.Method(typeof(VehicleComponent), nameof(VehicleComponent.ArmorRating),
                new[] { typeof(DamageArmorCategoryDef), typeof(float).MakeByRefType() });
            // VF is an instance method, CE is static with the component as its first argument.
            int damage = Array.FindIndex(original.GetParameters(), p => p.ParameterType == typeof(DamageInfo).MakeByRefType());
            int index = code.FindIndex(c => c.Calls(rating));
            if (damage < 0 || index < 0 || index != code.FindLastIndex(c => c.Calls(rating)))
            {
                Log.Warning("[Vehicle Physics] Unknown armor calculation in " + original + ", keeping original rating.");
                return code;
            }
            code[index].opcode = OpCodes.Call;
            code[index].operand = AccessTools.Method(typeof(VehicleArmorOrientation), nameof(ArmorForHit));
            code.Insert(index, CodeInstruction.LoadArgument(damage + (original.IsStatic ? 0 : 1)).MoveLabelsFrom(code[index]));
            return code;
        }

        internal static float ArmorForHit(VehicleComponent component, DamageArmorCategoryDef category,
            out float upgraded, ref DamageInfo hit)
        {
            float rating = component.ArmorRating(category, out upgraded);
            if (rating <= 0f || !SmoothVehicleMod.Settings.EffectiveArmor || hit.IgnoreArmor ||
                category?.armorRatingStat != StatDefOf.ArmorRating_Sharp || !Directed(hit) || !Faces.IsPanel(component) ||
                !VehiclePhysicsEngine.TryGetContinuousPose(component.vehicle, out _, out float yaw, out _))
                return rating;

            return VehicleArmorRules.Rating(component, rating, yaw, hit, out _);
        }

        private static bool CheckVanilla(VehicleComponent __instance, ref DamageInfo __0,
            ref VehicleComponent.Penetration __1)
        {
            if (!Deflect(__instance, ref __0)) return true;
            __1 = VehicleComponent.Penetration.Deflected;
            return false;
        }

        private static bool CheckCe(VehicleComponent __0, ref DamageInfo __1, ref bool __result)
        {
            if (!Deflect(__0, ref __1)) return true;
            __result = true;
            return false;
        }

        internal static bool Deflect(VehicleComponent part, ref DamageInfo hit)
        {
            var settings = SmoothVehicleMod.Settings;
            if (!settings.EffectiveArmor || !settings.ArmorRicochet || hit.IgnoreArmor || hit.Amount <= 0f ||
                !Faces.IsPanel(part) || hit.Def?.armorCategory?.armorRatingStat != StatDefOf.ArmorRating_Sharp ||
                !Directed(hit) || !VehiclePhysicsEngine.TryGetContinuousPose(part.vehicle, out _, out float yaw, out _))
                return false;
            bool roof = RoofHit(part);
            float rating = part.ArmorRating(hit.Def.armorCategory, out _);
            if (rating <= 0f) return false;
            VehicleArmorRules.Rating(part, rating, yaw, hit, out bool bounce);
            if (!bounce) return false;

            if (impact.target == part.vehicle && (impact.bullet is Bullet || impact.bullet?.def == hit.Weapon))
            {
                float heading = roof ? hit.Angle :
                    Mathf.Repeat(2f * VehicleArmorRules.PlateHeading(part, yaw) + 180f - hit.Angle, 360f);
                float remaining = impact.beforeScreen > 0f ? Mathf.Clamp01(hit.Amount / impact.beforeScreen) : 1f;
                if (VehicleRicochet.Reflect(impact.bullet, part.vehicle, impact.point, heading, hit, roof, remaining))
                    CH4AcKO3.ImmersionCore.Vfx.ArmorRicochetVfxPack.NotifyVehicleBounce(part.vehicle, hit, impact.point, heading);
            }
            else if (VehicleAmmunition.HasCE)
                CH4AcKO3.ImmersionCore.Vfx.ArmorRicochetVfxPack.NotifyVehicleDeflection(part.vehicle, hit, hit.Amount, true);
            hit.SetAmount(0f);
            return true;
        }

        private static bool Lookup(Dictionary<IntVec2, List<VehicleComponent>> cells, IntVec2 cell,
            out List<VehicleComponent> components, ref Faces faces)
        {
            if (!cells.TryGetValue(cell, out components)) return false;
            faces.current = cell;
            components = faces.At(cell, components);
            return true;
        }

        // VF selects components at one cell. CE builds a penetration path first and uses
        // its last dictionary lookup for each step. Keep all of their damage calculations.
        private static IEnumerable<CodeInstruction> AdjustPath(IEnumerable<CodeInstruction> instructions,
            ILGenerator generator, MethodBase original)
        {
            var code = instructions.ToList();
            bool ce = original.IsStatic;
            var lookup = AccessTools.Method(typeof(Dictionary<IntVec2, List<VehicleComponent>>), "TryGetValue");
            int index = code.FindLastIndex(c => c.Calls(lookup));
            var paths = code.FindAll(c => c.operand is MethodInfo m && m.DeclaringType == typeof(Enumerable)
                && m.Name == nameof(Enumerable.ToList) && m.ReturnType == typeof(List<IntVec3>));
            if (index < 0 || (ce && (paths.Count != 1 || code.IndexOf(paths[0]) >= index)))
            {
                Log.Warning("[Vehicle Physics] Unknown vehicle armor path in " + original + ", keeping original hit cells.");
                return code;
            }
            var faces = generator.DeclareLocal(typeof(Faces));
            code[index] = CodeInstruction.Call(typeof(VehicleArmorOrientation), nameof(Lookup));
            code.Insert(index, new CodeInstruction(OpCodes.Ldloca, faces));
            var trace = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(VehicleStatHandler), "vehicle")),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)2),
                new CodeInstruction(OpCodes.Ldloca, faces)
            };
            if (ce)
            {
                int layer = code.FindIndex(index, c => c.operand is MethodInfo m && m.Name == "TryPenetrateComponents");
                if (layer > index && VehicleArmorLayers.Bind((MethodInfo)code[layer].operand))
                {
                    code[layer] = CodeInstruction.Call(typeof(VehicleArmorLayers), nameof(VehicleArmorLayers.Resolve));
                    code.Insert(layer, new CodeInstruction(OpCodes.Ldloca, faces));
                }
                trace.Add(CodeInstruction.Call(typeof(VehicleArmorOrientation), nameof(CorrectCeCells)));
                code.InsertRange(code.IndexOf(paths[0]) + 1, trace);
            }
            else
            {
                trace.Add(new CodeInstruction(OpCodes.Ldnull));
                trace.Add(CodeInstruction.Call(typeof(VehicleArmorOrientation), nameof(TryTrace)));
                trace.Add(new CodeInstruction(OpCodes.Pop));
                code.InsertRange(0, trace);
            }
            return code;
        }

        private static List<IntVec3> CorrectCeCells(List<IntVec3> cells, VehiclePawn vehicle,
            ref DamageInfo dinfo, ref IntVec2 hitCell, out Faces faces)
        {
            TryTrace(vehicle, dinfo, ref hitCell, out faces, cells);
            return cells;
        }

        internal static bool TryTrace(VehiclePawn vehicle, DamageInfo hit, ref IntVec2 cell, out Faces faces, List<IntVec3> path)
        {
            faces = default;
            if (!Directed(hit) || !cell.IsValid ||
                !VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out var center, out float yaw, out _))
                return false;

            IntVec2 size = vehicle.VehicleDef.Size;
            Vector2 point;
            if (impact.target == vehicle && (impact.bullet is Bullet || impact.bullet?.def == hit.Weapon))
                point = new Vector2(impact.point.x, impact.point.z);
            else
            {
                // Invert VF's RotatedBy, including its asymmetric anchor for even-sized vehicles.
                int w = 1 - (size.x & 1), h = 1 - (size.z & 1);
                Vector2 offset = vehicle.Rotation.AsInt switch
                {
                    1 => new Vector2(cell.z, -cell.x),
                    2 => new Vector2(w - cell.x, h - cell.z),
                    3 => new Vector2(h - cell.z, cell.x - w),
                    _ => new Vector2(cell.x, cell.z)
                };
                point = new Vector2(vehicle.Position.x + 0.5f, vehicle.Position.z + 0.5f) + offset;
            }

            VehicleOBBCollision.ComputeObbAxes(yaw, out var right, out var forward);
            VehicleOBBCollision.ComputeObbAxes(hit.Angle - yaw, out _, out var dir);
            Vector2 local = new Vector2(Vector2.Dot(point - center, right) + size.x * 0.5f,
                                        Vector2.Dot(point - center, forward) + size.z * 0.5f);
            // VF already accepted the hit. If its footprint protrudes past the hull, keep
            // a grazing hit on the closest edge instead of redirecting it through the center.
            const float epsilon = 0.0001f;
            int dx = Math.Abs(dir.x) < ParallelTolerance ? 0 : Math.Sign(dir.x);
            int dz = Math.Abs(dir.y) < ParallelTolerance ? 0 : Math.Sign(dir.y);
            float tx = dx == 0 ? float.NegativeInfinity : ((dx > 0 ? 0 : size.x) - local.x) / dir.x;
            float tz = dz == 0 ? float.NegativeInfinity : ((dz > 0 ? 0 : size.z) - local.y) / dir.y;
            faces.bearing = hit.Angle;
            bool exact = impact.target == vehicle && impact.bullet?.def == hit.Weapon;
            faces.topEntry = exact && impact.topEntry;
            Vector2 entry = faces.topEntry ? local : local + dir * Mathf.Max(tx, tz);
            int x = Mathf.Clamp(Mathf.FloorToInt(entry.x + (dx < 0 ? -epsilon : epsilon)), 0, size.x - 1);
            int z = Mathf.Clamp(Mathf.FloorToInt(entry.y + (dz < 0 ? -epsilon : epsilon)), 0, size.z - 1);
            int minX = -(size.x - 1) / 2, minZ = -(size.z - 1) / 2;
            cell = new IntVec2(x + minX, z + minZ);
            faces.entry = cell;
            faces.exit = IntVec2.Invalid;
            faces.behind = IntVec2.Invalid;
            faces.incoming = faces.topEntry ? VehicleComponentPosition.Body : tx > tz
                ? (dx > 0 ? VehicleComponentPosition.Left : VehicleComponentPosition.Right)
                : (dz > 0 ? VehicleComponentPosition.Back : VehicleComponentPosition.Front);
            if (path == null) return true;

            // Visit each crossed cell in order. CE uses the first outside cell to test exit armor.
            path.Clear();
            if (entry.x < -epsilon || entry.x > size.x + epsilon || entry.y < -epsilon || entry.y > size.z + epsilon)
            {
                faces.exit = cell;
                path.Add(new IntVec3(cell.x, 0, cell.z));
                path.Add(new IntVec3(minX - 1, 0, minZ - 1));
                return true;
            }
            float toFloor = exact && impact.direction.y < -ParallelTolerance
                ? (impact.point.y - impact.floor) * impact.direction.MagnitudeHorizontal() / -impact.direction.y
                : float.PositiveInfinity;
            while (x >= 0 && x < size.x && z >= 0 && z < size.z)
            {
                path.Add(new IntVec3(x + minX, 0, z + minZ));
                tx = dx == 0 ? float.PositiveInfinity : (x + (dx > 0 ? 1 : 0) - entry.x) / dir.x;
                tz = dz == 0 ? float.PositiveInfinity : (z + (dz > 0 ? 1 : 0) - entry.y) / dir.y;
                if (toFloor < Mathf.Min(tx, tz))
                {
                    if (path.Count > 1) faces.behind = new IntVec2(path[1].x, path[1].z);
                    faces.exit = new IntVec2(x + minX, z + minZ);
                    path.Add(new IntVec3(minX - 1, 0, minZ - 1));
                    return true;
                }
                if (tx <= tz + epsilon) x += dx;
                if (tz <= tx + epsilon) z += dz;
            }
            if (path.Count > 1) faces.behind = new IntVec2(path[1].x, path[1].z);
            var last = path[path.Count - 1];
            faces.exit = new IntVec2(last.x, last.z);
            faces.outgoing = (x < 0 || x >= size.x) && (z >= 0 && z < size.z || tx < tz)
                ? (dx > 0 ? VehicleComponentPosition.Right : VehicleComponentPosition.Left)
                : (dz > 0 ? VehicleComponentPosition.Front : VehicleComponentPosition.Back);
            path.Add(new IntVec3(x + minX, 0, z + minZ));
            return true;
        }
    }
}
