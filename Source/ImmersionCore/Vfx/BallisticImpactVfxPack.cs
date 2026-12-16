using System;
using System.Collections.Generic;
using System.Reflection;
using CH4AcKO3.ImmersionCore.Modules;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace CH4AcKO3.ImmersionCore.Vfx
{
    public static class BallisticImpactVfxPack
    {
        public const string ModuleId = "core.ballistic_impact_vfx";
        private enum Tier { Fragment, SmallArms, Autocannon, CannonOrExplosive }
        private enum Surface { Stone, Metal, Wood, Foliage, Soil, Sand, Mud, Water, Ice, Snow, Flesh }

        private static readonly Dictionary<ThingDef, Tier> Tiers = new();
        private static readonly (int map, int x, int z, int tick)[] Recent = new (int, int, int, int)[96];
        private static int cursor, frame = -1, count;
        private static bool patched;
        [ThreadStatic] private static bool inCeImpactThrower;

        public static SimpleImmersionModule CreateModule() => new(ModuleId, "弹道与破片击中粒子及烟雾",
            ImmersionModuleCategory.SmokeAndWeather, defaultEnabled: true, onClear: Reset)
        {
            Description = "按石质/钢铁/木质/泥土/沙地/泥泞/水面/冰雪/血肉差分生成高速飞溅粒子与随风扩散烟尘（含 CE 弹药与破片去重）。"
        };

        private static bool IsActive() => !ImmersionCoreMod.Settings.safeVanillaBypass &&
            ImmersionCoreMod.Settings.enableAtmosphereAndVfx && ImmersionModuleRegistry.IsEnabled(ModuleId);

        public static void Reset()
        {
            Tiers.Clear();
            Array.Clear(Recent);
            cursor = count = 0;
            frame = -1;
        }

        public static void ClearMap(int mapId)
        {
            for (int i = 0; i < Recent.Length; i++)
                if (Recent[i].map == mapId) Recent[i] = default;
        }

        public static void ApplyPatches(Harmony harmony)
        {
            if (patched || harmony == null) return;
            patched = true;
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(Projectile)))
            {
                if (method.Name != "Impact" || method.IsStatic) continue;
                var args = method.GetParameters();
                if (args.Length == 2 && args[0].ParameterType == typeof(Thing) && args[1].ParameterType == typeof(bool))
                    Patch(method, nameof(VanillaImpact));
            }

            var ce = AccessTools.TypeByName("CombatExtended.ProjectileCE");
            if (ce == null || !typeof(Thing).IsAssignableFrom(ce)) return;
            // Harmony injects these fields without boxing or per-impact reflection.
            if (AccessTools.Field(ce, "origin")?.FieldType != typeof(Vector2) ||
                AccessTools.Field(ce, "exactPosition")?.FieldType != typeof(Vector3)) return;
            Type[] signature = { typeof(Thing) };
            if (!Patch(AccessTools.DeclaredMethod(ce, "Impact", signature), nameof(CeImpact))) return;

            // BulletCE and delayed explosions reach the base method. Only this building branch bypasses it.
            var bunker = AccessTools.TypeByName("CombatExtended.ProjectileCE_BunkerBuster");
            if (bunker != null && ce.IsAssignableFrom(bunker))
                Patch(AccessTools.DeclaredMethod(bunker, "Impact", signature), nameof(BunkerImpact));

            var thrower = AccessTools.TypeByName("ProjectileImpactFX.ImpactFleckThrower");
            if (thrower == null) return;
            foreach (var method in AccessTools.GetDeclaredMethods(thrower))
                if (method.Name == "ThrowFleck" && method.IsStatic &&
                    Patch(method, nameof(EnterThrower), nameof(ExitThrower)))
                {
                    Patch(AccessTools.DeclaredMethod(typeof(FleckManager), "CreateFleck",
                        new[] { typeof(FleckCreationData) }), nameof(AllowFleck));
                    break;
                }

            bool Patch(MethodInfo method, string prefix, string finalizer = null)
            {
                if (method == null) return false;
                try
                {
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(BallisticImpactVfxPack), prefix),
                        finalizer: finalizer == null ? null : new HarmonyMethod(typeof(BallisticImpactVfxPack), finalizer));
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Warning($"[ImmersionCore] Skipping impact VFX patch for {method}: {ex.Message}");
                    return false;
                }
            }
        }

        private static void EnterThrower(out bool __state)
        {
            __state = inCeImpactThrower;
            inCeImpactThrower = true;
        }

        private static void ExitThrower(bool __state) => inCeImpactThrower = __state;

        private static bool AllowFleck(FleckCreationData __0)
        {
            if (!inCeImpactThrower || !IsActive()) return true;
            var def = __0.def;
            return def != FleckDefOf.DustPuffThick && def != FleckDefOf.AirPuff && def?.defName != "Fleck_SparkThrownFast";
        }

        // Impact destroys the projectile. Read the map and exact contact before the original runs.
        private static void VanillaImpact(Projectile __instance, Thing __0, bool __1, Vector3 ___origin)
        {
            if (!__1) Impact(__instance, __0, __instance.ExactPosition, new Vector2(___origin.x, ___origin.z));
        }

        private static void CeImpact(Thing __instance, Thing __0, Vector3 ___exactPosition, Vector2 ___origin)
            => Impact(__instance, __0, ___exactPosition, ___origin);

        private static void BunkerImpact(Thing __instance, Thing __0, Vector3 ___exactPosition, Vector2 ___origin)
        {
            if (__0 is Building) Impact(__instance, __0, ___exactPosition, ___origin);
        }

        private static bool AcceptFragment(int mapId, IntVec3 cell)
        {
            if (frame != Time.frameCount)
            {
                frame = Time.frameCount;
                count = 0;
            }
            if (count >= 14) return false;
            int tick = Find.TickManager.TicksGame, x = cell.x >> 1, z = cell.z >> 1;
            foreach (var entry in Recent)
                if (entry.map == mapId && entry.x == x && entry.z == z && tick - entry.tick < 6) return false;
            Recent[cursor] = (mapId, x, z, tick);
            cursor = (cursor + 1) % Recent.Length;
            count++;
            return true;
        }

        private static bool Has(string name, string word) => name?.Contains(word, StringComparison.OrdinalIgnoreCase) == true;

        private static bool FragmentName(string name) =>
            Has(name, "Fragment") || Has(name, "Shrapnel") || Has(name, "Pellet");

        private static Tier Classify(ThingDef def)
        {
            string name = def.defName;
            var props = def.projectile;
            if (FragmentName(name) || FragmentName(props.damageDef?.defName)) return Tier.Fragment;
            if (props.explosionRadius >= 1.2f || Has(name, "CannonShell") || Has(name, "TankShell") ||
                Has(name, "HighExplosive") || Has(name, "Mortar") || Has(name, "Artillery"))
                return Tier.CannonOrExplosive;

            if (Has(name, "50BMG") || Has(name, "Autocannon"))
                return Tier.Autocannon;
            for (int i = 0; i < name.Length; i++)
            {
                if (!char.IsAsciiDigit(name[i])) continue;
                int start = i;
                while (i < name.Length && (char.IsAsciiDigit(name[i]) || name[i] == '.')) i++;
                var suffix = name.AsSpan(i);
                bool compact = suffix.StartsWith("x", StringComparison.OrdinalIgnoreCase);
                if (!compact && !suffix.StartsWith("mm", StringComparison.OrdinalIgnoreCase)) continue;
                if (!float.TryParse(name.AsSpan(start, i - start), System.Globalization.CultureInfo.InvariantCulture, out float size))
                    continue;
                if (compact)
                {
                    // CE omits decimal points. Read both tokens so 762x38 cannot match 762x385.
                    int end = i + 1;
                    while (end < name.Length && char.IsAsciiDigit(name[end])) end++;
                    if (!int.TryParse(name.AsSpan(i + 1, end - i - 1), out int length)) continue;
                    if (size == 762) return length is 385 or 539 ? Tier.CannonOrExplosive : Tier.SmallArms;
                    if (size is 127 or 132 or 145) return Tier.Autocannon;
                    if (size >= 400 || (size is >= 46 and <= 95 && length < 100)) return Tier.SmallArms;
                }
                return size >= 57f ? Tier.CannonOrExplosive : size >= 12.7f ? Tier.Autocannon : Tier.SmallArms;
            }
            bool ce = props.GetType().Name == "ProjectilePropertiesCE";
            int damage = props.damageDef == null ? 0 : props.GetDamageAmount(null);
            if (damage >= (ce ? 120 : 55) || Has(name, "Cannon") || Has(name, "Rocket") || Has(name, "Missile"))
                return Tier.CannonOrExplosive;
            return damage >= (ce ? 55 : 26) || props.explosionRadius >= 0.9f ? Tier.Autocannon : Tier.SmallArms;
        }

        private static Surface MaterialAt(Map map, IntVec3 cell, Thing hit)
        {
            if (hit is Pawn pawn)
            {
                if (pawn.RaceProps?.IsMechanoid == true) return Surface.Metal;
                for (Type type = pawn.GetType(); type != typeof(Pawn); type = type.BaseType)
                    if (type.Name == "VehiclePawn") return Surface.Metal;
                return Surface.Flesh;
            }
            if (hit is Plant plant)
                return plant.def.plant?.IsTree == true && plant.Growth >= 0.45f ? Surface.Wood : Surface.Foliage;
            if (hit != null)
            {
                var categories = hit.Stuff?.stuffProps?.categories;
                if (categories?.Contains(StuffCategoryDefOf.Metallic) == true) return Surface.Metal;
                if (categories?.Contains(StuffCategoryDefOf.Woody) == true) return Surface.Wood;
                if (categories?.Contains(StuffCategoryDefOf.Stony) == true || hit.def.building?.isNaturalRock == true)
                    return Surface.Stone;
                string name = hit.def.defName;
                if (Has(name, "Steel") || Has(name, "Metal") || Has(name, "Turret") || Has(name, "Uranium")) return Surface.Metal;
                if (Has(name, "Wood") || Has(name, "Log") || Has(name, "Plank")) return Surface.Wood;
                if (Has(name, "Ice")) return Surface.Ice;
                return Has(name, "Sandbag") ? Surface.Soil : Surface.Stone;
            }

            var td = map.terrainGrid.TerrainAt(cell);
            string terrain = td.defName;
            if (td.IsIce || Has(terrain, "Ice")) return Surface.Ice;
            if (td.IsWater || td.takeSplashes) return Surface.Water;
            if (map.snowGrid?.GetDepth(cell) >= 0.25f) return Surface.Snow;
            if (Has(terrain, "Sand") || Has(terrain, "Dune")) return Surface.Sand;
            if (Has(terrain, "Mud") || Has(terrain, "Marsh") || Has(terrain, "Swamp") || Has(terrain, "Bog")) return Surface.Mud;
            if (td.takeFootprints) return Surface.Soil;
            if (Has(terrain, "Metal") || Has(terrain, "Steel") || Has(terrain, "Hull")) return Surface.Metal;
            if (Has(terrain, "Wood") || Has(terrain, "Plank") || Has(terrain, "Bridge")) return Surface.Wood;
            return Surface.Stone;
        }

        private static void Impact(Thing projectile, Thing hit, Vector3 exact, Vector2 origin)
        {
            Map map = projectile.Map;
            if (map == null || map != Find.CurrentMap || Find.CameraDriver == null) return;
            IntVec3 cell = exact.ToIntVec3();
            if (!cell.InBounds(map) || !Find.CameraDriver.CurrentViewRect.ExpandedBy(3).Contains(cell) ||
                map.fogGrid.IsFogged(cell) || !IsActive() || projectile.def?.projectile == null) return;
            if (!Tiers.TryGetValue(projectile.def, out var tier))
                Tiers[projectile.def] = tier = Classify(projectile.def);
            if (tier == Tier.Fragment && !AcceptFragment(map.uniqueID, cell)) return;

            bool hasExplosion = projectile.def.projectile.explosionRadius >= 0.7f;
            Vector2 pos = new(exact.x, exact.z);
            Vector2 dir = origin - pos;
            // Camera-dependent effects must never advance the simulation RNG.
            Rand.PushState(projectile.thingIDNumber ^ Find.TickManager.TicksGame);
            try
            {
                if (dir.sqrMagnitude < 0.0001f) dir = Rand.InsideUnitCircle;
                Emit(map, pos, dir.normalized, MaterialAt(map, cell, hit), tier, hasExplosion);
            }
            finally { Rand.PopState(); }
        }

        private static void Emit(Map map, Vector2 pos, Vector2 dir, Surface surface, Tier tier, bool hasExplosion)
        {
            int n = (int)tier;
            int pieces = 2 + n * (n + 1);
            float scale = 0.58f + n * 0.28f;
            bool heavy = tier >= Tier.Autocannon;
            if (tier == Tier.CannonOrExplosive && !hasExplosion)
            {
                SmokeFieldSimulator.InjectRadialBlast(map, pos, 3.8f, 9f);
                VfxPrimitives.EmitShockwaveDistortion(map, pos, 0.6f, 5.2f, 0.24f, 0.62f);
            }
            if (surface == Surface.Metal || (heavy && surface == Surface.Stone))
                VfxPrimitives.EmitDirectionalSparks(map, pos, dir * (5f + 2f * n),
                    surface == Surface.Metal ? pieces : n, 0.85f, scale);

            if (surface == Surface.Water)
            {
                VfxPrimitives.EmitWaterRipple(map, pos, Vector2.zero, 0.45f, 2.1f * scale, 1.1f, 0.24f);
                if (heavy) VfxPrimitives.EmitWaterRipple(map, pos, Vector2.zero, 0.55f, 2.8f * scale, 1.6f, 0.18f, delaySec: 0.16f);
            }

            VfxPalette palette = surface switch
            {
                Surface.Stone => VfxPalette.StoneDebris,
                Surface.Metal => VfxPalette.ExhaustHeavy,
                Surface.Wood or Surface.Foliage => VfxPalette.WoodDebris,
                Surface.Soil => VfxPalette.DustSoil,
                Surface.Sand => VfxPalette.DustSand,
                Surface.Mud => VfxPalette.SprayMud,
                Surface.Flesh => VfxPalette.BloodMist,
                _ => VfxPalette.SpraySnow
            };
            if (surface != Surface.Metal)
            {
                bool chips = surface is Surface.Stone or Surface.Wood or Surface.Foliage or Surface.Ice;
                float angle = Mathf.Atan2(dir.y, dir.x);
                for (int i = 0; i < pieces; i++)
                {
                    float a = angle + Rand.Range(-1.15f, 1.15f);
                    float size = Rand.Range(0.20f, 0.39f) * scale;
                    VfxPrimitives.EmitParticle(new VfxEmitParams
                    {
                        Map = map, Pos = pos, Vel = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * Rand.Range(4f, 8f + 2f * n),
                        DragRate = chips ? 3.6f : 5.2f, WindSensitivity = 0.10f,
                        LifeSec = surface == Surface.Flesh ? Rand.Range(0.16f, 0.32f) : Rand.Range(0.16f, 0.36f + n * 0.08f),
                        StartSize = size, EndSize = size * 1.15f, PeakAlpha = 0.64f, FadeInFrac = 0.04f, FadeOutPower = 1.3f,
                        AlignToVelocity = true, StretchStart = 1.55f, SpinDegPerSec = chips ? Rand.Range(-360f, 360f) : 0f,
                        Sprite = chips ? VfxSprite.DebrisChip : VfxSprite.GranularGrit, Palette = palette, Layer = VfxLayer.MidPlume
                    }, fastDebris: true);
                }
            }

            if (surface is Surface.Flesh or Surface.Foliage || (!heavy && surface is Surface.Metal or Surface.Water)) return;
            bool spray = surface == Surface.Water;
            int channel = surface switch
            {
                Surface.Metal => 0,
                Surface.Water or Surface.Snow or Surface.Ice => 2,
                _ => 1
            };
            if (spray) palette = VfxPalette.SteamCold;
            if (surface == Surface.Mud) palette = VfxPalette.DustWetSoil;
            float alpha = 0.09f + n * 0.085f;
            if (surface is Surface.Soil or Surface.Sand or Surface.Mud)
                alpha *= 1f - 0.65f * VfxPrimitives.SampleAtmosphere(map).RainRate;
            float width = 0.65f + 0.38f * n * n;
            Vector2 drift = dir * (0.6f + 0.4f * n);
            if (SmokeBackendRegistry.UsesFieldRenderer)
            {
                SmokeFieldSimulator.InjectSmokeSplat(map, pos, drift, width * 0.38f, alpha * 0.75f, channel);
                alpha *= 0.55f;
            }
            VfxPrimitives.EmitParticle(new VfxEmitParams
            {
                Map = map, Pos = pos, Vel = drift, DragRate = 1.45f, WindSensitivity = 1.14f,
                TurbulenceAmp = 0.3f, Buoyancy = 0.14f, StartSize = 0.32f * scale, EndSize = width,
                ExpandPower = 0.84f, LifeSec = spray ? Rand.Range(0.8f, 1.4f) : 1.2f + 0.34f * n * n,
                PeakAlpha = alpha, FadeInFrac = 0.13f, FadeOutPower = 1.65f, AutoRandomRot = true,
                Sprite = VfxSprite.CloudBillow, Palette = palette, Layer = VfxLayer.MidPlume
            });
        }
    }
}
