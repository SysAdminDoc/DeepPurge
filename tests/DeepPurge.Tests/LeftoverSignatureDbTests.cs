using DeepPurge.Core.Cleaning;
using DeepPurge.Core.Data;
using Xunit;

namespace DeepPurge.Tests;

public class LeftoverSignatureDbTests
{
    [Fact]
    public void Bundled_signatures_load_with_their_lists()
    {
        var obs = LeftoverSignatureDb.Signatures.Single(s => s.Name == "OBS Studio");

        Assert.Contains("OBS", obs.Aliases);
        Assert.NotEmpty(obs.Files);
    }

    [Theory]
    [InlineData("OBS Studio", "OBS Studio")]
    [InlineData("Obsidian", "Obsidian")]
    [InlineData("GitHub CLI", null)]
    [InlineData("Git version 2.47.1", "Git")]
    [InlineData("R for Windows 4.5.1", "R")]
    [InlineData("RStudio", "RStudio")]
    [InlineData("Riot Vanguard", "Riot Vanguard")]
    [InlineData("Contoso Widget Pro", null)]
    public void Aliases_match_whole_words_and_the_longest_alias_wins(string displayName, string? expected)
    {
        Assert.Equal(expected, LeftoverSignatureDb.FindSignature(displayName)?.Name);
    }

    [Fact]
    public void A_signature_file_in_the_cleaners_folder_counts_only_once_approved()
    {
        var root = Path.Combine(Path.GetTempPath(), $"DeepPurge_Signatures_{Guid.NewGuid():N}");
        var cleaners = Path.Combine(root, "Cleaners");
        Directory.CreateDirectory(cleaners);
        try
        {
            var file = Path.Combine(cleaners, "extra.signatures.json");
            File.WriteAllText(file,
                """[{"name":"Example Tool","aliases":["Example Tool"],"files":["%LocalAppData%\\ExampleTool"],"registry":[]}]""");
            var approvals = new CleanerApprovals(Path.Combine(root, "approvals"), requireTrustedAcl: false);

            Assert.DoesNotContain(LeftoverSignatureDb.Load(cleaners, approvals), s => s.Name == "Example Tool");

            approvals.Approve(file);
            Assert.Contains(LeftoverSignatureDb.Load(cleaners, approvals), s => s.Name == "Example Tool");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
