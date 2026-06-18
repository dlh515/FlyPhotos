# FlyPhotos — Claude Code Notes

## Project overview

FlyPhotos is a C# WinUI 3 desktop photo viewer for Windows (Windows App SDK, .NET 10).
This repo is a fork of [riyasy/FlyPhotos](https://github.com/riyasy/FlyPhotos).
The fork adds a **slideshow feature** (see below) that has been submitted upstream.

- Fork remote: `origin` → `https://github.com/dlh515/FlyPhotos.git`
- Upstream remote: `upstream` → `https://github.com/riyasy/FlyPhotos.git`

## Build instructions

### Prerequisites

- Visual Studio 2022 (installed as version **18**, not "2022" in the path)
- Windows App SDK workload installed in VS
- .NET 10 SDK (only available via VS — the standalone CLI ships .NET 9 and will fail with NETSDK1045)

### Building from Visual Studio

1. Open `Src/FlyPhotos.slnx` in Visual Studio 2022.
2. Dismiss the prompt about `FlyPhotosSetup.wixproj` (WiX installer project — not needed for development builds).
3. Select the `FlyPhotos (Unpackaged)` launch profile from the debug toolbar dropdown.
4. Build → Build Solution (Ctrl+Shift+B), then F5 to run.

> **Do NOT use the `FlyPhotos (Package)` / MsixPackage profile** — it requires MSIX packaging infrastructure and will fail in a dev environment.

### Building from the command line

Use MSBuild from the Visual Studio installation directly (not `dotnet build`):

```
"C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\amd64\MSBuild.exe" Src\FlyPhotos\FlyPhotos.csproj /p:Configuration=Debug /p:Platform=x64
```

### Key project properties (`FlyPhotos.csproj`)

- Target framework: `net10.0-windows10.0.22621.0`
- Platforms: `x64`, `ARM64`
- `WindowsPackageType=None` (unpackaged)
- `WindowsAppSDKSelfContained=true`

## Repo structure

```
Src/
  FlyPhotos/                          # Main app project
    Core/Model/                       # Domain enums and models
    Display/Controllers/              # Photo loading, caching, navigation logic
    Infra/Configuration/              # AppSettings (persisted user preferences)
    UI/Views/                         # XAML windows and code-behind
    UI/Behaviors/                     # WinUI attached behaviors
  FlyPhotosSetup/                     # WiX installer (ignore for dev builds)
  FlyNativeLib/ FlyNativeLibHeif/     # Native C++ image decoding
  fly_rust_bridge/                    # Rust interop bridge
```

## Architecture notes

### Photo cache tiers

The app maintains two cache tiers around the currently displayed photo:

- **Preview tier** — lower-resolution, fast to load; kept for a wide window of neighbors
- **HQ tier** — full resolution; kept for a narrow window of neighbors

Both tiers are indexed by **sorted position** (alphabetical/date order) by default. When shuffle mode is active the cache is reorganized around **shuffle-list position** instead, so upcoming shuffled photos are pre-cached regardless of their position in sort order.

### Key navigation pattern

`_keyPressCounter` / `IsContinuousKeyPress()` in `PhotoDisplayController` throttles rapid navigation to prevent concurrent HQ loads from crashing the app. Any code path that triggers navigation must increment this counter via `Interlocked.Increment(ref _keyPressCounter)`.

### Sorted key list thread safety

`PhotoDisplayController` exposes the sorted photo key list as `IReadOnlyList<int>` (a volatile snapshot). This type does not have `IndexOf` — use a manual `for` loop to search it.

### Fluent Icons in XAML

Button icons use private-use Unicode characters from the Fluent Icons font (font family key `{StaticResource FluentIcons}`). These characters (e.g., U+E768 play, U+E769 pause) are stored as raw UTF-8 bytes in XAML files. The Edit tool may show them as empty strings. If an Edit involving those characters fails due to string-matching, use PowerShell `[System.IO.File]::ReadAllText` / `WriteAllText` for the replacement.

## Slideshow feature (added in this fork)

### User-facing behavior

- Play/pause **ToggleButton** in the main button panel (between ButtonNext and ButtonPrevPage)
- Three states: **Playing** (timer running), **Paused** (timer stopped, shuffle list preserved), **Stopped** (shuffle discarded)
- Escape stops the slideshow; a second Escape closes the window
- Manual navigation (arrow keys, prev/next buttons, mouse wheel) pauses the timer and, in shuffle mode, moves through the shuffled order rather than sort order
- Window focus loss pauses the slideshow (configurable)
- Delete during slideshow removes the photo from the shuffle list and advances to the shuffle-next photo; timer resets for the new photo
- Timer arms *after* the photo transition completes, so slow-loading photos always get their full display time

### Settings (new "Slideshow" card in Settings window)

| Setting | Type | Default |
|---|---|---|
| `SlideshowDelaySeconds` | int (1–60) | 5 |
| `SlideshowRandomOrder` | bool | false |
| `SlideshowLoop` | bool | true |
| `SlideshowPauseOnFocusLoss` | bool | true |

### Files changed

| File | What was added |
|---|---|
| `Infra/Configuration/AppSettings.cs` | 4 new settings properties |
| `Core/Model/Enums.cs` | `SlideshowState` enum (Stopped / Playing / Paused) |
| `Display/Controllers/PhotoDisplayController.cs` | Shuffle list (`_shuffleList`, `_shufflePosition`), `InitShuffle()`, `ClearShuffle()`, `FlySlideshow()`, `FlySlideshowManual()`, `PreWarmNextSlideshowPhoto()`, `FindShuffleNeighborKeys()`, modifications to `UpdateCacheLists()` and `DeleteCurrentPhoto()` |
| `UI/Views/PhotoDisplayWindow.xaml` | `ButtonSlideshow` ToggleButton |
| `UI/Views/PhotoDisplayWindow.xaml.cs` | `_slideshowTimer`, `_slideshowState`, `StartSlideshow()`, `PauseSlideshow()`, `ResumeSlideshow()`, `StopSlideshow()`, `ArmSlideshowTimer()`, focus-loss handler, manual navigation routing via `ManualNavigate()` |
| `UI/Views/Settings.xaml` | Slideshow `SettingsExpander` with `NumberBox` and three `ToggleSwitch` controls |
| `UI/Views/Settings.xaml.cs` | Initialization and event handlers for the 4 slideshow settings controls |

### Shuffle implementation

- Fisher-Yates shuffle of all sorted keys; list is rotated so the current photo lands at position 0
- `_shuffleList` is a `List<int>` of photo keys; `_shufflePosition` tracks the current index
- While shuffle is active, `UpdateCacheLists()` calls `FindShuffleNeighborKeys()` instead of `FindNeighborKeys()` so the cache covers shuffle neighbors, not sorted neighbors
- `ClearShuffle()` clears the list, then immediately calls `UpdateCacheLists()` and signals the preview tier to rebuild the sorted cache — this ensures seamless navigation after stopping the slideshow

## Submitting changes upstream

The slideshow feature is in a single commit (`1dab236`). To create a PR without including `CLAUDE.md`:

```
git checkout -b feature/slideshow upstream/main
git cherry-pick 1dab236
git push origin feature/slideshow
# open PR from dlh515/FlyPhotos:feature/slideshow → riyasy/FlyPhotos:main
```
