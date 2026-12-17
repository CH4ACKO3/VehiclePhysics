using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using CH4AcKO3.ImmersionCore.Modules;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.ImmersionCore.Audio
{
    /// <summary>
    /// Detects community weapon/soundscape audio mods once at startup so ImmersionCore yields overlapping
    /// SoundDef ownership and blends directional cave/low-end tails cleanly without doubling.
    /// </summary>
    public static class AcousticModCompat
    {
        private static bool scanned;

        public static bool HasBulletSounds { get; private set; }
        public static bool HasDmsWeaponSounds { get; private set; }
        public static bool HasSoundscapeEnhanced { get; private set; }

        private static Func<bool> bulletSoundsTurretShot;
        internal static bool BulletSoundsHandlesShot => bulletSoundsTurretShot?.Invoke() == true;

        private static void BindBulletSounds(ModContentPack mod)
        {
            foreach (Assembly assembly in mod.assemblies.loadedAssemblies)
            {
                var active = assembly.GetType("Senilia.BulletSounds.VehicleShotContext")?.GetField("Active");
                var settings = assembly.GetType("Senilia.BulletSounds.BulletSoundsSettings");
                var tails = settings?.GetMethod("IsGunTailEnabled", Type.EmptyTypes);
                var turrets = settings?.GetMethod("IsVehicleTurretTailEnabled", Type.EmptyTypes);
                if (active == null || tails == null || turrets == null)
                {
                    continue;
                }

                // Read their thread-local flag inside FireTurret, including its Harmony postfixes.
                try
                {
                    bulletSoundsTurretShot = Expression.Lambda<Func<bool>>(Expression.AndAlso(
                        Expression.Field(null, active),
                        Expression.AndAlso(Expression.Call(tails), Expression.Call(turrets)))).Compile();
                }
                catch (Exception e)
                {
                    Log.Warning($"[Vehicle Physics] Using built-in turret audio. Bullet Sounds binding failed: {e.Message}");
                }
                return;
            }
        }

        public static void ScanRunningMods()
        {
            if (scanned)
            {
                return;
            }
            scanned = true;

            try
            {
                var mods = LoadedModManager.RunningModsListForReading;
                if (mods == null)
                {
                    return;
                }

                for (int i = 0; i < mods.Count; i++)
                {
                    ModContentPack mod = mods[i];
                    if (mod == null)
                    {
                        continue;
                    }

                    string pkg = (mod.PackageIdPlayerFacing ?? mod.PackageId ?? string.Empty).ToLowerInvariant();
                    if (pkg.Contains("senilia.bulletsounds"))
                    {
                        HasBulletSounds = true;
                        BindBulletSounds(mod);
                    }
                    else if (pkg.Contains("senilia.deadmanswitch.moreweaponsounds"))
                    {
                        HasDmsWeaponSounds = true;
                    }
                    else if (pkg.Contains("tro.soundscape.enhanced"))
                    {
                        HasSoundscapeEnhanced = true;
                    }
                }

                if (HasBulletSounds || HasDmsWeaponSounds || HasSoundscapeEnhanced)
                {
                    Log.Message(
                        $"[ImmersionCore] Audio mod compat detected (BulletSounds={HasBulletSounds}, DMSMoreWeaponSounds={HasDmsWeaponSounds}, SoundscapeEnhanced={HasSoundscapeEnhanced}). Bullet Sounds turret integration={bulletSoundsTurretShot != null}.");
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Modular ballistic, gunshot-tail, flyby (supersonic crack vs subsonic whiz), ricochet/impact,
    /// shell-casing clink, and explosion soundfield pack registered under core.ballistic_acoustics.
    /// </summary>
    public static class BallisticAcousticPack
    {
        public const string ModuleId = "core.ballistic_acoustics";

        private const int MaxTrackedProjectiles = 128;
        private const int MaxBurstTrackers = 16;
        private const int MaxShotDedups = 16;
        private const float SupersonicThresholdCellsPerSec = 62f;
        private const float SubsonicMinCellsPerSec = 18f;

        private struct TrackedProjectile
        {
            public bool Active;
            public int ThingId;
            public Thing Thing;
            public bool IsCe;
            public bool IsArtillery;
            public Map Map;
            public ThingDef Def;
            public WeaponAcousticTier Tier;
            public int EmitterHandle;
            public Vector2 OriginXZ;
            public Vector2 PrevPosXZ;
            public Vector2 VelXZ;
            public float Speed;
            public float Height;
            public float PrevHeight;
            public float PeakHeight;
            public int InitialTicksToImpact;
            public bool CrackTriggered;
            public float LastDotToward;
            public int LastTick;
        }

        private struct BurstTailTracker
        {
            public bool Active;
            public int MapId;
            public int CasterId;
            public float LastTailRealTime;
            public float LastSeenRealTime;
        }

        private struct ShotDedupEntry
        {
            public int CasterId;
            public int Tick;
        }

        private static readonly AccessTools.FieldRef<Projectile, Vector3> RefProjOrigin =
            TryFieldRef<Projectile, Vector3>("origin");

        private static readonly AccessTools.FieldRef<Projectile, Vector3> RefProjDestination =
            TryFieldRef<Projectile, Vector3>("destination");

        private static readonly AccessTools.FieldRef<Projectile, int> RefProjTicksToImpact =
            TryFieldRef<Projectile, int>("ticksToImpact");

        private static readonly TrackedProjectile[] Projectiles = new TrackedProjectile[MaxTrackedProjectiles];
        private static readonly BurstTailTracker[] BurstTrackers = new BurstTailTracker[MaxBurstTrackers];
        private static readonly ShotDedupEntry[] ShotDedups = new ShotDedupEntry[MaxShotDedups];
        private static int shotDedupCursor;

        private static readonly Dictionary<ThingDef, WeaponAcousticTier> TierCache = new(128);
        private static readonly Dictionary<DamageDef, bool> ExplosiveFilterCache = new(32);

        private static Type ceProjectileType;
        private static Func<object, Vector3> ceExactPosGetter;
        private static Func<object, Vector3> ceVelocityGetter;
        private static Func<object, Thing> ceLauncherGetter;
        private static Func<object, Thing> ceEquipmentGetter;
        private static Func<object, float> ceHeightGetter;
        private static Func<object, int> ceTicksToImpactGetter;
        private static Func<object, int> ceStartingTicksGetter;
        private static Type cachedSkyfallerType;
        private static Func<object, int> skyfallerTicksGetter;

        private static bool patchesApplied;
        private static bool frameRegistered;

        private static bool IsActive =>
            SoundfieldApi.Enabled && ImmersionModuleRegistry.IsEnabled(ModuleId);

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

            AcousticModCompat.ScanRunningMods();

            ImmersionModuleRegistry.Register(new SimpleImmersionModule(
                ModuleId,
                "VehiclePhysics_Echoes",
                ImmersionModuleCategory.Audio,
                defaultEnabled: true));

            if (!frameRegistered)
            {
                frameRegistered = true;
                SoundfieldApi.RegisterFrameListener(TickFrame);
            }

            MethodInfo mVerbShot = AccessTools.Method(typeof(Verb_LaunchProjectile), "TryCastShot");
            if (mVerbShot != null)
            {
                harmony.Patch(mVerbShot, postfix: new HarmonyMethod(typeof(BallisticAcousticPack), nameof(Verb_TryCastShot_Postfix)));
            }

            List<MethodInfo> projMethods = AccessTools.GetDeclaredMethods(typeof(Projectile));
            if (projMethods != null)
            {
                HarmonyMethod hmLaunch = new(typeof(BallisticAcousticPack), nameof(Projectile_Launch_Postfix));
                for (int i = 0; i < projMethods.Count; i++)
                {
                    if (projMethods[i].Name == nameof(Projectile.Launch))
                    {
                        harmony.Patch(projMethods[i], postfix: hmLaunch);
                    }
                }
            }

            MethodInfo mProjImpact = AccessTools.Method(typeof(Projectile), "Impact");
            if (mProjImpact != null)
            {
                harmony.Patch(mProjImpact, prefix: new HarmonyMethod(typeof(BallisticAcousticPack), nameof(Projectile_Impact_Prefix)));
            }

            ceProjectileType = AccessTools.TypeByName("CombatExtended.ProjectileCE");
            if (ceProjectileType != null)
            {
                CacheCeAccessors(ceProjectileType);
                List<MethodInfo> ceMethods = AccessTools.GetDeclaredMethods(ceProjectileType);
                if (ceMethods != null)
                {
                    HarmonyMethod hmCeLaunch = new(typeof(BallisticAcousticPack), nameof(ProjectileCE_Launch_Postfix));
                    for (int i = 0; i < ceMethods.Count; i++)
                    {
                        if (ceMethods[i].Name == "Launch")
                        {
                            harmony.Patch(ceMethods[i], postfix: hmCeLaunch);
                        }
                    }
                }

                MethodInfo mCeImpact = AccessTools.Method(ceProjectileType, "Impact");
                if (mCeImpact != null)
                {
                    harmony.Patch(mCeImpact, prefix: new HarmonyMethod(typeof(BallisticAcousticPack), nameof(ProjectileCE_Impact_Prefix)));
                }
            }

            MethodInfo mExplodeSound = AccessTools.Method(typeof(Explosion), "PlayExplosionSound");
            if (mExplodeSound != null)
            {
                harmony.Patch(mExplodeSound, prefix: new HarmonyMethod(typeof(BallisticAcousticPack), nameof(Explosion_PlayExplosionSound_Prefix)));
            }
        }

        public static void Reset()
        {
            Array.Clear(Projectiles, 0, MaxTrackedProjectiles);
            Array.Clear(BurstTrackers, 0, MaxBurstTrackers);
            Array.Clear(ShotDedups, 0, MaxShotDedups);
            shotDedupCursor = 0;
        }

        public static void RegisterExternalProjectile(
            Thing thing,
            Map map,
            ThingDef projDef,
            Vector2 posXZ,
            Vector2 velXZ,
            float height,
            bool isArtillery = false)
        {
            if (!IsActive || thing == null || map == null)
            {
                return;
            }

            WeaponAcousticTier tier = isArtillery ? WeaponAcousticTier.Artillery : ClassifyWeaponTier(null, projDef);
            float speed = velXZ.magnitude;
            if (speed < 1f)
            {
                speed = Mathf.Max(14f, projDef?.projectile?.SpeedTilesPerTick * 60f ?? 30f);
            }

            int initTicks = ReadRemainingTicksToImpact(thing, false);
            TrackProjectileInternal(thing, map, projDef, tier, posXZ, velXZ, speed, height, isArtillery, false, initTicks);
        }

        public static void EmitGunshotAcoustics(
            Map map,
            Vector2 muzzlePos,
            ThingDef weaponDef,
            ThingDef projDef,
            float speedCellsPerSec,
            int burstShotCount,
            int ticksBetweenShots,
            int casterId,
            bool checkHardFloor = true)
        {
            if (!IsActive || map == null)
            {
                return;
            }

            AcousticProbe probe = SoundfieldApi.ActiveProbe;
            if (probe.Map != map)
            {
                return;
            }

            WeaponAcousticTier tier = ClassifyWeaponTier(weaponDef, projDef);
            float dist = Vector2.Distance(probe.PosXZ, muzzlePos);

            if (dist > 285f)
            {
                return;
            }

            float compatScale = (AcousticModCompat.HasBulletSounds || AcousticModCompat.HasDmsWeaponSounds) ? 0.68f : 1f;

            // Optional real-sample shell casing clink (only active if user/pack provides an external sample).
            if (checkHardFloor &&
                AcousticAudioRenderer.HasClip(AcousticClipKind.ShellCasingClink) &&
                tier <= WeaponAcousticTier.HeavyAutocannon &&
                dist <= 16f &&
                probe.ZoomNorm < 0.38f &&
                !AcousticModCompat.HasSoundscapeEnhanced &&
                IsHardFloorCell(map, muzzlePos))
            {
                IntVec3 mCell = new(
                    Mathf.Clamp(Mathf.FloorToInt(muzzlePos.x), 0, map.Size.x - 1),
                    0,
                    Mathf.Clamp(Mathf.FloorToInt(muzzlePos.y), 0, map.Size.z - 1));
                if (AcousticFieldSimulator.GetCellVacuum(map, mCell) < 0.55f)
                {
                    float clinkVol = Mathf.Clamp(0.14f * (1f - dist / 18f) * compatScale, 0.02f, 0.14f);
                    float clinkPitch = 0.94f + ((casterId & 7) * 0.025f);
                    SoundfieldApi.EmitAcousticImpulse(
                        map,
                        muzzlePos,
                        0.3f,
                        AcousticClipKind.ShellCasingClink,
                        clinkVol,
                        clinkPitch,
                        6f,
                        18f,
                        0.075f,
                        true,
                        45);
                }
            }

            if (AcousticModCompat.BulletSoundsHandlesShot)
            {
                return;
            }

            bool hasTailClip = AcousticAudioRenderer.HasClip(AcousticClipKind.GunshotCrackTail);
            bool isRapidBurst = burstShotCount >= 4 && ticksBetweenShots <= 15;
            bool isRocketOrMissile = IsMissileOrRocket(weaponDef, projDef);
            bool needCannonBlast = !isRapidBurst && tier >= WeaponAcousticTier.CannonOrLauncher && dist <= 185f && !isRocketOrMissile;
            if (!hasTailClip && !needCannonBlast)
            {
                return;
            }

            // Coalesce burst-fire tails BEFORE full room/roof/wall occlusion evaluation so rapid automatic fire skips early!
            float burstCooldown = burstShotCount > 1
                ? Mathf.Clamp((ticksBetweenShots / 60f) * 2.1f, 0.14f, 0.42f)
                : 0.10f;

            if (!ShouldEmitCoalescedTail(map.uniqueID, casterId, burstCooldown))
            {
                return;
            }

            AcousticModulation mod = AcousticFieldSimulator.EvaluatePointAtProbe(
                probe,
                muzzlePos,
                Vector2.zero,
                1.2f,
                0f,
                0.75f,
                1.25f,
                52f,
                280f,
                true,
                false);

            if (mod.Vacuum01 >= 0.55f)
            {
                return;
            }

            float delaySec = AcousticFieldSimulator.ComputePropagationDelay(probe, muzzlePos, 240f, 14f, 0.45f);

            // Smooth distance & indoor/cave crossfade for optional real GunshotCrackTail recordings.
            if (hasTailClip && (tier >= WeaponAcousticTier.Rifle || mod.Environment != AcousticEnvironmentKind.OpenOutdoor))
            {
                float farBlend = Mathf.Clamp01(AcousticFieldSimulator.SmoothStep01(14f, 52f, dist) + probe.ZoomNorm * 0.32f);
                float nearBase = mod.Environment != AcousticEnvironmentKind.OpenOutdoor ? 0.30f : 0.08f;
                float caveBoost = mod.Environment switch
                {
                    AcousticEnvironmentKind.MountainCave => 1.28f,
                    AcousticEnvironmentKind.LargeHall => 1.15f,
                    AcousticEnvironmentKind.SmallRoom => 0.88f,
                    _ => 1f
                };
                float tierGain = tier switch
                {
                    WeaponAcousticTier.Artillery => 0.95f,
                    WeaponAcousticTier.CannonOrLauncher => 0.92f,
                    WeaponAcousticTier.HeavyAutocannon => 0.72f,
                    WeaponAcousticTier.Rifle => 0.52f,
                    _ => 0.34f
                };

                float tailVol = Mathf.Clamp(tierGain * Mathf.Lerp(nearBase, 0.92f, farBlend) * caveBoost * compatScale, 0.04f, 0.88f);
                float tailPitch = tier switch
                {
                    WeaponAcousticTier.Artillery => 0.76f,
                    WeaponAcousticTier.CannonOrLauncher => 0.82f,
                    WeaponAcousticTier.HeavyAutocannon => 0.92f,
                    WeaponAcousticTier.Rifle => 1.02f,
                    _ => 1.14f
                };

                SoundfieldApi.EmitAcousticImpulse(
                    map,
                    muzzlePos,
                    1.4f,
                    AcousticClipKind.GunshotCrackTail,
                    tailVol,
                    tailPitch,
                    68f,
                    260f,
                    delaySec,
                    true,
                    (byte)(tier >= WeaponAcousticTier.CannonOrLauncher ? 120 : 88));
            }

            if (needCannonBlast)
            {
                float cal = projDef != null
                    ? CH4AcKO3.VehicleTurretStabilizer.VehicleVfxAndAudio.ParseCaliberMm((projDef.defName ?? "") + " " + (projDef.label ?? ""))
                    : 0f;
                if (cal <= 0f && weaponDef != null)
                {
                    cal = CH4AcKO3.VehicleTurretStabilizer.VehicleVfxAndAudio.ParseCaliberMm((weaponDef.defName ?? "") + " " + (weaponDef.label ?? ""));
                }

                bool useHeavyHowitzer = IsHeavyHowitzerOrSiegeArtillery(weaponDef, projDef, tier, cal);
                AcousticClipKind clipKind;
                float blastVol;
                float blastPitch;
                float refDist;
                float maxDist;
                byte priority;

                if (useHeavyHowitzer)
                {
                    clipKind = AcousticClipKind.HeavyHowitzerBlast;
                    blastVol = 0.94f;
                    blastPitch = cal >= 180f ? 0.90f : (cal >= 145f ? 0.98f : 1.04f);
                    refDist = 62f;
                    maxDist = 210f;
                    priority = 136;
                }
                else
                {
                    clipKind = AcousticClipKind.DistantBassThump;
                    float cal01 = cal > 0f ? Mathf.Clamp01((cal - 55f) / 75f) : 0.75f;
                    blastVol = Mathf.Lerp(0.70f, 0.92f, cal01);
                    blastPitch = Mathf.Lerp(1.12f, 0.96f, cal01);
                    refDist = 54f;
                    maxDist = 185f;
                    priority = 132;
                }

                SoundfieldApi.EmitAcousticImpulse(
                    map,
                    muzzlePos,
                    1.8f,
                    clipKind,
                    blastVol,
                    blastPitch,
                    refDist,
                    maxDist,
                    delaySec,
                    true,
                    priority);
            }
        }

        public static void EmitBallisticImpact(
            Map map,
            Vector2 impactPos,
            Thing hitThing,
            ThingDef projDef,
            Vector2 velXZ,
            bool blockedByShield)
        {
            bool hasRicochet = AcousticAudioRenderer.HasClip(AcousticClipKind.RicochetPing);
            bool hasThud = AcousticAudioRenderer.HasClip(AcousticClipKind.ImpactThud);
            if ((!hasRicochet && !hasThud) || !IsActive || map == null)
            {
                return;
            }

            AcousticProbe probe = SoundfieldApi.ActiveProbe;
            if (probe.Map != map)
            {
                return;
            }

            IntVec3 cell = new(
                Mathf.Clamp(Mathf.FloorToInt(impactPos.x), 0, map.Size.x - 1),
                0,
                Mathf.Clamp(Mathf.FloorToInt(impactPos.y), 0, map.Size.z - 1));

            if (AcousticFieldSimulator.GetCellVacuum(map, cell) >= 0.55f)
            {
                return;
            }

            float dist = Vector2.Distance(probe.PosXZ, impactPos);
            if (dist > 130f)
            {
                return;
            }

            WeaponAcousticTier tier = ClassifyWeaponTier(null, projDef);
            float delaySec = AcousticFieldSimulator.ComputePropagationDelay(probe, impactPos, 240f, 14f, 0.35f);

            if (hasRicochet)
            {
                bool metallic = blockedByShield || IsMetallicHit(hitThing);
                bool stony = !metallic && IsStonyHit(hitThing, map, cell);
                if (metallic)
                {
                    float pingVol = blockedByShield ? 0.78f : 0.68f;
                    float pingPitch = blockedByShield ? 1.18f : (0.88f + (cell.x & 3) * 0.09f);
                    SoundfieldApi.EmitAcousticImpulse(
                        map,
                        impactPos,
                        1.0f,
                        AcousticClipKind.RicochetPing,
                        pingVol,
                        pingPitch,
                        24f,
                        115f,
                        delaySec,
                        true,
                        82);
                }
                else if (stony)
                {
                    SoundfieldApi.EmitAcousticImpulse(
                        map,
                        impactPos,
                        1.0f,
                        AcousticClipKind.RicochetPing,
                        0.48f,
                        1.08f + ((cell.z & 3) * 0.07f),
                        20f,
                        90f,
                        delaySec,
                        true,
                        68);
                }
            }

            if (hasThud)
            {
                float thudVol = tier >= WeaponAcousticTier.CannonOrLauncher
                    ? 0.56f
                    : (tier >= WeaponAcousticTier.HeavyAutocannon ? 0.34f : 0.18f);
                float thudPitch = tier >= WeaponAcousticTier.CannonOrLauncher ? 0.84f : 1.08f;

                SoundfieldApi.EmitAcousticImpulse(
                    map,
                    impactPos,
                    0.8f,
                    AcousticClipKind.ImpactThud,
                    thudVol,
                    thudPitch,
                    18f,
                    85f,
                    delaySec,
                    true,
                    65);
            }
        }

        private static void TickFrame(float dt)
        {
            if (!IsActive)
            {
                return;
            }

            AcousticProbe probe = SoundfieldApi.ActiveProbe;
            if (probe.Map == null)
            {
                return;
            }

            int activeMapId = probe.Map.uniqueID;
            int curTick = Find.TickManager?.TicksGame ?? 0;

            for (int i = 0; i < MaxTrackedProjectiles; i++)
            {
                ref TrackedProjectile tp = ref Projectiles[i];
                if (!tp.Active)
                {
                    continue;
                }

                Thing th = tp.Thing;
                if (th == null || th.Destroyed || !th.Spawned || tp.Map == null || tp.Map.uniqueID != activeMapId)
                {
                    if (tp.EmitterHandle != 0)
                    {
                        SoundfieldApi.ReleaseMovingEmitter(tp.EmitterHandle);
                    }
                    tp = default;
                    continue;
                }

                Vector3 pos3 = ReadProjectileWorldPos(th, tp.IsArtillery, tp.IsCe);
                Vector2 curPosXZ = new(pos3.x, pos3.z);
                float height = Mathf.Max(1.0f, pos3.y);
                tp.Height = height;
                tp.PeakHeight = Mathf.Max(tp.PeakHeight, height);

                if (!probe.IsPaused)
                {
                    int tickDelta = curTick - tp.LastTick;
                    if (tickDelta > 0)
                    {
                        float simDt = tickDelta / 60f;
                        Vector2 disp = curPosXZ - tp.PrevPosXZ;
                        float dispSq = disp.sqrMagnitude;
                        if (dispSq > 0.0001f)
                        {
                            Vector2 rawVel = Vector2.ClampMagnitude(disp / simDt, 195f);
                            tp.VelXZ = tp.VelXZ.sqrMagnitude > 0.1f
                                ? Vector2.Lerp(tp.VelXZ, rawVel, 0.35f)
                                : rawVel;
                            tp.Speed = tp.VelXZ.magnitude;
                        }

                        // Supersonic crack (>= 62 c/s) vs subsonic bullet whiz (18..61 c/s) at Closest Point of Approach:
                        // pure smooth distance attenuation with no hard cutoff boundary.
                        if (!tp.CrackTriggered && !tp.IsArtillery && tp.Speed >= SubsonicMinCellsPerSec)
                        {
                            AcousticFieldSimulator.SegmentCPA(tp.PrevPosXZ, curPosXZ, probe.PosXZ, out float t01, out Vector2 closestPt, out float cpaDist);
                            bool isSupersonic = tp.Speed >= SupersonicThresholdCellsPerSec;

                            float curDotToward = Vector2.Dot(probe.PosXZ - curPosXZ, tp.VelXZ);
                            bool crossedCpa = (tp.LastDotToward >= 0f && curDotToward <= 0f) || (dispSq > 0.25f && t01 > 0.02f && t01 < 0.98f);
                            tp.LastDotToward = curDotToward;

                            float originToCpa = Vector2.Distance(tp.OriginXZ, closestPt);
                            if (crossedCpa && originToCpa >= 3.5f)
                            {
                                tp.CrackTriggered = true;
                                float flightRamp = AcousticFieldSimulator.SmoothStep01(3.5f, 12.0f, originToCpa);
                                if (isSupersonic)
                                {
                                    float refDist = tp.Tier >= WeaponAcousticTier.CannonOrLauncher
                                        ? 18f
                                        : (tp.Tier == WeaponAcousticTier.HeavyAutocannon ? 13f : 9f);
                                    float dRatio = cpaDist / refDist;
                                    float farRatio = cpaDist / (refDist * 2.4f);
                                    float distAtten = 1f / (1f + dRatio + farRatio * farRatio);
                                    float baseCrackVol = tp.Tier >= WeaponAcousticTier.CannonOrLauncher
                                        ? 0.40f
                                        : (tp.Tier == WeaponAcousticTier.HeavyAutocannon ? 0.28f : 0.15f);
                                    float crackVol = Mathf.Clamp(baseCrackVol * distAtten * flightRamp, 0f, 0.48f);

                                    if (crackVol >= 0.008f)
                                    {
                                        float baseCrackPitch = tp.Tier >= WeaponAcousticTier.CannonOrLauncher
                                            ? 0.84f
                                            : (tp.Tier == WeaponAcousticTier.HeavyAutocannon ? 0.98f : 1.12f);
                                        float crackPitch = baseCrackPitch * Mathf.Lerp(0.92f, 1.10f, distAtten);
                                        float machDelay = Mathf.Clamp(cpaDist / AcousticFieldSimulator.DefaultSpeedOfSound, 0f, 0.40f);

                                        SoundfieldApi.EmitAcousticImpulse(
                                            tp.Map,
                                            closestPt,
                                            height,
                                            AcousticClipKind.SupersonicCrack,
                                            crackVol,
                                            crackPitch,
                                            28f,
                                            260f,
                                            machDelay,
                                            true,
                                            125);
                                    }
                                }
                                else
                                {
                                    float refDist = 10f;
                                    float dRatio = cpaDist / refDist;
                                    float farRatio = cpaDist / (refDist * 2.4f);
                                    float distAtten = 1f / (1f + dRatio + farRatio * farRatio);
                                    float baseWhizVol = tp.Tier >= WeaponAcousticTier.HeavyAutocannon ? 0.56f : 0.40f;
                                    float whizVol = Mathf.Clamp(baseWhizVol * distAtten * flightRamp, 0f, 0.60f);

                                    if (whizVol >= 0.008f)
                                    {
                                        SoundfieldApi.EmitAcousticImpulse(
                                            tp.Map,
                                            closestPt,
                                            height,
                                            AcousticClipKind.SubsonicBulletWhiz,
                                            whizVol,
                                            1.0f,
                                            22f,
                                            180f,
                                            0f,
                                            true,
                                            96);
                                    }
                                }
                            }
                        }

                        tp.PrevPosXZ = curPosXZ;
                        tp.PrevHeight = height;
                        tp.LastTick = curTick;
                    }
                }

                if (tp.IsArtillery)
                {
                    float effHeight = Mathf.Min(height, 95f);
                    float dx = curPosXZ.x - probe.PosXZ.x;
                    float dz = curPosXZ.y - probe.PosXZ.y;
                    float dh = effHeight - probe.VirtualHeight;
                    float dist3D = Mathf.Sqrt(dx * dx + dz * dz + dh * dh);
                    float distFade = 1f - AcousticFieldSimulator.SmoothStep01(12f, 135f, dist3D);
                    float baseVol = 0.88f * Mathf.Pow(distFade, 1.45f);
                    if (baseVol > 0.004f)
                    {
                        tp.EmitterHandle = SoundfieldApi.SubmitMovingEmitter(
                            tp.EmitterHandle,
                            tp.Map,
                            curPosXZ,
                            tp.VelXZ,
                            effHeight,
                            AcousticClipKind.ArtilleryWhistle,
                            baseVol,
                            1.0f,
                            42f,
                            145f,
                            1.15f,
                            44f,
                            0.22f);
                    }
                }
                else if (tp.Tier >= WeaponAcousticTier.CannonOrLauncher && tp.Speed < SupersonicThresholdCellsPerSec)
                {
                    float maxWhooshDist = 96f;
                    float dx = curPosXZ.x - probe.PosXZ.x;
                    float dz = curPosXZ.y - probe.PosXZ.y;
                    float dh = height - probe.VirtualHeight;
                    float dist3D = Mathf.Sqrt(dx * dx + dz * dz + dh * dh);
                    float distFade = 1f - AcousticFieldSimulator.SmoothStep01(8f, maxWhooshDist, dist3D);
                    float muzzleRamp = AcousticFieldSimulator.SmoothStep01(4f, 12f, Vector2.Distance(tp.OriginXZ, curPosXZ));
                    float baseVol = 0.34f * Mathf.Pow(distFade, 1.35f) * muzzleRamp;
                    if (baseVol > 0.004f)
                    {
                        tp.EmitterHandle = SoundfieldApi.SubmitMovingEmitter(
                            tp.EmitterHandle,
                            tp.Map,
                            curPosXZ,
                            tp.VelXZ,
                            height,
                            AcousticClipKind.SubsonicWhoosh,
                            baseVol,
                            0.90f,
                            28f,
                            maxWhooshDist + 10f,
                            1.15f,
                            34f,
                            0.18f);
                    }
                }
            }
        }

        // ==================== HARMONY PATCH CALLBACKS ====================

        private static void Verb_TryCastShot_Postfix(Verb_LaunchProjectile __instance, bool __result)
        {
            if (!__result || !IsActive || __instance == null)
            {
                return;
            }

            Thing caster = __instance.caster;
            if (caster == null || caster.Map == null || !caster.Spawned)
            {
                return;
            }

            // Leave VehicleTurret shots to VehicleAcousticBridge so vehicles are never double-processed.
            if (IsVehicleThing(caster))
            {
                return;
            }

            ThingDef projDef = __instance.Projectile;
            ThingDef weaponDef = __instance.EquipmentSource?.def ?? caster.def;
            float speed = Mathf.Max(12f, projDef?.projectile?.SpeedTilesPerTick * 60f ?? 45f);
            Vector3 drawPos = caster.DrawPos;
            int curTick = Find.TickManager?.TicksGame ?? 0;
            RecordShotDedup(caster.thingIDNumber, curTick);

            EmitGunshotAcoustics(
                caster.Map,
                new Vector2(drawPos.x, drawPos.z),
                weaponDef,
                projDef,
                speed,
                Mathf.Max(1, __instance.BurstShotCount),
                Mathf.Max(1, __instance.TicksBetweenBurstShots),
                caster.thingIDNumber,
                true);
        }

        private static void Projectile_Launch_Postfix(Projectile __instance)
        {
            if (!IsActive || __instance == null || !__instance.Spawned || __instance.Map == null)
            {
                return;
            }

            Vector3 pos = __instance.ExactPosition;
            Vector2 posXZ = new(pos.x, pos.z);
            Vector2 dirXZ = Vector2.zero;

            if (RefProjOrigin != null && RefProjDestination != null)
            {
                Vector3 o = RefProjOrigin(__instance);
                Vector3 d = RefProjDestination(__instance);
                Vector2 delta = new(d.x - o.x, d.z - o.z);
                if (delta.sqrMagnitude > 0.001f)
                {
                    dirXZ = delta.normalized;
                }
            }

            float speed = Mathf.Max(12f, __instance.def?.projectile?.SpeedTilesPerTick * 60f ?? 45f);
            ThingDef weaponDef = __instance.EquipmentDef ?? __instance.Launcher?.def;
            WeaponAcousticTier tier = ClassifyWeaponTier(weaponDef, __instance.def);

            int initTicks = RefProjTicksToImpact != null ? RefProjTicksToImpact(__instance) : -1;
            TrackProjectileInternal(
                __instance,
                __instance.Map,
                __instance.def,
                tier,
                posXZ,
                dirXZ * speed,
                speed,
                1.4f,
                tier == WeaponAcousticTier.Artillery,
                false,
                initTicks);
        }

        private static void Projectile_Impact_Prefix(Projectile __instance, Thing hitThing, bool blockedByShield)
        {
            if (!IsActive || __instance == null || __instance.Map == null)
            {
                return;
            }

            Vector3 pos = __instance.ExactPosition;
            Vector2 impactXZ = new(pos.x, pos.z);
            Vector2 velXZ = TryGetTrackedVelocity(__instance.thingIDNumber);
            ReleaseTrackedProjectile(__instance.thingIDNumber);

            EmitBallisticImpact(__instance.Map, impactXZ, hitThing, __instance.def, velXZ, blockedByShield);
        }

        private static void ProjectileCE_Launch_Postfix(Thing __instance)
        {
            if (!IsActive || __instance == null || !__instance.Spawned || __instance.Map == null)
            {
                return;
            }

            Vector3 pos = ceExactPosGetter != null ? ceExactPosGetter(__instance) : __instance.DrawPos;
            Vector2 posXZ = new(pos.x, pos.z);
            // CombatExtended ProjectileCE.velocity is stored in cells/tick -> multiply by 60f for cells/sec.
            Vector3 velCellsPerTick = ceVelocityGetter != null ? ceVelocityGetter(__instance) : Vector3.zero;
            Vector2 velXZ = new(velCellsPerTick.x * 60f, velCellsPerTick.z * 60f);
            float speed = velXZ.magnitude;
            if (speed < 1f)
            {
                speed = Mathf.Max(18f, __instance.def?.projectile?.SpeedTilesPerTick * 60f ?? 65f);
            }

            Thing launcher = ceLauncherGetter != null ? ceLauncherGetter(__instance) : null;
            Thing equipment = ceEquipmentGetter != null ? ceEquipmentGetter(__instance) : null;
            ThingDef weaponDef = equipment?.def ?? launcher?.def;
            WeaponAcousticTier tier = ClassifyWeaponTier(weaponDef, __instance.def);

            float ceH = ceHeightGetter != null ? Mathf.Max(1.0f, ceHeightGetter(__instance)) : Mathf.Max(1.0f, pos.y);
            int initTicks = ceStartingTicksGetter != null
                ? ceStartingTicksGetter(__instance)
                : (ceTicksToImpactGetter != null ? ceTicksToImpactGetter(__instance) : -1);

            TrackProjectileInternal(
                __instance,
                __instance.Map,
                __instance.def,
                tier,
                posXZ,
                velXZ,
                speed,
                ceH,
                tier == WeaponAcousticTier.Artillery,
                true,
                initTicks);

            if (launcher != null && !IsVehicleThing(launcher))
            {
                int curTick = Find.TickManager?.TicksGame ?? 0;
                if (!WasShotRecentlyEmitted(launcher.thingIDNumber, curTick))
                {
                    RecordShotDedup(launcher.thingIDNumber, curTick);
                    Vector3 lPos = launcher.DrawPos;
                    EmitGunshotAcoustics(
                        __instance.Map,
                        new Vector2(lPos.x, lPos.z),
                        weaponDef,
                        __instance.def,
                        speed,
                        1,
                        6,
                        launcher.thingIDNumber,
                        true);
                }
            }
        }

        private static void ProjectileCE_Impact_Prefix(Thing __instance, Thing hitThing)
        {
            if (!IsActive || __instance == null || __instance.Map == null)
            {
                return;
            }

            Vector3 pos = ceExactPosGetter != null ? ceExactPosGetter(__instance) : __instance.DrawPos;
            Vector2 impactXZ = new(pos.x, pos.z);
            Vector2 velXZ = TryGetTrackedVelocity(__instance.thingIDNumber);
            ReleaseTrackedProjectile(__instance.thingIDNumber);

            EmitBallisticImpact(__instance.Map, impactXZ, hitThing, __instance.def, velXZ, false);
        }

        private static bool Explosion_PlayExplosionSound_Prefix(Explosion __instance, SoundDef explosionSound)
        {
            return true;
        }

        // ==================== INTERNAL HELPERS ====================

        private static void TrackProjectileInternal(
            Thing thing,
            Map map,
            ThingDef def,
            WeaponAcousticTier tier,
            Vector2 posXZ,
            Vector2 initialVelXZ,
            float speed,
            float height,
            bool isArtillery,
            bool isCe,
            int initialTicksToImpact = -1)
        {
            AcousticProbe probe = SoundfieldApi.ActiveProbe;
            if (probe.Map != map)
            {
                return;
            }

            int id = thing.thingIDNumber;
            int freeIdx = -1;
            for (int i = 0; i < MaxTrackedProjectiles; i++)
            {
                if (Projectiles[i].Active)
                {
                    if (Projectiles[i].ThingId == id)
                    {
                        return;
                    }
                }
                else if (freeIdx < 0)
                {
                    freeIdx = i;
                }
            }

            if (freeIdx < 0)
            {
                return;
            }

            float dotToward = Vector2.Dot(probe.PosXZ - posXZ, initialVelXZ);
            Projectiles[freeIdx] = new TrackedProjectile
            {
                Active = true,
                ThingId = id,
                Thing = thing,
                IsCe = isCe,
                IsArtillery = isArtillery,
                Map = map,
                Def = def,
                Tier = tier,
                EmitterHandle = 0,
                OriginXZ = posXZ,
                PrevPosXZ = posXZ,
                VelXZ = initialVelXZ,
                Speed = speed,
                Height = height,
                PrevHeight = height,
                PeakHeight = height,
                InitialTicksToImpact = initialTicksToImpact,
                CrackTriggered = isArtillery,
                LastDotToward = dotToward,
                LastTick = Find.TickManager?.TicksGame ?? 0
            };
        }

        private static void ReleaseTrackedProjectile(int thingId)
        {
            for (int i = 0; i < MaxTrackedProjectiles; i++)
            {
                if (Projectiles[i].Active && Projectiles[i].ThingId == thingId)
                {
                    if (Projectiles[i].EmitterHandle != 0)
                    {
                        SoundfieldApi.ReleaseMovingEmitter(Projectiles[i].EmitterHandle);
                    }
                    Projectiles[i] = default;
                    return;
                }
            }
        }

        private static Vector2 TryGetTrackedVelocity(int thingId)
        {
            for (int i = 0; i < MaxTrackedProjectiles; i++)
            {
                if (Projectiles[i].Active && Projectiles[i].ThingId == thingId)
                {
                    return Projectiles[i].VelXZ;
                }
            }
            return Vector2.zero;
        }

        private static Vector3 ReadProjectileWorldPos(Thing th, bool isArtillery, bool isCe)
        {
            if (!isCe && th is Projectile proj)
            {
                return proj.ExactPosition;
            }
            if (isCe)
            {
                Vector3 pos = ceExactPosGetter != null ? ceExactPosGetter(th) : th.DrawPos;
                if (ceHeightGetter != null)
                {
                    pos.y = Mathf.Max(pos.y, ceHeightGetter(th));
                }
                return pos;
            }
            return th.DrawPos;
        }

        private static int ReadRemainingTicksToImpact(Thing th, bool isCe)
        {
            if (th == null)
            {
                return -1;
            }
            if (isCe && ceTicksToImpactGetter != null)
            {
                return ceTicksToImpactGetter(th);
            }
            if (!isCe && th is Projectile proj && RefProjTicksToImpact != null)
            {
                return RefProjTicksToImpact(proj);
            }
            if (!isCe)
            {
                Type t = th.GetType();
                if (cachedSkyfallerType != t)
                {
                    cachedSkyfallerType = t;
                    skyfallerTicksGetter = CompileIntGetter(t, "ProjectileTicksToImpact", "ticksToImpact");
                }
                if (skyfallerTicksGetter != null)
                {
                    return skyfallerTicksGetter(th);
                }
            }
            return -1;
        }

        private static Func<object, int> CompileIntGetter(Type t, string propName, string fieldName)
        {
            try
            {
                ParameterExpression pObj = Expression.Parameter(typeof(object), "obj");
                UnaryExpression cast = Expression.Convert(pObj, t);
                if (!string.IsNullOrEmpty(propName))
                {
                    PropertyInfo prop = t.GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (prop != null && (prop.PropertyType == typeof(int) || prop.PropertyType == typeof(float)))
                    {
                        Expression body = Expression.Property(cast, prop);
                        if (prop.PropertyType != typeof(int))
                        {
                            body = Expression.Convert(body, typeof(int));
                        }
                        return Expression.Lambda<Func<object, int>>(body, pObj).Compile();
                    }
                }
                if (!string.IsNullOrEmpty(fieldName))
                {
                    FieldInfo field = t.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (field != null && (field.FieldType == typeof(int) || field.FieldType == typeof(float)))
                    {
                        Expression body = Expression.Field(cast, field);
                        if (field.FieldType != typeof(int))
                        {
                            body = Expression.Convert(body, typeof(int));
                        }
                        return Expression.Lambda<Func<object, int>>(body, pObj).Compile();
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static bool ShouldEmitCoalescedTail(int mapId, int casterId, float cooldownSec)
        {
            float now = Time.realtimeSinceStartup;
            int freeIdx = -1;
            int oldestIdx = 0;
            float oldestTime = float.MaxValue;

            for (int i = 0; i < MaxBurstTrackers; i++)
            {
                ref BurstTailTracker bt = ref BurstTrackers[i];
                if (bt.Active && bt.MapId == mapId && bt.CasterId == casterId)
                {
                    bt.LastSeenRealTime = now;
                    if (now - bt.LastTailRealTime < cooldownSec)
                    {
                        return false;
                    }
                    bt.LastTailRealTime = now;
                    return true;
                }

                if (!bt.Active && freeIdx < 0)
                {
                    freeIdx = i;
                }
                else if (bt.Active && bt.LastSeenRealTime < oldestTime)
                {
                    oldestTime = bt.LastSeenRealTime;
                    oldestIdx = i;
                }
            }

            int idx = freeIdx >= 0 ? freeIdx : oldestIdx;
            BurstTrackers[idx] = new BurstTailTracker
            {
                Active = true,
                MapId = mapId,
                CasterId = casterId,
                LastTailRealTime = now,
                LastSeenRealTime = now
            };
            return true;
        }

        private static bool WasShotRecentlyEmitted(int casterId, int curTick)
        {
            for (int i = 0; i < MaxShotDedups; i++)
            {
                if (ShotDedups[i].CasterId == casterId && Math.Abs(curTick - ShotDedups[i].Tick) <= 1)
                {
                    return true;
                }
            }
            return false;
        }

        private static void RecordShotDedup(int casterId, int curTick)
        {
            ShotDedups[shotDedupCursor] = new ShotDedupEntry { CasterId = casterId, Tick = curTick };
            shotDedupCursor = (shotDedupCursor + 1) % MaxShotDedups;
        }

        private static bool IsAcousticExplosion(DamageDef damType, float radius)
        {
            if (damType == null)
            {
                return radius >= 2.0f;
            }

            if (ExplosiveFilterCache.TryGetValue(damType, out bool cached))
            {
                return cached;
            }

            bool result = false;
            if (damType != DamageDefOf.EMP &&
                damType != DamageDefOf.Extinguish &&
                damType != DamageDefOf.Smoke &&
                damType != DamageDefOf.Stun &&
                damType != DamageDefOf.ToxGas &&
                damType != DamageDefOf.Deterioration &&
                damType != DamageDefOf.Rotting &&
                damType != DamageDefOf.VacuumBurn &&
                damType != DamageDefOf.Frostbite &&
                damType != DamageDefOf.SurgicalCut &&
                damType != DamageDefOf.ExecutionCut)
            {
                result = damType.isExplosive || damType == DamageDefOf.Bomb || damType == DamageDefOf.Flame || damType.soundExplosion != null;
            }

            ExplosiveFilterCache[damType] = result;
            return result;
        }

        private static bool IsMissileOrRocket(ThingDef weaponDef, ThingDef projDef)
        {
            string dn = projDef?.defName ?? string.Empty;
            string wdn = weaponDef?.defName ?? string.Empty;
            return ContainsAnyIgnoreCase(dn, "Missile", "ATGM", "TOW", "Javelin", "Rocket", "RPG") ||
                   ContainsAnyIgnoreCase(wdn, "Missile", "ATGM", "TOW", "Javelin", "Rocket", "RPG");
        }

        private static bool IsHeavyHowitzerOrSiegeArtillery(ThingDef weaponDef, ThingDef projDef, WeaponAcousticTier tier, float caliberMm)
        {
            if (IsMissileOrRocket(weaponDef, projDef))
            {
                return false;
            }
            if (caliberMm > 0f && caliberMm < 50f)
            {
                return false;
            }
            if (caliberMm >= 145f)
            {
                return true;
            }
            if (tier == WeaponAcousticTier.Artillery)
            {
                return true;
            }
            return projDef?.projectile != null && projDef.projectile.explosionRadius >= 3.2f;
        }

        private static int SafeGetDamageAmount(ProjectileProperties props)
        {
            if (props == null || props.damageDef == null) return 0;
            try { return props.GetDamageAmount(null); } catch { return 0; }
        }

        private static float SafeGetArmorPenetration(ProjectileProperties props)
        {
            if (props == null || props.damageDef == null) return 0f;
            try { return props.GetArmorPenetration(null); } catch { return 0f; }
        }

        private static WeaponAcousticTier ClassifyWeaponTier(ThingDef weaponDef, ThingDef projDef)
        {
            ThingDef key = projDef ?? weaponDef;
            if (key == null)
            {
                return WeaponAcousticTier.LightSmallArm;
            }

            if (TierCache.TryGetValue(key, out WeaponAcousticTier cached))
            {
                return cached;
            }

            WeaponAcousticTier tier = WeaponAcousticTier.LightSmallArm;
            ProjectileProperties props = projDef?.projectile;
            string dn = key.defName ?? string.Empty;
            string wdn = weaponDef?.defName ?? string.Empty;

            if (props != null)
            {
                bool isCeProps = string.Equals(props.GetType().Name, "ProjectilePropertiesCE", StringComparison.Ordinal);
                int dmg = SafeGetDamageAmount(props);
                float vanillaAp = isCeProps ? 0f : SafeGetArmorPenetration(props);
                float rad = props.explosionRadius;
                float spd = props.speed;

                if (props.flyOverhead ||
                    (rad >= 2.6f && spd < 55f) ||
                    ContainsIgnoreCase(dn, "Mortar") ||
                    ContainsIgnoreCase(dn, "Artillery") ||
                    ContainsIgnoreCase(dn, "Howitzer") ||
                    (projDef == null && (ContainsIgnoreCase(wdn, "Mortar") || ContainsIgnoreCase(wdn, "Artillery"))))
                {
                    tier = WeaponAcousticTier.Artillery;
                }
                else
                {
                    float cal = CH4AcKO3.VehicleTurretStabilizer.VehicleVfxAndAudio.ParseCaliberMm(dn);
                    if (cal <= 0f && !string.IsNullOrEmpty(wdn))
                    {
                        cal = CH4AcKO3.VehicleTurretStabilizer.VehicleVfxAndAudio.ParseCaliberMm(wdn);
                    }

                    if (cal > 0f)
                    {
                        if (cal >= 50f)
                        {
                            tier = WeaponAcousticTier.CannonOrLauncher;
                        }
                        else if (cal >= 14.5f)
                        {
                            tier = WeaponAcousticTier.HeavyAutocannon;
                        }
                        else if (rad >= 2.2f)
                        {
                            tier = WeaponAcousticTier.CannonOrLauncher;
                        }
                        else if (cal >= 5.0f)
                        {
                            tier = WeaponAcousticTier.Rifle;
                        }
                    }
                    else if (rad >= 1.8f ||
                             ContainsAnyIgnoreCase(dn, "CannonShell", "TankShell", "Rocket", "Missile", "ATGM", "RPG", "APFSDS", "HEAT", "HESH", "APCBC") ||
                             (isCeProps ? dmg >= 120 : (dmg >= 55 || vanillaAp >= 0.45f)))
                    {
                        tier = WeaponAcousticTier.CannonOrLauncher;
                    }
                    else if (ContainsIgnoreCase(dn, "Autocannon") ||
                             rad >= 0.9f ||
                             (isCeProps ? dmg >= 55 : (dmg >= 26 || vanillaAp >= 0.25f)))
                    {
                        tier = WeaponAcousticTier.HeavyAutocannon;
                    }
                    else if (dmg >= 14 ||
                             spd >= 65f ||
                             (!isCeProps && vanillaAp >= 0.16f) ||
                             ContainsAnyIgnoreCase(dn, "Bullet_HMG", "Bullet_MMG", "Bullet_LMG", "Bullet_MiniTurret") ||
                             ContainsAnyIgnoreCase(wdn, "Rifle", "Sniper", "LMG"))
                    {
                        tier = WeaponAcousticTier.Rifle;
                    }
                }
            }

            TierCache[key] = tier;
            return tier;
        }

        private static bool ContainsAnyIgnoreCase(string text, params string[] tokens)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }
            for (int i = 0; i < tokens.Length; i++)
            {
                if (text.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsHardFloorCell(Map map, Vector2 posXZ)
        {
            IntVec3 cell = new(
                Mathf.Clamp(Mathf.FloorToInt(posXZ.x), 0, map.Size.x - 1),
                0,
                Mathf.Clamp(Mathf.FloorToInt(posXZ.y), 0, map.Size.z - 1));
            TerrainDef t = map.terrainGrid?.TerrainAt(cell);
            if (t == null || t.IsWater || t.IsSoil || t.IsCarpet)
            {
                return false;
            }
            return t.IsFloor || t.IsRoad || t.IsRock || t.IsSubstructure;
        }

        private static bool IsMetallicHit(Thing hitThing)
        {
            if (hitThing == null)
            {
                return false;
            }

            if (IsVehicleThing(hitThing))
            {
                return true;
            }

            if (hitThing is Pawn pawn)
            {
                if (pawn.RaceProps?.IsMechanoid == true)
                {
                    return true;
                }
                List<Apparel> worn = pawn.apparel?.WornApparel;
                if (worn != null)
                {
                    for (int i = 0; i < worn.Count; i++)
                    {
                        Apparel ap = worn[i];
                        if (ap?.Stuff?.stuffProps?.categories != null &&
                            ap.Stuff.stuffProps.categories.Contains(StuffCategoryDefOf.Metallic))
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            ThingDef stuff = hitThing.Stuff;
            if (stuff?.stuffProps?.categories != null && stuff.stuffProps.categories.Contains(StuffCategoryDefOf.Metallic))
            {
                return true;
            }

            if (hitThing is Building_Turret)
            {
                return true;
            }

            List<ThingDefCountClass> costs = hitThing.def?.costList;
            if (costs != null && costs.Count > 0)
            {
                for (int i = 0; i < costs.Count; i++)
                {
                    ThingDef td = costs[i].thingDef;
                    if (td == ThingDefOf.Steel || td == ThingDefOf.Plasteel)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsStonyHit(Thing hitThing, Map map, IntVec3 cell)
        {
            if (hitThing != null)
            {
                if (hitThing.def.IsNonResourceNaturalRock)
                {
                    return true;
                }
                ThingDef stuff = hitThing.Stuff;
                if (stuff?.stuffProps?.categories != null && stuff.stuffProps.categories.Contains(StuffCategoryDefOf.Stony))
                {
                    return true;
                }
            }

            TerrainDef t = map.terrainGrid?.TerrainAt(cell);
            return t != null && (t.IsRock || t.IsRoad || t.IsFloor || t.IsSubstructure);
        }

        private static bool IsVehicleThing(Thing thing)
        {
            return thing != null && string.Equals(thing.GetType().Namespace, "Vehicles", StringComparison.Ordinal);
        }

        private static bool ContainsIgnoreCase(string source, string value)
        {
            return !string.IsNullOrEmpty(source) && source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void CacheCeAccessors(Type ceType)
        {
            try
            {
                PropertyInfo pExact = ceType.GetProperty("ExactPosition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pExact != null && pExact.PropertyType == typeof(Vector3))
                {
                    ParameterExpression pObj = Expression.Parameter(typeof(object), "obj");
                    ceExactPosGetter = Expression.Lambda<Func<object, Vector3>>(
                        Expression.Property(Expression.Convert(pObj, ceType), pExact), pObj).Compile();
                }

                PropertyInfo pVel = ceType.GetProperty("Velocity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pVel != null && pVel.PropertyType == typeof(Vector3))
                {
                    ParameterExpression pObj = Expression.Parameter(typeof(object), "obj");
                    ceVelocityGetter = Expression.Lambda<Func<object, Vector3>>(
                        Expression.Property(Expression.Convert(pObj, ceType), pVel), pObj).Compile();
                }
                else
                {
                    FieldInfo fVel = ceType.GetField("velocity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (fVel != null && fVel.FieldType == typeof(Vector3))
                    {
                        ParameterExpression pObj = Expression.Parameter(typeof(object), "obj");
                        ceVelocityGetter = Expression.Lambda<Func<object, Vector3>>(
                            Expression.Field(Expression.Convert(pObj, ceType), fVel), pObj).Compile();
                    }
                }

                FieldInfo fLauncher = ceType.GetField("launcher", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fLauncher != null && typeof(Thing).IsAssignableFrom(fLauncher.FieldType))
                {
                    ParameterExpression pObj = Expression.Parameter(typeof(object), "obj");
                    ceLauncherGetter = Expression.Lambda<Func<object, Thing>>(
                        Expression.Field(Expression.Convert(pObj, ceType), fLauncher), pObj).Compile();
                }

                FieldInfo fEquip = ceType.GetField("equipment", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fEquip != null && typeof(Thing).IsAssignableFrom(fEquip.FieldType))
                {
                    ParameterExpression pObj = Expression.Parameter(typeof(object), "obj");
                    ceEquipmentGetter = Expression.Lambda<Func<object, Thing>>(
                        Expression.Field(Expression.Convert(pObj, ceType), fEquip), pObj).Compile();
                }

                PropertyInfo pHeight = ceType.GetProperty("Height", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pHeight != null && (pHeight.PropertyType == typeof(float) || pHeight.PropertyType == typeof(int)))
                {
                    ParameterExpression pObj = Expression.Parameter(typeof(object), "obj");
                    Expression body = Expression.Property(Expression.Convert(pObj, ceType), pHeight);
                    if (pHeight.PropertyType != typeof(float))
                    {
                        body = Expression.Convert(body, typeof(float));
                    }
                    ceHeightGetter = Expression.Lambda<Func<object, float>>(body, pObj).Compile();
                }

                ceTicksToImpactGetter = CompileIntGetter(ceType, "ticksToImpact", "intTicksToImpact");
                ceStartingTicksGetter = CompileIntGetter(ceType, null, "startingTicksToImpact");
            }
            catch
            {
                ceExactPosGetter = null;
                ceVelocityGetter = null;
                ceLauncherGetter = null;
                ceEquipmentGetter = null;
                ceHeightGetter = null;
                ceTicksToImpactGetter = null;
                ceStartingTicksGetter = null;
            }
        }
    }
}
