using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Rotatonator
{
    public partial class OverlayWindow : Window
    {
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int GWL_EXSTYLE = -20;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

        private readonly RotationManager rotationManager;
        private readonly DispatcherTimer updateTimer;
        private readonly ObservableCollection<HealTimerViewModel> activeHeals;
        private IntPtr hwnd;
        private DispatcherTimer? warningFlashTimer;
        private DispatcherTimer? castNowResetTimer;
        private DateTime lastHealTime = DateTime.MinValue;
        private DateTime? playerTurnDeadline; // When "YOU'RE NEXT!" reaches 0; null when no countdown is running
        private readonly TextToSpeechService ttsService;
        private readonly DDRScoreTracker ddrScoreTracker;
        private readonly DDRAudioService ddrAudioService;
        private readonly HealTracker? healTracker;

        /// <summary>Show the compact patch heal / HoT strip under the CH list.</summary>
        public bool ShowHealStrip { get; set; } = true;

        public OverlayWindow(RotationManager manager, HealTracker? tracker = null)
        {
            InitializeComponent();
            
            rotationManager = manager;
            healTracker = tracker;
            activeHeals = new ObservableCollection<HealTimerViewModel>();
            ActiveHealsItemsControl.ItemsSource = activeHeals;
            ttsService = new TextToSpeechService();
            ddrScoreTracker = new DDRScoreTracker();
            ddrAudioService = new DDRAudioService();
            
            // Set silly mode based on config
            ddrAudioService.SillyModeEnabled = manager.Config.EnableDDRSillyMode;

            // Make window completely click-through
            Loaded += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                MakeClickThrough();
            };

            // Subscribe to rotation events
            rotationManager.HealCastDetected += OnHealCastDetected;
            rotationManager.HealInterrupted += OnHealInterrupted;
            rotationManager.PlayerTurnStarting += OnPlayerTurnStarting;
            rotationManager.PlayerTurnNow += OnPlayerTurnNow;
            rotationManager.CastDeltaUpdated += OnCastDeltaUpdated;

            // Update timer for countdown. 50ms so each 0.1s step is displayed on time
            // (a 100ms timer drifts and can skip or repeat tenths).
            updateTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(50)
            };
            updateTimer.Tick += UpdateTimer_Tick;
            updateTimer.Start();

            UpdateChainInfo();
        }

        private void MakeClickThrough()
        {
            if (hwnd != IntPtr.Zero)
            {
                int extendedStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, extendedStyle | WS_EX_TRANSPARENT);
            }
        }

        public void UpdateChainInfo()
        {
            var config = rotationManager.Config;
            int position = rotationManager.GetPlayerPosition() + 1;

            // Built from runs so "Your position" can be highlighted on its own
            var inlines = ChainInfoTextBlock.Inlines;
            inlines.Clear();
            inlines.Add(new System.Windows.Documents.Run($"Chain: {config.Healers.Count} healers | "));
            if (position > 0)
            {
                inlines.Add(new System.Windows.Documents.Run($"Your position: {position}"));
            }
            else
            {
                // Player name not found in the chain list: make it impossible to miss
                inlines.Add(new System.Windows.Documents.Run("Your position: 0")
                {
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 68, 68))
                });
            }
            inlines.Add(new System.Windows.Documents.Run($" | Interval: {config.ChainInterval.TotalSeconds:F1}s"));
        }

        /// <summary>
        /// Formats a countdown in tenths of a second, rounding up so it never shows 0.0s while time remains.
        /// </summary>
        private static string FormatTenths(TimeSpan remaining)
        {
            double tenths = Math.Ceiling(Math.Max(0, remaining.TotalSeconds) * 10) / 10;
            return $"{tenths:F1}s";
        }

        private static readonly Brush GapAheadBrush = new SolidColorBrush(Color.FromRgb(255, 193, 7)); // Amber
        private static readonly Brush GapNowBrush = new SolidColorBrush(Color.FromRgb(255, 68, 68));   // Red

        /// <summary>
        /// Shows the next gap between CH landings that is at least 110% of the chain interval:
        /// time until it starts, then its size. "+" marks an open-ended gap (next CH overdue).
        /// </summary>
        private void UpdateNextGap(DateTime now)
        {
            var gap = rotationManager.GetNextLargeGap(now);
            if (gap == null)
            {
                // Blank, but the line keeps its space so the overlay doesn't resize
                NextGapTextBlock.Text = " ";
                return;
            }

            double until = Math.Round(gap.TimeUntilGap.TotalSeconds, 1);
            string size = $"{gap.GapSize.TotalSeconds:F1}{(gap.IsOpenEnded ? "+" : "")} s";
            NextGapTextBlock.Text = $"Next gap in {until:F1} s  |  {size} long";
            NextGapTextBlock.Foreground = until <= 0 ? GapNowBrush : GapAheadBrush;
        }

        private void OnCastDeltaUpdated(object? sender, CastDeltaEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // An earlier CH was interrupted: this CH now measures from the one before it
                foreach (var heal in activeHeals)
                {
                    if (!heal.IsInterrupted && heal.HealerName.Equals(e.HealerName, StringComparison.OrdinalIgnoreCase))
                        heal.DeltaFromPrevious = e.Delta;
                }
            });
        }

        public void ResetAlerts()
        {
            Dispatcher.Invoke(() =>
            {
                warningFlashTimer?.Stop();
                castNowResetTimer?.Stop();
                playerTurnDeadline = null;
                OverlayBorder.Background = new SolidColorBrush(Color.FromArgb(204, 0, 0, 0));
                NextWarningTextBlock.Visibility = Visibility.Collapsed;
            });
        }

        private void OnHealCastDetected(object? sender, HealCastEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // Update last heal time
                lastHealTime = DateTime.Now;
                
                // Make sure overlay is visible (only if DDR mode is not enabled)
                if (Visibility != Visibility.Visible && !rotationManager.Config.EnableDDRMode)
                    Visibility = Visibility.Visible;
                
                // Only stop warning flash timer if this is a valid in-chain heal
                // Don't stop it for out-of-chain heals (position 0 or negative = invalid)
                if (e.HealerPosition > 0 && e.HealerPosition <= rotationManager.Config.Healers.Count)
                {
                    warningFlashTimer?.Stop();
                    castNowResetTimer?.Stop();
                    OverlayBorder.Background = new SolidColorBrush(Color.FromArgb(204, 0, 0, 0));
                }
                
                // Play beep if enabled
                var audioConfig = rotationManager.Config.AudioAlerts;
                if (audioConfig?.EnableAudioBeep == true)
                {
                    try
                    {
                        System.Threading.Tasks.Task.Run(() =>
                        {
                            PlayBeep(600, 50, 0.25f);
                        });
                    }
                    catch
                    {
                        // Beep not supported
                    }
                }
                
                // TTS announcements based on config
                if (audioConfig != null)
                {
                    Console.WriteLine($"[TTS] Config - Number:{audioConfig.AnnounceHealerNumber} Name:{audioConfig.AnnounceHealerName} Target:{audioConfig.AnnounceTargetName}");
                    
                    if (audioConfig.AnnounceHealerNumber && e.HealerPosition > 0)
                    {
                        Console.WriteLine($"[TTS] Calling AnnounceHealerNumber({e.HealerPosition})");
                        ttsService.AnnounceHealerNumber(e.HealerPosition);
                    }
                    
                    if (audioConfig.AnnounceHealerName)
                    {
                        Console.WriteLine($"[TTS] Calling AnnounceHealerName({e.HealerName})");
                        ttsService.AnnounceHealerName(e.HealerName);
                    }
                    
                    if (audioConfig.AnnounceTargetName && !string.IsNullOrWhiteSpace(e.TargetName))
                    {
                        Console.WriteLine($"[TTS] Calling AnnounceTargetName({e.TargetName})");
                        ttsService.AnnounceTargetName(e.TargetName);
                    }
                }
                else
                {
                    Console.WriteLine("[TTS] AudioAlerts config is null");
                }
                
                // DDR Mode feedback
                if (rotationManager.Config.EnableDDRMode && e.ExpectedCastTime.HasValue && !e.SkipDDRScoring)
                {
                    var ddrResult = ddrScoreTracker.EvaluateTiming(e.ExpectedCastTime.Value, e.CastTime, e.HealerName, e.IsPlayerCast, rotationManager.Config.ChainInterval);
                    int goodStreak = ddrScoreTracker.GetCurrentStreak(e.HealerName);
                    int badStreak = ddrScoreTracker.GetCurrentBadStreak(e.HealerName);
                    ddrAudioService.PlayFeedback(ddrResult, badStreak, goodStreak);
                    
                    Console.WriteLine($"[DDR] {e.HealerName} - Accuracy: {ddrResult.Accuracy}, " +
                                    $"Difference: {ddrResult.TimeDifference:F2}s, " +
                                    $"Points: {ddrResult.PointsAwarded:+#;-#;0}, " +
                                    $"Total: {ddrResult.TotalScore}" +
                                    (e.IsPlayerCast ? $", Streak: {ddrResult.PerfectStreak}, Combo: {ddrResult.ComboLevel}" : ""));
                }
                else if (e.SkipDDRScoring)
                {
                    Console.WriteLine($"[DDR] Skipping DDR scoring for {e.HealerName} - heal timing out of range");
                }
                
                // If this is the player casting, hide the "YOU'RE NEXT" warning
                if (e.IsPlayerCast)
                {
                    playerTurnDeadline = null;
                    NextWarningTextBlock.Visibility = Visibility.Collapsed;
                }
                
                // Remove existing timer for this healer
                for (int i = activeHeals.Count - 1; i >= 0; i--)
                {
                    if (activeHeals[i].HealerName == e.HealerName)
                    {
                        activeHeals.RemoveAt(i);
                    }
                }

                // Add new timer
                var viewModel = new HealTimerViewModel
                {
                    HealerName = e.HealerName,
                    TargetName = e.TargetName,
                    Score = e.HealerScore,
                    CastTime = e.CastTime,
                    TotalTime = 10.0, // Complete Heal cast time is ~10 seconds
                    IsPlayerCast = e.IsPlayerCast,
                    ChainDelay = rotationManager.Config.ChainInterval,
                    IsInRecastDelay = true, // Starts in recast delay
                    DeltaFromPrevious = e.DeltaFromPrevious
                };

                activeHeals.Add(viewModel);
            });
        }

        private void OnHealInterrupted(object? sender, HealInterruptedEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                for (int i = activeHeals.Count - 1; i >= 0; i--)
                {
                    if (activeHeals[i].HealerName.Equals(e.HealerName, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"[Overlay] Marking cast bar as INTERRUPTED for healer: {e.HealerName}");
                        var heal = activeHeals[i];
                        heal.IsInterrupted = true;
                        heal.InterruptedAt = DateTime.Now;
                        heal.TimeRemaining = "INTERRUPTED";
                        heal.ProgressValue = heal.TotalTime; // Solid full red bar
                        heal.InterruptFlashState = true;
                    }
                }
            });
        }

        private void OnPlayerTurnStarting(object? sender, PlayerTurnEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // The countdown text is refreshed every overlay tick from this deadline
                playerTurnDeadline = DateTime.Now + e.TimeUntilCast;
                NextWarningTextBlock.Text = $"YOU'RE NEXT! ({FormatTenths(e.TimeUntilCast)})";
                NextWarningTextBlock.Visibility = Visibility.Visible;
                
                // TTS announcement for "you're next"
                var audioConfig = rotationManager.Config.AudioAlerts;
                if (audioConfig?.AnnounceYoureNext == true)
                {
                    ttsService.AnnounceYoureNext();
                }
                
                if (!rotationManager.Config.EnableVisualAlerts)
                    return;
                
                // Start progressive flashing that gets faster as time approaches
                DateTime startTime = DateTime.Now;
                var originalBrush = OverlayBorder.Background;
                var whiteBrush = new SolidColorBrush(Color.FromArgb(204, 255, 255, 255));
                bool isWhite = false;
                
                warningFlashTimer?.Stop();
                warningFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
                warningFlashTimer.Tick += (s, args) =>
                {
                    var elapsed = DateTime.Now - startTime;
                    var remaining = e.TimeUntilCast - elapsed;

                    // Flash white, getting faster as we approach 0
                    // Start at 1000ms, speed up to 100ms
                    double progress = Math.Min(1.0, Math.Max(0, 1.0 - (remaining.TotalSeconds / e.TimeUntilCast.TotalSeconds)));
                    int newInterval = (int)(1000 - (progress * 900)); // 1000ms -> 100ms
                    warningFlashTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(newInterval, 100));

                    // Blinking disabled: keep the countdown text ticking but hold the background steady
                    if (rotationManager.Config.DisableBlinking)
                    {
                        warningFlashTimer.Interval = TimeSpan.FromMilliseconds(100);
                        isWhite = false;
                        OverlayBorder.Background = originalBrush;
                        return;
                    }

                    isWhite = !isWhite;
                    OverlayBorder.Background = isWhite ? whiteBrush : originalBrush;
                };
                warningFlashTimer.Start();
            });
        }
        private void OnPlayerTurnNow(object? sender, EventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // Stop the flashing timer and the countdown
                warningFlashTimer?.Stop();
                playerTurnDeadline = null;
                
                // Update text
                NextWarningTextBlock.Text = "CAST NOW!";
                
                // TTS announcement for "cast now"
                var audioConfig = rotationManager.Config.AudioAlerts;
                if (audioConfig?.AnnounceCastNow == true)
                {
                    ttsService.AnnounceCastNow();
                }
                
                if (!rotationManager.Config.EnableVisualAlerts)
                    return;
                
                // Turn overlay solid WHITE and keep it white
                OverlayBorder.Background = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255));
                
                // Set a timer to reset the overlay back to transparent after the cast window
                // This ensures the overlay returns to normal even if the user doesn't cast
                castNowResetTimer?.Stop();
                castNowResetTimer = new DispatcherTimer
                {
                    Interval = rotationManager.Config.ChainInterval,
                    IsEnabled = false
                };
                castNowResetTimer.Tick += (s, args) =>
                {
                    castNowResetTimer?.Stop();
                    OverlayBorder.Background = new SolidColorBrush(Color.FromArgb(204, 0, 0, 0));
                    NextWarningTextBlock.Visibility = Visibility.Collapsed;
                };
                castNowResetTimer.Start();
            });
        }

        private void UpdateTimer_Tick(object? sender, EventArgs e)
        {
            var now = DateTime.Now;

            // "YOU'RE NEXT!" countdown in tenths, refreshed every tick
            if (playerTurnDeadline.HasValue && NextWarningTextBlock.Visibility == Visibility.Visible)
            {
                NextWarningTextBlock.Text = $"YOU'RE NEXT! ({FormatTenths(playerTurnDeadline.Value - now)})";
            }

            bool healStripActive = UpdateHealStrip(now);
            UpdateReservedHealBars();
            
            // Check if we should hide the overlay due to inactivity (only if DDR mode is not enabled)
            if (!rotationManager.Config.EnableDDRMode && 
                lastHealTime != DateTime.MinValue && 
                (now - lastHealTime).TotalSeconds > 30)
            {
                if (healStripActive)
                {
                    if (Visibility != Visibility.Visible)
                        Visibility = Visibility.Visible;
                }
                else
                {
                    if (Visibility == Visibility.Visible)
                        Visibility = Visibility.Collapsed;
                    return;
                }
            }

            UpdateNextGap(now);

            for (int i = activeHeals.Count - 1; i >= 0; i--)
            {
                var heal = activeHeals[i];

                // Interrupted: keep the red "INTERRUPTED" bar until the cast would have finished
                // (at least 2 seconds), or until this healer's next CH replaces it.
                // It flashes for the first 1.5 seconds (unless blinking is disabled), then holds steady.
                if (heal.IsInterrupted)
                {
                    var interruptedAt = heal.InterruptedAt ?? now;
                    var clearAt = heal.CastTime + TimeSpan.FromSeconds(10);
                    if (clearAt < interruptedAt + TimeSpan.FromSeconds(2))
                        clearAt = interruptedAt + TimeSpan.FromSeconds(2);

                    var interruptedElapsed = now - interruptedAt;
                    if (now >= clearAt)
                    {
                        activeHeals.RemoveAt(i);
                    }
                    else
                    {
                        bool flashOn = rotationManager.Config.DisableBlinking ||
                                       interruptedElapsed.TotalSeconds >= 1.5 ||
                                       ((long)(interruptedElapsed.TotalMilliseconds / 150)) % 2 == 0;
                        if (heal.InterruptFlashState != flashOn)
                            heal.InterruptFlashState = flashOn;
                    }
                    continue;
                }

                var elapsed = now - heal.CastTime;
                var remaining = TimeSpan.FromSeconds(10) - elapsed; // CH cast time ~10s

                if (remaining.TotalSeconds <= 0)
                {
                    activeHeals.RemoveAt(i);
                }
                else
                {
                    heal.TimeRemaining = FormatTenths(remaining);
                    heal.ProgressValue = elapsed.TotalSeconds;
                    
                    // Check if this healer is still in recast delay
                    heal.IsInRecastDelay = elapsed < heal.ChainDelay;
                }
            }
        }

        // Height of one heal card including its margin. Starts as an estimate from the template
        // (padding 16 + name ~17 + bar 16 + margin 6) and is replaced by a real measurement once a card renders.
        private double healBarSlotHeight = 55;

        /// <summary>
        /// Keeps the heal list at least MinHealBars cards tall so the overlay doesn't grow and
        /// shrink as healers come and go. More active heals than that still grow the list.
        /// </summary>
        private void UpdateReservedHealBars()
        {
            int bars = Math.Clamp(rotationManager.Config.MinHealBars, 0, 8);

            if (activeHeals.Count > 0 &&
                ActiveHealsItemsControl.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement card &&
                card.ActualHeight > 0)
            {
                // The container wraps the template Border; its ActualHeight excludes the Border's 3px top/bottom margin
                double measured = card.ActualHeight;
                if (card is System.Windows.Controls.ContentPresenter cp && VisualTreeHelper.GetChildrenCount(cp) > 0 &&
                    VisualTreeHelper.GetChild(cp, 0) is FrameworkElement inner)
                {
                    measured = inner.ActualHeight + inner.Margin.Top + inner.Margin.Bottom;
                }
                healBarSlotHeight = measured;
            }

            double minHeight = bars * healBarSlotHeight;
            if (Math.Abs(ActiveHealsItemsControl.MinHeight - minHeight) > 0.5)
                ActiveHealsItemsControl.MinHeight = minHeight;
        }

        private static readonly Brush HotBrush = new SolidColorBrush(Color.FromRgb(128, 222, 234));
        private static readonly Brush DimBrush = new SolidColorBrush(Color.FromRgb(136, 136, 136));
        private static readonly Brush WarnBrush = new SolidColorBrush(Color.FromRgb(255, 152, 0));

        /// <summary>
        /// Renders the compact heal strip (tank only). Two short lines at most:
        ///   🛡 Crunch · Elixir (Ann) ........ 18s   (or "no HoT")
        ///   ▸ Patch: Bob 1.4s · Ann 2.9s
        /// Returns true when the strip has something to show.
        /// </summary>
        private bool UpdateHealStrip(DateTime now)
        {
            if (healTracker == null || !ShowHealStrip)
            {
                HealStripBorder.Visibility = Visibility.Collapsed;
                return false;
            }

            var snap = healTracker.Snapshot(now);
            if (snap.IsEmpty)
            {
                HealStripBorder.Visibility = Visibility.Collapsed;
                return false;
            }

            HealStripBorder.Visibility = Visibility.Visible;
            string tankLabel = $"🛡 {snap.Tank}";
            var hot = snap.Hot;

            // --- HoT line ---
            if (hot != null)
            {
                HotLineTextBlock.Text = $"{tankLabel} · {hot.DisplayName} ({hot.Healer})";
                HotLineTextBlock.Foreground = HotBrush;
            }
            else
            {
                HotLineTextBlock.Text = $"{tankLabel} · no HoT";
                HotLineTextBlock.Foreground = DimBrush;
            }

            if (hot != null)
            {
                double remaining = Math.Max(0, (hot.EndsAt - now).TotalSeconds);
                HotTimeTextBlock.Text = $"{remaining:0}s";
                HotTimeTextBlock.Foreground = HotLineTextBlock.Foreground;
                HotProgressBar.Value = hot.DurationSec > 0 ? Math.Clamp(remaining / hot.DurationSec, 0, 1) : 0;
                HotTimeTextBlock.Visibility = Visibility.Visible;
                HotProgressBar.Visibility = Visibility.Visible;
            }
            else
            {
                HotTimeTextBlock.Visibility = Visibility.Collapsed;
                HotProgressBar.Visibility = Visibility.Collapsed;
            }

            // --- Patch line ---
            if (snap.Patches.Count > 0)
            {
                const int maxShown = 4;
                var parts = snap.Patches.Take(maxShown).Select(p =>
                {
                    double left = (p.LandsAt - now).TotalSeconds;
                    return left > 0 ? $"{p.Healer} {left:0.0}s" : $"{p.Healer} ✓";
                });
                string more = snap.Patches.Count > maxShown ? $" +{snap.Patches.Count - maxShown}" : "";
                PatchLineTextBlock.Text = $"▸ Patch: {string.Join(" · ", parts)}{more}";
                PatchLineTextBlock.Visibility = Visibility.Visible;
            }
            else
            {
                PatchLineTextBlock.Visibility = Visibility.Collapsed;
            }

            return true;
        }

        protected override void OnClosed(EventArgs e)
        {
            updateTimer.Stop();
            rotationManager.HealCastDetected -= OnHealCastDetected;
            rotationManager.HealInterrupted -= OnHealInterrupted;
            rotationManager.PlayerTurnStarting -= OnPlayerTurnStarting;
            rotationManager.PlayerTurnNow -= OnPlayerTurnNow;
            rotationManager.CastDeltaUpdated -= OnCastDeltaUpdated;
            ttsService?.Dispose();
            ddrAudioService?.Dispose();
            base.OnClosed(e);
        }
        
        /// <summary>
        /// Get the DDR audio service for use by other overlays
        /// </summary>
        public DDRAudioService? GetDDRAudioService()
        {
            return ddrAudioService;
        }
        
        /// <summary>
        /// Get the DDR score tracker for use by other overlays
        /// </summary>
        public DDRScoreTracker? GetDDRScoreTracker()
        {
            return ddrScoreTracker;
        }

        private void PlayBeep(int frequency, int duration, float volume)
        {
            try
            {
                var sampleRate = 44100;
                var samples = (int)(sampleRate * duration / 1000.0);
                
                var signalGenerator = new SignalGenerator(sampleRate, 1)
                {
                    Frequency = frequency,
                    Type = SignalGeneratorType.Sin,
                    Gain = volume
                };

                var signal = signalGenerator.Take(TimeSpan.FromMilliseconds(duration));

                using (var waveOut = new WaveOutEvent())
                {
                    waveOut.Init(signal);
                    waveOut.Play();
                    System.Threading.Thread.Sleep(duration);
                }
            }
            catch
            {
                // Audio playback failed
            }
        }
    }

    public class HealTimerViewModel : INotifyPropertyChanged
    {
        private string timeRemaining = "10.0s";
        private double progressValue = 0;
        private bool isInRecastDelay = false;
        private bool isInterrupted = false;
        private bool interruptFlashState = false;

        public string HealerName { get; set; } = "";
        public string TargetName { get; set; } = "";
        public int Score { get; set; }
        public DateTime CastTime { get; set; }
        public double TotalTime { get; set; }
        public bool IsPlayerCast { get; set; }
        public TimeSpan ChainDelay { get; set; } = TimeSpan.FromSeconds(6);
        public DateTime? InterruptedAt { get; set; }

        private TimeSpan? deltaFromPrevious;

        /// <summary>Time since the previous landing CH started (null: none within 30s).</summary>
        public TimeSpan? DeltaFromPrevious
        {
            get => deltaFromPrevious;
            set
            {
                deltaFromPrevious = value;
                OnPropertyChanged(nameof(DeltaFromPrevious));
                OnPropertyChanged(nameof(DeltaText));
            }
        }

        public string DeltaText => deltaFromPrevious.HasValue
            ? $"Δ{deltaFromPrevious.Value.TotalSeconds:F1} s"
            : "";

        public bool IsInterrupted
        {
            get => isInterrupted;
            set
            {
                isInterrupted = value;
                OnPropertyChanged(nameof(IsInterrupted));
                OnPropertyChanged(nameof(CardBackground));
                OnPropertyChanged(nameof(CardBorderBrush));
                OnPropertyChanged(nameof(CardBorderThickness));
                OnPropertyChanged(nameof(BarColor));
                OnPropertyChanged(nameof(TextColor));
            }
        }

        public bool InterruptFlashState
        {
            get => interruptFlashState;
            set
            {
                interruptFlashState = value;
                OnPropertyChanged(nameof(InterruptFlashState));
                OnPropertyChanged(nameof(CardBackground));
                OnPropertyChanged(nameof(CardBorderBrush));
                OnPropertyChanged(nameof(BarColor));
                OnPropertyChanged(nameof(TextColor));
            }
        }

        public string TimeRemaining
        {
            get => timeRemaining;
            set
            {
                timeRemaining = value;
                OnPropertyChanged(nameof(TimeRemaining));
            }
        }

        public double ProgressValue
        {
            get => progressValue;
            set
            {
                progressValue = value;
                OnPropertyChanged(nameof(ProgressValue));
            }
        }

        public bool IsInRecastDelay
        {
            get => isInRecastDelay;
            set
            {
                isInRecastDelay = value;
                OnPropertyChanged(nameof(IsInRecastDelay));
                OnPropertyChanged(nameof(BarColor));
            }
        }

        public Brush CardBackground
        {
            get
            {
                if (IsInterrupted)
                {
                    return InterruptFlashState
                        ? new SolidColorBrush(Color.FromRgb(210, 30, 30))   // Bright red flash
                        : new SolidColorBrush(Color.FromRgb(90, 15, 15));   // Dark red flash
                }
                return new SolidColorBrush(Color.FromRgb(34, 34, 34));      // Normal #222222
            }
        }

        public Brush CardBorderBrush
        {
            get
            {
                if (IsInterrupted)
                {
                    return InterruptFlashState
                        ? new SolidColorBrush(Color.FromRgb(255, 100, 100))
                        : new SolidColorBrush(Color.FromRgb(220, 40, 40));
                }
                return Brushes.Transparent;
            }
        }

        public Thickness CardBorderThickness => IsInterrupted ? new Thickness(1.5) : new Thickness(0);

        public Brush TextColor
        {
            get
            {
                if (IsInterrupted)
                {
                    return InterruptFlashState
                        ? Brushes.White
                        : new SolidColorBrush(Color.FromRgb(255, 180, 180));
                }
                return IsPlayerCast 
                    ? new SolidColorBrush(Color.FromRgb(76, 175, 80)) 
                    : Brushes.White;
            }
        }

        public Brush BarColor
        {
            get
            {
                if (IsInterrupted)
                {
                    return InterruptFlashState
                        ? new SolidColorBrush(Color.FromRgb(255, 60, 60))
                        : new SolidColorBrush(Color.FromRgb(140, 20, 20));
                }
                // Red while in recast delay
                if (IsInRecastDelay)
                {
                    return new SolidColorBrush(Color.FromRgb(220, 53, 69)); // Red
                }
                // Normal colors once recast delay is over
                return IsPlayerCast
                    ? new SolidColorBrush(Color.FromRgb(76, 175, 80))  // Green for player
                    : new SolidColorBrush(Color.FromRgb(33, 150, 243)); // Blue for others
            }
        }

        public string DisplayName
        {
            get
            {
                string healerWithScore = $"{HealerName} ({Score})";
                if (!string.IsNullOrWhiteSpace(TargetName))
                {
                    return $"{healerWithScore} → {TargetName}";
                }
                return healerWithScore;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
