using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using DeepPurge.Core.App;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Schedule;

internal sealed record ScheduledExecutableArtifact(
    string Path,
    string Sha256,
    string OwnerSid,
    string DaclSddl);

/// <summary>
/// Copies the CLI and the native DLLs it loads through no-follow handles into
/// an immutable, administrator-owned ProgramData folder before an elevated
/// launch or a highest-privilege task can reference them. Every file is
/// checked against the hashes this build was published with
/// (<see cref="CompanionManifest"/>), and the folder name is a hash of the
/// content, so a copy can be re-verified later without the manifest of the
/// build that made it.
/// </summary>
internal sealed class ScheduledExecutableStore
{
    private const long MaximumExecutableBytes = 512L * 1024 * 1024;
    private const long MaximumNativeBytes = 64L * 1024 * 1024;
    private const string BundleFolder = "v2";
    internal const string NoManifestMessage =
        "This DeepPurge build carries no companion manifest, so it can't verify the CLI it would run. Use a release build made by Build.ps1.";

    private static readonly Regex FlatLegacyName = new(
        @"^DeepPurgeCli-[0-9a-f]{16}\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BundleIdPattern = new(
        "^[0-9A-F]{16}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly SecurityIdentifier AdministratorsSid = new(
        WellKnownSidType.BuiltinAdministratorsSid,
        domainSid: null);
    private static readonly SecurityIdentifier SystemSid = new(
        WellKnownSidType.LocalSystemSid,
        domainSid: null);

    private readonly string _root;
    private readonly bool _requireTrustedAcl;
    private readonly CompanionManifest _manifest;

    internal ScheduledExecutableStore(
        string root,
        bool requireTrustedAcl,
        CompanionManifest? manifest = null)
    {
        _root = Path.GetFullPath(root);
        _requireTrustedAcl = requireTrustedAcl;
        _manifest = manifest ?? CompanionManifest.Current;
    }

    internal static ScheduledExecutableStore Production =>
        new(DataPaths.ScheduledTaskExecutables, requireTrustedAcl: true);

    internal string Root => _root;

    private string BundlesRoot => Path.Combine(_root, BundleFolder);

    /// <summary>
    /// True for the flat <c>DeepPurgeCli-&lt;hash&gt;.exe</c> copies older builds
    /// made without checking the CLI or loading its DLLs from a protected folder.
    /// </summary>
    internal static bool IsFlatLegacyExecutable(string path)
    {
        try { return FlatLegacyName.IsMatch(Path.GetFileName(path.Trim().Trim('"'))); }
        catch { return false; }
    }

    internal ScheduledExecutableArtifact Install(string sourcePath)
    {
        var source = Path.GetFullPath(sourcePath);
        if (!File.Exists(source))
            throw new FileNotFoundException("CLI binary not found.", source);
        if (!Path.GetFileName(source).Equals(
                CompanionManifest.ExecutableName,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Scheduled actions require a DeepPurge CLI executable.");
        if (File.Exists(Path.ChangeExtension(source, ".dll")) ||
            File.Exists(Path.ChangeExtension(source, ".deps.json")) ||
            File.Exists(Path.ChangeExtension(source, ".runtimeconfig.json")))
        {
            throw new InvalidOperationException(
                "The CLI is a multi-file development build. Publish the single-file DeepPurgeCli.exe before scheduling it.");
        }
        if (_manifest.IsEmpty)
            throw new InvalidOperationException(NoManifestMessage);

        var sourceRoot = Path.GetDirectoryName(source)
            ?? throw new InvalidOperationException("CLI binary has no parent directory.");
        if (!HandleBoundFileOperations.TryReadFileWithinScope(
                source,
                sourceRoot,
                MaximumExecutableBytes,
                out var exeBytes,
                out var exeHash,
                out var readReason))
            throw new InvalidOperationException($"Could not capture the CLI executable: {readReason}");
        if (exeBytes.Length < 2 || exeBytes[0] != (byte)'M' || exeBytes[1] != (byte)'Z')
            throw new InvalidOperationException("Scheduled action target is not a Windows executable.");
        if (_manifest.ExecutableSha256 != null &&
            !exeHash.Equals(_manifest.ExecutableSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "DeepPurgeCli.exe doesn't match the CLI this DeepPurge build shipped with. Reinstall DeepPurge from a release download.");

        var files = new List<(string Name, byte[] Bytes)> { (CompanionManifest.ExecutableName, exeBytes) };
        var natives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, expected) in _manifest.Natives)
        {
            if (!HandleBoundFileOperations.TryReadFileWithinScope(
                    Path.Combine(sourceRoot, name),
                    sourceRoot,
                    MaximumNativeBytes,
                    out var nativeBytes,
                    out var nativeHash,
                    out var nativeReason))
                throw new InvalidOperationException(
                    $"Could not capture {name} next to the CLI: {nativeReason}");
            if (!nativeHash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"{name} next to the CLI doesn't match this DeepPurge build. Reinstall DeepPurge from a release download.");
            files.Add((name, nativeBytes));
            natives[name] = nativeHash;
        }

        EnsureProtectedRoot();
        var bundleDir = Path.Combine(
            BundlesRoot,
            CompanionManifest.ComputeBundleId(exeHash, natives));
        var destination = Path.Combine(bundleDir, CompanionManifest.ExecutableName);
        if (Directory.Exists(bundleDir) &&
            TryValidateBundle(destination, exeHash, out var existing, out _))
            return existing!;

        PrepareBundleDirectory(bundleDir);
        try
        {
            foreach (var (name, bytes) in files)
                WriteProtectedFile(Path.Combine(bundleDir, name), bytes, bundleDir);
        }
        catch
        {
            ClearBundleDirectory(bundleDir, throwOnFailure: false);
            throw;
        }

        if (!TryValidateBundle(destination, exeHash, out var artifact, out var reason))
        {
            ClearBundleDirectory(bundleDir, throwOnFailure: false);
            throw new InvalidOperationException(
                $"Scheduled executable validation failed: {reason}");
        }

        return artifact!;
    }

    internal bool TryValidatePath(
        string path,
        out ScheduledExecutableArtifact? artifact,
        out string reason)
        => TryValidateBundle(path, expectedSha256: null, out artifact, out reason);

    /// <summary>
    /// Deletes the CLI copies none of <paramref name="commands"/> runs: bundle
    /// folders under v2 and the flat copies older builds made. Only names this
    /// store creates are touched, through the same handle-bound delete it
    /// uses everywhere else. A command that isn't a path throws, so the
    /// caller keeps everything when one job can't be read.
    /// </summary>
    internal (int Removed, IReadOnlyList<string> Failures) PruneUnreferenced(
        IEnumerable<string> commands)
    {
        var failures = new List<string>();
        if (_requireTrustedAcl && !IsProcessElevated())
            return (0, failures);

        var keepFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keepFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var command in commands)
        {
            if (string.IsNullOrWhiteSpace(command)) continue;
            var full = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(command.Trim().Trim('"')));
            keepFiles.Add(full);
            if (Path.GetDirectoryName(full) is { } folder) keepFolders.Add(folder);
        }

        var removed = 0;
        if (Directory.Exists(BundlesRoot) &&
            (!_requireTrustedAcl || TryValidateDirectory(BundlesRoot, out _)))
        {
            foreach (var folder in Directory.EnumerateDirectories(BundlesRoot))
            {
                if (!BundleIdPattern.IsMatch(Path.GetFileName(folder)) ||
                    keepFolders.Contains(folder))
                    continue;
                if (HandleBoundFileOperations.DeleteDirectoryTreeWithinScope(
                        folder,
                        BundlesRoot,
                        out var reason))
                    removed++;
                else
                    failures.Add($"{Path.GetFileName(folder)}: {reason}");
            }
        }

        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root))
            {
                if (!IsFlatLegacyExecutable(file) || keepFiles.Contains(file))
                    continue;
                if (HandleBoundFileOperations.DeleteFileWithinScope(file, _root, out var reason))
                    removed++;
                else
                    failures.Add($"{Path.GetFileName(file)}: {reason}");
            }
        }
        return (removed, failures);
    }

    private void EnsureProtectedRoot()
    {
        if (!_requireTrustedAcl)
        {
            Directory.CreateDirectory(_root);
            return;
        }
        if (!IsProcessElevated())
            throw new InvalidOperationException(
                "Creating a protected scheduled task requires an elevated DeepPurge process.");

        var parent = Path.GetDirectoryName(_root)
            ?? throw new InvalidOperationException("Protected schedule root has no parent.");
        ProtectDirectory(parent);
        ProtectDirectory(_root);
        var parentValid = TryValidateDirectory(parent, out var parentReason);
        var rootValid = TryValidateDirectory(_root, out var rootReason);
        if (!parentValid || !rootValid)
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(parentReason) ? rootReason : parentReason);
    }

    private void PrepareBundleDirectory(string bundleDir)
    {
        if (_requireTrustedAcl)
        {
            ProtectDirectory(BundlesRoot);
            ProtectDirectory(bundleDir);
            if (!TryValidateDirectory(BundlesRoot, out var reason) ||
                !TryValidateDirectory(bundleDir, out reason))
                throw new InvalidOperationException(reason);
        }
        else
        {
            Directory.CreateDirectory(bundleDir);
        }
        ClearBundleDirectory(bundleDir, throwOnFailure: true);
    }

    /// <summary>
    /// Empties a bundle folder that failed validation. Anything that isn't a
    /// plain file (a planted junction or folder) stops the install instead.
    /// </summary>
    private static void ClearBundleDirectory(string bundleDir, bool throwOnFailure)
    {
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(bundleDir).ToList(); }
        catch when (!throwOnFailure) { return; }

        foreach (var entry in entries)
        {
            var reason = string.Empty;
            var ok = !Directory.Exists(entry) &&
                HandleBoundFileOperations.DeleteFileWithinScope(entry, bundleDir, out reason);
            if (!ok && throwOnFailure)
                throw new InvalidOperationException(
                    $"Could not clear the protected CLI folder ({Path.GetFileName(entry)}): " +
                    (string.IsNullOrWhiteSpace(reason) ? "unexpected folder." : reason));
        }
    }

    private void WriteProtectedFile(string path, byte[] bytes, string bundleDir)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 128 * 1024,
                FileOptions.WriteThrough);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            HandleBoundFileOperations.DeleteFileWithinScope(path, bundleDir, out _);
            throw;
        }

        if (_requireTrustedAcl && !ProtectFile(path, out var protectReason))
        {
            HandleBoundFileOperations.DeleteFileWithinScope(path, bundleDir, out _);
            throw new InvalidOperationException(protectReason);
        }
    }

    private bool TryValidateBundle(
        string path,
        string? expectedSha256,
        out ScheduledExecutableArtifact? artifact,
        out string reason)
    {
        artifact = null;
        string fullPath;
        try { fullPath = Path.GetFullPath(path.Trim().Trim('"')); }
        catch (Exception ex) { reason = ex.Message; return false; }

        var bundleDir = Path.GetDirectoryName(fullPath);
        if (bundleDir == null ||
            !Path.GetFileName(fullPath).Equals(
                CompanionManifest.ExecutableName,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(
                Path.GetDirectoryName(bundleDir),
                BundlesRoot,
                StringComparison.OrdinalIgnoreCase) ||
            !BundleIdPattern.IsMatch(Path.GetFileName(bundleDir)))
        {
            reason = IsFlatLegacyExecutable(fullPath) &&
                     SafetyGuard.IsSamePathOrDescendant(fullPath, _root)
                ? "This scheduled CLI copy was made before DeepPurge verified the CLI and its DLLs. Run schedule migrate to replace it."
                : "Scheduled action target is outside the protected executable store.";
            return false;
        }

        if (_requireTrustedAcl &&
            (!TryValidateDirectory(BundlesRoot, out reason) ||
             !TryValidateDirectory(bundleDir, out reason)))
            return false;

        List<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(bundleDir).ToList(); }
        catch (Exception ex) { reason = ex.Message; return false; }

        string? exeHash = null;
        var ownerSid = string.Empty;
        var daclSddl = string.Empty;
        var natives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            var isExe = name.Equals(
                CompanionManifest.ExecutableName,
                StringComparison.OrdinalIgnoreCase);
            if (!isExe && !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Unexpected file in the protected CLI folder: {name}";
                return false;
            }
            if (!HandleBoundFileOperations.TryReadFileWithinScope(
                    entry,
                    bundleDir,
                    isExe ? MaximumExecutableBytes : MaximumNativeBytes,
                    out _,
                    out var hash,
                    out reason))
                return false;

            var fileOwner = string.Empty;
            var fileDacl = string.Empty;
            if (_requireTrustedAcl &&
                !TryReadTrustedSecurity(entry, out fileOwner, out fileDacl, out reason))
                return false;

            if (isExe)
            {
                exeHash = hash;
                ownerSid = fileOwner;
                daclSddl = fileDacl;
            }
            else
            {
                natives[name] = hash;
            }
        }

        if (exeHash == null)
        {
            reason = "The protected CLI folder has no DeepPurgeCli.exe.";
            return false;
        }
        if (expectedSha256 != null &&
            !exeHash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            reason = "Scheduled executable hash does not match the captured CLI.";
            return false;
        }
        if (!CompanionManifest.ComputeBundleId(exeHash, natives).Equals(
                Path.GetFileName(bundleDir),
                StringComparison.OrdinalIgnoreCase))
        {
            reason = "Scheduled CLI folder name is not bound to its SHA-256 content.";
            return false;
        }

        artifact = new ScheduledExecutableArtifact(
            Path.Combine(bundleDir, CompanionManifest.ExecutableName),
            exeHash,
            ownerSid,
            daclSddl);
        reason = string.Empty;
        return true;
    }

    internal static void ProtectDirectory(string path)
    {
        if (Directory.Exists(path) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Protected directory is a reparse point: {path}");

        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Protected directory became a reparse point: {path}");

        if (!HandleBoundFileOperations.TrySetSecurityExact(
                path,
                expectedDirectory: true,
                CreateDirectorySecurity(),
                out var reason))
            throw new InvalidOperationException(reason);
    }

    internal static bool ProtectFile(string path, out string reason)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Scheduled executable is a reparse point.");
            return HandleBoundFileOperations.TrySetSecurityExact(
                path,
                expectedDirectory: false,
                CreateFileSecurity(),
                out reason);
        }
        catch (Exception ex)
        {
            reason = $"Could not protect scheduled executable ACL: {ex.Message}";
            return false;
        }
    }

    private static DirectorySecurity CreateDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(AdministratorsSid);
        const InheritanceFlags inheritance =
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            AdministratorsSid,
            FileSystemRights.FullControl,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            SystemSid,
            FileSystemRights.FullControl,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));
        var desktopUser = GetDesktopUserSid();
        if (desktopUser != null)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                desktopUser,
                FileSystemRights.ReadAndExecute,
                inheritance,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        return security;
    }

    private static FileSecurity CreateFileSecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(AdministratorsSid);
        security.AddAccessRule(new FileSystemAccessRule(
            AdministratorsSid,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            SystemSid,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        var desktopUser = GetDesktopUserSid();
        if (desktopUser != null)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                desktopUser,
                FileSystemRights.ReadAndExecute,
                AccessControlType.Allow));
        }
        return security;
    }

    private static SecurityIdentifier? GetDesktopUserSid()
    {
        try
        {
            var sid = new SecurityIdentifier(UserIdentity.RealUserSid);
            return sid == AdministratorsSid || sid == SystemSid ? null : sid;
        }
        catch { return null; }
    }

    internal static bool TryValidateDirectory(string path, out string reason)
    {
        try
        {
            if (!Directory.Exists(path) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException(
                    $"Protected schedule directory is missing or reparse-backed: {path}");
            var security = FileSystemAclExtensions.GetAccessControl(
                new DirectoryInfo(path),
                AccessControlSections.Owner | AccessControlSections.Access);
            if (!security.AreAccessRulesProtected)
            {
                reason = $"Protected schedule directory inherits its DACL: {path}";
                return false;
            }
            return IsTrustedSecurity(security, out _, out _, out reason);
        }
        catch (Exception ex) { reason = ex.Message; return false; }
    }

    internal static bool TryReadTrustedSecurity(
        string path,
        out string ownerSid,
        out string daclSddl,
        out string reason)
    {
        ownerSid = string.Empty;
        daclSddl = string.Empty;
        try
        {
            if (!File.Exists(path) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException(
                    "Scheduled executable is missing or reparse-backed.");
            var security = FileSystemAclExtensions.GetAccessControl(
                new FileInfo(path),
                AccessControlSections.Owner | AccessControlSections.Access);
            if (!security.AreAccessRulesProtected)
            {
                reason = "Scheduled executable inherits its DACL.";
                return false;
            }
            return IsTrustedSecurity(security, out ownerSid, out daclSddl, out reason);
        }
        catch (Exception ex) { reason = ex.Message; return false; }
    }

    private static bool IsTrustedSecurity(
        FileSystemSecurity security,
        out string ownerSid,
        out string daclSddl,
        out string reason)
    {
        ownerSid = (security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value
            ?? string.Empty;
        daclSddl = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        if (!ownerSid.Equals(AdministratorsSid.Value, StringComparison.Ordinal) &&
            !ownerSid.Equals(SystemSid.Value, StringComparison.Ordinal))
        {
            reason = $"Untrusted scheduled executable owner SID: {ownerSid}";
            return false;
        }

        var rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: true,
            targetType: typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            var sid = ((SecurityIdentifier)rule.IdentityReference).Value;
            if (sid.Equals(AdministratorsSid.Value, StringComparison.Ordinal) ||
                sid.Equals(SystemSid.Value, StringComparison.Ordinal))
                continue;

            const FileSystemRights mutating =
                FileSystemRights.WriteData |
                FileSystemRights.AppendData |
                FileSystemRights.WriteExtendedAttributes |
                FileSystemRights.WriteAttributes |
                FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions |
                FileSystemRights.TakeOwnership;
            if ((rule.FileSystemRights & mutating) != 0)
            {
                reason = $"Scheduled executable grants mutating rights to untrusted SID {sid}.";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    internal static bool IsProcessElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(
            WindowsBuiltInRole.Administrator);
    }
}
