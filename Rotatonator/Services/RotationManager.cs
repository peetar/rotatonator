using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace Rotatonator
{
    public class RotationManager
    {
        public RotationConfig Config { get; private set; }
        public HealScoreTracker ScoreTracker { get; }
        
        private DateTime? lastCastTime;
        private DateTime? lastMacroLogTime;
        private string? lastCaster;
        private DispatcherTimer? playerTurnTimer;
        private DateTime? nextExpectedCastTime; // Track when the next heal should happen
        private string? playerTurnTriggeredBy;  // Healer whose cast started the pending player-turn timer
        private int playerTurnStepsAway = 1;    // Places between that healer and the player (1 or 2)
        private DateTime? playerTurnDeadline;   // When the player should cast; null when no turn is pending

        // "starting" pre-announcement handling. A CH line ending in "starting" is printed just
        // before the cast begins and is counted as the cast immediately, timed from that line.
        // Within StartingFollowUpWindow of it, the cast start is corrected by:
        //   - "<Name> begins to cast a spell." for that healer: the true start (always wins)
        //   - a plain CH line for that healer: the midpoint of the two lines (only if no
        //     "begins to cast" was seen); the plain line is not counted as a second cast.
        private static readonly TimeSpan StartingFollowUpWindow = TimeSpan.FromSeconds(2);
        private readonly Dictionary<string, PendingStart> pendingStarts = new(StringComparer.OrdinalIgnoreCase);

        private class PendingStart
        {
            public DateTime ReceivedAt;          // When the "starting" line was read
            public DateTime StartLineCastTime;   // Cast-time estimate from the "starting" line
            public bool HasTrueStart;            // A "begins to cast" line set the real start
            public bool PlainLineSeen;           // Midpoint correction already applied
            public bool Interrupted;             // Cast was interrupted: absorb follow-ups, no corrections
        }

        // CH casts in progress, keyed by healer: used to decide whether an interrupt
        // message belongs to a CH that was announced on a CH chain line.
        private static readonly TimeSpan CompleteHealCastTime = TimeSpan.FromSeconds(10);
        private readonly Dictionary<string, ActiveCast> activeCasts = new(StringComparer.OrdinalIgnoreCase);

        private class ActiveCast
        {
            public DateTime Start;
            public bool Interrupted;
        }

        // "<Name> begins to cast a spell." from the healer who is next in the chain, waiting
        // for a CH chain line to confirm it.
        private static readonly TimeSpan ProvisionalConfirmWindow = TimeSpan.FromSeconds(2);
        private readonly Dictionary<string, ProvisionalCast> provisionalCasts = new(StringComparer.OrdinalIgnoreCase);

        // Last "begins to cast" per healer, and interrupts that arrived after it but before
        // the healer's CH chain line (value: the "begins to cast" time they belong to).
        private readonly Dictionary<string, DateTime> recentBegins = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> earlyInterrupts = new(StringComparer.OrdinalIgnoreCase);

        private class ProvisionalCast
        {
            public DateTime BeginsAt;
            public DispatcherTimer? ExpiryTimer;
        }

        // Recent counted CHs, in the order they were counted, for the time delta between CHs.
        // Interrupted CHs never land, so they are skipped as the "previous" CH.
        private static readonly TimeSpan MaxDeltaGap = TimeSpan.FromSeconds(30);
        private const int MaxCastHistory = 20;
        private readonly List<CastRecord> castHistory = new();

        private class CastRecord
        {
            public string HealerName = "";
            public DateTime Start;
            public bool Interrupted;
            public TimeSpan? Delta;
        }

        /// <summary>Raised when a counted CH's delta to the previous CH changes after the fact.</summary>
        public event EventHandler<CastDeltaEventArgs>? CastDeltaUpdated;

        public event EventHandler<ProvisionalCastEventArgs>? ProvisionalCastStarted;
        public event EventHandler<ProvisionalCastEventArgs>? ProvisionalCastFailed;

        public event EventHandler<HealCastEventArgs>? HealCastDetected;
        public event EventHandler<HealCastCorrectedEventArgs>? HealCastTimeCorrected;
        public event EventHandler<PlayerTurnEventArgs>? PlayerTurnRescheduled;
        public event EventHandler<HealInterruptedEventArgs>? HealInterrupted;
        public event EventHandler<PlayerTurnEventArgs>? PlayerTurnStarting;
        public event EventHandler? PlayerTurnNow;
        public event EventHandler<ChainImportEventArgs>? ChainImported;

        public RotationManager(RotationConfig config, HealScoreTracker? scoreTracker = null)
        {
            Config = config;
            ScoreTracker = scoreTracker ?? new HealScoreTracker();
        }

        public int GetPlayerPosition()
        {
            return Config.Healers.FindIndex(h => 
                h.Equals(Config.PlayerName, StringComparison.OrdinalIgnoreCase));
        }

        public void ResetPlayerTurn()
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                playerTurnTimer?.Stop();
                playerTurnTimer = null;
                playerTurnTriggeredBy = null;
                playerTurnDeadline = null;
            });
        }

        /// <summary>
        /// Entry point for a detected CH line. Handles "starting" pre-announcements and their
        /// follow-up lines, then forwards to OnHealCast. All pending-start state is handled on
        /// the UI thread so the commit timers and log lines never race.
        /// </summary>
        public void OnHealCastLine(string healerName, string targetName, DateTime? adjustedCastTime, DateTime? rawLogTime, bool isStarting)
        {
            var receivedAt = DateTime.Now;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                OnHealCast(healerName, targetName, adjustedCastTime ?? receivedAt, rawLogTime);
                return;
            }

            dispatcher.Invoke(() => HandleHealCastLine(healerName, targetName, adjustedCastTime, rawLogTime, isStarting, receivedAt));
        }

        /// <summary>
        /// Called for "&lt;Name&gt; begins to cast a spell." (or "You begin casting" for the player).
        /// - If that healer has a recent "starting" line, this is the true start of that CH cast.
        /// - Otherwise, if that healer is next in the chain, a provisional cast bar starts now.
        ///   A CH chain line within ProvisionalConfirmWindow confirms it (timed from this line);
        ///   if none arrives, the provisional cast fails and the overlay shows ERROR.
        /// </summary>
        public void OnHealerBeginsCasting(string healerName)
        {
            var receivedAt = DateTime.Now;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null) return;

            dispatcher.Invoke(() =>
            {
                int index = Config.Healers.FindIndex(h => h.Equals(healerName, StringComparison.OrdinalIgnoreCase));
                string name = index >= 0 ? Config.Healers[index] : healerName;

                // Remember every "begins to cast", so an interrupt that comes before the CH line
                // can still be tied to it. A new cast clears any interrupt held for an older one.
                recentBegins[name] = receivedAt;
                earlyInterrupts.Remove(name);

                var pending = GetActivePendingStart(name, receivedAt);
                if (pending != null)
                {
                    if (pending.HasTrueStart || pending.Interrupted) return;
                    pending.HasTrueStart = true;
                    CorrectCastStart(name, receivedAt);
                    return;
                }

                if (!IsNextInChain(name) || provisionalCasts.ContainsKey(name))
                    return;

                var provisional = new ProvisionalCast { BeginsAt = receivedAt };
                provisional.ExpiryTimer = new DispatcherTimer { Interval = ProvisionalConfirmWindow };
                provisional.ExpiryTimer.Tick += (s, e) =>
                {
                    provisional.ExpiryTimer.Stop();
                    if (!provisionalCasts.TryGetValue(name, out var current) || !ReferenceEquals(current, provisional))
                        return;

                    provisionalCasts.Remove(name);
                    Console.WriteLine($"[RotationManager] No CH line from {name} within {ProvisionalConfirmWindow.TotalSeconds}s of 'begins to cast' - ERROR");
                    ProvisionalCastFailed?.Invoke(this, new ProvisionalCastEventArgs { HealerName = name, CastTime = provisional.BeginsAt });
                };
                provisionalCasts[name] = provisional;
                provisional.ExpiryTimer.Start();

                Console.WriteLine($"[RotationManager] {name} (next in chain) began casting - provisional cast bar");
                ProvisionalCastStarted?.Invoke(this, new ProvisionalCastEventArgs
                {
                    HealerName = name,
                    CastTime = receivedAt,
                    DeltaFromPrevious = ComputeDelta(receivedAt, castHistory.Count)
                });
            });
        }

        /// <summary>
        /// Delta from the latest landing (non-interrupted) CH counted before history index
        /// `beforeIndex` to `start`. Null if there is none, or it was more than MaxDeltaGap ago.
        /// </summary>
        private TimeSpan? ComputeDelta(DateTime start, int beforeIndex)
        {
            for (int j = Math.Min(beforeIndex, castHistory.Count) - 1; j >= 0; j--)
            {
                if (castHistory[j].Interrupted) continue;
                var delta = start - castHistory[j].Start;
                return delta <= MaxDeltaGap ? delta : null;
            }
            return null;
        }

        /// <summary>
        /// Recomputes deltas for history records from index `from` on, raising CastDeltaUpdated
        /// for any that changed.
        /// </summary>
        private void RecomputeDeltasFrom(int from)
        {
            for (int i = Math.Max(0, from); i < castHistory.Count; i++)
            {
                var record = castHistory[i];
                var delta = ComputeDelta(record.Start, i);
                if (delta == record.Delta) continue;

                record.Delta = delta;
                CastDeltaUpdated?.Invoke(this, new CastDeltaEventArgs { HealerName = record.HealerName, Delta = delta });
            }
        }

        /// <summary>
        /// Finds the next gap between CH landings that is longer than the chain interval.
        /// Landings are counted CHs (not interrupted) at start + CH cast time; the gap runs from
        /// one landing to the next. If the next healer is overdue (no CH counted for longer than
        /// the chain interval), the gap after the last scheduled landing is open-ended and still
        /// growing: its size is the minimum it can be if the next CH started right now.
        /// Returns null if there is no such gap, or the chain has been idle for 30+ seconds.
        /// Call on the UI thread.
        /// </summary>
        private const double GapTolerance = 1.10; // A gap must be at least 110% of the chain interval

        public NextGapInfo? GetNextLargeGap(DateTime now)
        {
            var landings = castHistory
                .Where(r => !r.Interrupted)
                .Select(r => r.Start + CompleteHealCastTime)
                .OrderBy(t => t)
                .ToList();
            if (landings.Count == 0) return null;

            // Gaps under 110% of the chain interval are normal timing jitter: ignore them
            var threshold = TimeSpan.FromTicks((long)(Config.ChainInterval.Ticks * GapTolerance));

            // Start from the most recent landing that has already happened (the gap may be in progress)
            int first = landings.FindLastIndex(t => t <= now);
            if (first < 0) first = 0;

            for (int i = first; i < landings.Count - 1; i++)
            {
                var size = landings[i + 1] - landings[i];
                if (landings[i + 1] > now && size >= threshold)
                {
                    var until = landings[i] - now;
                    return new NextGapInfo
                    {
                        TimeUntilGap = until > TimeSpan.Zero ? until : TimeSpan.Zero,
                        GapSize = size,
                        IsOpenEnded = false
                    };
                }
            }

            // Open-ended gap after the last scheduled landing, if the next CH is overdue
            var lastLanding = landings[^1];
            if (now - lastLanding > MaxDeltaGap) return null; // Chain idle

            var minimumSize = now + CompleteHealCastTime - lastLanding;
            if (minimumSize >= threshold)
            {
                var until = lastLanding - now;
                return new NextGapInfo
                {
                    TimeUntilGap = until > TimeSpan.Zero ? until : TimeSpan.Zero,
                    GapSize = minimumSize,
                    IsOpenEnded = true
                };
            }

            return null;
        }

        private int FindLatestCastRecord(string healerName)
        {
            return castHistory.FindLastIndex(r => r.HealerName.Equals(healerName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// True if healerName is the healer right after the last CH caster in the chain.
        /// There is no "next" healer before the first CH of the chain.
        /// </summary>
        private bool IsNextInChain(string healerName)
        {
            if (lastCaster == null || Config.Healers.Count == 0) return false;

            int lastIndex = Config.Healers.FindIndex(h => h.Equals(lastCaster, StringComparison.OrdinalIgnoreCase));
            if (lastIndex < 0) return false;

            string next = Config.Healers[(lastIndex + 1) % Config.Healers.Count];
            return next.Equals(healerName, StringComparison.OrdinalIgnoreCase) &&
                   !next.Equals(lastCaster, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns the healer's "starting" record if it is still within the follow-up window;
        /// drops it if it has expired.
        /// </summary>
        private PendingStart? GetActivePendingStart(string healerName, DateTime now)
        {
            if (!pendingStarts.TryGetValue(healerName, out var pending))
                return null;

            if (now - pending.ReceivedAt > StartingFollowUpWindow)
            {
                pendingStarts.Remove(healerName);
                return null;
            }
            return pending;
        }

        private void HandleHealCastLine(string healerName, string targetName, DateTime? adjustedCastTime, DateTime? rawLogTime, bool isStarting, DateTime receivedAt)
        {
            var lineCastTime = adjustedCastTime ?? receivedAt;

            // Confirms a provisional cast started by "begins to cast": count it, timed from that line
            if (provisionalCasts.TryGetValue(healerName, out var provisional))
            {
                provisionalCasts.Remove(healerName);
                provisional.ExpiryTimer?.Stop();

                if (receivedAt - provisional.BeginsAt <= ProvisionalConfirmWindow)
                {
                    // Keep a record so a follow-up CH line for this cast isn't counted again,
                    // and the "begins to cast" time isn't moved
                    pendingStarts[healerName] = new PendingStart
                    {
                        ReceivedAt = receivedAt,
                        StartLineCastTime = provisional.BeginsAt,
                        HasTrueStart = true
                    };
                    OnHealCast(healerName, targetName, provisional.BeginsAt, rawLogTime);
                    return;
                }
            }

            if (isStarting)
            {
                // Count the cast now, timed from the "starting" line. A newer "starting" line
                // for the same healer replaces any older record.
                pendingStarts[healerName] = new PendingStart
                {
                    ReceivedAt = receivedAt,
                    StartLineCastTime = lineCastTime
                };
                OnHealCast(healerName, targetName, lineCastTime, rawLogTime);
                return;
            }

            var waiting = GetActivePendingStart(healerName, receivedAt);
            if (waiting != null)
            {
                // Follow-up to a "starting" line: same cast, not a second one. The record is kept
                // until the window ends so a later "begins to cast" line can still set the true start.
                if (!waiting.HasTrueStart && !waiting.PlainLineSeen && !waiting.Interrupted)
                {
                    waiting.PlainLineSeen = true;
                    var midpoint = waiting.StartLineCastTime +
                                   TimeSpan.FromTicks((lineCastTime - waiting.StartLineCastTime).Ticks / 2);
                    CorrectCastStart(healerName, midpoint);
                }
                return;
            }

            // Plain CH line with no recent "starting" line: a normal cast
            OnHealCast(healerName, targetName, adjustedCastTime, rawLogTime);
        }

        /// <summary>
        /// Moves the start time of a cast that was already announced, and re-times anything
        /// derived from it (next expected cast, the player's turn timer, overlay cast bars).
        /// </summary>
        private void CorrectCastStart(string healerName, DateTime newCastTime)
        {
            Console.WriteLine($"[RotationManager] Correcting cast start for {healerName} to {newCastTime:HH:mm:ss.fff}");

            if (lastCaster != null && lastCaster.Equals(healerName, StringComparison.OrdinalIgnoreCase))
            {
                lastCastTime = newCastTime;
                nextExpectedCastTime = newCastTime + Config.ChainInterval;
            }

            if (activeCasts.TryGetValue(healerName, out var activeCast))
                activeCast.Start = newCastTime;

            int recordIndex = FindLatestCastRecord(healerName);
            if (recordIndex >= 0)
            {
                castHistory[recordIndex].Start = newCastTime;
                RecomputeDeltasFrom(recordIndex);
            }

            HealCastTimeCorrected?.Invoke(this, new HealCastCorrectedEventArgs
            {
                HealerName = healerName,
                CastTime = newCastTime
            });

            if (playerTurnTimer != null && playerTurnTimer.IsEnabled &&
                playerTurnTriggeredBy != null &&
                playerTurnTriggeredBy.Equals(healerName, StringComparison.OrdinalIgnoreCase))
            {
                // The countdown is timed from this cast: 1 or 2 intervals after its start
                var remaining = newCastTime + TimeSpan.FromTicks(Config.ChainInterval.Ticks * playerTurnStepsAway) - DateTime.Now;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                playerTurnDeadline = DateTime.Now + remaining;

                playerTurnTimer.Stop();
                playerTurnTimer.Interval = remaining > TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1);
                playerTurnTimer.Start();

                PlayerTurnRescheduled?.Invoke(this, new PlayerTurnEventArgs { TimeUntilCast = remaining });
            }
        }

        public void OnChainImport(string chainData, double delay)
        {
            try
            {
                // Parse chain data: "111 Name1, 222 Name2, 333 Name3, AAA Name10, BBB Name11"
                var healers = new List<string>();
                var parts = chainData.Split(',');
                
                foreach (var part in parts)
                {
                    var trimmed = part.Trim();
                    // Match pattern like "111 Healer1" or "AAA Healer10"
                    var match = Regex.Match(trimmed, @"^[\d\w]+\s+(.+)$");
                    if (match.Success)
                    {
                        healers.Add(match.Groups[1].Value.Trim());
                    }
                }

                if (healers.Count > 0)
                {
                    // Update config
                    Config.Healers = healers;
                    Config.ChainInterval = TimeSpan.FromSeconds(Math.Round(delay, 1));
                    
                    // Notify that chain was imported
                    ChainImported?.Invoke(this, new ChainImportEventArgs
                    {
                        Healers = healers,
                        Delay = delay
                    });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error parsing chain import: {ex.Message}");
            }
        }

        public void OnDelayOnlyImport(double delay)
        {
            try
            {
                // Update only the chain interval, keep the existing healers
                Config.ChainInterval = TimeSpan.FromSeconds(Math.Round(delay, 1));
                
                // Notify that delay was imported
                ChainImported?.Invoke(this, new ChainImportEventArgs
                {
                    Healers = Config.Healers,
                    Delay = delay
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error parsing delay-only import: {ex.Message}");
            }
        }

        public void OnHealCast(string healerName, string targetName = "", DateTime? adjustedCastTime = null, DateTime? rawLogTime = null)
        {
            var castTime = adjustedCastTime ?? DateTime.Now;
            var macroLogSecond = rawLogTime ?? castTime;
            bool isPlayerCast = !string.IsNullOrWhiteSpace(Config.PlayerName) && 
                               healerName.Equals(Config.PlayerName, StringComparison.OrdinalIgnoreCase);

            // Find healer position in chain (1-based)
            int healerPosition = Config.Healers.FindIndex(h => 
                h.Equals(healerName, StringComparison.OrdinalIgnoreCase)) + 1;

            // Evaluate 1-point Perfect CH score for valid in-chain healers using exact log second
            bool scoredPoint = false;
            int healerScore = 0;
            if (healerPosition > 0 && healerPosition <= Config.Healers.Count)
            {
                scoredPoint = ScoreTracker.RecordCast(healerName, macroLogSecond, Config.ChainInterval.TotalSeconds, lastMacroLogTime);
                healerScore = ScoreTracker.GetScore(healerName);
                lastMacroLogTime = macroLogSecond;
            }
            else
            {
                healerScore = ScoreTracker.GetScore(healerName);
            }

            // Calculate expected cast time for DDR mode
            DateTime? expectedCastTime = nextExpectedCastTime;
            
            // Check if this heal should be skipped for DDR scoring
            // Skip if within 1 second of another heal OR more than 10 seconds after previous heal
            bool skipDDRScoring = false;
            if (lastCastTime.HasValue)
            {
                var timeSinceLastHeal = (castTime - lastCastTime.Value).TotalSeconds;
                if (timeSinceLastHeal < 1.0 || timeSinceLastHeal > 10.0)
                {
                    skipDDRScoring = true;
                }
            }
            
            // Update next expected cast time
            nextExpectedCastTime = castTime + Config.ChainInterval;

            // Time since the previous landing CH started (= how far apart they land)
            var deltaFromPrevious = ComputeDelta(castTime, castHistory.Count);
            castHistory.Add(new CastRecord { HealerName = healerName, Start = castTime, Delta = deltaFromPrevious });
            if (castHistory.Count > MaxCastHistory)
                castHistory.RemoveAt(0);

            // Raise event for UI update
            HealCastDetected?.Invoke(this, new HealCastEventArgs
            {
                HealerName = healerName,
                TargetName = targetName,
                CastTime = castTime,
                IsPlayerCast = isPlayerCast,
                HealerPosition = healerPosition,
                ExpectedCastTime = expectedCastTime, // May be null for first cast
                SkipDDRScoring = skipDDRScoring,
                HealerScore = healerScore,
                ScoredPoint = scoredPoint,
                DeltaFromPrevious = deltaFromPrevious
            });

            lastCastTime = castTime;
            lastCaster = healerName;
            activeCasts[healerName] = new ActiveCast { Start = castTime };

            // An interrupt that arrived between "begins to cast" and this CH line applies to this CH
            if (earlyInterrupts.TryGetValue(healerName, out var interruptedBeginsAt))
            {
                earlyInterrupts.Remove(healerName);
                if (DateTime.Now - interruptedBeginsAt <= ProvisionalConfirmWindow)
                    ApplyInterrupt(healerName);
            }

            // Calculate when player should cast next (only if player name is set)
            if (!string.IsNullOrWhiteSpace(Config.PlayerName))
            {
                CalculatePlayerTurn(healerName, castTime);
            }
        }

        /// <summary>
        /// Called for "&lt;Name&gt;'s casting is interrupted!" or "Your spell is interrupted." (local player).
        /// Only counts as an interrupted CH if that healer has a CH in progress that was started
        /// by a CH chain line (within the CH cast time, and not already interrupted).
        /// </summary>
        public void OnHealInterrupted(string healerName)
        {
            if (string.IsNullOrWhiteSpace(healerName)) return;

            var receivedAt = DateTime.Now;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null) return;

            dispatcher.Invoke(() =>
            {
                // Normalize to configured healer name casing if in chain
                int index = Config.Healers.FindIndex(h =>
                    h.Equals(healerName, StringComparison.OrdinalIgnoreCase));
                string normalizedName = index >= 0 ? Config.Healers[index] : healerName;

                if (activeCasts.TryGetValue(normalizedName, out var cast) && !cast.Interrupted &&
                    receivedAt - cast.Start <= CompleteHealCastTime)
                {
                    ApplyInterrupt(normalizedName);
                    return;
                }

                // The interrupt can arrive before the CH chain line: "begins to cast" -> interrupted
                // -> CH line. Hold it, and apply it if a CH line for this healer is counted within
                // ProvisionalConfirmWindow of the "begins to cast" line.
                if (recentBegins.TryGetValue(normalizedName, out var beginsAt) &&
                    receivedAt - beginsAt <= ProvisionalConfirmWindow)
                {
                    earlyInterrupts[normalizedName] = beginsAt;
                    Console.WriteLine($"[RotationManager] Interrupt for {normalizedName} before its CH line - holding it");

                    // Turn a provisional bar red right away
                    if (provisionalCasts.ContainsKey(normalizedName))
                        RaiseHealInterrupted(normalizedName);
                    return;
                }

                Console.WriteLine($"[RotationManager] Ignoring interrupt for {normalizedName}: no CH in progress");
            });
        }

        /// <summary>
        /// Marks the healer's current CH as interrupted and notifies the UI.
        /// </summary>
        private void ApplyInterrupt(string healerName)
        {
            if (activeCasts.TryGetValue(healerName, out var cast))
                cast.Interrupted = true;

            // An interrupted CH never lands: later CHs measure from the one before it
            int recordIndex = FindLatestCastRecord(healerName);
            if (recordIndex >= 0 && !castHistory[recordIndex].Interrupted)
            {
                castHistory[recordIndex].Interrupted = true;
                RecomputeDeltasFrom(recordIndex + 1);
            }

            // A "starting" line's follow-ups no longer adjust this cast
            if (pendingStarts.TryGetValue(healerName, out var pending))
                pending.Interrupted = true;

            RaiseHealInterrupted(healerName);
        }

        private void RaiseHealInterrupted(string healerName)
        {
            int index = Config.Healers.FindIndex(h => h.Equals(healerName, StringComparison.OrdinalIgnoreCase));
            bool isPlayerCast = !string.IsNullOrWhiteSpace(Config.PlayerName) &&
                                healerName.Equals(Config.PlayerName, StringComparison.OrdinalIgnoreCase);

            Console.WriteLine($"[RotationManager] CH interrupted for {healerName} (position {index + 1})");

            HealInterrupted?.Invoke(this, new HealInterruptedEventArgs
            {
                HealerName = healerName,
                IsPlayerCast = isPlayerCast,
                HealerPosition = index + 1
            });
        }

        /// <summary>
        /// Times the player's turn. The countdown starts on the CH two places before the player
        /// (the "previous previous" CH, deadline = its start + 2 intervals), so a 2 s chain gives
        /// about 4 s of countdown. When the CH directly before the player comes in, the deadline
        /// is corrected to that CH's start + 1 interval, earlier or later as needed. With only
        /// 2 healers in the chain, the countdown starts on the previous CH.
        /// </summary>
        private void CalculatePlayerTurn(string currentCaster, DateTime castTime)
        {
            int count = Config.Healers.Count;
            var currentIndex = Config.Healers.FindIndex(h =>
                h.Equals(currentCaster, StringComparison.OrdinalIgnoreCase));

            if (currentIndex < 0 || count == 0) return;

            var playerIndex = GetPlayerPosition();
            if (playerIndex < 0) return;

            // The player's own CH ends this turn's countdown
            if (currentIndex == playerIndex)
            {
                playerTurnTimer?.Stop();
                playerTurnTriggeredBy = null;
                playerTurnDeadline = null;
                return;
            }

            // How many places after the caster the player is
            int stepsToPlayer = (playerIndex - currentIndex + count) % count;
            if (stepsToPlayer != 1 && stepsToPlayer != 2) return;

            // A countdown already running for this turn is corrected rather than restarted
            // (also when "CAST NOW" already fired early: the previous CH came in late)
            bool countdownRunning = playerTurnDeadline.HasValue &&
                                    DateTime.Now < playerTurnDeadline.Value + Config.ChainInterval;
            bool isCorrection = stepsToPlayer == 1 && countdownRunning;

            SchedulePlayerTurn(currentCaster, castTime, stepsToPlayer, isCorrection);
        }

        /// <summary>
        /// (Re)starts the player-turn timer for castTime + stepsToPlayer chain intervals, and
        /// raises PlayerTurnStarting (new countdown) or PlayerTurnRescheduled (corrected countdown).
        /// </summary>
        private void SchedulePlayerTurn(string triggeredBy, DateTime castTime, int stepsToPlayer, bool isCorrection)
        {
            var span = TimeSpan.FromTicks(Config.ChainInterval.Ticks * stepsToPlayer);

            // castTime can be slightly in the past (e.g. a "starting" line, or a corrected start)
            var timeUntilPlayerTurn = castTime + span - DateTime.Now;
            if (timeUntilPlayerTurn < TimeSpan.FromMilliseconds(1))
                timeUntilPlayerTurn = TimeSpan.FromMilliseconds(1);
            if (timeUntilPlayerTurn > span)
                timeUntilPlayerTurn = span;

            playerTurnTriggeredBy = triggeredBy;
            playerTurnStepsAway = stepsToPlayer;
            playerTurnDeadline = DateTime.Now + timeUntilPlayerTurn;

            Console.WriteLine($"[RotationManager] Player turn {(isCorrection ? "corrected" : "countdown")} " +
                              $"({stepsToPlayer} CH(s) ahead, from {triggeredBy}): {timeUntilPlayerTurn.TotalSeconds:F1}s");

            var args = new PlayerTurnEventArgs
            {
                TimeUntilCast = timeUntilPlayerTurn,
                PlayerIsNowNext = stepsToPlayer == 1
            };
            if (isCorrection)
                PlayerTurnRescheduled?.Invoke(this, args);
            else
                PlayerTurnStarting?.Invoke(this, args);

            // Ensure timer is created on the UI thread
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                playerTurnTimer?.Stop();
                playerTurnTimer = new DispatcherTimer
                {
                    Interval = timeUntilPlayerTurn
                };
                playerTurnTimer.Tick += (s, e) =>
                {
                    playerTurnTimer.Stop();
                    Console.WriteLine("[RotationManager] Timer fired! Your turn to cast now!");
                    OnPlayerTurn();
                };
                playerTurnTimer.Start();
            });
        }

        private void OnPlayerTurn()
        {
            Console.WriteLine("[RotationManager] OnPlayerTurn called!");
            
            // Trigger visual alert (red flash)
            PlayerTurnNow?.Invoke(this, EventArgs.Empty);

            // Audio alert when it's your turn to cast
            if (Config.EnableAudioBeep)
            {
                Console.WriteLine("[RotationManager] Playing audio alert for your turn");
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        Console.Beep(800, 100); // Higher pitch, 100ms duration for "your turn" alert
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[RotationManager] Beep failed: {ex.Message}");
                    }
                });
            }

            // Auto-cast
            if (Config.EnableAutoCast)
            {
                Console.WriteLine($"[RotationManager] Auto-cast enabled, sending hotkey: {Config.CastHotkey}");
                SendKeystroke(Config.CastHotkey);
            }
            else
            {
                Console.WriteLine("[RotationManager] Auto-cast is disabled");
            }
        }

        private void SendKeystroke(string key)
        {
            try
            {
                Console.WriteLine($"[RotationManager] Calling KeyboardAutomation.SendKey('{key}')");
                KeyboardAutomation.SendKey(key);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RotationManager] Error sending keystroke: {ex.Message}");
                System.Diagnostics.Debug.WriteLine($"Error sending keystroke: {ex.Message}");
            }
        }
    }

    public class HealCastEventArgs : EventArgs
    {
        public string HealerName { get; set; } = "";
        public string TargetName { get; set; } = "";
        public DateTime CastTime { get; set; }
        public bool IsPlayerCast { get; set; }
        public int HealerPosition { get; set; } // 1-based position in chain
        public DateTime? ExpectedCastTime { get; set; } // When this heal should have happened (for DDR mode)
        public bool SkipDDRScoring { get; set; } // Skip DDR scoring if heal is out of normal chain timing
        public int HealerScore { get; set; }
        public bool ScoredPoint { get; set; }
        public TimeSpan? DeltaFromPrevious { get; set; } // Time since the previous landing CH started; null if none within 30s
    }

    public class HealCastCorrectedEventArgs : EventArgs
    {
        public string HealerName { get; set; } = "";
        public DateTime CastTime { get; set; } // Corrected cast start time
    }

    public class ProvisionalCastEventArgs : EventArgs
    {
        public string HealerName { get; set; } = "";
        public DateTime CastTime { get; set; } // When "begins to cast" was seen
        public TimeSpan? DeltaFromPrevious { get; set; }
    }

    public class NextGapInfo
    {
        public TimeSpan TimeUntilGap { get; set; } // Zero if the gap has already started
        public TimeSpan GapSize { get; set; }
        public bool IsOpenEnded { get; set; }      // Next CH overdue: size is a minimum and still growing
    }

    public class CastDeltaEventArgs : EventArgs
    {
        public string HealerName { get; set; } = "";
        public TimeSpan? Delta { get; set; } // Null: no previous CH within range
    }

    public class HealInterruptedEventArgs : EventArgs
    {
        public string HealerName { get; set; } = "";
        public bool IsPlayerCast { get; set; }
        public int HealerPosition { get; set; }
    }

    public class PlayerTurnEventArgs : EventArgs
    {
        public TimeSpan TimeUntilCast { get; set; }

        /// <summary>
        /// True when the CH directly before the player just came in, i.e. the player is now
        /// actually next. This is when the "you're next" voice alert plays.
        /// </summary>
        public bool PlayerIsNowNext { get; set; }
    }

    public class ChainImportEventArgs : EventArgs
    {
        public List<string> Healers { get; set; } = new();
        public double Delay { get; set; } // Seconds, in tenths
    }
}
