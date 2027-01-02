# Changelog

All notable changes to DeepPurge will be documented in this file.

## [Unreleased]

### Added

- A Show broken button in Programs lists only the entries whose uninstaller is missing, and Forced uninstall (also on the right-click menu as Open in Forced Uninstall) opens the selected one there. Its install folder is filled in only when it's the program's own. A drive root, a Windows or profile folder, or a folder holding another program leaves the scan to search by name, and the status bar says why.
- Find its uninstaller in Forced Uninstall looks in the chosen folder for an Inno Setup (`unins000.exe` with its `.dat`) or NSIS (`uninst.exe`) uninstaller that Windows has no entry for, which is common with games. A second click runs it interactively, one at a time, before anything deletes the folder. An uninstaller in a drive root, a Windows folder or a folder holding another program is refused like any other.
- The Services manager lists per-user services: each template Windows copies for every signed-in user, with that session's instance right under it. Templates Microsoft signed are read-only, and an instance can't be changed on its own, since it follows its template. A third-party template's start type can be changed and put back like any other service.
- Save report, next to Delete selected, writes one program's leftovers to CSV or JSON with what happened to each (deleted, moved to the Recycle Bin, kept, failed) and the reason a delete failed. Cells that start with `=`, `+`, `-` or `@` are escaped so a spreadsheet won't run them.
- When a program's uninstaller asks for a restart, the next time DeepPurge opens after one it shows Finish removing with the program's name. That deletes the leftovers that were locked before, but only files that are still the exact ones it saw (same file ID, size and write time), and then scans again for what's left. A file that was replaced in the meantime is left alone and named. Nothing is added to startup, and Dismiss drops the offer.
- Programs has a Change column and a Show changed button. A program DeepPurge removed that turns up again reads "Came back after removal on" and the date, and the filter lists what's new or updated since the earlier inventory, with the removed ones named in the status bar.

### Changed

- Buttons, menus, tabs and panel titles use sentence case, and each panel has one highlighted button for its main action. Scans sit in a neutral style beside the red button, so red always means something gets removed.
- In Programs, Show changed and Show broken are toggle buttons that show a tick while they're on, and the bulk button reads Uninstall checked. The third card is now Needs a look, counting programs with a missing uninstaller and programs that changed since the last inventory. The cleanup card says Not scanned yet until the junk scan finishes.
- Forced uninstall, Install monitor, Orphaned artifacts, Deletion recovery, Registry backups, Health and System slimming no longer repeat the panel title or the toolbar's buttons inside the panel. Orphaned artifacts gets its Scan button in the toolbar like every other panel.
- Settings and About are laid out as cards, with a short label over each setting and help text under it. On About, the button that removes DeepPurge is the red one and the others are plain.
- The Autorun list has a Status column that reads Enabled or Disabled where a checkbox used to be, and Enable or disable is in the toolbar next to Delete entry. History's Run column says Preview or Applied.
- Status lines, toasts and the repair log count things properly ("1 file", "3 files") instead of writing "file(s)". Registry hunter says "1 hit" instead of "1 hits".
- Panel descriptions, empty messages, tooltips and the Settings help text are rewritten in plain words. Scheduled cleaning's presets read "Junk files and usage traces" instead of "Safe cleanup: junk + evidence", and its help line now says monthly jobs run on the 1st.
- Health shows junk and trace sizes in KB, MB or GB instead of a raw megabyte count, with plainer labels. The Target column, which only showed internal names, is gone.
- Checkboxes inside lists match the rest of the app in every theme. A selected row gets an accent outline over a lighter tint, so the selection is easy to find in the light and High Contrast themes too.
- Text boxes, drop-downs and the date picker have an edge you can see against the page in every theme, and it brightens on hover.
- Community cleaners, Scheduled cleaning, Forced uninstall and Deletion recovery have icons that fit what they do (Deletion recovery used an X). The loading screen shows the DeepPurge logo.
- The status bar chips explain themselves in tooltips, and the status icon turns into a sync mark while a job runs.
- Remove components in System slimming stays off until Expert mode is on, and its tooltip says where to turn that on.
- Health opens with a plain verdict ("Needs attention. Start with the lowest score below.") instead of "Overall: D (42/100), Clean". The Privacy row is called Usage traces like everywhere else, and a score that's fine says Nothing to do.
- Counts in the status bar and on Health use a thousands separator ("12,796 junk items"), and status lines lost their dashes and jargon. Scheduled cleaning, Repair Windows and Community cleaners explain themselves in plain words.
- Restore selected in Deletion recovery is a plain button now, since it puts things back, and Restore operation is called Restore whole run.
- A highlighted or red button that's switched off looks like any other switched-off button. The faded red was hard to read in High Contrast.

### Fixed

- `deeppurgecli --help` describes `schedule migrate` correctly. It said every older job becomes a dry run, but jobs that already ran a protected copy keep their schedule and options.
- Deleting a file or folder whose name ends in a space or a period is refused instead of removing the wrong item. Windows path handling drops that trailing character, so deleting `report ` could have removed a different file named `report` in the same folder.
- DeepPurge won't run a program's own uninstaller when its install folder is a drive root, a folder such as Desktop or Program Files, or a folder that holds another installed program. Those uninstallers delete their whole install folder. The Programs view says why, and batch uninstall skips the entry and lists the reason. Forced Uninstall no longer offers a folder that contains another program's install, and an install location of `C:\` is read as the drive root instead of a relative path.
- Leftover scans treat a running program's folders as in use. The folder it runs from, and an AppData or ProgramData folder named after it, are shown for review and never preselected, so a portable app's settings and saved sign-ins aren't offered for deletion while it runs. The program you're removing doesn't count.
- Programs installed as winget portable packages (actionlint, age and Android SDK Platform-Tools, for example) can be uninstalled instead of showing as Unsupported. DeepPurge hands the entry winget registered to `winget uninstall --product-code`, as the signed-in user for a per-user package and with administrator rights for a machine-wide one. A package registered for another account is still refused. A command link left in `WinGet\Links` afterward is listed for review with the file it points to.
- The Chocolatey inventory no longer passes `--local-only` to Chocolatey 2.x, which dropped it and plans to reject it. Chocolatey 1.x still gets it.
- Support bundles now redact profile paths written with forward slashes (`C:/Users/...`), `file:///` links and mixed slashes. Before, those kept the profile folder name whenever it differed from the account name.
- The Trust column for an MSI program reads "Windows Installer (msiexec)" instead of "Microsoft Windows". The signature checked is msiexec's, which Microsoft signs whatever the product, so the old label made programs like Adobe Acrobat look Microsoft-signed.
- Antivirus products registered with Windows Security Center show "Security product: use the vendor's removal tool" in the Action column. Batch, silent, command-line and forced uninstalls skip them, since a generic removal can leave a broken filter driver. Starting a product's own uninstaller from the Programs list still works.
- `deeppurgecli uninstall` of a program installed for all users stops with exit code 13 and asks for an elevated prompt instead of launching an uninstaller that can't finish. `--dry-run` and per-user programs still run. Windows Installer's 1730 result now reads as that same administrator-rights message.
- Uninstalling a program that's still running now says which of its processes are open, and a second click on Uninstall closes them and carries on. A batch uninstall leaves running programs alone. The status bar after a batch now names every program it skipped and why, whether it was running, a security product or sitting in a shared install folder.
- Text too long for its column in the Programs Action column and the Deletion Recovery list now ends in "..." with the full text in its tooltip, and Narrator reads a program's full Action reason. Deletion Recovery and History show times in your local time zone instead of UTC.
- Service leftovers match only when the service's executable sits inside the removed program's folder, so a program in `C:\Apps\Foo` no longer claims services from `C:\Apps\FooBar`. Drivers are found the same way. Each row shows the service or driver type, how it starts and why it stays, and boot and system-start drivers carry a warning.
- The Startup and Services lists have an Owned By column naming the installed program, or Windows app, whose folder holds each entry's executable. Go to Owner in Programs selects that program so you can uninstall it. Shared folders such as Common Files or a publisher folder holding several programs never name an owner.
- The Autorun Manager also lists image hijacks (Image File Execution Options debuggers), Winlogon Shell and Userinit, AppInit_DLLs, Active Setup, BootExecute and WMI event consumers, each with the key it came from. These are listed for review only. A new Hide Microsoft-signed button hides entries with a valid Microsoft signature.
- Leftover scans find more of what an uninstaller leaves in file associations: Explorer's Open With lists, `OpenWithProgids` values, `Applications\<exe>` keys and Default Apps registrations. Each row now names the exact hive it lives in. Before, an association was listed through the merged `HKCR` view, so cleaning it up also deleted a working machine-wide association that happened to share its name.
- Leftover scans find a removed cloud or storage client's own Explorer navigation pane entry (its `Desktop\NameSpace` CLSID and class key) and its sync root. They match on the icon the client set or the folder it showed, so another client's entry with a missing folder, or one on a drive that isn't plugged in, is never listed.
- Leftover scans list a removed program's tray icon settings under `HKCU\Control Panel\NotifyIconSettings`. Broken Shortcuts also checks taskbar pins and lists a pin whose program is gone, with a note to unpin it. Pins are never recycled, since deleting a pin's shortcut can leave a blank taskbar button.
- A Forced Uninstall folder, or a `deeppurgecli duplicates` folder, on a network drive you mapped in your own session now explains why the scan would come back empty: an elevated DeepPurge can't see that drive (always the case under Administrator Protection). It names the UNC path to use instead, and `deeppurgecli doctor` warns about each hidden drive.
- Removing a browser extension from a profile that syncs extensions (Chrome, Edge, Brave or Firefox signed in to sync) now says it can come back from another device and to turn off extension sync first. Uninstalling a program whose folder sits inside OneDrive says OneDrive can put it back, and to delete it from OneDrive online too.
- The disk analyzer's folder walk uses 2 threads on a hard disk instead of up to 8, so it stops thrashing the drive heads. SSDs, and drives that don't say what they are, keep the usual count.
- A signed build now signs `e_sqlite3.dll` and any other DLL that ships unsigned, and it stops if a signing step fails or anything in the release is left unsigned. Before, only the two exes were signed, and a failed signature still produced an unsigned build.
- Deleting leftovers permanently (Recycle Bin off) no longer fails on read-only files and folders. Secure delete already handled them.
- A damaged or unreadable service start history, cleaner approval list or winapp2 trust list is moved aside as `*.unreadable.json` instead of being overwritten by the next change. Before, one bad read wiped every saved record, and for the service history that meant enabling a service could no longer put back its earlier start type.
- An uninstall that ends with a restart request (3010 or 1641) now says so and asks for a Restart rather than a Shut down, since Fast Startup can leave the uninstall unfinished. Before, the toast just said it was uninstalled.
- Eleven panels showed an empty grid with no explanation when a scan found nothing: Windows apps, Junk cleaner, Evidence remover, Empty folders, Disk analyzer, Autorun manager, Browser extensions, Context menu, Services, Scheduled tasks and Restore points. Registry hunter opened blank. Each one now says what goes there and how to fill it, and the message stays hidden while a scan is running.
- The empty message in System slimming and Health covered the column headers. It sits inside the list now.
- Toasts are read out by Narrator, and an error interrupts whatever it's saying. Long messages wrap instead of running off the edge, an open toast follows a theme change, and an error stays up for 7 seconds instead of 3.5.
- Pressing an accent or red button no longer fades its label.
- Several themes had secondary text, status colors or filled buttons below the 4.5:1 contrast WCAG asks for normal text, Arctic most of all. All ten themes now meet it, and control edges meet 3:1.
- List columns can be resized by dragging the edge of their header, and the sort arrow shows on the sorted column. Horizontal scroll bars no longer run backward.
- Delete and clean buttons stayed lit on empty lists in Windows apps, Junk cleaner, Evidence remover, Empty folders, Disk analyzer, Context menu, Deletion recovery, Orphaned artifacts, Driver store, Broken shortcuts, Duplicate files and Community cleaners. They switch on once the list has rows, and their tooltip still shows while they're off.
- Checkboxes in lists were clipped on the right. Long descriptions, categories, publishers, versions and driver names end in "..." with the full text in a tooltip, the Programs Size, Risk and Trust columns no longer cut words in half, and the Driver store columns fit the panel.
- The day picker for a weekly scheduled cleanup showed no arrow, so it looked like a button. Every drop-down keeps room for its arrow now.
- Driver, startup impact, shortcut, duplicate, orphan and winapp2 scans show the working icon in the status bar, and Broken shortcuts no longer says nothing was found while its scan is still running.
- Deletion recovery no longer says it's empty twice, and Community cleaners hides its Rules file and last update lines until there's something to show.
- Plain buttons in the light theme had an edge you could barely see against the toolbar. They stand out now the way they do in the dark themes.
- Settings says why Secure delete is greyed out (it needs Expert mode) in a line under the checkbox, not only in a tooltip.
- Community cleaners showed a bare number such as 3029 as each rule's category. It shows the group name now (Google Chrome, Utilities, Games), including the named groups the rules file uses.
- Community cleaners cut long trust, provenance and target details mid-word. They end in an ellipsis now, the last update reads "21,114 targets added, none removed" in place of "+21,114 targets, -0 targets", and the rules file line no longer repeats it.
- Deletion recovery listed each manifest by its full Data folder path and cut record times off mid-offset. Manifests show their file name (the full path is in the tooltip), times fit, outcomes read as words ("Permanently deleted" in place of "PermanentlyDeleted"), and the restore hint no longer asks you to select a manifest that's already selected. History's date column fits its times too.
- Driver store cut off package names, classes and the PROTECTED label in narrow windows. Those columns keep their width now, and long class names end in an ellipsis.
- Row checkboxes in wide lists such as Installed programs were clipped at the edge. Checkbox columns no longer shrink, and Deletion recovery drops the empty space above its list while there's nothing to summarize.

### Tests

- Two regression tests for failures other cleaners shipped in 2026. One deletes a file through a junction on its parent folder and checks the file outside survives. The other backs up a key holding every byte value from 0x00 to 0xFF and a string with no terminator, restores it with `reg import`, and compares the bytes.

## [v0.9.4]: Safer elevated runs, recoverable cleanup and a zip download (2027-01-01)

### Added

- Orphaned Windows Installer packages can now be cleaned up instead of only reported. DeepPurge reads the registrations from the registry and from Windows Installer, and offers a package only when both reads finish and agree, no install is running and no restart is pending. It checks everything again right before the move, moves the packages to a backup folder in ProgramData rather than deleting them, and Deletion Recovery puts them back. A move the deletion log can't record is put back right away. The CLI and scheduled cleans never touch them.
- `deeppurgecli teardown` and Remove from this PC on the About page take off DeepPurge's scheduled jobs, its Explorer menu entry and its ProgramData stores, which deleting the download leaves behind. `--dry-run` lists what would go. Backups for changes you can still undo stay unless you pass `--include-rollback`, and your settings and logs are never touched.
- Export the installed-program list as a CycloneDX 1.6 JSON inventory, from the Export menu or with `deeppurgecli export --format cyclonedx` (printed) or `deeppurgecli export inventory.cdx.json`. Each program becomes a component with its name, version and publisher, and winget, Scoop and Chocolatey IDs go in properties. The new `export` command also writes HTML, CSV and JSON.
- Replay Uninstall in the Install Monitor panel removes the files a traced install created, checking each one against the trace first. The first click on a trace lists what it would remove, and the next click removes it. With dry run on, it only lists.

### Changed

- Log retention now runs on its own each time the app starts and after every cleaning run, scheduled ones included, instead of only when you click it. It also removes the daily scan-diagnostics files once they're older than the log retention. Those used to pile up forever. It's skipped while the settings file can't be read, so it never prunes on defaults you didn't choose.
- Releases now include THIRD-PARTY-NOTICES.txt with the license of every package the two exes carry (the .NET runtime, SQLite and the SQLitePCLRaw and Community Toolkit packages), plus the notices those packages bring for code they include. About has a button that opens it.
- DeepPurge now builds with the .NET 10.0.405 SDK, so both executables bundle runtime 10.0.16 instead of 10.0.10. That brings in every security fix Microsoft has shipped for .NET 10 since October 2026, the WPF and System.Text.Json ones included.
- The bundled SQLite engine is now 3.55.0 (it was 3.53.4), which brings the fixes for six CVEs in crafted database files. Browser cookie databases are now opened with SQLite's hardening for files from somewhere else (defensive mode on, untrusted schema off, cell size checks on, no memory mapping). A damaged database is reported and left untouched instead of being edited.

### Fixed

- Junk cleaning and leftover scans follow package caches moved with `npm_config_cache`, `PIP_CACHE_DIR`, `NUGET_HTTP_CACHE_PATH`, `NUGET_PLUGINS_CACHE_PATH`, `CARGO_HOME` or `RUSTUP_HOME`, as Microsoft's Dev Drive guidance suggests. The variables are read from your own account even when DeepPurge runs as another admin. npm's current cache folder under LocalAppData is now counted too.
- The crash dialog names the folder its crash log actually went to, or says no log could be written. The startup error always pointed at `%TEMP%\DeepPurge\Logs`, even when the log was in the normal log folder.
- Rebuild Font Cache reports a failure when a FontCache service won't stop or start again, or when none of the cache files could be removed, and the log says which. It used to report success every time.
- `duplicates --dirs` reads files over 1 MB to the end before it calls two folders identical. Folders whose big files matched only in their first megabyte were reported as 100% matches, and the space they'd free was counted too.
- Old protected CLI copies in `ProgramData\DeepPurge\ScheduledTasks` are deleted once no scheduled job runs them. Every release used to leave another 47 MB or so behind.
- `deeppurgecli unregister-shell` removes the "Uninstall with DeepPurge" right-click entry again. It was always refused as a protected program file type verb and reported a failure.
- Disk Analyzer and Large Files no longer follow junctions and symbolic links. A file outside the scanned folder could show up under the link's path, get counted twice, and removing it from Large Files deleted the real file wherever it lived.
- Duplicate scans no longer download OneDrive and other cloud-only files. Files whose data isn't on the disk are left unread and listed as not checked (the CLI prints them, the app puts the count in the summary and the paths in the log), and a copy that went cloud-only after the scan is refused at delete time instead of being pulled down to check it.
- Install traces are now kept in an administrator-only folder under ProgramData, and only those can drive a replay. A trace in your profile folder (where any program you run can edit it, older traces included) is shown for review only. Trace the install again to replay it.
- Removing MuiCache leftovers and other per-user class entries works again. They were always skipped as a registry link, so the rows stayed after every cleanup.
- Restoring a deleted file type or shell entry that belonged to one user no longer brings it back for every user. Keys under HKEY_CLASSES_ROOT are now backed up and removed from the hive they really live in (the user's own classes or the machine's), and each backup restores to that same place. Removing an orphaned context-menu entry takes out only the copy Windows shows, so a working entry for every user behind a broken one of your own stays.
- Screen readers now announce a name for every text box, grid and unlabeled checkbox in the main window. That covers the select-all checkbox, the forced uninstall name and folder boxes, the registry search box, the repair output and 19 result grids that had none.
- The tray icon comes back when Explorer restarts (after a crash, an update or Rebuild Icon Cache). Before, it stayed gone until DeepPurge was restarted.
- When a Windows Installer uninstall fails, DeepPurge now says why instead of only showing an exit code. It reads the installer's verbose log and explains the common cases, like VBScript turned off (with where to turn it back on), another installation already running, the product no longer installed, a cancelled uninstall, and a failed custom action by name. The log is kept in a protected folder under ProgramData, last 20 only.
- Firefox add-ons are now read from the profile's installed add-on database (`extensions.json`) instead of the add-ons manager's metadata cache (`addons.json`). Sideloaded, policy-installed and unlisted add-ons, which the cache can miss, now show up for review. Firefox's own hidden built-ins stay out of the list, like in about:addons.
- A driver removal or restore that Windows finishes only after a restart (pnputil exit code 3010) is now reported as done, with a note to restart, instead of as a failure. Its rollback record is now correct too, so a driver removed that way can still be restored.
- Removing context menu entries, disabling a service, and deleting a scheduled task, autorun or browser extension no longer freeze the window while they run. The busy indicator now always clears when a large-file delete ends, even after an error. The empty-folder and large-file toasts now report what actually happened (deleted, skipped and failed counts, and "would delete" in Preview) instead of saying every selected folder was deleted.
- Editing a scheduled cleaning job no longer deletes it when Windows stores the new version wrong. DeepPurge used to remove the rejected registration and leave nothing behind. It now puts the job's previous settings back and says so in the error.
- The protection on `HKCU\Software\Policies` now also covers the same key reached as `HKU\<your SID>\Software\Policies` or by its long hive name. When DeepPurge ran elevated for another signed-in user, registry cleanup could otherwise reach that user's policy keys.
- Explorer History (address bar, Run dialog and File Explorer search history) is now backed up before it's deleted, so it can be restored like any other registry cleanup. It used to go through `reg delete` with no backup. Its size is now the real size of the stored entries instead of a flat 1 KB per key, keys that hold nothing aren't listed, and when DeepPurge runs elevated it cleans the signed-in user's history rather than the admin account's.
- Silent and batch uninstalls guess less. An MSI command now has only its `/I{product code}` turned into `/X`, so a `/I` elsewhere (inside a log file path, for example) is left alone, and `MsiExec.exe` given by full path, quoted or not, is run correctly instead of being passed a broken argument list. A program in a folder with "msiexec" in its name is no longer treated as Windows Installer. Squirrel apps are recognized only by an `Update.exe` with its `packages` folder (GoogleUpdate.exe used to match), and now get their `-s` switch. InstallShield programs go silent only when an `uninstall.iss` response file sits beside their setup.exe. When no silent switch is known, the uninstaller opens once for you to finish, and the preview says so.
- Turning a disabled service back on now restores the start type it had before DeepPurge disabled it, Manual and Automatic (Delayed Start) included. It used to force every re-enabled service to Automatic. A service that something else disabled still goes to Automatic. The Services list also shows Delayed Start now.
- winapp2 rules with a `*` in a folder name now work. `DetectFile=%LocalAppData%\Google\Chrome*` and FileKeys under folders like `%LocalAppData%\Packages\Microsoft.Windows*` used to look for a folder literally named with the asterisk, so the rule showed as not applicable and its files were skipped as missing. Each matching folder is now checked and cleaned on its own, with the same protections and the rule's exclusions, and a junction never leads a match somewhere else.
- The installed-programs scan now reads winget's whole package list. Output past 64 KB was cut off without warning, and winget pads every row to about 230 characters, so on a PC with a few hundred packages the last ones never got their winget details (on the test PC, 53 of 334).
- winget is now asked for its package list in English on winget 1.30.320 and later, so the list reads correctly on Windows set to another language. When winget fails, times out, prints nothing or prints headers DeepPurge can't read, the scan now says winget is unavailable instead of showing no winget packages as if that were the answer.
- CSV exports no longer let a program name, publisher or path run as a spreadsheet formula. A cell that starts with `=`, `+`, `-`, `@`, a tab or a carriage return now gets a leading apostrophe, so Excel and LibreOffice show it as text. Anything that can write an Uninstall registry entry controls those fields.
- Support bundles now leave out the machine name, account SIDs and your account and user-folder names, and they scrub paths under a profile folder whose name has a space (a profile called `First Last`, say). Before, the bundle wrote the machine name in plain text, a space in the profile name let the rest of the name through, and when DeepPurge ran elevated under another account it scrubbed that account's folders instead of yours. A section that can't be scrubbed is now left out instead of being shipped as is, and the CLI lists what it redacted.
- Junk Cleaner no longer counts space it can't free. Windows.old, the Package Cache, orphaned Windows Installer packages, the Delivery Optimization and font caches, and a few Windows log folders were listed with sizes and counted in the junk total, yet every clean skipped them. They're now marked report only, can't be ticked, stay out of the total and the health score, and say what to use instead where there's a better tool. The full memory dump (`MEMORY.DMP` in the Windows folder) can now be cleaned. USB Device History no longer lists the USBSTOR registry records it could never remove.
- The fast MFT scan behind Disk Analyzer and Large Files works again when DeepPurge runs as administrator. It read each file record 4 bytes off, so every file came back with no size, and its folder and path lookups never reached the drive root. The top-level view then came back empty and Large Files showed paths with no drive letter. Sizes, folder totals and full paths with the drive letter now come from the MFT, and an MFT sweep that finds nothing falls back to the normal folder walk.
- Cookie cleaning now finds the cookie database current Chrome, Edge, Brave, Vivaldi and Opera keep in each profile's `Network` folder. Before, it only looked for the older top-level file, so those cookies were never cleaned. With a cookie whitelist, each profile's backup gets its own name with the browser, profile and time, and the database's journal or WAL is copied with it. Before, every profile's backup overwrote the same file, so only the last profile could be restored. Journal and WAL files also stay in place with a whitelist, instead of being opened as databases and reported as damaged.
- A winget or Chocolatey record now drives an uninstall only when its name belongs to exactly one installed program and its version (or, for winget, the publisher in its ID) agrees. Two programs like "Foo Bar" and "Foo-Bar" no longer hand the same package ID to whichever row came last, and a package ID from an earlier scan is dropped before the next one. The program's details say why a record was passed over.
- Deleting a firewall rule now records a rollback that brings the rule back as it was. The recorded command used to keep only the name, direction, action, profile and program, and Windows fills in Any for the rest, so an "allow TCP 3389 from one subnet" rule would have come back allowing every port from every address. The rule's protocol, ports, addresses, service, description and group are now read right before the delete, and a rule DeepPurge can't read in full isn't deleted.
- The bundled database of known leftover locations works again. It never loaded (every one of its 281 records came in empty), so leftover scans found nothing through it. Turning it back on came with fixes. A program now matches a record only by whole words, so "Obsidian" no longer reads as OBS Studio and "GitHub CLI" as Git, and records that listed another product's folders or a vendor's whole folder (every Epic or EA game, all of NVIDIA's or AMD's driver data, every Python version, a WSL distro's files) now list only their own. Signature files you add to the Cleaners folder count only after `deeppurgecli cleaners approve`, the same as custom cleaners.
- Preview now covers every change the app makes to Windows. It used to reach file cleanup only, so with Preview on, uninstalling one program or a batch ran for real, and so did removing a Store app, a browser extension, a driver or broken shortcuts, deleting services, scheduled tasks, autoruns, context menu entries, firewall rules and PATH entries, and restoring a registry record. Each of these now reports what it would do and changes nothing. Creating a restore point, rolling back a driver and repairs that change Windows (everything but DISM /ScanHealth) say Preview is on instead of running. The CLI's `shortcuts --recycle` takes `--dry-run` too.
- The scheduled task scan no longer fails outright on a PC where a task's description has curly quotes (Firefox's default browser agent task does). Windows PowerShell wrote its output in the console code page, which turned each curly quote into a plain one and broke the task list, so no task got checked at all. The firewall rule and Store app scans read PowerShell the same way and now keep names with accented or other non-English characters intact too.
- Scheduled tasks whose program sits in a folder with a space in its name (Program Files and so on) are no longer called orphaned. DeepPurge cut an unquoted path at the first space, so the program looked missing and the task was offered for deletion. Paths are now read the way Windows reads them, which also stops tasks run through rundll32 or another program on the PATH from showing as orphaned.
- The release checksum check compares this copy with its own version's release now, not the newest one, so it won't report a false mismatch once a newer version ships. If you're on v0.9.3, its check compares against the newest release and will report MISMATCH after v0.9.4 comes out. That's expected, and updating fixes it. A build with no matching release on GitHub says so instead of reporting a network error.
- Deletion Recovery can now put back a registry delete that was backed up and then failed or stopped partway. Those records never join a restore of the whole date, because they may have changed nothing and importing them could undo changes made since. Preview marks each one "not applied" (the key still matches its backup) or "may be partly applied", and Restore Operation restores only the one you pick, after checking the key and the backup again. The CLI does the same with `restore --date <day> --operation <id>`, and `restore --list` shows the IDs without restoring anything, even when `--operation` is given too. A blank `--operation=` is refused.
- Secure delete refuses a file with more than one hard link now. Overwriting one name wipes the data under every name, so securely deleting a "duplicate" that was really a hard link of the copy you kept destroyed both. The duplicate finder also treats hard links as one file, so they no longer show up as duplicates or as wasted space. A normal delete of one link still works.
- Sending things to the Recycle Bin now uses the Windows shell call it was meant to, and DeepPurge reports where each item really went. A broken interface declaration made every recycle fall back to an older call that deletes permanently without asking when the bin can't take an item, and Deletion Recovery still listed those items as recoverable. Now anything on a network path, a drive with no Recycle Bin, a drive whose bin is set to remove files immediately, or anything bigger than the bin stays where it is and is reported as skipped. A delete Windows says would be permanent is stopped before it happens, and anything the shell deletes outright anyway is recorded as deleted permanently. Under Administrator Protection the result says the item went to the administrator account's Recycle Bin, where Deletion Recovery can put it back.
- Windows' own programs now show as signed. Most of them (msiexec, svchost, explorer and many more) carry their signature in the system catalogs instead of inside the file, and DeepPurge only looked inside the file, so every MSI program in Programs read Unsigned with a High review risk and Windows services and startup entries got an Unsigned badge. Files signed the usual way now show who signed them too, since reading the signer's name never worked for them. Signature checks also stay on this PC now, where before a revocation lookup could go out to the network. The Programs trust column shows only the signature of the uninstaller DeepPurge would run. It used to be replaced a moment later by whatever .exe turned up first in the install folder, and an untrusted, revoked or unknown signature showed in green.
- DeepPurge refuses to write through a link or junction inside its own data folder. The elevated app writes logs, settings, cookie backups and history there, and since that folder belongs to your user account, a junction planted in it could have redirected those writes anywhere on the system. The copy of a program's Uninstall entry taken before its uninstaller runs now goes to the administrator-only backup store instead of that folder, and Deletion Recovery lists it.
- DeepPurge now waits for the real uninstaller to finish before it looks for leftovers. Many uninstallers (NSIS ones especially) copy themselves to Temp, start the copy and exit right away, so the leftover scan used to run while the actual uninstall was still going. Every process an uninstaller starts is now tracked and waited on, up to the same time limit, and DeepPurge gives a finished uninstaller a few seconds to remove its Uninstall entry before scanning.
- The CLI now refuses options it doesn't know, so a typo like `--dryrun` stops with exit code 2 instead of running a real clean. `--timeout` has to be 1 to 1440 minutes. `--reference-folder` and `--component` take their values as the help shows, `uninstall <name>` lists every program that matches instead of picking the first one, and `clean` exits 1 when anything failed. With `--json`, `clean` writes only the JSON document to stdout, and the tray's clean preview shows the reclaimable total again. The uninstaller's time limit now starts counting before the uninstaller does.
- The junk and evidence age limits in Settings now apply. Before, only the CLI's `--min-age` did anything, so the GUI and scheduled cleans deleted brand-new files no matter what Settings said. `--min-age` still overrides the saved value for one run, and a value that isn't a whole number of days is rejected instead of being read as 0.
- The context menu cleaner no longer lists Windows' own verbs for programs and batch files (the `"%1" %*` commands behind opening any .exe, .bat, .cmd or .com) as orphaned, and those keys can't be deleted anymore, since removing them stops every program from starting. Commands are now resolved the way Windows runs them, so unquoted paths with spaces, bare names like `notepad` and App Paths entries no longer show up as broken.
- Deletion Recovery now puts recycled files and folders back itself, instead of telling you to go look in the Recycle Bin. With Administrator Protection on, DeepPurge recycles into its administrator account's bin, and you can't open that one from your desktop. A restore never overwrites something already at that path and won't write through a link or junction, and status text says which Recycle Bin the files went to.
- The Restore Points tab lists your restore points again. It was asking Windows for a class that doesn't exist, so the list was always empty, and a failure to read it now shows in the status bar instead of passing as zero restore points.
- Restore points made before an uninstall are now labeled as an application uninstall in System Restore. They used to show up as a device driver install.
- DeepPurge now tells you which restore point covers an uninstall. Windows makes only one a day, so the toast, the CLI output and the recovery log say whether a new point was made, an earlier one from the last 24 hours covers the change, or none does and why. The restore point is now closed once the uninstaller finishes, or cancelled when the uninstaller never ran. In a batch, the first program whose uninstaller actually starts takes the restore point, so a program that's refused first no longer uses it up.
- After an uninstall that failed, was cancelled, or left the program's Uninstall entry or main executable behind, leftovers are listed for review only. Nothing is ticked, so one click on Delete Leftovers can't remove the folder of a program that's still installed. Scanning leftovers for an installed program works the same way.
- Developer folder cleanup only lists a folder when the project file that makes it sits next to it (package.json for node_modules, Cargo.toml or pom.xml for target, pyvenv.cfg inside a virtual environment, and so on). A plain Documents\build or env folder is never offered, nothing is ticked by default, and nested folders are no longer listed twice. `deeppurgecli clean dev` now lists folders and only removes them with `--delete`.
- When settings.json can't be read, DeepPurge leaves it untouched, keeps a copy beside it, and pauses cleaning and uninstalling until you reset the settings or restore them from a file, using the new banner or `deeppurgecli settings reset` and `settings import`. The CLI and scheduled jobs exit with an error instead of running without your exclusions and cookie whitelist.
- winapp2.ini rules now honor ExcludeKey, so the files and folders a rule protects stay put, and REMOVESELF only removes folders that end up empty. A RegKey line that names a value deletes just that value, after a backup. %LocalLowAppData% and %Documents% resolve to your own folders. Updating winapp2.ini no longer fails because of one rule DeepPurge doesn't understand. That rule is skipped and reported.
- System Slimming no longer offers the shared Public Music, Videos and Pictures folders or a Windows SystemApps package, and nothing is ticked for you. Only files older than 7 days are removed, they go to the Recycle Bin, and the folders stay. The Windows Installer patch cache is listed for information only and is protected everywhere, since Windows needs it to remove patches. `deeppurgecli slim --delete` needs Expert mode and names the components with `--component`.
- Uninstalling a portable app whose exe sits right in Downloads, on the Desktop or at the top of a USB drive removes only that exe and its own settings, log and config files named after it (`tool.ini`, `tool.exe.config`), never other files that share its name or the folder. DeepPurge also refuses to delete Desktop, Downloads, Documents, the other personal and Public folders, AppData, Program Files and ProgramData themselves in every tool, using your own folder locations even when they're redirected to OneDrive.
- Junk cleaning no longer offers the whole ProgramData\Package Cache folder, which Visual Studio, .NET SDK and Visual C++ installers need to uninstall and repair. Caches of products that are gone are still listed under Orphaned Package Cache, and the old category is now called Previous Windows Installations.
- A registry key named after a program's publisher, such as HKLM\SOFTWARE\Mozilla, is no longer marked Safe and ticked when you remove one product while another from the same publisher is still installed. It's listed for review with the other program named. MUI Cache entries now point at their real registry value and start unticked.
- Uninstall strings registered per user (in your own hive or another user's) now run with that user's normal rights instead of the administrator token. Programs installed for another account are refused with a reason. Their entries also no longer carry the user's SID twice in the registry path, which made their Uninstall key impossible to clean up.
- DeepPurge no longer unpacks its native DLLs into your Temp folder, where any program running as you could swap them before the next elevated start. The DLLs now ship beside DeepPurge.exe and DeepPurgeCli.exe in one zip, and each exe checks them against hashes recorded at build time before it loads them. Scheduled jobs and the tray's clean preview run a copy of the CLI and its DLLs kept in an administrator-only folder, made only when every file matches this build. A swapped CLI or DLL is refused with the reason. Jobs created by older versions show up as needing migration, and `deeppurgecli schedule migrate` moves them over with their schedule and options kept. A job another account set up comes over as a disabled dry run instead. `deeppurgecli doctor` lists where the loaded modules come from and fails when an elevated run loads one from a folder a standard user can change. The update check now points at the zip.
- Bulk uninstall only acts on ticked programs the search is showing. A program you ticked before searching for something else is left alone, and the status bar says how many were skipped that way.
- A custom cleaner file only counts as bundled when its content is exactly what DeepPurge ships, no matter what its Provenance line says. Run as administrator, `deeppurgecli cleaners run` skips local definitions until you approve them with the new `deeppurgecli cleaners approve <file>`, which records the file's path and hash in an administrator-only folder. Editing an approved file puts it back into review.
- Scheduled cleaning set up from a portable copy now uses that copy's Data folder, so it keeps your exclusions and cookie whitelist. Before, the scheduled run couldn't see the portable marker and read the per-user settings instead.
- winapp2.ini updates download the file at the exact commit DeepPurge checked instead of whatever the master branch holds a moment later, and stop at 16 MB, keeping the copy you had. An elevated download records the file's hash in an administrator-only folder, and the elevated app and `deeppurgecli winapp2` check it before every run. A copy edited since then shows as modified locally. The app swaps in a fresh download (your copy goes to Backups), and the CLI refuses it when elevated. The Trust line now reports that check instead of a fixed label.
- `deeppurgecli cleaners list` shows each rule's own size estimate. Before, every rule in a file showed the whole file's total.
- Driver Store cleanup protects packages a connected device is using and packages that hold a driver Windows loads at boot or system start, and a new WHY column says which. Removing a package no longer uninstalls it from the devices using it. `deeppurgecli drivers --remove` takes `--uninstall` when you want that for one package. If pnputil can't say which devices use each package (older Windows builds), nothing is removable. The scan also reads pnputil's XML listing again, which an outdated flag had kept from ever working.
- Each driver package's size counts only its own Driver Store folder. Before, every version of the same INF showed the combined size of all of them.
- With Administrator Protection on, or when you elevate with another admin's password, DeepPurge works on your own account instead of the admin account doing the elevating. Junk and evidence cleaning, autoruns, leftover scans, browser extensions, shortcuts, PATH entries, empty folders, custom cleaners, winapp2 paths, Store apps, the icon cache, developer folder cleanup and the duplicate finder's default folder all use your profile, your redirected folders and your part of the registry, and deleting or backing up an HKCU entry reaches the same hive the scan read. After an icon cache rebuild, Explorer comes back under your account instead of being started elevated.
- Restoring a file from Deletion Recovery brings back the copy that delete sent to the Recycle Bin. When the same path had been recycled more than once, it brought back the newest copy, which could be a later version of the file.
- With a cookie whitelist set, Privacy Cleaner now applies the minimum age, your excluded paths and the link check to a browser's cookie database before it removes any cookie from it. Before, the whitelist cleaning ran ahead of those checks.

## [v0.9.3]: Approved brand source archive

### Added

- Eight original DeepPurge identity explorations now live under `assets/brand/concepts/`. The selection record identifies the layered recovery shield, and an untouched copy of that approved master is stored separately from production assets.

### Changed

- The repository hero and private-desktop product captures were refreshed for the v0.9.3 release.
- Portable GUI and CLI packages now carry matching v0.9.3 metadata and checksums.

## [v0.9.2]: Presentation and release refresh

### Added

- A new Shield + Recovery mark gives DeepPurge a distinct identity at taskbar, app, and repository sizes.
- A private-desktop capture tool records the real WPF interface without using the interactive Windows desktop or staged product data.
- The repository now includes current Programs, Junk Cleaner, and Health Dashboard screenshots plus a GitHub-ready hero image.

### Changed

- The README now leads with the product promise, download links, real interface proof, safety model, and a shorter path to the GUI or CLI.
- App chrome, executable resources, package metadata, and release copy now use the same DeepPurge identity and v0.9.2 version.
- Release packaging now focuses on the portable executables and the maintained Scoop manifest.
- Installed-program capability names now read naturally, and the table gives removal decisions and trust signals enough room to scan.

### Fixed

- Collection-backed empty states now react to count changes, so recovery records and scheduled jobs no longer appear beneath a stale empty card.
- The capture utility chooses between native-window and visual-tree rendering after checking the brand region, preventing incomplete sidebar captures on a private desktop.

### Removed

- The repository-authored winget manifest was removed. DeepPurge still discovers and manages software installed through winget.

## [v0.9.1]: Capability contract and release hardening

### Added
- Reachable Health Dashboard and System Slimming surfaces in the GUI and CLI, with expert-mode mutation gates and generated capability/setting coverage checks.
- Release documentation validation for command routes, test counts, privilege posture, version alignment, and capability claims.

### Fixed
- Observable installed-program enrichment and System Slimming selection updates now refresh bound WPF controls.

### Fixed (P0 install-monitor safety)
- **Quarantined Install Monitor V2 replay**. Install traces now use an authoritative pre/post snapshot, capture installer identity before launch, classify created versus modified files, resolve USN parent FRNs without fabricating paths, correlate Sysmon registry events to the installer process tree/time window, preserve explicit HKU SIDs, and block legacy or diagnostic-only manifests from replay. Replay additionally requires a matching SHA256 and stable filesystem identity, and failed deletes no longer count as removed.

### Changed (P1 deletion contract)
- **Unified deletion outcomes and recovery provenance**. File cleanup now passes through one typed executor with preview, Recycle Bin (`IFileOperation` where available), permanent, secure, queued, skipped, failed, and cancelled outcomes. Summaries expose confirmed versus planned counts/bytes, cleanup callers report per-item failures consistently, and manifests record disposition/recoverability only after confirmed mutations.

### Fixed (P1 leftover ownership)
- **Ownership-conflict gates for leftovers**. File and registry candidates now carry evidence, competing-product conflicts, system protection state, and an explicit auto-removal eligibility decision. Candidates inside another installed product, protected Windows scope, or supported only by weak single-source metadata are review-only in the GUI/CLI surfaces.

### Changed (P1 administrative safety)
- **Reversible administrative mutation policy**. Firewall rules, PATH values, autoruns, services, scheduled tasks, shell registrations, and DeepPurge scheduled jobs now pass matching protection gates, capture before/after state with rollback data, verify post-write state, record typed outcomes in an administrative JSONL ledger, and notify Windows after successful refresh-sensitive changes. Protected sources and mutation types without a rollback provider are explicitly skipped or unsupported in the WPF actions.

### Added (P1 removal capability)
- **Explicit removal capabilities and trust facts**. Every installed-program row now identifies its source-native removal capability, source identity, executable, arguments, owner, publisher, signature, and risk. Native uninstallers and package-manager commands are revalidated immediately before execution, portable folders use recoverable deletion, game-launcher discoveries remain disabled until a source-native action exists, and unsupported or skipped actions never report success. WPF, CLI, and program exports expose the same review facts.

### Changed (P1 duplicate safety)
- **Explicit duplicate keepers and identity revalidation**. Duplicate groups now retain their full content hash and scan-time file identity. The GUI requires one keeper per group; CLI removal accepts a protected reference folder. Pending candidates are re-statted and fully re-hashed immediately before removal, a changed group aborts safely, and typed summaries preserve exact deleted, skipped, failed, and cancelled counts.

### Changed (P1 driver safety)
- **Export-first driver rollback**. Driver removal now exports each package to administrator-owned storage, hashes every exported file and the INF identity into an append-only operation ledger, blocks removal when export or audit recording fails, pins protected firmware/system packages, and exposes verified reinstall/rollback actions in the WPF and CLI surfaces.

### Changed (P1 cleaner safety)
- **Diffable, provenance-bound cleaner updates**. Custom cleaner reports now expose schema/origin/SHA-256/trust facts, invalid definitions move to quarantine while valid versions are retained under LastKnownGood, and winapp2 updates record expanded file/registry target diffs, reject protected Windows package-manager state, and restore the previous database if the metadata commit fails.

### Changed (P1 scan diagnostics)
- **Typed partial-scan confidence**. Scheduled-task, firewall, PATH, autorun, context-menu, service, package-enrichment, health, orphan, and initial scans now retain successful peer items while reporting failed sources, warnings, elapsed time, cancellation, and explicit clean/partial/failed/timed-out/cancelled status. CLI JSON/text, WPF status surfaces, scan diagnostics logs, and support bundles expose the same confidence facts.

### Changed (P1 dependency/toolchain)
- **Pinned build inputs and SQLite maintenance**. The repository now requires the exact .NET SDK 10.0.302, restores from committed lockfiles in locked mode with explicit package-source mappings, and refuses mutable SDK bootstrap downloads. Microsoft.Data.Sqlite and .NET libraries resolve to 10.0.10, while SQLitePCLRaw 3.0.5 carries the SQLite 3.53.4 engine. Release builds validate these inputs, audit dependencies, and run tests before publishing.

### Changed (P2 capability contract)
- **Reachable health, slimming, and expert-mode surfaces**. Health Dashboard and System Slimming are now reachable from the WPF navigation and from read-only-by-default CLI commands. Expert mode gates registry hunting, secure delete, service deletion, and slimming mutations; the slimming grid supports live checkbox selection through observable component models.
- **Observable enrichment and release documentation checks**. Installed-program enrichment now notifies dependent WPF bindings for package source, upgrade, signature, size, last-used, and bundle/OEM facts. A generated capability/setting matrix and release validation now fail on unreachable claims, stale commands, test counts, privilege posture, version headings, or missing capability routes.

### Changed (design)
- **DeepPurge Slate operations console**. The WPF shell now uses a bespoke graphite/cyan default theme, denser navigation, explicit local-data posture, searchable program inventory metrics, clearer uninstall hierarchy, responsive panel toolbars, trust/source badges, and calmer loading/status surfaces. Filled action buttons retain WCAG normal-text contrast across every bundled theme.
- **Accurate navigation and empty states**. Collection-backed empty states now update from observable counts, unavailable leftover deletion stays hidden until a scan enables it, and `--target` launches select the Forced Uninstall navigation item that matches the visible workspace.

### Added (P1 diagnostics)
- **Redacted support bundle export**. `deeppurgecli support-bundle --output <zip>` and a GUI About panel action create a privacy-safe diagnostic ZIP containing doctor results, app summary, package-source health, recent redacted activity/logs, and executable trust facts with a final redaction pass that scrubs all user-profile paths.

### Added (P3 health)
- **Actionable and trend-aware health results**. Each health category now exposes a `CommandTarget` for the relevant panel. Score history is stored as JSONL and the GUI/CLI shows whether the score improved, worsened, or stayed stable since the last check.

### Added (P2 privacy)
- **Domain-level cookie preservation**. Cookie whitelist now opens Chromium and Firefox SQLite cookie databases and deletes only non-whitelisted domains instead of skipping the entire database. Dry-run reports preserved/deleted counts per profile. Locked databases degrade with a clear reason. Backups are created before modification.

### Changed (P2 UX)
- **Inline risk preview replaces modal confirmations**. Driver removal, duplicate cleanup, winapp2 execution, bulk uninstall, and deletion manifest restore no longer use blocking MessageBox dialogs. Each action shows risk/count preview in the status bar and proceeds through existing dry-run/recovery paths. A contract test prevents reintroduction.

### Added (P2 browser security)
- **Browser extension permission risk labels**. Chromium and Firefox extension scans now extract manifest permissions and host_permissions, classify them (Low/Medium/High/Critical) for broad host access, sensitive APIs, native messaging, and background activity, and display risk level and labels in the GUI DataGrid.

### Added (P2 trust)
- **Online release checksum verifier**. `deeppurgecli verify-checksum` and a GUI About panel action fetch the latest release `SHA256SUMS.txt` from GitHub, parse the matching asset entry, and show explicit match/mismatch/unavailable status without auto-installing updates.

### Added (P1 trust)
- **Install-manifest replay identity guards**. install-trace manifests now stamp added files with replay identity data and forced-uninstall replay skips missing, changed-size, changed-timestamp, or SHA256-mismatched files instead of deleting by path alone.
- **Project-level dependency audit gate**. release validation now audits Core, App, CLI, and Tests project files directly, reports outdated packages as actionable advisories, and blocks vulnerable or unreadable dependency graphs without using the failing solution-level `dotnet list` path.
- **Per-item cleanup failure reasons**. Junk and Evidence cleanup summaries now preserve redacted skipped-item reasons, surface them in GUI status/activity history, print and serialize them from CLI clean runs, and test missing-file, protected-path, and command-failure reporting.

### Added (P2 package managers)
- **Source-native package-manager uninstall**. winget, Scoop, and Chocolatey managed rows now uninstall through strict source-specific command builders before falling back to registry uninstall strings. CLI `uninstall --dry-run` previews the exact native command, package-only synthetic rows can be removed without a registry uninstaller, and injection tests cover unsafe package IDs.
- **Release readiness validator**. `Build.ps1` now emits `SHA256SUMS.txt` and can validate version alignment, package release URLs, asset names, manifest hashes, and placeholder removal before publishing winget/Scoop manifests.
- **Package source diagnostics**. `deeppurgecli doctor` now reports winget, Scoop, and Chocolatey source health with versions, roots, package counts, parser status, and remediation hints. GUI enrichment surfaces degraded sources as a warning instead of silently falling back.
- **Shared external process runner**. Core command launch sites now use a runner with `ArgumentList`, timeout/cancellation handling, stdout/stderr caps, exit-status mapping, and redacted command rendering across package managers, repair, schedule, AppX, firewall, service, driver-store, autorun, registry backup/restore, evidence cleanup, system restore, and tray preview paths.
- **Versioned custom cleaner schema**. custom `*.cleaner.json` files can now use a `SchemaVersion: 1` document wrapper with `$schema`, `Rules`, and `Provenance`; legacy root arrays warn with migration guidance, future schema versions block predictably, and `deeppurgecli cleaners schema` prints or exports the bundled JSON schema.

### Added (P2 privacy)
- **Retention and scrub controls**. Settings / Privacy now configures log, activity, and deletion-manifest retention windows plus optional local-path redaction for reports. The GUI can prune expired data, and CLI `settings prune [--dry-run]` reports files, bytes, and activity entries affected.
- **Guarded settings import/export**. Settings files now export as schema-versioned documents with app version and timestamp metadata. CLI `settings import <path> --preview` reports a redacted summary and validation errors without writing, normal imports create rollback backups, and legacy raw `settings.json` files migrate forward under test coverage.
- **Static WPF accessibility/resource checks**. WPF contract tests now fail icon-only controls without automation metadata, missing shared focus indicators, missing empty/error/disabled-state copy, resource keys that drift from `Resources.resx`, and new hardcoded navigation labels without an explicit test allowlist.

### Fixed (P2 docs)
- **Local-only release documentation**. CONTRIBUTING, ARCHITECTURE, README, and packaging guidance now match xUnit v3, the local test suite, current release assets, SHA256 validation, and the absence of GitHub Actions workflows.

### Fixed (P2 reliability)
- **Deletion manifest concurrent access**. manifest writes now use shared file access so GUI/CLI readers and tests cannot briefly lock the daily JSONL file and drop a deletion record.

### Added (P1 safety)
- **Handle-bound registry rollback transactions**. destructive key/value cleanup now opens every registry component without following links, snapshots the exact held object, writes a versioned SHA-256-bound rollback artifact under an Administrators/SYSTEM-only `%ProgramData%` ACL, records write-ahead/final outcomes, and restores only after path, scope, metadata, owner, DACL, and hash validation. Legacy records remain readable but cannot discover or import nearby `.reg` files.
- **GUI deletion recovery panel**. the WPF Safety section now lists deletion manifests, previews valid JSONL entries, runs dry-run restore checks, shows registry/recoverable/unrecoverable counts, and opens the manifest/backup folders.
- **winapp2 update provenance**. `update-winapp2` and the GUI Community Cleaners panel now show local and remote commit/date/hash facts; successful updates save SHA256/byte metadata and back up the previous `winapp2.ini` before replacement.
- **Custom cleaner validation**. `deeppurgecli cleaners validate <file.cleaner.json>` now reports schema errors, unknown fields, risk level, expanded targets, registry scopes, estimates, and blocked rules. CLI cleaner runs skip invalid files, and the GUI Community Cleaners panel shows ready/blocked validation reports for local JSON cleaners.

### Added (premium polish)
- **Intentional empty states and accessible panel actions**. the WPF shell now uses shared empty-state cards for no-result/first-run states across Programs, Safety, System Tools, Winapp2, Schedule, Repair, and History panels. Generated toolbar actions now include tooltips and automation metadata, and Disk Analyzer no longer hardcodes `C:\` in its action label.
- **Settings / Privacy panel**. the GUI now exposes saved AppSettings controls for expert mode, cleanup age guardrails, cookie-domain preservation, excluded cleanup paths, and JSON import/export instead of leaving these controls CLI-only.
- **Scheduled-cleaning creation in the GUI**. the Scheduled Cleaning panel now creates and removes Task Scheduler jobs using constrained cleanup presets, validates HH:MM input inline, and no longer sends users to the CLI for the common workflow.
- **About trust cues**. the About / Updates panel now shows the running executable path, local signing status, SHA256 checksum, and release-verification guidance with refresh and copy actions.
- **Consistent validation feedback**. legacy WPF panel actions now pair selection and input failures with warning toasts instead of relying on status-bar-only messages.

### Fixed (P1 accessibility)
- **Keyboard focus visibility**. shared WPF styles now use a visible accent focus treatment for buttons, inputs, splitters, selectors, tabs, DataGrid cells, and sidebar navigation instead of nulling focus visuals.

### Removed (P1 safety)
- **Hidden free-space wipe primitive**. removed the unused public `SecureDelete.WipeFreeSpaceAsync` volume-fill API. DeepPurge now exposes selected-file and directory secure delete only.

### Fixed (P0 security)
- **Protected helper and original-user process execution**. Elevated launch sites now resolve Windows-owned helpers from absolute System32/Windows paths and reject current-directory, PATH, relative, reparse-point, and unknown bare-name substitutions. winget, Scoop, and Chocolatey resolve only from known install roots and run through a tested Explorer-token broker as the original non-elevated desktop user with separate executable/argument fields, bounded output, safe working directories, and doctor diagnostics. Registered uninstallers no longer fall back to `cmd.exe` for ambiguous paths.
- **Protected Task Scheduler 2.0 actions**. scheduled cleaning now copies the CLI into an administrator-owned, content-addressed ProgramData store, registers executable and arguments as separate Task Scheduler fields, protects task/folder DACLs against same-user edits, exposes principal/action trust diagnostics, and migrates legacy wrappers to disabled dry-run definitions without reading or executing wrapper contents.
- **Firefox extension package containment**. Firefox rows now carry exact profile/package provenance and removal eligibility. Missing, stale, built-in, system, temporary, rooted, traversal, ambiguous, reparse, and drifted entries fail closed; removal recomputes and validates the one direct `{id}` directory or `{id}.xpi` package while preserving profile data.
- **Handle-bound no-follow deletion**. File, tree, secure-erase, internal-artifact, and Recycle Bin workflows now validate final path, object identity, type, reparse status, and operation scope through Windows handles before mutation. Pinned delete handles block target replacement through disposition; protected descendants and root/child junctions fail closed; raw path-based `File.Delete`/`Directory.Delete` calls have been removed from production source.
- **Registry deletion safety funnel**. registry key/value deletes now use one backup-aware helper that validates SafetyGuard, skips registry symlinks, exports a `.reg` backup before deletion, and records deletion manifests only after successful cleanup.
- **Scheduled-cleaning wrapper hardening**. scheduled task wrappers now normalize safe CLI tokens and reject cmd.exe metacharacters, environment expansion, delayed expansion, quotes, and line breaks before writing highest-privilege `.cmd` jobs.
- **GUI winget upgrade launch hardening**. the Programs context-menu upgrade action now launches `winget.exe` directly through a strict package-id command builder instead of interpolating scanner data into `cmd.exe`. Unsafe IDs with spaces, quotes, shell metacharacters, CR/LF, environment expansion, or leading dashes are blocked with a toast and log entry.

### Added (roadmap continuation)
- **Tray icon for scheduled cleaning**: GUI now installs a Windows tray icon with Open, schedule status refresh, background dry-run clean preview, and Exit actions. Minimize/close hides DeepPurge to the tray without interrupting scheduled-cleaning visibility; the tray shows balloon notifications for schedule status and preview results.
- **Chocolatey package discovery**: `PackageManagerScanner` now queries `choco list --local-only --limit-output`, merges matching entries into the installed programs list, and injects Chocolatey-only entries when they are absent from the registry inventory. CLI `list --json` and TSV output include the resulting source/package metadata.
- **OEM bloat scoring**: installed programs now receive an `OemBloatScore` and reason string based on OEM publisher/name signals, support/trial utility terms, and driver/firmware suppression terms. GUI, CLI, CSV, HTML, and JSON exports expose the combined `Flags` value.
- **Orphaned Windows Installer package scan**: Junk Cleaner now scans `%WINDIR%\Installer` for old MSI/MSP files not referenced by active Windows Installer `LocalPackage` registry values. The category is deselected by default and routed through the existing SafetyGuard deletion pipeline.
- **Non-NTFS fallback detection**: `VolumeFileSystem` centralizes `GetVolumeInformationW` checks. `FastDiskAnalyzer` and `DuplicateFinder` report fallback enumeration on ReFS/exFAT/FAT32 or unknown filesystems instead of presenting the NTFS fast path as active.
- **Fluent-style WPF control polish**: shared theme styles now cover Label, GroupBox, GridSplitter, Hyperlink, RichTextBox, DatePicker, and GridView column headers using the active DeepPurge brush resources.

### Tests (roadmap continuation)
- **Package/discovery coverage**: added tests for Chocolatey `--limit-output` parsing, OEM bloat suppression for driver utilities, volume filesystem detection, and MSI/MSP package helper behavior. Test count: 220 → 226.

### Added (P1 trust and safety)
- **Cookie preservation whitelist**: `AppSettings.CookieWhitelist` lets users specify domains (e.g., `github.com`, `google.com`) to preserve during Evidence cleaning. When the whitelist is non-empty, browser cookie database files (Chrome, Edge, Brave, Firefox, Vivaldi, Opera) are skipped. New "Browser Cookies" scan category in EvidenceRemover auto-deselects when a whitelist is active. CLI: `deeppurgecli clean evidence --keep-cookies github.com,google.com`. Settings export/import includes the whitelist.
- **Automated deletion rollback from manifest**: `DeletionManifest` now supports `ListManifests()`, `LoadManifest(date)`, and `RestoreFromManifest(date, dryRun)`. Registry deletions are restored via `reg import` from BackupManager's `.reg` exports. Files are flagged for Recycle Bin recovery. Secure-deleted items are reported as unrecoverable. CLI: `deeppurgecli restore [--date YYYY-MM-DD] [--list] [--dry-run]`.
- **Per-program notes/tags**: `AppSettings.ProgramNotes` dictionary persists notes keyed by program name. `InstalledProgram.Note` property for VM binding. CLI: `deeppurgecli note "Program Name" "keep for compliance"` to set, `--clear` to remove. `list --json` includes notes.

### Added (P3 polish)
- **Activity history clipboard**: `CopyHistoryToClipboard` command added to History panel context menu. Total clipboard copy coverage is now 10 panels (Programs, Junk, Evidence, Autoruns, Services, Drivers, Startup Impact, Duplicates, Orphans, History).

### Fixed (P2 consistency)
- **Error logging parity between GUI and CLI**: `RunInitialScanAsync` catch handler now calls `Log.Error` before setting StatusText, matching all other VM error handlers. Previously the main scan was the only handler that set StatusText without logging.

### Added (P2 CLI)
- **`--json` output for 5 more CLI commands**: `shortcuts`, `snapshot trace`, `schedule list`, `clean`, and `winapp2` (partial) now support `--json` for machine-parseable scripting. Help text updated.

### Fixed (P2 UX)
- **Clipboard commands wired into XAML**: "Copy All to Clipboard" context menu items added to 8 DataGrid panels (Programs, Junk, Evidence, Autoruns, Services, Drivers, Startup Impact, Duplicates). All 9 `CopyXxxToClipboard` VM commands are now reachable via right-click.

### Tests (P1 coverage)
- **25 new tests for round 6 features**: `CookieWhitelistTests` (3 tests: IsCookiePath detection, full-path handling), `DeletionManifestTests` (6 tests: record types, manifest list/load/restore, empty-date fallback), `SysmonReaderTests` (6 tests: availability, path extraction, normalization, dedup, empty input, unavailable fallback), `ProgramNotesTests` (3 tests: notes round-trip, cookie whitelist round-trip, empty defaults). Test count: 195 → 220.

### Fixed (P1 reliability)
- **Replaced 8 remaining empty catch blocks** in `EvidenceRemover`, `SysmonReader`, `DeletionManifest` (2), and `DevDirectoryScanner` (4) with `Log.Warn` calls. All swallowed exceptions now leave a paper trail for field debugging.

### Fixed (P0 audit)
- **DeletionManifest now records registry deletions**: new `RecordRegistry(path, operation)` method wired into `Winapp2Parser`, `CleanerDefinition`, `UninstallEngine`, and `ContextMenuCleaner`. Registry entries now appear in the JSONL manifest, making `RestoreFromManifest` functional for registry operations.
- **Disk analyzer dynamic drive resolution**: `MainViewModel.ScanDiskAsync` now resolves the system drive via `Environment.SpecialFolder.Windows` instead of hardcoding `C:\`. Fixes disk analysis on non-C: Windows installations.
- **DeletionManifest.RecordFile empty catch replaced** with `Log.Warn` so failed size reads leave a paper trail.

### Added (P3 install monitoring)
- **Sysmon event log integration for install monitoring**: `SysmonReader` reads `Microsoft-Windows-Sysmon/Operational` event log for registry change events (IDs 12/13/14) during installer tracing. `TraceInstallV2Async` now captures Sysmon registry changes alongside USN journal filesystem changes, supplementing the before/after registry snapshot with real-time event data. Falls back gracefully when Sysmon is not installed. `deeppurgecli doctor` reports Sysmon availability.

### Added (P3 cleaner ecosystem)
- **15 bundled cleaner definitions for modern apps**: VS Code, Cursor, Windsurf, Discord, Slack, Microsoft Teams, Notion, Obsidian, Figma, Docker Desktop, Zen Browser, Arc Browser, WSL caches, Postman, Spotify. Auto-extracted to `DataPaths.Cleaners/bundled-modern-apps.cleaner.json` on first run. Supplements the stale winapp2.ini (last updated Nov 2025). Users can edit or delete the file.

### Added (P2 parity)
- **Copy scan results to clipboard**: 9 new `CopyXxxToClipboard` relay commands across all major scan panels (Programs, Junk, Evidence, Services, Autoruns, Drivers, Startup Impact, Duplicates, Orphans). Copies TSV-formatted text via `System.Windows.Clipboard`. Status bar confirms row count.
- **Digital signature column on installed programs list**: Programs DataGrid now shows a SIGNATURE column (Signed/Unsigned/Revoked/Untrusted/signer CN) via `DigitalSignatureInspector`. Runs WinVerifyTrust in parallel (8 workers) during initial scan, matching the existing autorun/service pattern. CLI `list --json` includes `signatureDisplay` field. Unsigned or revoked programs are a strong signal for bundleware.

### Changed (P2 ecosystem)
- **xUnit v3 migration**: test suite migrated from xUnit 2.9.3 to xUnit.v3 3.2.2. Visual Studio runner updated to 3.1.5. Verify.Xunit replaced with Verify.XunitV3 31.20.0. All 195 tests pass. Stryker.NET config updated for MTP runner compatibility.

### Fixed (P2 silent catch)
- **DeletionManifest logging**: replaced the one remaining empty `catch { }` in `DeletionManifest.Record` with `Log.Warn` so manifest write failures leave a paper trail.

### Fixed (audit pass 2)
- **HKCR registry hive support**: `CleanerDefinition.Execute` and `LeftoverSignatureDb.ScanForOrphans` now handle HKCR (ClassesRoot) registry paths, matching the detection methods that already supported it. Previously, cleaner rules referencing HKCR would pass applicability checks but silently skip registry cleanup.
- **Locked-file recovery wired into all delete paths**: `SafeDeleteFile` (with Restart Manager query and delete-on-reboot fallback) now used by JunkFilesCleaner, EvidenceRemover, CleanerDefinition, Winapp2Parser, DuplicateFinder, UninstallEngine, and InstallSnapshotEngine instead of raw `File.Delete`. Files locked by running processes are now diagnosed and queued for reboot cleanup instead of silently skipped.
- **Path exclusion list hardened**: `SafetyGuard.IsPathSafeToDelete` now catches `ArgumentException` from `Path.GetFullPath` on malformed exclusion paths in `settings.json`, preventing a corrupted config from breaking all safety checks.
- **Target path traversal guard**: `--target` argument in MainWindow rejects paths containing `..` segments before file existence checks.

### Changed (P2 localization)
- **Navigation labels wired to `.resx` resources**: 8 primary navigation labels in MainWindow.xaml now use `{x:Static props:Resources.Nav_*}` bindings instead of hardcoded strings. Adding a `Resources.de.resx` (or any other culture) file will produce a localized sidebar. `xmlns:props` namespace registered in XAML root.

### Added (P2 parity)
- **CLI app discovery unified with GUI enrichment**: `deeppurgecli list` and `uninstall` now call `PackageManagerScanner.EnrichAsync`, including winget, Scoop, portable app, and game-platform sources. List output includes source and package ID columns. Uninstall accepts package IDs in addition to display names and registry key names.
- **CLI `cleaners` command**: `deeppurgecli cleaners list|preview|run [--dry-run]` exposes custom JSON cleaner definitions through the CLI. Lists applicable rules, previews sizes, and runs with dry-run support.
- **BAM remnant discovery wired into orphan scan**: `deeppurgecli orphans --remnants` now includes BAM execution evidence from `AmcacheParser.FindRemnants` alongside signature-based remnant scanning.

### Fixed (P1 trust and recovery)
- **Registry symlink detection repaired**: `IsRegistrySymlink` now reads the key class via `RegQueryInfoKeyW` with a `StringBuilder` buffer instead of treating any API error as a symlink. Normal keys no longer produce false positives.
- **Locked-file recovery wired into delete flows**: `SafeDeleteFile` queries the Restart Manager for locking processes on sharing-violation errors and queues files for delete-on-reboot via `MoveFileEx(MOVEFILE_DELAY_UNTIL_REBOOT)` as a fallback. All `SafeDeleteDirectory` calls automatically benefit.
- **Shell context-menu `--target` path actionable**: `App.xaml.cs` now parses `--target <path>` from startup arguments. MainWindow navigates to the Forced Uninstall panel with the target name and path pre-populated. Invalid/missing targets show a recoverable warning toast.

### Fixed (P0 safety)
- **GUI junk cleanup routed through shared pipeline**: `CleanJunk_Click` in MainWindow now delegates to `MainViewModel.CleanJunkAsync` instead of deleting files directly. Dry Run, Secure Delete, progress reporting, cancellation, and ActivityLog recording are now honored for all GUI junk cleanup paths.
- **Child-reparse-safe recursive deletion**: New `SafetyGuard.SafeEnumerateFiles`, `SafeEnumerateDirectories`, and `SafeDeleteDirectory` primitives skip child junctions/symlinks during recursive operations. All destructive recursive callers updated: `SecureDelete.WipeDirectory`, `Winapp2Parser`, `CleanerDefinition`, `UninstallEngine.DeleteFileItem`, `EvidenceRemover`, `JunkFilesCleaner`, and `SystemSlimmer`. Prevents a junction under a safe directory from redirecting deletion into unrelated data.

### Fixed (audit pass)
- **CleanerDefinition path traversal hardening**: `DetectFile` paths with `..` segments are now rejected before environment variable expansion. Empty registry subkey names are blocked to prevent attempting hive-root deletion.
- **HealthScorer rounding**: `Math.Round` replaces integer truncation for overall score to prevent score-grade boundary misclassification (74.6 now rounds to 75 = B, not truncates to 74 = C).
- **LockedFileResolver bounds check**: Restart Manager array allocation capped at 1024 entries to prevent unbounded memory allocation from a malicious or corrupted RM response. MoveFileEx failure now logs the Win32 error code.
- **AmcacheParser resource leak and dead code**: Removed unused `Amcache.hve` path check (the parser reads BAM registry data, not the hive file). Fixed `arpKey` disposal with proper `using` statement. Added path-traversal guard (`..` rejection) on expanded registry values. Added null safety in `FindRemnants` LINQ predicate.
- **SystemSlimmer progress reporting**: Failed deletions now correctly report `Skipped = true` in progress callbacks instead of `false`.
- **chkdsk hardcoded C: drive**: `WindowsRepairEngine.ChkDsk` now resolves the system drive dynamically instead of assuming `C:`.
- **USN journal hardcoded C:\**: CLI and GUI install-monitor USN support checks now probe the actual system volume instead of hardcoded `C:\`.

### Changed
- **Target .NET 10 LTS**: All 4 projects migrated from `net8.0-windows10.0.17763.0` to `net10.0-windows10.0.17763.0`. .NET 10 is LTS through Nov 2028 (.NET 8 EOL was Nov 2026). CommunityToolkit.Mvvm upgraded from 8.2.2 to 8.4.2 (adds partial property support). CI workflows updated to .NET 10 SDK. Fixed SYSLIB0057: X509Certificate2 constructor replaced with X509CertificateLoader.

### Security
- **DLL search order hardening**: `SetDllDirectory("")` called in static constructor before any other code, removing the current directory from the DLL search path. Mitigates BleachBit-class CVE-2025-32780 DLL hijack attacks against elevated system utilities. `IncludeNativeLibrariesForSelfExtract` enabled in csproj.
- **Scheduled-task creation hardening (CVE-2025-33067)**: Tasks now run as the current interactive user instead of SYSTEM, mitigating the Batch Logon privilege escalation vector.

### Fixed
- **Dynamic path resolution in SafetyGuard and all cleaners**: Replaced 71 hardcoded `C:\` paths across 8 files (SafetyGuard, JunkFilesCleaner, FileLeftoverScanner, EvidenceRemover, InstallSnapshotEngine, ServiceScanner, FirewallRuleScanner, PathCleaner) with `Environment.GetFolderPath()` and `Environment.SystemDirectory`. Systems with Windows installed on a non-C: drive now have full safety protection and cleaner coverage. Two new test cases validate the dynamic resolution.
- **Replace 57 empty catch blocks with Log.Warn**: All `catch { }` blocks across 20 Core files replaced with `Log.Warn` (for non-fatal failures) or explanatory comments (for intentionally-silent catches in Log.cs, ActivityLog.cs, DataPaths.cs, etc.). Field debugging now has a paper trail for every swallowed exception.
- **Duplicate Spotify entry in leftover-signatures.json**: Removed duplicate Spotify entry (positions 9 and 32). Line 9 retained as it has more complete registry paths.
- **Version-aware shared-path protection in leftover scanner**: When two versions of the same program share an install parent directory (e.g., Blender 4.2 and 4.4 under "Blender Foundation"), the leftover scanner now detects the shared parent and downgrades confidence from Safe to Risky. Prevents accidental deletion of shared settings data (BCU #758).

### Added
- **Global path exclusion whitelist**: `AppSettings.ExcludedPaths` array is checked by `SafetyGuard.IsPathSafeToDelete` before any deletion. Paths in the exclusion list (persisted in `settings.json`) are treated as protected: all scanners and deletion pipelines skip them automatically.
- **Expert/safe mode toggle**: New `AppSettings` infrastructure (`settings.json` persisted via `DataPaths.Config`) with `ExpertMode` toggle on MainViewModel. Default mode can hide dangerous operations (secure delete, advanced scan, registry hunter, service deletion). Setting persists between sessions. Also adds `ExcludedPaths` array for future global path exclusion whitelist.
- **Bundleware / sideload detection**: Programs installed on the same day from a non-trusted publisher that appear as the sole representative of their publisher in that day's installs are flagged as `IsSuspectedBundleware`. Helps users identify software silently installed alongside other programs.
- **Game platform detection (Steam/Epic/GOG)**: New `GamePlatformScanner` parses Steam `appmanifest_*.acf` files across all library folders, Epic Games `*.item` manifests, and GOG Galaxy registry entries. Discovered games appear in the unified programs list with platform badges. Runs in parallel with winget/scoop/portable enrichment.
- **Health dashboard**: New `HealthScorer` assesses system hygiene across 4 categories (Junk Files, Privacy, Startup Impact, Disk Space) with 0-100 scores and A-F grade. VM commands: `RunHealthCheckCommand` with `HealthCategories`, `HealthOverallScore`, `HealthGrade` observable properties.
- **Declarative cleaner format (JSON)**: New `CleanerDefinitionRunner` loads `*.cleaner.json` files from `DataPaths.Cleaners`. Format supports detect (registry), detectFile, files (path + pattern + recurse + removeSelf), and registry rules. SafetyGuard enforcement, dry-run, and progress reporting.
- **Context menu shell integration**: New `ShellExtensionRegistrar` adds/removes a "Uninstall with DeepPurge" right-click menu entry for `.exe` files via HKCU registry. CLI: `deeppurgecli register-shell` / `unregister-shell`.
- **Amcache parsing for remnant discovery**: New `AmcacheParser` reads Windows BAM (Background Activity Moderator) data to find previously-executed binaries. `FindRemnants` cross-references against installed programs to discover orphaned executables.
- **ARM64 build target** (corrected 2026-12-31): this entry used to say GitHub Releases include `win-arm64` builds. They never did. v0.9.0 through v0.9.3 shipped x64 only, and `Build.ps1` publishes `win-x64`.
- **System Slimming module**: New `SystemSlimmer` scans ~15 removable Windows components (wallpapers, sample media, help files, patch cache, delivery optimization, WER reports, font cache, log folders) with per-item sizes. Delete through SafetyGuard with dry-run and progress support. VM commands: `ScanSlimmableCommand`, `RunSlimCommand`.
- **Junk growth history tracker**: `ActivityLog.GetCleanHistory` aggregates cleanup runs into daily summaries (date, total bytes freed, run count) for trend visualization. VM exposes `CleanHistory` collection and `CleanHistorySummary` string.
- **Orphan scan without prior uninstall**: New `LeftoverSignatureDb.ScanForOrphans` method checks all 281 signature profiles against the current system to find remnants of programs that were previously uninstalled by other means. CLI: `deeppurgecli orphans --remnants`. Addresses BCU #736 and Ashampoo's "forensic analysis" feature.
- **Leftover signature database expanded to 281 profiles**: Added 231 new application profiles covering gaming, productivity, communication, development, security, media, system utilities, cloud, browsers, design, office, networking, VPN, password managers, and more. Up from 50 profiles.
- **Restart Manager locked-file detection**: New `LockedFileResolver` uses the Windows Restart Manager API (`rstrtmgr.dll`) to identify which processes hold locks on files that can't be deleted. Also provides `QueueDeleteOnReboot` via `MoveFileEx(MOVEFILE_DELAY_UNTIL_REBOOT)` for stubborn locked files.
- **Portable app detection**: New `PortableAppScanner` discovers standalone executables in `%USERPROFILE%\Desktop`, `%USERPROFILE%\Downloads`, `C:\PortableApps`, and removable drives. Apps are shown with a "Portable" source badge in the programs list. Runs in parallel with winget/scoop enrichment. Only Uninstalr previously offered this capability.
- **Install Monitor 2.0**: USN journal-based filesystem change tracking (`UsnJournalReader`) replaces the before/after snapshot walk. Catches every NTFS file create/modify/rename/delete during an installer run. Falls back to legacy snapshot diff on non-NTFS or when the journal is unavailable. CLI: `--legacy` flag forces the old path.
- **Install Monitor UI**: "Track This Installer" panel in the SYSTEM TOOLS section with program name, installer path, browse button, and trace workflow. Results display inline with upgrade-aware delta.
- **SpecialDetect browser detection** for winapp2.ini: `DET_CHROME`, `DET_FIREFOX`, `DET_OPERA`, `DET_EDGE`, `DET_THUNDERBIRD`, `DET_SAFARI`, `DET_SEAMONKEY`, `DET_WATERFOX`, `DET_PALE_MOON` are now evaluated against real registry keys instead of always returning "applicable". Unknown tokens remain permissive.
- **CSV / JSON export** on drivers, shortcuts, duplicates, and startup-impact panels via `--export <file> --format csv|json` CLI flags. New `GridExporter` in Core.
- **High Contrast theme**: WCAG AAA, pure black background with bright saturated accents (cyan/yellow/green/red). 9th theme in the theme picker.
- **Upgrade-aware snapshots**: `InstallDelta.RemovedFiles` and `RemovedRegistryKeys` now surfaced in both the GUI status line and CLI output. `IsUpgrade` flag labels upgrade vs fresh-install deltas.
- **Activity History tab**: structured JSONL activity log (`ActivityLog.cs`) records every cleanup/repair/snapshot/winapp2 operation. New "History" sidebar panel shows the last 200 entries with timestamp, operation type, summary, items, and bytes freed.
- **Intune/SCCM detection scripts**: `deeppurgecli detection-script --program "Name" [--export file.ps1]` generates a PowerShell detection script for Microsoft Intune or SCCM deployment.
- **Windows toast notifications**: `ToastNotifier` using `Microsoft.Toolkit.Uwp.Notifications`. Scheduled cleaning runs from the CLI now show a Windows toast with the cleanup summary.
- **Screen-reader narration**: `AutomationProperties.Name` and `.HelpText` on all v0.9 SYSTEM TOOLS panels (drivers, startup impact, shortcuts, duplicates, winapp2, repair, schedule, install monitor, about).
- **Localization infrastructure**: `Properties/Resources.resx` with top 20 UI strings and a strongly-typed `Resources.Designer.cs` accessor. Ready for Crowdin submission.

### Security hardening (research round 2)
- **CVE-2025-30399 mitigation**: `TargetLatestRuntimePatch` enabled via `Directory.Build.props` to pin .NET runtime ≥8.0.17.
- **DuplicateFinder thread-safety**: replaced `Dictionary` with `ConcurrentDictionary` for hash cache to prevent data corruption under concurrent scans.
- **Symlink/junction traversal guards**: all recursive deletion paths in FileLeftoverScanner, JunkFilesCleaner, and EvidenceRemover now check `FileAttributes.ReparsePoint` before traversal. `GetDirectorySize` uses `EnumerationOptions.AttributesToSkip`.
- **Registry symlink detection**: `SafetyGuard.IsRegistrySymlink()` checks for `REG_LINK` class before any registry write/delete in UninstallEngine. Prevents TOCTOU privilege escalation via registry symbolic links.
- **NuGet supply chain hardening**: `packages.lock.json` generated for all projects, CI uses `--locked-mode`, NuGet audit enabled at `moderate` level, package source mapping in `NuGet.Config`.
- **Silent catch logging**: 22 empty `catch { }` blocks in RegistryLeftoverScanner replaced with `Log.Warn()` calls for field debugging.
- **ManagementObject disposal**: WMI `ManagementObject` instances in SystemRestoreManager and SecureDelete now properly disposed via `using`.
- **Always-keep protection**: `ProtectedPrograms` persisted list excludes marked programs from batch uninstall. `IsProtected` flag on `InstalledProgram`.
- **External signature loading**: `LeftoverSignatureDb` now loads `*.signatures.json` files from `DataPaths.Cleaners` alongside the embedded database for community contributions.
- **Toast notification migration**: replaced deprecated `Microsoft.Toolkit.Uwp.Notifications` with direct WinRT `Windows.UI.Notifications` API. Removes transitive `System.Drawing.Common` 4.7.0 vulnerability.

### Changed
- TFM updated from `net8.0-windows` to `net8.0-windows10.0.17763.0` across all 4 projects to enable WinRT toast notification APIs.

### Dependencies
- Removed: `Microsoft.Toolkit.Uwp.Notifications 7.1.3`: deprecated, replaced with WinRT API.

### Research-driven additions (competitive analysis pass)
- **Leftover signature database**: embedded JSON database with 50 application profiles (Chrome, Firefox, Adobe, Steam, etc.) for known leftover paths. Signature-matched leftovers are flagged as Safe confidence before heuristic matching runs.
- **Administrator Protection (SMAA) readiness**: `UserIdentity` helper resolves the real interactive user's SID and LocalAppData even when running under Windows 11 SMAA elevation. InstalledProgramScanner and DataPaths use the real user's paths.
- **SafetyGuard path-traversal hardening**: paths containing `..` segments are rejected before normalization. 5 new test cases for traversal patterns.
- **Backup file validation**: `BackupManager` now validates registry backup content (non-empty, starts with `Windows Registry Editor Version 5.00`). Truncated backups log a warning instead of silently passing.
- **True disk footprint**: `InstalledProgram.ActualSizeBytes` computed by walking InstallLocation + AppData + ProgramData paths in parallel. Falls back to registry's EstimatedSizeKB.
- **Hash caching for duplicate finder**: persistent JSON cache keyed by (path, size, mtime). Second scans of the same directories are near-instant.
- **Configurable uninstall timeout**: default increased from 10 to 30 minutes. Settable via `UninstallEngine.UninstallerTimeout` and CLI `--timeout` flag.
- **Winget JSON output**: `PackageManagerScanner` tries `winget list --output json` first, falls back to fixed-width table parsing for older winget versions.
- **Orphaned Package Cache scanner**: `JunkFilesCleaner` scans `C:\ProgramData\Package Cache\` and flags entries whose parent product is no longer installed.
- **USB device history cleaner**: new trace category in `EvidenceRemover` for USBSTOR registry entries and SetupAPI logs.
- **Free space wipe**: `SecureDelete.WipeFreeSpaceAsync()` fills unallocated disk space with random data. Auto-detects SSD vs HDD via WMI MediaType.
- **Recently-installed highlighting**: programs installed in the last 7 days get an accent-colored left border in the Programs DataGrid.
- **IconExtractor WPF decoupling**: moved from Core to App. `InstalledProgram.Icon` changed to `object?`. Core.csproj no longer has `UseWPF=true`.

### Fixed
- `deeppurgecli doctor` now includes suggested fixes for actionable warning/failure paths, including missing system tools, inaccessible registry/shell roots, and unwritable data folders.

### Tests
- **Mutation testing infrastructure**: Stryker.NET 4.15.0 installed as local dotnet tool with `stryker-config.json` targeting SafetyGuard, SecureDelete, UninstallEngine, and DeleteOptions. Run via `dotnet stryker` from repo root.
- **Snapshot testing with Verify.Xunit**: Added Verify.Xunit 31.12.5. Two initial snapshot tests for ProgramExporter CSV and JSON output formats. Snapshot diffs caught automatically in CI.
- Expanded stabilization coverage for `DriverStoreScanner.ParseText`, `InstallSnapshotEngine.Diff`, and `WindowsRepairEngine` command sanitizers.

## [v0.9.0]: Ten-feature competitive pass + headless CLI

### Wide-net completion (post-audit hardening)
- **7 new GUI panels** under a "SYSTEM TOOLS" sidebar section: Driver Store, Startup Impact, Broken Shortcuts, Duplicate Files, Community Cleaners (winapp2), Repair Windows, Scheduled Cleaning, About / Updates. Each panel auto-scans on first navigation; confirmation dialogs gate destructive actions.
- **`deeppurgecli doctor`**: 14-check environment self-test (elevation, OS version, pnputil/schtasks/winget availability, WDI traces, DriverStore, registry access, log writability, snapshot dir, winapp2 cache). Exit 1 on any failure so CI can gate on it.
- **Unit test project** (`tests/DeepPurge.Tests`, xUnit): **64 tests pass** covering UpdateChecker version-compare (regression tests for the 3-part-vs-4-part bug), Winapp2Parser bucket routing, StartupImpact thresholds, SafetyGuard block/allow lists, ScheduleManager name sanitisation, DataPaths resolution. Wired into the CI workflow.
- **GitHub Actions**: `.github/workflows/build.yml` (CI: build + test + artifact upload on every push/PR) + `.github/workflows/release.yml` (on tag push: build + test + SHA256 + release-asset upload of both exes).
- **winget + Scoop manifests**: `packaging/winget/SysAdminDoc.DeepPurge.yaml` (singleton manifest ready for `wingetcreate update`) + `packaging/scoop/deeppurge.json` (Scoop bucket manifest with autoupdate + pre-install portable-marker hook).
- **Authenticode signing**: `Build.ps1 -Sign` detects signtool.exe under the Windows SDK, supports PFX file + SecureString password, env-var (`DEEPPURGE_CERT_PATH`/`_PASSWORD`), or cert-store thumbprint. Signs both exes with SHA256 + RFC 3161 timestamp and verifies. Fails soft: unsigned builds still ship.
- **Install-manifest replay uninstall**: `MainViewModel.ForcedUninstallByManifestAsync(programName)` loads a previously-captured install delta and replays its deletions through `SafetyGuard` + `DeleteOptions`. Closes the "open-source Revo" loop between snapshot capture and uninstall.
- **3 new XAML value converters** in `Converters/V09Converters.cs`: `BytesToSizeConverter`, `BoolToOldBadgeConverter`, `PathListJoinConverter`.

### Core hardening (audit pass)

Pre-polish audit shipped the following fixes: UpdateChecker version-compare (3-part vs 4-part semver), ScheduleManager quote-escape (now uses per-job `.cmd` wrapper script, no inline quoting), StartupImpactCalculator (namespace-independent XML walk, multi-schema field lookup), Winapp2Parser (DetectOS / SpecialDetect / DetectFile / numbered Detect routed to correct buckets), ShortcutRepairScanner (dedicated STA thread, COM RCW release in `finally`, `SHFileOperation` Recycle Bin), DriverStoreScanner (schema-agnostic XML parsing via `LocalName`, OEM-codepage stdout, InvariantCulture date parse fallback), DuplicateFinder (`ArrayPool<byte>`, sort-safety for missing files), InstallSnapshotEngine (parallel roots via `Task.WhenAll`, gzipped snapshots, pruning to 3-per-program/30-global, atomic JSON write), WindowsRepairEngine (narrow font/icon cache deletes instead of `del /s`, correct console-encoding passthrough), DataPaths (error propagation on portable-enable failure), and the MainViewModel.Extensions HTTP work (shared `HttpClient` with 15s timeout, per-command try/catch with `Log.Error`). Plus a new `Core/Diagnostics/Log.cs` helper that rotates at 5 MB so swallowed exceptions leave a paper trail.

### Original research-driven feature pass

Research-driven feature pass against BCUninstaller, BleachBit, RAPR/DriverStoreExplorer, Czkawka, SophiApp, and the winapp2.ini community database. Every recommendation from the April 2026 competitive-research report landed.

### Added: Core services (`DeepPurge.Core`)
- **`App/DataPaths.cs`**: Single source of truth for per-user data location. Detects `DeepPurge.portable` next to the running exe and redirects every setting / backup / log / snapshot to `./Data/` beside the binary. BCU `PortableSettingsProvider` pattern. `BackupManager`, `ThemeManager`, and `App.xaml.cs` all migrated to use it.
- **`Drivers/DriverStoreScanner.cs`**: `pnputil /enum-drivers /format:xml` (with text-output fallback) parser. Computes FileRepository size per package, groups by `OriginalName`, flags non-latest versions as `IsOldVersion`. `DeleteAsync` routes through `pnputil /delete-driver` with `/force` option. Reference: `lostindark/DriverStoreExplorer` (RAPR).
- **`Startup/StartupImpactCalculator.cs`**: Parses `%SystemRoot%\System32\wdi\LogFiles\StartupInfo\Startup{SID}_*.xml` and classifies each process High / Medium / Low using Microsoft's documented thresholds (3 MB disk / 1000 ms CPU for High; 300 KB / 300 ms for Medium). Pure XML: no undocumented APIs.
- **`Repair/WindowsRepairEngine.cs`**: Wrapper for sfc / DISM (`ScanHealth`, `RestoreHealth`, `StartComponentCleanup`, `ResetBase`) / chkdsk / font & icon cache rebuild / `winget repair` / `msiexec /fa`. Live stdout streaming via `IProgress<string>`. Cancellable. Product-code and winget-ID sanitised.
- **`Shortcuts/ShortcutRepairScanner.cs`**: Walks Desktop + Start Menu (per-user + common) for `.lnk`, parses via `IShellLinkW` + `IPersistFile` COM, classifies Valid / Broken / Unresolved / MsiAdvertised / Store. `SLR_NO_UI` prevents "find target" prompts during bulk scan.
- **`Cleaning/Winapp2Parser.cs`** + `Winapp2Runner`: Parses community `winapp2.ini` cleaner database. Honours `Detect=` / `DetectFile=` applicability gating, `FileKey*` with `RECURSE` / `REMOVESELF` modifiers, `RegKey*` with SafetyGuard enforcement. Auto-downloads from `MoscaDotTo/Winapp2` on first run to `DataPaths.Cleaners`.
- **`FileSystem/DuplicateFinder.cs`**: Three-stage hash: size grouping → XXH3 first-MB head → XXH3 full for collisions. Uses `System.IO.Hashing.XxHash3` (new NuGet dep). Skips `FileAttributes.ReparsePoint` to avoid junction loops. Algorithm lifted from Czkawka.
- **`InstallMonitor/InstallSnapshotEngine.cs`**: **Flagship feature.** Pre/post snapshot diff of Program Files / ProgramData / LocalAppData / AppData + `HKLM\SOFTWARE`, `WOW6432Node`, `HKCU\SOFTWARE` (depth-3 subkey manifest). `TraceInstallAsync` launches an installer, waits for exit + 5s idle, snapshots again, persists the delta as `{name}.manifest.json`. `ReplayRemoveAsync` feeds the manifest back through SafetyGuard for exact-manifest forced uninstall. Closes the #1 feature gap vs Revo.
- **`Schedule/ScheduleManager.cs`**: Creates / lists / removes Task Scheduler jobs under `\DeepPurge\` via `schtasks.exe`. Runs as SYSTEM with highest privileges. `Create`, `Delete`, `List` operations.
- **`Updates/UpdateChecker.cs`**: Hits `GitHub /repos/{owner}/{repo}/releases/latest`, diffs semver, returns `UpdateInfo`. 8-second timeout. Never blocks startup.

### Added: Headless CLI (`DeepPurge.Cli`)
- New `DeepPurgeCli.exe`: separate project, `asInvoker` manifest so it's scriptable from Task Scheduler / PowerShell / cmd without a UAC prompt.
- Commands: `version`, `portable`, `list`, `uninstall`, `clean`, `repair`, `drivers`, `startup-impact`, `shortcuts`, `duplicates`, `snapshot trace`, `winapp2`, `schedule`, `check-update`.
- Exit codes follow BCU convention: `0` ok, `1` general fail, `2` bad args, `13` access denied, `1223` cancelled.

### Added: GUI (`DeepPurge.App`)
- `ViewModels/MainViewModel.Extensions.cs`: Partial class exposing the ten new Core services as `ObservableCollection`s + `[RelayCommand]` methods, ready for XAML panel binding. Async with `_dispatcher.Invoke` marshaling. Observable properties for badges, summaries, live output.

### Changed
- Version bumped `0.8.1` → `0.9.0` across `DeepPurge.Core.csproj`, `DeepPurge.App.csproj`, `DeepPurge.Cli.csproj`, `BUILD.bat`, `Build.ps1`, `README.md`, `App.xaml.cs`.
- `BackupManager.BackupRoot`, `ThemeManager.SettingsFile`, `App.CrashLogDir` now resolve through `DataPaths`: transparently honour portable-mode redirection.
- `Build.ps1` now publishes both `DeepPurge.exe` and `DeepPurgeCli.exe` into `build/`. Cleanup pass spares both exes; drops all side artifacts.
- Solution file adds the `DeepPurge.Cli` project entry + build configs.

### Dependencies
- New: `System.IO.Hashing 8.0.0`: for the duplicate finder's XXH3 hashing. No other new deps.

## [v0.8.1]: UX polish + WizTree-speed disk analyzer

### Added
- **Startup shows a real percentage**: the spinning circle on the loading screen is replaced by a big live "N%" readout plus a determinate progress bar. Each of the 11 scan phases ticks the bar as it finishes so the user can see what's happening instead of just a looping animation.
- **Disk Analyzer now uses WizTree's MFT technique**: new `FastDiskAnalyzer` reads the raw NTFS `$MFT` via `FSCTL_ENUM_USN_DATA` in one sequential sweep, then pulls sizes in a single `FSCTL_GET_NTFS_FILE_RECORD` pass. One warm volume handle replaces millions of random-seek `FindFirstFile` calls. Non-NTFS volumes fall back to a parallel `FindFirstFileExW` walk with the `FIND_FIRST_EX_LARGE_FETCH` hint and `FindExInfoBasic` (skips the 8.3 short-name lookup): still materially faster than `Directory.EnumerateFiles`. Scan time appears in the status bar.
- **Registry Hunter rewritten along NirSoft RegScanner / Eric Zimmerman lines**: now scans HKLM, HKLM\\WOW6432Node, HKCU, and HKCR in parallel; adds a scope filter (Keys / Value names / Value data); adds optional compiled regex for pattern matching; streams a live hit counter to the UI every 32 matches. Same hit / depth / time caps as before so unbounded searches can't melt the process.

### Fixed
- **Uninstalled programs now disappear from the list immediately** after a successful uninstall. No need to hit Refresh to see the row go away; the underlying engine still honours the registry on rescan so broken-uninstaller cases don't pretend to succeed.

## [v0.8.0]: Competitive feature pass

Research-driven feature pass inspired by BCUninstaller, Revo Uninstaller, BleachBit, PrivaZer, and Sysinternals Autoruns.

### Added
- **Package manager detection (BCU-inspired)**: new `PackageManagerScanner` enriches the installed-programs list with `winget` metadata and injects Scoop apps that don't register with the Windows installer DB. Shows a "winget ↑" badge when an upgrade is available and exposes a context-menu "Upgrade via winget" action that shells out with the package ID.
- **Digital signature validation (Autoruns-inspired)**: new `DigitalSignatureInspector` wraps `WinVerifyTrust` (wintrust.dll) and runs across 8 parallel workers for each autorun/service entry. Every row now has a SIGNATURE column showing the signer's CN, `Unsigned`, `Untrusted`, `Revoked`, or blank when the binary is unreachable.
- **Bulk uninstall (BCU-inspired)**: `UninstallEngine.UninstallBatchAsync` uninstalls every checked program sequentially with silent flags. One restore point is created at the start of the batch (Windows throttles `SRSetRestorePoint`, so one per-program is a bad idea). Wired to a new "Uninstall Selected" button on the Programs toolbar and a context menu item. Confirmation modal warns before proceeding.
- **Silent-switch database (PatchMyPC-inspired)**: new `SilentSwitchDatabase` extends the old family heuristic with vendor-fingerprint overrides (`unins000.exe` → InnoSetup, `au_.exe` → NSIS, `Update.exe` → Squirrel) and flag tables. Used automatically in bulk mode.
- **Registry Hunter (Revo-inspired)**: new `RegistryHunter` walks HKLM, HKCU, and HKCR for arbitrary substrings with per-call hit / depth / time caps. Surfaced in a new sidebar panel with a search box + results grid.
- **Secure delete (BleachBit-inspired)**: new `SecureDelete` does a single-pass cryptographic-random overwrite + opaque rename + delete. Multi-pass DoD-style wipes are intentionally skipped (obsolete on SSDs, waste write cycles). Toggled via a status-bar checkbox that applies to junk, evidence, and leftover deletion.
- **Dry-run / Preview mode (BleachBit-inspired)**: new `DeleteOptions.DryRun` flag threads through every destructive pipeline. When enabled, scanners enumerate and size items but skip the actual delete. Status bar shows "Would free X" instead of "Freed X". Progress bar still animates so the user can confirm the preview ran.
- **Live progress bars for every long-running delete**: new `DeleteProgress` record + `IProgress<T>` wiring through junk cleaning, evidence cleaning, leftover deletion, and bulk uninstall. Status bar shows current item, `(n/total)`, and running byte count.
- **Registry Backups panel**: sidebar entry that opens `%LocalAppData%\DeepPurge\Backups\` so users can inspect, import, or prune the `.reg` exports the engine creates before every destructive registry op.

### Fixed (v0.7 follow-ups)
- **F1** Bare deletion loop moved out of the view into `JunkFilesCleaner.DeleteJunkSafe` with SafetyGuard enforcement, progress, and dry-run support. The view now just awaits the VM.
- **F2** Leftover deletion exposes full progress via `DeleteLeftoversAsync(..., DeleteOptions, IProgress<DeleteProgress>, CancellationToken)`. The old `(int, int)` overload is preserved for compatibility.
- **F3** Build.ps1 analyzer warnings fixed: `Ensure-DotNetSDK` → `Confirm-DotNetSDK` (approved PowerShell verb), unused `$cleanOutput` removed.
- **F4** `dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true` verified clean: 66 MB single-file exe produced.
- **F5** Forced-scan leftover count is reported in the status bar + toast *before* delete so users see the blast radius; delete itself is already confirmation-gated via the Delete Selected button.

### Changed
- `InstalledProgram.SourceDisplay` now shows `winget ↑` when an upgrade is available from a package manager, trumping the raw registry hive label.
- `AutorunScanner` populates Publisher from the certificate subject when the registry omits it: matches how Autoruns presents unsigned vendor binaries.
- `ServiceScanner` now resolves `\SystemRoot\` and relative `system32\...` paths before signature check, eliminating false "Missing" reports on core Windows services.
- Default initial-scan no longer auto-selects orphaned services or tasks; bulk-operation opt-in is now explicit.

### Removed
- Nothing removed. All v0.7 APIs retained (with additive overloads).

## [v0.7.0]: Production hardening pass

### Fixed (critical)
- **UninstallEngine.BuildUninstallerStartInfo**: rewrote the command parser. The previous `ParseCommand` returned the *entire* command as `FileName` when the exe token had no backslash (e.g. `unins000.exe /S`), which caused `Process.Start` to fail for most NSIS/InnoSetup uninstallers. Unquoted paths with spaces now route through `cmd /c` so Windows parses them correctly.
- **AutorunScanner.DisableAutorun**: "Disable" previously deleted the Run value outright, so disabling an autorun entry and closing DeepPurge lost the command forever. Now uses the `StartupApproved\Run` flag pattern (same mechanism as Task Manager's Startup tab) so disable is truly reversible.
- **EvidenceRemover**: removed Jump-Lists double-counting: `ScanRecentDocuments` no longer enumerates the same `AutomaticDestinations` files that `ScanJumpLists` manages as a directory.
- **ServiceScanner.IsOrphanedService**: no longer flags legit system services with NT-style paths (`\SystemRoot\...`, `system32\...`) as orphaned. Resolves against `%SystemRoot%` before `File.Exists`.
- **IconExtractor** cache keys now use `\0` separators so paths containing `|` cannot collide.

### Fixed (high)
- **ScheduledTaskScanner**: removed dead code; `Get-ScheduledTaskInfo` now receives both `-TaskName` and `-TaskPath`; DateTime fields render correctly across PowerShell versions.
- **BackupManager**: registry paths are strictly validated before being passed to `reg.exe export` (defense in depth against injection via weird key names); filenames are sanitized.
- **WindowsAppManager**: `PackageFullName` is validated against a tight charset before being embedded in a PowerShell `Remove-AppxPackage` command.
- **MainViewModel**: dispatcher is now resolved via `Application.Current.Dispatcher` so the VM is constructible outside the UI thread; icon back-fill has its own cancellation token and is cancelled on refresh/close.
- **MainWindow** reuses the shared `UninstallEngine` from the VM instead of spawning fresh instances per click (removes leaked event subscriptions).
- **App.xaml.cs** wires up `DispatcherUnhandledException`, `AppDomain.UnhandledException` and `TaskScheduler.UnobservedTaskException`: crashes now write a log to `%LocalAppData%\DeepPurge\Logs\` and the app survives dispatcher exceptions.

### Added (v0.7)
- Five new themes to match the README claim: Catppuccin Mocha (dark default), OLED Black, Dracula, Nord Polar, GitHub Dark. Theme choice persists to `%LocalAppData%\DeepPurge\theme.txt`.

## [v0.3.0]
- ci: add build and release workflow
- Initial uploaded drop

## Roadmap archive: 2026-08-10: ROADMAP.md

<details>
<summary>Original roadmap snapshot</summary>

```markdown
# Roadmap

Living plan. Items sit here until they ship or get dropped; dropping is a valid outcome.
Blocked items live in `Roadmap_Blocked.md`.

## Active items

No active implementation items.

## What we will NOT ship

Explicit "no" list, so anyone proposing these doesn't waste effort:

- **Multi-pass DoD wipes**. obsolete on SSDs, wastes write cycles. Single-pass
  cryptographic random already covers the real threat model.
- **Keyboard shortcuts**. user preference
- **Feature flags / A-B gating**. overkill for a local desktop tool
- **Cloud sync of settings**. privacy surface without clear value
- **MSIX distribution**. sandboxes DeepPurge out of the HKLM autorun edits it
  needs to function; actively harmful for this app

## Research-Driven Additions

### P0

- [ ] P0: Quarantine Install Monitor V2 replay until provenance is trustworthy
  Why: USN leaf names are converted to incorrect root paths, volume-wide modifications are treated as installer-created, fallback snapshots occur after installation, and Sysmon events are not safely attributed.
  Evidence: `src/DeepPurge.Core/InstallMonitor/UsnJournalReader.cs`; `src/DeepPurge.Core/InstallMonitor/InstallSnapshotEngine.cs`; `src/DeepPurge.Core/InstallMonitor/SysmonReader.cs`; Windows `USN_RECORD_V3` documentation; cited academic uninstaller/remover study.
  Touches: `src/DeepPurge.Core/InstallMonitor/`, manifest schemas, trace/replay WPF and CLI, injected install-monitor tests
  Acceptance: Until a new eligible manifest is produced, tracing falls back to the pre/post V1 path and V2 data is diagnostic-only; the replacement resolves parent FRNs, captures pre-launch identity, correlates the installer process tree/time window, distinguishes create from modify, preserves HKU SID/hive, and permits replay only for created objects whose identity still matches.
  Complexity: L

### P1

- [ ] P1: Centralize deletion policy, outcomes, and success-only provenance
  Why: `UseRecycleBin`, dry-run, secure mode, result counts, and manifests mean different things across pipelines, so permanent or failed operations can be reported as recoverable success.
  Evidence: `DeleteOptions`; `UninstallEngine`; `DuplicateFinder`; `EmptyFolderScanner`; `SystemSlimmer`; `CleanerDefinition`; `Winapp2Parser`; `MainWindow.xaml.cs`; Sifty/Mole recoverable-default and audit designs.
  Touches: `src/DeepPurge.Core/Safety/`, every destructive Core pipeline, WPF/CLI result surfaces, activity/recovery manifests, tests
  Acceptance: One typed executor exposes preview, Recycle Bin, permanent, secure, queued, skipped, failed, and cancelled outcomes; ordinary user-file cleanup defaults to `IFileOperation` recycling where supported; only confirmed operations enter manifests/counts; all existing deletion callers and per-item cleanup-failure details use the same contract.
  Complexity: XL

- [ ] P1: Add ownership-conflict gates to leftover attribution
  Why: Name/publisher/install-location heuristics can attribute shared or adversarial paths to the wrong program and offer unrelated data for deletion.
  Evidence: `src/DeepPurge.Core/FileSystem/FileLeftoverScanner.cs`; `src/DeepPurge.Core/Registry/RegistryLeftoverScanner.cs`; `src/DeepPurge.Core/Uninstall/UninstallEngine.cs`; cited academic uninstaller/remover study.
  Touches: file/registry leftover scanners, installed-product index, MSI/package ownership adapters, candidate evidence models, preview WPF/CLI, tests
  Acceptance: Candidates carry each supporting signal and conflicts against other installed products/components; paths claimed by another product, Windows, or weak single-source metadata are protected/review-only; crafted metadata pointing at another app or Windows directory never becomes auto-removable.
  Complexity: L

- [ ] P1: Route non-file administrative mutations through reversible safety policy
  Why: Firewall, PATH, service/autorun, and scheduled-task actions bypass existing guards, omit backups/refresh notifications, or expose unsupported mutations.
  Evidence: `src/DeepPurge.Core/Firewall/FirewallRuleScanner.cs`; `src/DeepPurge.Core/Shell/PathCleaner.cs`; `src/DeepPurge.Core/Startup/AutorunScanner.cs`; `SafetyGuard.cs`; scheduled-task action handlers.
  Touches: safety and operation-ledger services, firewall/PATH/autorun/service/task modules, WPF/CLI actions, tests
  Acceptance: Every mutation runs a matching protection rule, records before/after state and rollback, reports exact outcome, sends required system refresh notifications, and disables UI/CLI actions for unsupported source types; protected services/rules/PATH entries cannot be changed through production code.
  Complexity: L

- [ ] P1: Model removal capability and uninstaller trust explicitly
  Why: Portable/game discoveries can report successful uninstall without an action, while selected HKCU/HKU uninstall strings cross into the elevated process without visible trust facts.
  Evidence: `src/DeepPurge.Core/Packages/PortableAppScanner.cs`; `src/DeepPurge.Core/Packages/GamePlatformScanner.cs`; `src/DeepPurge.Core/Uninstall/UninstallEngine.cs`; `src/DeepPurge.App/app.manifest`; BCUninstaller capability/risk patterns.
  Touches: installed-program models/scanners, `UninstallEngine`, signature/path-owner inspection, WPF/CLI program rows and results, tests
  Acceptance: Each row declares `NativeUninstaller`, `PackageManager`, `PortableFolder`, `GameLauncher`, or `Unsupported` capability with source identity and trust facts; unsupported actions are disabled; no skipped action reports success; executable path, owner/publisher, arguments, and risk are reviewable before elevated execution.
  Complexity: M

- [ ] P1: Revalidate duplicate identity and require an explicit keeper policy
  Why: Duplicate groups can drift between hashing and deletion, and the implicit age-based keeper gives users no per-group or reference-folder control.
  Evidence: `src/DeepPurge.Core/FileSystem/DuplicateFinder.cs`; Czkawka reference-folder, keeper, and saved-selection patterns.
  Touches: duplicate models/scanner/deleter, duplicate WPF/CLI, operation results, tests
  Acceptance: Every candidate is re-statted and fully re-hashed immediately before removal; any changed group aborts safely; users can select the keeper or a protected reference folder; no group is deleted without one retained identity; failed/skipped counts are exact.
  Complexity: M

- [ ] P1: Export and bind a rollback package before driver deletion
  Why: DeepPurge removes driver-store packages without the export/backup workflow exposed by Windows and DriverStoreExplorer.
  Evidence: `src/DeepPurge.Core/Drivers/DriverStoreScanner.cs`; DriverStoreExplorer; Microsoft PnPUtil and DISM driver-export documentation.
  Touches: driver scanner/removal service, backup and operation manifests, driver WPF/CLI, tests
  Acceptance: Each selected driver is exported before deletion, the exported files and INF identity are hashed into the operation ledger, export failure blocks removal, protected/excluded packages remain pinned, and the UI/CLI exposes a tested reinstall/rollback command.
  Complexity: M

- [ ] P1: Make cleaner-definition updates diffable and rollback-safe
  Why: Elevated user-writable winapp2/JSON rules can regress into deleting configuration or package-manager state, as demonstrated by the cited winapp2 corrections.
  Evidence: `src/DeepPurge.Core/Cleaning/Winapp2Updater.cs`; `src/DeepPurge.Core/Cleaning/Winapp2Parser.cs`; `src/DeepPurge.Core/Cleaning/CleanerDefinition.cs`; Winapp2 PRs 1004 and 945; Kudu data-rule design.
  Touches: cleaner schemas/loaders/updater, `DataPaths.Cleaners`, validation CLI, cleaner preview WPF, regression fixtures
  Acceptance: Every rule set records schema, origin, version, SHA-256, and trust state; updates show expanded-target diffs, quarantine invalid/unsafe rules, preserve a last-known-good version, and pass fixtures proving protected app settings and the winget pin database survive.
  Complexity: M

- [ ] P1: Propagate typed partial-scan and degraded-source results
  Why: Swallowed enumeration/process errors currently look identical to zero findings and make the GUI, CLI JSON, logs, and support data overstate confidence.
  Evidence: scheduled-task, firewall, PATH, autorun, context-menu, health, package-enrichment, and initial-scan code paths; UniGetUI source diagnostics and Mole JSON/result patterns.
  Touches: shared scan contracts, affected scanners, `MainViewModel`, CLI JSON/text, activity log, doctor/support bundle, tests
  Acceptance: Each multi-source scan returns items plus failed sources, warnings, duration, cancellation, and degraded status; one source failure does not discard successful peers; all user and diagnostic surfaces distinguish clean, partial, failed, timed-out, and cancelled states.
  Complexity: M

- [ ] P1: Pin dependency/toolchain inputs and close the SQLite maintenance gap
  Why: The build permits unlocked restore and mutable SDK bootstrap, source mapping is incomplete, and the elevated process retains an older SQLite engine despite the cited SQLite 3.53.4 and .NET 10.0.10 maintenance/security releases.
  Evidence: `Build.ps1`; `NuGet.Config`; project and lock manifests; SQLite CVE/release pages; SQLitePCLRaw 3.0.5; .NET 10.0.10 release notes; NuGet locked-restore/source-mapping documentation.
  Touches: project package references, all `packages.lock.json`, `NuGet.Config`, `Build.ps1`, SDK bootstrap/version files, release validation tests/docs
  Acceptance: Microsoft.Data.Sqlite/.NET libraries resolve to 10.0.10 and SQLitePCLRaw to a 3.53.4-backed release; all packages map to explicit trusted sources; restore runs locked by default and fails on drift; SDK/bootstrap content is version/hash pinned; the default release path runs tests, dependency audit, and validation offline from the lock/cache.
  Complexity: M

### P2

- [ ] P2: Enforce a capability-to-surface and documentation contract
  Why: Health Dashboard/System Slimming are advertised but unreachable, `ExpertMode` governs no behavior, some enrichment changes do not notify WPF, and architecture/status notes have drifted from implementation.
  Evidence: `src/DeepPurge.App/ViewModels/MainViewModel.Extensions.cs`; `src/DeepPurge.Core/Diagnostics/HealthScorer.cs`; `src/DeepPurge.Core/Cleaning/SystemSlimmer.cs`; `src/DeepPurge.Core/App/AppSettings.cs`; `src/DeepPurge.App/Views/MainWindow.xaml`; `src/DeepPurge.Cli/Program.cs`; `README.md`.
  Touches: capability registry, WPF/CLI bindings, observable program models, README/architecture/status docs, contract tests
  Acceptance: A test-generated matrix maps every advertised capability and setting to a reachable GUI/CLI surface or an explicit unsupported state; Health/System Slimming are wired safely or removed from claims; relevant model changes notify the UI; release validation fails on stale command, version, test-count, privilege, or capability documentation.
  Complexity: M
```

</details>
