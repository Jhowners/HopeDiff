# ◆ HopeDiff

A lightweight, native **C# / WPF** League of Legends companion overlay focused on **Challenger+ / Master+** draft decisions, live OP.GG high-elo builds, enemy threat adaptation, and real-time macro coaching.

---

## Why HopeDiff?

- **Zero-Lag Native UI**: Built in C# (.NET 9 WPF) with hardware-friendly UI updates, lazy tab rendering, and in-place live HUD updates so changing tabs or updating live gold/items stays instantaneous.
- **100% Read-Only Official APIs**: Uses only the official **League Client API (LCU)** (`lockfile`) and **Riot Live Client Data API** (`https://127.0.0.1:2999`) — no memory reading, no DLL injection, no scripts.
- **Challenger+ / Master+ First**: Pulls real high-elo starter items, boots, core paths, situational items, rune pages, skill max order, and matchup win rates across all **173 champions**, dynamically ranking the **Best Build** for the specific match you are in.
- **4 Languages Built-In**: Full UI, item/rune names, archetype gameplans, and coaching alerts in **English (`en_US`)**, **Português BR (`pt_BR`)**, **Español (`es_ES`)**, and **日本語 (`ja_JP`)** with instant header switching (`PT / EN / ES / JA`).

---

## Key Features

### 1. Best Picks & Draft Composition Radar (`Best Picks` Tab)
- Scores champions in your role using:
  - Lane matchup counters and blind-pick safety
  - Team damage split (**AD / AP**) and comp balance (**Frontline, Engage, Peel, Tanks**)
  - Enemy comp answers (anti-dive, anti-tank, anti-heal, mobility checks)
  - Team synergies (e.g., knockup setups for Yasuo/Samira)
  - Live patch buffs/nerfs and your optional personal **Comfort Pool**
- Clicking any recommended champion previews or locks their build and gameplan immediately.

### 2. High-Elo Adaptive Builds & One-Click Runes (`Build` & `◫ Build+Plan` Tabs)
- **Live OP.GG Master+ Sync** (`HighEloBuildService`): Fetches live high-MMR matchup statistics (including variant core paths, win rates, sample sizes, starters, boots, and summoner spells) and caches them locally for instant repeat loads.
- **Best Build Selection**: Automatically picks the highest-fit core path against the current enemy team (e.g., armor pen paths vs tank stacking, sustain/survivability vs assassins/burst, flat crit vs squishies) and explains **why** it won.
- **Smart Next-Buy & Threat Alerts**:
  - Tracks your live inventory & current gold (`127.0.0.1:2999`) to highlight the next optimal buy.
  - Detects when you already own completed Tier-2 boots (`IsBootsItem`) or any starter item so it never tells you to re-buy boots or redundant starters.
  - Flags situational adaptations against fed enemies (anti-heal vs Soraka/Aatrox/Vladimir, anti-shield vs Karma/Lulu/Janna, MR vs fed AP, %pen vs armor stackers) while strictly filtering out non-role items (for example, enchanter supports never get AD/crit carry recommendations).
- **One-Click Rune Import**: Pushes the active rune page directly into your League Client as `HopeDiff <Champion>` (replacing HopeDiff's previous page cleanly).
- **Split View (`◫ Build+Plan`)**: Displays Build & Gameplan side-by-side in one wide view so you never have to tab-swap mid-game.

### 3. Live Patch Meta Tier List (`Meta` Tab)
- Parses official Riot Patch Notes and Data Dragon releases in your chosen locale.
- Explains **why each champion is strong in the current patch**, filterable by lane (`ALL / TOP / JUNGLE / MID / ADC / SUPPORT`) or `Changed Only`, plus optional Riot API Challenger leaderboard integration.

### 4. Gameplan & Predictive Jungle Radar (`Coach` Tab + Always-Visible Banner)
- **Live Phase Plan**: Laning wave script, power spikes, win conditions, and mid/late-game objectives tailored to your champion's archetype and lane opponent.
- **Predictive Jungle Radar**: Estimates enemy jungler pathing (Top vs Bot clear, 3-camp vs full-clear ward timers, Lv6 ult-gank windows for Nocturne/Fiddlesticks/Evelynn/etc.) based on game time and recent kill/assist events.
- **Upcoming Wave / Objective Alerts**: Surfacing cannon waves, Voidgrubs/Herald/Dragon spawn countdowns, and CS/min pace vs high-MMR targets in the top banner.

### 5. Post-Match & Manual Feedback (`💬`)
- After any live match lasting **2+ minutes**, HopeDiff offers a quick thumbs-up/down prompt with topic tags (`Build / Items`, `Boots / Starter`, `Counters / Runes`, `Jungle / Hints`, `Lag / Bug`) and a free-text comment box.
- You can also open feedback anytime from the `💬` header button or **Settings → Feedback & Community**.
- Every submission is saved locally to `data_cache/feedback_log.jsonl`, copied to your clipboard as Markdown, and can optionally submit straight to a **Discord Webhook**, **Formspree/HTTP endpoint**, or **GitHub Issues** URL configured in Settings.

---

## How It Works (Architecture)

```text
HopeDiff (WPF Overlay)
 ├── Local Game Integration (RiotLocalService.cs)
 │    ├── Auto-scans fixed drives, Program Files & LeagueClientUx process for lockfile
 │    ├── LCU HTTPS (127.0.0.1:<port>) ──▶ Champ Select picks/bans/roles + One-Click Rune Import
 │    └── Live Client Data API (127.0.0.1:2999) ──▶ Game clock, items, gold, KDA, CS, drake/baron events
 │
 ├── Static & Live Game Data
 │    ├── DataDragonService.cs ──▶ Caches patch versions, champions, items, runes & summoners in data_cache/
 │    ├── HighEloBuildService.cs ──▶ Queries OP.GG Master+ MCP endpoint (6h disk/memory cache + request deduplication)
 │    └── MetaSyncService.cs ──▶ Syncs Riot Patch Notes + tier adjustments per locale
 │
 ├── Coaching & Translation Core
 │    ├── CoachEngine.cs ──▶ Draft scoring, Best Build selector, threat detection, jungle radar & phase gameplans
 │    ├── Assets/knowledge_base.json ──▶ 173 champion profiles, archetypes, counters, synergies & OP.GG base overrides
 │    ├── Assets/i18n.json & LocalizationService.cs ──▶ UI strings, coach templates & 21 localized archetypes
 │    └── FeedbackService.cs ──▶ JSONL local log, clipboard Markdown export & Discord/Formspree/GitHub dispatch
 │
 └── Overlay Window Management (Win32Overlay.cs)
      ├── WS_EX_TOOLWINDOW + WS_EX_NOACTIVATE (prevents stealing clicks/focus from League)
      ├── Temporarily enables activation only while typing in TextBox/PasswordBox fields
      └── Hotkey polling: Show/Hide (F9 default, customizable) & Ghost Click-Through (F7)
```

### Repository Layout

- [`ApexCoachNative/`](ApexCoachNative/) — Main C# / .NET 9 WPF desktop application (`HopeDiff.exe`)
  - [`Models/Models.cs`](ApexCoachNative/Models/Models.cs) — Settings, DataDragon, OP.GG, Draft, Coach, and KB data models
  - [`Services/`](ApexCoachNative/Services/) — `CoachEngine`, `DataDragonService`, `HighEloBuildService`, `MetaSyncService`, `RiotLocalService`, `FeedbackService`, `LocalizationService`
  - [`Interop/Win32Overlay.cs`](ApexCoachNative/Interop/Win32Overlay.cs) — Always-on-top, click-through (`WS_EX_TRANSPARENT`), non-activating overlay & safe text-input focus switching
  - [`Assets/`](ApexCoachNative/Assets/) — Compiled `knowledge_base.json` and `i18n.json`
- [`HopeDiffInstaller/`](HopeDiffInstaller/) — Standalone .NET Framework 4.8 Windows GUI Installer & Uninstaller (`HopeDiff-v2.0-Setup.exe`)
- [`build_release.ps1`](build_release.ps1) — One-command publisher creating self-contained `Setup.exe` & `Portable.zip` in `dist/`
- [`knowledge_base.py`](knowledge_base.py), [`draft_advisor.py`](draft_advisor.py), [`i18n.py`](i18n.py), [`i18n_data.py`](i18n_data.py) — Knowledge-base generators and Python test harness ([`tests/`](tests/))

---

## Installation & Usage (End Users)

> **Important:** Install or extract HopeDiff **outside** `Riot Games\League of Legends` (for example `%LocalAppData%\HopeDiff` or `D:\HopeDiff`). Riot Client's integrity check deletes unrecognized folders inside League's directory during updates.

1. Download **`HopeDiff-v2.0-Setup.exe`** (installer) or **`HopeDiff-v2.0-Portable-win-x64.zip`** (self-contained portable ZIP — no .NET runtime or Python installation required).
2. In League of Legends **Video Settings**, set **Window Mode** to **Borderless** (Windows cannot draw desktop overlays on top of Exclusive Fullscreen).
3. Launch **HopeDiff**:
   - **Show / Hide Overlay**: `F9` (configurable to `F8`, `F10`, `F12`, `Insert` in Settings)
   - **Ghost / Click-Through Mode**: `F7` (lets mouse clicks pass straight through the overlay in-game)
   - **Compact Pill**: `—` in the title bar
   - **Drag / Resize**: Drag the title bar to move; drag `◢` in the bottom-right corner to resize

---

## Building from Source (Developers)

**Prerequisites:**
- [.NET 9 SDK](https://dotnet.microsoft.com/) (Windows Desktop targeting)
- Windows 10/11 (x64)

```powershell
# 1. Run standard Release build
dotnet build .\ApexCoachNative\ApexCoach.csproj -c Release

# 2. Build self-contained Setup.exe + Portable ZIP into .\dist\
powershell -ExecutionPolicy Bypass -File .\build_release.ps1

# 3. Run Python engine & KB unit tests
python -m unittest discover -s .\tests -v
```

---

## Disclaimer

HopeDiff is a community companion tool and isn't endorsed by Riot Games and doesn't reflect the views or opinions of Riot Games or anyone officially involved in producing or managing League of Legends. All League client reads strictly use Riot's documented local read-only endpoints.
