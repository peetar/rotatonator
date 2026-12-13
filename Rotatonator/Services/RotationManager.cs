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

        // Recent CHs (chain members and anyone else using the prefix), in the order they were
        // counted, for the time delta between landings and the "next gap" line. Interrupted CHs
        // never land, so they are skipped. Written from the log thread, read from the UI thread.
        private static readonly TimeSpan CompleteHealCastTime = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan MaxDeltaGap = TimeSpan.FromSeconds(30);
        private const int MaxCastHistory = 20;
        private const double GapTolerance = 1.10; // A gap must be at least 110% of the chain interval
        private readonly List<CastRecord> castHistory = new();
        private readonly object castHistoryLock = new();

        private class CastRecord
        {
            public string HealerName = "";
            public DateTime Start;
            public bool Interrupted;
            public TimeSpan? Delta;
        }

        /// <summary>Raised when a counted CH's delta to the previous CH changes after the fact (an earlier CH was interrupted).</summary>
        public event EventHandler<CastDeltaEventArgs>? CastDeltaUpdated;

        public event EventHandler<HealCastEventArgs>? HealCastDetected;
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
            });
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
            TimeSpan? deltaFromPrevious;
            lock (castHistoryLock)
            {
                deltaFromPrevious = ComputeDelta(castTime, castHistory.Count);
                castHistory.Add(new CastRecord { HealerName = healerName, Start = castTime, Delta = deltaFromPrevious });
                if (castHistory.Count > MaxCastHistory)
                    castHistory.RemoveAt(0);
            }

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

            // Calculate when player should cast next (only if player name is set)
            if (!string.IsNullOrWhiteSpace(Config.PlayerName))
            {
                CalculatePlayerTurn(healerName, castTime);
            }
        }

        public void OnHealInterrupted(string healerName)
        {
            if (string.IsNullOrWhiteSpace(healerName)) return;

            // Normalize to configured healer name casing if in chain
            int index = Config.Healers.FindIndex(h =>
                h.Equals(healerName, StringComparison.OrdinalIgnoreCase));
            string normalizedName = index >= 0 ? Config.Healers[index] : healerName;

            bool isPlayerCast = !string.IsNullOrWhiteSpace(Config.PlayerName) &&
                                normalizedName.Equals(Config.PlayerName, StringComparison.OrdinalIgnoreCase);

            Console.WriteLine($"[RotationManager] Heal interrupted for {normalizedName} (position {index + 1})");

            // An interrupted CH never lands: later CHs measure their delta from the one before it.
            // Only a CH still within its cast time counts (an interrupted patch heal later doesn't).
            var changedDeltas = new List<CastDeltaEventArgs>();
            lock (castHistoryLock)
            {
                int recordIndex = castHistory.FindLastIndex(r => r.HealerName.Equals(normalizedName, StringComparison.OrdinalIgnoreCase));
                if (recordIndex >= 0 && !castHistory[recordIndex].Interrupted &&
                    DateTime.Now - castHistory[recordIndex].Start <= CompleteHealCastTime)
                {
                    castHistory[recordIndex].Interrupted = true;
                    RecomputeDeltasFrom(recordIndex + 1, changedDeltas);
                }
            }

            HealInterrupted?.Invoke(this, new HealInterruptedEventArgs
            {
                HealerName = normalizedName,
                IsPlayerCast = isPlayerCast,
                HealerPosition = index + 1
            });

            foreach (var change in changedDeltas)
                CastDeltaUpdated?.Invoke(this, change);
        }

        /// <summary>
        /// Delta from the latest landing (non-interrupted) CH counted before history index
        /// `beforeIndex` to `start`. Null if there is none, or it was more than MaxDeltaGap ago.
        /// Call with castHistoryLock held.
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
        /// Recomputes deltas for history records from index `from` on, collecting the ones that
        /// changed. Call with castHistoryLock held; raise the events after releasing it.
        /// </summary>
        private void RecomputeDeltasFrom(int from, List<CastDeltaEventArgs> changed)
        {
            for (int i = Math.Max(0, from); i < castHistory.Count; i++)
            {
                var record = castHistory[i];
                var delta = ComputeDelta(record.Start, i);
                if (delta == record.Delta) continue;

                record.Delta = delta;
                changed.Add(new CastDeltaEventArgs { HealerName = record.HealerName, Delta = delta });
            }
        }

        /// <summary>
        /// Finds the next gap between CH landings that is at least 110% of the chain interval.
        /// Landings are counted CHs (not interrupted) at start + CH cast time; the gap runs from
        /// one landing to the next. If the next healer is overdue, the gap after the last
        /// scheduled landing is open-ended and still growing: its size is the minimum it can be
        /// if the next CH started right now. Null if there is no such gap, or the chain has been
        /// idle for 30+ seconds.
        /// </summary>
        public NextGapInfo? GetNextLargeGap(DateTime now)
        {
            List<DateTime> landings;
            lock (castHistoryLock)
            {
                landings = castHistory
                    .Where(r => !r.Interrupted)
                    .Select(r => r.Start + CompleteHealCastTime)
                    .OrderBy(t => t)
                    .ToList();
            }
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

        private void CalculatePlayerTurn(string currentCaster, DateTime castTime)
        {
            var currentIndex = Config.Healers.FindIndex(h => 
                h.Equals(currentCaster, StringComparison.OrdinalIgnoreCase));
            
            if (currentIndex < 0) return;

            var playerIndex = GetPlayerPosition();
            if (playerIndex < 0) return;

            // Check if the healer who just cast is directly before the player in rotation
            int nextIndex = (currentIndex + 1) % Config.Healers.Count;
            bool playerIsNext = nextIndex == playerIndex;

            if (playerIsNext)
            {
                // Player is next! Beep after the chain interval
                var timeUntilPlayerTurn = Config.ChainInterval;
                
                Console.WriteLine($"[RotationManager] YOU'RE NEXT! Time until your cast: {timeUntilPlayerTurn.TotalSeconds:F1}s");
                
                // Show "YOU'RE NEXT" warning immediately
                PlayerTurnStarting?.Invoke(this, new PlayerTurnEventArgs
                {
                    TimeUntilCast = Config.ChainInterval
                });
                
                Console.WriteLine($"[RotationManager] Starting timer for {timeUntilPlayerTurn.TotalSeconds}s");
                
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
                    Console.WriteLine("[RotationManager] Timer created and starting...");
                    playerTurnTimer.Start();
                    Console.WriteLine($"[RotationManager] Timer started. IsEnabled: {playerTurnTimer.IsEnabled}");
                });
            }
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
    }

    public class ChainImportEventArgs : EventArgs
    {
        public List<string> Healers { get; set; } = new();
        public double Delay { get; set; } // Seconds, in tenths
    }
}
