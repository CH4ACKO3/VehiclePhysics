using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public sealed class SpeedZones(Map map) : MapComponent(map)
    {
        private Dictionary<int, int> limits = new();
        private CellBoolDrawer overlay;
        private readonly Dictionary<Faction, (int tick, bool active)> threats = new();

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref limits, "speedZones", LookMode.Value, LookMode.Value);
            limits ??= new();
            if (Scribe.mode == LoadSaveMode.LoadingVars) InvalidateOverlay();
        }

        internal void InvalidateOverlay() => overlay?.SetDirty();
#if !NETFRAMEWORK
        internal bool PendingSync;
#endif

        private bool Suspended(Faction faction, bool driving)
        {
            if (!SmoothVehicleMod.Settings.ignoreSpeedZonesDuringThreat) return false;
            int tick = Find.TickManager.TicksGame;
            if (threats.TryGetValue(faction, out var last) && last.tick == tick) return last.active;
            bool active = GenHostility.AnyHostileActiveThreatTo(map, faction);
            // A local UI query must not seed a lockstep simulation's cache.
            if (driving && !MultiplayerOrders.Interface) threats[faction] = (tick, active);
            return active;
        }

        internal static float Limit(VehiclePawn vehicle, VehiclePhysicsBody body, Vector2 position) =>
            DrivingLimit(vehicle, body, position, default, 0f, 0f, 1f);

        internal static float DrivingLimit(VehiclePawn vehicle, VehiclePhysicsBody body, Vector2 position,
            Vector2 forward, float topSpeed, float braking, float unrestricted)
        {
            if (vehicle.Faction?.IsPlayer != true) return unrestricted;
            if (body is { RemoteLimit: > 0f }) return body.RemoteLimit;
            float limit = body?.SpeedLimit ?? SmoothVehicleMod.Settings.defaultSpeed;
            if (limit >= 1f) limit = unrestricted;
            if (limit <= 0.2f) return limit;
            var map = vehicle.Map;
            var zones = body?.Zones;
            if (zones == null || zones.map != map)
            {
                zones = map?.GetComponent<SpeedZones>();
                if (body != null) body.Zones = zones;
            }
            if (zones == null || zones.limits.Count == 0) return limit;
            var cell = new IntVec3(Mathf.FloorToInt(position.x), 0, Mathf.FloorToInt(position.y));
            int percent = zones.At(cell);
            float cap = percent == 0 ? limit : Mathf.Min(limit, percent / 100f);
            if (topSpeed > 0f && braking > 0f && cap > 0.2f)
                cap = zones.Approach(position, cell, forward, body.ForwardSpeed, topSpeed, braking, cap);
            return cap < limit && zones.Suspended(vehicle.Faction, topSpeed > 0f) ? limit : cap;
        }

        // Walk grid crossings in travel order. Only look as far as braking to the lowest posted speed.
        private float Approach(Vector2 pos, IntVec3 cell, Vector2 direction, float speed, float top, float brake, float cap)
        {
            if (speed < 0f) direction = -direction;
            float v = Mathf.Abs(speed);
            float min = top * 0.2f;
            if (v < min * 0.9f) return cap;
            float margin = v / 30f;
            float range = Mathf.Min(32f, (v * v - min * min) / (2f * brake) + margin * 2f);
            int dx = direction.x < 0 ? -1 : 1, dz = direction.y < 0 ? -1 : 1;
            float stepX = 1f / Mathf.Abs(direction.x);
            float stepZ = 1f / Mathf.Abs(direction.y);
            float x = direction.x == 0f ? float.PositiveInfinity : (dx > 0 ? cell.x + 1 - pos.x : pos.x - cell.x) * stepX;
            float z = direction.y == 0f ? float.PositiveInfinity : (dz > 0 ? cell.z + 1 - pos.y : pos.y - cell.z) * stepZ;
            float maxSq = cap * top * (cap * top);
            float best = maxSq;
            while (x <= range || z <= range)
            {
                float distance = Mathf.Min(x, z);
                if (x == distance) { cell.x += dx; x += stepX; }
                if (z == distance) { cell.z += dz; z += stepZ; }
                int posted = At(cell);
                if (posted == 0 || posted >= cap * 100f) continue;
                float target = top * (posted / 100f);
                best = Mathf.Min(best, target * target + 2f * brake * Mathf.Max(0f, distance - margin));
                if (posted == 20) break;
            }
            return best < maxSq ? Mathf.Sqrt(best) / top : cap;
        }

        internal int At(IntVec3 cell) =>
            cell.InBounds(map) && limits.TryGetValue(map.cellIndices.CellToIndex(cell), out int value) ? value : 0;

        internal void Paint(IntVec3 cell, int percent)
        {
            int index = map.cellIndices.CellToIndex(cell);
            if (percent == 0) limits.Remove(index);
            else limits[index] = percent;
            overlay?.SetDirty();
#if !NETFRAMEWORK
            PendingSync = true;
#endif
        }

        internal static Color Tint(int percent) => percent <= 0 ? Color.white : Color.HSVToRGB((percent - 20) / 160f, 0.8f, 1f);

        internal void Draw()
        {
            if (limits.Count == 0) return;
            overlay ??= new CellBoolDrawer(i => limits.ContainsKey(i), () => Color.white, i => Tint(limits[i]), map.Size.x, map.Size.z, 0.5f);
            overlay.MarkForDraw();
            overlay.CellBoolDrawerUpdate();
        }
    }

    // Multiplayer replays designations by type, without the local menu selection.
    public class Designator_SpeedZone : Designator_Cells
    {
        private sealed class Slowest() : Designator_SpeedZone(20);
        private sealed class Slow() : Designator_SpeedZone(40);
        private sealed class Medium() : Designator_SpeedZone(60);
        private sealed class Fast() : Designator_SpeedZone(80);
        private sealed class Full() : Designator_SpeedZone(100);
        private sealed class Erase() : Designator_SpeedZone(0);

        private readonly int percent;
        public override DrawStyleCategoryDef DrawStyleCategory => DrawStyleCategoryDefOf.Areas;
        public override bool DragDrawMeasurements => true;
        public override Color IconDrawColor => SpeedZones.Tint(percent);

        public Designator_SpeedZone() : this(-1) { }

        private Designator_SpeedZone(int percent)
        {
            this.percent = percent;
            defaultLabel = "VehiclePhysics_SpeedZone".TranslateSimple();
            defaultDesc = "VehiclePhysics_SpeedZoneHint".TranslateSimple();
            icon = ContentFinder<Texture2D>.Get("UI/VehiclePhysics/FullSpeed");
            soundDragSustain = SoundDefOf.Designate_DragStandard;
            soundDragChanged = SoundDefOf.Designate_DragStandard_Changed;
            soundSucceeded = SoundDefOf.Designate_PlanAdd;
        }

        private string SpeedLabel => percent == 0 ? "VehiclePhysics_ClearSpeedZone".TranslateSimple() : percent + "%";

        public override void ProcessInput(Event ev)
        {
            if (!CheckCanInteract()) return;
            var options = new List<FloatMenuOption>();
            foreach (var tool in new Designator_SpeedZone[] { new Slowest(), new Slow(), new Medium(), new Fast(), new Full(), new Erase() })
                options.Add(new FloatMenuOption(tool.SpeedLabel, () => Find.DesignatorManager.Select(tool), (Texture2D)icon, tool.IconDrawColor));
            Find.WindowStack.Add(new FloatMenu(options));
        }

        public override AcceptanceReport CanDesignateCell(IntVec3 c) =>
            percent >= 0 && c.InBounds(Map) && Map.GetComponent<SpeedZones>().At(c) != percent;

        public override void DesignateSingleCell(IntVec3 c)
        {
            if (CanDesignateCell(c).Accepted) Map.GetComponent<SpeedZones>().Paint(c, percent);
        }

        public override void SelectedUpdate() => Map.GetComponent<SpeedZones>().Draw();

        public override void DrawMouseAttachments()
        {
            int current = Map.GetComponent<SpeedZones>().At(UI.MouseCell());
            GenUI.DrawMouseAttachment(icon, current > 0 ? current + "% → " + SpeedLabel : SpeedLabel);
        }
    }
}
