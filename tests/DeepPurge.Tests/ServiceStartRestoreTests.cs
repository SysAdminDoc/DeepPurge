using DeepPurge.Core.Execution;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Services;

namespace DeepPurge.Tests;

public sealed class ServiceStartRestoreTests
{
    private sealed class FakeServiceStart(ServiceStartConfig initial) : IServiceStartAccess
    {
        public ServiceStartConfig Current = initial;
        public readonly List<string> Tokens = new();

        public bool TryRead(string serviceName, out ServiceStartConfig config, out string error)
        {
            config = Current;
            error = "";
            return true;
        }

        public ExternalProcessResult Apply(string serviceName, ServiceStartConfig config)
        {
            Tokens.Add(config.ScToken);
            // Like sc.exe, which clears DelayedAutostart for any start type but delayed-auto.
            Current = config;
            return new ExternalProcessResult(new ExternalProcessCommand("sc.exe"), 0, "[SC] ChangeServiceConfig SUCCESS", "", true, false, false, null);
        }
    }

    [Theory]
    [InlineData(3, false, "demand", "Manual")]
    [InlineData(2, true, "delayed-auto", "Automatic (Delayed Start)")]
    public void Enabling_puts_back_the_start_type_the_service_had_before_it_was_disabled(
        int start, bool delayed, string expectedToken, string expectedDisplay)
    {
        var root = Path.Combine(Path.GetTempPath(), $"DeepPurge_SvcStart_{Guid.NewGuid():N}");
        try
        {
            using var ledger = AdministrativeMutationLedger.UsePathForTests(Path.Combine(root, "mutations.jsonl"));
            var history = new ServiceStartHistory(root, requireTrustedAcl: false);
            var sc = new FakeServiceStart(new ServiceStartConfig(start, delayed));
            var entry = new ServiceEntry { Name = "DeepPurgeTestSvc" };

            var disabled = ServiceScanner.DisableServiceDetailed(entry, dryRun: false, sc, history);
            Assert.Equal(AdministrativeMutationOutcome.Changed, disabled.Outcome);
            Assert.Equal(4, sc.Current.Start);
            Assert.Contains(expectedToken, disabled.RollbackData);

            var enabled = ServiceScanner.EnableServiceDetailed(entry, dryRun: false, sc, history);
            Assert.Equal(AdministrativeMutationOutcome.Changed, enabled.Outcome);
            Assert.Equal(new[] { "disabled", expectedToken }, sc.Tokens);
            Assert.True(sc.Current.Matches(new ServiceStartConfig(start, delayed)));
            Assert.Equal(expectedDisplay, entry.StartType);
            Assert.False(history.TryGet(entry.Name, out _));

            // Disabled by something else, so there is no record: Automatic, as before.
            sc.Current = ServiceStartConfig.Disabled;
            ServiceScanner.EnableServiceDetailed(entry, dryRun: false, sc, history);
            Assert.Equal("auto", sc.Tokens[^1]);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_history_file_that_cannot_be_read_is_set_aside_before_a_new_record_replaces_it()
    {
        var root = Path.Combine(Path.GetTempPath(), $"DeepPurge_SvcStart_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "prior-start.json"), "{ not json");
            var history = new ServiceStartHistory(root, requireTrustedAcl: false);

            history.Record("DeepPurgeTestSvc", new ServiceStartConfig(3, false));

            Assert.Equal("{ not json", File.ReadAllText(Path.Combine(root, "prior-start.unreadable.json")));
            Assert.True(history.TryGet("DeepPurgeTestSvc", out var saved));
            Assert.Equal(3, saved.Start);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
