using System.Threading;
using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleEntityCollision
    {
        private static void SetKnockedDownUntil(int pawnId, int untilTick)
        {
            while (true)
            {
                if (KnockedDownUntilTick.TryGetValue(pawnId, out int prev))
                {
                    if (untilTick <= prev)
                    {
                        return;
                    }
                    if (KnockedDownUntilTick.TryUpdate(pawnId, untilTick, prev))
                    {
                        return;
                    }
                }
                else if (KnockedDownUntilTick.TryAdd(pawnId, untilTick))
                {
                    Interlocked.Increment(ref knockedDownCount);
                    return;
                }
            }
        }

        private static void GetPosture_Postfix(Pawn p, ref PawnPosture __result)
        {
            if (Volatile.Read(ref knockedDownCount) == 0 || p == null || p.Dead || __result != PawnPosture.Standing)
            {
                return;
            }
            if (KnockedDownUntilTick.TryGetValue(p.thingIDNumber, out int untilTick))
            {
                int curTick = Find.TickManager?.TicksGame ?? 0;
                if (curTick < untilTick)
                {
                    __result = PawnPosture.LayingOnGroundNormal;
                }
            }
        }

        public static bool IsTemporarilyKnockedDown(Pawn pawn, int curTick)
        {
            if (Volatile.Read(ref knockedDownCount) == 0 || pawn == null)
            {
                return false;
            }
            if (KnockedDownUntilTick.TryGetValue(pawn.thingIDNumber, out int untilTick))
            {
                if (curTick < untilTick && !pawn.Dead)
                {
                    return true;
                }
                if (KnockedDownUntilTick.TryRemove(pawn.thingIDNumber, out _))
                {
                    Interlocked.Decrement(ref knockedDownCount);
                }
            }
            return false;
        }

        private static bool IsCeKnockedDown(Pawn pawn)
        {
            if (pawn?.CurJobDef == null) return false;
            JobDef kdDef = GetCeWaitKnockdownDef();
            return kdDef != null && pawn.CurJobDef == kdDef;
        }

        private static JobDef GetCeWaitKnockdownDef()
        {
            if (!ceJobChecked)
            {
                ceJobChecked = true;
                ceWaitKnockdownDef = DefDatabase<JobDef>.GetNamedSilentFail("WaitKnockdown");
            }
            return ceWaitKnockdownDef;
        }

        /// <summary>
        /// Safely finalizes a pawn displacement without freezing their JobDriver:
        /// calling pather.StopDead() with endCurrentJob=false leaves RimWorld Goto/Wander toils stuck forever
        /// waiting for a dead pather. Ending the stalled movement job (while keeping CE WaitKnockdown intact
        /// and preserving Drafted state) lets the pawn resume moving/fighting immediately!
        /// </summary>
        private static void FinalizePawnDisplacement(Pawn pawn, bool preserveKnockdownJob)
        {
            if (pawn == null || pawn.Destroyed || !pawn.Spawned || pawn.Dead)
            {
                return;
            }
            bool keepJob = preserveKnockdownJob && IsCeKnockedDown(pawn);
            pawn.Notify_Teleported(endCurrentJob: !keepJob, resetTweenedPos: false);
        }

        private static void ApplyKnockdownState(Pawn target, Thing instigator, int curTick, int durationTicks)
        {
            if (target == null || target.Dead || target.Destroyed)
            {
                return;
            }

            bool alreadyKd = IsTemporarilyKnockedDown(target, curTick) || IsCeKnockedDown(target);
            int dur = Mathf.Clamp(durationTicks, 55, 220);
            int until = curTick + dur;
            SetKnockedDownUntil(target.thingIDNumber, until);

            if (alreadyKd || !target.Spawned)
            {
                return;
            }

            target.stances?.stunner?.StunFor(Mathf.Min(dur, 110), instigator, addBattleLog: false);

            bool startedCeJob = false;
            if (!target.Downed && target.jobs != null)
            {
                JobDef ceKd = GetCeWaitKnockdownDef();
                if (ceKd != null)
                {
                    try
                    {
                        Job kdJob = JobMaker.MakeJob(ceKd);
                        kdJob.expiryInterval = dur;
                        kdJob.overrideFacing = target.Rotation;
                        target.jobs.StartJob(kdJob, JobCondition.InterruptForced, resumeCurJobAfterwards: false, cancelBusyStances: true);
                        startedCeJob = true;
                    }
                    catch { }
                }
            }
            if (!startedCeJob)
            {
                // End any active Goto/Wander job cleanly instead of bare StopDead() so pawn never freezes after recovery
                FinalizePawnDisplacement(target, preserveKnockdownJob: false);
            }
        }

        public static void TickActiveKnockbacks(int curTick)
        {
            if (lastTickProcessed == curTick)
            {
                return;
            }
            lastTickProcessed = curTick;

            if (Volatile.Read(ref knockedDownCount) > 0 && (curTick & 31) == 0)
            {
                ScratchExpiredIds.Clear();
                foreach (var kv in KnockedDownUntilTick)
                {
                    if (curTick >= kv.Value)
                    {
                        ScratchExpiredIds.Add(kv.Key);
                    }
                }
                for (int i = 0; i < ScratchExpiredIds.Count; i++)
                {
                    if (KnockedDownUntilTick.TryRemove(ScratchExpiredIds[i], out _))
                    {
                        Interlocked.Decrement(ref knockedDownCount);
                    }
                }
            }

            if (ActiveKnockbacks.Count == 0)
            {
                return;
            }

            const float dt = 1f / 60f;
            for (int i = ActiveKnockbacks.Count - 1; i >= 0; i--)
            {
                ActiveKnockback kb = ActiveKnockbacks[i];
                if (kb.Pawn == null || kb.Pawn.Destroyed || !kb.Pawn.Spawned || kb.Pawn.Map != kb.Map)
                {
                    ActiveKnockbacks.RemoveAt(i);
                    continue;
                }
                if (kb.TicksRemaining <= 0)
                {
                    FinalizePawnDisplacement(kb.Pawn, preserveKnockdownJob: true);
                    ActiveKnockbacks.RemoveAt(i);
                    continue;
                }

                kb.TicksRemaining--;
                float spd = kb.Velocity.magnitude;
                if (spd <= 0.4f)
                {
                    FinalizePawnDisplacement(kb.Pawn, preserveKnockdownJob: true);
                    ActiveKnockbacks.RemoveAt(i);
                    continue;
                }

                Vector2 delta = kb.Velocity * dt;
                float stepDist = delta.magnitude;
                int subSteps = Mathf.Max(1, Mathf.CeilToInt(stepDist / 0.28f));
                Vector2 curPos = kb.CurrentPos;
                IntVec3 curCell = kb.Pawn.Position;
                bool hitWall = false;

                for (int st = 1; st <= subSteps; st++)
                {
                    Vector2 subPos = kb.CurrentPos + delta * (st / (float)subSteps);
                    IntVec3 subCell = new IntVec3(
                        Mathf.Clamp(Mathf.FloorToInt(subPos.x), 1, kb.Map.Size.x - 2),
                        0,
                        Mathf.Clamp(Mathf.FloorToInt(subPos.y), 1, kb.Map.Size.z - 2));
                    if (subCell != curCell && IsCellStepBlocked(kb.Map, curCell, subCell))
                    {
                        hitWall = true;
                        break;
                    }
                    curPos = subPos;
                    curCell = subCell;
                }

                if (hitWall)
                {
                    if (kb.HeavyLaunch && spd > 2.2f)
                    {
                        Vector3 slamPos = kb.Pawn.DrawPos;
                        float slamDmg = Mathf.Clamp(spd * 3.8f, 6f, 40f);
                        Thing inst = GetDriverOrVehicle(kb.Instigator);
                        ApplyImpactDamage(kb.Pawn, slamDmg, 0.25f, inst, kb.DamageScale);
                        if (!kb.Pawn.Dead && !kb.Pawn.Destroyed)
                        {
                            ApplyKnockdownState(kb.Pawn, inst, curTick, Mathf.RoundToInt(Mathf.Clamp(65f + spd * 10f, 65f, 165f)));
                        }
                        VfxPrimitives.EmitImpactDustBurst(kb.Map, slamPos, -kb.Velocity, 1.35f, VfxPalette.StoneDebris, puffCount: 3);
                    }
                    if (kb.Pawn.Position != curCell && curCell.InBounds(kb.Map) && !IsImpassableCell(kb.Map, curCell))
                    {
                        kb.Pawn.Position = curCell;
                    }
                    FinalizePawnDisplacement(kb.Pawn, preserveKnockdownJob: true);
                    ActiveKnockbacks.RemoveAt(i);
                    continue;
                }

                kb.CurrentPos = curPos;
                if (kb.Pawn.Position != curCell && curCell.InBounds(kb.Map))
                {
                    kb.Pawn.Position = curCell;
                    FinalizePawnDisplacement(kb.Pawn, preserveKnockdownJob: true);
                }
                // Keep visual sprite synced cleanly with fast knockback motion instead of lagging 1.5 cells behind
                if (kb.Pawn.Drawer?.tweener != null)
                {
                    Vector3 curTw = RefTweenedPos(kb.Pawn.Drawer.tweener);
                    RefTweenedPos(kb.Pawn.Drawer.tweener) = new Vector3(curPos.x, curTw.y, curPos.y);
                }

                float nextSpd = Mathf.Max(0f, spd - kb.Drag * dt);
                kb.Velocity = kb.Velocity.normalized * nextSpd;
                ActiveKnockbacks[i] = kb;
            }
        }

        private static bool TryGetActiveKnockbackVelocity(Pawn pawn, out Vector2 vel)
        {
            for (int i = 0; i < ActiveKnockbacks.Count; i++)
            {
                if (ActiveKnockbacks[i].Pawn == pawn)
                {
                    vel = ActiveKnockbacks[i].Velocity;
                    return true;
                }
            }
            vel = Vector2.zero;
            return false;
        }

        /// <summary>
        /// Computes true 2-body rigid-body momentum exchange (no fixed minimum knockback floor!):
        ///   v'_target = (1 + e) * (m_veh / (m_veh + m_target)) * v_rel
        ///   d_stop    = (v'_target)^2 / (2 * a_friction)
        ///   dv_veh    = (1 + e) * (m_target / (m_veh + m_target)) * v_rel
        /// </summary>
        private static void ComputeMomentumExchange(
            float massVehKg,
            float massTargetKg,
            float closingSpeed,
            float restitution,
            float frictionDecel,
            out float targetPostSpeed,
            out float totalStopDist,
            out float vehicleSpeedLoss)
        {
            float totalMass = Mathf.Max(1f, massVehKg + massTargetKg);
            float factor = 1f + Mathf.Clamp(restitution, 0f, 0.6f);
            targetPostSpeed = factor * (massVehKg / totalMass) * Mathf.Max(0f, closingSpeed);
            vehicleSpeedLoss = factor * (massTargetKg / totalMass) * Mathf.Max(0f, closingSpeed);
            totalStopDist = (targetPostSpeed * targetPostSpeed) / Mathf.Max(2f, 2f * frictionDecel);
        }

        private static void EnqueueKnockback(
            Pawn pawn,
            VehiclePawn instigator,
            Vector2 dir,
            float distanceCells,
            float launchSpeed,
            bool heavyLaunch)
        {
            if (pawn == null || !pawn.Spawned || pawn.Destroyed || dir.sqrMagnitude < 0.0001f || distanceCells < 0.25f)
            {
                return;
            }
            dir.Normalize();

            for (int i = ActiveKnockbacks.Count - 1; i >= 0; i--)
            {
                if (ActiveKnockbacks[i].Pawn == pawn)
                {
                    ActiveKnockbacks.RemoveAt(i);
                }
            }

            float spd = Mathf.Clamp(launchSpeed, 2.2f, 18f);
            float drag = (spd * spd) / Mathf.Max(0.45f, 2f * distanceCells);
            int maxTicks = Mathf.Clamp(Mathf.RoundToInt((spd / Mathf.Max(1f, drag)) * 60f) + 3, 5, 32);

            Vector3 dp = pawn.Position.ToVector3Shifted();
            ActiveKnockbacks.Add(new ActiveKnockback
            {
                Pawn = pawn,
                Map = pawn.Map,
                Instigator = instigator,
                CurrentPos = new Vector2(dp.x, dp.z),
                Velocity = dir * spd,
                Drag = drag,
                TicksRemaining = maxTicks,
                DamageScale = VehiclePhysicsEngine.GetBody(instigator).Damage.PawnScale(instigator, pawn),
                HeavyLaunch = heavyLaunch
            });
        }
    }
}
