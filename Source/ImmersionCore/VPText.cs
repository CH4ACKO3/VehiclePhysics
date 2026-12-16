using System;
using Verse;

namespace CH4AcKO3.ImmersionCore
{
    internal static class VPText
    {
        // Backends register before language loading. Resolve their labels only when drawn.
        internal static string Resolve(string value)
        {
            if (value == null || !value.StartsWith("VehiclePhysics_", StringComparison.Ordinal))
                return value;

            int separator = value.IndexOf('|');
            if (separator < 0)
                return value.TranslateSimple();

            return string.Format(value.Substring(0, separator).TranslateSimple(), Resolve(value.Substring(separator + 1)));
        }
    }
}
