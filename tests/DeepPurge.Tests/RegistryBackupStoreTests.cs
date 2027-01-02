using System.Security.Cryptography;
using System.Text;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Safety;
using global::Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

public sealed class RegistryBackupStoreTests : IDisposable
{
    private readonly string _backupRoot = Path.Combine(
        Path.GetTempPath(),
        "DeepPurgeRegistryBackupTests",
        Guid.NewGuid().ToString("N"));
    private readonly string _subKey =
        $@"Software\DeepPurgeTests\backup_{Guid.NewGuid():N}";

    public void Dispose()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(
                _subKey,
                throwOnMissingSubKey: false);
        }
        catch { }
        try
        {
            if (Directory.Exists(_backupRoot))
                Directory.Delete(_backupRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void Bound_document_rejects_metadata_and_scope_tampering()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(_subKey))
        {
            Assert.NotNull(key);
            key.SetValue("RootValue", "root");
            using var child = key.CreateSubKey("Child");
            child.SetValue("ChildValue", new byte[] { 1, 2, 3 });
        }

        Assert.True(RegistryDeletion.TryParseKeyPath(
            $@"HKCU\{_subKey}",
            out var target));
        Assert.Equal(
            RegistryOpenStatus.Opened,
            RegistryNative.TryOpenForKeyDeletion(target, out var chain));

        RegistryObjectSnapshot snapshot;
        using (chain)
            snapshot = RegistryNative.CaptureTree(target, chain!.Target);

        var store = new RegistryBackupStore(
            _backupRoot,
            requireTrustedAcl: false);
        var artifact = store.Create(snapshot);
        Assert.NotNull(artifact);

        var bytes = File.ReadAllBytes(artifact!.BackupPath);
        Assert.Equal(
            artifact.BackupSha256,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());

        var metadata = new RegistryBackupMetadata(
            2,
            artifact.OperationId,
            artifact.Hive,
            artifact.SubKey,
            artifact.ValueName,
            artifact.RegistryView,
            artifact.ObjectIdentity);
        Assert.True(
            RegistryBackupStore.TryValidateRegistryDocument(
                bytes,
                artifact.Hive,
                artifact.SubKey,
                artifact.ValueName,
                metadata,
                out var validReason),
            validReason);

        var wrongMetadata = metadata with { OperationId = Guid.NewGuid().ToString("N") };
        Assert.False(
            RegistryBackupStore.TryValidateRegistryDocument(
                bytes,
                artifact.Hive,
                artifact.SubKey,
                artifact.ValueName,
                wrongMetadata,
                out var metadataReason));
        Assert.Contains("metadata", metadataReason, StringComparison.OrdinalIgnoreCase);

        var document = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        var expectedHeader = $"[HKEY_CURRENT_USER\\{_subKey}]";
        var tamperedDocument = document.Replace(
            expectedHeader,
            "[HKEY_CURRENT_USER\\Software\\OutsideDeepPurgeScope]",
            StringComparison.Ordinal);
        Assert.NotEqual(document, tamperedDocument);
        var preamble = Encoding.Unicode.GetPreamble();
        var body = Encoding.Unicode.GetBytes(tamperedDocument);
        var tamperedBytes = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, tamperedBytes, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, tamperedBytes, preamble.Length, body.Length);

        Assert.False(
            RegistryBackupStore.TryValidateRegistryDocument(
                tamperedBytes,
                artifact.Hive,
                artifact.SubKey,
                artifact.ValueName,
                metadata,
                out var scopeReason));
        Assert.Contains("scope", scopeReason, StringComparison.OrdinalIgnoreCase);
    }

    // A 2026 registry cleaner's restore turned REG_BINARY bytes 0x80 to 0xFF
    // into 0x3F ('?') by passing them through a text encoding. A backup has to
    // give back every byte, including a REG_SZ written without its terminator.
    [Fact]
    public void Backup_and_reg_import_give_back_binary_and_unterminated_string_bytes_exactly()
    {
        var allBytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var unterminated = Encoding.Unicode.GetBytes("no-terminator");
        using (var key = Registry.CurrentUser.CreateSubKey(_subKey))
        {
            key.SetValue("AllBytes", allBytes, RegistryValueKind.Binary);
            Assert.Equal(0, RegSetValueExW(key.Handle, "Unterminated", 0, RegSz, unterminated, unterminated.Length));
        }

        Assert.True(RegistryDeletion.TryParseKeyPath($@"HKCU\{_subKey}", out var target));
        Assert.Equal(RegistryOpenStatus.Opened, RegistryNative.TryOpenForKeyDeletion(target, out var chain));
        RegistryObjectSnapshot snapshot;
        using (chain)
            snapshot = RegistryNative.CaptureTree(target, chain!.Target);
        var artifact = new RegistryBackupStore(_backupRoot, requireTrustedAcl: false).Create(snapshot);
        Assert.NotNull(artifact);

        Registry.CurrentUser.DeleteSubKeyTree(_subKey);
        var import = DeepPurge.Core.Execution.ExternalProcessRunner.Run(
            new DeepPurge.Core.Execution.ExternalProcessCommand(Path.Combine(Environment.SystemDirectory, "reg.exe"))
            {
                Arguments = new[] { "import", artifact!.BackupPath },
                Timeout = TimeSpan.FromSeconds(15),
            });
        Assert.True(import.Success, import.Status.ToString());

        using var restored = Registry.CurrentUser.OpenSubKey(_subKey);
        Assert.NotNull(restored);
        var binary = ReadRaw(restored!, "AllBytes");
        Assert.Equal(RegBinary, binary.Kind);
        Assert.Equal(allBytes, binary.Data);
        var text = ReadRaw(restored!, "Unterminated");
        Assert.Equal(RegSz, text.Kind);
        // The backup holds the exact hex(1) bytes, but reg.exe null-terminates a REG_SZ
        // on import (restore uses reg.exe too). Every string reader stops at that null,
        // so the characters must match and the only extra allowed is one UTF-16 null.
        var expectedTerminated = unterminated.Concat(new byte[] { 0, 0 }).ToArray();
        Assert.True(text.Data.SequenceEqual(unterminated) || text.Data.SequenceEqual(expectedTerminated),
            $"restored {text.Data.Length} bytes, expected the {unterminated.Length} written plus at most a terminator");
    }

    private const int RegSz = 1;
    private const int RegBinary = 3;

    private static (int Kind, byte[] Data) ReadRaw(RegistryKey key, string name)
    {
        var size = 0;
        Assert.Equal(0, RegQueryValueExW(key.Handle, name, IntPtr.Zero, out var kind, null, ref size));
        var data = new byte[size];
        Assert.Equal(0, RegQueryValueExW(key.Handle, name, IntPtr.Zero, out kind, data, ref size));
        return (kind, data[..size]);
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int RegSetValueExW(
        Microsoft.Win32.SafeHandles.SafeRegistryHandle key, string name, int reserved, int type, byte[] data, int size);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        Microsoft.Win32.SafeHandles.SafeRegistryHandle key, string name, IntPtr reserved, out int type, byte[]? data, ref int size);
}
