using System.Collections.Generic;
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Rotatonator
{
    public class LogMonitor
    {
        // Buffer for recent log lines (timestamp, line)
        private readonly List<(DateTime timestamp, string line)> recentLogLines = new List<(DateTime, string)>();

        // Debug logging helper
        private void DebugLog(string msg)
        {
            System.Diagnostics.Debug.WriteLine($"[LogMonitor] {msg}");
        }
        private readonly string logFilePath;
        private readonly RotationManager rotationManager;
        private FileSystemWatcher? fileWatcher;
        private System.Threading.Timer? pollTimer;
        private StreamReader? logReader;

        // Backup poll interval in case FileSystemWatcher events are delayed or dropped
        // (common when another process, like EQ, keeps the log file open).
        private const int PollIntervalMs = 250;

        // Guards logReader itself (reading/closing). Never held while raising events,
        // so Stop() on the UI thread can't deadlock against a Dispatcher.Invoke in a handler.
        private readonly object readerLock = new object();

        // Ensures only one read-and-process pass runs at a time, so lines are handled
        // exactly once and in order. A caller that finds a pass in progress skips;
        // the running pass or the next poll tick picks up anything new.
        private readonly object processGate = new object();
        private long lastPosition = 0;

        // "Your spell is interrupted." / "Your casting is interrupted." (local player; "interruped" also accepted)
        private static readonly Regex YourSpellInterruptedRegex =
            new Regex(@"\bYour (?:spell|casting) is interrupt?ed", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private Regex? chainMessageRegex;
        private Regex? chainImportRegex;
        private Regex? appendMacroRegex;
        private Regex? otherInterruptedRegex;
        private Regex? healMessageRegex;

        public event EventHandler<string>? PvpEventDetected;

        /// <summary>Optional patch heal / HoT tracker fed from "&lt;prefix&gt; patch:/elixir:/q:" messages.</summary>
        public HealTracker? HealTracker { get; set; }

        // Sender is the first word after the timestamp: "Bob tells the raid, '...'", "Bob says, '...'", "You tell ..."
        private static readonly Regex SenderRegex = new Regex(@"^(?:\[[^\]]*\]\s+)?(?<who>[A-Za-z]+)\s", RegexOptions.Compiled);
        public event EventHandler<string>? RaidKillEventDetected;

        // EQ log format: [Day Mon DD HH:MM:SS YYYY] Message
        // Custom CH rotation format: [timestamp] CharacterName says, 'PREFIX ### CH ...'
        // Example: [Mon Jan 19 14:30:45 2026] Healer1 says, 'D&D 333 CH - %t - %n'
        // The position in chain is determined by how many times the digit repeats (1, 22, 333, 4444, etc.)
        // 
        // Import format: [timestamp] Someone tells the raid, 'Rotatonator set_chain: 111 Name1, 222 Name2, set_delay: 3'

        public LogMonitor(string logPath, RotationManager manager)
        {
            logFilePath = logPath;
            rotationManager = manager;
        }

        public void Start()
        {
            // Build regex pattern for detecting CH rotation messages using configured chain prefix.
            // This is tolerant to sanitized separators (e.g., "D&D" showing up as "D D" in some logs).
            string configuredPrefix = rotationManager.Config.ChainPrefix ?? string.Empty;
            string prefixPattern = BuildTolerantPrefixPattern(configuredPrefix);
            string pattern = $@"^\[.*?\]\s+.+?,\s+'{prefixPattern}\s+(?<pos>\d+|[A-Za-z]+)\s+CH(?:\s+-\s+(?<target>[^-]+))?";
            chainMessageRegex = new Regex(pattern, RegexOptions.Compiled | RegexOptions.IgnoreCase);

            // Patch heal / HoT messages share the chain prefix: "D&D patch:2.25 %t", "D&D elixir:7 %t", "D&D q:6 %t"
            healMessageRegex = string.IsNullOrWhiteSpace(configuredPrefix) ? null : HealMacroBuilder.BuildMessageRegex(prefixPattern);
            
            // Build regex for detecting chain import messages
            // Pattern: Rotatonator set_chain: 111 Name1, 222 Name2, set_delay: 4.5 seconds.
            // Also matches delay-only format: Rotatonator set_delay: 4.5 seconds.
            // The unit is optional and may be "seconds.", "seconds" or "second" (or absent: "set_delay: 3")
            chainImportRegex = new Regex(
                @"Rotatonator\s+(?:set_chain:\s*(.+?)\s*,\s*)?set_delay:\s*(\d+(?:\.\d+)?)(?:\s*seconds?\.?)?",
                RegexOptions.Compiled | RegexOptions.IgnoreCase
            );

            appendMacroRegex = new Regex(
                @"rotat:(\d+),\s*(\S+)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase
            );

            otherInterruptedRegex = new Regex(
                @"^(?:\[.*?\]\s+)?(?<healer>[A-Za-z]+)'s casting is interrupt?ed",
                RegexOptions.Compiled | RegexOptions.IgnoreCase
            );
            
            // Open log file and seek to end
            var fileStream = new FileStream(logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            lastPosition = fileStream.Length;
            fileStream.Seek(lastPosition, SeekOrigin.Begin);
            logReader = new StreamReader(fileStream);

            // Watch for changes
            fileWatcher = new FileSystemWatcher
            {
                Path = Path.GetDirectoryName(logFilePath) ?? "",
                Filter = Path.GetFileName(logFilePath),
                NotifyFilter = NotifyFilters.Size | NotifyFilters.LastWrite
            };

            fileWatcher.Changed += OnLogFileChanged;
            fileWatcher.EnableRaisingEvents = true;

            pollTimer = new System.Threading.Timer(_ => ReadNewLines(), null, PollIntervalMs, PollIntervalMs);
        }

        private static string BuildTolerantPrefixPattern(string configuredPrefix)
        {
            string trimmedPrefix = configuredPrefix.Trim();
            if (string.IsNullOrEmpty(trimmedPrefix))
            {
                return Regex.Escape(trimmedPrefix);
            }

            var chunks = Regex
                .Split(trimmedPrefix, @"[^A-Za-z0-9]+")
                .Where(chunk => !string.IsNullOrEmpty(chunk))
                .Select(Regex.Escape)
                .ToList();

            if (chunks.Count == 0)
            {
                return Regex.Escape(trimmedPrefix);
            }

            return string.Join(@"[^A-Za-z0-9]*", chunks);
        }

        private string? GetLocalPlayerName()
        {
            if (!string.IsNullOrWhiteSpace(rotationManager.Config.PlayerName))
            {
                return rotationManager.Config.PlayerName.Trim();
            }

            // Fallback: extract character name from log file path (eqlog_<CharName>_<Server>.txt)
            if (!string.IsNullOrWhiteSpace(logFilePath))
            {
                string filename = Path.GetFileNameWithoutExtension(logFilePath);
                if (filename.StartsWith("eqlog_", StringComparison.OrdinalIgnoreCase))
                {
                    string withoutPrefix = filename.Substring(6);
                    string[] parts = withoutPrefix.Split('_');
                    if (parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]))
                    {
                        return parts[0];
                    }
                }
            }

            return null;
        }

        private bool TryProcessHealChannelMessage(string line)
        {
            if (HealTracker == null || healMessageRegex == null) return false;

            var m = healMessageRegex.Match(line);
            if (!m.Success) return false;

            DateTime sentAt = DateTime.Now;
            int tsEnd = line.IndexOf(']');
            if (line.StartsWith("[") && tsEnd > 0 && DateTime.TryParse(line.Substring(1, tsEnd - 1), out var dt))
            {
                sentAt = dt;
            }

            string healer = "?";
            var senderMatch = SenderRegex.Match(line);
            if (senderMatch.Success)
            {
                healer = senderMatch.Groups["who"].Value;
                if (healer.Equals("You", StringComparison.OrdinalIgnoreCase))
                {
                    healer = GetLocalPlayerName() ?? "You";
                }
            }

            string kind = m.Groups["kind"].Value.ToLowerInvariant();
            string target = m.Groups["target"].Value;
            double value = HealMacroBuilder.ParseDouble(m.Groups["value"].Value);

            if (kind == "patch")
            {
                DebugLog($"Patch heal: {healer} -> {target} lands in {value}s");
                HealTracker.OnPatch(healer, target, value, sentAt);
            }
            else
            {
                int ticks = Math.Clamp((int)Math.Round(value), 1, 20);
                DebugLog($"HoT {kind}: {healer} -> {target} {ticks} ticks");
                HealTracker.OnHot(healer, target, kind, ticks, sentAt);
            }
            return true;
        }

        public void Stop()
        {
            pollTimer?.Dispose();
            pollTimer = null;

            if (fileWatcher != null)
            {
                fileWatcher.EnableRaisingEvents = false;
                fileWatcher.Dispose();
                fileWatcher = null;
            }

            lock (readerLock)
            {
                logReader?.Close();
                logReader = null;
            }
        }

        private void OnLogFileChanged(object sender, FileSystemEventArgs e)
        {
            ReadNewLines();
        }

        /// <summary>
        /// Reads and processes any lines appended since the last read. Called from both the
        /// FileSystemWatcher and the backup poll timer; safe to call from any thread.
        /// </summary>
        private void ReadNewLines()
        {
            if (!System.Threading.Monitor.TryEnter(processGate))
                return;

            try
            {
                var newLines = new List<(string line, DateTime? logTime)>();
                lock (readerLock)
                {
                    if (logReader == null) return;

                    // Skip the read entirely if the file hasn't grown
                    if (logReader.BaseStream.Length <= lastPosition) return;

                    string? line;
                    while ((line = logReader.ReadLine()) != null)
                    {
                        // Parse timestamp from log line (format: [Day Mon DD HH:MM:SS YYYY])
                        DateTime? logTime = null;
                        int tsEnd = line.IndexOf(']');
                        if (line.StartsWith("[") && tsEnd > 0)
                        {
                            string ts = line.Substring(1, tsEnd - 1);
                            if (DateTime.TryParse(ts, out var dt))
                                logTime = dt;
                        }
                        newLines.Add((line, logTime));
                    }
                    lastPosition = logReader.BaseStream.Position;
                }

                // Process outside readerLock (handlers may Dispatcher.Invoke to the UI thread),
                // but still inside processGate so lines are handled once and in order.
                // Add all new lines to buffer first
                foreach (var entry in newLines)
                {
                    // Always add the line to the buffer, use DateTime.Now if timestamp is missing
                    var ts = entry.logTime ?? DateTime.Now;
                    recentLogLines.Add((ts, entry.line));
                    // Only keep the last 1000 lines
                    if (recentLogLines.Count > 1000)
                    {
                        recentLogLines.RemoveRange(0, recentLogLines.Count - 1000);
                    }
                }
                // Now process all new lines
                foreach (var entry in newLines)
                {
                    ProcessLogLine(entry.line);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error reading log: {ex.Message}");
            }
            finally
            {
                System.Threading.Monitor.Exit(processGate);
            }
        }

        private void ProcessLogLine(string line)
        {
            try
            {
                // Check for PVP events (e.g. "[PVP] Caedis of <Haven> has died to...")
                if (line.Contains("[PVP]", StringComparison.OrdinalIgnoreCase))
                {
                    System.Diagnostics.Debug.WriteLine($"[LogMonitor] PVP event detected: {line}");
                    PvpEventDetected?.Invoke(this, line);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[LogMonitor] Error invoking PvpEventDetected: {ex}");
            }

            try
            {
                // Check for raid kill events (e.g. "Druzzil Ro tells the guild, '...' has killed ...")
                if (line.Contains("Druzzil Ro tells the guild", StringComparison.OrdinalIgnoreCase) ||
                    (line.Contains("tells the guild", StringComparison.OrdinalIgnoreCase) && line.Contains("has killed", StringComparison.OrdinalIgnoreCase)))
                {
                    System.Diagnostics.Debug.WriteLine($"[LogMonitor] Raid Kill event detected: {line}");
                    RaidKillEventDetected?.Invoke(this, line);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[LogMonitor] Error invoking RaidKillEventDetected: {ex}");
            }

            // Check for spell interrupt messages:
            // 1) "Your spell is interrupted." (local player)
            // 2) "<HealerName>'s casting is interrupted." (other healer in chain)
            // ("interruped" is also accepted.)
            if (YourSpellInterruptedRegex.IsMatch(line))
            {
                string? localPlayer = GetLocalPlayerName();
                if (!string.IsNullOrWhiteSpace(localPlayer))
                {
                    DebugLog($"Local player interrupt detected for {localPlayer}: {line}");
                    rotationManager.OnHealInterrupted(localPlayer);
                    HealTracker?.OnInterrupted(localPlayer);
                }
                return;
            }

            if (otherInterruptedRegex != null && line.Contains("casting is interrup", StringComparison.OrdinalIgnoreCase))
            {
                var interruptMatch = otherInterruptedRegex.Match(line);
                if (interruptMatch.Success)
                {
                    string interruptedHealer = interruptMatch.Groups["healer"].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(interruptedHealer))
                    {
                        DebugLog($"Healer interrupt detected for {interruptedHealer}: {line}");
                        rotationManager.OnHealInterrupted(interruptedHealer);
                        HealTracker?.OnInterrupted(interruptedHealer);
                    }
                    return;
                }
            }

            // Patch heal / HoT messages (any channel, identified by chain prefix + token).
            if (HealTracker != null && TryProcessHealChannelMessage(line))
            {
                return;
            }

            // Check for chain import message first
            if (chainImportRegex != null)
            {
                var importMatch = chainImportRegex.Match(line);
                if (importMatch.Success)
                {
                    string? chainData = importMatch.Groups[1].Success ? importMatch.Groups[1].Value : null;
                    string delayStr = importMatch.Groups[2].Value;
                    
                    // set_delay accepts tenths ("3" or "4.5")
                    if (double.TryParse(delayStr, System.Globalization.NumberStyles.Float,
                                        System.Globalization.CultureInfo.InvariantCulture, out double parsedDelay) &&
                        parsedDelay > 0)
                    {
                        double delay = Math.Round(parsedDelay, 1);
                        if (!string.IsNullOrEmpty(chainData))
                        {
                            // Full chain import with both chain and delay
                            rotationManager.OnChainImport(chainData, delay);
                        }
                        else
                        {
                            // Delay-only import - just update the delay
                            rotationManager.OnDelayOnlyImport(delay);
                        }
                        return;
                    }
                }
            }

            // Check for append macro format anywhere in the line: rotat:<number_in_chain>, <target>
            // If found, synthesize a normal CH macro line so it follows the exact same code path below.
            if (appendMacroRegex != null)
            {
                var appendMatch = appendMacroRegex.Match(line);
                if (appendMatch.Success)
                {
                    string positionStr = appendMatch.Groups[1].Value;
                    string targetName = appendMatch.Groups[2].Value;

                    if (int.TryParse(positionStr, out int position) && position > 0)
                    {
                        string repeatedPosition = PositionHelper.PositionToString(position);

                        string timestampPrefix = "";
                        int tsEnd = line.IndexOf(']');
                        if (line.StartsWith("[") && tsEnd > 0)
                        {
                            timestampPrefix = line.Substring(0, tsEnd + 1) + " ";
                        }

                        string chainPrefix = rotationManager.Config.ChainPrefix ?? string.Empty;
                        line = $"{timestampPrefix}You say, '{chainPrefix} {repeatedPosition} CH - {targetName} - %n'";
                    }
                }
            }
            
            if (chainMessageRegex == null) return;
            // Check for CH rotation message (e.g., "D&D 333 CH - Crunchzilla - 100%" or "D&D AAA CH - Target - 100%")
            var match = chainMessageRegex.Match(line);
            if (match.Success)
            {
                // Extract the position string (111, 222, AAA, BBB, etc.)
                string positionStr = match.Groups["pos"].Value;
                // Trim the message's closing quote when the target is the last field ("CH - Tank'")
                string targetName = match.Groups["target"].Success
                    ? match.Groups["target"].Value.Trim().TrimEnd('\'').Trim()
                    : "";

                int position = PositionHelper.StringToPosition(positionStr);

                string healerName;
                if (position > 0)
                {
                    // Valid position - look up healer name
                    int healerIndex = position - 1;
                    if (healerIndex >= 0 && healerIndex < rotationManager.Config.Healers.Count)
                    {
                        healerName = rotationManager.Config.Healers[healerIndex];
                    }
                    else
                    {
                        // Invalid position - show the position string itself
                        healerName = PositionHelper.GetInvalidPositionName(positionStr);
                    }
                }
                else
                {
                    // Invalid format - show the position string itself
                    healerName = PositionHelper.GetInvalidPositionName(positionStr);
                }

                // --- Out-of-sync macro adjustment logic ---
                DateTime macroTime = DateTime.Now;
                DateTime rawLogTime = macroTime;
                DateTime? presumedStart = null;
                // Try to parse macroTime from log line timestamp
                int tsEnd = line.IndexOf(']');
                if (line.StartsWith("[") && tsEnd > 0)
                {
                    string ts = line.Substring(1, tsEnd - 1);
                    if (DateTime.TryParse(ts, out var dt))
                    {
                        macroTime = dt;
                        rawLogTime = dt;
                    }
                }
                // Only adjust for healers in the chain
                if (rotationManager.Config.Healers.Contains(healerName))
                {
                    // Look back for "<HealerName> begins to cast a spell" or "You begin casting" if current player, only before macroTime
                    var castLine = recentLogLines
                        .Where(x => x.timestamp < macroTime)
                        .LastOrDefault(x =>
                            x.line.Contains($"{healerName} begins to cast a spell") ||
                            (rotationManager.Config.PlayerName.Trim().Equals(healerName.Trim(), StringComparison.OrdinalIgnoreCase) && x.line.Contains("You begin casting", StringComparison.OrdinalIgnoreCase)));

                    if (castLine.timestamp != default)
                    {
                        // Only adjust if macro is after presumed start and castLine is within 4 seconds
                        var nextFullSecond = castLine.timestamp.AddSeconds(1);
                        presumedStart = new DateTime(nextFullSecond.Year, nextFullSecond.Month, nextFullSecond.Day, nextFullSecond.Hour, nextFullSecond.Minute, nextFullSecond.Second, 0);
                        var lookbackSeconds = (macroTime - castLine.timestamp).TotalSeconds;
                        if (macroTime > presumedStart && lookbackSeconds <= 4.0)
                        {
                            DebugLog($"Adjusting macro time from {macroTime:HH:mm:ss.fff} to presumed start {presumedStart:HH:mm:ss.fff}");
                            macroTime = (DateTime)presumedStart;
                        }
                    }
                    else
                    {
                    }
                }

                HealTracker?.NoteChTarget(targetName);

                // NPC detection: if targetName contains a space, treat as NPC
                bool isNpcTarget = !string.IsNullOrWhiteSpace(targetName) && targetName.Contains(' ');
                var config = rotationManager.Config.AudioAlerts;
                if (isNpcTarget && config != null && config.AlertOnNpcCompleteHeal)
                {
                    // Use TTS to say "Bad target"
                    try
                    {
                        System.Speech.Synthesis.SpeechSynthesizer synth = new System.Speech.Synthesis.SpeechSynthesizer();
                        synth.SpeakAsync("Bad target");
                    }
                    catch { /* Ignore TTS errors */ }
                }

                // Pass adjusted macroTime and rawLogTime (exact second from log) to OnHealCast
                if (presumedStart.HasValue && macroTime == presumedStart.Value)
                {
                    rotationManager.OnHealCast(healerName, targetName, macroTime, rawLogTime);
                }
                else
                {
                    rotationManager.OnHealCast(healerName, targetName, null, rawLogTime);
                }
            }
        }
    }
}
