using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Threading;

namespace Rotatonator
{
    public class HealerScoreEntry
    {
        public int Rank { get; set; }
        public string HealerName { get; set; } = "";
        public int Points { get; set; }
        public int TotalCasts { get; set; }
        public string AccuracyText => TotalCasts > 0 ? $"{(int)Math.Round(100.0 * Points / TotalCasts)}%" : "0%";
    }

    public class PersistedScoreSession
    {
        public DateTime SessionStart { get; set; }
        public List<HealerScoreEntry> Entries { get; set; } = new();
    }

    /// <summary>
    /// Tracks "Perfect CH" timing points in regular mode:
    /// +1 point whenever a cleric sends their CH macro exactly [ChainInterval] seconds after the previous cleric
    /// based on the whole-second timestamp in the EverQuest log.
    /// Active window: 1:00 PM (13:00) to 3:00 AM (03:00), automatically resetting each day at 1:00 PM.
    /// </summary>
    public class HealScoreTracker
    {
        private readonly Dictionary<string, HealerScoreEntry> scores = new(StringComparer.OrdinalIgnoreCase);
        private DateTime sessionStart;
        private readonly string storageFilePath;
        private readonly DispatcherTimer sessionCheckTimer;

        public event EventHandler? ScoresChanged;

        public DateTime SessionStart => sessionStart;

        public HealScoreTracker()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string appFolder = Path.Combine(appData, "Rotatonator");
            Directory.CreateDirectory(appFolder);
            storageFilePath = Path.Combine(appFolder, "heal_scores.json");

            sessionStart = GetSessionStartForTime(DateTime.Now);
            LoadFromDisk();
            CheckForSessionRollover(DateTime.Now);

            sessionCheckTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(30)
            };
            sessionCheckTimer.Tick += (s, e) => CheckForSessionRollover(DateTime.Now);
            sessionCheckTimer.Start();
        }

        /// <summary>
        /// Returns the most recent 1:00 PM (13:00) boundary for a given timestamp.
        /// </summary>
        public static DateTime GetSessionStartForTime(DateTime timestamp)
        {
            var today1Pm = timestamp.Date.AddHours(13);
            return timestamp >= today1Pm ? today1Pm : today1Pm.AddDays(-1);
        }

        /// <summary>
        /// Returns true if the timestamp falls within the 1:00 PM (13:00) to 3:00 AM (03:00) scoring window.
        /// </summary>
        public static bool IsWithinScoringWindow(DateTime timestamp)
        {
            return timestamp.Hour >= 13 || timestamp.Hour < 3;
        }

        public void CheckForSessionRollover(DateTime now)
        {
            var expectedSessionStart = GetSessionStartForTime(now);
            if (expectedSessionStart > sessionStart)
            {
                sessionStart = expectedSessionStart;
                scores.Clear();
                SaveToDisk();
                ScoresChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Records a CH macro cast and awards 1 point if the log timestamp second is on time:
        /// exactly <paramref name="chainDelaySeconds"/> after <paramref name="previousLogTimestamp"/>.
        /// Log timestamps only have whole seconds, so for an interval in tenths (e.g. 4.5 s) a
        /// gap of either whole second around it (4 or 5) counts as on time; for a whole-number
        /// interval only the exact second counts.
        /// </summary>
        public bool RecordCast(
            string healerName,
            DateTime logTimestamp,
            double chainDelaySeconds,
            DateTime? previousLogTimestamp)
        {
            if (string.IsNullOrWhiteSpace(healerName))
                return false;

            CheckForSessionRollover(DateTime.Now);

            if (!IsWithinScoringWindow(logTimestamp))
            {
                return false;
            }

            if (!scores.TryGetValue(healerName, out var entry))
            {
                entry = new HealerScoreEntry
                {
                    HealerName = healerName,
                    Points = 0,
                    TotalCasts = 0
                };
                scores[healerName] = entry;
            }

            entry.TotalCasts++;

            bool awardedPoint = false;
            if (previousLogTimestamp.HasValue && chainDelaySeconds > 0)
            {
                var currentWholeSec = TruncateToSecond(logTimestamp);
                var prevWholeSec = TruncateToSecond(previousLogTimestamp.Value);
                long diffSeconds = (long)Math.Round((currentWholeSec - prevWholeSec).TotalSeconds);

                // Within (not equal to) 1 whole second of the interval: 4.0 -> {4}; 4.5 -> {4, 5}
                if (Math.Abs(diffSeconds - chainDelaySeconds) < 0.999)
                {
                    entry.Points++;
                    awardedPoint = true;
                }
            }

            SaveToDisk();
            ScoresChanged?.Invoke(this, EventArgs.Empty);
            return awardedPoint;
        }

        public int GetScore(string healerName)
        {
            if (string.IsNullOrWhiteSpace(healerName))
                return 0;

            return scores.TryGetValue(healerName, out var entry) ? entry.Points : 0;
        }

        public List<HealerScoreEntry> GetScoreboard(IEnumerable<string>? configuredHealers = null)
        {
            var combined = new Dictionary<string, HealerScoreEntry>(StringComparer.OrdinalIgnoreCase);

            if (configuredHealers != null)
            {
                foreach (var h in configuredHealers)
                {
                    var trimmed = h?.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed) && !combined.ContainsKey(trimmed))
                    {
                        combined[trimmed] = new HealerScoreEntry
                        {
                            HealerName = trimmed,
                            Points = 0,
                            TotalCasts = 0
                        };
                    }
                }
            }

            foreach (var kvp in scores)
            {
                combined[kvp.Key] = new HealerScoreEntry
                {
                    HealerName = kvp.Value.HealerName,
                    Points = kvp.Value.Points,
                    TotalCasts = kvp.Value.TotalCasts
                };
            }

            var sorted = combined.Values
                .OrderByDescending(e => e.Points)
                .ThenByDescending(e => e.TotalCasts)
                .ThenBy(e => e.HealerName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (int i = 0; i < sorted.Count; i++)
            {
                sorted[i].Rank = i + 1;
            }

            return sorted;
        }

        public string ExportOneLine(IEnumerable<string>? configuredHealers = null)
        {
            var board = GetScoreboard(configuredHealers)
                .Where(e => e.TotalCasts > 0 || e.Points > 0)
                .ToList();

            if (board.Count == 0)
            {
                board = GetScoreboard(configuredHealers);
            }

            if (board.Count == 0)
                return "";

            var parts = board.Select(e => $"{e.HealerName}: {e.Points} ({e.AccuracyText})");
            return "/rs Perfect CH Scoreboard: " + string.Join(", ", parts);
        }

        public void Reset()
        {
            sessionStart = GetSessionStartForTime(DateTime.Now);
            scores.Clear();
            SaveToDisk();
            ScoresChanged?.Invoke(this, EventArgs.Empty);
        }

        private static DateTime TruncateToSecond(DateTime dt)
        {
            return new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second, dt.Kind);
        }

        private void LoadFromDisk()
        {
            try
            {
                if (!File.Exists(storageFilePath))
                    return;

                string json = File.ReadAllText(storageFilePath);
                var persisted = JsonSerializer.Deserialize<PersistedScoreSession>(json);
                if (persisted == null)
                    return;

                // Only restore if persisted session belongs to the current 1:00 PM window
                var currentWindowStart = GetSessionStartForTime(DateTime.Now);
                if (persisted.SessionStart >= currentWindowStart)
                {
                    sessionStart = persisted.SessionStart;
                    scores.Clear();
                    foreach (var entry in persisted.Entries)
                    {
                        if (!string.IsNullOrWhiteSpace(entry.HealerName))
                        {
                            scores[entry.HealerName] = entry;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[HealScoreTracker] Failed to load scores: {ex.Message}");
            }
        }

        private void SaveToDisk()
        {
            try
            {
                var persisted = new PersistedScoreSession
                {
                    SessionStart = sessionStart,
                    Entries = scores.Values.ToList()
                };
                string json = JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(storageFilePath, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[HealScoreTracker] Failed to save scores: {ex.Message}");
            }
        }
    }
}
