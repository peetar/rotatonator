# Rotatonator v1.7.0 - Patch Heal & HoT Tracking, Tenths Timing

## 🎯 What's New in v1.7.0

Rotatonator v1.7.0 adds **patch heal and HoT tracking on the tank**, **chain intervals in tenths of a second**, new overlay timing info and more control over how the overlay looks.

---

### 🩹 Patch Heal & HoT Tracking (new "Heal Tracking" tab)
- Build a one-line macro addition for your patch heal and HoT. Put it right after the `/cast` line. Like CH macros, it works in any channel.
  - Patch: `/rs D&D patch:2.25 %t | Supernal Light`
  - HoT: `/rs D&D elixir:7 %t` or `/rs D&D q:7 %t`
- The patch cast time is worked out from your spell (Supernal Light, Infusion, Tnarg's Mending, Remedy, Light of Nife), your spell haste focus (20% or 30%) and Blessing of Reverence.
- HoT ticks come from max AAs (+2) and the Ambivalence/Chrono focus (+1).
- Only the **tank** (the last CH target) is tracked. A new tank clears tracking.
- The overlay strip shows the tank's HoT (type, caster, time left) and incoming patches (caster, time to land).
- HoTs don't stack. A new HoT replaces the old one.
- **Voice alerts** (off by default):
  - "patch" when a patch heal on the tank is detected.
  - "HoT fade" 3 seconds before the tank's HoT ends. There's no alert for a HoT that was overwritten.

---

### ⏱️ Chain Timing
- **Chain interval in tenths** (1.0–10.0 s). Type a value like `4.5`, or hold +/− to step by 0.1.
  - Exports read `set_delay: 4.5 seconds.`. Clients older than 1.7 read `4.5` as 4, so everyone in the chain should update.
- **Tenths countdowns** on the overlay, including "YOU'RE NEXT!".
- **Δ after each bar**: the time since the previous CH landed. Interrupted CHs are skipped.
- **"Next gap" line**: warns about the next landing gap that is at least 10% longer than the interval. A `+` means the gap is still open.
- **"Your position: 0"** is shown in red when you're not in the chain.
- **INTERRUPTED bars** stay until the cast would have finished. They flash only for the first 1.5 s.

---

### 🖥️ Overlay Options (Features & Alerts tab)
- **Disable all blinking**: no flashing background on "YOU'RE NEXT", and interrupted bars show steady red.
- **Always show N heal bars** (0–8): keeps the overlay height fixed as healers come and go. Heals from healers outside the chain still show.

---

### 🔧 Fixes
- Log reading is more reliable, with a backup poll alongside the file watcher.
- "Spell is interruped" (EQ's misspelling) is now detected.
- CH target names no longer keep a trailing quote.

Thanks to **richk69** for the timing and overlay work in PR #4, much of which is included here.

---

## 📥 Installation

### Option 1: Standalone Package (Recommended)
1. Download **`Rotatonator-v1.7.0-win-x64.zip`** from the release assets below.
2. Extract to any folder.
3. Run `Rotatonator.exe`.

### Option 2: Build from Source
```powershell
git clone https://github.com/peetar/rotatonator.git
cd rotatonator/Rotatonator
dotnet build -c Release
```
