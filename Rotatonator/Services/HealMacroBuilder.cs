using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Rotatonator
{
    public record PatchSpell(string Key, string Display, string Label, double BaseCastSec, bool Hasteable);
    public record HotSpell(string Key, string Display, string Label);

    /// <summary>
    /// Builds and parses heal tracking messages. Like CH macros, they work in any channel
    /// (say, raid say, custom channel) because the parser looks for the chain prefix plus a token.
    ///
    /// Wire format (message text, after the channel command):
    ///   Patch: &lt;prefix&gt; patch:&lt;castSec&gt; %t [| label]     e.g. "D&amp;D patch:2.25 %t | Supernal Light"
    ///   HoT:   &lt;prefix&gt; elixir:&lt;ticks&gt; %t [| label]      e.g. "D&amp;D elixir:7 %t | Supernal Elixir"
    ///          &lt;prefix&gt; q:&lt;ticks&gt; %t [| label]           e.g. "D&amp;D q:6 %t | Quiescence"
    /// The macro fires when the cast starts. Patch lands at log time + castSec.
    /// HoT duration = ticks * 6s from log time.
    ///
    /// WEB PARITY: rotatonator-web must accept the same tokens with the same tolerant prefix matching.
    /// </summary>
    public static class HealMacroBuilder
    {
        public const int BaseHotTicks = 4;
        public const double MaxHastePct = 40;
        public const double BofaHastePct = 10; // 30% focus + BoFA = 40% cap

        public static readonly IReadOnlyList<PatchSpell> PatchSpells = new[]
        {
            new PatchSpell("light",  "Supernal Light (Cleric) - 3.75s",   "Supernal Light",  3.75, true),
            new PatchSpell("infusion","Infusion (Druid) - 3.75s",         "Infusion",        3.75, true),
            new PatchSpell("tnarg",  "Tnarg's Mending (Shaman) - 3.75s",  "Tnarg's Mending", 3.75, true),
            new PatchSpell("remedy", "Remedy (Cleric) - 1.8s, no haste",  "Remedy",          1.8,  false),
            new PatchSpell("nife",   "Light of Nife (Paladin) - 1.0s",    "Light of Nife",   1.0,  false),
        };

        public static readonly IReadOnlyList<HotSpell> HotSpells = new[]
        {
            new HotSpell("elixir", "Supernal Elixir (Cleric)", "Supernal Elixir"),
            new HotSpell("q",      "Quiescence (Shaman)",      "Quiescence"),
        };

        public static PatchSpell GetPatchSpell(string? key) =>
            PatchSpells.FirstOrDefault(s => s.Key.Equals(key ?? "", StringComparison.OrdinalIgnoreCase)) ?? PatchSpells[0];

        public static HotSpell GetHotSpell(string? key) =>
            HotSpells.FirstOrDefault(s => s.Key.Equals(key ?? "", StringComparison.OrdinalIgnoreCase)) ?? HotSpells[0];

        public static double TotalHastePct(HealerProfile p) =>
            Math.Min(MaxHastePct, p.HasteFocusPct + (p.HasBofa ? BofaHastePct : 0));

        public static double PatchCastSec(HealerProfile p)
        {
            var spell = GetPatchSpell(p.PatchSpellKey);
            double cast = spell.Hasteable ? spell.BaseCastSec * (1 - TotalHastePct(p) / 100.0) : spell.BaseCastSec;
            return Math.Round(cast, 2);
        }

        public static int HotTicks(HealerProfile p) =>
            BaseHotTicks + (p.HotMaxAa ? 2 : 0) + (p.HotFocus ? 1 : 0);

        public static string FormatSeconds(double s) => s.ToString("0.##", CultureInfo.InvariantCulture);

        public static string BuildPatchMacro(string prefix, HealerProfile p)
        {
            var spell = GetPatchSpell(p.PatchSpellKey);
            return $"{ChannelCommand(p.Channel)} {prefix.Trim()} patch:{FormatSeconds(PatchCastSec(p))} %t | {spell.Label}";
        }

        public static string BuildHotMacro(string prefix, HealerProfile p)
        {
            var spell = GetHotSpell(p.HotKey);
            return $"{ChannelCommand(p.Channel)} {prefix.Trim()} {spell.Key}:{HotTicks(p)} %t | {spell.Label}";
        }

        /// <summary>"rs" -> "/rs", "3" -> "/3", "/say" -> "/say". Blank defaults to raid say.</summary>
        public static string ChannelCommand(string? channel)
        {
            string c = (channel ?? "").Trim().TrimStart('/');
            return "/" + (c.Length == 0 ? "rs" : c);
        }

        /// <summary>
        /// Regex for heal messages. prefixPattern comes from LogMonitor's tolerant prefix builder,
        /// so "D&amp;D" also matches sanitized forms such as "D D".
        /// Groups: kind (patch|elixir|q), value (cast seconds or ticks), target.
        /// </summary>
        public static Regex BuildMessageRegex(string prefixPattern) => new Regex(
            $@"'.*?{prefixPattern}\s+(?<kind>patch|elixir|q):(?<value>\d+(?:\.\d+)?)\s+(?<target>[A-Za-z`]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static double ParseDouble(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }
}
