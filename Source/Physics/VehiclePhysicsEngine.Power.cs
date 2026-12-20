using UnityEngine;
using Vehicles;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class VehiclePhysicsEngine
    {
        private static bool UpdateStationaryEnginePower(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            bool engineRunning = vehicle != null && vehicle.Spawned && vehicle.Drafted && vehicle.CanMoveFinal && !body.BoggedInDeepWater &&
                                 (vehicle.CompFueledTravel == null || !vehicle.CompFueledTravel.EmptyTank);
            float targetPower = engineRunning ? 0.12f : 0.0f;
            body.EnginePowerOutput = Mathf.MoveTowards(body.EnginePowerOutput, targetPower, 0.04f);
            bool isElectric = vehicle?.CompFueledTravel?.Props?.electricPowered == true;
            body.FuelBurnMultiplier = engineRunning
                ? (isElectric ? 0.04f : Mathf.Max(0.12f, body.EnginePowerOutput))
                : 0.0f;
            return engineRunning;
        }

        private static bool UpdateMovingEnginePower(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            float throttle,
            float brake,
            bool overdrive,
            float totalDragMult,
            float realLongAccel,
            float currentMaxSpd)
        {
            bool engineRunning = vehicle != null && vehicle.Spawned && vehicle.Drafted && vehicle.CanMoveFinal && !body.BoggedInDeepWater &&
                                 (vehicle.CompFueledTravel == null || !vehicle.CompFueledTravel.EmptyTank);
            if (!engineRunning)
            {
                body.EnginePowerOutput = 0f;
                body.FuelBurnMultiplier = 0f;
                return false;
            }

            float speedAbs = Mathf.Abs(body.ForwardSpeed);
            float speedFrac = Mathf.Clamp01(speedAbs / Mathf.Max(1f, currentMaxSpd));
            float throttleMag = Mathf.Abs(throttle);
            float turnLoad = (Mathf.Abs(body.YawRateDeg) / Mathf.Max(20f, p.MaxYawRateDeg)) *
                             (p.DriveType == VehicleDriveType.Tracked ? 0.42f : 0.20f);
            float pushLoad = Mathf.Max(body.ActivePushingTicks > 0 ? 0.55f : 0f, body.CollisionLoadBoost);

            float targetPower;
            if (brake > 0.20f && throttleMag < 0.05f && body.ActivePushingTicks <= 0 && body.CollisionLoadBoost < 0.05f)
            {
                // Braking / coasting drops engine back to near-idle!
                targetPower = 0.14f + turnLoad * 0.25f;
            }
            else
            {
                // Real mechanical power demand:
                // 1) Actual acceleration work: high during launch/climb, drops to ~0 once at steady cruise speed!
                float accelAlongThrottle = throttleMag > 0.05f ? Mathf.Max(0f, Mathf.Sign(throttle) * realLongAccel) : 0f;
                float actualAccelFrac = Mathf.Clamp01(accelAlongThrottle / Mathf.Max(0.8f, p.MaxAccel));
                // Also account for throttle headroom below target speed (e.g. climbing mud where speed is stuck below max)
                float speedDeficit = Mathf.Clamp01((currentMaxSpd - speedAbs) / Mathf.Max(1.0f, currentMaxSpd));
                float accelWork = throttleMag * Mathf.Max(actualAccelFrac * 0.72f, speedDeficit * 0.58f) * (overdrive ? 1.25f : 1.0f);

                // 2) Steady-state cruise load to overcome rolling + aerodynamic + terrain resistance:
                //    Paved road (drag ~0.65): ~0.34 -> total ~46% cruise
                //    Soil/grass (drag ~1.00): ~0.46 -> total ~58% cruise
                //    Deep mud/snow/water (drag ~2.0+): ~0.72..0.88 -> total ~84..100% heavy off-road
                float dragFactor = Mathf.Clamp(0.28f + totalDragMult * 0.20f, 0.30f, 0.90f);
                float cruiseLoad = speedFrac * dragFactor;

                // 3) Overdrive (Alt full-speed) & sustained collision/bulldoze surge
                float overdriveBonus = overdrive && throttleMag > 0.5f ? 0.26f : 0f;
                float pushingFloor = pushLoad > 0.25f ? (0.68f + pushLoad) : 0f;

                targetPower = Mathf.Max(0.12f + accelWork + cruiseLoad + turnLoad + overdriveBonus + pushLoad * 0.72f, pushingFloor);
            }

            targetPower = Mathf.Clamp(targetPower, 0.12f, 1.65f);
            // Fast spool-up under throttle/collision shock, natural spool-down once settled at cruising speed
            float spoolRate = targetPower > body.EnginePowerOutput ? 0.20f : 0.08f;
            body.EnginePowerOutput = Mathf.Lerp(body.EnginePowerOutput, targetPower, spoolRate);

            bool isElectric = vehicle.CompFueledTravel?.Props?.electricPowered == true;
            if (isElectric && body.EnginePowerOutput <= 0.16f)
            {
                body.FuelBurnMultiplier = 0.04f; // Electric vehicles draw minimal standby power at idle
            }
            else
            {
                // Specific fuel consumption curve: efficient at steady road cruise (~0.45-0.65x), steeper under full acceleration/overdrive/pushing
                float pwr = body.EnginePowerOutput;
                body.FuelBurnMultiplier = Mathf.Clamp(pwr <= 1.0f ? pwr : 1.0f + (pwr - 1.0f) * 1.18f, 0.04f, 1.85f);
            }
            return true;
        }

        private static void Fuel_ShouldConsumeNow_Postfix(CompFueledTravel __instance, ref bool __result)
        {
            if (__result || !Enabled || __instance == null || __instance.EmptyTank)
            {
                return;
            }
            VehiclePawn vehicle = __instance.Vehicle;
            if (vehicle == null || !vehicle.Spawned || !vehicle.Drafted || !vehicle.CanMoveFinal || !SupportsPhysics(vehicle))
            {
                return;
            }
            if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.BoggedInDeepWater)
            {
                return; // Engine is flooded/stalled in deep water -> zero fuel burn!
            }
            // Engine is running (drafted & operable) -> consume idle/load fuel continuously!
            __result = true;
        }

        private static void Fuel_ConsumptionRatePerTick_Postfix(CompFueledTravel __instance, ref float __result)
        {
            if (!Enabled || __instance == null)
            {
                return;
            }
            VehiclePawn vehicle = __instance.Vehicle;
            if (vehicle == null || !vehicle.Spawned || !SupportsPhysics(vehicle))
            {
                return;
            }
            if (!Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) || !body.Initialized)
            {
                return;
            }

            if (body.BoggedInDeepWater)
            {
                __result = 0f;
                return;
            }
            float mult = body.FuelBurnMultiplier;
            if (mult <= 0.0001f && (!vehicle.Drafted || !vehicle.CanMoveFinal))
            {
                __result = 0f;
                return;
            }
            __result = __instance.ConsumptionRatePerTickRaw * Mathf.Clamp(mult, 0.04f, 1.85f);
        }
    }
}
