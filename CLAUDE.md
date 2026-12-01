# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

ImageOrganizer is a Windows-only WPF desktop app (.NET Core 3.1, `Microsoft.NET.Sdk.WindowsDesktop`, WPF + WinForms) for triaging photos: it shows images from a folder one at a time and lets the user move each into a subfolder, rotate, delete, skip, or undo.

## Commands

Run from the repo root (`ImageOrganizer.sln`):

```bash
dotnet build                                   # build the solution (this is also what CI runs)
dotnet run --project ImageOrganizer            # launch the app
```

There are no tests and no lint configuration. CI (`.github/workflows/build.yml`) only runs `dotnet build` wrapped in a SonarQube Cloud analysis (project `MrNachoM_ImageOrganizer`), on pushes to `main` and on PRs.

## Architecture

- **Startup / DI** — `App.xaml.cs` builds a `ServiceCollection`: loads `appsettings.json` (copied to output), registers `FileActionDbContext` (SQLite), NLog logging (`Nlog.config`), `IConfiguration`, and `MainWindow` as transient. `MainWindow` is resolved from DI in `OnStartup` (there is no `StartupUri`).
- **UI logic lives in `MainWindow.xaml.cs` code-behind** — no MVVM. Subfolder "move to" buttons are generated dynamically in `ScanFolder` into `SubFoldersButtonPanel`; the button's `Content` is the subfolder name used as the move destination. User feedback goes through the `ShowErrorMessage` / `ShowWarningMessage` / `ShowInfoMessage` toasts (Notification.Wpf).
- **`FileAction` table is the app's entire persisted state**, not just a history log. Each row has an `ActionType`:
  - `ScanFolder` rows = the list of known folders. On start they become `FolderItem`s (full `Path` + `DisplayName`, which adds the parent folder when two folders share a name) bound to the combo box; the most recent is auto-scanned; `UpdateScannedFolder` bumps `timestamp` on rescan.
  - `Skip` rows = files to exclude when picking the next image. `GetSkippedItems` / `ResetSkippedFiles` match only files whose directory is exactly the scanned folder (case-insensitive), not subfolders or name prefixes. The "N of M" counter is derived from the skip count.
  - `Move` / `Rotate*` / `Skip` rows form the undo stack. `GetLastItem` returns the newest row excluding `ScanFolder`/`GetDuplicated`, and `ButtonUndo_Click` reverses it and deletes the row. Delete is not recorded: it removes the file permanently (no recycle bin) and cannot be undone.
- **Persistence** — SQLite DB at `%LOCALAPPDATA%\FileActionDB.db`. Schema is created with `Database.EnsureCreated()`; there are no EF migrations. New columns must be added in place like `FileActionDbContext.EnsureBatchIdColumn` does (`PRAGMA table_info` + `ALTER TABLE ADD COLUMN`) so users keep their data. `ActionType` is stored as an int, so reordering enum members (including the misspelled `RoteteRight`) corrupts existing data — append new values only.
- **Image pipeline** — `LoadNextImage` lists supported extensions (`.jpg .png .jpeg .bmp .gif .jfif`) in the top-level folder, sorted by name, minus skipped files, and shows the first (or "No images left" when none remain). `LoadImage` copies the file to a temp path before decoding (avoids locking the original so it can be moved/rotated), applies EXIF orientation via `ImageUtil.GetRotateFromExif` (`Classes/Image.cs`), and compares a SHA-256 hash (`FileHash`) with the previously loaded image to warn about consecutive duplicates.
- **Similar photos** — after each `LoadNextImage`, `StartGroupDetection` runs `SimilarPhotoDetector.FindGroup` (`Classes/SimilarPhotoDetector.cs`) in the background over the pending list: consecutive photos are grouped while each one has the same orientation (portrait/landscape) as the previous and either is a burst with it (EXIF dates ≤ `BurstSeconds` apart and whole-photo similarity ≥ `MinBurstSimilarity`) or looks alike: correlation of brightness-normalized 16x16 grey signatures ≥ `MinSimilarity` for the whole photo and ≥ `MinCenterSimilarity` for its central 50% (the subject; with big sky/sea/sand backgrounds the whole-photo value stays ~0.9 even when pose/people change), ≥ `MinSimilarityToFirst` with the first, and dates (if present) ≤ `MaxSecondsBetweenShots` (10 s: same-pose shots were ≤ 7 s apart, different shots on the same background 14-18 s) apart. Settings in the `SimilarPhotos` section of `appsettings.json`. A dHash was tried first and missed same-pose shots with large sky/sea/sand areas. Thresholds were tuned on labelled pairs from a real folder; known limits: "subject walks closer" within a burst is grouped, and a continuous 1-photo-per-second sequence can drift through several poses. Groups of 2+ replace `imgMain` with a mosaic (`ListSimilar`, a `UniformGrid` whose columns `UpdateMosaicColumns` picks to maximize photo size; all checked by default) plus the `GroupPanel` bar. Clicking a tile shows it large in `imgMain` (`EnlargeGroupPhoto`); clicking the large photo (`ImageArea`) returns to the mosaic. Only moving applies to the checked photos; it records them with a shared `BatchId` so Undo reverts the whole batch. Skip/Delete/Rotate/Open act on the highlighted tile (`CurrentFile`). The `toggleGroupSimilar` On/Off toggle toggles `Options.Enabled` at runtime (initial value from config, not persisted); off means one photo at a time.
- **Async loading** — photo load (`LoadImageAsync` → `DecodeImage` on a background thread: temp copy, SHA-256, decode, `Freeze`) and rotation run off the UI thread; `imageLoadVersion` discards stale loads (result `null`). `SetImageLoading` blocks clicks on `ActionsPanel` immediately and shows `LoadingOverlay` (spinner) only after 200 ms. While the similar-photos search runs, `SetGroupSearching` blocks the subfolder (move) buttons and shows `GroupSearchPanel` with progress after 300 ms. `LoadNextImage` is `async void`: callers don't wait for the photo. Groups that hit `MaxGroupSize` (default 100, phone bursts can exceed 80) are flagged `Truncated` and the bar says more follow.
- **Rotation is destructive** — `RotateImage` uses `System.Drawing` and overwrites the original file (JPEG re-encoded at quality 100; PNG saved; BMP/GIF are silently not saved).

## Notes

- `appsettings.json`: only the `SimilarPhotos` section is read; `Startup`/`EmailAddresses`/`ConnectionStrings` are unused.
- Comments and commit messages mix Spanish and English; `README.md` is in Spanish. Commits use conventional prefixes (`feat:`, `fix:`, `docs:`).
- The real `FileAction` table has tens of thousands of rows, and NLog (`Nlog.config`) logs Debug to console + `C:\TEMP\ImageOrganizer\*.debug.log` with `${callsite}` (expensive). Don't call `FileActionRepository.Print()` (dumps the whole table) or log per row in normal flows: doing it on every `AddAction` froze the UI for ~10 s per action.
- `FolderItem` must stay `public`: WPF bindings (`DisplayMemberPath`) don't resolve properties on internal types.
