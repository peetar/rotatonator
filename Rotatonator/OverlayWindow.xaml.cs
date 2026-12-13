using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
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
        private DispatcherTimer? castNowResetTimer;
        private DateTime lastHealTime = DateTime.MinValue;
        private DateTime? playerTurnDeadline;
        private readonly TextToSpeechService ttsService;
        private readonly DDRScoreTracker ddrScoreTracker;
        private readonly DDRAudioService ddrAudioService;

        public OverlayWindow(RotationManager manager)
        {
            InitializeComponent();
            
            rotationManager = manager;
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
            rotationManager.HealCastTimeCorrected += OnHealCastTimeCorrected;
            rotationManager.PlayerTurnRescheduled += OnPlayerTurnRescheduled;
            rotationManager.ProvisionalCastStarted += OnProvisionalCastStarted;
            rotationManager.CastDeltaUpdated += OnCastDeltaUpdated;
            rotationManager.ProvisionalCastFailed += OnProvisionalCastFailed;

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

            RebuildChainSlots();
        }

        /// <summary>
        /// Creates one fixed slot per chain member, in chain order. The overlay only changes
        /// size here (when the chain itself changes), never as heals start and finish.
        /// </summary>
        private void RebuildChainSlots()
        {
            var healers = rotationManager.Config.Healers;
            bool unchanged = activeHeals.Count == healers.Count &&
                healers.Select((h, i) => activeHeals[i].HealerName.Equals(h, StringComparison.OrdinalIgnoreCase)).All(x => x);
            if (unchanged)
            {
                // Same members: just refresh player highlighting in idle slots
                for (int i = 0; i < activeHeals.Count; i++)
                {
                    if (activeHeals[i].IsIdle)
                        activeHeals[i] = CreateIdleSlot(healers[i]);
                }
                return;
            }

            activeHeals.Clear();
            foreach (var healer in healers)
            {
                activeHeals.Add(CreateIdleSlot(healer));
            }
        }

        private HealTimerViewModel CreateIdleSlot(string healerName)
        {
            string playerName = rotationManager.Config.PlayerName ?? "";
            return new HealTimerViewModel
            {
                HealerName = healerName,
                Score = rotationManager.ScoreTracker.GetScore(healerName),
                TotalTime = 10.0,
                IsPlayerCast = !string.IsNullOrWhiteSpace(playerName) &&
                               healerName.Equals(playerName, StringComparison.OrdinalIgnoreCase),
                IsIdle = true,
                TimeRemaining = ""
            };
        }

        private int FindSlot(string healerName)
        {
            for (int i = 0; i < activeHeals.Count; i++)
            {
                if (activeHeals[i].HealerName.Equals(healerName, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        public void ResetAlerts()
        {
            Dispatcher.Invoke(() =>
            {
                castNowResetTimer?.Stop();
                playerTurnDeadline = null;
                OverlayBorder.Background = new SolidColorBrush(Color.FromArgb(204, 0, 0, 0));
                NextWarningTextBlock.Visibility = Visibility.Hidden;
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
                
                // The player's own CH clears "CAST NOW". Other CHs leave the countdown / CAST NOW
                // alone: it now starts two CHs ahead, so other healers cast while it runs.
                if (e.IsPlayerCast)
                {
                    castNowResetTimer?.Stop();
                    OverlayBorder.Background = NormalOverlayBackground;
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
                    NextWarningTextBlock.Visibility = Visibility.Hidden;
                }
                
                // Fill this healer's fixed slot. Healers outside the chain have no slot
                // and are not shown, so the overlay never grows or shrinks mid-chain.
                int slot = FindSlot(e.HealerName);
                if (slot < 0)
                    return;

                var viewModel = new HealTimerViewModel
                {
                    HealerName = activeHeals[slot].HealerName,
                    TargetName = e.TargetName,
                    Score = e.HealerScore,
                    CastTime = e.CastTime,
                    TotalTime = 10.0, // Complete Heal cast time is ~10 seconds
                    IsPlayerCast = e.IsPlayerCast,
                    ChainDelay = rotationManager.Config.ChainInterval,
                    IsInRecastDelay = true, // Starts in recast delay
                    DeltaFromPrevious = e.DeltaFromPrevious
                };

                activeHeals[slot] = viewModel;
            });
        }

        private void OnHealCastTimeCorrected(object? sender, HealCastCorrectedEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // Move the running cast bar to the corrected start; the next tick recomputes it
                int slot = FindSlot(e.HealerName);
                if (slot >= 0 && !activeHeals[slot].IsIdle && !activeHeals[slot].IsInterrupted && !activeHeals[slot].IsError)
                {
                    activeHeals[slot].CastTime = e.CastTime;
                }
            });
        }

        private void OnProvisionalCastStarted(object? sender, ProvisionalCastEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                int slot = FindSlot(e.HealerName);
                if (slot < 0) return;

                // Don't overwrite a CH that is still running normally
                var current = activeHeals[slot];
                if (!current.IsIdle && !current.IsInterrupted && !current.IsError)
                    return;

                lastHealTime = DateTime.Now;
                if (Visibility != Visibility.Visible && !rotationManager.Config.EnableDDRMode)
                    Visibility = Visibility.Visible;

                string playerName = rotationManager.Config.PlayerName ?? "";
                activeHeals[slot] = new HealTimerViewModel
                {
                    HealerName = current.HealerName,
                    Score = rotationManager.ScoreTracker.GetScore(current.HealerName),
                    CastTime = e.CastTime,
                    TotalTime = 10.0,
                    IsPlayerCast = !string.IsNullOrWhiteSpace(playerName) &&
                                   current.HealerName.Equals(playerName, StringComparison.OrdinalIgnoreCase),
                    ChainDelay = rotationManager.Config.ChainInterval,
                    IsInRecastDelay = true,
                    IsProvisional = true,
                    DeltaFromPrevious = e.DeltaFromPrevious
                };
            });
        }

        private void OnCastDeltaUpdated(object? sender, CastDeltaEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // A cast start was corrected, or an earlier CH was interrupted
                int slot = FindSlot(e.HealerName);
                if (slot >= 0 && !activeHeals[slot].IsIdle && !activeHeals[slot].IsProvisional)
                {
                    activeHeals[slot].DeltaFromPrevious = e.Delta;
                }
            });
        }

        private void OnProvisionalCastFailed(object? sender, ProvisionalCastEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                int slot = FindSlot(e.HealerName);
                if (slot < 0) return;

                var heal = activeHeals[slot];
                if (heal.IsIdle || !heal.IsProvisional) return;

                Console.WriteLine($"[Overlay] No CH line confirmed {e.HealerName}'s cast - ERROR");
                heal.ErrorAt = DateTime.Now;
                heal.IsError = true;
                heal.TimeRemaining = "ERROR";
                heal.ProgressValue = heal.TotalTime; // Solid full red bar
            });
        }

        private static readonly Brush CountdownBrush = new SolidColorBrush(Color.FromRgb(255, 68, 68)); // Red
        private static readonly Brush CastNowBrush = new SolidColorBrush(Color.FromRgb(76, 255, 80));  // Green
        private static readonly Brush NormalOverlayBackground = new SolidColorBrush(Color.FromArgb(204, 0, 0, 0));
        private static readonly Brush CastNowOverlayBackground = new SolidColorBrush(Color.FromArgb(204, 0, 90, 20));

        /// <summary>Shows the "YOU'RE NEXT!" countdown (steady red, no flashing).</summary>
        private void ShowPlayerCountdown(TimeSpan timeUntilCast)
        {
            castNowResetTimer?.Stop();
            playerTurnDeadline = DateTime.Now + timeUntilCast;
            NextWarningTextBlock.Foreground = CountdownBrush;
            NextWarningTextBlock.Text = $"YOU'RE NEXT! ({FormatTenths(timeUntilCast)})";
            NextWarningTextBlock.Visibility = Visibility.Visible;
            OverlayBorder.Background = NormalOverlayBackground;
        }

        /// <summary>
        /// The CH just before the player came in: move the countdown to the corrected time,
        /// earlier or later. If "CAST NOW" already showed (that CH was late), go back to counting down.
        /// </summary>
        private void OnPlayerTurnRescheduled(object? sender, PlayerTurnEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                if (playerTurnDeadline.HasValue)
                {
                    playerTurnDeadline = DateTime.Now + e.TimeUntilCast;
                }
                else if (NextWarningTextBlock.Visibility == Visibility.Visible)
                {
                    ShowPlayerCountdown(e.TimeUntilCast);
                }

                // The CH before the player came in: now the player really is next
                if (e.PlayerIsNowNext)
                    AnnounceYoureNext();
            });
        }

        private void OnHealInterrupted(object? sender, HealInterruptedEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                for (int i = activeHeals.Count - 1; i >= 0; i--)
                {
                    if (!activeHeals[i].IsIdle &&
                        activeHeals[i].HealerName.Equals(e.HealerName, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"[Overlay] Marking cast bar as INTERRUPTED for healer: {e.HealerName}");
                        var heal = activeHeals[i];
                        heal.IsInterrupted = true;
                        heal.InterruptedAt = DateTime.Now;
                        heal.TimeRemaining = "INTERRUPTED";
                        heal.ProgressValue = heal.TotalTime; // Solid full red bar
                    }
                }
            });
        }

        private void OnPlayerTurnStarting(object? sender, PlayerTurnEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // Steady countdown in tenths; no flashing
                ShowPlayerCountdown(e.TimeUntilCast);

                // Countdowns usually start two CHs ahead: the voice alert waits until the
                // player is actually next (the CH directly before the player came in)
                if (e.PlayerIsNowNext)
                    AnnounceYoureNext();
            });
        }

        private void AnnounceYoureNext()
        {
            var audioConfig = rotationManager.Config.AudioAlerts;
            if (audioConfig?.AnnounceYoureNext == true)
            {
                ttsService.AnnounceYoureNext();
            }
        }
        private void OnPlayerTurnNow(object? sender, EventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // Stop the countdown and turn it green
                playerTurnDeadline = null;

                NextWarningTextBlock.Text = "CAST NOW!";
                NextWarningTextBlock.Foreground = CastNowBrush;
                NextWarningTextBlock.Visibility = Visibility.Visible;
                
                // TTS announcement for "cast now"
                var audioConfig = rotationManager.Config.AudioAlerts;
                if (audioConfig?.AnnounceCastNow == true)
                {
                    ttsService.AnnounceCastNow();
                }
                
                // With visual alerts on, the overlay background also turns green (steady, no flashing)
                if (rotationManager.Config.EnableVisualAlerts)
                    OverlayBorder.Background = CastNowOverlayBackground;

                // Clear "CAST NOW" after one chain interval even if the player never casts
                castNowResetTimer?.Stop();
                castNowResetTimer = new DispatcherTimer
                {
                    Interval = rotationManager.Config.ChainInterval,
                    IsEnabled = false
                };
                castNowResetTimer.Tick += (s, args) =>
                {
                    castNowResetTimer?.Stop();
                    OverlayBorder.Background = NormalOverlayBackground;
                    NextWarningTextBlock.Visibility = Visibility.Hidden;
                };
                castNowResetTimer.Start();
            });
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
        /// Shows the next gap between CH landings that is longer than the chain interval:
        /// time until it starts, then its size. "+" marks an open-ended gap (next CH overdue).
        /// </summary>
        private void UpdateNextGap(DateTime now)
        {
            var gap = rotationManager.GetNextLargeGap(now);
            if (gap == null)
            {
                // Blank, but the line keeps its space so the overlay never resizes
                NextGapTextBlock.Text = " ";
                return;
            }

            double until = Math.Round(gap.TimeUntilGap.TotalSeconds, 1);
            string size = $"{gap.GapSize.TotalSeconds:F1}{(gap.IsOpenEnded ? "+" : "")} s";
            NextGapTextBlock.Text = $"Next gap in {until:F1} s  |  {size} long";
            NextGapTextBlock.Foreground = until <= 0 ? GapNowBrush : GapAheadBrush;
        }

        private void UpdateTimer_Tick(object? sender, EventArgs e)
        {
            var now = DateTime.Now;

            // "YOU'RE NEXT!" countdown, refreshed every tick rather than on each flash
            if (playerTurnDeadline.HasValue && NextWarningTextBlock.Visibility == Visibility.Visible)
            {
                NextWarningTextBlock.Text = $"YOU'RE NEXT! ({FormatTenths(playerTurnDeadline.Value - now)})";
            }

            // Check if we should hide the overlay due to inactivity (only if DDR mode is not enabled)
            if (!rotationManager.Config.EnableDDRMode && 
                lastHealTime != DateTime.MinValue && 
                (now - lastHealTime).TotalSeconds > 30)
            {
                if (Visibility == Visibility.Visible)
                    Visibility = Visibility.Collapsed;
                return;
            }

            UpdateNextGap(now);

            for (int i = activeHeals.Count - 1; i >= 0; i--)
            {
                var heal = activeHeals[i];
                if (heal.IsIdle)
                    continue;

                // Unconfirmed "begins to cast": show the red "ERROR" bar for 3 seconds
                if (heal.IsError)
                {
                    if (now - (heal.ErrorAt ?? now) >= TimeSpan.FromSeconds(3))
                    {
                        activeHeals[i] = CreateIdleSlot(heal.HealerName);
                    }
                    continue;
                }

                // Interrupted: keep the red "INTERRUPTED" bar until the cast would have finished
                // (at least 2 seconds), or until this healer's next CH replaces it
                if (heal.IsInterrupted)
                {
                    var interruptedAt = heal.InterruptedAt ?? now;
                    var clearAt = heal.CastTime + TimeSpan.FromSeconds(10);
                    if (clearAt < interruptedAt + TimeSpan.FromSeconds(2))
                        clearAt = interruptedAt + TimeSpan.FromSeconds(2);

                    if (now >= clearAt)
                    {
                        activeHeals[i] = CreateIdleSlot(heal.HealerName);
                    }
                    continue;
                }

                var elapsed = now - heal.CastTime;
                var remaining = TimeSpan.FromSeconds(10) - elapsed; // CH cast time ~10s

                if (remaining.TotalSeconds <= 0)
                {
                    activeHeals[i] = CreateIdleSlot(heal.HealerName);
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

        protected override void OnClosed(EventArgs e)
        {
            updateTimer.Stop();
            rotationManager.HealCastDetected -= OnHealCastDetected;
            rotationManager.HealInterrupted -= OnHealInterrupted;
            rotationManager.PlayerTurnStarting -= OnPlayerTurnStarting;
            rotationManager.PlayerTurnNow -= OnPlayerTurnNow;
            rotationManager.HealCastTimeCorrected -= OnHealCastTimeCorrected;
            rotationManager.PlayerTurnRescheduled -= OnPlayerTurnRescheduled;
            rotationManager.ProvisionalCastStarted -= OnProvisionalCastStarted;
            rotationManager.CastDeltaUpdated -= OnCastDeltaUpdated;
            rotationManager.ProvisionalCastFailed -= OnProvisionalCastFailed;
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

        public string HealerName { get; set; } = "";
        public string TargetName { get; set; } = "";
        public int Score { get; set; }
        public DateTime CastTime { get; set; }
        public double TotalTime { get; set; }
        public bool IsPlayerCast { get; set; }
        public TimeSpan ChainDelay { get; set; } = TimeSpan.FromSeconds(6);
        public DateTime? InterruptedAt { get; set; }

        /// <summary>
        /// True when this chain slot has no heal in progress (shown dimmed with an empty bar).
        /// </summary>
        public bool IsIdle { get; set; }

        /// <summary>
        /// True for a bar started by "begins to cast" that no CH chain line has confirmed yet.
        /// </summary>
        public bool IsProvisional { get; set; }

        public DateTime? ErrorAt { get; set; }

        private TimeSpan? deltaFromPrevious;

        /// <summary>
        /// Time since the previous landing CH started (null: none, or not applicable).
        /// </summary>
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

        private bool isError = false;

        /// <summary>
        /// A provisional cast that was never confirmed by a CH chain line (shown as a red "ERROR" bar).
        /// </summary>
        public bool IsError
        {
            get => isError;
            set
            {
                isError = value;
                OnPropertyChanged(nameof(IsError));
                OnPropertyChanged(nameof(CardBackground));
                OnPropertyChanged(nameof(CardBorderBrush));
                OnPropertyChanged(nameof(BarColor));
                OnPropertyChanged(nameof(TextColor));
            }
        }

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
                if (IsInterrupted || IsError)
                {
                    return new SolidColorBrush(Color.FromRgb(90, 15, 15));  // Dark red
                }
                return new SolidColorBrush(Color.FromRgb(34, 34, 34));      // Normal #222222
            }
        }

        public Brush CardBorderBrush
        {
            get
            {
                if (IsInterrupted || IsError)
                {
                    return new SolidColorBrush(Color.FromRgb(220, 40, 40));
                }
                return Brushes.Transparent;
            }
        }

        public Thickness CardBorderThickness => IsInterrupted ? new Thickness(1.5) : new Thickness(0);

        public Brush TextColor
        {
            get
            {
                if (IsInterrupted || IsError)
                {
                    return new SolidColorBrush(Color.FromRgb(255, 180, 180));
                }
                if (IsIdle)
                {
                    return IsPlayerCast
                        ? new SolidColorBrush(Color.FromRgb(60, 120, 62))   // Dim green for player
                        : new SolidColorBrush(Color.FromRgb(120, 120, 120)); // Dim gray for others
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
                if (IsInterrupted || IsError)
                {
                    return new SolidColorBrush(Color.FromRgb(255, 40, 40)); // Bright red, full bar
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
