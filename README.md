# vibemai-mods

A collection of open-source MelonLoader mods for Sinmai, built with modern SDK-style C# projects and unit-tested core logic.

## Mods

| Mod | Version | Description |
| --- | --- | --- |
| [`PrecisionTiming`](src/PrecisionTiming/) | `1.0.0` | Sample-accurate 48 kHz answer sound and sub-millisecond async input timestamping at locked 60 FPS. |
| [`AdvancedSettings`](src/AdvancedSettings/) | `1.0.0` | Per-player advanced gameplay settings: independent **Note Refresh Rate** (60 Hz arcade feel on high-Hz monitors) and **Judgement Timing B - Auto** (per-chart max-101%-score Timing B optimization & persistence). |

---

## PrecisionTiming

In stock Sinmai, both answer-sound playback and input judgment are quantized to Unity's 60 FPS render loop (16.67 ms per frame), with CRIWARE's 120 Hz (8.33 ms) Atom Server adding further start jitter to answer sounds. `PrecisionTiming` fixes both bottlenecks while preserving stock channel routing, mixing, and mean judgment timing.

### What it fixes

1. **Sample-accurate 48 kHz Answer Sound (`PrecisionAnswerSound`)**
   - Suppresses the frame-quantized `SE_GAME_ANSWER` call during active gameplay and renders answer sounds directly into CRIWARE's 48 kHz 8-channel ASR mixer via `CriAtomExAuxIn`.
   - Anchors chart timestamps to the 48 kHz DAC sample counter using a two-stage PLL (fast acquire during pre-roll, slow track during gameplay, hard re-anchor on seek or practice-mode loop).
   - Captures the game's native `SE_GAME_ANSWER` PCM waveform (or loads an optional custom 48 kHz 16-bit PCM WAV), preserving stock speaker/headphone volume and 8-channel ASR routing.
   - Uses a pure-native x64 `CriAudioReadStream` callback (`NativeAudioRing`) backed by a lock-free stereo ring buffer that hardware-stamps each CRIWARE ASR pull with `lfence + rdtsc`, giving sub-microsecond DAC clock anchoring with zero producer-thread wake jitter while keeping CRIWARE's real-time audio thread completely invisible to Mono's Boehm GC.
   - Only creates/runs the AuxIn stream and producer thread while a chart is actively playing (`GameProcess`).

2. **Sub-millisecond Async Input Timestamping (`PrecisionInput`)**
   - Timestamps rising physical edges asynchronously when they arrive from hardware instead of snapping them to the 60 FPS `Update()` frame boundary:
     - **ADX HID** (via AquaMai `AdxHidInput` `HidRawIO.Read` & `InputLatch.Update`)
     - **Serial Touch Panel** (via `IO.NewTouchPanel.GetSwitchData`)
     - **Keyboard** (via a dedicated Win32 Raw Input background thread)
   - Aligns each timestamp to `NotesManager.GetCurrentMsec()` (anchored per frame via `NotesManager.UpdateTimer`, compatible with AquaMai `PracticeMode` speed scaling) and shifts by `+25.0 ms` (`StockMeanFrameDelayMs`) so your existing offset calibration remains centered while removing the `±8.33 ms` frame quantization.

3. **Unified Audio–Visual Hardware Offset Calibration (`VisualOffsetMs`)**
   - Adds an unbounded, millisecond-precision visual delay to `UserOption.GetAdjustMSec()` (leaving each player's in-game Judge A at `0.0`) while automatically counter-shifting `PrecisionAnswerSound` so **Answer Sound stays strictly locked to BGM**.
   - Positive `VisualOffsetMs` delays chart visuals later relative to audio (making `AUD − VIS` more negative — e.g., matching an official cabinet's `~−19 ms` AV offset on low-latency monitors or higher-latency PC audio paths).

4. **One-Time Settled Chart-Start Alignment (`EnableStartupFrameSync`)**
   - In stock Sinmai, `NotesManager.StartPlay(0f)` starts its `Stopwatch` ~92–100 ms *before* `_gameMovie.Play(0)` and `SoundManager.StartMusic()` run. At 120 Hz, `11 × 8.333 ms = 91.67 ms` sits right on SEGA's `ElapsedMilliseconds > 91` integer threshold (randomly shifting BGM start by `8.33 ms`), while video decode startup hitches randomize the initial VSync phase across a full `1/FPS` window.
   - `StartupClockAligner` waits ~10 settled render frames after `StartMusic()`, snaps the chart clock **once** to `100.0 ms + round(elapsed / framePeriod) * framePeriod` (fixing the 120 Hz BGM frame-11/12 jump and locking the starting VSync phase), and never touches the clock again so audio and input free-run decoupled from render frames.

### Installation

1. Install [MelonLoader](https://github.com/LavaGang/MelonLoader) for Sinmai.
2. Copy `PrecisionTiming.dll` into `<GameDir>\Mods\`.
   - `PrecisionTiming.dll` is completely self-contained (no extra `UserLibs` DLLs required).
3. Launch the game once to generate the `[PrecisionTiming]` section in `UserData\MelonPreferences.cfg`.

### Configuration (`UserData\MelonPreferences.cfg`)

```ini
[PrecisionTiming]
VisualOffsetMs = 0.0
EnableStartupFrameSync = true
EnablePrecisionAnswerSound = true
AnswerSoundOffsetMs = 0.0
AnswerSoundGain = 1.0
AnswerSoundWavPath = ""
EnablePrecisionInput = true
InputOffsetMs = 0.0
EnableHotkeys = true
ToggleInputKey = "F7"
ToggleAnswerSoundKey = "F8"
```

The three offset dials are orthogonal and measured in milliseconds:
- **`AnswerSoundOffsetMs`** — Fine-trims `PrecisionAnswerSound` relative to BGM (`ANS − BGM = 0`).
- **`VisualOffsetMs`** — Shifts chart visuals relative to all audio (`BGM` + `ANS`), keeping `ANS` locked to `BGM` (`+X` ms shifts `AUD − VIS` by `−X` ms).
- **`InputOffsetMs`** — Shifts precision input judgment center relative to the stock 60 FPS mean.

### Live A/B Hotkeys

- **`F7`** — Toggle Precision Input on/off at runtime.
- **`F8`** — Toggle Precision Answer Sound on/off at runtime (falls back to stock `SE_GAME_ANSWER`).
- Set `EnableHotkeys = false` or bind either key to `"None"` to disable hotkeys.

---

## AdvancedSettings

A per-player settings suite for Sinmai hosting multiple advanced gameplay options in one self-contained DLL (`AdvancedSettings.dll`).

### 1. Note Refresh Rate

Players used to an official 60 Hz arcade cabinet often prefer 60 FPS note motion even on 120 Hz, 240 Hz, or future 480 Hz monitors — while 1P and 2P may want different refresh rates on the same cabinet.

- **Independent 1P & 2P visual throttling:** Latches the visual chart timestamp per monitor side (`MonitorId = 0 / 1`) on every `stride`-th render frame for Taps, Breaks, Stars (including accumulated star spin), Holds, BreakHolds, Touch notes, TouchHold gauges, Slides, SlideFans, and Bar guides.
- **Native responsiveness preserved:** Input judgment (`NoteCheck()` / `PrecisionTiming`), hit explosions, judgment text, menus, and audio stay at full native display FPS.
- **Auto-detecting, future-proof option ladder:** Measures the actual running frame rate and generates power-of-2 stride steps down to `>= 1 Hz` (e.g. `120 → 60 → 30 → 15 → 7.5 → 3.75 → 1.875 Hz`, or `480 → 240 → 120 → 60 → ... → 1.875 Hz`).
- **Per-player persistence & prank-rate safety:** Saved by `UserID` to `UserData\AdvancedSettings\note_refresh_rate.txt` (`Native` auto-tracks monitor upgrades; explicit choices like `60Hz` stay `60Hz`). Guests never persist, and ultra-low prank rates below `MinPersistedRefreshHz` (default `30 Hz`) stay `(Session)` only.

### 2. Judgement Timing B - Auto

Adds an **`AUTO`** mode on top of the stock `-2.0 .. +2.0` Judgement Timing B range (`Option Select → Game Settings → Judgement Timing B`, past `+2.0`, plus a 1-tap **`Judge Timing B Auto`** toggle on AquaMai's **MOD** tab).

- **Per-chart persistence with cross-session fallback:** Uses the chart's previously saved optimal Timing B (`musicId + difficulty`) when available; for unplayed charts, inherits the player's **last played chart's** Timing B (persisted across play sessions in `UserData\AdvancedSettings\auto_timing_b.txt`).
- **Max-101%-score post-song optimization:** Records every note's raw judgment delta (Tap, Break, Ex, Touch, Hold/BreakHold/TouchHold head + body release stats, Slide + lastWaitTime), finds the Timing B that maximizes the exact **101.0000%** achievement score (breaking ties by highest DX score, then centering on the player's hit distribution), and updates `GameScoreList` (`Achivement`, `DxScore`, `Combo`/`MaxCombo`, `Fast`/`Late`, per-note counts, `ComboType`, `SyncType`, `VsRank`) **before** the end-of-song banner, Result screen, Rating update, local save, Ghost upload, and AquaMai `ImmediateSave` per-song upload.

### Installation & Configuration

1. Copy `AdvancedSettings.dll` into `<GameDir>\Mods\`.
2. In-game:
   - **Note Refresh Rate:** Option Select → **MOD** tab → **Note Refresh Rate** (requires AquaMai).
   - **Judgement Timing B - Auto:** Option Select → **Game Settings** → **Judgement Timing B** (scroll past `+2.0` to `AUTO`), or Option Select → **MOD** tab → **Judge Timing B Auto**.
3. Optional settings in `UserData\MelonPreferences.cfg`:

```ini
[AdvancedSettings]
EnableNoteRefreshRate = true
MinPersistedRefreshHz = 30.0
DefaultRefreshHz1P = 0.0
DefaultRefreshHz2P = 0.0
OverrideNominalDisplayHz = 0.0
EnableAutoTimingB = true
DefaultAutoTimingB1P = false
DefaultAutoTimingB2P = false
AutoTimingBMinFrame = -2.0
AutoTimingBMaxFrame = 2.0
AutoTimingBStepFrame = 0.1
```

---

## Building from Source

### Prerequisites

- Windows x64
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (or newer)
- A local Sinmai installation with MelonLoader installed (only required to build mod DLLs; **not** required to run unit tests)

### Running Unit Tests (no game files required)

```powershell
dotnet test tests/PrecisionTiming.Tests/PrecisionTiming.Tests.csproj -c Release
dotnet test tests/AdvancedSettings.Tests/AdvancedSettings.Tests.csproj -c Release
```

### Building Mod DLLs

1. Copy `Directory.Build.user.props.example` to `Directory.Build.user.props` (gitignored) and point `<GameDir>` at your game folder (the folder containing `MelonLoader\` and `Sinmai_Data\`):

   ```xml
   <Project>
     <PropertyGroup>
       <GameDir>D:\path\to\Sinmai</GameDir>
     </PropertyGroup>
   </Project>
   ```

   Alternatively, pass `-p:GameDir=...` on the command line or set the `MAI_GAME_DIR` environment variable.

2. Build the solution:

   ```powershell
   dotnet build vibemai-mods.sln -c Release
   ```

   Output DLLs are written to `src/<ModName>/<ModName>/bin/Release/<ModName>.dll`.

3. Optional — build and copy directly into `<GameDir>\Mods\`:

   ```powershell
   dotnet build src/PrecisionTiming/PrecisionTiming/PrecisionTiming.csproj -c Release -p:DeployToGame=true
   ```

---

## Repository Structure

```text
vibemai-mods/
├── Directory.Build.props              # Shared metadata, C# settings, and GameDir resolution
├── Directory.Build.targets            # Shared MelonLoader/Unity references & DeployToGame target
├── Directory.Build.user.props.example # Local GameDir template (copy to Directory.Build.user.props)
├── vibemai-mods.sln
├── src/
│   ├── PrecisionTiming/
│   │   ├── PrecisionTiming.Core/      # Pure-logic library (net8.0, zero Unity/CRIWARE deps)
│   │   └── PrecisionTiming/           # Self-contained MelonLoader mod (net472, x64)
│   └── AdvancedSettings/
│       ├── AdvancedSettings.Core/     # Pure-logic library (net8.0, zero Unity/AquaMai deps)
│       └── AdvancedSettings/          # Self-contained MelonLoader mod (net472, x64)
└── tests/
    ├── PrecisionTiming.Tests/         # xUnit test suite (runs in CI without game files)
    └── AdvancedSettings.Tests/        # xUnit test suite (runs in CI without game files)
```

### Adding a New Mod

1. Create `src/<ModName>/<ModName>/<ModName>.csproj` targeting `net472` with `<IsMelonMod>true</IsMelonMod>` and `<PlatformTarget>x64</PlatformTarget>`. `Directory.Build.targets` automatically wires up `MelonLoader`, `0Harmony`, `Assembly-CSharp`, `Assembly-CSharp-firstpass`, `AMDaemon.NET`, and `UnityEngine` references (all `Private=false`) plus `-p:DeployToGame=true`.
2. Put testable pure logic into `src/<ModName>/<ModName>.Core/` (`net8.0`) and compile its `*.cs` files into the mod `.csproj` so the released mod stays a single drag-and-drop DLL.
3. Add xUnit tests under `tests/<ModName>.Tests/` and register the new projects in `vibemai-mods.sln`.

---

## License

Licensed under the [GNU General Public License v3.0](LICENSE) (`GPL-3.0-or-later`).
