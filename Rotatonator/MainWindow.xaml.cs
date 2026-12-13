using System;
using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Win32;

namespace Rotatonator
{
    public partial class MainWindow : Window
    {

        private OverlayWindow? overlayWindow;
        private OverlayAnchor? overlayAnchor;
        private DDRGraphicalOverlay? ddrGraphicalOverlay;
        private LogMonitor? logMonitor;
        private RotationManager? rotationManager;
        private Point overlayPosition = new Point(100, 100);
        private AudioAlertConfig audioAlertConfig = new AudioAlertConfig();
        private double currentChainInterval = 6.0; // Seconds, in tenths
        private System.Windows.Threading.DispatcherTimer? autoDetectTimer;
        private readonly CloudSyncService cloudSyncService = new CloudSyncService();
        private readonly DiscordWebhookService discordWebhookService = new DiscordWebhookService();
        private readonly RespawnTimerService respawnTimerService = new RespawnTimerService();
        private readonly HealScoreTracker healScoreTracker = new HealScoreTracker();
        private bool isInitializing = true;
        private readonly HealTracker healTracker = new HealTracker();
        private HealTrackingSettings healTrackingSettings = new HealTrackingSettings();
        private bool isLoadingHealUi = false;
        private TextToSpeechService? healTts;

        private void UpdateLogMonitorUI(bool isMonitoring)
        {
            LogMonitorIndicator.Visibility = isMonitoring ? Visibility.Visible : Visibility.Collapsed;
            UpdateLogFileSize();
        }

        private void UpdateLogFileSize()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(LogFilePathTextBox.Text) && File.Exists(LogFilePathTextBox.Text))
                {
                    var fileInfo = new FileInfo(LogFilePathTextBox.Text);
                    double sizeMB = fileInfo.Length / (1024.0 * 1024.0);
                    LogFileSizeTextBlock.Text = $"{sizeMB:F2} MB";
                }
                else
                {
                    LogFileSizeTextBlock.Text = "";
                }
            }
            catch { LogFileSizeTextBlock.Text = ""; }
        }

        private void ArchiveLogButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(LogFilePathTextBox.Text) || !File.Exists(LogFilePathTextBox.Text))
                {
                    MessageBox.Show("No valid log file selected.", "Archive Log", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                string logPath = LogFilePathTextBox.Text;
                string dir = Path.GetDirectoryName(logPath) ?? "";
                string baseName = Path.GetFileNameWithoutExtension(logPath);
                string ext = Path.GetExtension(logPath);
                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string archiveName = $"{baseName}_archive_{timestamp}{ext}";
                string archivePath = Path.Combine(dir, archiveName);
                File.Copy(logPath, archivePath, true);
                // Truncate the original log
                using (var fs = new FileStream(logPath, FileMode.Truncate)) { }
                MessageBox.Show($"Log archived as:\n{archiveName}\nLog file truncated.", "Archive Log", MessageBoxButton.OK, MessageBoxImage.Information);
                UpdateLogFileSize();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to archive log: {ex.Message}", "Archive Log", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        public MainWindow()
        {
            InitializeComponent();

            // Load saved settings
            LoadSavedSettings();

            // Heal tracking voice alerts (work whether or not the overlay is open)
            healTracker.PatchCast += _ => { if (healTrackingSettings.AnnouncePatch) SayHealAlert("patch"); };
            healTracker.HotFading += _ => { if (healTrackingSettings.AnnounceHotFade) SayHealAlert("HoT fade"); };

            // Check if there is a more recently modified log file in the directory
            CheckForActiveCharacterChange();

            // Update log file size display on startup
            UpdateLogFileSize();

            // Listen for log file path changes to update size
            LogFilePathTextBox.TextChanged += (s, e) => UpdateLogFileSize();

            // Show anchor by default when overlay checkbox is checked (after main window is loaded)
            Loaded += (s, e) => ShowHideAnchor();

            // Start auto-detect timer to monitor directory for character switches (runs every 3 seconds)
            autoDetectTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            autoDetectTimer.Tick += (s, e) => { CheckForActiveCharacterChange(); UpdateHealTankStatus(); };
            autoDetectTimer.Start();

            // Wire up cloud sync service events
            cloudSyncService.ChainUpdatedFromCloud += OnChainUpdatedFromCloud;
            cloudSyncService.SyncStatusChanged += OnCloudSyncStatusChanged;
            ChainPrefixTextBox.TextChanged += (s, e) => { cloudSyncService.CurrentPrefix = ChainPrefixTextBox.Text.Trim(); UpdateHealEstimates(); };

            // Wire up respawn timer service
            discordWebhookService.RespawnTimerService = respawnTimerService;
            respawnTimerService.DiscordPostCallback = (msg) => discordWebhookService.PostRawToDiscordAsync(msg);
            respawnTimerService.TimersChanged += (s, e) => UpdateActiveTimersButton();
            respawnTimerService.TimerExpired += OnRespawnTimerExpired;

            // Wire up Perfect CH scoreboard
            healScoreTracker.ScoresChanged += (s, e) => RefreshScoreboardUI();
            ChainHealersTextBox.TextChanged += (s, e) => RefreshScoreboardUI();

            isInitializing = false;
            UpdateActiveTimersButton();
            RefreshScoreboardUI();
        }

        private void LoadSavedSettings()
        {
            var settings = SettingsManager.LoadSettings();
            
            // Load log file path
            if (!string.IsNullOrEmpty(settings.LogFilePath) && File.Exists(settings.LogFilePath))
            {
                LogFilePathTextBox.Text = settings.LogFilePath;
            }
            else
            {
                // Try to find EQ log directory if no saved path
                string? defaultLogDir = FindEQLogDirectoryPath();
                if (!string.IsNullOrEmpty(defaultLogDir))
                {
                    string? latest = GetLatestLogFileInDirectory(defaultLogDir);
                    if (!string.IsNullOrEmpty(latest))
                    {
                        LogFilePathTextBox.Text = latest;
                    }
                }
            }
            
            // Auto-detect character name from log filename
            if (!string.IsNullOrEmpty(LogFilePathTextBox.Text))
            {
                string? detectedName = ExtractCharacterNameFromLogPath(LogFilePathTextBox.Text);
                if (!string.IsNullOrEmpty(detectedName))
                {
                    PlayerNameTextBox.Text = detectedName;
                }
                else if (!string.IsNullOrEmpty(settings.PlayerName))
                {
                    PlayerNameTextBox.Text = settings.PlayerName;
                }
            }
            else if (!string.IsNullOrEmpty(settings.PlayerName))
            {
                PlayerNameTextBox.Text = settings.PlayerName;
            }
            
            // Load other settings
            if (!string.IsNullOrEmpty(settings.ChainHealers))
                ChainHealersTextBox.Text = settings.ChainHealers;
            
            ChainPrefixTextBox.Text = settings.ChainPrefix;
            currentChainInterval = settings.ChainInterval > 0
                ? RoundToTenth(Math.Clamp(settings.ChainInterval, MinChainInterval, MaxChainInterval))
                : 6.0;
            UpdateChainIntervalDisplay();
            VisualAlertsCheckBox.IsChecked = settings.EnableVisualAlerts;
            DisableBlinkingCheckBox.IsChecked = settings.DisableBlinking;
            MinHealBarsTextBox.Text = Math.Clamp(settings.MinHealBars, 0, 8).ToString();
            AudioBeepCheckBox.IsChecked = settings.EnableAudioBeep;
            DDRModeCheckBox.IsChecked = settings.EnableDDRMode;
            DDRSillyModeCheckBox.IsChecked = settings.EnableDDRSillyMode;

            // Load cloud sync and chain updated sound settings
            CloudSyncCheckBox.IsChecked = settings.EnableCloudSync;
            cloudSyncService.IsEnabled = settings.EnableCloudSync;
            if (!string.IsNullOrEmpty(settings.CloudSyncUrl) && !settings.CloudSyncUrl.StartsWith("https://rotatonator.vercel.app", StringComparison.OrdinalIgnoreCase))
            {
                CloudSyncUrlTextBox.Text = settings.CloudSyncUrl;
                cloudSyncService.BaseUrl = settings.CloudSyncUrl;
            }
            else
            {
                CloudSyncUrlTextBox.Text = "https://rotatonator-web.vercel.app/";
                cloudSyncService.BaseUrl = "https://rotatonator-web.vercel.app/";
            }
            PlaySoundOnChainUpdateCheckBox.IsChecked = settings.PlaySoundOnChainUpdate;
            SoundService.PlaySoundOnChainUpdate = settings.PlaySoundOnChainUpdate;
            cloudSyncService.CurrentPrefix = settings.ChainPrefix;
            if (settings.EnableCloudSync)
            {
                cloudSyncService.StartPolling();
            }

            // Load Discord webhook settings
            DiscordWebhookUrlTextBox.Text = settings.DiscordWebhookUrl ?? "";
            discordWebhookService.WebhookUrl = settings.DiscordWebhookUrl ?? "";
            PublishPvpToDiscordCheckBox.IsChecked = settings.PublishPvpToDiscord;
            discordWebhookService.PublishPvp = settings.PublishPvpToDiscord;
            PublishRaidKillsToDiscordCheckBox.IsChecked = settings.PublishRaidKillsToDiscord;
            discordWebhookService.PublishRaidKills = settings.PublishRaidKillsToDiscord;
            EnableRaidRespawnTimersCheckBox.IsChecked = settings.EnableRaidRespawnTimers;
            respawnTimerService.IsEnabled = settings.EnableRaidRespawnTimers;
            
            // Load patch heal / HoT tracking settings
            healTrackingSettings = settings.HealTracking ?? new HealTrackingSettings();
            LoadHealTrackingUI();

            // Load audio alert config
            if (settings.AudioAlerts != null)
            {
                audioAlertConfig = settings.AudioAlerts;
            }
            
            // Sync the old audio beep checkbox with the new config location
            if (settings.AudioAlerts != null)
            {
                AudioBeepCheckBox.IsChecked = settings.AudioAlerts.EnableAudioBeep;
            }
            else if (settings.EnableAudioBeep)
            {
                // Migrate old setting to new location
                audioAlertConfig.EnableAudioBeep = settings.EnableAudioBeep;
                AudioBeepCheckBox.IsChecked = settings.EnableAudioBeep;
            }
        }

        private static string? ExtractCharacterNameFromLogPath(string logPath)
        {
            if (string.IsNullOrWhiteSpace(logPath))
                return null;

            if (!logPath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                return null;

            string filename = Path.GetFileNameWithoutExtension(logPath);
            if (!filename.StartsWith("eqlog_", StringComparison.OrdinalIgnoreCase))
                return null;

            // Exclude archive and backup files
            if (filename.Contains("_archive_", StringComparison.OrdinalIgnoreCase) ||
                filename.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                return null;

            string withoutPrefix = filename.Substring(6);
            string[] parts = withoutPrefix.Split('_');
            if (parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]))
            {
                return parts[0];
            }

            return null;
        }

        private static string? FindEQLogDirectoryPath()
        {
            string[] possiblePaths = new[]
            {
                @"C:\EverQuest\Logs",
                @"C:\Program Files (x86)\Sony\EverQuest\Logs",
                @"C:\Program Files\Sony\EverQuest\Logs",
                @"C:\Games\EverQuest\Logs",
                @"C:\Sony\EverQuest\Logs",
                @"D:\EverQuest\Logs",
                @"D:\Games\EverQuest\Logs"
            };

            foreach (var path in possiblePaths)
            {
                if (Directory.Exists(path))
                {
                    return path;
                }
            }

            return null;
        }

        private string? GetCurrentLogDirectory()
        {
            string currentText = LogFilePathTextBox.Text?.Trim() ?? "";
            if (!string.IsNullOrEmpty(currentText))
            {
                string? dir = Path.GetDirectoryName(currentText);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    return dir;
            }

            var settings = SettingsManager.LoadSettings();
            if (!string.IsNullOrEmpty(settings.LogFilePath))
            {
                string? dir = Path.GetDirectoryName(settings.LogFilePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    return dir;
            }

            return FindEQLogDirectoryPath();
        }

        private static string? GetLatestLogFileInDirectory(string directoryPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
                    return null;

                var dirInfo = new DirectoryInfo(directoryPath);
                var files = dirInfo.GetFiles("eqlog_*.txt");

                var latestFile = files
                    .Where(f => !f.Name.Contains("_archive_", StringComparison.OrdinalIgnoreCase) &&
                                !f.Name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrEmpty(ExtractCharacterNameFromLogPath(f.FullName)))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();

                return latestFile?.FullName;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AutoDetect] Error finding latest log: {ex.Message}");
                return null;
            }
        }

        private void CheckForActiveCharacterChange()
        {
            string? logDir = GetCurrentLogDirectory();
            if (string.IsNullOrEmpty(logDir))
                return;

            string? latestLogFile = GetLatestLogFileInDirectory(logDir);
            if (string.IsNullOrEmpty(latestLogFile))
                return;

            string currentLogFile = LogFilePathTextBox.Text?.Trim() ?? "";

            if (!string.Equals(latestLogFile, currentLogFile, StringComparison.OrdinalIgnoreCase))
            {
                SwitchActiveCharacter(latestLogFile);
            }
        }

        private void SwitchActiveCharacter(string newLogPath)
        {
            string? newCharName = ExtractCharacterNameFromLogPath(newLogPath);
            if (string.IsNullOrWhiteSpace(newCharName))
                return;

            System.Diagnostics.Debug.WriteLine($"[AutoDetect] Switching active character to {newCharName} ({newLogPath})");

            LogFilePathTextBox.Text = newLogPath;
            PlayerNameTextBox.Text = newCharName;
            UpdateLogFileSize();
            LoadHealTrackingUI();

            if (logMonitor != null && rotationManager != null)
            {
                // Stop previous log monitoring
                logMonitor.Stop();

                // Update rotation manager player name and reset any active turn alerts
                rotationManager.Config.PlayerName = newCharName;
                rotationManager.ResetPlayerTurn();

                // Start new log monitor for the new character's log file
                logMonitor = new LogMonitor(newLogPath, rotationManager);
                logMonitor.HealTracker = healTracker;
                logMonitor.PvpEventDetected += OnPvpEventDetected;
                logMonitor.RaidKillEventDetected += OnRaidKillEventDetected;
                logMonitor.Start();

                // Reset overlay alerts and update overlay title/position
                overlayWindow?.ResetAlerts();
                overlayWindow?.UpdateChainInfo();

                // Save updated settings
                SaveCurrentSettings();

                int playerPos = rotationManager.GetPlayerPosition();
                if (playerPos >= 0)
                {
                    StatusTextBlock.Text = $"Active character changed to {newCharName}. Monitoring active (Position: {playerPos + 1} of {rotationManager.Config.Healers.Count}).";
                    StatusTextBlock.Foreground = System.Windows.Media.Brushes.LimeGreen;
                }
                else
                {
                    StatusTextBlock.Text = $"Active character changed to {newCharName}. Monitoring active (Not in healer chain).";
                    StatusTextBlock.Foreground = System.Windows.Media.Brushes.LightSkyBlue;
                }
            }
            else
            {
                SaveCurrentSettings();
                StatusTextBlock.Text = $"Active character detected: {newCharName}. Ready to start.";
                StatusTextBlock.Foreground = System.Windows.Media.Brushes.LimeGreen;
            }
        }

        private void BrowseLogButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Filter = "EverQuest Log Files (eqlog_*.txt)|eqlog_*.txt|All Files (*.*)|*.*",
                Title = "Select EverQuest Log File"
            };

            if (dialog.ShowDialog() == true)
            {
                SwitchActiveCharacter(dialog.FileName);
            }
        }

        private const double MinChainInterval = 1.0;
        private const double MaxChainInterval = 10.0;
        private const double ChainIntervalStep = 0.1;

        /// <summary>Rounds a chain interval to tenths of a second.</summary>
        private static double RoundToTenth(double seconds) => Math.Round(seconds * 10, MidpointRounding.AwayFromZero) / 10;

        /// <summary>Formats a chain interval with one decimal, always using '.' (also used in set_delay exports).</summary>
        private static string FormatInterval(double seconds) =>
            RoundToTenth(seconds).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

        private void UpdateChainIntervalDisplay()
        {
            if (ChainIntervalLabel != null)
            {
                ChainIntervalLabel.Text = FormatInterval(currentChainInterval);
            }
        }

        private void SetChainInterval(double seconds)
        {
            double value = RoundToTenth(Math.Clamp(seconds, MinChainInterval, MaxChainInterval));
            bool changed = Math.Abs(value - currentChainInterval) > 0.001;
            currentChainInterval = value;
            UpdateChainIntervalDisplay();
            if (changed)
                ExportDelayOnly();
        }

        private void DecreaseDelayButton_Click(object sender, RoutedEventArgs e)
        {
            SetChainInterval(currentChainInterval - ChainIntervalStep);
        }

        private void IncreaseDelayButton_Click(object sender, RoutedEventArgs e)
        {
            SetChainInterval(currentChainInterval + ChainIntervalStep);
        }

        /// <summary>
        /// Applies a typed interval (e.g. "4.5" or "4,5"); an invalid entry reverts to the current value.
        /// </summary>
        private void ApplyTypedChainInterval()
        {
            string text = (ChainIntervalLabel.Text ?? "").Trim().TrimEnd('s', 'S').Trim().Replace(',', '.');
            if (double.TryParse(text, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out double typed) && typed > 0)
            {
                SetChainInterval(typed);
            }
            else
            {
                UpdateChainIntervalDisplay();
            }
        }

        private void ChainIntervalLabel_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                ApplyTypedChainInterval();
                e.Handled = true;
            }
        }

        private void ChainIntervalLabel_LostFocus(object sender, RoutedEventArgs e)
        {
            ApplyTypedChainInterval();
        }

        private void CopyToClipboardWithFeedback(string textToCopy, string label)
        {
            Clipboard.SetText(textToCopy);
            try
            {
                System.Media.SystemSounds.Asterisk.Play();
            }
            catch
            {
                // Ignore if system sound fails
            }

            if (ClipboardOutputTextBox != null)
            {
                ClipboardOutputTextBox.Text = textToCopy;
            }
            if (StatusTextBlock != null)
            {
                StatusTextBlock.Text = $"✓ {label} copied to clipboard ({DateTime.Now:HH:mm:ss})";
                StatusTextBlock.Foreground = System.Windows.Media.Brushes.LimeGreen;
            }
        }

        private void ShowExportError(string errorMessage)
        {
            try
            {
                System.Media.SystemSounds.Hand.Play();
            }
            catch { }

            if (StatusTextBlock != null)
            {
                StatusTextBlock.Text = $"⚠ {errorMessage}";
                StatusTextBlock.Foreground = System.Windows.Media.Brushes.OrangeRed;
            }
        }

        private void ExportDelayOnly()
        {
            try
            {
                string delay = FormatInterval(currentChainInterval);
                string exportText = $"/rs Rotatonator set_delay: {delay} seconds.";
                CopyToClipboardWithFeedback(exportText, $"Delay ({delay}s)");
            }
            catch
            {
            }
        }

        private void ExportChainButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var healers = ChainHealersTextBox.Text
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(h => h.Trim())
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .ToList();

                if (healers.Count == 0)
                {
                    ShowExportError("No healers to export.");
                    return;
                }

                // Build export string: /rs Rotatonator set_chain: 111 Name1, 222 Name2, 333 Name3, set_delay: X
                var chainParts = new System.Text.StringBuilder();
                for (int i = 0; i < healers.Count; i++)
                {
                    if (i > 0) chainParts.Append(", ");
                    string position = PositionHelper.PositionToString(i + 1); // 111, 222, 333, ... AAA, BBB, etc.
                    chainParts.Append($"{position} {healers[i]}");
                }

                double delay = RoundToTenth(currentChainInterval);
                string exportText = $"/rs Rotatonator set_chain: {chainParts}, set_delay: {FormatInterval(delay)} seconds.";

                CopyToClipboardWithFeedback(exportText, "Chain configuration");

                // If Cloud Sync is enabled, push chain to the web API
                if (CloudSyncCheckBox.IsChecked == true)
                {
                    string prefix = ChainPrefixTextBox.Text.Trim();
                    string senderName = PlayerNameTextBox.Text.Trim();
                    _ = System.Threading.Tasks.Task.Run(async () =>
                    {
                        await cloudSyncService.PushChainAsync(prefix, healers, delay, senderName);
                    });
                }
            }
            catch (Exception ex)
            {
                ShowExportError($"Error exporting chain: {ex.Message}");
            }
        }

        private void ExportCHStringButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var playerName = PlayerNameTextBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(playerName))
                {
                    ShowExportError("Please enter or detect your character name first.");
                    return;
                }

                var healers = ChainHealersTextBox.Text
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(h => h.Trim())
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .ToList();

                if (healers.Count == 0)
                {
                    ShowExportError("No healers in the chain.");
                    return;
                }

                // Find player's position in the chain (1-based)
                int playerPosition = -1;
                for (int i = 0; i < healers.Count; i++)
                {
                    if (healers[i].Equals(playerName, StringComparison.OrdinalIgnoreCase))
                    {
                        playerPosition = i + 1;
                        break;
                    }
                }

                if (playerPosition == -1)
                {
                    ShowExportError($"Your character '{playerName}' is not in the healer list.");
                    return;
                }

                var prefix = ChainPrefixTextBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(prefix))
                {
                    ShowExportError("Please enter a chain prefix.");
                    return;
                }

                // Build standardized 3-character position string: 111, 222, 333, ... AAA, BBB
                string positionString = PositionHelper.PositionToString(playerPosition);

                // Build CH macro string
                string chString = $"/rs {prefix} {positionString} CH - %t - %n";

                CopyToClipboardWithFeedback(chString, "CH macro string");
            }
            catch (Exception ex)
            {
                ShowExportError($"Error exporting CH string: {ex.Message}");
            }
        }

        private void ExportAppendMacroButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var playerName = PlayerNameTextBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(playerName))
                {
                    ShowExportError("Please enter or detect your character name first.");
                    return;
                }

                var healers = ChainHealersTextBox.Text
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(h => h.Trim())
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .ToList();

                if (healers.Count == 0)
                {
                    ShowExportError("No healers in the chain.");
                    return;
                }

                int playerPosition = -1;
                for (int i = 0; i < healers.Count; i++)
                {
                    if (healers[i].Equals(playerName, StringComparison.OrdinalIgnoreCase))
                    {
                        playerPosition = i + 1;
                        break;
                    }
                }

                if (playerPosition == -1)
                {
                    ShowExportError($"Your character '{playerName}' is not in the healer list.");
                    return;
                }

                string appendMacro = $"rotat:{playerPosition}, %t";
                CopyToClipboardWithFeedback(appendMacro, "Append macro");
            }
            catch (Exception ex)
            {
                ShowExportError($"Error exporting append macro: {ex.Message}");
            }
        }

        private void ConfigAudioAlertsButton_Click(object sender, RoutedEventArgs e)
        {
            HideDDROverlayForDialog();
            
            var dialog = new AudioAlertConfigDialog(audioAlertConfig);
            if (dialog.ShowDialog() == true)
            {
                audioAlertConfig = dialog.Config;
                
                // Update rotation manager if it's running
                if (rotationManager != null)
                {
                    rotationManager.Config.AudioAlerts = audioAlertConfig;
                }
                
                SaveCurrentSettings();
            }
            
            RestoreDDROverlayAfterDialog();
        }

        private void DDRModeCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            // When DDR mode is enabled, hide classic overlay and show DDR overlay
            // When DDR mode is disabled, show classic overlay and hide DDR overlay
            
            bool enableDDR = DDRModeCheckBox.IsChecked == true;
            
            if (enableDDR && rotationManager != null)
            {
                // Hide classic overlay
                if (overlayWindow != null)
                {
                    overlayWindow.Visibility = Visibility.Collapsed;
                }
                
                // Show DDR overlay
                if (ddrGraphicalOverlay == null)
                {
                    var ddrAudio = overlayWindow?.GetDDRAudioService();
                    var scoreTracker = overlayWindow?.GetDDRScoreTracker();
                    ddrGraphicalOverlay = new DDRGraphicalOverlay(rotationManager, ddrAudio, scoreTracker);
                    ddrGraphicalOverlay.Show();
                }
                else
                {
                    ddrGraphicalOverlay.Visibility = Visibility.Visible;
                }
            }
            else
            {
                // Hide DDR overlay
                if (ddrGraphicalOverlay != null)
                {
                    ddrGraphicalOverlay.Visibility = Visibility.Collapsed;
                }
                
                // Show classic overlay if monitoring is active and not in DDR mode
                if (overlayWindow != null && DDRModeCheckBox.IsChecked != true)
                {
                    overlayWindow.Visibility = Visibility.Visible;
                }
            }
        }

        private void ShowHideAnchor()
        {
            bool isMonitoring = logMonitor != null;
            
            // Show anchor when monitoring hasn't started yet
            if (!isMonitoring)
            {
                if (overlayAnchor == null)
                {
                    overlayAnchor = new OverlayAnchor();
                    overlayAnchor.SetPosition(overlayPosition);
                    overlayAnchor.Closed += (s, e) =>
                    {
                        if (overlayAnchor != null)
                        {
                            overlayPosition = overlayAnchor.GetPosition();
                        }
                    };
                }
                overlayAnchor.Show();
            }
            else
            {
                if (overlayAnchor != null)
                {
                    overlayPosition = overlayAnchor.GetPosition();
                    overlayAnchor.Close();
                    overlayAnchor = null;
                }
            }
        }

        private void StartButton_Click(object sender, RoutedEventArgs e)
        {
            UpdateLogMonitorUI(true);
            // Check if we're refreshing settings vs starting fresh
            bool isRefresh = rotationManager != null && logMonitor != null;

            // Validate inputs
            if (string.IsNullOrWhiteSpace(LogFilePathTextBox.Text) || !File.Exists(LogFilePathTextBox.Text))
            {
                MessageBox.Show("Please select a valid EverQuest log file.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (string.IsNullOrWhiteSpace(ChainHealersTextBox.Text))
            {
                MessageBox.Show("Please enter healer names for the rotation chain.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // Parse healers
            var healers = ChainHealersTextBox.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(h => h.Trim())
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .ToList();

            if (healers.Count < 2)
            {
                MessageBox.Show("Please enter at least 2 healers in the rotation.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string playerName = PlayerNameTextBox.Text.Trim();
            // Player name is optional - tanks/raid leaders can monitor without being in chain

            try
            {
                var config = new RotationConfig
                {
                    Healers = healers,
                    PlayerName = playerName,
                    ChainPrefix = ChainPrefixTextBox.Text.Trim(),
                    ChainInterval = TimeSpan.FromSeconds(currentChainInterval),
                    EnableVisualAlerts = VisualAlertsCheckBox.IsChecked ?? false,
                    DisableBlinking = DisableBlinkingCheckBox.IsChecked ?? false,
                    MinHealBars = ReadMinHealBars(),
                    EnableAudioBeep = AudioBeepCheckBox.IsChecked ?? false,
                    EnableAutoCast = AutoCastCheckBox.IsChecked ?? false,
                    CastHotkey = HotkeyTextBox.Text,
                    AudioAlerts = audioAlertConfig,
                    EnableDDRMode = DDRModeCheckBox.IsChecked ?? false,
                    EnableDDRSillyMode = DDRSillyModeCheckBox.IsChecked ?? false
                };

                if (isRefresh)
                {
                    // Update existing rotation manager config (we know it's not null because isRefresh checks this)
                    rotationManager!.Config.Healers = config.Healers;
                    rotationManager.Config.PlayerName = config.PlayerName;
                    rotationManager.Config.ChainPrefix = config.ChainPrefix;
                    rotationManager.Config.ChainInterval = config.ChainInterval;
                    rotationManager.Config.EnableVisualAlerts = config.EnableVisualAlerts;
                    rotationManager.Config.DisableBlinking = config.DisableBlinking;
                    rotationManager.Config.MinHealBars = config.MinHealBars;
                    rotationManager.Config.EnableAudioBeep = config.EnableAudioBeep;
                    rotationManager.Config.EnableAutoCast = config.EnableAutoCast;
                    rotationManager.Config.CastHotkey = config.CastHotkey;
                    rotationManager.Config.AudioAlerts = audioAlertConfig;
                    rotationManager.Config.EnableDDRMode = DDRModeCheckBox.IsChecked ?? false;
                    rotationManager.Config.EnableDDRSillyMode = DDRSillyModeCheckBox.IsChecked ?? false;

                    // Save settings
                    SaveCurrentSettings();

                    // Update overlay if it exists
                    overlayWindow?.UpdateChainInfo();

                    StatusTextBlock.Text = $"Settings refreshed. Position in chain: {rotationManager.GetPlayerPosition() + 1} of {healers.Count}";
                    StatusTextBlock.Foreground = System.Windows.Media.Brushes.LimeGreen;
                    return;
                }

                // Create rotation manager (first time start)
                rotationManager = new RotationManager(config, healScoreTracker);

                // Subscribe to chain import events
                rotationManager.ChainImported += OnChainImported;

                // Hide anchor and save position
                if (overlayAnchor != null)
                {
                    overlayPosition = overlayAnchor.GetPosition();
                    overlayAnchor.Close();
                    overlayAnchor = null;
                }

                // Always create classic overlay (needed for DDR audio/score services)
                overlayWindow = new OverlayWindow(rotationManager, healTracker);
                overlayWindow.ShowHealStrip = healTrackingSettings.Enabled;
                overlayWindow.Left = overlayPosition.X;
                overlayWindow.Top = overlayPosition.Y;
                
                // Show classic overlay only if DDR mode is OFF
                if (DDRModeCheckBox.IsChecked != true)
                {
                    overlayWindow.Show();
                }
                else if (DDRModeCheckBox.IsChecked == true)
                {
                    // Don't show classic overlay when DDR mode is enabled
                    // But we still need to create it for the audio/score services
                    overlayWindow.Visibility = Visibility.Hidden;
                }

                // Create DDR graphical overlay if enabled
                if (DDRModeCheckBox.IsChecked == true)
                {
                    var ddrAudio = overlayWindow?.GetDDRAudioService();
                    var scoreTracker = overlayWindow?.GetDDRScoreTracker();
                    ddrGraphicalOverlay = new DDRGraphicalOverlay(rotationManager, ddrAudio, scoreTracker);
                    ddrGraphicalOverlay.Show();
                }

                // Start log monitoring
                logMonitor = new LogMonitor(LogFilePathTextBox.Text, rotationManager);
                logMonitor.HealTracker = healTracker;
                logMonitor.PvpEventDetected += OnPvpEventDetected;
                logMonitor.RaidKillEventDetected += OnRaidKillEventDetected;
                logMonitor.Start();

                // Save settings
                SaveCurrentSettings();

                StartButton.Content = "Refresh Settings";
                StartButton.IsEnabled = true;
                StopButton.IsEnabled = true;
                StatusTextBlock.Text = $"Monitoring active. Position in chain: {rotationManager.GetPlayerPosition() + 1} of {healers.Count}";
                StatusTextBlock.Foreground = System.Windows.Media.Brushes.LimeGreen;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error starting monitoring: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            StopMonitoring();
        }

        private void StopMonitoring()
        {
            UpdateLogMonitorUI(false);
            UpdateLogFileSize();
            logMonitor?.Stop();
            logMonitor = null;

            if (overlayWindow != null)
            {
                overlayPosition = new Point(overlayWindow.Left, overlayWindow.Top);
                overlayWindow.Close();
                overlayWindow = null;
            }

            if (ddrGraphicalOverlay != null)
            {
                // Stop all audio before closing
                ddrGraphicalOverlay.StopAllAudio();
                ddrGraphicalOverlay.Close();
                ddrGraphicalOverlay = null;
            }

            rotationManager = null;

            StartButton.Content = "Start Monitoring";
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            StatusTextBlock.Text = "Monitoring stopped.";
            StatusTextBlock.Foreground = System.Windows.Media.Brushes.Orange;
            
            // Show anchor again if overlay is enabled
            ShowHideAnchor();
        }

        protected override void OnClosed(EventArgs e)
        {
            autoDetectTimer?.Stop();
            cloudSyncService.Dispose();
            discordWebhookService.Dispose();
            respawnTimerService.Dispose();
            StopMonitoring();
            overlayAnchor?.Close();
            healTts?.Dispose();
            healTts = null;
            base.OnClosed(e);
        }

        private void OnChainImported(object? sender, ChainImportEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // Update UI with imported chain
                ChainHealersTextBox.Text = string.Join(Environment.NewLine, e.Healers);
                currentChainInterval = e.Delay;
                UpdateChainIntervalDisplay();
                
                // Save imported settings
                SaveCurrentSettings();

                // Play chain updated sound notification
                SoundService.PlayChainUpdatedSound();
                
                StatusTextBlock.Text = $"Chain imported! {e.Healers.Count} healers, {FormatInterval(e.Delay)}s interval. Monitoring restarted.";
                StatusTextBlock.Foreground = System.Windows.Media.Brushes.LimeGreen;
                
                // Update overlay if it exists
                overlayWindow?.UpdateChainInfo();
            });
        }

        private void OnChainUpdatedFromCloud(object? sender, ChainImportEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // Update UI with imported chain
                ChainHealersTextBox.Text = string.Join(Environment.NewLine, e.Healers);
                currentChainInterval = e.Delay;
                UpdateChainIntervalDisplay();

                // Update active rotation manager if running
                if (rotationManager != null)
                {
                    rotationManager.Config.Healers = e.Healers;
                    rotationManager.Config.ChainInterval = TimeSpan.FromSeconds(e.Delay);
                }
                
                // Save imported settings
                SaveCurrentSettings();

                // Play chain updated sound notification
                SoundService.PlayChainUpdatedSound();
                
                StatusTextBlock.Text = $"Cloud chain update received! {e.Healers.Count} healers, {FormatInterval(e.Delay)}s interval.";
                StatusTextBlock.Foreground = System.Windows.Media.Brushes.DeepSkyBlue;
                
                // Update overlay if it exists
                overlayWindow?.UpdateChainInfo();
            });
        }

        private void OnCloudSyncStatusChanged(object? sender, string status)
        {
            Dispatcher.Invoke(() =>
            {
                Console.WriteLine($"[CloudSync] {status}");
                StatusTextBlock.Text = status;
                if (status.Contains("fail", StringComparison.OrdinalIgnoreCase) || status.Contains("error", StringComparison.OrdinalIgnoreCase))
                {
                    StatusTextBlock.Foreground = System.Windows.Media.Brushes.OrangeRed;
                }
                else
                {
                    StatusTextBlock.Foreground = System.Windows.Media.Brushes.DeepSkyBlue;
                }
            });
        }

        private void CloudSyncCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (isInitializing) return;

            bool isChecked = CloudSyncCheckBox.IsChecked == true;
            cloudSyncService.IsEnabled = isChecked;
            cloudSyncService.CurrentPrefix = ChainPrefixTextBox?.Text?.Trim() ?? "D&D";
            cloudSyncService.BaseUrl = CloudSyncUrlTextBox?.Text?.Trim() ?? "https://rotatonator-web.vercel.app/";
            if (isChecked)
            {
                cloudSyncService.StartPolling();
            }
            else
            {
                cloudSyncService.StopPolling();
            }
            SaveCurrentSettings();
        }

        private void PlaySoundOnChainUpdateCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (isInitializing) return;

            SoundService.PlaySoundOnChainUpdate = PlaySoundOnChainUpdateCheckBox.IsChecked == true;
            SaveCurrentSettings();
        }

        private void DisableBlinkingCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (isInitializing) return;

            // Apply immediately to a running rotation so the overlay stops (or resumes) blinking live
            if (rotationManager != null)
                rotationManager.Config.DisableBlinking = DisableBlinkingCheckBox.IsChecked == true;
            SaveCurrentSettings();
        }

        /// <summary>Reads the "always show N heal bars" box, clamped to 0-8 (blank or invalid = 0).</summary>
        private int ReadMinHealBars()
        {
            if (MinHealBarsTextBox == null) return 0;
            return int.TryParse(MinHealBarsTextBox.Text.Trim(), out int n) ? Math.Clamp(n, 0, 8) : 0;
        }

        private void MinHealBarsTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (isInitializing || MinHealBarsTextBox == null) return;

            int bars = ReadMinHealBars();
            // Snap the box to the clamped value when the user types something out of range (e.g. 9)
            if (MinHealBarsTextBox.Text.Trim().Length > 0 && MinHealBarsTextBox.Text.Trim() != bars.ToString())
            {
                MinHealBarsTextBox.Text = bars.ToString();
                MinHealBarsTextBox.CaretIndex = MinHealBarsTextBox.Text.Length;
                return; // the reassignment fires TextChanged again
            }

            if (rotationManager != null)
                rotationManager.Config.MinHealBars = bars;
            SaveCurrentSettings();
        }

        private void CloudSyncUrlTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (isInitializing) return;

            if (cloudSyncService != null && CloudSyncUrlTextBox != null)
            {
                cloudSyncService.BaseUrl = CloudSyncUrlTextBox.Text.Trim();
            }
            SaveCurrentSettings();
        }

        private void DiscordWebhookUrlTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (isInitializing) return;

            if (discordWebhookService != null && DiscordWebhookUrlTextBox != null)
            {
                discordWebhookService.WebhookUrl = DiscordWebhookUrlTextBox.Text.Trim();
            }
            SaveCurrentSettings();
        }

        private void PublishPvpToDiscordCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (isInitializing) return;

            if (discordWebhookService != null && PublishPvpToDiscordCheckBox != null)
            {
                discordWebhookService.PublishPvp = PublishPvpToDiscordCheckBox.IsChecked == true;
            }
            SaveCurrentSettings();
        }

        private void PublishRaidKillsToDiscordCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (isInitializing) return;

            if (discordWebhookService != null && PublishRaidKillsToDiscordCheckBox != null)
            {
                discordWebhookService.PublishRaidKills = PublishRaidKillsToDiscordCheckBox.IsChecked == true;
            }
            SaveCurrentSettings();
        }

        private async void TestDiscordWebhookButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(DiscordWebhookUrlTextBox.Text))
            {
                MessageBox.Show("Please enter a Discord Webhook URL first.", "Test Webhook", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            TestDiscordWebhookButton.IsEnabled = false;
            TestDiscordWebhookButton.Content = "Sending...";

            // Ensure service has latest webhook URL from text box
            discordWebhookService.WebhookUrl = DiscordWebhookUrlTextBox.Text.Trim();

            var (success, error) = await discordWebhookService.SendTestMessageAsync();

            TestDiscordWebhookButton.IsEnabled = true;
            TestDiscordWebhookButton.Content = "🔔 Test Webhook";

            if (success)
            {
                SoundService.PlayRaidKillAlertTones();
                MessageBox.Show("Discord test message sent successfully! Check your Discord channel.", "Webhook Test", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show($"Failed to send test message to Discord:\n\n{error}", "Webhook Test Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void EnableRaidRespawnTimersCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (isInitializing) return;

            if (respawnTimerService != null && EnableRaidRespawnTimersCheckBox != null)
            {
                respawnTimerService.IsEnabled = EnableRaidRespawnTimersCheckBox.IsChecked == true;
            }
            SaveCurrentSettings();
        }

        private void UpdateActiveTimersButton()
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (ViewActiveTimersButton != null && respawnTimerService != null)
                {
                    int activeCount = respawnTimerService.GetActiveTimers().Count;
                    ViewActiveTimersButton.Content = $"⏱️ Active Timers ({activeCount})";
                }
            });
        }

        private void OnRespawnTimerExpired(object? sender, ActiveRespawnTimer timer)
        {
            Dispatcher.InvokeAsync(() =>
            {
                StatusTextBlock.Text = $"⏰ Timer expired for {timer.MobName}! Follow-up alert dispatched to Discord ({DateTime.Now:HH:mm:ss})";
                StatusTextBlock.Foreground = System.Windows.Media.Brushes.Gold;
                UpdateActiveTimersButton();
            });
        }

        private void ViewActiveTimersButton_Click(object sender, RoutedEventArgs e)
        {
            var window = new ActiveTimersWindow(respawnTimerService)
            {
                Owner = this
            };
            window.ShowDialog();
            UpdateActiveTimersButton();
        }

        private void OnPvpEventDetected(object? sender, string line)
        {
            if (discordWebhookService.PublishPvp)
            {
                SoundService.PlayPvpAlertTone();
                _ = discordWebhookService.SendPvpEventAsync(line);
                Dispatcher.InvokeAsync(() =>
                {
                    StatusTextBlock.Text = $"[PVP] Event detected and dispatched to Discord ({DateTime.Now:HH:mm:ss})";
                    StatusTextBlock.Foreground = System.Windows.Media.Brushes.Yellow;
                });
            }
        }

        private void OnRaidKillEventDetected(object? sender, string line)
        {
            if (discordWebhookService.PublishRaidKills)
            {
                SoundService.PlayRaidKillAlertTones();
                _ = discordWebhookService.SendRaidKillEventAsync(line);
                Dispatcher.InvokeAsync(() =>
                {
                    StatusTextBlock.Text = $"[Raid Kill] Event detected and dispatched to Discord ({DateTime.Now:HH:mm:ss})";
                    StatusTextBlock.Foreground = System.Windows.Media.Brushes.Gold;
                });
            }
        }

        private void HideDDROverlayForDialog()
        {
            if (ddrGraphicalOverlay != null && ddrGraphicalOverlay.Visibility == Visibility.Visible)
            {
                ddrGraphicalOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private void RestoreDDROverlayAfterDialog()
        {
            if (ddrGraphicalOverlay != null && DDRModeCheckBox.IsChecked == true)
            {
                ddrGraphicalOverlay.Visibility = Visibility.Visible;
            }
        }
        
        private MessageBoxResult ShowMessageBox(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            HideDDROverlayForDialog();
            var result = MessageBox.Show(messageBoxText, caption, button, icon);
            RestoreDDROverlayAfterDialog();
            return result;
        }

        private void SaveCurrentSettings()
        {
            if (isInitializing) return;

            var settings = new AppSettings
            {
                LogFilePath = LogFilePathTextBox?.Text ?? "",
                PlayerName = PlayerNameTextBox?.Text ?? "",
                ChainHealers = ChainHealersTextBox?.Text ?? "",
                ChainPrefix = ChainPrefixTextBox?.Text ?? "D&D",
                ChainInterval = currentChainInterval,
                ShowOverlay = true,
                EnableVisualAlerts = VisualAlertsCheckBox?.IsChecked ?? true,
                DisableBlinking = DisableBlinkingCheckBox?.IsChecked ?? false,
                MinHealBars = ReadMinHealBars(),
                EnableAudioBeep = AudioBeepCheckBox?.IsChecked ?? false,
                AudioAlerts = audioAlertConfig,
                EnableDDRMode = DDRModeCheckBox?.IsChecked ?? false,
                EnableDDRSillyMode = DDRSillyModeCheckBox?.IsChecked ?? false,
                EnableCloudSync = CloudSyncCheckBox?.IsChecked ?? false,
                CloudSyncUrl = CloudSyncUrlTextBox?.Text?.Trim() ?? "https://rotatonator-web.vercel.app/",
                PlaySoundOnChainUpdate = PlaySoundOnChainUpdateCheckBox?.IsChecked ?? true,
                DiscordWebhookUrl = DiscordWebhookUrlTextBox?.Text?.Trim() ?? "",
                PublishPvpToDiscord = PublishPvpToDiscordCheckBox?.IsChecked ?? false,
                PublishRaidKillsToDiscord = PublishRaidKillsToDiscordCheckBox?.IsChecked ?? false,
                EnableRaidRespawnTimers = EnableRaidRespawnTimersCheckBox?.IsChecked ?? true,
                HealTracking = healTrackingSettings
            };
            
            SettingsManager.SaveSettings(settings);
        }

        private void MuteAudioButton_Click(object sender, RoutedEventArgs e)
        {
            // Toggle mute for both DDR overlay and audio service
            if (ddrGraphicalOverlay != null)
            {
                ddrGraphicalOverlay.ToggleMute();
            }
            
            // Also toggle mute for the overlay window's audio service
            if (overlayWindow != null)
            {
                var ddrAudio = overlayWindow.GetDDRAudioService();
                if (ddrAudio != null)
                {
                    ddrAudio.IsMuted = !ddrAudio.IsMuted;
                }
            }
            
            // Update button text
            bool isMuted = ddrGraphicalOverlay?.IsMuted ?? false;
            MuteAudioButton.Content = isMuted ? "🔇 Unmute Audio" : "🔊 Mute Audio";
        }
        
        private void ExportDDRScoresButton_Click(object sender, RoutedEventArgs e)
        {
            if (ddrGraphicalOverlay == null)
            {
                ShowExportError("DDR mode is not active.");
                return;
            }
            
            string scores = ddrGraphicalOverlay.ExportScores();
            if (string.IsNullOrEmpty(scores))
            {
                ShowExportError("No DDR scores to export yet.");
                return;
            }
            
            try
            {
                CopyToClipboardWithFeedback(scores, "DDR Scores");
            }
            catch (Exception ex)
            {
                ShowExportError($"Failed to copy to clipboard: {ex.Message}");
            }
        }
        
        private void ResetDDRScoresButton_Click(object sender, RoutedEventArgs e)
        {
            if (ddrGraphicalOverlay == null)
                return;
            
            ddrGraphicalOverlay.ResetScores();
        }

        private System.Collections.Generic.List<string> GetConfiguredHealerNames()
        {
            if (ChainHealersTextBox == null || string.IsNullOrWhiteSpace(ChainHealersTextBox.Text))
                return new System.Collections.Generic.List<string>();

            return ChainHealersTextBox.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(h => h.Trim())
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .ToList();
        }

        private void RefreshScoreboardUI()
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (ScoreboardItemsControl == null)
                    return;

                var configuredHealers = GetConfiguredHealerNames();
                var entries = healScoreTracker.GetScoreboard(configuredHealers);
                ScoreboardItemsControl.ItemsSource = entries;

                if (ScoreboardSessionTextBlock != null)
                {
                    var sessionStart = healScoreTracker.SessionStart;
                    var sessionEnd = sessionStart.AddHours(14); // 1:00 PM to 3:00 AM next day
                    ScoreboardSessionTextBlock.Text =
                        $"Perfect CH Window: {sessionStart:M/d h:mm tt} – {sessionEnd:M/d h:mm tt} (+1 pt when CH macro second == prev + delay)";
                }
            });
        }

        private void ExportScoreboardButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var configuredHealers = GetConfiguredHealerNames();
                string exportLine = healScoreTracker.ExportOneLine(configuredHealers);
                if (string.IsNullOrWhiteSpace(exportLine))
                {
                    ShowExportError("No scoreboard entries to export yet.");
                    return;
                }

                CopyToClipboardWithFeedback(exportLine, "Scoreboard");
            }
            catch (Exception ex)
            {
                ShowExportError($"Error exporting scoreboard: {ex.Message}");
            }
        }

        private void ResetScoreboardButton_Click(object sender, RoutedEventArgs e)
        {
            healScoreTracker.Reset();
            RefreshScoreboardUI();
            if (StatusTextBlock != null)
            {
                StatusTextBlock.Text = $"Scoreboard reset ({DateTime.Now:HH:mm:ss}).";
                StatusTextBlock.Foreground = System.Windows.Media.Brushes.Orange;
            }
        }

        // ===================== Patch Heal & HoT Tracking =====================

        private string CurrentProfileKey()
        {
            string name = PlayerNameTextBox?.Text?.Trim() ?? "";
            return string.IsNullOrEmpty(name) ? "_default" : name;
        }

        private HealerProfile GetOrCreateProfile()
        {
            string key = CurrentProfileKey();
            // JSON round-trips lose the case-insensitive comparer, so match keys manually
            var existingKey = healTrackingSettings.Profiles.Keys
                .FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (existingKey != null)
                return healTrackingSettings.Profiles[existingKey];

            var profile = new HealerProfile();
            healTrackingSettings.Profiles[key] = profile;
            return profile;
        }

        private void LoadHealTrackingUI()
        {
            if (PatchSpellComboBox == null) return;
            isLoadingHealUi = true;
            try
            {
                if (PatchSpellComboBox.ItemsSource == null) PatchSpellComboBox.ItemsSource = HealMacroBuilder.PatchSpells;
                if (HotSpellComboBox.ItemsSource == null) HotSpellComboBox.ItemsSource = HealMacroBuilder.HotSpells;

                var p = GetOrCreateProfile();
                string who = CurrentProfileKey() == "_default" ? "no character detected" : CurrentProfileKey();
                HealProfileHeaderTextBlock.Text = $"Macro builder ({who})";

                HealChannelTextBox.Text = p.Channel;
                PatchSpellComboBox.SelectedItem = HealMacroBuilder.GetPatchSpell(p.PatchSpellKey);
                HasteFocusComboBox.SelectedIndex = p.HasteFocusPct >= 30 ? 2 : p.HasteFocusPct >= 20 ? 1 : 0;
                BofaCheckBox.IsChecked = p.HasBofa;
                HotSpellComboBox.SelectedItem = HealMacroBuilder.GetHotSpell(p.HotKey);
                HotMaxAaCheckBox.IsChecked = p.HotMaxAa;
                HotFocusCheckBox.IsChecked = p.HotFocus;
                HealTrackingEnabledCheckBox.IsChecked = healTrackingSettings.Enabled;
                AnnouncePatchCheckBox.IsChecked = healTrackingSettings.AnnouncePatch;
                AnnounceHotFadeCheckBox.IsChecked = healTrackingSettings.AnnounceHotFade;
            }
            finally
            {
                isLoadingHealUi = false;
            }
            ApplyHealTrackingSettings();
            UpdateHealEstimates();
            UpdateHealTankStatus();
        }

        private void ReadHealTrackingUI()
        {
            healTrackingSettings.Enabled = HealTrackingEnabledCheckBox.IsChecked == true;
            healTrackingSettings.AnnouncePatch = AnnouncePatchCheckBox.IsChecked == true;
            healTrackingSettings.AnnounceHotFade = AnnounceHotFadeCheckBox.IsChecked == true;

            var p = GetOrCreateProfile();
            p.Channel = HealChannelTextBox.Text.Trim();
            if (PatchSpellComboBox.SelectedItem is PatchSpell patch) p.PatchSpellKey = patch.Key;
            p.HasteFocusPct = HasteFocusComboBox.SelectedItem is System.Windows.Controls.ComboBoxItem hi && int.TryParse(hi.Tag?.ToString(), out int haste) ? haste : 0;
            p.HasBofa = BofaCheckBox.IsChecked == true;
            if (HotSpellComboBox.SelectedItem is HotSpell hot) p.HotKey = hot.Key;
            p.HotMaxAa = HotMaxAaCheckBox.IsChecked == true;
            p.HotFocus = HotFocusCheckBox.IsChecked == true;
        }

        private void SayHealAlert(string text)
        {
            // Called from the log/timer threads; marshal so the synthesizer is created and used on one thread.
            Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    healTts ??= new TextToSpeechService();
                    healTts.Say(text);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[TTS] Heal alert failed: {ex.Message}");
                }
            });
        }

        private void ApplyHealTrackingSettings()
        {
            if (overlayWindow != null)
                overlayWindow.ShowHealStrip = healTrackingSettings.Enabled;
        }

        private string CurrentChainPrefix()
        {
            string prefix = ChainPrefixTextBox?.Text?.Trim() ?? "";
            return string.IsNullOrEmpty(prefix) ? "D&D" : prefix;
        }

        private void UpdateHealEstimates()
        {
            if (PatchEstimateTextBlock == null || HotEstimateTextBlock == null) return;
            var p = GetOrCreateProfile();
            string prefix = CurrentChainPrefix();

            var spell = HealMacroBuilder.GetPatchSpell(p.PatchSpellKey);
            string hasteNote = spell.Hasteable
                ? $"{HealMacroBuilder.TotalHastePct(p):0}% haste"
                : "not affected by haste";
            PatchEstimateTextBlock.Text =
                $"{HealMacroBuilder.FormatSeconds(HealMacroBuilder.PatchCastSec(p))}s cast ({hasteNote})\n{HealMacroBuilder.BuildPatchMacro(prefix, p)}";

            int ticks = HealMacroBuilder.HotTicks(p);
            HotEstimateTextBlock.Text =
                $"{ticks} ticks ({ticks * 6}s)\n{HealMacroBuilder.BuildHotMacro(prefix, p)}";
        }

        private void UpdateHealTankStatus()
        {
            if (HealTankStatusTextBlock == null) return;
            string? tank = healTracker.CurrentTank;
            HealTankStatusTextBlock.Text = tank != null ? $"Tank (last CH target): {tank}" : "Tank: waiting for a CH";
        }

        private void HealTrackingField_Changed(object sender, RoutedEventArgs e)
        {
            if (isLoadingHealUi || HealTrackingEnabledCheckBox == null || HotFocusCheckBox == null || HealChannelTextBox == null
                || AnnouncePatchCheckBox == null || AnnounceHotFadeCheckBox == null) return;
            ReadHealTrackingUI();
            ApplyHealTrackingSettings();
            UpdateHealEstimates();
            SaveCurrentSettings();
        }

        private void CopyPatchMacroButton_Click(object sender, RoutedEventArgs e)
        {
            ReadHealTrackingUI();
            CopyToClipboardWithFeedback(HealMacroBuilder.BuildPatchMacro(CurrentChainPrefix(), GetOrCreateProfile()), "Patch heal macro line");
        }

        private void CopyHotMacroButton_Click(object sender, RoutedEventArgs e)
        {
            ReadHealTrackingUI();
            CopyToClipboardWithFeedback(HealMacroBuilder.BuildHotMacro(CurrentChainPrefix(), GetOrCreateProfile()), "HoT macro line");
        }
    }
}
