I'll finish this ReadMe soon lol.

Here's what you need to know!

## Requirements

- Windows 10 or Windows 11
- .NET 10 SDK
- FFmpeg
- FFprobe
- Windows H.264/AAC playback support

## Installation

Install FFmpeg using the Windows Manager:

```powershell
winget install --id Gyan.FFmpeg -e
```

Verify that the required tools are installed:

```powershell
dotnet --version

ffmpeg -version

ffprobe -version
```

## Building and Running

Navigate to the project directory and execute:

```powershell
dotnet restore

dotnet build

dotnet run
```

## Keyboard Shortcuts

| Shortcut | Action |
|----------|--------|
| Space | Play or pause |
| Ctrl + O | Open videos |
| Left Arrow | Rewind 5 seconds |
| Right Arrow | Fast-forward 5 seconds |
| M | Toggle mute |
| F11 | Toggle fullscreen |
| Escape | Exit fullscreen |
| Double-click video | Toggle fullscreen |

## Using the Video Editor

1. Open Olley's Video Player.
2. Click **Video editor** in the application header.
3. Add one or more video files.
4. Select a clip from the clip sequence.
5. Adjust its start and end points, volume, speed or audio fades.
6. Click **Apply clip settings**.
7. Split, duplicate, remove or reorder clips as necessary.
8. Select the desired export resolution, frame rate and quality.
9. Click **Export MP4**.

Editing operations do not modify the original source videos.

## Video Conversion Cache

Automatically converted videos are stored in:

```text
%LOCALAPPDATA%\OlleysVideoPlayer\VideoCache
```

Previously converted videos can be reused to avoid unnecessary conversion.

Close the application before manually clearing the cache.

## Project Structure

```text
OlleysVideoPlayer/
├── .vscode/
│   └── settings.json
├── App.xaml
├── App.xaml.cs
├── MainWindow.xaml
├── MainWindow.xaml.cs
├── MainWindow.Ui.cs
├── MainWindowEditor.cs
├── EditorWindow.xaml
├── EditorWindow.xaml.cs
├── VideoConverter.cs
├── VideoEditor.cs
├── OlleysVideoPlayer.csproj
└── README.md
```

## Technologies

- C#
- .NET 10
- Windows Presentation Foundation (WPF)
- XAML
- FFmpeg
- FFprobe
- JSON
