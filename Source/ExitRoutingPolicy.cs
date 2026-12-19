namespace CH4AcKO3.VehicleTurretStabilizer
{
    /// <summary>
    /// Pure decision helper (no game types) for when physics must hand a Goto order back to Vehicle Framework.
    /// Map-exit destinations (caravan formation exit spots, NPC leaving, exit-grid cells) are padded inward by VF
    /// by roughly the hull size, and VF only leaves the map once the hull touches the map edge. The physics
    /// planner clamps targets to the map interior and cannot plan a hull-sized route there, so it would
    /// replan and wait forever.
    /// </summary>
    internal static class ExitRoutingPolicy
    {
        public static bool ShouldDefer(int cellX, int cellZ, int mapSizeX, int mapSizeZ, float hullHalfExtent, bool exitMapOnArrival)
        {
            if (exitMapOnArrival) return true;
            float margin = hullHalfExtent + 2f;
            if (margin < 1.5f) margin = 1.5f;
            return cellX <= margin || cellZ <= margin ||
                   mapSizeX - 1 - cellX <= margin || mapSizeZ - 1 - cellZ <= margin;
        }
    }
}
