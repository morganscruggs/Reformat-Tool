# Reformat-Tool
tool for backing up and restoring windows 11.

A Windows app that backs up your app and Windows settings before a reformat and puts them back afterwards.

You tick what you want, and it copies each item's settings into its own folder, then zips all the folders into one backup file.

It's a single **`ReformatTool.exe`** with nothing to install. It runs on Windows 10 (May 2019 Update or later) and Windows 11, which already include the .NET Framework 4.8 it needs. That means it works on a freshly reformatted PC straight away.

## Using it

Double-click `ReformatTool.exe`.

**Before you reformat:**
1. Open the **Back up** tab and tick what you want. Each item shows its size, and the total for what's ticked is next to the button.
2. For items with a **manual step** (yellow text, e.g. War Thunder controls): do the export it describes, then pick the exported file with **Browse**. The tool remembers what you picked.
3. Choose where to save the backup. It's saved to `Backups\` next to the exe by default.
4. Click **Back up now**.

If the save location is on your Windows drive, the tool warns you. Copy the zip somewhere safe (a USB stick, another drive, cloud storage) before you wipe it.

**After you reformat:**
1. Install your apps first (Stream Deck, PowerToys, Signal, ...).
2. Open the **Restore** tab and pick the backup zip. You can also drag the zip onto the window.
3. Tick what you want and click **Restore selected**.

During a restore, the tool:
- closes the apps being restored, then starts them again afterwards
- puts settings back where they belong, and puts anything you need to deal with yourself in **`Reformat Tool - Restored`** on your Desktop (exported files, the Windows key, the app list, the AppData copy)
- shows a **"Still to do"** list at the end, such as "import this preset in War Thunder" or "run this winget command"
- by default, first makes a safety backup of the settings it's about to replace (`Backups\SafetyBackup_*.zip`), so you can undo the restore
- writes a log to `Logs\`

> **Where Backups and Logs go:** next to the exe. If that folder isn't writable (e.g. Program Files), or the exe was opened straight from inside a zip, they go to `Documents\Reformat Tool` instead.

## What gets backed up

| Item | What's included | Restored to |
|---|---|---|
| **Windows** | | |
| Desktop Files | Everything on your Desktop | Your Desktop |
| Windows Taskbar | Pinned apps and their order, alignment, buttons, combine mode, auto-hide, other monitors, tray icons, "End task" | Its settings (restarts Explorer) |
| Trusted Network Locations | Sites and shares in Local intranet / Trusted / Restricted sites, e.g. a NAS so its programs open without a security prompt | Its settings |
| Windows Product Key | Your key (decoded like a key finder), the key built into the PC if any, edition and activation status | A text file |
| Installed Apps List | A `winget` file that reinstalls your apps in one go, plus a list of every installed program | Files, plus the command to run |
| Microsoft PowerToys | Settings for every module (FancyZones, Keyboard Manager, Run, ...) plus Command Palette | Its settings |
| All of AppData (Roaming) | A safety copy of every app's settings | A folder to copy from |
| **Applications** | | |
| Elgato Stream Deck | Profiles, installed plugins, icon packs, sounds, app preferences | Its settings |
| Signal | Chats, attachments, settings, and the key that unlocks them | Its settings |
| GitKraken | Profiles, open repo tabs, workspaces, settings | Its settings |
| Turtle Beach Swarm II (mouse) | Mouse settings, macros, lighting | Its settings |
| Fanatec Wheel | *Manual:* any profile files you've saved (the wheel base stores its own tuning) | Files to load again |
| aquasuite | *Manual:* settings you export from aquasuite | Files to import |
| **Games** | | |
| War Thunder Controls | Local control/settings files and `config.blk`, plus *(manual)* a control preset you export | Its settings, plus the preset to import |

Caches, logs, crash dumps and downloaded updaters are skipped everywhere; each item's file says exactly what.

### Good to know
- **Keep backups that include Signal private.** Signal's database key is locked to the current Windows install, so the tool saves the key itself; otherwise the chats couldn't be opened after a reformat. Install Signal Desktop before restoring, but don't link it to your phone.
- **Files an app has open can't always be read.** They're skipped and listed in the log. Signal is closed during the backup for this reason, then started again.
- **Pinned apps** come back only if the app is installed.
- **Restoring the taskbar restarts Windows Explorer**, so the taskbar blinks and open File Explorer windows close.
- **Some taskbar toggles are locked by recent Windows builds** (for example Widgets). If Windows refuses one, the log tells you which.
- **If an app runs as administrator** (like PowerToys can), the tool can't close it. It asks you to exit it from the tray, then carries on.
- **Photos, videos, archives and game files aren't compressed** (they barely shrink), which keeps big backups like the Desktop fast.

## Adding more things to back up

Each checkbox is one small JSON file. There are two ways to add one.

**Build it into the exe:** add a file to [`src/ReformatTool/Modules/`](src/ReformatTool/Modules/), then run `build.cmd`. Files are numbered by section (Windows 1xx, Applications 2xx, Games 3xx) and listed in name order.

**Without rebuilding:** create a `modules` folder next to `ReformatTool.exe` and put the `.json` file in it, then restart the tool.
- A file with the same `Id` as a built-in item replaces the built-in one.
- If the tool skips a file, the activity log says why.

The format (comments and trailing commas are allowed; everything except `Id`, `Name` and something to back up is optional):

```jsonc
{
  "Id": "Example",                    // folder name inside the zip (letters, numbers, . _ -)
  "Name": "Example App",              // checkbox title
  "Category": "Applications",         // section: "Windows", "Applications" or "Games" (any other name gets its own section)
  "Description": "What gets saved",   // line under the title

  // Apps to close before restoring (wildcards OK), and how to start them again
  "Processes": ["ExampleApp"],
  "CloseDuringBackup": false,         // true = also close them while backing up (e.g. a database)
  "Restart": ["%ProgramFiles%\\Example\\ExampleApp.exe"],   // first one that exists is used
  "RestartArgs": "--minimized",

  "Folders": [
    {
      "Name": "Settings",                       // sub-folder name inside the zip
      "Path": "%APPDATA%\\Example",             // or a list of places to try: ["{SteamApp:Example}", "D:\\Games\\Example"]
      "ExcludeDirs": ["logs", "Cache"],         // a name skips it anywhere; "a\\b" skips one path
      "ExcludeFiles": ["*.log", "*.tmp"],
      "Files": ["config.ini"]                   // only these files (top level only unless "Recurse": true)
    }
  ],

  // Whole registry keys (HKCU or HKLM), exported/imported as .reg files
  "RegistryKeys": ["HKCU\\Software\\Example"],

  // Or just specific values, so nothing else in that key is touched
  "RegistryValues": [
    { "Key": "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced", "Names": ["HideFileExt", "Hidden"] }
  ],

  // A step the user does by hand; the file(s) they pick go into the backup
  "Manual": {
    "Instructions": "In Example, use Export and pick the file here.",
    "Filter": "Example presets (*.xpr)|*.xpr|All files (*.*)|*.*",
    "StartFolder": "{Documents}",
    "RestoreInstructions": "In Example, use Import and pick this file."
  },

  "RestoreToFolder": false,           // true = restore into Desktop\Reformat Tool - Restored instead of the original place
  "DetectPaths": ["%ProgramFiles%\\Example"],   // shows "Found" when one exists (for items with nothing else to check)
  "Actions": ["RestartExplorer"],     // built-in code steps (see below)
  "RestoreWarning": "Shown in the confirmation before a restore.",
  "RestoreNote": "Added to the \"Still to do\" list after restoring. {RestoredFolder} = where its files went."
}
```

**Paths** expand `%ENVIRONMENT%` variables plus `{Desktop}`, `{Documents}`, `{Pictures}`, `{Music}`, `{Videos}`, `{UserProfile}` (your real folders, even if moved to OneDrive), and `{SteamApp:Folder Name}` (a Steam game, in whichever Steam library it's installed). In JSON, backslashes must be doubled (`\\`).

**Actions** available: `RestartExplorer`, `WindowsProductKey`, `InstalledApps`, `SignalKey`. New ones go in [`Core/Actions.cs`](src/ReformatTool/Core/Actions.cs).

On the Back up tab, an item shows **Found** when something it backs up exists on this PC, and **Manual** when it only has a manual step.

## Building

You need the [.NET SDK](https://dotnet.microsoft.com/download) (any current version). The exe itself needs nothing.

```
build.cmd
```

This produces **`Release\ReformatTool.exe`**, the only file you need to share. To publish it, attach it to a GitHub Release rather than committing it (`Release/` is git-ignored).

Every Release build puts the exe there, however it's started:
- **`build.cmd`**
- **VS Code:** press **Ctrl+Shift+B** ([.vscode/tasks.json](.vscode/tasks.json)).
- **Claude Code:** a Stop hook ([.claude/settings.json](.claude/settings.json)) rebuilds automatically at the end of any turn that changed something under `src\`. If the build fails, Claude is sent back to fix it.

Because the exe isn't code-signed, Windows SmartScreen may show "Windows protected your PC" the first time someone runs a downloaded copy. They click **More info**, then **Run anyway**. Only a code-signing certificate removes that.

### Command-line options

All optional:

| Option | What it does |
|---|---|
| `--data <folder>` | Save Backups and Logs in this folder |
| `--modules <folder>` | Use only the module files in this folder (ignores the built-in ones) |
| `--tab restore` | Open on the Restore tab |
| `--screenshot <file.png>` | Save a picture of the window and exit (for testing) |

## Project layout

```
build.cmd                     builds Release\ReformatTool.exe
Release\ReformatTool.exe      the built app (git-ignored)
.claude\                      Claude Code auto-build hook
.vscode\tasks.json            Ctrl+Shift+B build
src\ReformatTool\
  Modules\*.json              built-in backup items (one per checkbox)
  Core\Engine.cs              backup / restore
  Core\Modules.cs             loads and checks module files
  Core\Paths.cs               path shortcuts ({Desktop}, {SteamApp:...}) and the file lister
  Core\Actions.cs             built-in code steps (Windows key, app list, Signal key, restart Explorer)
  Core\Tools.cs               registry, processes, app paths
  Core\Settings.cs            remembers the files picked for manual steps
  Core\Json.cs                JSON reading/writing (no extra DLLs)
  MainWindow.xaml(.cs)        the window
```

### Inside a backup zip

```
manifest.json                 what's inside, and when/where it was made
backup-log.txt
StreamDeck/Files/AppData/...  one folder per item
StreamDeck/Registry/*.reg
Taskbar/Registry/values.json  individual registry values
WarThunder/Manual/...         files picked for a manual step
WindowsKey/Generated/...      files made by actions
...
```
