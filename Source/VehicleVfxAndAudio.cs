using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    /// <summary>
    /// Zero-GC, zero-hot-reflection visual effects and procedural/detail audio controller for vehicles:
    /// 1) Cannon / autocannon firing recoil impulse (hull velocity + suspension rock + broadside yaw) and muzzle blast ground dust.
    /// 2) Load-responsive diesel/petrol exhaust smoke + damaged-engine dark smoke &amp; sparks.
    /// 3) Surface &amp; weather spray VFX (snow plumes, mud clods, sand clouds, wet rain spray).
    /// 4) Dynamic pitch/volume modulation of each vehicle's active VF engine sustainers based on live EnginePowerOutput &amp; engine health.
    /// 5) Rate-limited material-aware detail one-shot audio (metal/wood/stone/flesh collisions, sustained bulldoze grind, water splashes, drift skid, damaged track clanks).
    /// </summary>
    internal static partial class VehicleVfxAndAudio
    {
        // Fast zero-reflection FieldRef into VF's VehicleSustainers
        private static readonly AccessTools.FieldRef<VehicleSustainers, List<Sustainer>> RefActiveSustainers =
            TryFieldRef<VehicleSustainers, List<Sustainer>>("activeSustainers");

        private static readonly Dictionary<ThingDef, float> ProjectileImpulseCache = new();
        private static readonly Dictionary<int, int> LastSfxTickByVehicle = new();
        private static readonly Dictionary<int, int> LastSkidSfxTickByVehicle = new();
        private static readonly Dictionary<int, int> LastSplashSfxTickByVehicle = new();
        private static readonly Dictionary<int, int> LastClankSfxTickByVehicle = new();
        private static readonly Dictionary<int, int> LastFireDustTickByVehicle = new();
        private static readonly Dictionary<int, int> LastExactMuzzleFlashTickByVehicle = new();

        private static bool soundsResolved;
        private static SoundDef sfxMetalHit;
        private static SoundDef sfxMetalBreak;
        private static SoundDef sfxMetalScrape;
        private static SoundDef sfxMetalClank;
        private static SoundDef sfxStoneHit;
        private static SoundDef sfxStoneBreak;
        private static SoundDef sfxWoodHit;
        private static SoundDef sfxWoodBreak;
        private static SoundDef sfxTreeChop;
        private static SoundDef sfxFleshBash;
        private static SoundDef sfxWaterSplash;
        private static SoundDef sfxWaterPlunge;
        private static SoundDef sfxDirtSkid;
        private static SoundDef sfxSnowSkid;
        private static SoundDef sfxGroundSkid;
        private static SoundDef sfxSparkSputter;

        private static AccessTools.FieldRef<TInst, TField> TryFieldRef<TInst, TField>(string fieldName)
        {
            try
            {
                return AccessTools.FieldRefAccess<TInst, TField>(fieldName);
            }
            catch
            {
                return null;
            }
        }

        private static SoundDef ResolveOneShot(params string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                SoundDef def = DefDatabase<SoundDef>.GetNamedSilentFail(names[i]);
                if (def != null && !def.sustain)
                {
                    return def;
                }
            }
            return null;
        }

        private static void EnsureSoundsResolved()
        {
            if (soundsResolved) return;
            soundsResolved = true;

            sfxMetalHit = ResolveOneShot("MeleeHit_Metal_Blunt", "Pawn_Melee_Punch_HitBuilding_Metal", "BulletImpact_Metal");
            sfxMetalBreak = ResolveOneShot("BuildingDestroyed_Metal_Medium", "BuildingDestroyed_Metal_Small") ?? sfxMetalHit;
            sfxMetalScrape = ResolveOneShot("MeleeHit_Metal_Sharp", "Metal_Drop", "BulletImpact_Metal") ?? sfxMetalHit;
            sfxMetalClank = ResolveOneShot("Metal_Drop", "HorseshoeImpact", "MeleeHit_Metal_Blunt") ?? sfxMetalHit;

            sfxStoneHit = ResolveOneShot("StoneImpact", "MeleeHit_Stone", "ChunkRock_Drop");
            sfxStoneBreak = ResolveOneShot("BuildingDestroyed_Stone_Medium", "BuildingDestroyed_Stone_Small") ?? sfxStoneHit;

            sfxWoodHit = ResolveOneShot("MeleeHit_Wood", "Pawn_Melee_Punch_HitBuilding_Wood", "Wood_Drop");
            sfxWoodBreak = ResolveOneShot("BuildingDestroyed_Wood_Medium", "BuildingDestroyed_Wood_Small") ?? sfxWoodHit;
            sfxTreeChop = ResolveOneShot("Harvest_Tree_Finish", "BuildingDestroyed_Wood_Medium") ?? sfxWoodHit;

            sfxFleshBash = ResolveOneShot("Pawn_Melee_BigBash_HitPawn", "MeleeHit_Unarmed", "BulletImpact_Flesh");

            sfxWaterSplash = ResolveOneShot("EmergeFromWater", "Foam_Impact", "Bridge_CollapseWater");
            sfxWaterPlunge = ResolveOneShot("Bridge_CollapseWater", "EmergeFromWater") ?? sfxWaterSplash;

            sfxGroundSkid = ResolveOneShot("BulletImpact_Ground", "Stone_Drop", "ChunkRock_Drop");
            sfxDirtSkid = ResolveOneShot("BulletImpact_Ground", "ChunkRock_Drop") ?? sfxGroundSkid;
            sfxSnowSkid = ResolveOneShot("Designate_ZoneAdd_RemoveSnow", "Foam_Impact", "BulletImpact_Ground") ?? sfxGroundSkid;

            sfxSparkSputter = ResolveOneShot("BulletImpact_Metal", "Metal_Drop") ?? sfxMetalClank;
        }

        private static void PlayOneShot(SoundDef def, Map map, Vector3 pos, float volume, float pitch)
        {
            if (def == null || def.sustain || map == null || map != Find.CurrentMap) return;
            IntVec3 cell = pos.ToIntVec3();
            if (!cell.InBounds(map)) return;
            SoundInfo info = SoundInfo.InMap(new TargetInfo(cell, map), MaintenanceType.None);
            info.volumeFactor = Mathf.Clamp(volume, 0.08f, 1.35f);
            info.pitchFactor = Mathf.Clamp(pitch, 0.45f, 1.65f);
            def.PlayOneShot(info);
        }

        // ==================== 3. DYNAMIC ENGINE SUSTAINER MODULATION ====================

        private static void UpdateDynamicEngineAudio(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            int curTick)
        {
            if (CH4AcKO3.ImmersionCore.Audio.SoundfieldApi.Enabled)
            {
                return;
            }
            if (vehicle?.sustainers == null || RefActiveSustainers == null)
            {
                return;
            }

            List<Sustainer> active = RefActiveSustainers(vehicle.sustainers);
            if (active == null || active.Count == 0)
            {
                return;
            }

            float load = Mathf.Clamp(body.EnginePowerOutput, 0f, 1.65f);
            float spdFrac = Mathf.Clamp01(Mathf.Abs(body.ForwardSpeed) / Mathf.Max(1.5f, p.MaxSpeed));

            // Pitch rises naturally with RPM/load (idle ~0.82, cruise ~1.02, overdrive/bulldoze ~1.26)
            float targetPitch = Mathf.Clamp(0.80f + load * 0.24f + spdFrac * 0.14f, 0.72f, 1.34f);
            float targetVol = Mathf.Clamp(0.70f + load * 0.26f, 0.58f, 1.24f);

            // Damaged engine (< 45%): rhythmic rough misfire wobble in engine RPM!
            if (p.EngineHealth < 0.45f)
            {
                float wobble = Mathf.Sin(curTick * 0.42f + vehicle.thingIDNumber) * (0.45f - p.EngineHealth) * 0.34f;
                targetPitch = Mathf.Clamp(targetPitch + wobble, 0.58f, 1.30f);
            }

            for (int i = 0; i < active.Count; i++)
            {
                Sustainer sust = active[i];
                if (sust == null || sust.Ended) continue;

                sust.info.pitchFactor = targetPitch;
                sust.info.volumeFactor = targetVol;
            }
        }

        // ==================== 4. MATERIAL COLLISION, BULLDOZE & WATER DETAIL AUDIO ====================

        public static void PlayObstacleImpactSound(
            VehiclePawn vehicle,
            Thing target,
            float impactSpeed,
            bool destroyed,
            bool sustainedPush)
        {
            if (vehicle?.Map == null || target == null) return;
            EnsureSoundsResolved();

            int curTick = Find.TickManager?.TicksGame ?? 0;
            int minGap = destroyed ? 4 : (sustainedPush ? 20 : 8);

            SoundDef chosen;
            float basePitch;
            ClassifyTargetAudio(target, destroyed, sustainedPush, out chosen, out basePitch);
            if (chosen == null) return;

            float vol = sustainedPush
                ? Mathf.Clamp(0.24f + impactSpeed * 0.08f, 0.22f, 0.42f)
                : (destroyed
                    ? Mathf.Clamp(0.55f + impactSpeed * 0.09f, 0.55f, 1.05f)
                    : Mathf.Clamp(0.30f + impactSpeed * 0.10f, 0.28f, 0.90f));
            float pitch = basePitch * Rand.Range(0.90f, 1.10f);

            PlayDetailAudioRateLimited(LastSfxTickByVehicle, vehicle.thingIDNumber, curTick, minGap,
                chosen, vehicle.Map, target.DrawPos, vol, pitch);
        }

        public static void PlayVehicleCrashSound(VehiclePawn vehicle, Vector3 pos, float relSpeed, bool heavy)
        {
            if (vehicle?.Map == null) return;
            EnsureSoundsResolved();

            int curTick = Find.TickManager?.TicksGame ?? 0;
            SoundDef def = heavy ? sfxMetalBreak : sfxMetalHit;
            float vol = Mathf.Clamp(0.32f + relSpeed * 0.11f, 0.30f, 1.05f);
            float pitch = heavy ? Rand.Range(0.68f, 0.86f) : Rand.Range(0.82f, 1.04f);

            PlayDetailAudioRateLimited(LastSfxTickByVehicle, vehicle.thingIDNumber, curTick, 10,
                def, vehicle.Map, pos, vol, pitch);
        }

        public static void PlayEntityImpactSound(VehiclePawn vehicle, Pawn target, float closingSpeed)
        {
            if (vehicle?.Map == null || target == null) return;
            EnsureSoundsResolved();

            int curTick = Find.TickManager?.TicksGame ?? 0;
            bool isMech = target.RaceProps?.IsMechanoid == true;
            SoundDef def = isMech ? sfxMetalHit : sfxFleshBash;
            float vol = Mathf.Clamp(0.26f + closingSpeed * 0.09f, 0.24f, 0.85f);
            float pitch = isMech ? Rand.Range(0.75f, 0.96f) : Rand.Range(0.85f, 1.08f);

            PlayDetailAudioRateLimited(LastSfxTickByVehicle, vehicle.thingIDNumber, curTick, 10,
                def, vehicle.Map, target.DrawPos, vol, pitch);
        }

        public static void PlayWaterSplashSound(VehiclePawn vehicle, Vector3 pos, float speed, bool deepPlunge)
        {
            if (vehicle?.Map == null) return;
            EnsureSoundsResolved();

            int curTick = Find.TickManager?.TicksGame ?? 0;
            SoundDef def = deepPlunge ? sfxWaterPlunge : sfxWaterSplash;
            int minGap = deepPlunge ? 16 : 24;
            float vol = deepPlunge
                ? Mathf.Clamp(0.45f + speed * 0.07f, 0.45f, 0.85f)
                : Mathf.Clamp(0.18f + speed * 0.06f, 0.18f, 0.48f);
            float pitch = deepPlunge ? Rand.Range(0.72f, 0.92f) : Rand.Range(0.88f, 1.15f);

            PlayDetailAudioRateLimited(LastSplashSfxTickByVehicle, vehicle.thingIDNumber, curTick, minGap,
                def, vehicle.Map, pos, vol, pitch);
        }

        private static void ClassifyTargetAudio(
            Thing target,
            bool destroyed,
            bool sustainedPush,
            out SoundDef sound,
            out float pitch)
        {
            if (target is Plant pl && pl.def?.plant?.IsTree == true)
            {
                sound = destroyed ? sfxTreeChop : sfxWoodHit;
                pitch = destroyed ? 0.82f : (sustainedPush ? 0.70f : 0.92f);
                return;
            }

            if (target is VehiclePawn)
            {
                sound = sustainedPush ? sfxMetalScrape : (destroyed ? sfxMetalBreak : sfxMetalHit);
                pitch = sustainedPush ? 0.68f : 0.80f;
                return;
            }

            ThingDef stuff = target.Stuff;
            bool isMetal = (stuff != null && stuff.stuffProps?.categories?.Contains(StuffCategoryDefOf.Metallic) == true) ||
                           (target.def?.defName != null &&
                            (target.def.defName.IndexOf("Steel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             target.def.defName.IndexOf("Metal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             target.def.defName.IndexOf("Pipe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             target.def.defName.IndexOf("Barricade", StringComparison.OrdinalIgnoreCase) >= 0));
            bool isWood = stuff != null && stuff.stuffProps?.categories?.Contains(StuffCategoryDefOf.Woody) == true;

            if (isMetal)
            {
                sound = sustainedPush ? sfxMetalScrape : (destroyed ? sfxMetalBreak : sfxMetalHit);
                pitch = sustainedPush ? 0.66f : 0.85f;
            }
            else if (isWood)
            {
                sound = destroyed ? sfxWoodBreak : sfxWoodHit;
                pitch = sustainedPush ? 0.72f : 0.95f;
            }
            else
            {
                // Stone / natural rock / concrete / sandbag / masonry
                sound = destroyed ? sfxStoneBreak : sfxStoneHit;
                pitch = sustainedPush ? 0.62f : 0.82f;
            }
        }

        private static void PlayDetailAudioRateLimited(
            Dictionary<int, int> cache,
            int vehicleId,
            int curTick,
            int cooldownTicks,
            SoundDef def,
            Map map,
            Vector3 pos,
            float volume,
            float pitch)
        {
            if (def == null) return;
            if (cache.TryGetValue(vehicleId, out int lastTick) && curTick >= lastTick && curTick - lastTick < cooldownTicks)
            {
                return;
            }
            cache[vehicleId] = curTick;
            PlayOneShot(def, map, pos, volume, pitch);
        }

        // Camera visibility and particle pool pressure are local to each client.
        private readonly struct EffectRandom : IDisposable
        {
            private readonly bool isolated;
            internal EffectRandom(int seed)
            {
                isolated = MultiplayerOrders.Active;
                if (isolated) Rand.PushState(seed);
            }
            public void Dispose()
            {
                if (isolated) Rand.PopState();
            }
        }

        public static void ClearCaches()
        {
            LastSfxTickByVehicle.Clear();
            LastSkidSfxTickByVehicle.Clear();
            LastSplashSfxTickByVehicle.Clear();
            LastClankSfxTickByVehicle.Clear();
            LastFireDustTickByVehicle.Clear();
            LastExactMuzzleFlashTickByVehicle.Clear();
        }
    }
}
