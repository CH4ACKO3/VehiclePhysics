using System;
using CH4AcKO3.ImmersionCore;
using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    // Main-thread effects that persist between vehicle ticks and the next particle batch.
    internal static class VehicleThermalEffects
    {
        private struct Source
        {
            public Map Map;
            public VehiclePawn Vehicle;
            public VehicleTurret Turret;
            public Vector2 Position;
            public float Heading, Heat, Age, PlumeTime, SteamTime;
            public float Width, Length, SteamScale, Intensity;
            public int LastTick;
        }

        private static readonly Source[] Sources = new Source[256];
        private static int count;
        internal static bool Pending => count > 0;

        internal static void ClearAll()
        {
            Array.Clear(Sources, 0, count);
            count = 0;
        }

        internal static void ClearMap(int id)
        {
            for (int i = count - 1; i >= 0; i--)
                if (Sources[i].Map.uniqueID == id) Remove(i);
        }

        private static void Remove(int i)
        {
            Sources[i] = Sources[--count];
            Sources[count] = default;
        }

        private static int FindSource(VehiclePawn vehicle, VehicleTurret turret)
        {
            for (int i = 0; i < count; i++)
                if (Sources[i].Vehicle == vehicle && Sources[i].Turret == turret && Sources[i].Map == vehicle.Map)
                    return i;
            return -1;
        }

        private static int Allocate()
        {
            if (count < Sources.Length) return count++;
            int oldest = 0;
            for (int i = 1; i < count; i++)
                if (Sources[i].Age > Sources[oldest].Age) oldest = i;
            return oldest;
        }

        internal static void UpdateEngine(VehiclePawn vehicle, Vector2 pos, float heading, float heat, float halfWidth)
        {
            if (vehicle.Map != Find.CurrentMap || !ImmersionCoreMod.Settings.Active) return;
            int i = FindSource(vehicle, null);
            if (i < 0)
            {
                if (heat <= 0f) return;
                i = Allocate();
                Sources[i] = new Source
                {
                    Map = vehicle.Map, Vehicle = vehicle, Intensity = 1f, LastTick = Find.TickManager.TicksGame,
                    Width = Mathf.Clamp(0.85f + halfWidth * 0.55f, 0.9f, 2f),
                    Length = Mathf.Clamp(1.45f + halfWidth * 0.85f, 1.5f, 3.1f),
                    SteamScale = Mathf.Clamp(0.65f + halfWidth * 0.45f, 0.70f, 1.55f),
                    PlumeTime = 0.32f, SteamTime = 0.28f
                };
            }
            ref Source s = ref Sources[i];
            s.Position = pos;
            s.Heading = heading;
            if (heat > 0f) s.Heat = heat;
        }

        internal static void Fire(VehiclePawn vehicle, VehicleTurret turret, float impulse)
        {
            int i = FindSource(vehicle, turret);
            float size = Mathf.Clamp(0.75f + impulse * 0.08f, 0.75f, 1.35f);
            Sources[i >= 0 ? i : Allocate()] = new Source
            {
                Map = vehicle.Map, Vehicle = vehicle, Turret = turret, LastTick = Find.TickManager.TicksGame, Heat = 1f,
                Intensity = Mathf.Clamp(0.55f + impulse * 0.14f, 0.55f, 1.25f),
                Width = 0.65f * size, Length = 1.95f * size, SteamScale = 0.65f * 0.65f * size,
                PlumeTime = 0.18f, SteamTime = 0.18f
            };
        }

        internal static void TickFrame(Map map, in WeatherAtmosphere weather, CellRect view)
        {
            int tick = Find.TickManager.TicksGame;
            for (int i = count - 1; i >= 0; i--)
            {
                ref Source s = ref Sources[i];
                if (s.Map != map || s.Map.Disposed || !s.Vehicle.Spawned || s.Vehicle.Map != map)
                {
                    Remove(i);
                    continue;
                }

                float dt = Mathf.Max(0, tick - s.LastTick) / 60f;
                s.LastTick = tick;
                bool barrel = s.Turret != null;
                s.Age += dt;
                float cooling = 1f + weather.RainRate * (barrel ? 1.5f : 1.65f);
                s.Heat *= MathF.Exp(-0.69314718f * dt * cooling / (barrel ? 6.5f : 12.5f));
                if (s.Heat < (barrel ? 0.05f : 0.10f))
                {
                    Remove(i);
                    continue;
                }

                float loss = 1f - Mathf.Clamp01(s.Heat);
                bool plume = Due(ref s.PlumeTime, dt, barrel ? 0.18f + loss * 0.72f : 0.32f + loss * 0.68f);
                bool steam = Due(ref s.SteamTime, dt, barrel ? 0.18f + loss * 0.85f : 0.28f + loss * 0.65f);
                if (!(plume || steam)) continue;

                Vector2 pos = s.Position;
                if (barrel)
                {
                    if (s.Turret.vehicle != s.Vehicle || !view.Contains(s.Vehicle.Position)) continue;
                    pos = VehicleVfxAndAudio.GetVisualMuzzleTip(s.Turret, out _, out _, out _);
                    s.Heading = s.Turret.TurretRotation;
                }
                if (pos.x < view.minX - 6f || pos.x > view.maxX + 6f ||
                    pos.y < view.minZ - 6f || pos.y > view.maxZ + 6f) continue;

                IntVec3 cell = new(Mathf.Clamp(Mathf.FloorToInt(pos.x), 0, map.Size.x - 1), 0,
                    Mathf.Clamp(Mathf.FloorToInt(pos.y), 0, map.Size.z - 1));
                float cold = Mathf.Clamp01((10f - GridsUtility.GetTemperature(cell, map)) / 18f);
                float rain = 1f - Mathf.Clamp01(weather.RainRate * (barrel ? 0.35f : 0.75f));
                float energy = s.Heat * s.Intensity * rain * (1f + cold * (barrel ? 0.70f : 0.35f));
                float angle = s.Heading * Mathf.Deg2Rad;
                Vector2 dir = new(Mathf.Sin(angle), Mathf.Cos(angle));
                int id = s.Vehicle.thingIDNumber;
                if (plume)
                    VfxPrimitives.EmitHeatPlume(map, pos, dir, barrel ? 0.78f : 0.30f, s.Width, s.Length,
                        barrel ? 0.95f : 1.45f, energy * (barrel ? 0.85f : 0.72f), 0.65f, id);
                if (steam && cold >= 0.16f)
                    VfxPrimitives.EmitColdCondensationSteam(map, pos, dir * (barrel ? 0.40f : 0.24f) + weather.WindVel * 0.22f,
                        s.SteamScale, cold, energy * (barrel ? 0.90f : 0.92f), emitterId: id);
            }
        }

        private static bool Due(ref float elapsed, float dt, float interval)
        {
            elapsed += dt;
            if (elapsed < interval) return false;
            elapsed %= interval;
            return true;
        }
    }
}
