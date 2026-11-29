# 声匣 · MusicPlayer

A WinUI 3 desktop music player built for a local library of ~100,000 audio files.
C# / .NET 8 · WinUI 3 · MSIX packaged · Chinese UI.

![screenshot](docs/screenshot.png)

## Why it exists

Most players fall over somewhere past a few thousand files: startup re-scans everything, the
list freezes while it loads, and moving a folder wipes the metadata.

This one was built around those three problems.

## Features

- **Library scan** across drives with extension filtering and blacklisted system folders
- **Incremental index** — a launch only reads files that are new, never the whole library
- **Survives file moves** — a second index keyed by `size + file name` re-attaches metadata
  after a file is moved or renamed
- **Lyrics** — `.lrc` next to the file, fallback to embedded ID3 `USLT` / FLAC `LYRICS`,
  synced highlighting with a scroll-to-center
- **Playback modes** — sequential / shuffle / repeat-one, keyboard-friendly
- **Themes** — light and dark, switchable at runtime
- **Page carousel** — disc view ↔ lyrics view with a swipe-ish transition
- **Drag & drop** — drop files or folders onto the window to import
- **Search** — debounced (250 ms) because re-filtering 100k rows per keystroke is unusable
- **Manage mode** — multi-select, remove from library, delete from disk with confirmation

## What was actually hard

| Problem | Approach |
|---|---|
| 10-minute startup with ~100k files | Persist a compressed `path → duration` index; only read files missing from it |
| Moved/renamed files lose their duration | Second index `size + name → duration`, used as a fallback lookup |
| UI freezing during scans | Scan on a background task, update the bound collection incrementally instead of rebinding |
| Rebuilding a 100k-item list on every change | `ObservableCollection` with per-item add/remove, never a full `ItemsSource` reset |
| Cache written too often | Batch writes; flush on scan completion and on exit |
| Lyrics re-layout every frame | Keep a `seconds → TextBlock` index, only repaint the previous and current line |

## Project layout

`MainWindow` is split across partial files by responsibility:

```
MainWindow.xaml / .xaml.cs   layout + window-level state
MainWindow.Playback.cs       transport, play modes, seek
MainWindow.Lyrics.cs         .lrc parsing, embedded lyrics, highlight sync
MainWindow.Library.cs        list operations, manage mode
MainWindow.Cache.cs          scanning, indexes, persistence
MainWindow.Shell.cs          pages, theme, page dots
Song.cs                      the track model
```

## Build

Requires Visual Studio 2022+ with the **Windows application development** workload
(.NET 8 SDK, Windows App SDK).

```
Open MusicPlayer.csproj → set platform to x64 → F5
```

It is an MSIX-packaged app, so running the raw `bin\...\MusicPlayer.exe` will fail with
`REGDB_E_CLASSNOTREG` — start it through the packaged app (F5 / Deploy) instead.

## Status

A personal project. The UI is in Chinese; an English/localized build is a possible next step.

## License
[Fiverr profile](https://www.fiverr.com/johnsmih23)


MIT
