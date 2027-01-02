using System.Text;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Models;

namespace DeepPurge.Core.Packages;

public sealed record WingetEntry(string Id, string Name, string Version, string? Available, string Source);
public sealed record ScoopEntry(string Name, string Version, string Bucket);
public sealed record ChocolateyEntry(string Name, string Version);
public sealed record PackageSourceHealth(
    string Source,
    SelfTestStatus Status,
    string Detail,
    string Version,
    string Root,
    int PackageCount,
    string LastScannerStatus,
    string? Hint = null);

/// <summary>
/// Secondary source adapter — borrowed conceptually from BCUninstaller.
/// Enriches the existing <see cref="InstalledProgram"/> list with metadata
/// from modern Windows package managers (winget, scoop, Chocolatey) so the user can see
/// "installed via winget, upgrade available: 1.2.3".
///
/// Never adds synthetic entries for duplicates that already live in the
/// registry — matches by normalized DisplayName and updates in place.
/// </summary>
public static class PackageManagerScanner
{
    private const int ProcessTimeoutMs = 20_000;
    private static IReadOnlyList<PackageSourceHealth> _lastSourceHealth = Array.Empty<PackageSourceHealth>();

    public static IReadOnlyList<PackageSourceHealth> LastSourceHealth => _lastSourceHealth;

    public static async Task EnrichAsync(
        IList<InstalledProgram> programs,
        CancellationToken ct = default)
        => await EnrichDetailedAsync(programs, ct).ConfigureAwait(false);

    public static async Task<ScanResult<InstalledProgram>> EnrichDetailedAsync(
        IList<InstalledProgram> programs,
        CancellationToken ct = default)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var failures = new List<ScanIssue>();
        var warnings = new List<string>();

        var wingetTask = Task.Run(() => RunSourceQuery("winget", () => QueryWinget(ct), () => new List<WingetEntry>(), ct), CancellationToken.None);
        var scoopTask  = Task.Run(() => RunSourceQuery("scoop", () => QueryScoop(ct), () => new List<ScoopEntry>(), ct), CancellationToken.None);
        var chocoTask  = Task.Run(() => RunSourceQuery("chocolatey", () => QueryChocolatey(ct), () => new List<ChocolateyEntry>(), ct), CancellationToken.None);
        var portableTask = Task.Run(() => RunSourceQuery("portable-apps", () =>
        {
            var known = new HashSet<string>(
                programs.Select(p => p.DisplayName),
                StringComparer.OrdinalIgnoreCase);
            return PortableAppScanner.Scan(known);
        }, () => new List<PortableApp>(), ct), CancellationToken.None);
        var gamesTask = Task.Run(() => RunSourceQuery("game-platforms", () => GamePlatformScanner.ScanAll(), () => new List<GameEntry>(), ct), CancellationToken.None);

        await Task.WhenAll(wingetTask, scoopTask, chocoTask, portableTask, gamesTask).ConfigureAwait(false);

        var wingetResult = wingetTask.Result;
        var scoopResult = scoopTask.Result;
        var chocoResult = chocoTask.Result;
        var portableResult = portableTask.Result;
        var gamesResult = gamesTask.Result;
        foreach (var queryFailure in new[] { wingetResult.Failure, scoopResult.Failure, chocoResult.Failure, portableResult.Failure, gamesResult.Failure })
        {
            if (queryFailure != null) failures.Add(queryFailure);
        }

        var winget = wingetResult.Value;
        var scoop = scoopResult.Value;
        var choco = chocoResult.Value;
        var portables = portableResult.Value;
        var games = gamesResult.Value;

        ClearNameMatches(programs);
        var lookup = BuildNameLookup(programs);

        foreach (var w in winget)
            MatchByName(lookup, "winget", w.Name, w.Id, w.Version, w.Available);

        foreach (var s in scoop)
        {
            var norm = Normalize(s.Name);
            if (norm.Length == 0 || lookup.ContainsKey(norm)) continue;

            var synthetic = new InstalledProgram
            {
                DisplayName = s.Name,
                DisplayVersion = s.Version,
                Publisher = $"scoop / {s.Bucket}",
                PackageManager = "scoop",
                PackageId = s.Name,
                Source = RegistrySource.HKCU_Uninstall,
            };
            programs.Add(synthetic);
            lookup[norm] = new List<InstalledProgram> { synthetic };
        }

        foreach (var c in choco)
        {
            var norm = Normalize(c.Name);
            if (norm.Length == 0) continue;

            if (MatchByName(lookup, "chocolatey", c.Name, c.Name, c.Version, available: null) != NameMatch.NoProgram)
                continue;

            var synthetic = new InstalledProgram
            {
                DisplayName = c.Name,
                DisplayVersion = c.Version,
                Publisher = "Chocolatey",
                PackageManager = "chocolatey",
                PackageId = c.Name,
                Source = RegistrySource.HKCU_Uninstall,
            };
            programs.Add(synthetic);
            lookup[norm] = new List<InstalledProgram> { synthetic };
        }

        if (!ct.IsCancellationRequested)
        {
            PortableAppScanner.InjectIntoPrograms(programs, portables);
            GamePlatformScanner.InjectIntoPrograms(programs, games);
        }

        foreach (var program in programs)
            RemovalCapabilityInspector.Populate(program);
        foreach (var program in programs)
            RemovalCapabilityInspector.ApplyInstallFolderGuard(program, programs);

        try
        {
            var sourceHealth = await Task.Run(() => GetSourceHealth(ct), CancellationToken.None)
                .ConfigureAwait(false);
            foreach (var source in sourceHealth.Where(source => source.Status != SelfTestStatus.Ok))
                warnings.Add($"{source.Source}: {source.Detail}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            warnings.Add("Package-source health checks were cancelled.");
        }
        catch (Exception ex)
        {
            failures.Add(new ScanIssue("package-source-health", ex.Message, ex.GetType().Name));
        }

        var result = ScanResult<InstalledProgram>.Create(
            "package-enrichment",
            programs.ToList(),
            failures,
            warnings,
            stopwatch.Elapsed,
            isCancelled: ct.IsCancellationRequested ||
                wingetResult.Cancelled || scoopResult.Cancelled || chocoResult.Cancelled ||
                portableResult.Cancelled || gamesResult.Cancelled);
        ScanDiagnosticsLedger.Record("package-enrichment", result);
        return result;
    }

    public static IReadOnlyList<PackageSourceHealth> GetSourceHealth(CancellationToken ct = default)
    {
        var results = new List<PackageSourceHealth>
        {
            CheckWingetHealth(ct),
            CheckScoopHealth(ct),
            CheckChocolateyHealth(ct),
        };
        _lastSourceHealth = results;
        return results;
    }

    // ═══════════════════════════════════════════════════════
    //  winget
    // ═══════════════════════════════════════════════════════

    /// <summary>winget added <c>--output-locale</c> in v1.30.320.</summary>
    internal static readonly Version OutputLocaleVersion = new(1, 30, 320);
    private static Version? _wingetVersion;

    /// <summary>
    /// Lists winget packages. The table's headers are what the parser keys
    /// on, so winget 1.30.320 and later are asked for en-US output; older
    /// builds print in the Windows display language. Every way the command
    /// can fail throws, so the scan reports "winget unavailable" instead of
    /// an empty inventory.
    /// </summary>
    public static List<WingetEntry> QueryWinget(CancellationToken ct = default)
    {
        var version = _wingetVersion ??= ParseWingetVersion(
            RunPackageManagerDetailed("winget", new[] { "--version" }, ct, timeoutMs: 5_000).Output);
        var result = RunPackageManagerDetailed("winget", WingetListArguments(version), ct, ProcessTimeoutMs);
        ct.ThrowIfCancellationRequested();
        return InterpretWingetList(result);
    }

    internal static IReadOnlyList<string> WingetListArguments(Version? wingetVersion)
    {
        var args = new List<string> { "list", "--disable-interactivity", "--accept-source-agreements" };
        if (wingetVersion is not null && wingetVersion >= OutputLocaleVersion)
            args.AddRange(new[] { "--output-locale", "en-US" });
        return args;
    }

    /// <summary>"v1.30.320" (winget --version) as a Version; null when unreadable.</summary>
    internal static Version? ParseWingetVersion(string? output)
    {
        var text = FirstLine(output ?? "").Trim().TrimStart('v', 'V');
        var dash = text.IndexOf('-');
        if (dash > 0) text = text[..dash];
        return Version.TryParse(text, out var version) ? version : null;
    }

    internal static List<WingetEntry> InterpretWingetList(ProcessProbeResult result)
    {
        if (!result.Started)
            throw new InvalidOperationException($"winget didn't start: {result.Error}");
        if (result.TimedOut)
            throw new TimeoutException("winget unavailable: the package list timed out. Try again.");
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"winget unavailable (exit 0x{unchecked((uint)result.ExitCode):X8}). Try again. {FirstLine(result.OutputAndError)}".TrimEnd());
        if (string.IsNullOrWhiteSpace(result.Output))
            throw new InvalidOperationException("winget unavailable: it printed no package list. Try again.");
        if (result.Output.TrimEnd().EndsWith("[stdout truncated]", StringComparison.Ordinal))
            throw new InvalidOperationException("winget's package list was longer than DeepPurge reads, so none of it was used.");        if (!TryParseWingetTable(result.Output, out var entries))
            throw new InvalidOperationException(
                "winget output not parseable: its table headers aren't in English. Update App Installer to winget 1.30.320 or later.");
        return entries;
    }

    /// <summary>
    /// Parses winget's tabular <c>list</c> output by column width. Header row
    /// defines column starts; we slice each data row at those positions.
    ///
    /// Winget's <c>list</c> has no JSON output in any stable release, so we
    /// cope with the fixed-width table. Anchor columns: Name, Id, Version,
    /// Available, Source.
    /// </summary>
    internal static List<WingetEntry> ParseWingetTable(string output)
        => TryParseWingetTable(output, out var entries) ? entries : new List<WingetEntry>();

    /// <summary>False when no English header row was found.</summary>
    internal static bool TryParseWingetTable(string output, out List<WingetEntry> entries)
    {
        entries = new List<WingetEntry>();
        var lines = output.Split('\n', StringSplitOptions.None);

        int headerIndex = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            // winget's progress spinner shares the first line, ending in a CR.
            var trimmed = lines[i][(lines[i].TrimEnd('\r').LastIndexOf('\r') + 1)..].TrimStart();
            if (trimmed.StartsWith("Name", StringComparison.Ordinal) &&
                trimmed.Contains(" Id", StringComparison.Ordinal) &&
                trimmed.Contains(" Version", StringComparison.Ordinal))
            {
                headerIndex = i;
                lines[i] = trimmed;
                break;
            }
        }
        if (headerIndex < 0) return false;
        if (headerIndex + 2 >= lines.Length) return true;

        var header = lines[headerIndex];
        int idxId = header.IndexOf(" Id", StringComparison.Ordinal);
        int idxVersion = header.IndexOf(" Version", StringComparison.Ordinal);
        int idxAvailable = header.IndexOf(" Available", StringComparison.Ordinal);
        int idxSource = header.IndexOf(" Source", StringComparison.Ordinal);
        if (idxId < 0 || idxVersion < 0) return false;

        // +1 so we skip the leading space we matched on.
        idxId++;
        idxVersion++;
        if (idxAvailable >= 0) idxAvailable++;
        if (idxSource >= 0) idxSource++;

        // Separator line is next — skip it plus any leading blanks.
        for (int i = headerIndex + 2; i < lines.Length; i++)
        {
            var raw = lines[i].TrimEnd('\r');
            if (raw.Length < idxVersion) continue;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (raw.StartsWith("-", StringComparison.Ordinal)) continue;

            string name = Slice(raw, 0, idxId).Trim();
            string id = Slice(raw, idxId, idxVersion).Trim();
            string version = idxAvailable >= 0
                ? Slice(raw, idxVersion, idxAvailable).Trim()
                : Slice(raw, idxVersion, raw.Length).Trim();
            string available = idxAvailable >= 0 && idxSource > idxAvailable
                ? Slice(raw, idxAvailable, idxSource).Trim()
                : "";
            string source = idxSource >= 0
                ? Slice(raw, idxSource, raw.Length).Trim()
                : "";

            if (name.Length == 0 || id.Length == 0) continue;
            if (name.StartsWith("The ", StringComparison.OrdinalIgnoreCase) &&
                name.Contains("upgrade", StringComparison.OrdinalIgnoreCase))
                continue; // Skip winget's footer messaging.

            entries.Add(new WingetEntry(id, name, version, available, source));
        }
        return true;
    }

    // ═══════════════════════════════════════════════════════
    //  scoop
    // ═══════════════════════════════════════════════════════

    public static List<ScoopEntry> QueryScoop(CancellationToken ct = default)
    {
        var result = new List<ScoopEntry>();

        // Scoop apps live in a well-known folder regardless of whether the
        // CLI is on PATH. Prefer the filesystem — it's faster, doesn't spawn
        // a process, and works even when the scoop shim is broken.
        var scoopRoot = Path.Combine(
            UserIdentity.RealProfilePath,
            "scoop", "apps");

        if (!Directory.Exists(scoopRoot)) return result;

        try
        {
            foreach (var appDir in Directory.EnumerateDirectories(scoopRoot))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(appDir);
                if (string.IsNullOrEmpty(name) || name.Equals("scoop", StringComparison.OrdinalIgnoreCase))
                    continue;

                // Active version lives under <appDir>\current, which is a junction
                // to the actual version folder; read current\install.json for accuracy.
                var installJson = Path.Combine(appDir, "current", "install.json");
                var manifestJson = Path.Combine(appDir, "current", "manifest.json");
                string version = "";
                string bucket = "";

                if (File.Exists(installJson))
                {
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(installJson));
                        if (doc.RootElement.TryGetProperty("bucket", out var b))
                            bucket = b.GetString() ?? "";
                    }
                    catch (Exception ex) { Log.Warn($"Scoop install.json parse failed for '{name}': {ex.Message}"); }
                }

                if (File.Exists(manifestJson))
                {
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestJson));
                        if (doc.RootElement.TryGetProperty("version", out var v))
                            version = v.GetString() ?? "";
                    }
                    catch (Exception ex) { Log.Warn($"Scoop manifest.json parse failed for '{name}': {ex.Message}"); }
                }

                result.Add(new ScoopEntry(name, version, string.IsNullOrEmpty(bucket) ? "main" : bucket));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Warn($"Scoop directory enumeration failed: {ex.Message}"); }

        return result;
    }

    // ═══════════════════════════════════════════════════════
    //  chocolatey
    // ═══════════════════════════════════════════════════════

    public static List<ChocolateyEntry> QueryChocolatey(CancellationToken ct = default)
    {
        try
        {
            var version = RunPackageManagerDetailed("chocolatey", new[] { "--version" }, ct, timeoutMs: 5_000);
            var output = RunPackageManager("chocolatey", ChocolateyListArguments(version.Output), ct);
            if (!string.IsNullOrWhiteSpace(output))
                return ParseChocolateyLimitOutput(output);
        }
        catch (Exception ex) { Log.Warn($"Chocolatey query failed: {ex.Message}"); }
        return new();
    }

    /// <summary>
    /// Chocolatey 2.x lists only local packages and dropped <c>--local-only</c>
    /// (ignored with a warning today, an error in a later release). 1.x still
    /// needs it, or <c>choco list</c> searches the remote feed, so an unreadable
    /// version keeps it too.
    /// </summary>
    internal static string[] ChocolateyListArguments(string? versionOutput)
    {
        var match = Regex.Match(versionOutput ?? "", @"^\s*(\d+)\.\d+", RegexOptions.Multiline);
        var major = match.Success && int.TryParse(match.Groups[1].Value, out var parsed) ? parsed : 0;
        return major >= 2
            ? new[] { "list", "--limit-output", "--no-color" }
            : new[] { "list", "--local-only", "--limit-output", "--no-color" };
    }

    internal static List<ChocolateyEntry> ParseChocolateyLimitOutput(string output)
    {
        var entries = new List<ChocolateyEntry>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("Chocolatey v", StringComparison.OrdinalIgnoreCase))
                continue;

            var parts = line.Split('|', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2) continue;
            if (string.IsNullOrWhiteSpace(parts[0])) continue;
            entries.Add(new ChocolateyEntry(parts[0], parts[1]));
        }
        return entries;
    }

    // ═══════════════════════════════════════════════════════
    //  helpers
    // ═══════════════════════════════════════════════════════

    // ═══════════════════════════════════════════════════════
    //  source health
    // ═══════════════════════════════════════════════════════

    private static PackageSourceHealth CheckWingetHealth(CancellationToken ct)
    {
        var location = PackageManagerExecutableResolver.Resolve("winget");
        if (!location.Exists)
            return new(
                "winget",
                SelfTestStatus.Warn,
                "Not found at the original user's App Execution Alias",
                "",
                location.ExecutablePath,
                0,
                "resolved alias missing",
                "Install Microsoft App Installer for the desktop user, then verify its winget App Execution Alias is enabled.");

        var version = RunPackageManagerDetailed("winget", new[] { "--version" }, ct, timeoutMs: 5_000);
        if (!version.Started || version.ExitCode != 0)
            return new("winget", SelfTestStatus.Warn, "Not found at the original user's App Execution Alias", "", location.ExecutablePath, 0, version.Error,
                "Install Microsoft App Installer for the desktop user, then verify its winget App Execution Alias is enabled.");

        var versionText = FirstLine(version.OutputAndError);
        var listArgs = WingetListArguments(ParseWingetVersion(version.Output));
        var table = RunPackageManagerDetailed("winget", listArgs, ct, timeoutMs: 10_000);
        try
        {
            var entries = InterpretWingetList(table);
            return new("winget", SelfTestStatus.Ok, $"{Plural.Of(entries.Count, "package")} via table list; {location.ExecutionContext}", versionText, location.ExecutablePath, entries.Count, "table list parsed");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            return new("winget", SelfTestStatus.Warn, $"Installed, but the package list failed: {ex.Message}; {location.ExecutionContext}", versionText, location.ExecutablePath, 0, Shorten(table.OutputAndError),
                $"Run `winget source update`, then retry `winget {string.Join(' ', listArgs)}`.");
        }
    }

    private static PackageSourceHealth CheckScoopHealth(CancellationToken ct)
    {
        var location = PackageManagerExecutableResolver.Resolve("scoop");
        var root = Path.Combine(
            UserIdentity.RealProfilePath,
            "scoop", "apps");
        var version = location.Exists
            ? RunPackageManagerDetailed("scoop", new[] { "--version" }, ct, timeoutMs: 5_000)
            : new ProcessProbeResult(
                Started: false,
                ExitCode: -1,
                Output: "",
                Error: "Scoop command script not found.",
                TimedOut: false);
        var versionText = location.Exists && version.ExitCode == 0
            ? FirstLine(version.OutputAndError)
            : "";
        var health = InspectScoopRoot(root, versionText);
        return health with
        {
            Detail = $"{health.Detail}; command {location.ExecutablePath}; {location.ExecutionContext}",
        };
    }

    public static PackageSourceHealth InspectScoopRoot(string scoopAppsRoot, string version = "")
    {
        if (!Directory.Exists(scoopAppsRoot))
            return new("scoop", SelfTestStatus.Warn, "Scoop apps root not found", version, scoopAppsRoot, 0, "root missing",
                "Install Scoop or verify %USERPROFILE%\\scoop\\apps exists.");

        try
        {
            var count = Directory.EnumerateDirectories(scoopAppsRoot)
                .Select(Path.GetFileName)
                .Count(name => !string.IsNullOrWhiteSpace(name) &&
                               !name.Equals("scoop", StringComparison.OrdinalIgnoreCase));

            return new("scoop", SelfTestStatus.Ok, $"{Plural.Of(count, "app folder")} in Scoop root", version, scoopAppsRoot, count, "root enumerated");
        }
        catch (Exception ex)
        {
            return new("scoop", SelfTestStatus.Warn, $"Scoop root unavailable: {ex.Message}", version, scoopAppsRoot, 0, ex.Message,
                "Check Scoop directory permissions and rerun under the affected Windows user.");
        }
    }

    private static PackageSourceHealth CheckChocolateyHealth(CancellationToken ct)
    {
        var location = PackageManagerExecutableResolver.Resolve("chocolatey");
        if (!location.Exists)
            return new(
                "chocolatey",
                SelfTestStatus.Warn,
                "Not found in a known Chocolatey installation root",
                "",
                location.ExecutablePath,
                0,
                "resolved executable missing",
                "Install Chocolatey for the desktop user or set ChocolateyInstall to its absolute installation root.");

        var version = RunPackageManagerDetailed("chocolatey", new[] { "--version" }, ct, timeoutMs: 5_000);
        if (!version.Started || version.ExitCode != 0)
            return new("chocolatey", SelfTestStatus.Warn, "Not found in a known Chocolatey installation root", "", location.ExecutablePath, 0, version.Error,
                "Install Chocolatey for the desktop user or set ChocolateyInstall to its absolute installation root.");

        var listArguments = ChocolateyListArguments(version.Output);
        var output = RunPackageManagerDetailed("chocolatey", listArguments, ct, timeoutMs: 10_000);
        if (output.ExitCode == 0 && !string.IsNullOrWhiteSpace(output.Output))
        {
            var entries = ParseChocolateyLimitOutput(output.Output);
            return new("chocolatey", SelfTestStatus.Ok, $"{Plural.Of(entries.Count, "package")} via choco list; {location.ExecutionContext}", FirstLine(version.OutputAndError), location.ExecutablePath, entries.Count, "limit-output parsed");
        }

        return new("chocolatey", SelfTestStatus.Warn, $"Installed, but local package list failed; {location.ExecutionContext}", FirstLine(version.OutputAndError), location.ExecutablePath, 0, Shorten(output.OutputAndError),
            $"Run `choco {string.Join(' ', listArguments)}` as the affected desktop user and inspect the error.");
    }

    internal enum NameMatch { NoProgram, Matched, Ambiguous, Unverified, OwnIdentity }

    /// <summary>
    /// Every program under its normalized name. A name two rows share keeps
    /// both rows, so a package record can see it isn't unique.
    /// </summary>
    internal static Dictionary<string, List<InstalledProgram>> BuildNameLookup(IEnumerable<InstalledProgram> programs)
    {
        var dict = new Dictionary<string, List<InstalledProgram>>(StringComparer.Ordinal);
        foreach (var p in programs)
        {
            var key = Normalize(p.DisplayName);
            if (key.Length == 0) continue;
            if (!dict.TryGetValue(key, out var list)) dict[key] = list = new List<InstalledProgram>();
            list.Add(p);
        }
        return dict;
    }

    /// <summary>
    /// Drops identities an earlier enrichment gave by name, so a package ID
    /// only ever comes from the scan that just ran.
    /// </summary>
    internal static void ClearNameMatches(IEnumerable<InstalledProgram> programs)
    {
        foreach (var p in programs)
        {
            p.PackageMatchNote = "";
            if (!p.PackageMatchedByName) continue;
            p.PackageManager = "";
            p.PackageId = "";
            p.UpgradeAvailable = "";
            p.PackageMatchedByName = false;
        }
    }

    /// <summary>
    /// Gives a package manager's record to the one registry program it
    /// describes. The record is used only when its name belongs to exactly
    /// one program and its version (or, for winget, the publisher in its ID)
    /// agrees with that program; otherwise the program keeps its own
    /// uninstaller and gets a note saying why.
    /// </summary>
    internal static NameMatch MatchByName(
        Dictionary<string, List<InstalledProgram>> lookup,
        string manager,
        string packageName,
        string packageId,
        string packageVersion,
        string? available)
    {
        var key = Normalize(packageName);
        if (key.Length == 0 || !lookup.TryGetValue(key, out var candidates) || candidates.Count == 0)
            return NameMatch.NoProgram;

        var label = manager == "chocolatey" ? "Chocolatey" : manager;
        if (candidates.Count > 1)
        {
            var note = $"{label} lists \"{packageName}\" ({packageId}), but {candidates.Count} installed programs share that name, " +
                "so DeepPurge won't use that package to uninstall any of them.";
            foreach (var candidate in candidates) AddMatchNote(candidate, note);
            return NameMatch.Ambiguous;
        }

        var program = candidates[0];
        if (program.PackageManager.Length > 0 && !program.PackageMatchedByName)
            return NameMatch.OwnIdentity;

        if (program.PackageMatchedByName)
        {
            if (program.PackageManager == manager &&
                string.Equals(program.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                return NameMatch.Matched;

            var note = $"{label} lists \"{packageName}\" ({packageId}) and {program.PackageManager} lists {program.PackageId}, " +
                "so DeepPurge won't use either package to uninstall it.";
            program.PackageManager = "";
            program.PackageId = "";
            program.UpgradeAvailable = "";
            program.PackageMatchedByName = false;
            AddMatchNote(program, note);
            return NameMatch.Ambiguous;
        }

        if (!VersionsAgree(packageVersion, program.DisplayVersion) &&
            !(manager == "winget" && PublisherAgrees(packageId, program.Publisher)))
        {
            var reported = program.DisplayVersion.Length > 0 ? $"version {program.DisplayVersion}" : "no version";
            var listed = packageVersion.Length > 0 ? $"version {packageVersion}" : "no version";
            AddMatchNote(program,
                $"{label} lists \"{packageName}\" ({packageId}) at {listed}, but this program reports {reported}, " +
                "so DeepPurge won't use that package to uninstall it.");
            return NameMatch.Unverified;
        }

        program.PackageManager = manager;
        program.PackageId = packageId;
        program.PackageMatchedByName = true;
        if (!string.IsNullOrEmpty(available) && !available.Equals(packageVersion, StringComparison.OrdinalIgnoreCase))
            program.UpgradeAvailable = available;
        return NameMatch.Matched;
    }

    private static void AddMatchNote(InstalledProgram program, string note)
    {
        if (program.PackageMatchNote.Contains(note, StringComparison.Ordinal)) return;
        program.PackageMatchNote = program.PackageMatchNote.Length == 0 ? note : program.PackageMatchNote + " " + note;
    }

    internal static bool VersionsAgree(string? packageVersion, string? programVersion)
    {
        var a = CanonicalVersion(packageVersion);
        return a.Length > 0 && a == CanonicalVersion(programVersion);
    }

    /// <summary>
    /// Lowercase, no leading "v", no leading zeros in numeric parts and no
    /// trailing ".0" parts. Empty when the version can't be compared: winget's
    /// "&lt; 1.2" and "&gt; 1.2" ranges, "Unknown", or a truncated column.
    /// </summary>
    private static string CanonicalVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "";
        var s = version.Trim().ToLowerInvariant();
        if (s[0] == '<' || s[0] == '>' || s == "unknown" || s.Contains((char)0x2026)) return "";
        if (s.Length > 1 && s[0] == 'v' && char.IsDigit(s[1])) s = s[1..];
        var parts = s.Split('.').Select(part =>
        {
            if (part.Length == 0 || !part.All(char.IsDigit)) return part;
            var trimmed = part.TrimStart('0');
            return trimmed.Length == 0 ? "0" : trimmed;
        }).ToList();
        while (parts.Count > 1 && parts[^1] == "0") parts.RemoveAt(parts.Count - 1);
        return string.Join('.', parts);
    }

    /// <summary>
    /// True when a winget ID's publisher part ("Mozilla" in Mozilla.Firefox)
    /// starts the program's registered publisher name.
    /// </summary>
    private static bool PublisherAgrees(string packageId, string? publisher)
    {
        var dot = packageId.IndexOf('.');
        if (dot < 3 || packageId.Contains('\\')) return false;
        var idPublisher = Normalize(packageId[..dot]);
        var registered = Normalize(publisher ?? "");
        return idPublisher.Length >= 3 && registered.StartsWith(idPublisher, StringComparison.Ordinal);
    }

    private static string Normalize(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string Slice(string s, int start, int end)
    {
        if (start < 0) start = 0;
        if (end > s.Length) end = s.Length;
        if (end <= start) return "";
        return s[start..end];
    }

    private sealed record SourceQuery<T>(T Value, ScanIssue? Failure, bool Cancelled);

    private static SourceQuery<T> RunSourceQuery<T>(
        string source,
        Func<T> query,
        Func<T> empty,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return new SourceQuery<T>(query(), null, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SourceQuery<T>(
                empty(),
                new ScanIssue(source, "The package source scan was cancelled."),
                true);
        }
        catch (Exception ex)
        {
            return new SourceQuery<T>(
                empty(),
                new ScanIssue(source, ex.Message, ex.GetType().Name),
                false);
        }
    }

    internal sealed record ProcessProbeResult(
        bool Started,
        int ExitCode,
        string Output,
        string Error,
        bool TimedOut)
    {
        public string OutputAndError => string.Join(
            Environment.NewLine,
            new[] { Output, Error }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
    }

    private static string FirstLine(string value)
        => value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";

    private static string Shorten(string value, int max = 180)
    {
        value = (value ?? "").ReplaceLineEndings(" ").Trim();
        return value.Length <= max ? value : value[..max] + "...";
    }

    private static ProcessProbeResult RunPackageManagerDetailed(
        string packageManager,
        IReadOnlyList<string> args,
        CancellationToken ct,
        int timeoutMs)
    {
        var command = PackageManagerExecutableResolver.CreateCommand(
            packageManager,
            args,
            TimeSpan.FromMilliseconds(timeoutMs));
        var result = ExternalProcessRunner.Run(command, ct: ct);

        return new(
            result.Started,
            result.ExitCode,
            result.Output,
            result.StartError ?? result.Error,
            result.TimedOut);
    }

    private static string RunPackageManager(
        string packageManager,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var command = PackageManagerExecutableResolver.CreateCommand(
            packageManager,
            args,
            TimeSpan.FromMilliseconds(ProcessTimeoutMs));
        var result = ExternalProcessRunner.Run(command, ct: ct);
        ct.ThrowIfCancellationRequested();
        if (result.TimedOut)
            Log.Warn($"{packageManager} timed out after {ProcessTimeoutMs} ms");
        if (!result.Started && result.StartError is not null)
            Log.Warn($"{packageManager} failed to start: {result.StartError}");
        return result.Output;
    }
}
