using DeepPurge.Core.FileSystem;
using Xunit;

namespace DeepPurge.Tests;

public sealed class DevDirectoryScannerTests
{
    [Fact]
    public void Unmarked_build_folder_is_not_listed_but_a_real_node_project_is()
    {
        var root = Path.Combine(Path.GetTempPath(), "dp-dev-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Documents\build with a user's file and no project file beside it.
            var plainBuild = Path.Combine(root, "Documents", "build");
            Directory.CreateDirectory(plainBuild);
            File.WriteAllText(Path.Combine(plainBuild, "thesis.docx"), "draft");

            // A plain env folder without pyvenv.cfg.
            var plainEnv = Path.Combine(root, "Documents", "env");
            Directory.CreateDirectory(plainEnv);
            File.WriteAllText(Path.Combine(plainEnv, "notes.txt"), "keep");

            // A real Node project.
            var project = Path.Combine(root, "code", "site");
            var modules = Path.Combine(project, "node_modules", "left-pad");
            Directory.CreateDirectory(modules);
            File.WriteAllText(Path.Combine(project, "package.json"), "{}");
            File.WriteAllText(Path.Combine(modules, "index.js"), "module.exports = 1;");

            var found = DevDirectoryScanner.Scan(root, TestContext.Current.CancellationToken);

            var listed = Assert.Single(found);
            Assert.Equal(Path.Combine(project, "node_modules"), listed.Path);
            Assert.False(listed.IsSelected);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
