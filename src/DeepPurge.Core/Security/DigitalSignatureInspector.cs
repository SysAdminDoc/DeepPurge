using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace DeepPurge.Core.Security;

/// <summary>
/// Sysinternals-Autoruns-style signature validation using
/// <c>WinVerifyTrust</c> (the same API every AV and Windows itself use).
/// Embedded Authenticode is checked first; a file with no embedded signature
/// is looked up in the system catalogs, which is how most Windows binaries
/// (msiexec, svchost, explorer) are signed. Checks never touch the network:
/// revocation is off and URL retrieval is limited to the local cache.
/// Results are cached by full path so we don't call into CryptoAPI repeatedly.
/// </summary>
public static class DigitalSignatureInspector
{
    private static readonly ConcurrentDictionary<string, SignatureInfo> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static SignatureInfo Inspect(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return SignatureInfo.Unknown;
        if (_cache.TryGetValue(filePath, out var cached)) return cached;

        SignatureInfo info;
        try
        {
            if (!File.Exists(filePath))
            {
                info = SignatureInfo.Missing;
            }
            else
            {
                var (result, subject) = VerifyEmbedded(filePath);
                if (result == TRUST_E_NOSIGNATURE && VerifyCatalog(filePath) is { } catalog)
                    (result, subject) = catalog;
                info = new SignatureInfo(Map(result), result == 0 ? subject : null, filePath);
            }
        }
        catch
        {
            info = SignatureInfo.Unknown;
        }

        _cache[filePath] = info;
        return info;
    }

    public static void ClearCache() => _cache.Clear();

    private static SignatureStatus Map(int result) => result switch
    {
        0 => SignatureStatus.Signed,
        TRUST_E_NOSIGNATURE => SignatureStatus.Unsigned,
        unchecked((int)0x800B010A) => SignatureStatus.ChainInvalid,  // CERT_E_UNTRUSTEDROOT
        unchecked((int)0x800B010C) => SignatureStatus.Revoked,       // TRUST_E_REVOKED
        _ => SignatureStatus.Invalid,
    };

    // ═══════════════════════════════════════════════════════
    //  WinVerifyTrust
    // ═══════════════════════════════════════════════════════

    private static (int Result, string? Subject) VerifyEmbedded(string filePath)
    {
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath,
            hFile = IntPtr.Zero,
            pgKnownSubject = IntPtr.Zero,
        };

        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, ptr, fDeleteOld: false);
            try { return RunWinVerifyTrust(WTD_CHOICE_FILE, ptr); }
            finally { Marshal.DestroyStructure<WINTRUST_FILE_INFO>(ptr); }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>
    /// Finds the system catalog that lists this file's hash and verifies the
    /// file against it. SHA-256 catalogs are tried first, then SHA-1 for older
    /// catalogs. Returns null when no catalog lists the file.
    /// </summary>
    private static (int Result, string? Subject)? VerifyCatalog(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var fileHandle = stream.SafeFileHandle.DangerousGetHandle();
        return VerifyCatalogWith(filePath, fileHandle, "SHA256")
            ?? VerifyCatalogWith(filePath, fileHandle, null);
    }

    private static (int Result, string? Subject)? VerifyCatalogWith(
        string filePath, IntPtr fileHandle, string? hashAlgorithm)
    {
        if (!CryptCATAdminAcquireContext2(out var admin, IntPtr.Zero, hashAlgorithm, IntPtr.Zero, 0))
            return null;

        var catInfo = IntPtr.Zero;
        try
        {
            var hash = new byte[64];
            var hashSize = (uint)hash.Length;
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, fileHandle, ref hashSize, hash, 0) ||
                hashSize == 0 || hashSize > hash.Length)
                return null;

            var previous = IntPtr.Zero;
            catInfo = CryptCATAdminEnumCatalogFromHash(admin, hash, hashSize, 0, ref previous);
            if (catInfo == IntPtr.Zero) return null;

            var catalog = new CATALOG_INFO { cbStruct = (uint)Marshal.SizeOf<CATALOG_INFO>() };
            if (!CryptCATCatalogInfoFromContext(catInfo, ref catalog, 0) ||
                string.IsNullOrEmpty(catalog.wszCatalogFile))
                return null;

            var pinned = GCHandle.Alloc(hash, GCHandleType.Pinned);
            var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_CATALOG_INFO>());
            try
            {
                var member = new WINTRUST_CATALOG_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_CATALOG_INFO>(),
                    dwCatalogVersion = 0,
                    pcwszCatalogFilePath = catalog.wszCatalogFile,
                    pcwszMemberTag = Convert.ToHexString(hash, 0, (int)hashSize),
                    pcwszMemberFilePath = filePath,
                    hMemberFile = fileHandle,
                    pbCalculatedFileHash = pinned.AddrOfPinnedObject(),
                    cbCalculatedFileHash = hashSize,
                    pcCatalogContext = IntPtr.Zero,
                    hCatAdmin = admin,
                };
                Marshal.StructureToPtr(member, ptr, fDeleteOld: false);
                try { return RunWinVerifyTrust(WTD_CHOICE_CATALOG, ptr); }
                finally { Marshal.DestroyStructure<WINTRUST_CATALOG_INFO>(ptr); }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
                pinned.Free();
            }
        }
        finally
        {
            if (catInfo != IntPtr.Zero) CryptCATAdminReleaseCatalogContext(admin, catInfo, 0);
            CryptCATAdminReleaseContext(admin, 0);
        }
    }

    private static (int Result, string? Subject) RunWinVerifyTrust(uint unionChoice, IntPtr union)
    {
        var data = new WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
            pPolicyCallbackData = IntPtr.Zero,
            pSIPClientData = IntPtr.Zero,
            dwUIChoice = WTD_UI_NONE,
            fdwRevocationChecks = WTD_REVOKE_NONE,
            dwUnionChoice = unionChoice,
            pUnion = union,
            dwStateAction = WTD_STATEACTION_VERIFY,
            hWVTStateData = IntPtr.Zero,
            pwszURLReference = null,
            dwProvFlags = WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL,
            dwUIContext = 0,
        };

        var policyGuid = WINTRUST_ACTION_GENERIC_VERIFY_V2;
        var result = WinVerifyTrust(IntPtr.Zero, ref policyGuid, ref data);
        string? subject = null;
        try
        {
            if (result == 0 && data.hWVTStateData != IntPtr.Zero)
                subject = ReadSignerName(data.hWVTStateData);
        }
        finally
        {
            // Always release trust data.
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(IntPtr.Zero, ref policyGuid, ref data);
        }
        return (result, subject);
    }

    /// <summary>
    /// Reads the signer's common name from the verified chain WinVerifyTrust
    /// built, so embedded and catalog signatures name the same way (a catalog
    /// file reports the catalog's signer, usually "Microsoft Windows").
    /// </summary>
    private static string? ReadSignerName(IntPtr stateData)
    {
        try
        {
            var provData = WTHelperProvDataFromStateData(stateData);
            if (provData == IntPtr.Zero) return null;
            var signer = WTHelperGetProvSignerFromChain(provData, 0, false, 0);
            if (signer == IntPtr.Zero) return null;
            var sgnr = Marshal.PtrToStructure<CRYPT_PROVIDER_SGNR>(signer);
            if (sgnr.csCertChain == 0 || sgnr.pasCertChain == IntPtr.Zero) return null;
            var leaf = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT>(sgnr.pasCertChain);
            if (leaf.pCert == IntPtr.Zero) return null;
            using var cert = new X509Certificate2(leaf.pCert);
            var name = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch
        {
            return null;
        }
    }

    // ═══════════════════════════════════════════════════════
    //  P/Invoke — wintrust.dll
    // ═══════════════════════════════════════════════════════

    private const int TRUST_E_NOSIGNATURE = unchecked((int)0x800B0100);
    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_CHOICE_CATALOG = 2;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_REVOCATION_CHECK_NONE = 0x00000010;
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x00001000;

    private static Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 =
        new("{00AAC56B-CD44-11D0-8CC2-00C04FC295EE}");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_CATALOG_INFO
    {
        public uint cbStruct;
        public uint dwCatalogVersion;
        public string pcwszCatalogFilePath;
        public string pcwszMemberTag;
        public string pcwszMemberFilePath;
        public IntPtr hMemberFile;
        public IntPtr pbCalculatedFileHash;
        public uint cbCalculatedFileHash;
        public IntPtr pcCatalogContext;
        public IntPtr hCatAdmin;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pUnion;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public string? pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CATALOG_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string wszCatalogFile;
    }

    /// <summary>Leading fields of CRYPT_PROVIDER_SGNR (only these are read).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_SGNR
    {
        public uint cbStruct;
        public uint sftVerifyAsOfLow;
        public uint sftVerifyAsOfHigh;
        public uint csCertChain;
        public IntPtr pasCertChain;
    }

    /// <summary>Leading fields of CRYPT_PROVIDER_CERT (only these are read).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_CERT
    {
        public uint cbStruct;
        public IntPtr pCert;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext2(
        out IntPtr phCatAdmin, IntPtr pgSubsystem, string? pwszHashAlgorithm,
        IntPtr pStrongHashPolicy, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(
        IntPtr hCatAdmin, IntPtr hFile, ref uint pcbHash, [Out] byte[] pbHash, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CryptCATAdminEnumCatalogFromHash(
        IntPtr hCatAdmin, byte[] pbHash, uint cbHash, uint dwFlags, ref IntPtr phPrevCatInfo);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATCatalogInfoFromContext(IntPtr hCatInfo, ref CATALOG_INFO psCatInfo, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseCatalogContext(IntPtr hCatAdmin, IntPtr hCatInfo, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr pProvData, uint idxSigner, [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner, uint idxCounterSigner);
}

public enum SignatureStatus
{
    Unknown,
    Signed,
    Unsigned,
    Invalid,
    ChainInvalid,
    Revoked,
    Missing,
}

public sealed record SignatureInfo(SignatureStatus Status, string? Subject, string FilePath)
{
    public static SignatureInfo Unknown { get; } = new(SignatureStatus.Unknown, null, "");
    public static SignatureInfo Missing { get; } = new(SignatureStatus.Missing, null, "");

    /// <summary>Short human-readable label for a DataGrid column.</summary>
    public string Display => Status switch
    {
        SignatureStatus.Signed => Subject ?? "Signed",
        SignatureStatus.Unsigned => "Unsigned",
        SignatureStatus.Invalid => "Invalid",
        SignatureStatus.ChainInvalid => "Untrusted",
        SignatureStatus.Revoked => "Revoked",
        SignatureStatus.Missing => "Missing",
        _ => "",
    };

    public bool IsTrusted => Status == SignatureStatus.Signed;
    public bool IsWarning => Status is SignatureStatus.Invalid or SignatureStatus.ChainInvalid or SignatureStatus.Revoked;
    public bool IsMissing => Status == SignatureStatus.Missing;
}
