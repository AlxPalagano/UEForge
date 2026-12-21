<p align="center">
  <img src="Assets/logo.png" alt="UE Forge Logo" width="112" />
</p>

<h1 align="center">UE Forge</h1>

<p align="center">
  A fast, lightweight, dark-mode Windows desktop launcher and C++ builder for Unreal Engine 4/5 projects — designed as a clean, reusable replacement for per-project <code>BuildAndRun.bat</code> scripts.
</p>

![UE Forge Screenshot](Assets/screenshot.png)

## Features

- **Multi-Project Auto-Discovery:** Scans one or more configured project folders for `*.uproject` files, automatically reading thumbnails (`<Project>.png` / `Saved/AutoScreenshot.png`), engine versions, C++ vs Blueprint status, and `Source\*Editor.Target.cs` targets (including custom targets such as `LyraEditor`).
- **Multi-Drive Engine Detection:** Automatically detects installed Unreal Engine builds across Windows Registry, Epic Games Launcher (`LauncherInstalled.dat`), and common install paths on `C:`–`G:`, plus custom/source engine builds.
- **Smart Build & Run (1-Click):** Checks root `Source/` and all enabled C++ plugins recursively at any nesting depth (including `Plugins/GameFeatures/*`), validates per-plugin `Binaries/Win64` DLLs, Engine `BuildId` compatibility, and Live Coding patch DLLs. Launches `UnrealEditor.exe` immediately when binaries are up-to-date (or for Blueprint-only projects), and runs an incremental UBT build first whenever C++ or plugin code changed.
- **Per-Project Running Editor Guard:** Detects whether `UnrealEditor.exe` is running *for that specific `.uproject`*, displays a live **Running** badge with a **Close Editor** button, and prompts cleanly before C++ rebuilds so DLLs aren't locked.
- **Engine-Wide Live Coding Guard:** Before any C++ build, checks every `UnrealEditor.exe` / `UnrealEditor-Cmd.exe` / `LiveCodingConsole.exe` started from the same engine (any project, or the Project Browser) plus the engine's Live Coding lock, which otherwise makes UBT fail with *"Unable to build while Live Coding is active"*. Offers to close them (waiting on save prompts, force-closing only if you agree), then builds. **Build & Run** on a running but out-of-date project now closes, rebuilds and reopens it.
- **Full Developer Action Set:**
  - **Build & Run** / **Launch Only**
  - **Build Editor** (incremental UBT compile)
  - **Clean Rebuild** (recursively clears project & source-compiled plugin `Binaries`/`Intermediate` while preserving `Binaries/ThirdParty` and precompiled `bUsePrecompiled` plugins, regenerates `.sln`, full compile)
  - **Regen `.sln`** & **Open in IDE**
  - **Package Win64** (`RunUAT BuildCookRun`)
  - **Open Folder** & **Latest Log** (`Saved/Logs/<Project>.log`)
  - **Per-Project Engine Override** dropdown
- **Live Color-Coded Build Console:** Collapsible console drawer streaming UBT/UAT output with `[N/M]` progress bar parsing, elapsed timer, cancel support, and copy/clear actions.
- **Search, Filters & Favorites:** Filter by All, Favorites (`★`), C++, Blueprint, or Running; sort by Recent, Name, or Engine Version. Settings persist in `%AppData%\UELauncher\settings.json`.

## Quick Start (Prebuilt Release)

1. Download `UELauncher.exe` from the [Releases](https://github.com/AlxPalagano/UEForge/releases) page.
2. Make sure the [.NET 9.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/9.0) is installed on Windows 10/11.
3. Run `UELauncher.exe` and click **Folders & Engines** to add your Unreal project folders if they aren't auto-detected.

## Build from Source

Requires Windows 10/11 and the [.NET 9.0 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0).

```powershell
dotnet publish UELauncher.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o publish
```

The single-file executable is written to `publish\UELauncher.exe`.

## License

MIT — see [LICENSE](LICENSE).
