# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.7.0] - 2026-12-12

### Added
- **Patch Heal & HoT Tracking** (new "🩹 Heal Tracking" tab):
  - Healers add one generated line to their heal macro, right after `/cast`. It works in any channel, like CH macros, because the parser looks for the chain prefix plus a token. The channel is free text: `rs` (default), `say`, `3`, and so on.
  - Patch: `<prefix> patch:<castSec> %t | <label>`, e.g. `/3 D&D patch:2.25 %t | Supernal Light`.
  - HoT: `<prefix> elixir:<ticks> %t` or `<prefix> q:<ticks> %t`, e.g. `/rs D&D q:7 %t | Quiescence`.
  - Patch spells: Supernal Light, Infusion and Tnarg's Mending (3.75s, hasteable), Remedy (1.8s, not hasteable), Light of Nife (1.0s, not hasteable). Spell haste focus can be None, 20% or 30%, plus BoFA at +10%, capped at 40% (2.25s).
  - HoT ticks: base 4, +2 for max AAs, +1 for Ambivalence/Chrono focus (4-7 ticks, 6s each).
  - Only the last CH target (the tank) is tracked. A new player CH target clears all tracking; NPC CH targets are ignored. Heals on anyone else are ignored.
  - Overlay strip of at most 2 lines: the tank's HoT (type, caster, time left) and incoming patch heals (caster, time to land). A new HoT replaces the old one outright, so only the newest HoT is shown. Interrupts remove pending patches.
- **Ported from PR #4 (richk69)**, without its fixed per-member slots or its "begins to cast"/ERROR bars, so non-chain CHs (`D&D zzz`) still show and patch heals don't trigger false errors:
  - Chain interval in tenths (1.0–10.0). The value can be typed, and the +/− buttons repeat when held. Exports now read `set_delay: 4.5 seconds.`. The parser accepts that form and the old `set_delay: 3`, but older clients read `4.5` as 4. Cloud sync keeps tenths. A perfect-CH score at a fractional interval accepts either whole second around it.
  - Overlay: countdowns in tenths with a 50 ms refresh, including "YOU'RE NEXT!".
  - Overlay: Δ after each bar, the time since the previous CH that landed. Interrupted CHs are skipped, and later bars are re-measured if an interrupt arrives after them.
  - Overlay: a "Next gap" line for the next landing gap of at least 110% of the interval. Gaps that are still open show `+`.
  - Overlay: "Your position: 0" shown in red.
  - Overlay: the INTERRUPTED bar stays until the cast would have finished (at least 2 s). It flashes only for the first 1.5 s, and not at all when blinking is disabled.
  - Log reading: a 250 ms backup poll alongside FileSystemWatcher, with locking.
  - Parser: the "interruped" spelling is accepted, and the closing quote is trimmed from CH target names.
  - Build: Release builds also produce `bin/Release/Rotatonator-v<Version>.zip`.
  - Web parity:
    - `set_delay` regex and tenths parsing (`LogMonitor.cs`, `CloudSyncService.cs`).
    - Interrupt spelling (`LogMonitor.cs`).
    - Target quote trim (`LogMonitor.cs`).
    - Cast history, Δ and gap math (`RotationManager.cs`: `ComputeDelta`, `GetNextLargeGap`).
    - Tenths score tolerance (`HealScoreTracker.cs`).
- **Always show N heal bars** setting (Features & Alerts; 0–8, default 0). The overlay reserves room for N CH cards so its height stays fixed as healers come and go. More active heals than N still grow it. It applies live. Display only, with no parser or timing impact. Web parity: reserve `N × card height` in the heal list (desktop: `UpdateReservedHealBars` in `Rotatonator/OverlayWindow.xaml.cs`).
- **Heal tracking audio alerts** (Heal Tracking tab, both off by default): say "patch" when a patch heal on the tank is detected, and "HoT fade" 3 seconds before the tank's HoT ends. A new HoT cancels the old one's fade alert, so you never hear "HoT fade" for an overwritten HoT. A tank change also cancels it. The alerts work with the overlay closed. Web parity: one fade timer per tank HoT, replaced on every new HoT and cleared on tank change (desktop: `Rotatonator/Services/HealTracker.cs`, `Rotatonator/MainWindow.xaml.cs`).
- **Disable all blinking** option (Alerts & Notifications). With it on, the "YOU'RE NEXT" countdown still counts down but the overlay background doesn't flash, and interrupted cast bars show steady red instead of flashing. It takes effect right away, even during a running rotation. Web parity: add a matching `DisableBlinking` setting that gates the warning flash and the interrupt flash (desktop: `Rotatonator/OverlayWindow.xaml.cs`, `Rotatonator/Models/RotationConfig.cs`).

### Web parity
- Desktop refs: `Rotatonator/Services/HealMacroBuilder.cs` (spell table, haste/tick math, `BuildMessageRegex`), `Rotatonator/Services/HealTracker.cs` (tank-only rules), `Rotatonator/Services/LogMonitor.cs` (`TryProcessHealChannelMessage`, interrupt + CH-target forwarding).
- Web needs: the same `patch:`/`elixir:`/`q:` parsing after the tolerant chain prefix, sender extraction (`You` = local player), and the tracker rules (tank = last player CH target and a change clears state; one pending patch per healer; one HoT on the tank, and a new one replaces it). The parser is behavior-critical, so keep the tokens identical.

## [1.6.1] - 2026-09-27

### Added
- **Raid Lockout & PvP Respawn Timers**:
  - Automatic raid target detection and tracking for both PvE (`Druzzil Ro tells the guild...`) and PvP (`[PVP] ... has killed ...`) world kill announcements.
  - Precompiled database of 421 raid bosses extracted directly from the Quarm server database export (`quarm_2025-11-02-07_55.sql`).
  - **PvE Lockout Tracking**: Exact lockout timers based on server `loot_lockout` / `instance_spawn_timer_override` values (18h, 2.75d, 6.75d) with follow-up `⏰` Discord alert when the lockout expires.
  - **PvP Respawn Window Tracking**: Automatic calculation of the ±20% ($0.8\times$ to $1.2\times$) PvP respawn window with a single follow-up `⏰` Discord warning fired at the 80% mark when the window opens.
  - **Persistent Local Storage**: Active timers are automatically saved to `%APPDATA%\Rotatonator\respawn_timers.json` and restored on app startup.
  - **Active Timers Window (`ActiveTimersWindow`)**: New window displaying all active/completed timers with real-time countdowns, status badges, and action buttons (`⚡ Trigger Discord Alert Now`, `🗑️ Remove Timer`, `🧹 Clear Completed`).
  - **One-Click Simulation Buttons**: Added "🧪 Simulate PvE Vox Kill" and "🧪 Simulate PvP Vox Kill" buttons in the Advanced Configs tab for instant testing.
  - Dynamic Discord timestamp tags (`<t:unix:f>`, `<t:unix:R>`) for live countdowns directly in Discord messages.

## [1.6.0] - 2026-09-10

### Added
- **Discord Webhook Integration**:
  - Automatically formats and publishes real-time EverQuest `[PVP]` combat and death events to Discord with emoji and player highlights.
  - Automatically formats and publishes guild raid kill events (`Druzzil Ro tells the guild...` / `has killed`) to Discord with achievement styling.
  - Added **"🔔 Test Webhook"** button in UI for instant connection testing and error reporting.
  - Support for in-game `/say` test simulations and graceful fallbacks for non-standard formats.
- **Dedicated Audio & Voice Alerts**:
  - Natural Windows Text-To-Speech announcing *"Chain updated"* when rotation updates occur.
  - Single 750 Hz short audio tone for PVP events.
  - Ascending dual victory chime (600 Hz -> 900 Hz) for raid boss kills.
- **Web & Cloud Sync**:
  - `rotatonator-web` companion application deployed to Vercel.
  - Serverless `/api/chain` endpoint integrated with Upstash Redis / Vercel KV REST API.
  - Desktop client automatic push-on-export and 5-second background polling.
- **Advanced Configs Tab**:
  - Dedicated 3rd tab in MainWindow organizing Cloud Sync and Discord Webhook configurations.

### Fixed
- Fixed WPF thread affinity `InvalidOperationException` in `LogMonitor` event triggers by using thread-safe properties and `Dispatcher.InvokeAsync`.
- Handled stripped quotes and simulated `/say` formats for PVP and raid announcements.

## [1.5.0] - 2026-03-03

### Added
- **Append CH Macro Support**: Detects `rotat:<number_in_chain>, <target>` in any log line, allowing it to be appended to existing CH macros or used standalone.
- **Export Append Macro Button**: New "Export append macro" action in Chain Configuration that copies `rotat:<your_position>, %t`.
- **Append Macro Help Text**: In-app guidance showing how to append `rotat:3, %t` to existing macros.
- **Log Utility Controls**: Log monitor indicator, log file size display, and archive/truncate button in main UI.
- **NPC Target Audio Alert Option**: Configurable "Audio alert if NPC is CH target" setting in audio alert configuration.

### Changed
- Hardened append macro token parsing with optional whitespace after comma and handle inline use in existing macro lines or standalone.
- Updated README usage/examples for append macro workflow.

### Fixed
- Stabilized `MainWindow.xaml.cs` after rewind by restoring required fields/event handlers and removing duplicate declarations.
- Restored missing monitor UI update flow used during start/stop monitoring state changes.

## [1.4.0] - 2026-02-11

### Added
- **DDR Mode Silly Mode Toggle**: Enable/disable background music and sound effects (defaults to OFF)
- **Single Overlay Visualization**: Toggle between Classic and DDR modes without managing multiple windows
- **In-Progress Heal Lane**: New dedicated column in DDR mode showing heals descending toward targets
  - Floating target name indicators with 10-second descent timing
  - Visual target line with cyan glow aligned to healer names
  - Tracks all heals including out-of-chain "aaa" casts
- **Export Scores Feature**: Copy formatted DDR scores to clipboard (`/rs HealerName: Score, ...`)
- **Reset Scores Button**: Clear all score data with single click (no confirmation needed)
- **Centralized Mute Control**: Move mute button from DDR overlay to main window
- **Overlay Resize Functionality**: Drag bottom-right corner to dynamically resize DDR window
- **Improved Countdown Visualization**: Changed timer text color from yellow to red for better readability
- **New Audio Mode**: Normal (non-silly) sound clips for professional DDR visualization
- **Comprehensive Release Documentation**: V1.4 plan, release notes, and changelog

### Changed
- DDR Mode now defaults to serious visualization without silly mode enabled
- Classic and DDR modes are mutually exclusive (single overlay window approach)
- Countdown timer text color changed from yellow (#FFD700) to red (#FF4444)
- Mute button moved from DDR overlay to main window for centralized control
- Removed "Show Overlay Window" checkbox (overlay always visible when not in DDR mode)
- Enhanced incoming heal visualization with better timing and visual feedback

### Fixed
- Fixed duplicate ResizeGrip_MouseLeftButtonDown event handler
- Fixed out-of-chain heals (e.g., "aaa" casts) breaking countdown timer
- Fixed classic overlay appearing unintentionally when DDR mode enabled
- Fixed classic overlay auto-showing after 30-second timeout in DDR mode
- Fixed window resize mode permissions for DDR overlay

### Removed
- Pulsing yellow circle timer (too distracting for serious mode)
- "Show Overlay Window" checkbox (replaced with always-on behavior)

### Technical
- Added `EnableDDRSillyMode` property to RotationConfig
- Enhanced DDRAudioService with conditional audio playback based on mode and mute state
- Improved event handling in overlay windows to prevent mode conflicts
- Better visual separation of DDR in-progress lane with purple stripe pattern
- All features tested and verified working with 0 build errors

---

## [1.3.0] - Previous Release

[See previous changelog entries below]

### Added
- DDR Mode visualization
- Score tracking system
- Audio alerts
- Overlay window management

---

## Format Guide

- **Added**: for new features.
- **Changed**: for changes in existing functionality.
- **Deprecated**: for soon-to-be removed features.
- **Removed**: for now removed features.
- **Fixed**: for any bug fixes.
- **Security**: in case of security vulnerabilities.

## Version Links

- [v1.4.0](https://github.com/yourusername/rotatonator/releases/tag/v1.4.0) - 2026-02-11
- [v1.3.0](https://github.com/yourusername/rotatonator/releases/tag/v1.3.0)

## Unreleased

(Post-v1.5 items go here)

---

*For more details on v1.4 development, see [V1.4_PLAN.md](V1.4_PLAN.md)*
