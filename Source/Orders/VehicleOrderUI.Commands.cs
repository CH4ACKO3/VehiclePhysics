using System.Collections.Generic;
using System.Linq;
using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static partial class VehicleOrderUI
    {
        // ==================== GIZMO TOGGLES & FLOAT MENU ====================

        private sealed class SpeedLimitGizmo(VehiclePawn vehicle, VehiclePhysicsBody body) : Gizmo_Slider
        {
            protected override string Title => "VehiclePhysics_SpeedLimit".TranslateSimple();
            protected override string GetTooltip() => "VehiclePhysics_SpeedLimitHint".TranslateSimple();
            protected override bool IsDraggable => !Disabled;
            protected override FloatRange DragRange => new FloatRange(0.1f, 1f);
            private bool released;
            protected override void DrawHeader(Rect headerRect, ref bool mouseOverElement)
            {
                if (!Disabled && body.SpeedOverride > 0f)
                {
                    var reset = new Rect(headerRect.xMax - 20f, headerRect.y, 20f, 20f);
                    headerRect.xMax = reset.xMin - 2f;
                    mouseOverElement = Mouse.IsOver(reset);
                    TooltipHandler.TipRegion(reset, "VehiclePhysics_ResetSpeed".TranslateSimple());
                    if (Widgets.ButtonImage(reset, TexButton.CurveResetTex)) MultiplayerOrders.Speed(vehicle, 0f);
                }
                base.DrawHeader(headerRect, ref mouseOverElement);
            }

            protected override float ValuePercent => body.DraggingSpeedLimit ? body.SpeedPreview : body.SpeedLimit;
            protected override bool DraggingBar
            {
                get => body.DraggingSpeedLimit;
                set
                {
                    released = body.DraggingSpeedLimit && !value;
                    body.DraggingSpeedLimit = value;
                }
            }

            // Gizmo_Slider writes Target on every GUI pass, even without user input.
            protected override float Target
            {
                get => ValuePercent;
                set
                {
                    if (DraggingBar) body.SpeedPreview = value;
                    if (!released && (!DraggingBar || MultiplayerOrders.Networked)) return;
                    if (value != body.SpeedOverride) MultiplayerOrders.Speed(vehicle, value);
                }
            }
        }

        private static void VehiclePawn_GetGizmos_Postfix(VehiclePawn __instance, ref IEnumerable<Gizmo> __result)
        {
            if (!VehiclePhysicsEngine.Enabled ||
                __instance == null ||
                !__instance.Spawned ||
                __instance.Faction != Faction.OfPlayer)
            {
                return;
            }

            bool addMoveGizmos = __instance.Drafted && __instance.CanMoveFinal && VehiclePhysicsEngine.SupportsPhysics(__instance);
            bool addDisembarkGizmos = !VehicleHeadingEngine.IsFlying(__instance) && __instance.AllPawnsAboard.Count > 0;
            if (!addMoveGizmos && !addDisembarkGizmos && !HasQueue(__instance))
            {
                return;
            }

            __result = AppendDraftedGizmos(__instance, __result, addMoveGizmos, addDisembarkGizmos);
        }

        private static bool HasQueue(VehiclePawn vehicle) =>
            MultiplayerOrders.Replica
                ? VehiclePhysicsEngine.TryGetBody(vehicle, out var body) && body.RemoteQueue
                : VehicleAreaDestruction.HasAnyQueuedTargets(vehicle);

        private static IEnumerable<Gizmo> AppendDraftedGizmos(
            VehiclePawn vehicle,
            IEnumerable<Gizmo> original,
            bool addMoveGizmos,
            bool addDisembarkGizmos)
        {
            string disembarkAllLabel = "VF_DisembarkAllPawns".Translate();
            bool hasExistingDisembark = false;
            foreach (Gizmo g in original)
            {
                if (addDisembarkGizmos && g is Command_Action cmd && (cmd.action == vehicle.DisembarkAll || cmd.defaultLabel == disembarkAllLabel))
                {
                    hasExistingDisembark = true;
                    cmd.action = CrewDraftState.WrapManualAction(vehicle, -1, cmd.action);
                }
                else if (addDisembarkGizmos && g is Command_ActionPawnDrawer single && single.pawn is Pawn passenger &&
                    single.defaultLabel == "VF_DisembarkSinglePawn".Translate(passenger.LabelShort))
                {
                    single.action = CrewDraftState.WrapManualAction(vehicle, passenger.thingIDNumber, single.action);
                }
                yield return g;
            }

            if (vehicle.Drafted && addDisembarkGizmos && !hasExistingDisembark)
            {
                bool exitBlocked = !VehicleEntityCollision.CanSafelyDisembarkNow(vehicle);
                string noExitReason = exitBlocked ? "VF_DisembarkNoExit".Translate().ToString() : null;

                var unloadAll = new Command_Action
                {
                    defaultLabel = disembarkAllLabel,
                    icon = VehicleTex.UnloadAll,
                    action = CrewDraftState.ManualAction(vehicle, -1),
                    hotKey = KeyBindingDefOf.Misc2
                };
                if (exitBlocked)
                {
                    unloadAll.Disable(noExitReason);
                }
                yield return unloadAll;

                if (vehicle.handlers != null)
                {
                    foreach (VehicleRoleHandler handler in vehicle.handlers)
                    {
                        var inner = handler?.thingOwner?.InnerListForReading;
                        if (inner == null) continue;
                        for (int i = 0; i < inner.Count; i++)
                        {
                            Pawn currentPawn = inner[i];
                            if (currentPawn == null) continue;
                            var singleCmd = new Command_ActionPawnDrawer
                            {
                                defaultLabel = "VF_DisembarkSinglePawn".Translate(currentPawn.LabelShort),
                                groupable = false,
                                pawn = currentPawn,
                                action = CrewDraftState.ManualAction(vehicle, currentPawn.thingIDNumber)
                            };
                            if (exitBlocked)
                            {
                                singleCmd.Disable(noExitReason);
                            }
                            yield return singleCmd;
                        }
                    }
                }
            }

            if (!addMoveGizmos)
            {
                if (HasQueue(vehicle)) yield return ClearQueueCommand(vehicle);
                yield break;
            }

            VehiclePhysicsBody body = VehiclePhysicsEngine.GetBody(vehicle);
            bool swap = SmoothVehicleMod.Settings.swapShiftAndCtrlModifiers;
            string colKey = swap ? "Shift" : "Ctrl";
            string qKey = swap ? "Ctrl" : "Shift";

            string occupied = MultiplayerOrders.OccupiedReason(vehicle);
            var speed = new SpeedLimitGizmo(vehicle, body);
            if (occupied != null) speed.Disable(occupied);
            yield return speed;
            if (Find.Selector.SingleSelectedThing == vehicle && !DrivingCompatibility.PerspectiveActive && !DirectDriving.Deployed(vehicle))
            {
                var drive = new Command_Toggle
                {
                    defaultLabel = "VehiclePhysics_DirectDriving".TranslateSimple(),
                    defaultDesc = string.Format("VehiclePhysics_DirectDrivingHint".TranslateSimple(),
                        DrivingKeys.VP_Forward.MainKeyLabel, DrivingKeys.VP_Reverse.MainKeyLabel,
                        DrivingKeys.VP_Left.MainKeyLabel, DrivingKeys.VP_Right.MainKeyLabel,
                        DrivingKeys.VP_Brake.MainKeyLabel, DrivingKeys.VP_Exit.MainKeyLabel),
                    icon = vehicle.def.uiIcon,
                    isActive = () => DirectDriving.IsLocalDriver(vehicle),
                    toggleAction = MultiplayerOrders.LocalAction(() => DirectDriving.Toggle(vehicle))
                };
                if (occupied != null) drive.Disable(occupied);
                yield return drive;
            }

            yield return new Command_Toggle
            {
                defaultLabel = "VehiclePhysics_Collision".TranslateSimple(),
                defaultDesc = string.Format("VehiclePhysics_CollisionHint".TranslateSimple(), colKey, qKey),
                icon = Icons.Collision,
                isActive = () => body.ToggleCollisionMode,
                toggleAction = MultiplayerOrders.LocalAction(() => body.ToggleCollisionMode = !body.ToggleCollisionMode)
            };

            yield return new Command_Toggle
            {
                defaultLabel = "VehiclePhysics_Full".TranslateSimple(),
                defaultDesc = "VehiclePhysics_FullHint".TranslateSimple(),
                icon = Icons.FullSpeed,
                isActive = () => body.ToggleFullSpeedMode,
                toggleAction = MultiplayerOrders.LocalAction(() => body.ToggleFullSpeedMode = !body.ToggleFullSpeedMode)
            };

            yield return new Command_Toggle
            {
                defaultLabel = "VehiclePhysics_Reverse".TranslateSimple(),
                defaultDesc = "VehiclePhysics_ReverseHint".TranslateSimple(),
                icon = Icons.Reverse,
                isActive = () => body.ToggleReverseMode,
                toggleAction = MultiplayerOrders.LocalAction(() => body.ToggleReverseMode = !body.ToggleReverseMode)
            };
            if (HasQueue(vehicle)) yield return ClearQueueCommand(vehicle);
        }

        private static Command_Action ClearQueueCommand(VehiclePawn vehicle) =>
            new Command_Action
            {
                defaultLabel = "VehiclePhysics_ClearQueue".TranslateSimple(),
                defaultDesc = "VehiclePhysics_ClearHint".TranslateSimple(),
                icon = Icons.ClearQueue,
                action = MultiplayerOrders.LocalAction(() =>
                {
                    MultiplayerOrders.Halt(vehicle, -1);
                    SoundDefOf.CancelMode.PlayOneShotOnCamera();
                })
            };

        /// <summary>
        /// O(1) instant replacement for VF's FloatMenuOptionProvider_OrderVehicle.GetSingleOption on vehicles managed
        /// by our physics engine. Eliminates per-OnGUI-frame ChunkSearch BFS and thousands of "Tried to queue null region"
        /// stack-trace log spikes when clicking unreachable areas, and properly respects Collision Mode!
        /// </summary>
        private static bool OrderVehicle_GetSingleOption_Prefix(FloatMenuContext context, ref FloatMenuOption __result)
        {
            if (!VehiclePhysicsEngine.Enabled || context == null)
            {
                return true;
            }
            if (context.IsMultiselect)
            {
                List<VehiclePawn> rawSelected = new List<VehiclePawn>();
                if (context.ValidSelectedPawns != null)
                {
                    foreach (Pawn p in context.ValidSelectedPawns)
                    {
                        if (p is VehiclePawn vp && vp.Spawned && vp.Drafted && vp.CanMoveFinal)
                        {
                            rawSelected.Add(vp);
                        }
                    }
                }
                if (rawSelected.Count == 0)
                {
                    return true;
                }
                for (int i = 0; i < rawSelected.Count; i++)
                {
                    if (!VehiclePhysicsEngine.SupportsPhysics(rawSelected[i]) || rawSelected[i].Map != context.map)
                    {
                        return true;
                    }
                }

                Map mMap = rawSelected[0].Map;
                IntVec3 mCell = context.ClickedCell;
                List<VehiclePawn> readyVehicles = new List<VehiclePawn>(rawSelected.Count);
                for (int i = 0; i < rawSelected.Count; i++)
                {
                    VehiclePawn vp = rawSelected[i];
                    bool canMove = true;
                    List<ThingComp> vComps = vp.AllComps;
                    if (vComps != null)
                    {
                        for (int ci = 0; ci < vComps.Count; ci++)
                        {
                            if (vComps[ci] is VehicleComp vComp && !vComp.CanMove(context).Accepted)
                            {
                                canMove = false;
                                break;
                            }
                        }
                    }
                    // VF's multi-select action captures a scratch list that is cleared before confirmation.
                    if (canMove && (!VehicleMapBridge.CrossesFloor(vp, mCell) ||
                        FloatMenuOptionProvider_OrderVehicle.VehicleCanGoto(vp, mCell).Accepted))
                    {
                        readyVehicles.Add(vp);
                    }
                }
                if (readyVehicles.Count == 0)
                {
                    __result = null;
                    return false;
                }

                if (mMap == null || !mCell.InBounds(mMap))
                {
                    __result = new FloatMenuOption("VF_CannotMoveToCell".Translate(readyVehicles[0].LabelCap), null);
                    return false;
                }
                TerrainDef mTerrain = mMap.terrainGrid.TerrainAt(mCell);
                if (mTerrain != null && mTerrain.passability == Traversability.Impassable)
                {
                    __result = new FloatMenuOption("VF_CannotMoveToCell".Translate(readyVehicles[0].LabelCap), null);
                    return false;
                }

                ReadActiveModifiers(readyVehicles[0], out bool mCol, out bool mFull, out bool mQueue, out _);
                string mLabel = "GoHere".Translate();
                if (mCol && mFull) mLabel += " " + "VehiclePhysics_BothSuffix".TranslateSimple();
                else if (mCol) mLabel += " " + "VehiclePhysics_ColSuffix".TranslateSimple();
                else if (mFull) mLabel += " " + "VehiclePhysics_SpeedSuffix".TranslateSimple();
                if (mQueue) mLabel += " " + "VehiclePhysics_QueueSuffix".TranslateSimple();

                List<VehiclePawn> capturedList = new List<VehiclePawn>(readyVehicles);
                __result = new FloatMenuOption(
                    mLabel,
                    MultiplayerOrders.LocalAction(() => StartLocalOrientation(() => VehicleOrientationController.StartOrienting(capturedList, mCell, mCell))),
                    MenuOptionPriority.GoHere)
                {
                    isGoto = true,
                    autoTakeable = true,
                    autoTakeablePriority = 10f
                };
                return false;
            }
            if (context.FirstSelectedPawn is not VehiclePawn vehicle ||
                !vehicle.Spawned ||
                !vehicle.Drafted ||
                !vehicle.CanMoveFinal ||
                vehicle.Map != context.map ||
                !VehiclePhysicsEngine.CanDriveTo(vehicle, context.ClickedCell))
            {
                return true;
            }

            Map map = vehicle.Map;
            IntVec3 cell = context.ClickedCell;
            if (map != null && cell.InBounds(map) && map.exitMapGrid != null && map.exitMapGrid.IsExitCell(cell))
            {
                return true;
            }

            // Preserve VF's VehicleComp.CanMove() check (e.g., out of fuel, immobilized engine)
            List<ThingComp> comps = vehicle.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] is VehicleComp vComp)
                    {
                        AcceptanceReport report = vComp.CanMove(context);
                        if (!report.Accepted)
                        {
                            if (!report.Reason.NullOrEmpty())
                            {
                                Messages.Message(report.Reason, MessageTypeDefOf.RejectInput, false);
                            }
                            __result = null;
                            return false;
                        }
                    }
                }
            }

            ReadActiveModifiers(vehicle, out bool allowCollision, out bool fullSpeed, out bool appendQueue, out bool forceReverse);

            // Only reject out-of-bounds or impassable deep water at menu stage; buildings/walls/rocks ALWAYS enter
            // click+drag orientation directly (avoid-mode preview turns red; holding Ctrl / Collision Mode turns orange-valid!)
            if (map == null || !cell.InBounds(map))
            {
                __result = new FloatMenuOption("VF_CannotMoveToCell".Translate(vehicle.LabelCap), null);
                return false;
            }
            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            if (terrain != null && terrain.passability == Traversability.Impassable)
            {
                __result = new FloatMenuOption("VF_CannotMoveToCell".Translate(vehicle.LabelCap), null);
                return false;
            }

            string label = "GoHere".Translate();
            if (allowCollision && fullSpeed) label += " " + "VehiclePhysics_BothSuffix".TranslateSimple();
            else if (allowCollision) label += " " + "VehiclePhysics_ColSuffix".TranslateSimple();
            else if (fullSpeed) label += " " + "VehiclePhysics_SpeedSuffix".TranslateSimple();
            if (appendQueue) label += " " + "VehiclePhysics_QueueSuffix".TranslateSimple();

            // Set isGoto + autoTakeable + StartOrienting identically to VF so right-click anywhere (ground, buildings,
            // walls, pawns) immediately enters smooth continuous click+drag orientation with zero popup menus!
            __result = new FloatMenuOption(
                label,
                MultiplayerOrders.LocalAction(() => StartLocalOrientation(() => VehicleOrientationController.StartOrienting(vehicle, cell, cell))),
                MenuOptionPriority.GoHere)
            {
                isGoto = true,
                autoTakeable = true,
                autoTakeablePriority = 10f
            };
            return false;
        }

        private static bool OrderVehicle_VehicleCanGoto_Prefix(VehiclePawn vehicle, IntVec3 gotoLoc, ref AcceptanceReport __result)
        {
            if (!VehiclePhysicsEngine.Enabled ||
                vehicle == null ||
                !vehicle.Spawned ||
                !VehiclePhysicsEngine.CanDriveTo(vehicle, gotoLoc))
            {
                return true;
            }

            ReadActiveModifiers(vehicle, out bool allowCollision, out _, out _, out _);
            if (!CanPhysicsVehicleTargetCell(vehicle.Map, gotoLoc, allowCollision))
            {
                __result = "CannotGoNoPath".Translate();
                return false;
            }

            __result = true;
            return false;
        }

        private static bool CanPhysicsVehicleTargetCell(Map map, IntVec3 cell, bool allowCollision)
        {
            if (map == null || !cell.InBounds(map))
            {
                return false;
            }

            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            if (terrain != null && terrain.passability == Traversability.Impassable)
            {
                return false;
            }

            Building edifice = cell.GetEdifice(map);
            if (edifice != null && edifice.def.passability == Traversability.Impassable)
            {
                return allowCollision && edifice.def.destroyable && edifice.def.useHitPoints;
            }

            return true;
        }

        private static bool ChunkSearch_QueueNewOpenRegion_Prefix(object region)
        {
            return region != null;
        }

        private static bool BeautyDrawer_ShouldShow_Prefix(ref bool __result)
        {
            if (!VehiclePhysicsEngine.Enabled || !IsAltHeld())
            {
                return true;
            }
            if (freePoseActive || multiPoseActive || IsControllingDraftedVehicle())
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static bool IsControllingDraftedVehicle()
        {
            Selector sel = Find.Selector;
            if (sel == null) return false;
            var list = sel.SelectedObjectsListForReading;
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is VehiclePawn vp && vp.Spawned && vp.Drafted && VehiclePhysicsEngine.SupportsPhysics(vp))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Suppresses extraneous FloatMenuOptionProviders when drafted physics-managed vehicle(s) right-click
        /// onto a building, wall, cover, or pawn, so right-clicking ANYWHERE enters click+drag orientation immediately
        /// instead of popping up a context menu. Undrafted vehicles and map-exit clicks retain all native menus.
        /// </summary>
        private static bool FloatMenuProvider_GetOptions_Prefix(
            FloatMenuOptionProvider __instance,
            FloatMenuContext context,
            ref IEnumerable<FloatMenuOption> __result)
        {
            if (!VehiclePhysicsEngine.Enabled ||
                __instance is FloatMenuOptionProvider_OrderVehicle ||
                context == null)
            {
                return true;
            }
            Map map = null;
            if (context.IsMultiselect)
            {
                int count = 0;
                if (context.ValidSelectedPawns != null)
                {
                    foreach (Pawn p in context.ValidSelectedPawns)
                    {
                        if (p is not VehiclePawn vp ||
                            !vp.Spawned ||
                            !vp.Drafted ||
                            !vp.CanMoveFinal ||
                            !VehiclePhysicsEngine.SupportsPhysics(vp))
                        {
                            return true;
                        }
                        if (map == null) map = vp.Map;
                        count++;
                    }
                }
                if (count == 0)
                {
                    return true;
                }
            }
            else
            {
                if (!(context.FirstSelectedPawn is VehiclePawn vehicle) ||
                    !vehicle.Spawned ||
                    !vehicle.Drafted ||
                    !vehicle.CanMoveFinal ||
                    !VehiclePhysicsEngine.SupportsPhysics(vehicle))
                {
                    return true;
                }
                map = vehicle.Map;
            }

            IntVec3 cell = context.ClickedCell;
            if (map != context.map || (map != null && cell.InBounds(map) && map.exitMapGrid != null && map.exitMapGrid.IsExitCell(cell)))
            {
                return true;
            }

            __result = Enumerable.Empty<FloatMenuOption>();
            return false;
        }
    }
}
