# AppSweep

A small, fast uninstaller and AppData cleaner for Windows 10/11. It lists registered programs together with the
folders they (or long gone programs) left behind, and removes both.

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg?style=flat-square)](LICENSE)
[![Patreon](https://img.shields.io/badge/Support-Patreon-orange?style=flat-square)](https://patreon.com/chirick)
[![Ko-fi](https://img.shields.io/badge/Support-Ko--fi-red?style=flat-square)](https://ko-fi.com/chirick)
[![YouTube](https://img.shields.io/badge/YouTube-Channel-red?style=flat-square)](https://www.youtube.com/chirick86)
[![Twitch](https://img.shields.io/badge/Twitch-Channel-9146FF?style=flat-square)](https://www.twitch.tv/chirick86)

## Run

Download `AppSweep.exe` from the [latest release](https://github.com/chirick86/AppSweep/releases/latest). It needs the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64).
To build `dist\AppSweep.exe` yourself, run `build.ps1` (needs the .NET 8 SDK; `-SkipTests` skips the tests).
`Release.ps1` sets the version to the current date, builds, commits, pushes and publishes the exe as a GitHub release
(`-DryRun` only tests and builds).

Scanning needs no administrator rights. Cleaning `Program Files` and `HKEY_LOCAL_MACHINE` does: use
**Restart as administrator**.

## Updates

At every start AppSweep asks GitHub for the latest release. When there is a newer one, an orange **Update available** button
appears in the toolbar: it downloads the new `AppSweep.exe`, checks it, puts it in place of the old one and restarts the program.
Nothing is downloaded without that click.

## List

Scanned: `%LocalAppData%`, `%LocalAppData%\Programs`, `%AppData%`, `LocalLow`, the user profile, `ProgramData`, `Program Files`,
`Program Files (x86)`, plus every program registered elsewhere. Folders are linked to programs by install path first and
by name second; links that rest on a part of a word are marked `(guess)`.

| Status | Meaning |
| --- | --- |
| Installed | Registered, and its uninstaller exists |
| App data | Folder of an installed program or vendor |
| Uninstaller missing | Registered, but the uninstaller file or MSI package is gone |
| Not in registry | Nothing installed matches this folder |
| Store app / Portable app | Matches a Store package / a folder in the portable list |

- **Installed** is the date from the registry, or the folder creation date when there is none.
- **Last modified** is the newest file anywhere inside the folder.
- Shift + click headers to sort by several columns.

"Not in registry" is not proof that something is unused: portable tools and games keep data there too.

AppSweep uses the light or dark theme chosen in Windows (**Settings > Personalization > Colors > app mode**) and follows a change at once.

## Presets

**Presets** next to **Filters** switches the filters and the sorting; **Reset** or `Esc` brings yours back. A preset never
checks or deletes anything.

| Preset | Shows |
| --- | --- |
| Unused programs | Not started for 180 days (the number can be changed) |
| Orphaned AppData folders | Folders in Local, LocalLow and Roaming that Windows knows nothing about |
| Broken uninstallers | Registered programs whose uninstaller is missing |
| Largest | Everything over 1 GB |
| Recently installed | Programs of the last 30 days |
| Several versions | Programs installed in more than one version |
| Empty folders | Folders without a single file |

**Last used** is the last start from Explorer, the Start menu, the taskbar or a shortcut, as recorded by Windows. Without
such a record AppSweep looks at the last access to the program's files: an old date proves that it was not started since
(`Not since …`), a recent one proves nothing, because other software reads files as well. Such programs are `Unknown` and
the preset does not show them, it only says how many there are. Programs that run in the background are left out.

A folder is **orphaned** when no registered program, Store or portable app, shortcut, program folder, audio plug-in,
autostart entry or running process matches it. Folders with programs inside are included, folders changed in the last
30 days are not. Game saves often look like this: check before deleting.

**Registry junk…** opens its own window and lists entries without a program behind them. Uninstall entries, autostart,
App Paths and firewall rules are selected when their file is certainly gone. COM classes, file types and `Software` keys are
never selected from the start; the boxes above the list select a whole kind at once, the box in the header selects everything. Windows keys, exclusions and files on network, removable or disconnected drives are left out.
Everything selected goes into a backup archive first; without it nothing is deleted.

## Removal

1. The program's own uninstaller runs first, if there is one.
2. AppSweep looks for leftovers: folders, shortcuts, `Software` keys, autostart, App Paths, file types, COM classes,
   firewall rules, services and compatibility records.
3. You review the list; only exact matches without another owner are pre-selected.

Folders go to the Recycle Bin by default. Registry keys are exported to `backups\registry` first; double-click a `.reg` file to restore it. System folders, shared keys and exclusions are never deleted.
Scheduled tasks are not searched.

## Batch removal

**Remove checked** takes the rows with a check mark. Highlighting rows with Ctrl or Shift does not add them; it serves for
excluding several rows at once, and `Space` turns the highlight into check marks. The box in the header checks all rows
that the filters show. Checked rows stay checked when a filter hides them; the review says how many there are.
**Include all** appears in the review when checked folders are used by installed programs or something is running from them.
It adds those programs to the list and turns on **Close programs that block deletion**.
Exclusions are never added. Store and portable apps cannot be added this way; their folders stay marked as in use.
You review one common list, then AppSweep:

1. creates one system restore point for the whole batch;
2. archives everything selected to `backups\AppSweep-<date>.zip` next to the program; if that fails, you can choose
   another folder;
3. runs the uninstallers one by one;
4. deletes the leftovers. Whatever belongs to a program whose uninstaller was cancelled is kept, and so are folders with
   files that could not be backed up.

**Close programs that block deletion** (on by default, also for single removals) stops services and closes programs that run
from the folders to delete, before the backup. If a folder still cannot be deleted, AppSweep closes whatever keeps its files
open and tries once more. Explorer and other parts of Windows are never closed; the Result column names them instead.

If Windows Installer is busy with another installation, AppSweep waits for it, and tries a refused uninstaller again at the end.

| Option | On | Off |
| --- | --- | --- |
| Silent batch uninstall | No windows where possible | Every uninstaller shows its window |
| Create a restore point | Before every removal, once per batch | Batch removal offers it, single removal does not |
| Back up batch removals | Always | Batch removal offers it |
| Delete backups after 30 days | At every start, by the date in the backup name; the number can be changed | Backups are kept until you delete them |

Silent mode uses the publisher's own quiet command, or the standard switches of Windows Installer, Inno Setup, NSIS and
winget. Other programs still show their window and run last. A silent uninstaller that ends without removing the program
is skipped after a few seconds, and the program is kept with all its data. UAC prompts still appear unless AppSweep runs
as administrator.

Restore points need administrator rights (Windows asks) and System Protection turned on.

**Restore backup…** puts files back in their original folders and imports the registry entries. Inside the archive are
`files\C\...` with full paths and a single `registry.reg`, so it can also be restored by hand. Folder permissions and
links are not stored. A backup holds what AppSweep found, not everything an uninstaller may remove (drivers, files in
`C:\Windows`): for complex programs rely on the restore point or reinstall them.

A vendor folder that holds nothing but one installed program (`Vendor\Program`) has no row of its own and is removed together with that program.

In the user profile, personal folders (Documents, Desktop, OneDrive…), keys (`.ssh`, `.aws`…) and shared folders (`.config`, `.cache`…)
are system items and cannot be removed. Other folders without a leading dot may hold your own files: the header check box
skips them and the leftover search never selects them, only you can.

## Exclusions

Folder, program or publisher names (`Steam`, `Mozilla*`) or full paths. Add them from the context menu or in the **Exclusions** window.
The default list is short: Intel, AMD and NVIDIA drivers, WebView2, Visual C++, DirectX, .NET and a few Windows components (Edge, GameInput).

## Files

AppSweep is portable. Next to `AppSweep.exe` it keeps `settings.json`, `error.log` (only after an error) and `backups`:
archives of batch removals and, in `backups\registry`, registry entries saved by other removals. If that folder is
read-only, AppSweep asks for another one at start and remembers it in `HKCU\Software\AppSweep`. Files of version 1.0 are
moved from `%LocalAppData%\AppSweep` automatically.

## Keys

`F5` rescan, `Ctrl+F` search, `Ctrl+B` filter panel, `Esc` leave a preset, `Del` remove the highlighted row, `Space` check the highlighted rows, double-click opens the folder.
