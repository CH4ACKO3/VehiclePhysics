using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Vehicles.Rendering;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    /// <summary>
    /// Orthogonal Vehicle Order UI for land tracked/wheeled vehicles:
    /// - Default RMB / RMB-drag: Avoid obstacles + StopAtPose at continuous (x, z, headingDeg) [Green]
    /// - Ctrl (or Shift if swapped) / one-shot gizmo: Collision/Crush Mode (widens reachability through walls &amp; rock) [Orange]
    /// - Alt / one-shot gizmo: Full-Speed Mode (no pre-arrival braking + dashed braking-coast preview) [Red]
    /// - Shift (or Ctrl if swapped): Append queued waypoint leg (each leg keeps its own Collision/FullSpeed/Reverse flags)
    /// - Auto-Reverse: clicking behind within reverse range or dragging rear point while keeping front armor forward!
    /// - Live multi-leg path &amp; overshoot coast overlay rendered for selected vehicles.
    /// </summary>
    internal static partial class VehicleOrderUI
    {
        [StaticConstructorOnStartup]
        private static class Icons
        {
            public static readonly Texture2D Collision = ContentFinder<Texture2D>.Get("UI/VehiclePhysics/Collision");
            public static readonly Texture2D FullSpeed = ContentFinder<Texture2D>.Get("UI/VehiclePhysics/FullSpeed");
            public static readonly Texture2D Reverse = ContentFinder<Texture2D>.Get("UI/VehiclePhysics/Reverse");
            public static readonly Texture2D ClearQueue = ContentFinder<Texture2D>.Get("UI/VehiclePhysics/ClearQueue");
        }

        private static readonly AccessTools.FieldRef<BaseTargeter, VehiclePawn> RefTargeterVehicle =
            AccessTools.FieldRefAccess<BaseTargeter, VehiclePawn>("vehicle");
        private static readonly AccessTools.FieldRef<VehicleOrientationController, List<VehiclePawn>> RefOrientationVehicles =
            AccessTools.FieldRefAccess<VehicleOrientationController, List<VehiclePawn>>("vehicles");
        private static readonly AccessTools.FieldRef<VehicleOrientationController, Vector3> RefOrientationClickPos =
            AccessTools.FieldRefAccess<VehicleOrientationController, Vector3>("clickPos");
        private static readonly AccessTools.FieldRef<VehicleOrientationController, float> RefOrientationTimeHeld =
            AccessTools.FieldRefAccess<VehicleOrientationController, float>("timeHeldDown");
        private static readonly AccessTools.FieldRef<VehicleTurret, float> RefRestrictedTheta =
            AccessTools.FieldRefAccess<VehicleTurret, float>("restrictedTheta");
        private static readonly AccessTools.FieldRef<VehicleTurret, int> RefTurretReloadTicks =
            AccessTools.FieldRefAccess<VehicleTurret, int>("reloadTicks");

        internal static VehicleOrientationController ActiveOrientation { get; private set; }
        private static bool freePoseActive;
        private static Vector2 freeOrigin;
        private static bool freeHasHeading;
        private static float freeHeadingDeg;
        private static bool freePoseClear = true;
        private static Thing freeLockedTarget;

        private static bool multiPoseActive;
        private static readonly List<VehiclePawn> multiVehicles = new List<VehiclePawn>();
        private static Vector2 multiStartPos;
        private static Vector2 multiEndPos;
        private static bool multiIsLineDrag;
        private static bool multiHasManualYaw;
        private static float multiManualYawOffsetDeg;
        private static readonly List<Vector2> multiAssignedDests = new List<Vector2>();
        private static readonly List<float> multiAssignedHeadings = new List<float>();
        private static readonly List<bool> multiAssignedClear = new List<bool>();

        public static void ClearSessionState()
        {
            ActiveOrientation = null;
            freePoseActive = false;
            freeHasHeading = false;
            freePoseClear = true;
            freeLockedTarget = null;
            multiPoseActive = false;
            multiVehicles.Clear();
            multiIsLineDrag = false;
            multiHasManualYaw = false;
            multiManualYawOffsetDeg = 0f;
            multiAssignedDests.Clear();
            multiAssignedHeadings.Clear();
            multiAssignedClear.Clear();
        }

        public static void ApplyPatches(Harmony harmony)
        {
            DirectDriving.ApplyPatches(harmony);
#if !NETFRAMEWORK
            if (VehicleMapBridge.Active)
                Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), "CanFitAt"),
                    prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(CanFitAcrossRamp)));
#endif
            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), "Init",
                    new[] { typeof(List<VehiclePawn>), typeof(IntVec3), typeof(IntVec3) }),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_Init_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), nameof(VehicleOrientationController.TargeterUpdate)),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_TargeterUpdate_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), nameof(VehicleOrientationController.ProcessInputEvents)),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_ProcessInputEvents_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), "ConfirmOrientation"),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_Confirm_Prefix)) { before = new[] { "Rimworld.Multiplayer.VehicleOrderAim" } });

            Patch(harmony, AccessTools.Method(typeof(VehicleOrientationController), nameof(VehicleOrientationController.StopTargeting)),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Orientation_StopTargeting_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehiclePawn), nameof(VehiclePawn.GetGizmos)),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(VehiclePawn_GetGizmos_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.PatherDraw)),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(PatherDraw_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(FloatMenuOptionProvider), nameof(FloatMenuOptionProvider.GetOptions),
                    new[] { typeof(FloatMenuContext) }),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(FloatMenuProvider_GetOptions_Prefix)));

            // Replace VF's expensive per-OnGUI-frame ChunkSearch BFS + null-region warning spam in OrderVehicle float menu
            // with an O(1) instant physics reachability check (eliminates the severe lag spike / freeze on "Cannot reach this area"!)
            Type orderVehProvider = AccessTools.TypeByName("Vehicles.FloatMenuOptionProvider_OrderVehicle");
            if (orderVehProvider != null)
            {
                if ((ModsConfig.IsActive("rwmt.multiplayer") || ModsConfig.IsActive("rimworld.multiplayer")) &&
                    AccessTools.Method(orderVehProvider, "PawnGotoAction") is { } action)
                {
                    Patch(harmony, action, prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(PawnGotoAction_Prefix)));
                    vfGoto = action.CreateDelegate<Action<IntVec3, VehiclePawn, IntVec3, Rot8>>();
                }
                Patch(harmony, AccessTools.Method(orderVehProvider, "GetSingleOption", new[] { typeof(FloatMenuContext) }),
                    prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(OrderVehicle_GetSingleOption_Prefix)));
                Patch(harmony, AccessTools.Method(orderVehProvider, "VehicleCanGoto", new[] { typeof(VehiclePawn), typeof(IntVec3) }),
                    prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(OrderVehicle_VehicleCanGoto_Prefix)));
            }

            // Guard VF's ChunkSearch.QueueNewOpenRegion against null regions when a vehicle rests close to walls/obstacles
            // under continuous OBB physics (prevents 190+/sec "Tried to queue null region (Vehicles)" stack-trace storms).
            Type chunkSearchType = AccessTools.TypeByName("Vehicles.ChunkSearch");
            if (chunkSearchType != null)
            {
                Patch(harmony, AccessTools.Method(chunkSearchType, "QueueNewOpenRegion"),
                    prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(ChunkSearch_QueueNewOpenRegion_Prefix)));
            }

            // Suppress vanilla Alt beauty overlay while controlling a drafted vehicle (Alt is our Full-Speed modifier!)
            Patch(harmony, AccessTools.Method(typeof(BeautyDrawer), "ShouldShow"),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(BeautyDrawer_ShouldShow_Prefix)));

            // Right-click on any VF Command_Turret / Command_CooldownAction Gizmo -> Aim Only
            // (Command_CooldownAction overrides GizmoOnGUI directly without calling Command.GizmoOnGUIInt!)
            Type cmdCooldownType = AccessTools.TypeByName("Vehicles.Rendering.Command_CooldownAction");
            if (cmdCooldownType != null)
            {
                Patch(harmony, AccessTools.Method(cmdCooldownType, "GizmoOnGUI",
                        new[] { typeof(Vector2), typeof(float), typeof(GizmoRenderParms) }),
                    prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(CommandCooldown_GizmoOnGUI_Prefix)));
            }
            Patch(harmony, AccessTools.Method(typeof(Command_Turret), nameof(Command_Turret.ProcessInput), new[] { typeof(Event) }),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(CommandTurret_ProcessInput_Prefix)));
            Patch(harmony, AccessTools.Method(typeof(Command), "GizmoOnGUIInt", new[] { typeof(Rect), typeof(GizmoRenderParms) }),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(Command_GizmoOnGUIInt_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleTurret), "DrawAimPie"),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(VehicleTurret_DrawAimPie_Prefix)));
            Patch(harmony, AccessTools.Method(typeof(VehicleTurret), "DrawTargeter"),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(VehicleTurret_DrawTargeter_Prefix)),
                postfix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(VehicleTurret_DrawTargeter_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(CompVehicleTurrets), "DevModeReloadTurret", new[] { typeof(VehicleTurret) }),
                prefix: new HarmonyMethod(typeof(VehicleOrderUI), nameof(CompVehicleTurrets_DevModeReloadTurret_Prefix)));
        }

#if !NETFRAMEWORK
        // VF 1.7 checks the source map even when the destination is on the other side of a VMF ramp.
        private static bool CanFitAcrossRamp(VehiclePawn vehicle, IntVec3 cell, Rot8 rot, ref bool __result)
        {
            if (VehicleMapBridge.InteriorDestination(vehicle) is not Map map || !VehiclePhysicsEngine.SupportsPhysics(vehicle))
                return true;
            __result = cell.InBounds(map) && !vehicle.LocationRestrictedBySize(map, cell, VehicleMapBridge.DestinationRotation(map, rot)) &&
                map.GetDetachedMapComponent<VehiclePositionManager>().ClaimedBy(cell) == null;
            return false;
        }
#endif

        private static void Patch(Harmony harmony, System.Reflection.MethodBase target, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            if (target == null)
            {
                Log.Warning("[SmoothVehicles] VehicleOrderUI skipped missing patch target.");
                return;
            }
            harmony.Patch(target, prefix: prefix, postfix: postfix);
        }

        // VF can turn in place or append to its own path queue before TryTakeOrderedJob runs.
        private static Action<IntVec3, VehiclePawn, IntVec3, Rot8> vfGoto;

        private static bool PawnGotoAction_Prefix(IntVec3 clickCell, VehiclePawn vehicle, IntVec3 gotoLoc, Rot8 rot)
        {
            if (!MultiplayerOrders.Interface) return MultiplayerOrders.CanIssueVfMove(vehicle);
            if (!MultiplayerOrders.RejectOccupied(vehicle)) OrderVfMove(vehicle, clickCell, gotoLoc, rot.AsInt);
            return false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void OrderVfMove(VehiclePawn vehicle, IntVec3 clickCell, IntVec3 gotoLoc, int rotation)
        {
            if (!MultiplayerOrders.CanOrderMove(vehicle) || !vehicle.Drafted || !vehicle.CanMoveFinal ||
                !clickCell.InBounds(vehicle.Map) || !gotoLoc.InBounds(vehicle.Map)) return;
            vfGoto(clickCell, vehicle, gotoLoc, rotation is >= 0 and < 8 ? new Rot8(rotation) : Rot8.Invalid);
        }

        private static bool IsCtrlHeld()
        {
            Event ev = Event.current;
            if (ev != null && ev.type != EventType.Ignore && ev.type != EventType.Used)
            {
                return ev.control;
            }
            return Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        }

        private static bool IsShiftHeld()
        {
            Event ev = Event.current;
            if (ev != null && ev.type != EventType.Ignore && ev.type != EventType.Used)
            {
                return ev.shift;
            }
            return Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
        }

        private static bool IsAltHeld()
        {
            Event ev = Event.current;
            if (ev != null && ev.type != EventType.Ignore && ev.type != EventType.Used)
            {
                return ev.alt;
            }
            return Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
        }

        internal static void ConsumeOrderModifiers(VehiclePawn vehicle)
        {
            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            body.ToggleCollisionMode = body.ToggleFullSpeedMode = false;
        }

        internal static bool QueueHeld => SmoothVehicleMod.Settings.swapShiftAndCtrlModifiers ? IsCtrlHeld() : IsShiftHeld();

        private static void ReadActiveModifiers(VehiclePawn vehicle, out bool allowCollision, out bool fullSpeed, out bool appendQueue, out bool forceReverse)
        {
            bool swap = SmoothVehicleMod.Settings.swapShiftAndCtrlModifiers;
            bool collisionKey = swap ? IsShiftHeld() : IsCtrlHeld();
            bool fullSpeedKey = IsAltHeld();

            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            fullSpeed = fullSpeedKey || body.ToggleFullSpeedMode;
            allowCollision = collisionKey || body.ToggleCollisionMode || fullSpeed;
            forceReverse = body.ToggleReverseMode;
            appendQueue = QueueHeld;
        }

        // ==================== TURRET GIZMO RIGHT-CLICK "AIM ONLY" (仅瞄准) ====================

        private static bool CommandCooldown_GizmoOnGUI_Prefix(
            Command_Turret __instance,
            Vector2 topLeft,
            float maxWidth,
            GizmoRenderParms parms,
            ref GizmoResult __result)
        {
            if (__instance?.turret == null || __instance.vehicle == null)
            {
                return true;
            }
            // Allow right-click "Aim Only" even when out of ammo (Disabled == true) so coaxial MGs can still be aimed!
            if (!Bootstrap.CanAimEvenWithoutAmmo(__instance.turret))
            {
                return true;
            }

            Event ev = Event.current;
            if (ev != null && ev.button == 1 && (ev.type == EventType.MouseDown || ev.type == EventType.MouseUp))
            {
                Rect mainIconRect = new Rect(topLeft.x, topLeft.y, Mathf.Min(75f, maxWidth), 75f);
                if (Mouse.IsOver(mainIconRect))
                {
                    bool trigger = ev.type == EventType.MouseDown;
                    ev.Use();
                    if (trigger)
                    {
                        BeginTurretAimOnlyTargeting(__instance.vehicle, __instance.turret);
                    }
                    __result = new GizmoResult(GizmoState.Clear);
                    return false;
                }
            }
            return true;
        }

        private static bool CommandTurret_ProcessInput_Prefix(Command_Turret __instance, Event __0)
        {
            if (__0 != null && __0.button == 1 &&
                __instance?.turret != null && __instance.vehicle != null &&
                Bootstrap.CanAimEvenWithoutAmmo(__instance.turret))
            {
                BeginTurretAimOnlyTargeting(__instance.vehicle, __instance.turret);
                return false;
            }
            return true;
        }

        private static bool Command_GizmoOnGUIInt_Prefix(Command __instance, Rect butRect, GizmoRenderParms parms, ref GizmoResult __result)
        {
            if (!(__instance is Command_Turret cmd) || cmd.turret == null || cmd.vehicle == null)
            {
                return true;
            }
            if (!Bootstrap.CanAimEvenWithoutAmmo(cmd.turret))
            {
                return true;
            }

            Event ev = Event.current;
            if (ev != null && ev.button == 1 && (ev.type == EventType.MouseDown || ev.type == EventType.MouseUp))
            {
                // Restrict to the main turret icon square so right-clicking sub-gizmos (ammo/firemode) stays unaffected
                Rect mainIconRect = new Rect(butRect.x, butRect.y, Mathf.Min(butRect.width, 75f), butRect.height);
                if (Mouse.IsOver(mainIconRect))
                {
                    bool trigger = ev.type == EventType.MouseDown;
                    ev.Use();
                    if (trigger)
                    {
                        BeginTurretAimOnlyTargeting(cmd.vehicle, cmd.turret);
                    }
                    __result = new GizmoResult(GizmoState.Clear);
                    return false;
                }
            }
            return true;
        }

        private static void BeginTurretAimOnlyTargeting(VehiclePawn vehicle, VehicleTurret turret)
        {
            if (vehicle?.Map == null || turret == null) return;

            SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
            var tp = new TargetingParameters
            {
                canTargetLocations = true,
                canTargetPawns = true,
                canTargetBuildings = true,
                canTargetItems = false,
                canTargetSelf = false
            };

            Find.Targeter.BeginTargeting(
                tp,
                action: delegate (LocalTargetInfo target)
                {
                    if (!target.IsValid || vehicle.Destroyed || !vehicle.Spawned || MultiplayerOrders.HiddenHere(target.Thing)) return;
                    MultiplayerOrders.Target(turret, target, true);
                    Vector3 pt = target.HasThing && target.Thing != null ? target.Thing.DrawPos : target.CenterVector3;
                    FleckMaker.Static(pt, vehicle.Map, FleckDefOf.FeedbackGoto, 1f);
                    SoundDefOf.ColonistOrdered.PlayOneShotOnCamera();
                },
                highlightAction: delegate (LocalTargetInfo hovered)
                {
                    if (!hovered.IsValid || vehicle.Destroyed || !vehicle.Spawned || MultiplayerOrders.HiddenHere(hovered.Thing)) return;
                    Vector3 hPos = hovered.HasThing && hovered.Thing != null ? hovered.Thing.DrawPos : hovered.CenterVector3;
                    float y = Altitudes.AltitudeFor(AltitudeLayer.Blueprint) + 0.05f;
                    DrawTurretAimOverlay(turret, new Vector2(hPos.x, hPos.z), y, SimpleColor.Cyan, isHoverPreview: true);
                },
                targetValidator: _ => true,
                caster: vehicle);
        }

        private static bool CompVehicleTurrets_DevModeReloadTurret_Prefix(CompVehicleTurrets __instance, VehicleTurret turret)
        {
            if (__instance?.Vehicle == null || turret?.def == null)
            {
                return true;
            }

            VehiclePawn vehicle = __instance.Vehicle;
            int magCap = Math.Max(1, turret.def.magazineCapacity);
            if (turret.def.ammunition == null)
            {
                turret.shellCount = magCap;
                if (RefTurretReloadTicks != null) RefTurretReloadTicks(turret) = 0;
                turret.EventRegistry?[VehicleTurretEventDefOf.Reload]?.ExecuteEvents();
                return false;
            }

            ThingDef ammoDef = null;
            if (turret.loadedAmmo != null && turret.def.ammunition.Allows(turret.loadedAmmo))
            {
                ammoDef = turret.loadedAmmo;
            }
            else if (turret.savedAmmoType != null && turret.def.ammunition.Allows(turret.savedAmmoType))
            {
                ammoDef = turret.savedAmmoType;
            }
            else
            {
                ammoDef = turret.def.ammunition.AllowedThingDefs.FirstOrDefault();
            }

            if (ammoDef == null)
            {
                return true;
            }

            turret.loadedAmmo = ammoDef;
            turret.savedAmmoType = ammoDef;
            turret.shellCount = magCap;
            if (RefTurretReloadTicks != null) RefTurretReloadTicks(turret) = 0;
            turret.EventRegistry?[VehicleTurretEventDefOf.Reload]?.ExecuteEvents();

            float cargoCap = vehicle.GetStatValue(VehicleStatDefOf.CargoCapacity);
            float remainingMass = cargoCap - MassUtility.InventoryMass(vehicle);
            float itemMass = Mathf.Max(0.0001f, ammoDef.GetStatValueAbstract(StatDefOf.Mass, null));
            int magItems = Mathf.Max(1, Mathf.CeilToInt(magCap * Mathf.Max(0.01f, turret.def.chargePerAmmoCount)));
            int desiredReserve = Mathf.Clamp(magItems * 3, 1, ammoDef.stackLimit);
            int existing = vehicle.inventory?.innerContainer != null ? vehicle.inventory.innerContainer.TotalStackCountOfDef(ammoDef) : 0;
            int maxAffordable = remainingMass > 0f ? Mathf.FloorToInt(remainingMass / itemMass) : 0;
            int toAdd = Mathf.Min(Mathf.Max(0, desiredReserve - existing), maxAffordable);
            if (toAdd > 0)
            {
                Thing reserveThing = ThingMaker.MakeThing(ammoDef, null);
                reserveThing.stackCount = toAdd;
                vehicle.AddOrTransfer(reserveThing);
            }

            if (turret.def.reloadSound != null && vehicle.Map != null)
            {
                turret.def.reloadSound.PlayOneShot(new TargetInfo(vehicle.Position, vehicle.Map));
            }

            return false;
        }
    }
}
