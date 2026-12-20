using System;
using Kind = CH4AcKO3.VehicleTurretStabilizer.VehicleAmmunition.Kind;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class VehicleArmorRules
    {
        internal static float Normal(VehicleComponentPosition face) => face switch
        {
            VehicleComponentPosition.Left => 270f,
            VehicleComponentPosition.Right => 90f,
            VehicleComponentPosition.Back => 180f,
            _ => 0f
        };

        // A mod can bind a directional armor component with VP_Turret:<VF turret key>.
        // Read the simulation transform. VF's rotation getter also updates its lock.
        internal static bool TurretYaw(VehicleComponent part, out float yaw)
        {
            yaw = 0f;
            const string prefix = "VP_Turret:";
            if (part.props.tags is not { Count: > 0 } tags) return false;
            foreach (var tag in tags)
            {
                if (tag == null || !tag.StartsWith(prefix, StringComparison.Ordinal) ||
                    part.vehicle.CompVehicleTurrets?.Turrets is not { } mounts) continue;
                foreach (var turret in mounts)
                {
                    if (!tag.AsSpan(prefix.Length).SequenceEqual(turret.key.AsSpan())) continue;
                    if (!turret.IsTargetable && turret.attachedTo == null) return false;
                    for (var mount = turret; mount != null; mount = mount.attachedTo)
                        yaw += mount.Transform.rotation;
                    return true;
                }
            }
            return false;
        }

        internal static float PlateHeading(VehicleComponent part, float yaw) =>
            (TurretYaw(part, out float turret) ? turret : yaw) + Normal(part.props.hitbox.side);

        // World of Tanks impact thresholds; Blitz normalization and caliber rules.
        // Only the armor test uses normalization. The ray and the plate normal stay unchanged.
        internal static float Rating(VehicleComponent component, float rating, float yaw, DamageInfo hit, out bool ricochet)
        {
            ricochet = false;
            var settings = SmoothVehicleMod.Settings;
            float horizontal = VehicleArmorOrientation.HorizontalFraction(component.vehicle, hit);
            bool roof = VehicleArmorOrientation.RoofHit(component);
            float incidence = roof ? 0f : Mathf.Abs(Mathf.DeltaAngle(PlateHeading(component, yaw) + 180f, hit.Angle));
            float angle = Mathf.Min(incidence, 180f - incidence);
            if (roof) angle = Mathf.Asin(Mathf.Clamp01(horizontal)) * Mathf.Rad2Deg;
            else if (horizontal < 1f)
                angle = Mathf.Acos(Mathf.Clamp01(horizontal * Mathf.Cos(angle * Mathf.Deg2Rad))) * Mathf.Rad2Deg;
            if (angle >= 90f) return rating;
            var (kind, mm) = VehicleAmmunition.Round(hit.Weapon);
            if (!VehicleAmmunition.HasCE && hit.Def == DamageDefOf.Bullet) kind = Kind.Kinetic;
            if (incidence < 90f && kind != Kind.Unknown && component.Efficiency > 0f)
            {
                float ratio = settings.ArmorOvermatch ? mm / rating : 0f;
                if (settings.ArmorRicochet && ratio <= 3f && angle > (kind == Kind.Heat ? 85f : 70f))
                {
                    ricochet = true;
                    return rating;
                }
                if (settings.ArmorNormalization && kind is Kind.AP or Kind.APCR)
                {
                    float correction = kind == Kind.AP ? 5f : 2f;
                    if (ratio > 2f) correction *= 1.4f * ratio / 2f;
                    angle = Mathf.Max(0f, angle - correction);
                }
            }
            return rating / Mathf.Cos(angle * Mathf.Deg2Rad);
        }
    }
}
