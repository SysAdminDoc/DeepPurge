using System.Runtime.CompilerServices;
using DeepPurge.Core.App;

namespace DeepPurge.Tests;

/// <summary>
/// Points DeepPurge's data folder at a throwaway portable layout before any
/// test runs. Many tests delete through the real pipeline, which records each
/// delete in the Deletion Recovery log and reads settings from the data
/// folder; without this, every test run landed in the developer's own
/// recovery history and read their saved settings.
/// </summary>
internal static class TestDataFolder
{
    internal static string Install { get; private set; } = "";

    // CA2255 warns libraries off module initializers; a test assembly is the
    // one place one belongs, since it must run before any data path is read.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Redirect()
    {
        Install = Path.Combine(
            Path.GetTempPath(),
            "DeepPurge.Tests",
            $"data-{Environment.ProcessId}-{Guid.NewGuid():N}");
        var data = Path.Combine(Install, "Data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(Install, "DeepPurge.portable"), "Test run data folder.");
        DataPaths.UsePortableDataFolder(data);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Install, recursive: true); }
            catch { /* test cleanup is best effort */ }
        };
    }
}
