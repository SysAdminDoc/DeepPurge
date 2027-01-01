using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using DeepPurge.Core.Updates;
using Xunit;

namespace DeepPurge.Tests;

public sealed class ReleaseChecksumVerifierTests
{
    [Fact]
    public async Task Checks_against_the_running_versions_release_not_the_newest()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"deeppurge-checksum-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "DeepPurge.exe");
        File.WriteAllBytes(exe, "v0.9.4 build"u8.ToArray());
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe))).ToLowerInvariant();

        var handler = new FakeGitHub(new Dictionary<string, string>
        {
            ["https://api.github.com/repos/SysAdminDoc/DeepPurge/releases/latest"] =
                """{"tag_name":"v0.9.5","assets":[{"name":"SHA256SUMS.txt","browser_download_url":"https://example.test/v0.9.5/SHA256SUMS.txt"}]}""",
            ["https://example.test/v0.9.5/SHA256SUMS.txt"] = $"{new string('0', 64)}  DeepPurge.exe\n",
            ["https://api.github.com/repos/SysAdminDoc/DeepPurge/releases/tags/v0.9.4"] =
                """{"tag_name":"v0.9.4","assets":[{"name":"SHA256SUMS.txt","browser_download_url":"https://example.test/v0.9.4/SHA256SUMS.txt"}]}""",
            ["https://example.test/v0.9.4/SHA256SUMS.txt"] = $"{hash}  DeepPurge.exe\n",
        });

        try
        {
            var verifier = new ReleaseChecksumVerifier(new HttpClient(handler)) { ReleaseTag = "v0.9.4" };
            var result = await verifier.VerifyAsync(exe);

            Assert.Equal(ChecksumVerifyStatus.Match, result.Status);
            Assert.Equal("v0.9.4", result.ReleaseTag);
            Assert.DoesNotContain(handler.Requested, url => url.EndsWith("/releases/latest", StringComparison.Ordinal));

            // A build with no release of its own says so instead of blaming the network.
            var missing = await new ReleaseChecksumVerifier(new HttpClient(handler)) { ReleaseTag = "v9.9.9" }.VerifyAsync(exe);
            Assert.Equal(ChecksumVerifyStatus.ReleaseNotFound, missing.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* test cleanup is best effort */ }
        }
    }

    private sealed class FakeGitHub(Dictionary<string, string> responses) : HttpMessageHandler
    {
        public List<string> Requested { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requested.Add(url);
            return Task.FromResult(responses.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
