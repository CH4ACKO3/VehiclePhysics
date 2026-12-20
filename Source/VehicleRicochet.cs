using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class VehicleRicochet
    {
        private sealed class Bounce
        {
            internal int vehicleId;
            internal bool redirecting;
            internal float penetrationScale = 0.75f, damageScale = 1f;
        }

        private static readonly ConditionalWeakTable<Thing, Bounce> bounced = new();
        private static MethodInfo launch;
        private static Type ceBullet;
        private static bool ready;
        private static Func<Thing, Bounds> boundsFor;

        internal static void Install(Harmony harmony, Type bullet)
        {
            bool ce = bullet != typeof(Bullet);
            var type = bullet.BaseType;
            if (ce)
            {
                ceBullet = bullet;
                launch = AccessTools.DeclaredMethod(type, "Launch", new[] { typeof(Thing), typeof(Vector2), typeof(Thing) });
                if (launch == null) return;
                var bounds = AccessTools.Method("CombatExtended.CE_Utility:GetBoundsFor", new[] { typeof(Thing) });
                if (bounds != null)
                {
                    boundsFor = (Func<Thing, Bounds>)bounds.CreateDelegate(typeof(Func<Thing, Bounds>));
                    harmony.Patch(AccessTools.DeclaredMethod(type, "CanCollideWith"),
                        prefix: new HarmonyMethod(typeof(VehicleRicochet), nameof(HullIntersection)));
                }
                harmony.Patch(AccessTools.DeclaredPropertyGetter(type, "DamageAmount"),
                    postfix: new HarmonyMethod(typeof(VehicleRicochet), nameof(ReduceDamage)));
                harmony.Patch(AccessTools.DeclaredMethod(type, "Impact", new[] { typeof(Thing) }),
                    prefix: new HarmonyMethod(typeof(VehicleRicochet), nameof(ContinueFlight)));
            }
            harmony.Patch(AccessTools.DeclaredMethod(type, "ExposeData"),
                postfix: new HarmonyMethod(typeof(VehicleRicochet), nameof(SaveBounce)));
            harmony.Patch(AccessTools.DeclaredPropertyGetter(type, ce ? "PenetrationAmount" : "ArmorPenetration"),
                postfix: new HarmonyMethod(typeof(VehicleRicochet), nameof(ReducePenetration)));
            harmony.Patch(AccessTools.DeclaredMethod(type, ce ? "TryCollideWith" : "CanHit", new[] { typeof(Thing) }),
                prefix: new HarmonyMethod(typeof(VehicleRicochet), nameof(CanHit)));
            ready = true;
        }

        // Keep CE's candidate list and height. Test the shot segment in hull-local space
        // because the pawn bounds can cover only the vehicle's central tile.
        private static bool HullIntersection(Thing __instance, Thing __0, ref float __1, ref bool __result,
            Vector3 ___LastPos, Vector3 ___exactPosition, Thing ___launcher, bool ___canTargetSelf,
            RimWorld.Planet.GlobalTargetInfo ___globalTargetInfo)
        {
            if (!ready || __0 is not VehiclePawn car || !SmoothVehicleMod.Settings.EffectiveArmor ||
                !ceBullet.IsInstanceOfType(__instance) || ___globalTargetInfo.IsValid || car == ___launcher && !___canTargetSelf ||
                car.Map != __instance.Map || !VehiclePhysicsEngine.TryGetContinuousPose(car, out var pos, out float yaw, out _))
                return true;

            var bounds = boundsFor(car);
            var center = new Vector3(pos.x, bounds.center.y, pos.y);
            var size = car.VehicleDef.Size;
            var box = new Bounds(Vector3.zero, new Vector3(size.x, bounds.size.y, size.z));
            var inverse = Quaternion.Euler(0f, -yaw, 0f);
            var delta = ___exactPosition - ___LastPos;
            var ray = new Ray(inverse * (___LastPos - center), inverse * delta);
            if (box.Contains(ray.origin)) return true;
            __result = box.IntersectRay(ray, out __1) && __1 >= 0f && __1 * __1 <= delta.sqrMagnitude;
            return false;
        }

        internal static bool TryBounds(VehiclePawn vehicle, out Bounds bounds)
        {
            bounds = boundsFor?.Invoke(vehicle) ?? default;
            return bounds.size.y > 0f;
        }

        private static void SaveBounce(Thing __instance)
        {
            int id = bounced.TryGetValue(__instance, out var state) ? state.vehicleId : 0;
            Scribe_Values.Look(ref id, "vpRicochetVehicle", 0);
            if (id == 0) return;
            state ??= bounced.GetOrCreateValue(__instance);
            state.vehicleId = id;
            Scribe_Values.Look(ref state.penetrationScale, "vpRicochetPenetration", 0.75f);
            Scribe_Values.Look(ref state.damageScale, "vpRicochetDamage", 1f);
        }

        private static void ReduceDamage(Thing __instance, ref float __result)
        {
            if (bounced.TryGetValue(__instance, out var state)) __result *= state.damageScale;
        }

        private static void ReducePenetration(Thing __instance, ref float __result)
        {
            // Blitz retains 75% penetration after a ricochet.
            if (bounced.TryGetValue(__instance, out var state)) __result *= state.penetrationScale;
        }

        private static bool CanHit(Thing __instance, Thing __0) =>
            __0 is not VehiclePawn || !bounced.TryGetValue(__instance, out var state) || state.vehicleId != __0.thingIDNumber;

        private static bool ContinueFlight(Thing __instance, Thing __0)
        {
            // BulletCE calls ProjectileCE.Impact in finally. Skip detonation/destruction only here.
            if (__0 is not VehiclePawn || !bounced.TryGetValue(__instance, out var state) ||
                !state.redirecting || state.vehicleId != __0.thingIDNumber) return true;
            state.redirecting = false;
            return false;
        }

        private static float LaunchRange(Bullet shot)
        {
            // VF passes the vehicle itself as equipment. The same projectile can be
            // shared by several mounts, so use the shortest matching finite range.
            if (shot.Launcher is VehiclePawn car && car.CompVehicleTurrets?.Turrets is { } mounts)
            {
                float range = 0f;
                foreach (var mount in mounts)
                    if (mount.ProjectileDef == shot.def && mount.MaxRange < VehicleTurret.DefaultMaxRange &&
                        (range <= 0f || mount.MaxRange < range)) range = mount.MaxRange;
                return range;
            }
            return shot.EquipmentDef?.Verbs?.FirstOrDefault(v => v.defaultProjectile == shot.def)?.range ?? 0f;
        }

        internal static bool Reflect(Thing bullet, VehiclePawn vehicle, Vector3 point, float heading, DamageInfo hit, bool roof, float damageScale)
        {
            if (!ready || bounced.TryGetValue(bullet, out _) || !vehicle.Spawned ||
                !point.InBounds(vehicle.Map) || bullet.def.projectile.flyOverhead) return false;
            if (bullet is Bullet original)
            {
                // Vanilla destroys the original before applying pawn damage.
                var source = Traverse.Create(original);
                var start = source.Field("origin").GetValue<Vector3>();
                float traveled = (point - start).MagnitudeHorizontal();
                float limit = LaunchRange(original);
                if (limit <= 0f)
                    limit = (source.Field("destination").GetValue<Vector3>() - start).MagnitudeHorizontal();
                float range = limit - traveled;
                if (traveled <= 0f || range <= 0f) return false;
                point.y = start.y;
                var end = point + Quaternion.Euler(0f, heading, 0f) * Vector3.forward * range;
                var next = (Bullet)GenSpawn.Spawn(ThingMaker.MakeThing(bullet.def), point.ToIntVec3(), vehicle.Map);
                bounced.Add(next, new Bounce { vehicleId = vehicle.thingIDNumber });
                next.Launch(original.Launcher, point, end.ToIntVec3(), LocalTargetInfo.Invalid,
                    ProjectileHitFlags.All, source.Field("preventFriendlyFire").GetValue<bool>(), source.Field("equipment").GetValue<Thing>());
                var flight = Traverse.Create(next);
                flight.Field("destination").SetValue(end);
                int ticks = Mathf.CeilToInt(flight.Property("StartingTicksToImpact").GetValue<float>());
                flight.Field("ticksToImpact").SetValue(ticks);
                flight.Field("lifetime").SetValue(ticks);
                return true;
            }
            if (ceBullet?.IsInstanceOfType(bullet) != true || !bullet.Spawned || point.y <= 0f) return false;

            // Relaunch the same CE round from the contact point, keeping the launcher, equipment
            // and initial speed (CE uses it to calculate how much energy was lost in flight).
            var p = Traverse.Create(bullet);
            var velocity = p.Field("velocity").GetValue<Vector3>();
            float initial = p.Field("initialSpeed").GetValue<float>();
            if (initial <= 0f || velocity.sqrMagnitude <= 0f ||
                p.Field("globalTargetInfo").GetValue<RimWorld.Planet.GlobalTargetInfo>().IsValid) return false;
            float originalPen = p.Property("PenetrationAmount").GetValue<float>();
            float retention = originalPen > 0f ? Mathf.Clamp01(hit.ArmorPenetrationInt / originalPen) : 1f;
            p.Field("shotAngle").SetValue(Mathf.Atan2(roof ? Mathf.Abs(velocity.y) : velocity.y, velocity.MagnitudeHorizontal()));
            p.Field("shotRotation").SetValue(Mathf.Repeat(-heading, 360f));
            p.Field("shotHeight").SetValue(point.y);
            p.Field("landed").SetValue(false);
            p.Field("FlightTicks").SetValue(0);
            p.Field("ticksToTruePosition").SetValue(0);
            p.Field("lastShotLine").SetValue(-1);
            p.Field("cachedPredictedPositions").SetValue(null);
            p.Field("_drawRotation").SetValue(null);
            p.Field("minCollisionDistance").SetValue(0f);
            p.Field("intendedTarget").SetValue(LocalTargetInfo.Invalid);
            launch.Invoke(bullet, new object[] { p.Field("launcher").GetValue<Thing>(), new Vector2(point.x, point.z),
                p.Field("equipment").GetValue<Thing>() });
            p.Field("initialSpeed").SetValue(initial);
            bounced.Add(bullet, new Bounce { vehicleId = vehicle.thingIDNumber, redirecting = true,
                penetrationScale = retention * 0.75f, damageScale = damageScale });
            return true;
        }
    }
}
