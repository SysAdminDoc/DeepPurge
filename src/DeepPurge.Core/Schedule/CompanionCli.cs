using DeepPurge.Core.App;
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
    private readonly Func<string?> _portableDataFolder;

    internal CompanionCli(
        ScheduledExecutableStore store,
        Func<ExternalProcessCommand, CancellationToken, Task<ExternalProcessResult>> launch,
        Func<string?>? portableDataFolder = null)
    {
        _store = store;
        _launch = launch;
        _portableDataFolder = portableDataFolder ?? (() => null);
    }

    public static CompanionCli Production { get; } = new(
        ScheduledExecutableStore.Production,
        (command, ct) => ExternalProcessRunner.RunAsync(command, outputProgress: null, ct),
        () => DataPaths.IsPortable ? DataPaths.Root : null);

    /// <summary>
    /// Verifies <paramref name="sourceCliPath"/> and runs the protected copy.
    /// Throws <see cref="InvalidOperationException"/> with a readable reason
    /// when the CLI or one of its DLLs doesn't match this build. From a
    /// portable install the copy starts in its Data folder with
    /// <see cref="ScheduleManager.PortableDataFlag"/>, as scheduled jobs do,
    /// since it has no portable marker beside it.
    /// </summary>
    public async Task<ExternalProcessResult> RunVerifiedAsync(
        string sourceCliPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var artifact = await Task.Run(() => _store.Install(sourceCliPath), ct)
            .ConfigureAwait(false);
        var dataFolder = _portableDataFolder();
        var portable = !string.IsNullOrWhiteSpace(dataFolder);
        return await _launch(
            new ExternalProcessCommand(artifact.Path)
            {
                Arguments = portable ? [.. arguments, ScheduleManager.PortableDataFlag] : arguments,
                WorkingDirectory = portable ? Path.GetFullPath(dataFolder!) : null,
                Timeout = timeout,
                RedactAbsolutePaths = true,
            },
            ct).ConfigureAwait(false);
    }
}
