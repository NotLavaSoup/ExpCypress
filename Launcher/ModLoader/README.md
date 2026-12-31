# Cypress Mod Loader

`CypressModLoader.exe` is the launcher's built-in, headless modpack installer. It builds a
Frosty `ModData` folder without opening the Frosty Mod Manager UI or requiring elevation.

It is a modified build of the `FrostyModSupport` component from
[Frosty Toolsuite 1.0.6.4-beta2](https://github.com/FrostyToolsuite/FrostyToolsuite) (GPLv3).
The runtime DLLs under `runtime/` are copied from a Frosty Mod Manager build; the Frosty
license is included as `runtime/FROSTY_LICENSE.txt`.

## Changes from upstream Frosty

- `src/FrostyModExecutor.cs` no longer shows WPF `FrostyMessageBox` dialogs and does not try to
  close or launch game processes. The launcher manages game/process state.
- The elevated `mklink` batch flow is replaced with non-elevated NTFS junctions for directories
  and hard links for files (with a file-copy fallback). Unmodified game files are never written
  through these links.
- Recursive deletion is reparse-point aware so deleting a temporary/broken ModData never follows
  a junction or symlink into the game's base data.
- `Program.cs` initializes the Frosty profile, config, plugin manager, game filesystem and the
  executor from a JSON job file, emits JSON progress events on stdout, and builds only the
  selected game's `ModData`.

## Build

Requires the .NET Framework 4.8 reference assemblies and Windows .NET SDK:

```powershell
dotnet build CypressModLoader.csproj -c Release
```

The executable is written to `runtime/CypressModLoader.exe`. The launcher publishes the whole
`runtime/` directory under `ModLoader/` and copies it to
`%LOCALAPPDATA%\Cypress\ModLoader` on first use (Frosty caches are kept there as well).

## Modpack ZIP format

A modpack is a ZIP archive containing `List.json` plus one or more `.fbmod`/`.fbcollection`
files. The launcher reads the ZIP central directory directly, so legacy GBK filenames (without
the UTF-8 flag), UTF-8 filenames and nested folders are all accepted. Only store and deflate
compression are supported; encrypted entries and ZIP64 archives are rejected.

Safety limits: 2 GB download, 3 GB of referenced mods, 512 archive entries, one `List.json`.
Paths with traversal/absolute components, reserved Windows names, duplicate entries and invalid
CRCs are rejected. Only files referenced by `List.json` are extracted from the archive.

### List.json

`List.json` is UTF-8 (a UTF-8 BOM and a GBK fallback are tolerated). Each mod can carry an
explicit priority rank: **priority 1 is the highest priority** (alias `rank`). Lower-priority
mods are applied first and higher-priority mods last, so the highest-priority mod wins when
mods change the same resource. This matches Frosty Mod Manager's Priority loading order, where
the top applied mod overrides the mods below it. An example:

```json
{
  "format": 1,
  "description": "Mods are ranked by priority (1 = highest). Lower-priority mods are applied first; higher-priority mods are applied later and win conflicting resources.",
  "mods": [
    { "file": "[通用][作战重植]OpsReplanted3.5.fbmod", "priority": 1 },
    { "file": "[通用][内战]TeamSwap.fbmod", "priority": 2 },
    { "file": "[作战][私服梦魇作战]NMOpsPrivate.fbmod", "priority": 3 }
  ]
}
```

- `priority` (or `rank`) is optional. When omitted, the entry's 1-based position in `mods`
  is used; equal priorities keep array order (the earlier entry wins).
- A top-level array is also accepted in place of the object above.
- Array entries may be filename strings or objects: `{ "file": "...", "enabled": true }`.
  `filename`/`path` are accepted aliases for `file`; `disabled: true` is also understood.
  Objects without `priority`/`rank` preserve the array order as before.
- Paths may be relative to the archive root, relative to `List.json`, or a unique basename.
- Comment-only `List.json` files from the original example are accepted as a fallback: mod names
  mentioned in `//` lines are taken in order and remaining mods are appended by filename. New
  packs should ship valid JSON as shown above.

The installer records the resolved rank in `.cypress-modpack.json` and logs both the priority
ranking (highest first) and Frosty's apply order (lowest to highest).

## Job protocol

The launcher writes a job JSON file and invokes:

```
CypressModLoader.exe <job.json>
```

Job fields: `GameDir`, `RuntimeDir`, `ModRoot`, `ModPackName`, `WorkDir`, `LogPath`, `Mods`
(application order, lowest to highest priority), `MaxThreads` (-1 = unlimited, or 1-128),
`MaxCasFileSize` (`1GB`, `512MB` or `256MB`) and `LowerThreadPriority`. Stdout is a sequence of JSON
lines: `status`, `log`, `progress`, `error`, `done`. The process exits 0 only after a successful
`ModData` build.
