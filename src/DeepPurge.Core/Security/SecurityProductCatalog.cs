using System.Management;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Models;

namespace DeepPurge.Core.Security;

/// <summary>An antivirus product registered with Windows Security Center.</summary>
public sealed record SecurityProduct(string DisplayName, string ProductExePath);

/// <summary>
/// Registered security products, read from <c>root\SecurityCenter2</c>
/// <c>AntiVirusProduct</c>. Removing one with a generic or silent uninstaller,
/// or by deleting its files, can leave a broken filter driver, so any
/// registered product counts, active or not.
/// </summary>
public static class SecurityProductCatalog
{
    public const string Reason = "Security product: use the vendor's removal tool";

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private static readonly object Gate = new();
    private static IReadOnlyList<SecurityProduct>? _cached;
    private static DateTime _cachedAtUtc;

    public static IReadOnlyList<SecurityProduct> Registered()
    {
        lock (Gate)
        {
            if (_cached != null && DateTime.UtcNow - _cachedAtUtc < CacheLifetime) return _cached;
            _cached = Query();
            _cachedAtUtc = DateTime.UtcNow;
            return _cached;
        }
    }

    private static IReadOnlyList<SecurityProduct> Query()
    {
        var products = new List<SecurityProduct>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\SecurityCenter2",
                "SELECT displayName, pathToSignedProductExe FROM AntiVirusProduct");
            foreach (var item in searcher.Get())
            {
                using (item)
                {
                    var name = (item["displayName"] as string ?? "").Trim();
                    var exe = item["pathToSignedProductExe"] as string ?? "";
                    if (name.Length > 0) products.Add(new SecurityProduct(name, exe));
                }
            }
        }
        catch (Exception ex) { Log.Warn($"Couldn't read Security Center products: {ex.Message}"); }
        return products;
    }

    public static SecurityProduct? Match(InstalledProgram program)
        => Match(program.DisplayName, program.InstallLocation, Registered());

    /// <summary>
    /// The registered product this program or forced-uninstall target is, or
    /// null. Matches when the product's exe sits in the install folder (or the
    /// folder sits beside the exe), or when one name starts the other at a
    /// word boundary ("Norton" and "Norton 360").
    /// </summary>
    public static SecurityProduct? Match(string displayName, string? installLocation, IEnumerable<SecurityProduct> products)
    {
        var folder = NormalizeFolder(installLocation);
        var name = (displayName ?? "").Trim();
        foreach (var product in products)
        {
            var exeFolder = NormalizeFolder(Path.GetDirectoryName(ExpandExe(product.ProductExePath)));
            if (folder.Length > 0 && exeFolder.Length > 0 &&
                (IsUnderOrSame(exeFolder, folder) || IsUnderOrSame(folder, exeFolder)))
                return product;
            if (NamesMatch(name, product.DisplayName))
                return product;
        }
        return null;
    }

    private static bool NamesMatch(string a, string b)
    {
        if (a.Length < 4 || b.Length < 4) return false;
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase) &&
               (longer.Length == shorter.Length || !char.IsLetterOrDigit(longer[shorter.Length]));
    }

    private static string ExpandExe(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables((path ?? "").Trim().Trim('"'));
        return Path.IsPathFullyQualified(expanded) ? expanded : string.Empty;
    }

    private static string NormalizeFolder(string? path)
    {
        var trimmed = (path ?? "").Trim().Trim('"');
        if (trimmed.Length == 0) return string.Empty;
        try
        {
            return Path.IsPathFullyQualified(trimmed)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed))
                : string.Empty;
        }
        catch { return string.Empty; }
    }

    private static bool IsUnderOrSame(string path, string root)
        => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
           path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
