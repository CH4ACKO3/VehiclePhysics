using UnityEngine;
using Verse;
using static CH4AcKO3.VehicleTurretStabilizer.SmoothVehicleSettings;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    // Multiplayer copies the host's ModSettings file. Keep visual preferences outside that file.
    internal sealed class MultiplayerPreferences : ModSettings
    {
        private const string Identifier = "CH4AcKO3.VehiclePhysics";
        private const string Handle = "LocalDriving";
        internal bool prediction = true;
        internal int leadTicks = DrivePreview.MaxLead;
        internal static MultiplayerPreferences Current { get; private set; }

        internal static void Load() =>
            Current = LoadedModManager.ReadModSettings<MultiplayerPreferences>(Identifier, Handle);

        public override void ExposeData()
        {
            Scribe_Values.Look(ref prediction, "prediction", true);
            Scribe_Values.Look(ref leadTicks, "leadTicks", DrivePreview.MaxLead);
            leadTicks = Mathf.Clamp(leadTicks, 1, DrivePreview.MaxLead);
        }

        internal static void Save()
        {
            if (Current != null) LoadedModManager.WriteModSettings(Identifier, Handle, Current);
        }
    }

    public partial class SmoothVehicleMod
    {
        private static void DrawMultiplayerTab(Listing_Standard listing, bool inSession)
        {
            var prefs = MultiplayerPreferences.Current;
            DrawSectionHeader(listing, "VehiclePhysics_LocalDriving".TranslateSimple());
            listing.CheckboxLabeled("VehiclePhysics_Prediction".TranslateSimple(), ref prefs.prediction);
            listing.Label("VehiclePhysics_PredictionHint".TranslateSimple());
            if (prefs.prediction)
            {
                listing.Label(string.Format("VehiclePhysics_LeadLimit".TranslateSimple(), prefs.leadTicks));
                prefs.leadTicks = Mathf.RoundToInt(listing.Slider(prefs.leadTicks, 1, DrivePreview.MaxLead));
            }
            else DrivePreview.ResetPose();

            listing.Gap(12f);
            DrawSectionHeader(listing, "VehiclePhysics_ConnectionLoss".TranslateSimple());
            listing.Label("VehiclePhysics_SessionSettings".TranslateSimple());
            listing.Gap(6f);
            TimeoutRow(listing, "VehiclePhysics_BrakeAfter", ref Settings.brakeAfterTicks, MinBrakeTicks, MaxBrakeTicks, inSession);
            TimeoutRow(listing, "VehiclePhysics_ReleaseAfter", ref Settings.releaseAfterTicks, MinReleaseTicks, MaxReleaseTicks, inSession);

            listing.Gap(12f);
            if (listing.ButtonText((inSession ? "VehiclePhysics_LocalReset" : "VehiclePhysics_MultiplayerReset").TranslateSimple()))
            {
                prefs.prediction = true;
                prefs.leadTicks = DrivePreview.MaxLead;
                if (!inSession)
                {
                    Settings.brakeAfterTicks = DefaultBrakeTicks;
                    Settings.releaseAfterTicks = DefaultReleaseTicks;
                }
            }
        }

        private static void TimeoutRow(Listing_Standard listing, string key, ref int ticks, int min, int max, bool locked)
        {
            listing.Label(string.Format(key.TranslateSimple(), ticks, (ticks / 60f).ToString("0.0")));
            if (!locked) ticks = 6 * Mathf.RoundToInt(listing.Slider(ticks / 6f, min / 6f, max / 6f));
        }
    }
}
