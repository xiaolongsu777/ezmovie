# ezmovie

`ezmovie` is a Windows 10/11 desktop tool for screen capture, recording, screenshots, and local/LAN streaming.

## Highlights

- WinUI 3 desktop app with the finalized card-style UI
- Screenshot, recording, and streaming modes
- Screen, window, and region target selection
- Built-in local preview and LAN sharing address generation
- Stream code generation for linking with QuickLAN local stream import
- FFmpeg-based recording and streaming pipeline
- Microphone, system audio loopback, and mixed-audio support

## Project Layout

- `src/ezmovie.App/`: WinUI 3 application shell and interaction logic
- `src/ezmovie.Core/`: core models and service contracts
- `src/ezmovie.Infrastructure/`: settings, capture, encoding, and streaming implementation

## Build

Requirements:

- .NET 8 SDK
- Windows App SDK build environment
- Visual Studio 2022 Build Tools or Visual Studio 2022
- Local FFmpeg binary placed at `tools/ffmpeg/ffmpeg.exe`

Recommended build command:

```powershell
C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe ezmovie.sln /restore /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:WindowsAppSDKSelfContained=true
```

## Packaging

The current installer is built from the top-level `dist/` directory and outputs:

```text
dist/ezmovie-setup.exe
```

## Notes

- The repository does not include the FFmpeg executable itself to avoid storing oversized binaries in Git history.
- For releases, use the generated installer package rather than committing local build output.
- `ezmovie` is designed to work together with QuickLAN for local stream import and LAN viewing scenarios.
