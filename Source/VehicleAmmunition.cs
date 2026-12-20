using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using HarmonyLib;
using RimWorld;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class VehicleAmmunition
    {
        internal enum Kind { Unknown, Kinetic, AP, APCR, Heat, Sabot }
        private static readonly Dictionary<ThingDef, (Kind kind, float mm, float bore)> rounds = new();
        internal static bool HasCE { get; private set; }

        internal enum Scale { Fragment, Light, Rifle, Medium, Heavy, Indirect }

        private static readonly Dictionary<ThingDef, Scale> scales = new();
        private static readonly HashSet<ThingDef> secondary = new();
        private static readonly HashSet<ProjectileProperties> fragmentCarriers = new();
        private static readonly HashSet<ThingDef> propelled = new();
        private static readonly Regex Rocket = new(@"missile|rocket|(?<![a-z])(?:atgm|rpg)(?![a-z])", Options);

        private static readonly Dictionary<Def, bool> rocketCache = new();
        internal static bool IsRocket(Def def)
        {
            if (def == null) return false;
            if (!rocketCache.TryGetValue(def, out bool result))
            {
                result = def is ThingDef thing && propelled.Contains(thing) ||
                    Rocket.IsMatch(def.defName ?? "") || Rocket.IsMatch(OriginalLabel(def));
                rocketCache.Add(def, result);
            }
            return result;
        }

        internal static Scale EffectScale(ThingDef def)
        {
            if (def?.projectile == null) return Scale.Light;
            if (!scales.TryGetValue(def, out var scale)) scales.Add(def, scale = ClassifyEffect(def));
            return scale;
        }

        // Smoke and other harmless payloads use explosionRadius for coverage.
        private static bool IsUtility(ProjectileProperties p) =>
            p?.damageDef is { harmsHealth: false, isExplosive: false } && !fragmentCarriers.Contains(p);

        internal static float BlastRadius(ProjectileProperties p) =>
            IsUtility(p) ? 0f : p?.explosionRadius ?? 0f;

        internal static Scale ImpactScale(ThingDef def) =>
            IsUtility(def?.projectile) ? Scale.Light : EffectScale(def);

        // Shared effect size. Armor uses the diameter of the individual projectile instead.
        private static Scale ClassifyEffect(ThingDef def)
        {
            var p = def.projectile;
            string name = def.defName ?? "";
            bool Has(string token) => name.Contains(token, StringComparison.OrdinalIgnoreCase);
            if ((secondary.Contains(def) && p.explosionRadius <= 0f) || Has("Fragment") || Has("Shrapnel") || Has("Pellet") ||
                p.damageDef?.defName?.Contains("Fragment", StringComparison.OrdinalIgnoreCase) == true)
                return Scale.Fragment;
            if (p.flyOverhead) return Scale.Indirect;
            float blast = BlastRadius(p);

            float bore = Bore(def);
            if (bore >= 50f || blast >= 1.2f || IsRocket(def)) return Scale.Heavy;
            if (bore >= 12.7f || blast >= 0.9f) return Scale.Medium;
            if (bore > 0f) return bore >= 5f ? Scale.Rifle : Scale.Light;

            // Definitions without a bore still expose their damage and penetration.
            bool ce = rounds.ContainsKey(def);
            float damage = 0f, penetration = 0f;
            if (p.damageDef != null)
            {
                damage = p.GetDamageAmount(null);
                if (!ce) penetration = p.GetArmorPenetration(null);
            }
            if (damage >= (ce ? 120f : 55f) || penetration >= 0.45f) return Scale.Heavy;
            if (damage >= (ce ? 55f : 26f) || penetration >= 0.25f) return Scale.Medium;
            return damage >= 14f || p.speed >= 65f || penetration >= 0.16f ? Scale.Rifle : Scale.Light;
        }

        internal static (Kind kind, float mm) Round(ThingDef bullet) =>
            bullet != null && rounds.TryGetValue(bullet, out var r) ? (r.kind, r.mm) : default;

        internal static float Bore(Def def)
        {
            if (def == null) return 0f;
            if (def is ThingDef bullet && rounds.TryGetValue(bullet, out var r)) return r.bore;
            float label = Parse(OriginalLabel(def));
            return label > 0f ? label : Parse(def.defName, identifier: true);
        }

        private readonly record struct Source(Def Set, Def Ammo, Def Category);

        private static Dictionary<ThingDef, List<Source>> Sources()
        {
            var links = new Dictionary<ThingDef, List<Source>>();
            var setType = AccessTools.TypeByName("CombatExtended.AmmoSetDef");
            var link = AccessTools.TypeByName("CombatExtended.AmmoLink");
            var ammo = link?.GetField("ammo");
            var category = ammo?.FieldType.GetField("ammoClass");
            var projectile = link?.GetField("projectile");
            var types = setType?.GetField("ammoTypes");
            if (types == null) return links;
            var all = typeof(DefDatabase<>).MakeGenericType(setType).GetProperty("AllDefsListForReading");
            if (all?.GetValue(null) is not IEnumerable sets) return links;
            foreach (Def set in sets)
            {
                if (types.GetValue(set) is not IEnumerable items) continue;
                foreach (var item in items)
                {
                    if (projectile?.GetValue(item) is not ThingDef bullet || ammo?.GetValue(item) is not Def cartridge) continue;
                    if (!links.TryGetValue(bullet, out var list)) links.Add(bullet, list = new());
                    list.Add(new(set, cartridge, category?.GetValue(cartridge) as Def));
                }
            }
            return links;
        }

        // Secondary fragments sometimes have Bullet damage and inherit a penetrator's name.
        private static HashSet<ThingDef> Fragments()
        {
            var result = new HashSet<ThingDef>();
            var type = AccessTools.TypeByName("CombatExtended.CompProperties_Fragments");
            var field = type?.GetField("fragments");
            if (field == null) return result;
            foreach (var def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (def.comps == null) continue;
                foreach (var comp in def.comps)
                    if (type.IsInstanceOfType(comp) && field.GetValue(comp) is List<ThingDefCountClass> fragments)
                        foreach (var frag in fragments)
                        {
                            if (frag?.thingDef == null || frag.count <= 0) continue;
                            result.Add(frag.thingDef);
                            if (def.projectile != null) fragmentCarriers.Add(def.projectile);
                        }
            }
            return result;
        }

        internal static void ReadAmmunition(Type bulletType)
        {
            HasCE = true;
            rounds.Clear();
            var props = AccessTools.TypeByName("CombatExtended.ProjectilePropertiesCE");
            if (props == null) return;
            var penetration = props.GetField("armorPenetrationSharp");
            var diameter = props.GetField("diameter");
            var instant = props.GetField("isInstant");
            var pellets = props.GetField("pelletCount");
            var explosive = AccessTools.TypeByName("CombatExtended.CompProperties_ExplosiveCE");
            var links = Sources();
            scales.Clear();
            secondary.Clear();
            fragmentCarriers.Clear();
            propelled.Clear();
            rocketCache.Clear();
            var fuel = props.GetField("fuelTicks");
            var acceleration = props.GetField("speedGain");
            var fragments = Fragments();

            foreach (var bullet in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                var p = bullet.projectile;
                if (p == null || !props.IsInstanceOfType(p)) continue;
                links.TryGetValue(bullet, out var sources);
                var (hint, bore) = Identify(bullet, sources);
                Kind kind = Kind.Unknown;
                float mm = 0f;
                bool fragment = sources == null && fragments.Contains(bullet);
                if (fragment) secondary.Add(bullet);
                if (fuel?.GetValue(p) is int ticks && ticks > 0 && acceleration?.GetValue(p) is float gain && gain > 0f)
                    propelled.Add(bullet);
                if (!fragment && bulletType.IsAssignableFrom(bullet.thingClass) &&
                    !p.flyOverhead && instant?.GetValue(p) is not true &&
                    p.damageDef?.armorCategory?.armorRatingStat == StatDefOf.ArmorRating_Sharp && !p.damageDef.isExplosive &&
                    penetration?.GetValue(p) is float pen && pen > 0f)
                {
                    bool multiple = pellets?.GetValue(p) is int count && count > 1;
                    // Sharp damage alone also matches arrows and fragments. An unidentified explosive
                    // payload must not gain the ordinary bullet's ricochet behavior.
                    if (hint != Kind.Unknown) kind = multiple ? Kind.Kinetic : hint;
                    else if (p.damageDef == DamageDefOf.Bullet && p.explosionRadius <= 0f &&
                        (explosive == null || bullet.comps?.Exists(explosive.IsInstanceOfType) != true))
                        kind = Kind.Kinetic;

                    // CE's 1~1 is a placeholder. Never use the barrel bore for a pellet or sabot core.
                    if (kind is not (Kind.Unknown or Kind.Heat))
                    {
                        if (diameter?.GetValue(p) is FloatRange d && d.min == d.max && d.min > 0f && d.min != 1f && float.IsFinite(d.min))
                            mm = d.min;
                        else if (!multiple && kind != Kind.Sabot) mm = bore;
                    }
                }
                rounds[bullet] = (kind, mm, bore);
            }
        }

        private static (Kind, float) Identify(ThingDef bullet, List<Source> sources)
        {
            string label = OriginalLabel(bullet);
            Kind hint = Special(bullet.defName + " " + label);
            float bore = Parse(label);
            if (sources != null)
            {
                Kind linked = Kind.Unknown;
                float fromAmmo = 0f, fromSet = 0f, fromId = 0f;
                foreach (var source in sources)
                {
                    string cartridge = OriginalLabel(source.Ammo);
                    var type = Special(source.Category?.defName + " " + source.Ammo.defName + " " + cartridge);
                    if (type != Kind.Unknown)
                        linked = linked == Kind.Unknown || linked == type ? type : Kind.Kinetic;
                    Merge(ref fromAmmo, Parse(cartridge));
                    Merge(ref fromSet, Parse(OriginalLabel(source.Set)));
                    if (bore == 0f)
                    {
                        Merge(ref fromId, Parse(source.Ammo.defName, identifier: true));
                        Merge(ref fromId, Parse(source.Set.defName, identifier: true));
                    }
                }
                if (hint == Kind.Unknown) hint = linked;
                // A copied projectile label can be wrong. Require agreement before overriding it.
                if (fromAmmo > 0f && fromAmmo == fromSet) bore = fromAmmo;
                else if (bore == 0f) bore = fromAmmo != 0f ? fromAmmo : fromSet;
                if (bore == 0f) bore = fromId;
            }
            if (bore == 0f) bore = Parse(bullet.defName, identifier: true);
            return (hint, Math.Max(0f, bore));
        }

        // Read the original label, never a player's translation, for multiplayer consistency.
        private static string OriginalLabel(Def def)
        {
            if (def == null) return "";
            string key = def.defName + ".label";
            foreach (var package in LanguageDatabase.activeLanguage.defInjections)
                if (package.defType.IsAssignableFrom(def.GetType()) &&
                    package.injections.TryGetValue(key, out var entry) && entry.injected && !entry.isPlaceholder)
                    return entry.replacedString ?? "";
            return def.label ?? "";
        }

        private static void Merge(ref float value, float candidate)
        {
            if (candidate == 0f) return;
            if (value == 0f) value = candidate;
            else if (value != candidate) value = -1f; // conflicting sources, independent of load order
        }

        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex WordBoundary = new(@"(?<=[a-z])(?=[A-Z])");
        private static readonly Regex SpecialType = new(
            @"(?<![a-z])(?:(?<heat>heat(?:-?fs)?|hedp)|(?<rigid>apcr|composite[ _-]?rigid[ _-]?ap)|" +
            @"(?<sabot>sabot|ap(?:fs)?ds(?:-?t)?)|armou?r[-_ ]?piercing|ap(?:he|bc|cbc|i)?)(?![a-z])", Options);

        private static Kind Special(string name)
        {
            Kind result = Kind.Unknown;
            foreach (Match match in SpecialType.Matches(WordBoundary.Replace(name, " ")))
            {
                if (match.Groups["heat"].Success) return Kind.Heat;
                if (match.Groups["sabot"].Success) return Kind.Sabot;
                result = match.Groups["rigid"].Success || result == Kind.APCR ? Kind.APCR : Kind.AP;
            }
            return result;
        }

        // Compact IDs lose decimal points (762x54 and 762x385). Do not guess from case length.
        private static readonly Regex Caliber = new(
            @"(?<![0-9.,])(?<value>\d+(?:[.,]\d+)?)(?<pair>\s*[x×х]\s*\d+(?:[.,]\d+)?)?\s*(?<unit>mm|cm|毫米|厘米)" +
            @"|(?<![\da-z.,])(?<inch>(?<value>0?[.,]\d{2,3}))(?!\d)" +
            @"|(?<![\da-z.,])(?<value>\d+[.,]\d+)(?=\s*[x×х]\d)|^(?<value>\d+[.,]\d+)(?=\s+[a-z])", Options);

        internal static float Parse(string text, bool identifier = false)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            foreach (Match match in Caliber.Matches(text))
            {
                var g = match.Groups;
                string number = g["value"].Value;
                // A model suffix and the next word can look like a unit (9M120M + Missile).
                var unit = g["unit"];
                int end = unit.Index + unit.Length;
                if (identifier && unit.Success && end < text.Length &&
                    char.IsUpper(text[end - 1]) && char.IsLower(text[end])) continue;
                if (identifier && g["pair"].Success && !number.Contains('.') && !number.Contains(',')) continue;
                if (!float.TryParse(number.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float value))
                    continue;
                if (g["inch"].Success) value *= 25.4f;
                else if (g["unit"].Value == "厘米" || g["unit"].Value.Equals("cm", StringComparison.OrdinalIgnoreCase)) value *= 10f;
                if (value > 0f && float.IsFinite(value)) return value;
            }
            return 0f;
        }
    }
}
