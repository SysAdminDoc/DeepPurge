<p align="center">
  <img src="docs/assets/brand/deeppurge-mark-256.png" width="124" alt="DeepPurge shield and recovery mark">
</p>

# DeepPurge v0.9.4

![Version](https://img.shields.io/badge/version-v0.9.4-19cbea) ![License](https://img.shields.io/badge/license-MIT-45dfa2) ![Platform](https://img.shields.io/badge/platform-Windows%2011%20%7C%2010%20LTSC-0b1739) ![Architecture](https://img.shields.io/badge/architecture-x64-6ea8fe) ![Interface](https://img.shields.io/badge/interfaces-GUI%20%7C%20CLI-8b5cf6)

<p align="center">
  <a href="https://ko-fi.com/X8K126YVER">
    <img height="42" src="https://storage.ko-fi.com/cdn/kofi2.png?v=3" alt="Buy me a coffee on Ko-fi" />
  </a>
</p>

<p align="center">
  <sub><em>If DeepPurge helps you clean up Windows with confidence, a coffee helps me keep its safety checks current.</em></sub>
</p>

**See what stays. Control what goes.**

DeepPurge is a safety-first Windows uninstaller and cleanup toolkit. It inventories software, traces leftovers, scores system hygiene, and records recovery evidence before guarded changes. Everything runs locally.

[Download DeepPurge (zip)](https://github.com/SysAdminDoc/DeepPurge/releases/download/v0.9.4/DeepPurge-v0.9.4-win-x64.zip) · [View the latest release](https://github.com/SysAdminDoc/DeepPurge/releases/latest)

![DeepPurge product overview](docs/assets/deeppurge-hero.png)

## Know what you're removing

DeepPurge brings installed programs, package sources, signatures, removal capability, and risk signals into one review surface. Unsupported actions stay disabled. Native uninstall commands are checked again immediately before execution.

![Installed Programs inventory showing source, capability, risk, and trust](docs/assets/screenshots/deeppurge-programs.png)

## Cleanup you can inspect first

The Junk Cleaner groups real files by category and size. Preview mode lets you see the result before deletion, while age limits and protected-path checks prevent careless cleanup.

![Junk Cleaner showing categories, item counts, and recoverable space](docs/assets/screenshots/deeppurge-junk.png)

## Recovery evidence stays visible

The Deletion Recovery workspace records what happened, how an item was removed, and which rollback path is still available. Dry-run restore checks show the result before DeepPurge applies anything.

![Deletion Recovery showing a sample cleanup run: recycled and permanently deleted records with their times, sizes and paths](docs/assets/screenshots/deeppurge-deletionrecovery.png)

## Why DeepPurge

| | What it changes |
|---|---|
| **Removal you can audit** | See the exact source, command, publisher, signature, and risk before an uninstall starts. |
| **Recovery is designed in** | Ordinary files use the Recycle Bin where supported. Registry and administrative changes carry bounded rollback evidence when recovery is available. |
| **Local by design** | No account, telemetry service, or cloud upload is required. Portable mode can keep settings, logs, and backups beside the executable. |
| **GUI and CLI parity** | Use the WPF app for review or the `asInvoker` CLI for scripts, Task Scheduler, Intune, and SCCM. |

## Safety is the product

- Preview and dry-run routes report intended changes without deleting anything.
- Protected Windows paths, registry roots, services, and Microsoft task namespaces fail closed.
- File identity, hashes, signatures, ownership evidence, and operation records are checked where the workflow supports them.
- Recovery is described honestly. Secure deletion and some system operations can't be undone.

The GUI uses a `requireAdministrator` manifest because it presents system-wide inspection and maintenance in one process. `DeepPurgeCli.exe` uses an `asInvoker` manifest so read-only commands work in a normal shell. Elevate the CLI only for an operation that needs it.

## Download and verify

DeepPurge runs on 64-bit Windows 11, and on the Windows 10 LTSC and IoT editions that .NET 10 supports (21H2, 1809 and 1607). Other Windows 10 editions, 22H2 Home and Pro included, may work but aren't supported. There's no ARM64 build.

It's portable. Download the zip and unzip everything in it into one folder:

| File | Purpose |
|---|---|
| [`DeepPurge-v0.9.4-win-x64.zip`](https://github.com/SysAdminDoc/DeepPurge/releases/download/v0.9.4/DeepPurge-v0.9.4-win-x64.zip) | `DeepPurge.exe` (the WPF desktop app, run it as administrator), `DeepPurgeCli.exe` (the scriptable command line, which runs as the current user by default), their native DLLs and the third-party notices. |
| [`SHA256SUMS.txt`](https://github.com/SysAdminDoc/DeepPurge/releases/download/v0.9.4/SHA256SUMS.txt) | Published SHA256 values for the zip and for every file inside it. |

Keep the DLLs next to the two exes. Each exe checks them against the hashes it was built with and won't start if one is missing or changed. The release files aren't code-signed yet, so Windows SmartScreen may warn the first time you run them. Check the hashes below before you click through.

DeepPurge is only published on this repository's [GitHub Releases](https://github.com/SysAdminDoc/DeepPurge/releases) page. No other website or domain belongs to the project, so treat a copy from anywhere else as untrusted. Lookalike download sites for cleanup tools have been handing out malware.

To check a download, put it in the same folder as `SHA256SUMS.txt` and run this in PowerShell. It prints `True` when the file matches the published hash:

```powershell
$file = 'DeepPurge-v0.9.4-win-x64.zip'
$expected = (Select-String -Path .\SHA256SUMS.txt -SimpleMatch "  $file").Line.Split(' ')[0]
(Get-FileHash ".\$file" -Algorithm SHA256).Hash -eq $expected
```

After unzipping, set `$file` to `DeepPurge.exe`, `DeepPurgeCli.exe` or any DLL to check that file too.

To keep all state beside the binaries, create an empty `DeepPurge.portable` file in the same folder before launch.

## Start with the CLI

Read-only commands work from a normal terminal:

```powershell
DeepPurgeCli.exe list
DeepPurgeCli.exe health --json
DeepPurgeCli.exe clean junk evidence --dry-run
DeepPurgeCli.exe drivers --old
DeepPurgeCli.exe startup-impact
DeepPurgeCli.exe orphans --remnants
DeepPurgeCli.exe doctor
DeepPurgeCli.exe check-update
```

Guarded mutation examples:

```powershell
DeepPurgeCli.exe uninstall "Some App" --dry-run
DeepPurgeCli.exe duplicates C:\Users\you --delete --reference-folder C:\Users\you\Documents\Keep --dry-run
DeepPurgeCli.exe drivers --remove oem42.inf --dry-run
DeepPurgeCli.exe slim --dry-run
```

Run `DeepPurgeCli.exe help` for the full command surface and exit-code contract.

## What it covers

The interface is organized around the work you are trying to do:

| Workspace | Highlights |
|---|---|
| Software | Installed programs, Bulk Uninstall, Forced Uninstall, Windows Apps, Leftover Scanner, package sources, trust facts, and Export. |
| Cleanup | Junk Cleaner, Evidence Remover, Empty Folders, Disk Analyzer, orphaned MSI/MSP cleanup, and Skipped-item details. |
| System | Autorun Manager, Browser Extensions, Services Manager, Scheduled Tasks, Context Menu Cleaner, and Registry Hunter. |
| Diagnostics | Health Dashboard, Startup Impact ratings, Digital signature badges, BAM remnant discovery, and OEM bloat scoring. |
| Repair | SFC / DISM / chkdsk, Font + Icon cache rebuild, Per-app repair, and Driver Store cleanup. |
| Advanced | Installation Monitor, System Slimming, Duplicate Finder, winapp2.ini integration, and Validated custom JSON cleaners. |

<details>
<summary><strong>Complete capability map</strong></summary>

### Removal and discovery

- **Installed Programs** scans machine and user uninstall records, including 32-bit and 64-bit entries.
- **Export** saves the program list as HTML, CSV, JSON or a CycloneDX 1.6 inventory that asset and vulnerability tools can read. `deeppurgecli export --format cyclonedx` prints the inventory, and `deeppurgecli export inventory.cdx.json` saves it. It lists each program's name, version, publisher and package ID, and leaves install paths and uninstall commands out.
- **Bulk Uninstall** applies reviewed native or package-manager routes in sequence.
- **winget integration** enriches installed rows and uses exact package identifiers. Scoop and Chocolatey sources are supported too.
- **Explicit removal capability and trust** distinguishes native uninstallers, package managers, portable folders, game launchers, and unsupported actions.
- **Recoverable portable removal** moves eligible portable folders through the guarded Recycle Bin path.
- **Forced Uninstall** finds remnants after a broken or incomplete removal.
- **Windows Apps** covers AppX and MSIX packages.
- **Leftover Scanner** offers Safe, Moderate, and Advanced evidence modes.
- **Portable app detection**, **Game platform detection**, **Game removal safety**, **Bundleware / sideload detection**, and **OEM bloat scoring** add context that the uninstall registry misses.

### Cleanup and system care

- **Junk Cleaner**, **Evidence Remover**, **Empty Folders**, and **Disk Analyzer** cover common storage and privacy work. Package caches you've moved to a Dev Drive with `npm_config_cache`, `PIP_CACHE_DIR`, `NUGET_HTTP_CACHE_PATH` or `NUGET_PLUGINS_CACHE_PATH` are found where they live. Outside your AppData folders they're report only.
- **Orphaned MSI/MSP cleanup** finds cached installer packages in `C:\Windows\Installer` that no product or patch uses. It reads the registrations two ways, from the registry and from Windows Installer itself, and only offers the packages when both reads finish and agree, no install is running and no restart is pending. You tick them yourself (the CLI and scheduled cleans leave them alone). They're moved to a backup folder in ProgramData, never deleted, and Deletion Recovery puts them back. The Junk Cleaner marks anything it can't delete (Windows.old, the Package Cache, the Delivery Optimization and font caches) as report only, and leaves it out of the space you can free.
- **Dry-run / Preview mode** is available across destructive pipelines.
- **Secure Delete** is an expert-only selected-file path. It doesn't claim to wipe volume free space.
- **Skipped-item details** explain missing, denied, protected, locked, failed, and too-recent results.
- **Autorun Manager**, **Startup Impact ratings**, **Digital signature badges**, and **Browser Extensions** surface startup and browser risk.
- **Driver Store cleanup** exports and hashes a rollback package before removal. Packages a connected device is using, and packages that hold a driver Windows loads at boot, stay protected. Removal never pulls a driver off a device unless you pass `--uninstall` for that one package, and if Windows won't say which devices use a package, nothing is removable.
- **Context Menu Cleaner**, **Shortcut repair**, **Services Manager**, and **Scheduled Tasks** find broken or orphaned system entries.
- **Registry Hunter** uses explicit key, name, value, depth, hit, and time limits.
- **BAM remnant discovery** finds evidence of executables that are no longer installed.

### Repair, monitoring, and definitions

- **SFC / DISM / chkdsk**, **Font + Icon cache rebuild**, and **Per-app repair** expose Windows repair routes with live output.
- **Before/after snapshot** records filesystem and registry state around an installer.
- **Replay uninstall** (Install Monitor) removes the files a traced install created. It only replays traces an elevated DeepPurge saved in its administrator-only ProgramData folder, and checks each file against what the trace recorded before removing it.
- **Diagnostic journal evidence** adds USN and optional Sysmon context for review. It is not treated as deletion authority.
- **winapp2.ini integration** downloads the file at the exact commit it checked (capped at 16 MB), records source, commit, hash and expanded targets, and keeps a last-known-good copy. Elevated runs only use a copy whose hash matches the record an elevated download left in ProgramData, so an edited file shows "modified locally" and gets replaced or refused.
- **Validated custom JSON cleaners** are schema checked and unsafe definitions are quarantined. Run as administrator, only the bundled set and files you've approved with `deeppurgecli cleaners approve <file>` run, and editing an approved file needs a new approval. Your own leftover signature files (`*.signatures.json` in the Cleaners folder) follow the same rule: they count only once approved.
- **Three-stage hash** groups duplicate candidates by size, head hash, and full hash.
- **Explicit keeper and identity revalidation** protects the chosen copy and aborts changed duplicate groups.

### Operations and recovery

- **Health Dashboard** reports category scores, source diagnostics, and trends.
- **System Slimming** is scan-only until you turn on Expert mode and tick a component. Only files older than 7 days are removed, and they go to the Recycle Bin. The Windows Installer patch cache is listed for information only.
- **Context menu** registration adds an optional `Uninstall with DeepPurge` shell action.
- **Expert / Safe mode** gates advanced operations and secure deletion.
- **Versioned settings import/export** moves exclusions, retention, cookie preservation, notes, and safety defaults with validation and backups.
- **System Restore Points**, **Deletion Recovery panel**, and **Registry Backups panel** show the recovery evidence available for each operation.
- **Scheduled cleaning** uses constrained Task Scheduler actions and a protected CLI copy.
- **Portable mode** redirects settings, logs, backups, and snapshots into `./Data/`.
- **Remove from this PC** (About page, or `deeppurgecli teardown`) takes off the scheduled jobs, the context menu entry and the ProgramData stores that deleting the download leaves behind. `--dry-run` lists them first. Backups for changes you can still undo stay unless you add `--include-rollback`.
- **Update checker** reads GitHub Releases without installing anything.
- **Tray icon** keeps schedule status and a background dry-run preview close at hand.

</details>

## Build and test

The repo pins the exact .NET SDK `10.0.302` in `global.json`. Roll-forward is disabled and package lockfiles are committed.

```powershell
./Build.ps1
```

Release builds run the whole test suite, locked restore, and the project-level NuGet dependency audit before publishing self-contained x64 executables to `build\`. They also create `build\SHA256SUMS.txt`.

Useful release checks:

```powershell
./Build.ps1 -AuditDependenciesOnly
./Build.ps1 -Sign
./Build.ps1 -ValidateReleaseOnly -ReleaseChecksumsPath build\SHA256SUMS.txt
```

`Build.ps1 -Sign` uses an Authenticode certificate supplied by path, environment variable, or Current User certificate-store thumbprint. It signs both exes and every DLL that ships unsigned (before the exes record their hashes), and the build stops if anything in the release is still unsigned. Unsigned local builds are allowed, but Windows SmartScreen may warn when they are shared.

The screenshot tool builds the real production WPF window and runs it on a private Windows desktop:

```powershell
dotnet build tools\DeepPurge.Capture\DeepPurge.Capture.csproj -c Release -r win-x64
.\tools\DeepPurge.Capture\bin\Release\net10.0-windows10.0.17763.0\win-x64\DeepPurge.Capture.exe
```

## Project notes

- [Architecture](ARCHITECTURE.md)
- [Contributing](CONTRIBUTING.md)
- [Security policy](SECURITY.md)
- [Changelog](CHANGELOG.md)

DeepPurge is released under the [MIT License](LICENSE). The .NET runtime, SQLite and the other packages it ships keep their own licenses, listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). The release zip carries a copy beside the exes.
