using DeepPurge.Core.Execution;

namespace DeepPurge.Core.Schedule;

/// <summary>
/// The one way an elevated DeepPurge starts its companion CLI. The CLI and
/// its DLLs are checked against the hashes this build shipped with and copied
/// into the protected store first (the same check scheduling uses), and only
/// that protected copy is launched. A mismatched CLI never starts.
/// </summary>
public sealed class CompanionCli
{
    private readonly ScheduledExecutableStore _store;
    private readonly Func<ExternalProcessCommand, CancellationToken, Task<ExternalProcessResult>> _launch;

    internal CompanionCli(
        ScheduledExecutableStore store,
        Func<ExternalProcessCommand, CancellationToken, Task<ExternalProcessResult>> launch)
    {
        _store = store;
        _launch = launch;
    }

    public static CompanionCli Production { get; } = new(
        ScheduledExecutableStore.Production,
        (command, ct) => ExternalProcessRunner.RunAsync(command, outputProgress: null, ct));

    /// <summary>
    /// Verifies <paramref name="sourceCliPath"/> and runs the protected copy.
    /// Throws <see cref="InvalidOperationException"/> with a readable reason
    /// when the CLI or one of its DLLs doesn't match this build.
    /// </summary>
    public async Task<ExternalProcessResult> RunVerifiedAsync(
        string sourceCliPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var artifact = await Task.Run(() => _store.Install(sourceCliPath), ct)
            .ConfigureAwait(false);
        return await _launch(
            new ExternalProcessCommand(artifact.Path)
            {
                Arguments = arguments,
                Timeout = timeout,
                RedactAbsolutePaths = true,
            },
            ct).ConfigureAwait(false);
    }
}
