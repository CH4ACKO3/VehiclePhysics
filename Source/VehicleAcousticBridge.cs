using System;
using System.Collections.Generic;
using System.Reflection;
using CH4AcKO3.ImmersionCore.Audio;
using CH4AcKO3.ImmersionCore.Modules;
using HarmonyLib;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    /// <summary>
    /// Layer-2 vehicle engine, turret shot, and skyfaller acoustic bridge consuming
    /// CH4AcKO3.ImmersionCore.Audio.SoundfieldApi and core.ballistic_acoustics.
    /// </summary>
    public static class VehicleAcousticBridge
    {
        private struct RegisteredVehicle
        {
            public bool Active;
            public VehiclePawn Vehicle;
            public int MapId;
            public Vector2 PosXZ;
            public Vector2 VelXZ;
            public List<Sustainer> Sustainers;
            public float BasePitch;
            public float BaseVol;
            public float LastSeenRealTime;
        }

        private struct NearestVehicleCandidate
        {
            public int Index;
            public float DistSq;
        }

        private struct TurretShotDedup
        {
            public int TurretId;
            public int Tick;
        }

        private const int MaxRegisteredVehicles = 24;
        private const int MaxModulatedVehicles = 6;
        private const int MaxShotDedups = 16;

        private static readonly AccessTools.FieldRef<VehicleSustainers, VehiclePawn> RefSustainerVehicle =
            TryFieldRef<VehicleSustainers, VehiclePawn>("vehicle");

        private static readonly AccessTools.FieldRef<VehicleSustainers, List<Sustainer>> RefActiveSustainers =
            TryFieldRef<VehicleSustainers, List<Sustainer>>("activeSustainers");

        private static readonly RegisteredVehicle[] Vehicles = new RegisteredVehicle[MaxRegisteredVehicles];
        private static readonly NearestVehicleCandidate[] NearestVehicles = new NearestVehicleCandidate[MaxModulatedVehicles];
        private static readonly TurretShotDedup[] ShotDedups = new TurretShotDedup[MaxShotDedups];
        private static int shotDedupCursor;

        private static bool patchesApplied;

        private static bool AcousticPackActive =>
            SoundfieldApi.Enabled && ImmersionModuleRegistry.IsEnabled("vehicles.acoustic_pack");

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

        public static void ApplyPatches(Harmony harmony)
        {
            if (patchesApplied || harmony == null)
            {
                return;
            }
            patchesApplied = true;

            ImmersionModuleRegistry.Register(new SimpleImmersionModule(
                "vehicles.acoustic_pack",
                "VehiclePhysics_VehicleAudio",
                ImmersionModuleCategory.Audio,
                defaultEnabled: true));
            SoundfieldApi.RegisterFrameListener(TickFrame);

            MethodInfo mSkySpawn = AccessTools.Method(typeof(ProjectileSkyfaller), nameof(ProjectileSkyfaller.SpawnSetup));
            if (mSkySpawn != null)
            {
                harmony.Patch(mSkySpawn, postfix: new HarmonyMethod(typeof(VehicleAcousticBridge), nameof(ProjectileSkyfaller_SpawnSetup_Postfix)));
            }

            MethodInfo mSustTick = AccessTools.Method(typeof(VehicleSustainers), nameof(VehicleSustainers.Tick));
            if (mSustTick != null)
            {
                harmony.Patch(mSustTick, postfix: new HarmonyMethod(typeof(VehicleAcousticBridge), nameof(VehicleSustainers_Tick_Postfix)));
            }

            // VehicleTurret.FireTurret internally invokes FireTurretCE when Combat Extended is active,
            // so patching FireTurret alone covers both vanilla & CE without double-triggering.
            MethodInfo mTurretFire = AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.FireTurret));
            if (mTurretFire != null)
            {
                harmony.Patch(mTurretFire, postfix: new HarmonyMethod(typeof(VehicleAcousticBridge), nameof(VehicleTurret_FireTurret_Postfix)));
            }
        }

        public static void OnHeavyCannonFired(Map map, Vector2 muzzlePos, float impulseRating)
        {
            return;
        }

        private static void TickFrame(float dt)
        {
            if (!AcousticPackActive)
            {
                return;
            }

            AcousticProbe probe = SoundfieldApi.ActiveProbe;
            if (probe.Map == null)
            {
                return;
            }

            TickVehicleEngineBridge(probe);
        }

        private static void ProjectileSkyfaller_SpawnSetup_Postfix(ProjectileSkyfaller __instance, Map map, bool respawningAfterLoad)
        {
            if (respawningAfterLoad || !AcousticPackActive || __instance == null || map == null || !__instance.Spawned)
            {
                return;
            }

            Vector3 pos = __instance.ExactPosition;
            Vector2 posXZ = new(pos.x, pos.z);
            Vector2 delta = new(__instance.destination.x - __instance.origin.x, __instance.destination.z - __instance.origin.z);
            Vector2 dirXZ = delta.sqrMagnitude > 0.001f ? delta.normalized : Vector2.zero;
            float speed = Mathf.Max(16f, __instance.speedTilesPerTick * 60f);

            SoundfieldApi.RegisterExternalProjectile(
                __instance,
                map,
                __instance.projectileDef,
                posXZ,
                dirXZ * speed,
                6.5f,
                isArtillery: true);
        }

        public static void UpdateVehicleEngineSustainers(
            VehiclePawn vehicle,
            Vector2 pos,
            Vector2 vel,
            List<Sustainer> activeSustainers,
            float basePitch,
            float baseVol)
        {
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null || activeSustainers == null || activeSustainers.Count == 0)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            int freeIdx = -1;
            int oldestIdx = -1;
            float oldestTime = float.MaxValue;

            for (int i = 0; i < MaxRegisteredVehicles; i++)
            {
                if (Vehicles[i].Active)
                {
                    if (Vehicles[i].Vehicle == vehicle)
                    {
                        WriteRegisteredVehicle(ref Vehicles[i], vehicle, pos, vel, activeSustainers, basePitch, baseVol, now);
                        return;
                    }
                    if (Vehicles[i].LastSeenRealTime < oldestTime)
                    {
                        oldestTime = Vehicles[i].LastSeenRealTime;
                        oldestIdx = i;
                    }
                }
                else if (freeIdx < 0)
                {
                    freeIdx = i;
                }
            }

            int idx = freeIdx >= 0 ? freeIdx : oldestIdx;
            if (idx >= 0)
            {
                WriteRegisteredVehicle(ref Vehicles[idx], vehicle, pos, vel, activeSustainers, basePitch, baseVol, now);
            }
        }

        private static void WriteRegisteredVehicle(
            ref RegisteredVehicle slot,
            VehiclePawn vehicle,
            Vector2 pos,
            Vector2 vel,
            List<Sustainer> sustainers,
            float basePitch,
            float baseVol,
            float now)
        {
            slot.Active = true;
            slot.Vehicle = vehicle;
            slot.MapId = vehicle.Map.uniqueID;
            slot.PosXZ = pos;
            slot.VelXZ = vel;
            slot.Sustainers = sustainers;
            slot.BasePitch = basePitch;
            slot.BaseVol = baseVol;
            slot.LastSeenRealTime = now;
        }

        private static void TickVehicleEngineBridge(in AcousticProbe probe)
        {
            float now = Time.realtimeSinceStartup;
            int mapId = probe.Map.uniqueID;
            int topCount = 0;

            for (int i = 0; i < MaxRegisteredVehicles; i++)
            {
                ref RegisteredVehicle rv = ref Vehicles[i];
                if (!rv.Active)
                {
                    continue;
                }

                if (rv.Vehicle == null || rv.Vehicle.Destroyed || !rv.Vehicle.Spawned ||
                    rv.MapId != mapId || now - rv.LastSeenRealTime > 1.2f ||
                    rv.Sustainers == null || rv.Sustainers.Count == 0)
                {
                    rv = default;
                    continue;
                }

                if (VehiclePhysicsEngine.TryGetVelocity(rv.Vehicle, out Vector2 physPos, out Vector2 physVel))
                {
                    rv.PosXZ = physPos;
                    rv.VelXZ = physVel;
                }

                float distSq = (rv.PosXZ - probe.PosXZ).sqrMagnitude;
                if (distSq > probe.CullRadiusSq)
                {
                    continue;
                }

                if (topCount < MaxModulatedVehicles)
                {
                    int idx = topCount++;
                    NearestVehicles[idx] = new NearestVehicleCandidate { Index = i, DistSq = distSq };
                    while (idx > 0 && NearestVehicles[idx].DistSq < NearestVehicles[idx - 1].DistSq)
                    {
                        (NearestVehicles[idx - 1], NearestVehicles[idx]) = (NearestVehicles[idx], NearestVehicles[idx - 1]);
                        idx--;
                    }
                }
                else if (distSq < NearestVehicles[MaxModulatedVehicles - 1].DistSq)
                {
                    int pos = MaxModulatedVehicles - 1;
                    NearestVehicles[pos] = new NearestVehicleCandidate { Index = i, DistSq = distSq };
                    while (pos > 0 && NearestVehicles[pos].DistSq < NearestVehicles[pos - 1].DistSq)
                    {
                        (NearestVehicles[pos - 1], NearestVehicles[pos]) = (NearestVehicles[pos], NearestVehicles[pos - 1]);
                        pos--;
                    }
                }
            }

            for (int k = 0; k < topCount; k++)
            {
                ref readonly RegisteredVehicle rv = ref Vehicles[NearestVehicles[k].Index];
                List<Sustainer> susts = rv.Sustainers;
                for (int s = 0; s < susts.Count; s++)
                {
                    Sustainer sust = susts[s];
                    if (sust != null && !sust.Ended)
                    {
                        SoundfieldApi.ModulateSustainerAtProbe(
                            sust,
                            rv.PosXZ,
                            rv.VelXZ,
                            1.2f,
                            rv.BasePitch,
                            rv.BaseVol,
                            1f,
                            26f,
                            110f,
                            true);
                    }
                }
            }
        }

        private static void VehicleSustainers_Tick_Postfix(VehicleSustainers __instance)
        {
            if (!AcousticPackActive || __instance == null || RefSustainerVehicle == null || RefActiveSustainers == null)
            {
                return;
            }

            VehiclePawn vehicle = RefSustainerVehicle(__instance);
            List<Sustainer> active = RefActiveSustainers(__instance);
            if (vehicle == null || !vehicle.Spawned || vehicle.Map == null || active == null || active.Count == 0)
            {
                return;
            }

            Vector2 pos;
            Vector2 vel;
            if (!VehiclePhysicsEngine.TryGetVelocity(vehicle, out pos, out vel))
            {
                Vector3 drawPos = vehicle.DrawPos;
                pos = new Vector2(drawPos.x, drawPos.z);
                vel = Vector2.zero;
            }

            float basePitch = 1f;
            float baseVol = 1f;
            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            if (body != null)
            {
                VehiclePhysicsProfile prof = VehiclePhysicsEngine.GetCachedProfile(vehicle);
                float load = Mathf.Clamp(body.EnginePowerOutput, 0f, 1.65f);
                float spdFrac = Mathf.Clamp01(Mathf.Abs(body.ForwardSpeed) / Mathf.Max(1.5f, prof.MaxSpeed));
                basePitch = Mathf.Clamp(0.80f + load * 0.24f + spdFrac * 0.14f, 0.72f, 1.34f);
                baseVol = Mathf.Clamp(0.70f + load * 0.26f, 0.58f, 1.24f);
            }

            UpdateVehicleEngineSustainers(vehicle, pos, vel, active, basePitch, baseVol);
        }

        private static void VehicleTurret_FireTurret_Postfix(VehicleTurret __instance)
        {
            if (!AcousticPackActive || __instance?.vehicle == null || !__instance.vehicle.Spawned || __instance.vehicle.Map == null)
            {
                return;
            }

            int turretId = __instance.uniqueID != 0 ? __instance.uniqueID : __instance.vehicle.thingIDNumber;
            int curTick = Find.TickManager?.TicksGame ?? 0;
            if (!TryAcquireShotDedup(turretId, curTick))
            {
                return;
            }

            ThingDef projDef = __instance.ProjectileDef;
            float speed = projDef?.projectile != null
                ? Mathf.Max(16f, projDef.projectile.speed)
                : (__instance.def != null && __instance.def.projectileSpeed > 0f ? __instance.def.projectileSpeed : 55f);

            int burstCount = Mathf.Max(1, __instance.MaxShotsCurrentFireMode);
            int ticksBetween = Mathf.Max(1, __instance.TicksPerShot);
            Vector3 muzzle = __instance.TurretLocation;

            SoundfieldApi.EmitGunshotAcoustics(
                __instance.vehicle.Map,
                new Vector2(muzzle.x, muzzle.z),
                projDef != null ? null : __instance.vehicle.def,
                projDef,
                speed,
                burstCount,
                ticksBetween,
                turretId,
                true);
        }

        private static bool TryAcquireShotDedup(int turretId, int curTick)
        {
            for (int i = 0; i < MaxShotDedups; i++)
            {
                if (ShotDedups[i].TurretId == turretId && ShotDedups[i].Tick == curTick)
                {
                    return false;
                }
            }

            ShotDedups[shotDedupCursor] = new TurretShotDedup { TurretId = turretId, Tick = curTick };
            shotDedupCursor = (shotDedupCursor + 1) % MaxShotDedups;
            return true;
        }
    }
}
