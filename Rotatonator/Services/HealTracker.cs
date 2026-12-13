using System;
using System.Collections.Generic;
using System.Linq;

namespace Rotatonator
{
    public class IncomingPatch
    {
        public string Healer { get; init; } = "";
        public DateTime LandsAt { get; init; }
    }

    public class ActiveHot
    {
        public string Healer { get; init; } = "";
        public string Kind { get; init; } = "";   // "elixir" or "q"
        public int Ticks { get; init; }
        public DateTime StartsAt { get; init; }
        public DateTime EndsAt { get; init; }
        public double DurationSec => (EndsAt - StartsAt).TotalSeconds;
        public string DisplayName => Kind.Equals("q", StringComparison.OrdinalIgnoreCase) ? "Q" : "Elixir";
    }

    /// <summary>Point-in-time copy of tracker state for the overlay (safe to read on the UI thread).</summary>
    public class HealTrackerSnapshot
    {
        public string? Tank { get; init; }
        public List<IncomingPatch> Patches { get; init; } = new();
        public ActiveHot? Hot { get; init; }
        public bool IsEmpty => Patches.Count == 0 && Hot == null;
    }

    /// <summary>
    /// Tracks patch heals and HoTs on the tank only. Fed from LogMonitor (file watcher thread),
    /// read by the overlay (UI thread).
    ///
    /// Rules:
    ///  - Tank = target of the most recent CH (player names only; NPC names with spaces are ignored).
    ///    When the CH target changes (tank death / tank swap) all tracked state is dropped.
    ///  - Heals on anyone other than the tank are ignored, as are heals sent before any CH target is known.
    ///  - Patch lands at message time + cast seconds. One pending patch per healer. Removed on interrupt.
    ///  - One HoT on the tank at a time (Elixir and Q overwrite each other). A new HoT replaces the
    ///    old one outright: the old one is no longer shown and its fade alert is cancelled.
    ///  - PatchCast fires when a patch on the tank is detected. HotFading fires HotFadeLead (3s)
    ///    before the current HoT ends, only if it is still the current HoT then.
    ///
    /// WEB PARITY: mirror these rules in rotatonator-web when heal tracking is ported.
    /// </summary>
    public class HealTracker
    {
        public const double TickSeconds = 6.0;
        public static readonly TimeSpan HotFadeLead = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan PatchLingerAfterLand = TimeSpan.FromSeconds(0.5);

        private readonly object sync = new();
        private readonly List<IncomingPatch> patches = new();
        private ActiveHot? hot;
        private string? tank;
        private System.Threading.Timer? fadeTimer;
        private long hotGeneration;

        /// <summary>A patch heal on the tank was detected (healer name). Raised on a background thread.</summary>
        public event Action<string>? PatchCast;

        /// <summary>The current HoT ends in HotFadeLead. Raised on a background thread.</summary>
        public event Action<ActiveHot>? HotFading;

        public string? CurrentTank { get { lock (sync) { return tank; } } }

        public void NoteChTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return;
            target = target.Trim();
            if (target.Contains(' ')) return; // NPC

            lock (sync)
            {
                if (tank != null && tank.Equals(target, StringComparison.OrdinalIgnoreCase)) return;
                tank = target;
                ClearLocked();
            }
        }

        private bool IsTank(string target) => tank != null && tank.Equals(target, StringComparison.OrdinalIgnoreCase);

        public void OnPatch(string healer, string target, double castSec, DateTime sentAt)
        {
            lock (sync)
            {
                if (!IsTank(target)) return;
                patches.RemoveAll(p => p.Healer.Equals(healer, StringComparison.OrdinalIgnoreCase));
                patches.Add(new IncomingPatch { Healer = healer, LandsAt = sentAt.AddSeconds(castSec) });
            }
            PatchCast?.Invoke(healer);
        }

        public void OnHot(string healer, string target, string kind, int ticks, DateTime sentAt)
        {
            lock (sync)
            {
                if (!IsTank(target)) return;
                var newHot = new ActiveHot
                {
                    Healer = healer,
                    Kind = kind.ToLowerInvariant(),
                    Ticks = ticks,
                    StartsAt = sentAt,
                    EndsAt = sentAt.AddSeconds(ticks * TickSeconds)
                };

                hot = newHot;
                ScheduleFadeLocked(newHot);
            }
        }

        /// <summary>Replaces any pending fade alert with one for this HoT.</summary>
        private void ScheduleFadeLocked(ActiveHot h)
        {
            CancelFadeLocked();
            var now = DateTime.Now;
            if (h.EndsAt <= now) return;
            var due = h.EndsAt - HotFadeLead - now;
            if (due < TimeSpan.Zero) due = TimeSpan.Zero;
            long gen = hotGeneration;
            fadeTimer = new System.Threading.Timer(_ => FireFade(gen), null, due, System.Threading.Timeout.InfiniteTimeSpan);
        }

        private void CancelFadeLocked()
        {
            hotGeneration++; // a timer already running its callback sees the new generation and stays quiet
            fadeTimer?.Dispose();
            fadeTimer = null;
        }

        private void FireFade(long gen)
        {
            ActiveHot? h;
            lock (sync)
            {
                if (gen != hotGeneration || hot == null) return;
                h = hot;
            }
            HotFading?.Invoke(h);
        }

        public void OnInterrupted(string healer)
        {
            lock (sync)
            {
                patches.RemoveAll(p => p.Healer.Equals(healer, StringComparison.OrdinalIgnoreCase) && p.LandsAt > DateTime.Now);
            }
        }

        public void Clear()
        {
            lock (sync) { ClearLocked(); }
        }

        private void ClearLocked()
        {
            patches.Clear();
            hot = null;
            CancelFadeLocked();
        }

        public HealTrackerSnapshot Snapshot(DateTime now)
        {
            lock (sync)
            {
                patches.RemoveAll(p => now > p.LandsAt + PatchLingerAfterLand);
                if (hot != null && hot.EndsAt <= now) hot = null;

                return new HealTrackerSnapshot
                {
                    Tank = tank,
                    Patches = patches.OrderBy(p => p.LandsAt).ToList(),
                    Hot = hot
                };
            }
        }
    }
}
