using System;
using System.Collections.Generic;

namespace Rotatonator
{
    public class RotationConfig
    {
        public List<string> Healers { get; set; } = new();
        public string PlayerName { get; set; } = "";
        public string ChainPrefix { get; set; } = "D&D";
        public TimeSpan ChainInterval { get; set; } = TimeSpan.FromSeconds(6);
        public bool EnableVisualAlerts { get; set; } = true;
        /// <summary>When true, the overlay never blinks: no "you're next" flashing and no flashing interrupted cast bars.</summary>
        public bool DisableBlinking { get; set; } = false;
        /// <summary>Reserve room for this many heal bars (0-8) so the overlay height stays fixed. 0 = grow/shrink with active heals.</summary>
        public int MinHealBars { get; set; } = 0;
        public bool EnableAudioBeep { get; set; } = false;
        public bool EnableAutoCast { get; set; } = false;
        public string CastHotkey { get; set; } = "1";
        public AudioAlertConfig AudioAlerts { get; set; } = new AudioAlertConfig();
        public bool EnableDDRMode { get; set; } = false;
        public bool EnableDDRSillyMode { get; set; } = false;
    }
}
