using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    /// <summary>
    /// RimWorld 1.7 / Vehicle Framework 1.7 compatibility bridge for Combat Extended's VehicleArmorPatch:
    /// CE 1.6's VehiclesCompat.dll throws ReflectionTypeLoadException on VF 1.7 (VehiclePartDepth moved inside
    /// VehicleComponent), skipping Harmony patching of VehicleStatHandler.ApplyDamage and leaving CE vehicles
    /// on Vanilla armor math (where CE MPa armor values like 60..10000 block ~100% of damage!).
    /// Automatically yields if another VehiclesCompat prefix is already installed.
    /// </summary>
    internal static class CeVehicleArmorBridge
    {
        private static bool initialized;
        private static bool patched;

        // CE reflection handles (zero hard compile dependency on CombatExtended.dll)
        private static FieldInfo ceControllerSettingsField;
        private static FieldInfo cePatchArmorField;
        private static PropertyInfo cePatchArmorProp;
        private static FieldInfo ceExplosionPenMultField;
        private static Type ceProjPropsType;
        private static PropertyInfo ceBluntPenProp;
        private static FieldInfo ceBluntPenField;

        // VF 1.7 fast accessors
        private static Func<VehicleStatHandler, VehiclePawn> delegateGetStatVehicle;
        private static AccessTools.FieldRef<VehicleStatHandler, Dictionary<IntVec2, List<VehicleComponent>>> refCompLocations;
        private static Action<VehicleStatHandler> delegateRecalcHealth;
        private static Func<VehicleStatHandler, float, Rot4> delegateDirectionFromAngle;
        private static MethodInfo methodHitPawn;
        private static MethodInfo methodMirrorRotatedBy;
        private static FieldInfo fieldDebugCellHighlight;
        private static int debugHighlightTicks = 60;

        private delegate bool HitPawnDelegate(VehicleStatHandler stats, DamageInfo dinfo, VehicleComponent.VehiclePartDepth hitDepth, IntVec2 cell, Rot4 dir, out Pawn hitPawn, StringBuilder report);
        private static HitPawnDelegate delegateHitPawn;

        public static void ApplyPatchIfNeeded(Harmony harmony)
        {
            if (initialized || harmony == null)
            {
                return;
            }
            initialized = true;

            try
            {
                if (AccessTools.TypeByName("CombatExtended.CE_Utility") == null)
                {
                    return; // Combat Extended not loaded
                }

                MethodInfo mApply = AccessTools.Method(typeof(VehicleStatHandler), nameof(VehicleStatHandler.ApplyDamage),
                    new[] { typeof(DamageInfo), typeof(IntVec2) });
                if (mApply == null)
                {
                    Log.Warning("[SmoothVehicles] CeVehicleArmorBridge: VehicleStatHandler.ApplyDamage not found.");
                    return;
                }

                ResolveReflectionHandles();
                Patches existing = Harmony.GetPatchInfo(mApply);
                if (existing?.Prefixes != null)
                {
                    for (int i = 0; i < existing.Prefixes.Count; i++)
                    {
                        string owner = existing.Prefixes[i]?.owner ?? "";
                        if (owner.IndexOf("VehiclesCompat", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return; // CE's native VehiclesCompat already patched ApplyDamage
                        }
                    }
                }

                if (refCompLocations == null || delegateGetStatVehicle == null)
                {
                    Log.Warning("[SmoothVehicles] CeVehicleArmorBridge: VehicleStatHandler internals not found; skipping.");
                    return;
                }

                harmony.Patch(mApply,
                    prefix: new HarmonyMethod(typeof(CeVehicleArmorBridge), nameof(ApplyDamage_Prefix)) { priority = Priority.High });
                patched = true;
                Log.Message("[SmoothVehicles] Restored Combat Extended VehicleArmorPatch (ApplyDamageCE) for RimWorld 1.7.");
            }
            catch (Exception ex)
            {
                Log.Warning("[SmoothVehicles] CeVehicleArmorBridge initialization skipped: " + ex.Message);
            }
        }

        private static void ResolveReflectionHandles()
        {
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            Type ceCtrl = AccessTools.TypeByName("CombatExtended.Controller");
            if (ceCtrl != null)
            {
                ceControllerSettingsField = ceCtrl.GetField("settings", anyStatic);
                Type settingsType = ceControllerSettingsField?.FieldType ?? AccessTools.TypeByName("CombatExtended.Settings");
                if (settingsType != null)
                {
                    cePatchArmorField = settingsType.GetField("patchArmorDamage", anyInst);
                    cePatchArmorProp = settingsType.GetProperty("patchArmorDamage", anyInst);
                    ceExplosionPenMultField = settingsType.GetField("ExplosionPenMultiplier", anyInst);
                }
            }

            ceProjPropsType = AccessTools.TypeByName("CombatExtended.ProjectilePropertiesCE");
            if (ceProjPropsType != null)
            {
                ceBluntPenProp = ceProjPropsType.GetProperty("armorPenetrationBlunt", anyInst);
                ceBluntPenField = ceProjPropsType.GetField("armorPenetrationBlunt", anyInst);
            }

            PropertyInfo pVeh = AccessTools.Property(typeof(VehicleStatHandler), "Vehicle")
                                ?? AccessTools.Property(typeof(VehicleStatHandler), "vehicle");
            if (pVeh != null && pVeh.GetGetMethod(true) != null)
            {
                delegateGetStatVehicle = (Func<VehicleStatHandler, VehiclePawn>)Delegate.CreateDelegate(
                    typeof(Func<VehicleStatHandler, VehiclePawn>), pVeh.GetGetMethod(true));
            }
            else
            {
                FieldInfo fVeh = AccessTools.Field(typeof(VehicleStatHandler), "vehicle")
                                 ?? AccessTools.Field(typeof(VehicleStatHandler), "Vehicle");
                if (fVeh != null && fVeh.FieldType == typeof(VehiclePawn))
                {
                    var refVeh = AccessTools.FieldRefAccess<VehicleStatHandler, VehiclePawn>(fVeh.Name);
                    delegateGetStatVehicle = s => refVeh(s);
                }
            }

            FieldInfo fLoc = AccessTools.Field(typeof(VehicleStatHandler), "componentLocations");
            if (fLoc != null && fLoc.FieldType == typeof(Dictionary<IntVec2, List<VehicleComponent>>))
            {
                refCompLocations = AccessTools.FieldRefAccess<VehicleStatHandler, Dictionary<IntVec2, List<VehicleComponent>>>("componentLocations");
            }

            fieldDebugCellHighlight = AccessTools.Field(typeof(VehicleStatHandler), "debugCellHighlight");
            FieldInfo fTicks = AccessTools.Field(typeof(VehicleStatHandler), "TicksHighlighted");
            if (fTicks != null && fTicks.IsStatic && fTicks.GetValue(null) is int th && th > 0)
            {
                debugHighlightTicks = th;
            }

            MethodInfo mRecalc = AccessTools.Method(typeof(VehicleStatHandler), "RecalculateHealthPercent");
            if (mRecalc != null)
            {
                delegateRecalcHealth = AccessTools.MethodDelegate<Action<VehicleStatHandler>>(mRecalc);
            }

            MethodInfo mDir = AccessTools.Method(typeof(VehicleStatHandler), "DirectionFromAngle", new[] { typeof(float) });
            if (mDir != null)
            {
                delegateDirectionFromAngle = AccessTools.MethodDelegate<Func<VehicleStatHandler, float, Rot4>>(mDir);
            }

            methodHitPawn = AccessTools.Method(typeof(VehicleStatHandler), "HitPawn",
                new[] { typeof(DamageInfo), typeof(VehicleComponent.VehiclePartDepth), typeof(IntVec2), typeof(Rot4), typeof(Pawn).MakeByRefType(), typeof(StringBuilder) });
            if (methodHitPawn != null)
            {
                try
                {
                    delegateHitPawn = (HitPawnDelegate)Delegate.CreateDelegate(typeof(HitPawnDelegate), methodHitPawn, throwOnBindFailure: false);
                }
                catch
                {
                    delegateHitPawn = null;
                }
            }

            methodMirrorRotatedBy = AccessTools.Method(typeof(SmashTools.Ext_Math), "MirrorRotatedBy",
                new[] { typeof(IntVec2), typeof(Rot4), typeof(IntVec2) });
        }

        internal static List<VehicleComponent> PartsAt(VehicleStatHandler stats, IntVec2 cell) =>
            refCompLocations != null && refCompLocations(stats).TryGetValue(cell, out var parts) ? parts : null;

        private static bool ShouldPatchArmorDamage()
        {
            if (ceControllerSettingsField == null)
            {
                return true;
            }
            try
            {
                object settings = ceControllerSettingsField.GetValue(null);
                if (settings == null) return true;
                if (cePatchArmorField != null && cePatchArmorField.GetValue(settings) is bool bf)
                {
                    return bf;
                }
                if (cePatchArmorProp != null && cePatchArmorProp.GetValue(settings, null) is bool bp)
                {
                    return bp;
                }
            }
            catch { }
            return true;
        }

        private static float GetProjectileBluntPen(ThingDef weaponDef)
        {
            ProjectileProperties props = weaponDef?.projectile;
            if (props == null || ceProjPropsType == null || !ceProjPropsType.IsInstanceOfType(props))
            {
                return 0f;
            }
            try
            {
                if (ceBluntPenProp != null && ceBluntPenProp.GetValue(props, null) is float fp)
                {
                    return fp;
                }
                if (ceBluntPenField != null && ceBluntPenField.GetValue(props) is float ff)
                {
                    return ff;
                }
            }
            catch { }
            return 0f;
        }

        private static bool ApplyDamage_Prefix(VehicleStatHandler __instance, DamageInfo dinfo, IntVec2 hitCell)
        {
            if (!patched || __instance == null || delegateGetStatVehicle == null || delegateGetStatVehicle(__instance) == null || !ShouldPatchArmorDamage())
            {
                return true;
            }
            StringBuilder report = VehicleMod.settings.debug.debugLogging ? new StringBuilder() : null;
            ApplyDamageCE(__instance, ref dinfo, hitCell, report);
            if (report != null && VehicleMod.settings.debug.debugLogging)
            {
                Log.Message(report.ToString());
            }
            return false;
        }

        private static void ApplyDamageCE(VehicleStatHandler stats, ref DamageInfo dinfo, IntVec2 hitCell, StringBuilder report)
        {
            DamageDef def = dinfo.Def;
            VehiclePawn vehicle = delegateGetStatVehicle(stats);
            if (vehicle == null || vehicle.Destroyed || def == null)
            {
                return;
            }

            float damage = def.harmsHealth ? dinfo.Amount : 0f;
            report?.AppendLine("-- CE DAMAGE REPORT (Bridge 1.7) --");
            report?.AppendLine($"Base Damage: {damage}, Def: {def}, HitCell: {hitCell}");

            damage = AdjustDamage(damage, dinfo, report);
            if (damage <= 0f)
            {
                report?.AppendLine("Final Damage <= 0. Exiting.");
                return;
            }

            dinfo.SetAmount(damage);
            VehicleArmorLayers.Penetration(ref dinfo) = Mathf.Max(0f, dinfo.ArmorPenetrationInt);

            List<IntVec3> cells = new List<IntVec3>(16);
            if (!VehicleArmorOrientation.TryTrace(vehicle, dinfo, ref hitCell, out var faces, cells))
                BuildLegacyPath(vehicle, dinfo, hitCell, cells);

            Dictionary<IntVec2, List<VehicleComponent>> compLocs = refCompLocations(stats);
            bool isSharp = dinfo.Def?.armorCategory?.armorRatingStat == StatDefOf.ArmorRating_Sharp;
            bool inside = false;
            int cdirection = 1;
            int stop = cells.Count;
            int cidx = 0;
            VehicleComponent.Penetration penetration = VehicleComponent.Penetration.Deflected;
            VehicleComponent.VehiclePartDepth hitDepth = VehicleComponent.VehiclePartDepth.External;
            int hcount = 0;

            while (cidx < stop && cidx > -1)
            {
                if (++hcount > 100 || dinfo.Amount <= 0f)
                {
                    break;
                }

                IntVec3 cell = cells[cidx];
                IntVec2 cell2 = new IntVec2(cell.x, cell.z);

                if (VehicleMod.settings.debug.debugDrawHitbox && fieldDebugCellHighlight != null)
                {
                    IntVec2 renderCell = cell2;
                    if (vehicle.Rotation != Rot4.North && methodMirrorRotatedBy != null)
                    {
                        try
                        {
                            renderCell = (IntVec2)methodMirrorRotatedBy.Invoke(null, new object[] { renderCell, vehicle.Rotation, vehicle.VehicleDef.Size });
                        }
                        catch { }
                    }
                    if (fieldDebugCellHighlight.GetValue(stats) is List<Pair<IntVec2, int>> dbgList)
                    {
                        dbgList.Add(new Pair<IntVec2, int>(renderCell, debugHighlightTicks));
                    }
                }

                if (compLocs != null && compLocs.TryGetValue(cell2, out List<VehicleComponent> components) && components != null)
                {
                    faces.current = cell2;
                    bool penetrated = VehicleArmorLayers.ResolveBridge(stats, ref dinfo, faces.At(cell2, components), hitDepth, report, ref faces, out bool anyArmorDamaged);
                    if (!inside)
                    {
                        if (penetrated)
                        {
                            inside = true;
                            penetration = VehicleComponent.Penetration.Penetrated;
                            hitDepth = VehicleComponent.VehiclePartDepth.Internal;
                            continue;
                        }

                        if (anyArmorDamaged && penetration == VehicleComponent.Penetration.Deflected)
                        {
                            penetration = VehicleComponent.Penetration.Diminished;
                        }

                        if (isSharp)
                        {
                            float bluntPen = GetProjectileBluntPen(dinfo.Weapon);
                            isSharp = false;
                            dinfo = new DamageInfo(
                                DamageDefOf.Blunt,
                                dinfo.Amount,
                                bluntPen,
                                dinfo.Angle,
                                dinfo.Instigator,
                                dinfo.HitPart,
                                dinfo.Weapon,
                                dinfo.Category,
                                dinfo.IntendedTarget,
                                dinfo.InstigatorGuilty,
                                dinfo.SpawnFilth);
                            continue;
                        }
                        break;
                    }
                    else
                    {
                        if (penetrated)
                        {
                            if (hitDepth == VehicleComponent.VehiclePartDepth.External)
                            {
                                break;
                            }
                            if (TryHitPawnAtCell(stats, dinfo, hitDepth, cell2, report, out Pawn hitPawn))
                            {
                                report?.AppendLine($"Hit {hitPawn} at {cell2} for {dinfo.Amount}");
                            }
                            cidx += cdirection;
                            continue;
                        }
                        else
                        {
                            if (hitDepth == VehicleComponent.VehiclePartDepth.External)
                            {
                                hitDepth = VehicleComponent.VehiclePartDepth.Internal;
                                cidx += cdirection;
                                continue;
                            }
                            else
                            {
                                hitDepth = VehicleComponent.VehiclePartDepth.External;
                                continue;
                            }
                        }
                    }
                }
                else
                {
                    if (inside)
                    {
                        hitDepth = VehicleComponent.VehiclePartDepth.External;
                        cdirection *= -1;
                        cidx += cdirection;
                        continue;
                    }
                    cidx += cdirection;
                }
            }

            if (!vehicle.Destroyed)
            {
                vehicle.Notify_DamageImpact(new VehicleComponent.DamageResult()
                {
                    penetration = penetration,
                    damageInfo = dinfo,
                    cell = hitCell
                });
                delegateRecalcHealth?.Invoke(stats);
            }
        }

        private static void BuildLegacyPath(VehiclePawn vehicle, DamageInfo dinfo, IntVec2 hitCell, List<IntVec3> cells)
        {
            float maxLength = vehicle.VehicleDef.Size.x + vehicle.VehicleDef.Size.z;
            Vector3 direction = new Vector3(
                Mathf.Sin(Mathf.Deg2Rad * dinfo.Angle) * maxLength,
                0f,
                Mathf.Cos(Mathf.Deg2Rad * dinfo.Angle) * maxLength);
            if (vehicle.Rotation == Rot4.East)
            {
                direction = new Vector3(-direction.z, 0f, -direction.x);
            }
            else if (vehicle.Rotation == Rot4.West)
            {
                direction = new Vector3(direction.z, 0f, direction.x);
            }

            IntVec3 hc3 = new IntVec3(hitCell.x, 0, hitCell.z);
            Vector3 position = hc3.ToVector3();
            IntVec3 maxPosition = (position + direction).ToIntVec3();

            HashSet<IntVec3> seenCells = new HashSet<IntVec3>();
            foreach (IntVec3 c in GenSight.PointsOnLineOfSight(hc3, maxPosition))
            {
                if (seenCells.Add(c)) cells.Add(c);
            }
            if (seenCells.Add(hc3)) cells.Add(hc3);
            if (seenCells.Add(maxPosition)) cells.Add(maxPosition);
            cells.Sort((a, b) => (a.ToVector3Shifted() - position).MagnitudeHorizontalSquared()
                .CompareTo((b.ToVector3Shifted() - position).MagnitudeHorizontalSquared()));
        }

        internal static bool TryHitPawnAtCell(VehicleStatHandler stats, DamageInfo dinfo, VehicleComponent.VehiclePartDepth hitDepth, IntVec2 cell2, StringBuilder report, out Pawn hitPawn, bool exact = false)
        {
            hitPawn = null;
            Rot4 dir = exact ? Rot4.Invalid : delegateDirectionFromAngle?.Invoke(stats, dinfo.Angle) ?? Rot4.North;
            if (delegateHitPawn != null)
            {
                return delegateHitPawn(stats, dinfo, hitDepth, cell2, dir, out hitPawn, report);
            }
            if (methodHitPawn != null)
            {
                object[] args = { dinfo, hitDepth, cell2, dir, null, report };
                bool hit = methodHitPawn.Invoke(stats, args) is bool h && h;
                hitPawn = args[4] as Pawn;
                return hit;
            }
            return false;
        }

        internal static bool TryPenetrateComponents(
            ref DamageInfo dinfo,
            List<VehicleComponent> components,
            VehicleComponent.VehiclePartDepth hitDepth,
            StringBuilder report,
            out bool anyArmorDamaged)
        {
            anyArmorDamaged = false;
            List<VehicleComponent> candidates = new List<VehicleComponent>(components.Count);
            for (int i = 0; i < components.Count; i++)
            {
                VehicleComponent comp = components[i];
                if (comp != null && comp.Depth == hitDepth && comp.HealthPercent > 0f)
                {
                    candidates.Add(comp);
                }
            }
            foreach (var component in candidates.OrderBy(c => Rand.Value * c.props.hitWeight))
            {
                if (HitComponent(component, ref dinfo, report, out bool damagedArmor))
                {
                    anyArmorDamaged |= damagedArmor;
                    return false;
                }
                anyArmorDamaged |= damagedArmor;
                if (hitDepth == VehicleComponent.VehiclePartDepth.Internal)
                {
                    break;
                }
            }
            return true;
        }

        private static bool HitComponent(
            VehicleComponent component,
            ref DamageInfo dinfo,
            StringBuilder report,
            out bool damagedArmor)
        {
            damagedArmor = false;
            if (VehicleArmorOrientation.Deflect(component, ref dinfo)) return true;
            ref float penAmount = ref VehicleArmorLayers.Penetration(ref dinfo);
            DamageArmorCategoryDef armorCategoryDef = dinfo.Def?.armorCategory;
            float armorAmount = (!dinfo.IgnoreArmor && armorCategoryDef != null)
                ? component.Efficiency * VehicleArmorOrientation.ArmorForHit(component, armorCategoryDef, out _, ref dinfo)
                : 0f;
            float dmgAmount = dinfo.Amount;
            float origAmount = dmgAmount;
            bool isSharp = armorCategoryDef?.armorRatingStat == StatDefOf.ArmorRating_Sharp;
            float armorDamage = 0f;

            bool deflected = armorAmount > 0.0001f && DamageArmor(isSharp, armorAmount, ref penAmount, ref dmgAmount, out armorDamage);
            if (armorDamage > 0.001f)
            {
                damagedArmor = true;
            }
            dmgAmount += DamageComponent(component, armorDamage, dinfo, deflected ? VehicleComponent.Penetration.Diminished : VehicleComponent.Penetration.Penetrated);

            if (!deflected && component.Health > 0.0001f)
            {
                deflected = DamageArmor(isSharp, component.Health / 50f, ref penAmount, ref dmgAmount, out armorDamage);
                dmgAmount += DamageComponent(component, armorDamage, dinfo, VehicleComponent.Penetration.Penetrated);
            }

            dinfo.SetAmount(dmgAmount);
            if (deflected && armorAmount > 0.0001f && dinfo.Def != null && (dinfo.Def.isRanged || isSharp))
            {
                CH4AcKO3.ImmersionCore.Vfx.ArmorRicochetVfxPack.NotifyVehicleDeflection(
                    component.vehicle, dinfo, origAmount, isFullRicochet: dmgAmount <= 0.05f);
            }
            report?.AppendLine($"Hit {component.props.key}: deflected={deflected}, remDmg={dmgAmount:F1}, remPen={penAmount:F1}");
            return deflected;
        }

        private static float DamageComponent(VehicleComponent component, float damageAmount, DamageInfo dinfo, VehicleComponent.Penetration pen)
        {
            if (damageAmount <= 0f)
            {
                return 0f;
            }
            float curHp = component.Health;
            float overdamage = 0f;
            if (damageAmount > curHp)
            {
                overdamage = damageAmount - curHp;
                component.SetHealth(0f);
            }
            else
            {
                component.SetHealth(curHp - damageAmount);
            }

            if (!component.props.reactors.NullOrEmpty())
            {
                foreach (Reactor reactor in component.props.reactors)
                {
                    reactor.Hit(component.vehicle, component, ref dinfo, pen);
                }
            }

            component.vehicle.EventRegistry[VehicleEventDefOf.DamageTaken].ExecuteEvents();
            if (component.vehicle.GetStatValue(VehicleStatDefOf.MoveSpeed) <= 0.1f)
            {
                component.vehicle.ignition.Drafted = false;
            }
            if (component.vehicle.Spawned && component.vehicle.GetStatValue(VehicleStatDefOf.BodyIntegrity) < 0.01f)
            {
                component.vehicle.Kill(dinfo);
            }
            return overdamage;
        }

        private static bool DamageArmor(bool isSharp, float armorAmount, ref float penAmount, ref float dmgAmount, out float armorDamage)
        {
            if (armorAmount <= 0.0001f)
            {
                armorDamage = 0f;
                return false;
            }
            if (penAmount <= 0.0001f)
            {
                armorDamage = 0f;
                return true;
            }

            float newPenAmount = penAmount - armorAmount;
            bool deflected = armorAmount > penAmount;
            float dmgMult = Mathf.Clamp01(newPenAmount / penAmount);
            if (dmgMult <= 0f)
            {
                deflected = true;
            }
            float newDmgAmount = dmgAmount * dmgMult;
            float blockedDamage = dmgAmount - newDmgAmount;
            if (!isSharp && (penAmount / armorAmount) < 0.5f)
            {
                armorDamage = 0f;
                deflected = true;
            }
            else
            {
                float penRatio = penAmount / armorAmount;
                armorDamage = blockedDamage * Mathf.Min(1.0f, penRatio * penRatio) + newDmgAmount * Mathf.Clamp01(armorAmount / penAmount);
            }
            penAmount = Mathf.Max(0f, newPenAmount);
            dmgAmount = newDmgAmount;
            return deflected;
        }

        private static float AdjustDamage(float damage, DamageInfo dinfo, StringBuilder report)
        {
            if (dinfo.Weapon?.GetModExtension<VehicleDamageMultiplierDefModExtension>() is VehicleDamageMultiplierDefModExtension weaponMultiplier)
            {
                damage *= weaponMultiplier.multiplier;
                report?.AppendLine($"WeaponMult: {weaponMultiplier.multiplier}");
            }
            if (dinfo.Instigator?.def?.GetModExtension<VehicleDamageMultiplierDefModExtension>() is VehicleDamageMultiplierDefModExtension defMultiplier)
            {
                damage *= defMultiplier.multiplier;
                report?.AppendLine($"InstigatorMult: {defMultiplier.multiplier}");
            }
            if (dinfo.Def.isRanged)
            {
                damage *= VehicleMod.settings.main.rangedDamageMultiplier;
            }
            else if (dinfo.Def.isExplosive)
            {
                damage *= VehicleMod.settings.main.explosiveDamageMultiplier;
            }
            else
            {
                damage *= VehicleMod.settings.main.meleeDamageMultiplier;
            }
            return damage;
        }
    }
}
