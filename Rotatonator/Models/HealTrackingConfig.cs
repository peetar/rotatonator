using System;
using System.Collections.Generic;

namespace Rotatonator
{
    /// <summary>
    /// Settings for patch heal / HoT tracking. Shared settings plus per-character macro choices.
    /// </summary>
    public class HealTrackingSettings
    {
        /// <summary>Show the compact heal strip on the overlay.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>Say "patch" when a patch heal on the tank is detected.</summary>
        public bool AnnouncePatch { get; set; } = false;

        /// <summary>Say "HoT fade" 3 seconds before the tank's HoT ends (not for a HoT that was overwritten).</summary>
        public bool AnnounceHotFade { get; set; } = false;

        /// <summary>Per-character macro choices, keyed by character name.</summary>
        public Dictionary<string, HealerProfile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Per-character inputs used to build the patch heal and HoT macro lines.</summary>
    public class HealerProfile
    {
        /// <summary>Channel to send on: "rs" (raid say), "say", "3" (channel 3), etc.</summary>
        public string Channel { get; set; } = "rs";

        // Patch heal
        public string PatchSpellKey { get; set; } = "light";
        public int HasteFocusPct { get; set; } = 0;   // 0, 20 or 30
        public bool HasBofa { get; set; } = false;    // Blessing of Reverence

        // Heal over time
        public string HotKey { get; set; } = "elixir"; // "elixir" or "q"
        public bool HotMaxAa { get; set; } = false;    // +2 ticks
        public bool HotFocus { get; set; } = false;    // Ambivalence / Chrono focus, +1 tick
    }
}
