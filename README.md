# Popup Catcher

Ever see a black Command Prompt or PowerShell box flash up and vanish before you can read it? Popup Catcher is a small Windows tray app that records what it was.

For each popup it shows:

- the full command, with encoded PowerShell commands decoded
- the programs it started
- what launched it (scheduled task, Windows service, another app), traced back as far as possible
- when it ran, how long it lasted, and its exit code

## Requirements

64-bit Windows 10 or 11 with .NET Framework 4.x (included with Windows). Developed and tested on Windows 11.

## Build

Run `build.cmd`. It uses the C# compiler that ships with Windows, so there is nothing to install. It produces `PopupCatcher.exe`.

## Use

1. Run `PopupCatcher.exe` and accept the administrator prompt. Windows only lets administrators trace every process.
2. Leave it running. Closing the window keeps it recording in the tray.
3. When something flashes, click the notification or the row in the list to see the details.

Right-click the tray icon to turn notifications on or off, start with Windows, or quit. **Start with Windows** copies the app to `Program Files\PopupCatcher` and creates a scheduled task named `PopupCatcher`.

## Limits

- It only records while it is running.
- It records commands and programs, not the text printed inside the window. For a script file, you see its name and the programs it ran, not each line.
- Windows Terminal hosts other programs' windows, so those are matched by timing and marked as a best guess.
- Background commands that never showed a window are hidden unless you tick **Also show background ones**, and are not saved to disk.

## Privacy

Nothing is sent anywhere. History is stored in `%LOCALAPPDATA%\PopupCatcher\history.jsonl`. Command lines can contain passwords or tokens, so check before sharing it.

## How it works

| File | Purpose |
| --- | --- |
| `Etw.cs` | Real-time kernel process trace (ETW), which catches even very short-lived processes |
| `Tracker.cs` | Links processes, console hosts and visible windows into one popup record |
| `App.cs` | Window, tray icon, notifications, history and startup option |

`PopupCatcher.exe --test 60` records everything, including background commands, then exits after 60 seconds.
