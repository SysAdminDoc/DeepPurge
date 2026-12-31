using System.Text;
using System.Text.Json;
using DeepPurge.Core.Cleaning;
using Xunit;

namespace DeepPurge.Tests;

public sealed class CleanerTrustTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "DeepPurgeCleanerTrust",
        Guid.NewGuid().ToString("N"));

    public CleanerTrustTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Bundled_trust_comes_from_content_and_an_edit_drops_it_to_review()
    {
        var file = Path.Combine(_root, BundledCleaners.ModernAppsFileName);
        File.WriteAllBytes(file, BundledCleaners.ModernAppsBytes);
        var approvals = new CleanerApprovals(Path.Combine(_root, "approvals"), requireTrustedAcl: false);

        var bundled = CleanerDefinitionRunner.ValidateFile(file, approvals);
        Assert.Equal(CleanerTrustState.TrustedBundled, bundled.TrustState);
        Assert.True(CleanerDefinitionRunner.MayRunElevated(bundled));

        // Same provenance text, one rule renamed: it claims to be bundled but isn't.
        File.WriteAllText(file, BundledCleaners.ModernAppsDocument.Replace("\"Name\": \"", "\"Name\": \"Edited "), new UTF8Encoding(false));
        var edited = CleanerDefinitionRunner.ValidateFile(file, approvals);
        Assert.Contains("DeepPurge bundled", edited.Provenance);
        Assert.Equal(CleanerTrustState.LocalReview, edited.TrustState);
        Assert.False(CleanerDefinitionRunner.MayRunElevated(edited));

        approvals.Approve(file);
        Assert.Equal(CleanerTrustState.LocalApproved, CleanerDefinitionRunner.ValidateFile(file, approvals).TrustState);
        File.AppendAllText(file, " ");
        Assert.Equal(CleanerTrustState.LocalReview, CleanerDefinitionRunner.ValidateFile(file, approvals).TrustState);
    }

    [Fact]
    public void An_approval_list_the_desktop_user_can_write_is_ignored()
    {
        var file = Path.Combine(_root, "mine.cleaner.json");
        File.WriteAllText(file, BundledCleaners.Wrap(BundledCleaners.ModernApps, "Local"));
        var report = CleanerDefinitionRunner.ValidateFile(file, new CleanerApprovals(Path.Combine(_root, "x"), false));
        var userFolder = Path.Combine(_root, "Cleaners-approvals");
        Directory.CreateDirectory(userFolder);
        File.WriteAllText(
            Path.Combine(userFolder, "approvals.json"),
            JsonSerializer.Serialize(new[] { new { Path = file, Sha256 = report.ContentSha256, ApprovedUtc = DateTime.UtcNow } }));

        var trusted = new CleanerApprovals(userFolder, requireTrustedAcl: true);
        Assert.Equal(CleanerTrustState.LocalReview, CleanerDefinitionRunner.ValidateFile(file, trusted).TrustState);
        // The same list is honored when ACLs aren't required, so the refusal above is the ACL check.
        Assert.Equal(
            CleanerTrustState.LocalApproved,
            CleanerDefinitionRunner.ValidateFile(file, new CleanerApprovals(userFolder, requireTrustedAcl: false)).TrustState);
    }
}
