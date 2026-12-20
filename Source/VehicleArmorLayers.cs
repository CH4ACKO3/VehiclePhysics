using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;
using Depth = Vehicles.VehicleComponent.VehiclePartDepth;
using Faces = CH4AcKO3.VehicleTurretStabilizer.VehicleArmorOrientation.Faces;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class VehicleArmorLayers
    {
        internal delegate bool Layer(VehicleStatHandler stats, ref DamageInfo hit,
            List<VehicleComponent> parts, Depth depth, StringBuilder report);
        private static Layer native;
        internal static readonly AccessTools.StructFieldRef<DamageInfo, float> Penetration =
            AccessTools.StructFieldRefAccess<DamageInfo, float>("armorPenetrationInt");

        internal static bool Bind(MethodInfo method)
        {
            native = Delegate.CreateDelegate(typeof(Layer), method, false) as Layer;
            return native != null;
        }

        internal static bool Resolve(VehicleStatHandler stats, ref DamageInfo hit,
            List<VehicleComponent> parts, Depth depth, StringBuilder report, ref Faces faces) =>
            ResolveBridge(stats, ref hit, parts, depth, report, ref faces, out _, native);

        internal static bool ResolveBridge(VehicleStatHandler stats, ref DamageInfo hit,
            List<VehicleComponent> parts, Depth depth, StringBuilder report, ref Faces faces,
            out bool damaged, Layer layer = null)
        {
            damaged = false;
            if (depth == Depth.Internal) faces.inside = true;
            var settings = SmoothVehicleMod.Settings;
            bool exit = faces.inside && faces.current == faces.exit;
            if (!settings.EffectiveArmor || depth != Depth.External ||
                (!exit && (faces.entered || faces.current != faces.entry)) ||
                faces.incoming == VehicleComponentPosition.Empty ||
                hit.IgnoreArmor || hit.Def.armorCategory?.armorRatingStat != StatDefOf.ArmorRating_Sharp)
                return Apply(stats, ref hit, parts, depth, report, layer, out damaged);

            faces.entered = true;
            var side = exit ? faces.outgoing : faces.incoming;
            VehicleComponent plate = null, screen = null;
            int outside = 0, panels = 0;
            foreach (var part in parts)
            {
                if (part.Depth != Depth.External || part.HealthPercent <= 0f) continue;
                outside++;
                if (Faces.IsPanel(part))
                {
                    panels++;
                    if (plate == null && part.ArmorRating(hit.Def.armorCategory, out _) > 0f)
                        plate = part;
                    continue;
                }
                if (part.props.hitbox?.side != side) continue;
                if (part.props.tags?.Contains("VP_Screen") == true ||
                    (part.props.tags?.Contains("Wheel") == true &&
                     VehicleStatConverter.NativeDriveType(part.vehicle.VehicleDef) == VehicleDriveType.Tracked))
                    screen = part;
            }
            var kind = VehicleAmmunition.Round(hit.Weapon).kind;
            if (plate == null)
                return Apply(stats, ref hit, parts, depth, report, layer, out damaged);

            // CE shuffles parts within a layer. Keep each physical layer separate.
            if (!exit && settings.ArmorScreens && screen != null &&
                side is VehicleComponentPosition.Left or VehicleComponentPosition.Right)
            {
                report?.AppendLine("Screen: " + screen.props.key);
                VehicleArmorOrientation.BeforeScreen(plate.vehicle, hit);
                if (!Apply(stats, ref hit, new List<VehicleComponent> { screen }, depth, report, layer, out damaged) ||
                    hit.Amount <= 0f || plate.vehicle.Destroyed) return false;
                parts = new List<VehicleComponent>(parts);
                parts.Remove(screen);
                outside--;
                float gap = plate.vehicle.VehicleDef.GetModExtension<SmoothVehicleExtension>()?.sideScreenGapMm ?? 0f;
                if (kind == VehicleAmmunition.Kind.Heat && gap > 0f &&
                    VehiclePhysicsEngine.TryGetContinuousPose(plate.vehicle, out _, out float yaw, out _))
                {
                    // WoT 8.6: 5% per 10 cm of travel after the screen.
                    float cosine = Mathf.Abs(Mathf.Sin((hit.Angle - yaw) * Mathf.Deg2Rad)) *
                        VehicleArmorOrientation.HorizontalFraction(plate.vehicle, hit);
                    if (cosine > VehicleArmorOrientation.ParallelTolerance)
                    {
                        Penetration(ref hit) *= Mathf.Clamp01(1f - 0.05f * gap / (100f * cosine));
                        if (hit.ArmorPenetrationInt <= 0f)
                        {
                            hit.SetAmount(0f);
                            return false;
                        }
                    }
                }
            }

            float before = hit.Amount;
            // A cell may contain both add-on armor and a hull plate. Resolve every plate
            // before transferring any damage to the compartment behind them.
            bool separate = outside > panels;
            var armor = separate ? parts.FindAll(Faces.IsPanel) : parts;
            bool passed = Apply(stats, ref hit, armor, depth, report, layer, out bool hullDamage);
            damaged |= hullDamage;
            if (!passed || hit.Amount <= 0f || plate.vehicle.Destroyed) return false;
            float loss = before - hit.Amount;
            if (separate)
            {
                var rest = parts.FindAll(static part => !Faces.IsPanel(part));
                passed = Apply(stats, ref hit, rest, depth, report, layer, out bool otherDamage);
                damaged |= otherDamage;
                if (!passed || hit.Amount <= 0f || plate.vehicle.Destroyed) return false;
            }
            if (!exit && settings.ArmorSpall && kind != VehicleAmmunition.Kind.Unknown &&
                faces.behind.IsValid && loss > 0f)
                Spall(stats, ref hit, faces.behind, loss, report, layer);
            return hit.Amount > 0f;
        }

        private static bool Apply(VehicleStatHandler stats, ref DamageInfo hit, List<VehicleComponent> parts,
            Depth depth, StringBuilder report, Layer layer, out bool damaged)
        {
            damaged = false;
            return layer != null ? layer(stats, ref hit, parts, depth, report) :
                CeVehicleArmorBridge.TryPenetrateComponents(ref hit, parts, depth, report, out damaged);
        }

        // Divert part of the remaining hit into one CE fragment. Never spawn another map projectile.
        private static void Spall(VehicleStatHandler stats, ref DamageInfo hit, IntVec2 cell, float loss,
            StringBuilder report, Layer layer)
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail("Fragment_Small");
            var props = def?.projectile;
            if (props?.damageDef == null || props.GetType().GetField("armorPenetrationSharp")?.GetValue(props) is not float pen) return;
            float amount = Mathf.Min(Mathf.Min(loss, hit.Amount), props.GetDamageAmount(null));
            if (amount <= 0f) return;
            var fragment = new DamageInfo(props.damageDef, amount, pen, hit.Angle, hit.Instigator, null, def,
                hit.Category, hit.IntendedTarget, hit.InstigatorGuilty, hit.SpawnFilth);
            // CE supplies the impact height. Let the pawn damage worker select the part
            // in that band and apply only the equipment covering it, once.
            fragment.SetBodyRegion(hit.Height, BodyPartDepth.Outside);
            if (!CeVehicleArmorBridge.TryHitPawnAtCell(stats, fragment, Depth.Internal, cell, report, out _, exact: true))
            {
                var targets = CeVehicleArmorBridge.PartsAt(stats, cell);
                if (targets == null || !targets.Exists(p => p.Depth == Depth.Internal && p.Health > 0f)) return;
                Apply(stats, ref fragment, targets, Depth.Internal, report, layer, out _);
            }
            report?.AppendLine($"Internal spall: {cell} {amount}");
            hit.SetAmount(hit.Amount - amount);
        }
    }
}
