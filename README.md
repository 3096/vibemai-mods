# vibemai-mods

A collection of open-source MelonLoader mods for Sinmai, built with modern SDK-style C# projects and unit-tested core logic.

## Mods

| Mod | Version | Description |
| --- | --- | --- |
| [`PrecisionTiming`](src/PrecisionTiming/) | `1.0.0` | Sample-accurate 48 kHz answer sound and sub-millisecond async input timestamping at locked 60 FPS. |

---

## PrecisionTiming

In stock Sinmai, both answer-sound playback and input judgment are quantized to Unity's 60 FPS render loop (16.67 ms per frame), with CRIWARE's 120 Hz (8.33 ms) Atom Server adding further start jitter to answer sounds. `PrecisionTiming` fixes both bottlenecks while preserving stock channel routing, mixing, and mean judgment timing.

### What it fixes

1. **Sample-accurate 48 kHz Answer Sound (`PrecisionAnswerSound`)**
   - Suppresses the frame-quantized `SE_GAME_ANSWER` call during active gameplay and renders answer sounds directly into CRIWARE's 48 kHz 8-channel ASR mixer via `CriAtomExAuxIn`.
   - Anchors chart timestamps to the 48 kHz DAC sample counter using a two-stage PLL (fast acquire during pre-roll, slow track during gameplay, hard re-anchor on seek or practice-mode loop).
   - Captures the game's native `SE_GAME_ANSWER` PCM waveform (or loads an optional custom 48 kHz 16-bit PCM WAV), preserving stock speaker/headphone volume and 8-channel ASR routing.
   - Uses a pure-native x64 `CriAudioReadStream` callback (`NativeAudioRing`) backed by a lock-free stereo ring buffer, so CRIWARE's real-time audio thread is never attached to Mono's Boehm GC — eliminating GC-induced audio pops during menus and scene transitions.
   - Only creates/runs the AuxIn stream and producer thread while a chart is actively playing (`GameProcess`).

2. **Sub-millisecond Async Input Timestamping (`PrecisionInput`)**
   - Timestamps rising physical edges asynchronously when they arrive from hardware instead of snapping them to the 60 FPS `Update()` frame boundary:
     - **ADX HID** (via AquaMai `AdxHidInput` `HidRawIO.Read` & `InputLatch.Update`)
     - **Serial Touch Panel** (via `IO.NewTouchPanel.GetSwitchData`)
     - **Keyboard** (via a dedicated Win32 Raw Input background thread)
   - Aligns each timestamp to `NotesManager.GetCurrentMsec()` (anchored per frame via `NotesManager.UpdateTimer`, compatible with AquaMai `PracticeMode` speed scaling) and shifts by `+25.0 ms` (`StockMeanFrameDelayMs`) so your existing offset calibration remains centered while removing the `±8.33 ms` frame quantization.

### Installation

1. Install [MelonLoader](https://github.com/LavaGang/MelonLoader) for Sinmai.
2. Copy `PrecisionTiming.dll` into `<GameDir>\Mods\`.
   - `PrecisionTiming.dll` is completely self-contained (no extra `UserLibs` DLLs required).
3. Launch the game once to generate the `[PrecisionTiming]` section in `UserData\MelonPreferences.cfg`.

### Configuration (`UserData\MelonPreferences.cfg`)

```ini
[PrecisionTiming]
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

### Live A/B Hotkeys

- **`F7`** — Toggle Precision Input on/off at runtime.
- **`F8`** — Toggle Precision Answer Sound on/off at runtime (falls back to stock `SE_GAME_ANSWER`).
- Set `EnableHotkeys = false` or bind either key to `"None"` to disable hotkeys.

---

## Building from Source

### Prerequisites

- Windows x64
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (or newer)
- A local Sinmai installation with MelonLoader installed (only required to build mod DLLs; **not** required to run unit tests)

### Running Unit Tests (no game files required)

```powershell
dotnet test tests/PrecisionTiming.Tests/PrecisionTiming.Tests.csproj -c Release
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
│   └── PrecisionTiming/
│       ├── PrecisionTiming.Core/      # Pure-logic library (net8.0, zero Unity/CRIWARE deps)
│       └── PrecisionTiming/           # Self-contained MelonLoader mod (net472, x64)
└── tests/
    └── PrecisionTiming.Tests/         # xUnit test suite (runs in CI without game files)
```

### Adding a New Mod

1. Create `src/<ModName>/<ModName>/<ModName>.csproj` targeting `net472` with `<IsMelonMod>true</IsMelonMod>` and `<PlatformTarget>x64</PlatformTarget>`. `Directory.Build.targets` automatically wires up `MelonLoader`, `0Harmony`, `Assembly-CSharp`, `Assembly-CSharp-firstpass`, `AMDaemon.NET`, and `UnityEngine` references (all `Private=false`) plus `-p:DeployToGame=true`.
2. Put testable pure logic into `src/<ModName>/<ModName>.Core/` (`net8.0`) and compile its `*.cs` files into the mod `.csproj` so the released mod stays a single drag-and-drop DLL.
3. Add xUnit tests under `tests/<ModName>.Tests/` and register the new projects in `vibemai-mods.sln`.

---

## License

Licensed under the [GNU General Public License v3.0](LICENSE) (`GPL-3.0-or-later`).
