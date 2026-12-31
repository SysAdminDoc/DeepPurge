using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeepPurge.Core.Cleaning;

public sealed record Winapp2RemoteInfo(
    string CommitSha,
    DateTime CommitDateUtc,
    string SourceUrl,
    string CommitUrl)
{
    public string ShortCommit => CommitSha.Length <= 12 ? CommitSha : CommitSha[..12];
}

public sealed record Winapp2Metadata(
    string SourceUrl,
    string CommitSha,
    DateTime CommitDateUtc,
    DateTime DownloadedAtUtc,
    string Sha256,
    long ByteCount,
    string? BackupPath,
    string? PreviousSha256,
    long? PreviousByteCount,
    string? CommitUrl)
{
    public string ShortCommit => CommitSha.Length <= 12 ? CommitSha : CommitSha[..12];
    public string ShortSha256 => Sha256.Length <= 12 ? Sha256 : Sha256[..12];
    public int SchemaVersion { get; init; } = 1;
    public CleanerTargetDiff? TargetDiff { get; init; }
    public string Origin => SourceUrl;
}

public sealed record Winapp2Provenance(
    string LocalPath,
    bool LocalExists,
    DateTime? LocalWriteTimeUtc,
    long? LocalByteCount,
    string? LocalSha256,
    Winapp2Metadata? LocalMetadata,
    Winapp2RemoteInfo? Remote,
    string? RemoteError)
{
    public DateTime? LocalSourceDateUtc => LocalMetadata?.CommitDateUtc ?? LocalWriteTimeUtc;

    /// <summary>Whether the local file still matches the hash an elevated download recorded.</summary>
    public Winapp2Integrity Integrity { get; init; } = Winapp2Integrity.Missing;
    public string IntegrityDisplay => Winapp2Updater.Describe(Integrity);

    public bool IsStale
    {
        get
        {
            if (!LocalExists) return true;
            if (Remote is null) return false;
            if (!string.IsNullOrWhiteSpace(LocalMetadata?.CommitSha) &&
                string.Equals(LocalMetadata.CommitSha, Remote.CommitSha, StringComparison.OrdinalIgnoreCase))
                return false;
            return LocalSourceDateUtc is null || LocalSourceDateUtc.Value.ToUniversalTime() < Remote.CommitDateUtc;
        }
    }
}

public sealed record Winapp2UpdateResult(
    bool Success,
    string? ErrorMessage,
    Winapp2Metadata? Metadata,
    string? BackupPath)
{
    public CleanerTargetDiff? Diff { get; init; }

    /// <summary>Entries the downloaded file holds that DeepPurge won't run, each with its reason.</summary>
    public IReadOnlyList<string> SkippedEntries { get; init; } = Array.Empty<string>();

    /// <summary>True once the file's hash is in the administrator-owned record elevated runs check.</summary>
    public bool RecordedForElevatedRuns { get; init; }
}

/// <summary>A winapp2.ini parsed from the exact bytes that were hashed and checked.</summary>
public sealed record Winapp2LoadResult(List<Winapp2Entry> Entries, Winapp2Integrity Integrity, string Sha256)
{
    public bool MayRunElevated => Integrity == Winapp2Integrity.Verified;
}

public static class Winapp2Updater
{
    private const string RawBaseUrl = "https://raw.githubusercontent.com/MoscaDotTo/Winapp2/";
    private const string ApiUrl = "https://api.github.com/repos/MoscaDotTo/Winapp2/commits?path=Winapp2.ini&per_page=1";
    private const int MinimumWinapp2Bytes = 1000;

    /// <summary>
    /// Largest winapp2.ini DeepPurge downloads or loads. The upstream file is
    /// a few MB; anything past this is refused instead of buffered.
    /// </summary>
    internal const long MaximumWinapp2Bytes = 16L * 1024 * 1024;

    private static readonly Regex CommitShaPattern = new("^[0-9a-f]{40}([0-9a-f]{24})?$", RegexOptions.CultureInvariant);

    /// <summary>The raw file at exactly the commit the metadata call verified, never a moving branch.</summary>
    internal static string RawUrlFor(string commitSha) => $"{RawBaseUrl}{commitSha}/Winapp2.ini";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string LocalPath => Path.Combine(DataPaths.Cleaners, "winapp2.ini");
    public static string MetadataPath => Path.Combine(DataPaths.Cleaners, "winapp2.metadata.json");
    public static string BackupDirectory => Path.Combine(DataPaths.Cleaners, "Backups");

    public static async Task<(bool IsStale, DateTime? LocalDate, DateTime? RemoteDate)> CheckStalenessAsync(CancellationToken ct = default)
    {
        var provenance = await GetProvenanceAsync(ct);
        return (provenance.IsStale, provenance.LocalSourceDateUtc, provenance.Remote?.CommitDateUtc);
    }

    public static async Task<Winapp2Provenance> GetProvenanceAsync(CancellationToken ct = default)
    {
        var local = ReadLocalProvenance(LocalPath, MetadataPath);
        Winapp2RemoteInfo? remote = null;
        string? remoteError = null;

        try
        {
            using var http = CreateHttpClient(null, MaximumWinapp2Bytes);
            remote = await FetchRemoteInfoAsync(http, ct);
        }
        catch (Exception ex)
        {
            remoteError = ex.Message;
            Log.Warn($"Winapp2 remote provenance check failed: {ex.Message}");
        }

        return local with { Remote = remote, RemoteError = remoteError };
    }

    public static async Task<bool> UpdateAsync(CancellationToken ct = default)
        => (await UpdateDetailedAsync(ct)).Success;

    public static Task<Winapp2UpdateResult> UpdateDetailedAsync(CancellationToken ct = default)
        => UpdateDetailedAsync(
            handler: null,
            LocalPath,
            MetadataPath,
            BackupDirectory,
            Winapp2TrustStore.Production,
            MaximumWinapp2Bytes,
            ct);

    internal static async Task<Winapp2UpdateResult> UpdateDetailedAsync(
        HttpMessageHandler? handler,
        string localPath,
        string metadataPath,
        string backupDirectory,
        Winapp2TrustStore? trust,
        long maximumBytes,
        CancellationToken ct)
    {
        try
        {
            using var http = CreateHttpClient(handler, maximumBytes);
            var remote = await FetchRemoteInfoAsync(http, ct);
            var content = await DownloadCappedAsync(http, remote.SourceUrl, maximumBytes, ct);
            var result = await CommitDownloadedDatabaseAsync(
                content,
                remote,
                localPath,
                metadataPath,
                backupDirectory,
                trust: trust,
                ct: ct);
            if (!result.Success)
            {
                Log.Warn($"Winapp2 update failed: {result.ErrorMessage}");
                return result;
            }

            Log.Info($"Winapp2.ini updated ({result.Metadata!.ByteCount:N0} bytes, sha256 {result.Metadata.ShortSha256})");
            return result;
        }
        catch (Exception ex)
        {
            Log.Warn($"Winapp2 update failed: {ex.Message}");
            return new Winapp2UpdateResult(false, ex.Message, null, null);
        }
    }

    public static Winapp2Metadata? ReadMetadata()
        => ReadMetadata(MetadataPath);

    public static Winapp2Metadata? ReadMetadata(string metadataPath)
    {
        try
        {
            if (!File.Exists(metadataPath)) return null;
            var json = File.ReadAllText(metadataPath);
            return JsonSerializer.Deserialize<Winapp2Metadata>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            Log.Warn($"Winapp2 metadata read failed: {ex.Message}");
            return null;
        }
    }

    public static Winapp2Provenance ReadLocalProvenance(string localPath, string metadataPath)
        => ReadLocalProvenance(localPath, metadataPath, Winapp2TrustStore.Production);

    internal static Winapp2Provenance ReadLocalProvenance(string localPath, string metadataPath, Winapp2TrustStore trust)
    {
        var metadata = ReadMetadata(metadataPath);
        if (!File.Exists(localPath))
        {
            return new Winapp2Provenance(localPath, false, null, null, null, metadata, null, null);
        }

        try
        {
            var info = new FileInfo(localPath);
            var sha = ComputeFileSha256(localPath);
            return new Winapp2Provenance(
                localPath,
                true,
                info.LastWriteTimeUtc,
                info.Length,
                sha,
                metadata,
                null,
                null)
            {
                Integrity = trust.Check(localPath, sha),
            };
        }
        catch (Exception ex)
        {
            Log.Warn($"Winapp2 local provenance failed: {ex.Message}");
            return new Winapp2Provenance(localPath, true, null, null, null, metadata, null, null);
        }
    }

    public static async Task<Winapp2UpdateResult> CommitDownloadedDatabaseAsync(
        byte[] content,
        Winapp2RemoteInfo remote,
        string localPath,
        string metadataPath,
        string backupDirectory,
        int minimumBytes = MinimumWinapp2Bytes,
        Winapp2TrustStore? trust = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remote.CommitSha))
            return new Winapp2UpdateResult(false, "Remote commit SHA was missing.", null, null);

        if (content.Length < minimumBytes)
            return new Winapp2UpdateResult(false, "Downloaded winapp2.ini was suspiciously small.", null, null);

        List<Winapp2Entry> candidateEntries;
        IReadOnlyList<string> skippedEntries;
        try
        {
            candidateEntries = Winapp2Parser.Parse(new StringReader(Encoding.UTF8.GetString(content)));
            if (!TryValidateDownloadedEntries(candidateEntries, out var candidateError, out skippedEntries))
                return new Winapp2UpdateResult(false, candidateError, null, null);
        }
        catch (Exception ex)
        {
            return new Winapp2UpdateResult(false, $"Downloaded winapp2.ini could not be parsed: {ex.Message}", null, null);
        }

        var localDir = Path.GetDirectoryName(localPath);
        var metadataDir = Path.GetDirectoryName(metadataPath);
        if (string.IsNullOrWhiteSpace(localDir) || string.IsNullOrWhiteSpace(metadataDir))
            return new Winapp2UpdateResult(false, "Invalid winapp2 storage path.", null, null);

        var downloadedAt = DateTime.UtcNow;
        var sha256 = ComputeSha256(content);
        string? backupPath = null;
        string? previousSha = null;
        long? previousBytes = null;
        var previousLocalContent = Array.Empty<byte>();
        var hadPreviousLocal = File.Exists(localPath);
        string? previousMetadataContent = null;
        var previousEntries = new List<Winapp2Entry>();
        CleanerTargetDiff? diff = null;

        try
        {
            Directory.CreateDirectory(localDir);
            Directory.CreateDirectory(metadataDir);

            if (File.Exists(localPath))
            {
                var previous = new FileInfo(localPath);
                previousBytes = previous.Length;
                previousLocalContent = File.ReadAllBytes(localPath);
                previousSha = ComputeFileSha256(localPath);
                previousMetadataContent = File.Exists(metadataPath)
                    ? File.ReadAllText(metadataPath)
                    : null;
                Directory.CreateDirectory(backupDirectory);
                backupPath = UniqueBackupPath(backupDirectory, previousSha, downloadedAt);
                File.Copy(localPath, backupPath, overwrite: false);
                previousEntries = Winapp2Parser.Parse(new StringReader(Encoding.UTF8.GetString(previousLocalContent)));
            }

            diff = CleanerDefinitionRunner.CompareWinapp2Targets(previousEntries, candidateEntries);

            var metadata = new Winapp2Metadata(
                remote.SourceUrl,
                remote.CommitSha,
                remote.CommitDateUtc.ToUniversalTime(),
                downloadedAt,
                sha256,
                content.LongLength,
                backupPath,
                previousSha,
                previousBytes,
                remote.CommitUrl)
            {
                TargetDiff = diff,
            };

            await WriteBytesAtomicAsync(localPath, content, ct);
            await WriteTextAtomicAsync(metadataPath, JsonSerializer.Serialize(metadata, JsonOptions), ct);

            if (skippedEntries.Count > 0)
                Log.Info($"winapp2 update: {skippedEntries.Count} entr{(skippedEntries.Count == 1 ? "y" : "ies")} use syntax DeepPurge skips.");

            var recorded = false;
            if (trust is not null)
            {
                recorded = trust.TryRecord(localPath, sha256, remote.CommitSha, out var recordReason);
                if (!recorded)
                    Log.Info($"winapp2.ini hash not recorded for elevated runs: {recordReason}");
            }
            return new Winapp2UpdateResult(true, null, metadata, backupPath)
            {
                Diff = diff,
                SkippedEntries = skippedEntries,
                RecordedForElevatedRuns = recorded,
            };
        }
        catch (Exception ex)
        {
            try
            {
                if (hadPreviousLocal && backupPath is not null)
                    File.Copy(backupPath, localPath, overwrite: true);
                else if (!hadPreviousLocal)
                    TryDelete(localPath);

                if (previousMetadataContent is not null)
                    File.WriteAllText(metadataPath, previousMetadataContent, Encoding.UTF8);
                else if (File.Exists(metadataPath))
                    TryDelete(metadataPath);
            }
            catch (Exception restoreEx)
            {
                Log.Error("Winapp2 update rollback", restoreEx);
            }
            return new Winapp2UpdateResult(false, ex.Message, null, backupPath);
        }
    }

    /// <summary>
    /// Accepts the download when at least one entry is valid. Entries whose
    /// syntax isn't supported or whose targets are protected are listed in
    /// <paramref name="skipped"/> and are skipped again by the runner; they
    /// don't reject the whole file.
    /// </summary>
    internal static bool TryValidateDownloadedEntries(
        IReadOnlyList<Winapp2Entry> entries,
        out string reason,
        out IReadOnlyList<string> skipped)
    {
        var skippedList = new List<string>();
        skipped = skippedList;
        if (entries.Count == 0)
        {
            reason = "Downloaded winapp2.ini contained no cleaner entries.";
            return false;
        }

        var valid = 0;
        foreach (var entry in entries)
        {
            if (entry.TryValidate(out var entryReason)) valid++;
            else skippedList.Add($"{entry.Section}: {entryReason}");
        }

        if (valid == 0)
        {
            reason = $"Downloaded winapp2.ini contained no entries DeepPurge can run (first skipped: {skippedList[0]}).";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>
    /// Reads a winapp2.ini once, hashes those bytes, checks the hash against
    /// the administrator-owned record and parses the same bytes, so the file
    /// can't change between the check and the parse.
    /// </summary>
    public static Winapp2LoadResult LoadEntries(string path)
        => LoadEntries(path, Winapp2TrustStore.Production);

    internal static Winapp2LoadResult LoadEntries(string path, Winapp2TrustStore trust)
    {
        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > MaximumWinapp2Bytes)
                throw new InvalidDataException(
                    $"{Path.GetFileName(path)} is {stream.Length:N0} bytes, over the {MaximumWinapp2Bytes:N0}-byte limit.");
            using var buffer = new MemoryStream((int)stream.Length);
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        }

        var sha = ComputeSha256(bytes);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return new Winapp2LoadResult(Winapp2Parser.Parse(reader), trust.Check(path, sha), sha);
    }

    public static string Describe(Winapp2Integrity integrity) => integrity switch
    {
        Winapp2Integrity.Verified => "matches the hash an elevated download recorded",
        Winapp2Integrity.ModifiedLocally => "modified locally since DeepPurge downloaded it",
        Winapp2Integrity.Unrecorded => "no elevated download record",
        _ => "not downloaded",
    };

    /// <summary>Why an elevated run refuses this file, with the way forward.</summary>
    public static string ElevatedRefusal(string path, Winapp2Integrity integrity)
    {
        var name = Path.GetFileName(path);
        var why = integrity == Winapp2Integrity.ModifiedLocally
            ? $"{name} was modified locally since DeepPurge downloaded it"
            : $"{name} wasn't downloaded by an elevated DeepPurge";
        return $"{why}, so it won't run elevated. Update winapp2.ini from an elevated DeepPurge for a fresh copy, or run the file without elevation.";
    }

    private static async Task<byte[]> DownloadCappedAsync(HttpClient http, string url, long maximumBytes, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long declared && declared > maximumBytes)
            throw new InvalidDataException(
                $"winapp2.ini is {declared:N0} bytes, over the {maximumBytes:N0}-byte limit, so the update stopped.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maximumBytes)
                throw new InvalidDataException(
                    $"winapp2.ini is over the {maximumBytes:N0}-byte limit, so the update stopped.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static async Task<Winapp2RemoteInfo> FetchRemoteInfoAsync(HttpClient http, CancellationToken ct)
    {
        var json = await http.GetStringAsync(ApiUrl, ct);
        using var document = JsonDocument.Parse(json);
        var first = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray().FirstOrDefault()
            : default;

        if (first.ValueKind == JsonValueKind.Undefined)
            throw new InvalidOperationException("GitHub returned no commits for Winapp2.ini.");

        var sha = first.GetProperty("sha").GetString();
        var commitUrl = first.TryGetProperty("html_url", out var html)
            ? html.GetString() ?? ""
            : "";
        var dateText = first
            .GetProperty("commit")
            .GetProperty("committer")
            .GetProperty("date")
            .GetString();

        if (string.IsNullOrWhiteSpace(sha) ||
            string.IsNullOrWhiteSpace(dateText) ||
            !DateTimeOffset.TryParse(dateText, out var date))
            throw new InvalidOperationException("GitHub winapp2 commit metadata was incomplete.");
        if (!CommitShaPattern.IsMatch(sha))
            throw new InvalidOperationException("GitHub returned a winapp2 commit id that isn't a full commit hash.");

        return new Winapp2RemoteInfo(
            sha,
            date.UtcDateTime,
            RawUrlFor(sha),
            commitUrl);
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler? handler, long maximumBytes)
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(30);
        http.MaxResponseContentBufferSize = maximumBytes;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DeepPurge");
        return http;
    }

    private static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string ComputeSha256(byte[] content)
        => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static string UniqueBackupPath(string backupDirectory, string previousSha, DateTime timestampUtc)
    {
        var prefix = previousSha.Length <= 12 ? previousSha : previousSha[..12];
        var stem = $"winapp2-{timestampUtc:yyyyMMdd-HHmmss}-{prefix}";
        var path = Path.Combine(backupDirectory, $"{stem}.ini");
        var index = 1;
        while (File.Exists(path))
            path = Path.Combine(backupDirectory, $"{stem}-{index++}.ini");
        return path;
    }

    private static async Task WriteBytesAtomicAsync(string path, byte[] content, CancellationToken ct)
    {
        var tmp = path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, content, ct);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private static async Task WriteTextAtomicAsync(string path, string content, CancellationToken ct)
    {
        var tmp = path + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, content, ct);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                HandleBoundFileOperations.DeleteFileWithinScope(
                    path,
                    Path.GetDirectoryName(path)!,
                    out _);
            }
        }
        catch { /* best-effort temp cleanup */ }
    }
}
