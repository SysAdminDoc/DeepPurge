<#
.SYNOPSIS
    DeepPurge Build Script v0.9.4
    Compiles the project into single portable .exe files (GUI + CLI)

.DESCRIPTION
    Requires the pinned .NET 10.0.405 SDK, then builds self-contained
    single-file portable executables. No Visual Studio required.

.NOTES
    Run from the DeepPurge project root directory.
    Output: build\DeepPurge.exe (GUI)  +  build\DeepPurgeCli.exe (CLI)
#>

param(
    [ValidateSet("Release","Debug")]
    [string]$Configuration = "Release",
    [switch]$SkipClean,
    [switch]$OpenOutput,
    # Run the xUnit suite after build, before publish. Release builds
    # run it by default; dev-inner-loop builds can opt out explicitly.
    [switch]$Test,
    [switch]$SkipTests,
    # ── Signing (optional) ──────────────────────────────────────────
    # Pass -Sign to Authenticode-sign both exes and every DLL that ships
    # unsigned; the build fails if anything is left unsigned. Certificate
    # source is auto-detected in this order:
    #   1. -CertPath <.pfx>   + -CertPassword (or $env:DEEPPURGE_CERT_PASSWORD)
    #   2. $env:DEEPPURGE_CERT_PATH + $env:DEEPPURGE_CERT_PASSWORD
    #   3. -CertThumbprint <SHA1> pointing at a cert in CurrentUser\My
    # Only used for official releases — day-to-day dev builds skip signing.
    [switch]$Sign,
    [string]$CertPath,
    [securestring]$CertPassword,
    [string]$CertThumbprint,
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [switch]$ValidateRelease,
    [switch]$ValidateReleaseOnly,
    [switch]$AuditDependenciesOnly,
    [string]$ReleaseChecksumsPath
)

$ErrorActionPreference = "Continue"
$ProjectRoot = $PSScriptRoot
if ([string]::IsNullOrEmpty($ProjectRoot)) { $ProjectRoot = Get-Location }

$BuildDir = Join-Path $ProjectRoot "build"
$SolutionFile = Join-Path $ProjectRoot "DeepPurge.sln"
$AppProject = Join-Path $ProjectRoot "src\DeepPurge.App\DeepPurge.App.csproj"
$CliProject = Join-Path $ProjectRoot "src\DeepPurge.Cli\DeepPurge.Cli.csproj"
$CoreProject = Join-Path $ProjectRoot "src\DeepPurge.Core\DeepPurge.Core.csproj"
$TestsProject = Join-Path $ProjectRoot "tests\DeepPurge.Tests\DeepPurge.Tests.csproj"

Write-Host ""
Write-Host "  ============================================" -ForegroundColor Cyan
Write-Host "    DeepPurge Build Script v0.9.4" -ForegroundColor Cyan
Write-Host "  ============================================" -ForegroundColor Cyan
Write-Host ""

# ── Authenticode signing helper ───────────────────────────────
# Locates signtool.exe and a certificate (in priority order:
#   1. -CertPath + -CertPassword
#   2. env DEEPPURGE_CERT_PATH + DEEPPURGE_CERT_PASSWORD
#   3. -CertThumbprint in CurrentUser\My
# ) then signs each exe with SHA256 + RFC 3161 timestamping. Throws
# on failure so the caller can decide whether to ship unsigned.
function Get-SignTool {
    $candidates = @(
        (Get-Command signtool.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue)
    )
    $sdkRoot = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
    if (Test-Path $sdkRoot) {
        # Prefer the newest SDK build. signtool lives under <version>\<arch>\signtool.exe.
        Get-ChildItem $sdkRoot -Directory | Sort-Object Name -Descending | ForEach-Object {
            $candidates += (Join-Path $_.FullName "x64\signtool.exe")
            $candidates += (Join-Path $_.FullName "x86\signtool.exe")
        }
    }
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { return $c }
    }
    throw "signtool.exe not found. Install the Windows 10/11 SDK."
}

function Invoke-Signing {
    param([string[]]$ExePaths)

    $signtool = Get-SignTool

    # Resolve cert source.
    $pfxPath = $CertPath
    if ([string]::IsNullOrEmpty($pfxPath) -and -not [string]::IsNullOrEmpty($env:DEEPPURGE_CERT_PATH)) {
        $pfxPath = $env:DEEPPURGE_CERT_PATH
    }
    $pfxSecure = $CertPassword
    if (-not $pfxSecure -and -not [string]::IsNullOrEmpty($env:DEEPPURGE_CERT_PASSWORD)) {
        $pfxSecure = ConvertTo-SecureString -String $env:DEEPPURGE_CERT_PASSWORD -AsPlainText -Force
    }

    foreach ($exe in $ExePaths) {
        if (-not (Test-Path $exe)) { continue }

        if (-not [string]::IsNullOrEmpty($pfxPath) -and (Test-Path $pfxPath)) {
            # PFX-file path. signtool accepts the password as plaintext on its
            # command line — we decode from SecureString only right here.
            $pfxPlain = ''
            if ($pfxSecure) {
                $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($pfxSecure)
                try { $pfxPlain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
                finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
            }
            $signArgs = @("sign", "/fd", "SHA256", "/tr", $TimestampUrl, "/td", "SHA256",
                          "/f", $pfxPath)
            if ($pfxPlain) { $signArgs += @("/p", $pfxPlain) }
            $signArgs += $exe
            & $signtool @signArgs
        }
        elseif (-not [string]::IsNullOrEmpty($CertThumbprint)) {
            & $signtool sign /fd SHA256 /tr $TimestampUrl /td SHA256 /sha1 $CertThumbprint $exe
        }
        else {
            throw "No cert source: pass -CertPath + -CertPassword, -CertThumbprint, or set DEEPPURGE_CERT_PATH + DEEPPURGE_CERT_PASSWORD."
        }
        if ($LASTEXITCODE -ne 0) { throw "signtool failed on $exe (exit $LASTEXITCODE)" }

        # Verify the freshly-applied signature.
        & $signtool verify /pa /q $exe
        if ($LASTEXITCODE -ne 0) { throw "signature verify failed on $exe" }
    }
}

# ── Verify the pinned .NET 10 SDK ──────────────────────────────
function Add-ReleaseValidationFailure {
    param(
        [Parameter(Mandatory=$true)][string]$Key,
        [Parameter(Mandatory=$true)][string]$Message
    )

    if ($null -eq $script:ReleaseValidationFailures) {
        $script:ReleaseValidationFailures = [System.Collections.Generic.List[string]]::new()
    }
    $script:ReleaseValidationFailures.Add("${Key}: $Message") | Out-Null
}

function Get-CsprojVersion {
    param(
        [Parameter(Mandatory=$true)][string]$Path,
        [Parameter(Mandatory=$true)][string]$Key
    )

    if (-not (Test-Path $Path)) {
        Add-ReleaseValidationFailure $Key "file is missing"
        return $null
    }

    try {
        [xml]$projectXml = Get-Content $Path -Raw
        $version = $projectXml.Project.PropertyGroup |
            ForEach-Object { $_.Version } |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
            Select-Object -First 1
        if ([string]::IsNullOrWhiteSpace($version)) {
            Add-ReleaseValidationFailure $Key "Version is missing"
            return $null
        }
        return $version.Trim()
    } catch {
        Add-ReleaseValidationFailure $Key "could not parse project XML: $_"
        return $null
    }
}

function Assert-ReleaseValue {
    param(
        [Parameter(Mandatory=$true)][string]$Key,
        [AllowNull()][string]$Actual,
        [Parameter(Mandatory=$true)][string]$Expected
    )

    if ($Actual -ne $Expected) {
        Add-ReleaseValidationFailure $Key "expected '$Expected', found '$Actual'"
    }
}

function Assert-NoReleasePlaceholders {
    param(
        [Parameter(Mandatory=$true)][string]$Path,
        [Parameter(Mandatory=$true)][string]$Content
    )

    $lines = $Content -split "\r?\n"
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match "PLACEHOLDER|REPLACE_WITH|<<") {
            Add-ReleaseValidationFailure "${Path}:$($i + 1)" "release placeholder remains"
        }
    }
}

function Get-ReleaseChecksumPath {
    if (-not [string]::IsNullOrWhiteSpace($ReleaseChecksumsPath)) {
        $resolved = Resolve-Path $ReleaseChecksumsPath -ErrorAction SilentlyContinue
        if ($resolved) { return $resolved.Path }
        return $ReleaseChecksumsPath
    }
    return (Join-Path $BuildDir "SHA256SUMS.txt")
}

function Read-ReleaseChecksums {
    param([Parameter(Mandatory=$true)][string]$Path)

    $checksums = @{}
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path $Path)) {
        Add-ReleaseValidationFailure "SHA256SUMS.txt" "checksum file is missing at '$Path'"
        return $checksums
    }

    $lineNumber = 0
    foreach ($line in Get-Content $Path) {
        $lineNumber++
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($line -notmatch "^(?<hash>[A-Fa-f0-9]{64})\s+\*?(?<name>[^\\/:*?`"<>|\r\n]+)$") {
            Add-ReleaseValidationFailure "${Path}:$lineNumber" "expected '<64-char sha256>  <asset name>'"
            continue
        }
        $checksums[$matches.name.Trim()] = $matches.hash.ToUpperInvariant()
    }

    if ($checksums.Count -eq 0) {
        Add-ReleaseValidationFailure "SHA256SUMS.txt" "checksum file contains no assets"
    }

    return $checksums
}

function Get-FileSha256Hex {
    param([Parameter(Mandatory=$true)][string]$Path)

    $stream = [IO.File]::OpenRead($Path)
    try {
        $sha256 = [Security.Cryptography.SHA256]::Create()
        try {
            return ([BitConverter]::ToString($sha256.ComputeHash($stream))).Replace("-", "").ToUpperInvariant()
        } finally {
            $sha256.Dispose()
        }
    } finally {
        $stream.Dispose()
    }
}

function Write-Sha256Sums {
    param([Parameter(Mandatory=$true)][string[]]$ArtifactPaths)

    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($artifact in $ArtifactPaths) {
        if (-not (Test-Path $artifact)) {
            Add-ReleaseValidationFailure $artifact "release artifact is missing"
            continue
        }
        $hash = Get-FileSha256Hex $artifact
        $name = Split-Path $artifact -Leaf
        $lines.Add("$hash  $name") | Out-Null
    }

    $checksumPath = Join-Path $BuildDir "SHA256SUMS.txt"
    Set-Content -Path $checksumPath -Value $lines -Encoding ASCII
    Write-Host "  [OK] SHA256SUMS.txt generated" -ForegroundColor Green
    return $checksumPath
}

function Get-ReleaseAssetName {
    param([Parameter(Mandatory=$true)][string]$Url)

    $cleanUrl = ($Url -split "#", 2)[0]
    try {
        return [Uri]::UnescapeDataString(([Uri]$cleanUrl).Segments[-1])
    } catch {
        return [IO.Path]::GetFileName($cleanUrl)
    }
}

function Assert-ReleaseAsset {
    param(
        [Parameter(Mandatory=$true)][string]$Key,
        [Parameter(Mandatory=$true)][string]$Url,
        [Parameter(Mandatory=$true)][string]$ManifestHash,
        [Parameter(Mandatory=$true)][hashtable]$Checksums,
        [Parameter(Mandatory=$true)][string]$Version
    )

    $expectedPrefix = "https://github.com/SysAdminDoc/DeepPurge/releases/download/v$Version/"
    if (-not $Url.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        Add-ReleaseValidationFailure $Key "release URL must start with '$expectedPrefix'"
    }

    $assetName = Get-ReleaseAssetName $Url
    if ([string]::IsNullOrWhiteSpace($assetName)) {
        Add-ReleaseValidationFailure $Key "could not resolve asset name from URL"
        return
    }

    if (-not $Checksums.ContainsKey($assetName)) {
        Add-ReleaseValidationFailure $Key "asset '$assetName' is missing from SHA256SUMS.txt"
        return
    }

    $expectedHash = $Checksums[$assetName]
    if ($ManifestHash.ToUpperInvariant() -ne $expectedHash) {
        Add-ReleaseValidationFailure $Key "hash for '$assetName' must be '$expectedHash'"
    }
}

function Assert-LocalArtifactsMatchChecksums {
    param([Parameter(Mandatory=$true)][hashtable]$Checksums)

    foreach ($entry in $Checksums.GetEnumerator()) {
        $artifactPath = Join-Path $BuildDir $entry.Key
        if (-not (Test-Path $artifactPath)) {
            Add-ReleaseValidationFailure "build\$($entry.Key)" "checksum entry has no matching local artifact"
            continue
        }

        $actual = Get-FileSha256Hex $artifactPath
        if ($actual -ne $entry.Value) {
            Add-ReleaseValidationFailure "build\$($entry.Key)" "SHA256SUMS.txt has '$($entry.Value)', local file is '$actual'"
        }
    }
}

function Invoke-DocumentationContractValidation {
    Write-Host ""
    Write-Host "  [*] Validating release documentation and capability routes..." -ForegroundColor Yellow

    $docs = @(
        (Join-Path $ProjectRoot "README.md"),
        (Join-Path $ProjectRoot "ARCHITECTURE.md"),
        (Join-Path $ProjectRoot "CONTRIBUTING.md"),
        (Join-Path $ProjectRoot "packaging\README.md")
    )
    $docContents = @{}
    foreach ($docPath in $docs) {
        if (-not (Test-Path $docPath)) {
            Add-ReleaseValidationFailure "documentation:$([IO.Path]::GetFileName($docPath))" "file is missing"
            continue
        }
        $docContents[$docPath] = Get-Content $docPath -Raw
    }

    foreach ($docPath in $docContents.Keys) {
        $docName = [IO.Path]::GetFileName($docPath)
        $docText = $docContents[$docPath]
        if ($docText -match 'Build\.ps1\s+-Test\s+-Sign') {
            Add-ReleaseValidationFailure "documentation:${docName}:command" "stale '-Test -Sign' release command; Release builds run tests by default"
        }
        if ($docText -notmatch 'Build\.ps1\s+-Sign') {
            Add-ReleaseValidationFailure "documentation:${docName}:command" "signed release command is missing"
        }
    }

    $appManifest = Get-Content (Join-Path $ProjectRoot "src\DeepPurge.App\app.manifest") -Raw
    $cliManifest = Get-Content (Join-Path $ProjectRoot "src\DeepPurge.Cli\app.manifest") -Raw
    if ($appManifest -notmatch 'requestedExecutionLevel\s+level="requireAdministrator"') {
        Add-ReleaseValidationFailure "documentation:privilege" "GUI manifest must requireAdministrator"
    }
    if ($cliManifest -notmatch 'requestedExecutionLevel\s+level="asInvoker"') {
        Add-ReleaseValidationFailure "documentation:privilege" "CLI manifest must be asInvoker"
    }
    $readmeText = $docContents[(Join-Path $ProjectRoot "README.md")]
    if ($readmeText -notmatch 'requireAdministrator' -or $readmeText -notmatch 'asInvoker') {
        Add-ReleaseValidationFailure "documentation:privilege" "README must document GUI requireAdministrator and CLI asInvoker posture"
    }

    $xamlPath = Join-Path $ProjectRoot "src\DeepPurge.App\Views\MainWindow.xaml"
    $codeBehindPath = Join-Path $ProjectRoot "src\DeepPurge.App\Views\MainWindow.xaml.cs"
    $cliPath = Join-Path $ProjectRoot "src\DeepPurge.Cli\Program.cs"
    $xaml = Get-Content $xamlPath -Raw
    $codeBehind = Get-Content $codeBehindPath -Raw
    $cli = Get-Content $cliPath -Raw
    foreach ($contract in @(
        @{ Claim = "Health Dashboard"; Tag = "Health"; Element = "panelHealth"; Cli = "health" },
        @{ Claim = "System Slimming"; Tag = "Slimming"; Element = "panelSlimming"; Cli = "slim" },
        @{ Claim = "Expert / Safe mode"; Tag = "Settings"; Element = "panelSettings"; Cli = "settings" }
    )) {
        if ($readmeText -notmatch [regex]::Escape($contract.Claim)) {
            Add-ReleaseValidationFailure "documentation:capability:$($contract.Claim)" "README claim is missing"
        }
        if ($xaml -notmatch [regex]::Escape(('Tag="' + $contract.Tag + '"'))) {
            Add-ReleaseValidationFailure "documentation:capability:$($contract.Claim)" "GUI navigation tag is missing"
        }
        if ($xaml -notmatch [regex]::Escape(('x:Name="' + $contract.Element + '"'))) {
            Add-ReleaseValidationFailure "documentation:capability:$($contract.Claim)" "GUI panel is missing"
        }
        if ($codeBehind -notmatch [regex]::Escape(('case "' + $contract.Tag + '"'))) {
            Add-ReleaseValidationFailure "documentation:capability:$($contract.Claim)" "GUI navigation case is missing"
        }
        if ($cli -notmatch [regex]::Escape(('"' + $contract.Cli + '"'))) {
            Add-ReleaseValidationFailure "documentation:capability:$($contract.Claim)" "CLI route is missing"
        }
    }
    if ($xaml -notmatch 'Tag="Hunter"[^>]*Visibility="[^"]*ExpertMode' -and
        $xaml -notmatch 'ExpertMode[^"]*BoolToVis') {
        Add-ReleaseValidationFailure "documentation:capability:Expert / Safe mode" "Expert mode does not gate advanced navigation"
    }
    if ($cli -notmatch 'health\s+\[--json\]' -or $cli -notmatch 'slim\s+\[--delete\b') {
        Add-ReleaseValidationFailure "documentation:capability:CLI help" "health/slim CLI help routes are missing"
    }

    return $true
}

function Invoke-RuntimePatchValidation {
    # The executables are self-contained, so they ship whatever runtime pack
    # the SDK restored. Fail the release when that pack is behind the latest
    # .NET 10 servicing release.
    Write-Host ""
    Write-Host "  [*] Checking the bundled .NET runtime against the latest 10.0 patch..." -ForegroundColor Yellow

    $releasesUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json"
    $cacheDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "DeepPurge.Build"
    $cachePath = Join-Path $cacheDir "dotnet-10.0-releases.json"
    $latest = $null
    $source = $releasesUrl
    try {
        $content = (Invoke-WebRequest -UseBasicParsing -TimeoutSec 30 -Uri $releasesUrl).Content
        $latest = ($content | ConvertFrom-Json).'latest-runtime'
        New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
        Set-Content -LiteralPath $cachePath -Value $content -Encoding UTF8
    } catch {
        if (Test-Path -LiteralPath $cachePath) {
            $latest = (Get-Content -Raw -LiteralPath $cachePath | ConvertFrom-Json).'latest-runtime'
            $source = "cached copy from $((Get-Item -LiteralPath $cachePath).LastWriteTime.ToString('yyyy-MM-dd')) ($_)"
        }
    }
    if ([string]::IsNullOrWhiteSpace($latest)) {
        Add-ReleaseValidationFailure ".NET runtime patch" "couldn't read $releasesUrl and there is no cached copy"
        return
    }

    $packs = @("Microsoft.NETCore.App.Runtime.win-x64", "Microsoft.WindowsDesktop.App.Runtime.win-x64")
    foreach ($project in @(@{ Name = "DeepPurge.App"; Path = $AppProject }, @{ Name = "DeepPurge.Cli"; Path = $CliProject })) {
        $assetsPath = Join-Path (Join-Path (Split-Path -Parent $project.Path) "obj") "project.assets.json"
        if (-not (Test-Path -LiteralPath $assetsPath)) {
            Add-ReleaseValidationFailure "$($project.Name) runtime pack" "no project.assets.json; restore with --runtime win-x64 first"
            continue
        }
        $assets = Get-Content -Raw -LiteralPath $assetsPath | ConvertFrom-Json
        $downloads = @($assets.project.frameworks.PSObject.Properties | ForEach-Object { $_.Value.downloadDependencies })
        $netCoreFound = $false
        foreach ($pack in $packs) {
            $dependency = $downloads | Where-Object { $_.name -eq $pack } | Select-Object -First 1
            if (-not $dependency) { continue }
            if ($pack -like "Microsoft.NETCore.App.*") { $netCoreFound = $true }
            $version = (($dependency.version -replace '[\[\]\s]', '') -split ',')[0]
            Write-Host "       $($project.Name): $pack $version, latest 10.0 runtime $latest ($source)" -ForegroundColor DarkGray
            if ([version]$version -lt [version]$latest) {
                Add-ReleaseValidationFailure "$($project.Name) runtime pack" "$pack is $version but the latest .NET 10 runtime is $latest; update the SDK in global.json"
            }
        }
        if (-not $netCoreFound) {
            Add-ReleaseValidationFailure "$($project.Name) runtime pack" "project.assets.json lists no Microsoft.NETCore.App runtime pack; restore with --runtime win-x64 first"
        }
    }
}

function Invoke-ReleaseReadinessValidation {
    $script:ReleaseValidationFailures = [System.Collections.Generic.List[string]]::new()

    Write-Host ""
    Write-Host "  [*] Validating release and Scoop manifest..." -ForegroundColor Yellow

    $appVersion = Get-CsprojVersion $AppProject "src/DeepPurge.App/DeepPurge.App.csproj:Version"
    $coreVersion = Get-CsprojVersion $CoreProject "src/DeepPurge.Core/DeepPurge.Core.csproj:Version"
    $cliVersion = Get-CsprojVersion $CliProject "src/DeepPurge.Cli/DeepPurge.Cli.csproj:Version"
    if (-not [string]::IsNullOrWhiteSpace($appVersion)) {
        Assert-ReleaseValue "src/DeepPurge.Core/DeepPurge.Core.csproj:Version" $coreVersion $appVersion
        Assert-ReleaseValue "src/DeepPurge.Cli/DeepPurge.Cli.csproj:Version" $cliVersion $appVersion
    }

    $readmePath = Join-Path $ProjectRoot "README.md"
    $readme = if (Test-Path $readmePath) { Get-Content $readmePath -Raw } else { "" }
    if ($readme -match "version-v(?<version>\d+\.\d+\.\d+)") {
        Assert-ReleaseValue "README.md:version badge" $matches.version $appVersion
    } else {
        Add-ReleaseValidationFailure "README.md:version badge" "version badge is missing"
    }
    if ($readme -match "(?m)^# DeepPurge v(?<version>\d+\.\d+\.\d+)") {
        Assert-ReleaseValue "README.md:heading version" $matches.version $appVersion
    } else {
        Add-ReleaseValidationFailure "README.md:heading version" "version heading is missing"
    }

    $changelogPath = Join-Path $ProjectRoot "CHANGELOG.md"
    $changelog = if (Test-Path $changelogPath) { Get-Content $changelogPath -Raw } else { "" }
    if ($changelog -notmatch ("(?m)^## \[v?" + [regex]::Escape($appVersion) + "\]")) {
        Add-ReleaseValidationFailure "CHANGELOG.md:version heading" "current version heading is missing"
    }

    $buildScript = Get-Content (Join-Path $ProjectRoot "Build.ps1") -Raw
    if ($buildScript -match "Build Script v(?<version>\d+\.\d+\.\d+)") {
        Assert-ReleaseValue "Build.ps1:Build Script version" $matches.version $appVersion
    } else {
        Add-ReleaseValidationFailure "Build.ps1:Build Script version" "script version banner is missing"
    }

    $buildBatPath = Join-Path $ProjectRoot "BUILD.bat"
    $buildBat = if (Test-Path $buildBatPath) { Get-Content $buildBatPath -Raw } else { "" }
    if ($buildBat -match "Builder v(?<version>\d+\.\d+\.\d+)") {
        Assert-ReleaseValue "BUILD.bat:title version" $matches.version $appVersion
    } else {
        Add-ReleaseValidationFailure "BUILD.bat:title version" "title version is missing"
    }

    $checksumPath = Get-ReleaseChecksumPath
    $checksums = Read-ReleaseChecksums $checksumPath
    if ([string]::IsNullOrWhiteSpace($ReleaseChecksumsPath)) {
        Assert-LocalArtifactsMatchChecksums $checksums
    }

    $scoopPath = Join-Path $ProjectRoot "packaging\scoop\deeppurge.json"
    if (Test-Path $scoopPath) {
        $scoopContent = Get-Content $scoopPath -Raw
        Assert-NoReleasePlaceholders "packaging/scoop/deeppurge.json" $scoopContent
        try {
            $scoop = $scoopContent | ConvertFrom-Json
            Assert-ReleaseValue "packaging/scoop/deeppurge.json:version" $scoop.version $appVersion
            $expectedHashUrl = 'https://github.com/SysAdminDoc/DeepPurge/releases/download/v$version/SHA256SUMS.txt'
            Assert-ReleaseValue "packaging/scoop/deeppurge.json:autoupdate.hash.url" $scoop.autoupdate.hash.url $expectedHashUrl

            foreach ($arch in $scoop.architecture.PSObject.Properties) {
                $urls = @($arch.Value.url)
                $hashes = @($arch.Value.hash)
                if ($urls.Count -ne $hashes.Count) {
                    Add-ReleaseValidationFailure "packaging/scoop/deeppurge.json:architecture.$($arch.Name)" "url count ($($urls.Count)) does not match hash count ($($hashes.Count))"
                    continue
                }
                for ($i = 0; $i -lt $urls.Count; $i++) {
                    Assert-ReleaseAsset "packaging/scoop/deeppurge.json:architecture.$($arch.Name).hash[$i]" $urls[$i] $hashes[$i] $checksums $appVersion
                }
            }
        } catch {
            Add-ReleaseValidationFailure "packaging/scoop/deeppurge.json" "could not parse JSON: $_"
        }
    } else {
        Add-ReleaseValidationFailure "packaging/scoop/deeppurge.json" "file is missing"
    }

    if (-not (Invoke-DependencyAuditValidation)) {
        Add-ReleaseValidationFailure "NuGet dependency audit" "project-level dependency audit failed"
    }
    Invoke-RuntimePatchValidation
    Invoke-DocumentationContractValidation | Out-Null

    if ($script:ReleaseValidationFailures.Count -gt 0) {
        Write-Host "  [ERROR] Release readiness validation failed:" -ForegroundColor Red
        foreach ($failure in $script:ReleaseValidationFailures) {
            Write-Host "       - $failure" -ForegroundColor Red
        }
        return $false
    }

    Write-Host "  [OK] Release readiness validation passed" -ForegroundColor Green
    return $true
}

function Add-DependencyAuditFailure {
    param(
        [Parameter(Mandatory=$true)][string]$Key,
        [Parameter(Mandatory=$true)][string]$Message
    )

    if ($null -eq $script:DependencyAuditFailures) {
        $script:DependencyAuditFailures = [System.Collections.Generic.List[string]]::new()
    }
    $script:DependencyAuditFailures.Add("${Key}: $Message") | Out-Null
}

function Invoke-DependencyAuditCommand {
    param(
        [Parameter(Mandatory=$true)][string]$ProjectName,
        [Parameter(Mandatory=$true)][string]$AuditName,
        [Parameter(Mandatory=$true)][string[]]$Arguments,
        [Parameter(Mandatory=$true)][string]$SuccessText,
        [Parameter(Mandatory=$true)][string]$FailureMessage,
        [switch]$AdvisoryOnly
    )

    $output = & $script:DotNetExe @Arguments 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) {
        Add-DependencyAuditFailure "$ProjectName $AuditName" "command failed with exit $LASTEXITCODE`n$output"
        return
    }

    if ($output -notmatch [regex]::Escape($SuccessText)) {
        if ($AdvisoryOnly) {
            Write-Host "  [WARN] $ProjectName $AuditName advisory:`n$output" -ForegroundColor Yellow
            return
        }
        Add-DependencyAuditFailure "$ProjectName $AuditName" "$FailureMessage`n$output"
    }
}

function Invoke-DependencyAuditValidation {
    $script:DependencyAuditFailures = [System.Collections.Generic.List[string]]::new()

    Write-Host ""
    Write-Host "  [*] Auditing NuGet dependencies project-by-project..." -ForegroundColor Yellow

    $projects = @(
        @{ Name = "DeepPurge.Core";  Path = $CoreProject  },
        @{ Name = "DeepPurge.App";   Path = $AppProject   },
        @{ Name = "DeepPurge.Cli";   Path = $CliProject   },
        @{ Name = "DeepPurge.Tests"; Path = $TestsProject }
    )

    foreach ($project in $projects) {
        if (-not (Test-Path $project.Path)) {
            Add-DependencyAuditFailure $project.Name "project file is missing at '$($project.Path)'"
            continue
        }

        Invoke-DependencyAuditCommand `
            -ProjectName $project.Name `
            -AuditName "outdated" `
            -Arguments @("list", $project.Path, "package", "--outdated", "--no-restore") `
            -SuccessText "has no updates" `
            -FailureMessage "outdated packages found" `
            -AdvisoryOnly

        Invoke-DependencyAuditCommand `
            -ProjectName $project.Name `
            -AuditName "vulnerable" `
            -Arguments @("list", $project.Path, "package", "--vulnerable", "--include-transitive", "--no-restore") `
            -SuccessText "has no vulnerable packages" `
            -FailureMessage "vulnerable packages found"
    }

    if ($script:DependencyAuditFailures.Count -gt 0) {
        Write-Host "  [ERROR] NuGet dependency audit failed:" -ForegroundColor Red
        foreach ($failure in $script:DependencyAuditFailures) {
            Write-Host "       - $failure" -ForegroundColor Red
        }
        return $false
    }

    Write-Host "  [OK] NuGet dependency audit passed" -ForegroundColor Green
    return $true
}

function Invoke-BuildInputValidation {
    $failures = [System.Collections.Generic.List[string]]::new()
    $globalJsonPath = Join-Path $ProjectRoot "global.json"
    $propsPath = Join-Path $ProjectRoot "Directory.Build.props"
    $nugetPath = Join-Path $ProjectRoot "NuGet.Config"

    if (-not (Test-Path $globalJsonPath)) {
        $failures.Add("global.json is missing") | Out-Null
    } else {
        try {
            $globalJson = Get-Content $globalJsonPath -Raw | ConvertFrom-Json
            if ($globalJson.sdk.version -ne "10.0.405" -or
                $globalJson.sdk.rollForward -ne "disable" -or
                $globalJson.sdk.allowPrerelease -ne $false) {
                $failures.Add("global.json must pin SDK 10.0.405 with rollForward=disable and allowPrerelease=false") | Out-Null
            }
        } catch {
            $failures.Add("global.json could not be parsed: $_") | Out-Null
        }
    }

    if (-not (Test-Path $propsPath) -or
        (Get-Content $propsPath -Raw) -notmatch "<RestoreLockedMode>true</RestoreLockedMode>") {
        $failures.Add("Directory.Build.props must enable RestoreLockedMode") | Out-Null
    }
    if (-not (Test-Path $nugetPath)) {
        $failures.Add("NuGet.Config is missing") | Out-Null
    }
    foreach ($lockPath in @(
        (Join-Path $ProjectRoot "src\DeepPurge.Core\packages.lock.json"),
        (Join-Path $ProjectRoot "src\DeepPurge.App\packages.lock.json"),
        (Join-Path $ProjectRoot "src\DeepPurge.Cli\packages.lock.json"),
        (Join-Path $ProjectRoot "tests\DeepPurge.Tests\packages.lock.json"))) {
        if (-not (Test-Path $lockPath)) { $failures.Add("package lock is missing: $lockPath") | Out-Null }
    }

    if ($failures.Count -gt 0) {
        Write-Host "  [ERROR] Build input validation failed:" -ForegroundColor Red
        foreach ($failure in $failures) { Write-Host "       - $failure" -ForegroundColor Red }
        return $false
    }
    Write-Host "  [OK] Pinned SDK, locked restore, source map, and lock files validated" -ForegroundColor Green
    return $true
}

function Find-DotNet {
    # Check common locations. global.json below this script pins the exact
    # SDK feature band and disables roll-forward.
    $candidates = @(
        (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
        "$env:ProgramFiles\dotnet\dotnet.exe",
        "$env:LOCALAPPDATA\dotnet\dotnet.exe",
        "$env:USERPROFILE\.dotnet\dotnet.exe"
    ) | Where-Object { $_ -and (Test-Path $_ -ErrorAction SilentlyContinue) }

    Push-Location $ProjectRoot
    try {
        foreach ($path in $candidates) {
            try {
                $output = (& $path --version 2>&1 | Out-String).Trim()
                if ($output -eq "10.0.405") { return $path }
            } catch { }
        }
        return $null
    } finally {
        Pop-Location
    }
}

function Confirm-DotNetSDK {
    $dotnetPath = Find-DotNet
    if ($dotnetPath) {
        try {
            Push-Location $ProjectRoot
            try {
                $version = (& $dotnetPath --version 2>&1 | Out-String).Trim()
            } finally {
                Pop-Location
            }
            if ($version -eq "10.0.405") {
                Write-Host "  [OK] .NET SDK $version found at: $dotnetPath" -ForegroundColor Green
                $script:DotNetExe = $dotnetPath
                return
            }
            Write-Host "  [ERROR] global.json requires .NET SDK 10.0.405, found '$version'." -ForegroundColor Red
        } catch { }
    }

    Write-Host "  [ERROR] Required .NET SDK 10.0.405 is not installed." -ForegroundColor Red
    Write-Host "  Install the pinned SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and rerun this build." -ForegroundColor Yellow
    exit 1
}

$script:DotNetExe = "dotnet"
Confirm-DotNetSDK

# Ensure DOTNET_ROOT is set for the SDK to find its runtime packs
$dotnetDir = Split-Path $script:DotNetExe -Parent
$env:DOTNET_ROOT = $dotnetDir
$env:PATH = "$dotnetDir;$env:PATH"
Write-Host "  [*] DOTNET_ROOT = $dotnetDir" -ForegroundColor Gray
Write-Host ""

# ── Validate project files exist ──────────────────────────────
if (-not (Test-Path $SolutionFile)) {
    Write-Host "  [ERROR] Solution file not found: $SolutionFile" -ForegroundColor Red
    Write-Host "  Make sure you're running this from the DeepPurge root folder." -ForegroundColor Yellow
    Write-Host ""
    Read-Host "  Press Enter to exit"
    exit 1
}
if (-not (Test-Path $AppProject)) {
    Write-Host "  [ERROR] App project not found: $AppProject" -ForegroundColor Red
    Read-Host "  Press Enter to exit"
    exit 1
}
if (-not (Test-Path $CliProject)) {
    Write-Host "  [ERROR] CLI project not found: $CliProject" -ForegroundColor Red
    Read-Host "  Press Enter to exit"
    exit 1
}

if (-not (Test-Path $CoreProject)) {
    Write-Host "  [ERROR] Core project not found: $CoreProject" -ForegroundColor Red
    Read-Host "  Press Enter to exit"
    exit 1
}

if (-not (Invoke-BuildInputValidation)) { exit 1 }

if ($ValidateReleaseOnly) {
    if (-not (Invoke-ReleaseReadinessValidation)) { exit 1 }
    exit 0
}

if ($AuditDependenciesOnly) {
    if (-not (Invoke-DependencyAuditValidation)) { exit 1 }
    exit 0
}

# ── Clean ──────────────────────────────────────────────────────
if (-not $SkipClean) {
    Write-Host "  [*] Cleaning previous build artifacts..." -ForegroundColor Yellow
    if (Test-Path $BuildDir) { Remove-Item $BuildDir -Recurse -Force -ErrorAction SilentlyContinue }

    # Aggressively clean ALL bin/obj directories under src/
    $srcDir = Join-Path $ProjectRoot "src"
    if (Test-Path $srcDir) {
        Get-ChildItem -Path $srcDir -Recurse -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -eq 'bin' -or $_.Name -eq 'obj' } |
            ForEach-Object {
                Write-Host "       Removing $($_.FullName)" -ForegroundColor DarkGray
                Remove-Item $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
            }
    }

    # Also run dotnet clean to clear MSBuild caches
    try {
        & $script:DotNetExe clean $SolutionFile --nologo 2>&1 | Out-Null
    } catch { }
    Write-Host "  [OK] Clean complete" -ForegroundColor Green
}

New-Item -ItemType Directory -Path $BuildDir -Force | Out-Null

# ── Verify project files ──────────────────────────────────────
Write-Host "  [*] Verifying project configuration..." -ForegroundColor Yellow
$appCsproj = Join-Path (Join-Path (Join-Path $ProjectRoot "src") "DeepPurge.App") "DeepPurge.App.csproj"
if (Test-Path $appCsproj) {
    $csprojContent = Get-Content $appCsproj -Raw
    if ($csprojContent -match "UseWindowsForms") {
        Write-Host "  [ERROR] App.csproj contains UseWindowsForms - this causes type ambiguity!" -ForegroundColor Red
        Write-Host "         Please re-extract from the latest archive to a CLEAN folder." -ForegroundColor Red
        Read-Host "  Press Enter to exit"
        exit 1
    }
    Write-Host "  [OK] Project files verified" -ForegroundColor Green
}

# ── Restore ────────────────────────────────────────────────────
Write-Host "  [*] Restoring NuGet packages..." -ForegroundColor Yellow
$nugetConfig = Join-Path $ProjectRoot "NuGet.Config"
$restoreArgs = @("restore", $SolutionFile, "--nologo", "--locked-mode", "--ignore-failed-sources", "--runtime", "win-x64", "--source", "https://api.nuget.org/v3/index.json")
if (Test-Path $nugetConfig) { $restoreArgs += @("--configfile", $nugetConfig) }
$restoreOutput = & $script:DotNetExe @restoreArgs 2>&1 | Out-String
if ($LASTEXITCODE -ne 0) {
    Write-Host "  [ERROR] Restore failed:" -ForegroundColor Red
    Write-Host $restoreOutput -ForegroundColor Gray
    Read-Host "  Press Enter to exit"
    exit 1
}
Write-Host "  [OK] Packages restored" -ForegroundColor Green

if ($Configuration -eq "Release") {
    if (-not (Invoke-DependencyAuditValidation)) { exit 1 }
}

# -- Tests (required for Release unless explicitly skipped) ----
$runTests = $Test -or ($Configuration -eq "Release" -and -not $SkipTests)
if ($runTests) {
    Write-Host ""
    Write-Host "  [*] Running test suite..." -ForegroundColor Yellow
    $testProject = Join-Path $ProjectRoot "tests\DeepPurge.Tests\DeepPurge.Tests.csproj"
    if (-not (Test-Path $testProject)) {
        Write-Host "  [!] Test project missing at $testProject - skipping." -ForegroundColor Yellow
    } else {
        & $script:DotNetExe test --project $testProject -c $Configuration --no-restore --verbosity minimal
        if ($LASTEXITCODE -ne 0) {
            Write-Host "  [ERROR] Tests failed - refusing to publish." -ForegroundColor Red
            Read-Host "  Press Enter to exit"
            exit 1
        }
        Write-Host "  [OK] All tests passed" -ForegroundColor Green
    }
}

# ── Build (self-contained, native DLLs beside each exe) ───────
# Self-extraction stays off: the .NET host would unpack the native DLLs into
# the user's %TEMP%, where the desktop user can swap them before an elevated
# start. Each exe embeds the SHA-256 of the DLLs beside it and checks them
# before loading, and the GUI also embeds the final (signed) CLI's hash so it
# can refuse a swapped CLI. That's why the CLI is published and signed first.
Write-Host ""
Write-Host "  [*] Building self-contained executables..." -ForegroundColor Yellow
Write-Host "      Configuration: $Configuration" -ForegroundColor Gray
Write-Host "      Runtime:       win-x64" -ForegroundColor Gray
Write-Host "      Layout:        exe + native DLLs, hash-checked at start" -ForegroundColor Gray
Write-Host ""

$StageDir = Join-Path $BuildDir "staging"
$buildOutput = ""
$publishCommon = @(
    "-c", $Configuration,
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=false",
    "-p:EnableCompressionInSingleFile=true",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "--no-restore",
    "--nologo",
    "--source", "https://api.nuget.org/v3/index.json"
)

function Invoke-StagedPublish {
    param(
        [Parameter(Mandatory=$true)][string]$Project,
        [Parameter(Mandatory=$true)][string]$Output,
        [Parameter(Mandatory=$true)][string]$Label,
        [string[]]$Properties = @()
    )
    if (Test-Path $Output) { Remove-Item $Output -Recurse -Force }
    $script:buildOutput = & $script:DotNetExe publish $Project @publishCommon @Properties --output $Output 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) {
        Write-Host ""
        Write-Host "  [ERROR] $Label build failed!" -ForegroundColor Red
        Write-Host ""
        Write-Host $script:buildOutput -ForegroundColor Gray
        Write-Host ""
        Read-Host "  Press Enter to exit"
        exit 1
    }
}

# name=SHA256 for every DLL in a folder, joined with '|' (';' and ',' would
# split an msbuild -p: value).
function Get-NativeManifest {
    param([Parameter(Mandatory=$true)][string]$Dir)
    $entries = Get-ChildItem $Dir -Filter *.dll -File | Sort-Object Name |
        ForEach-Object { "$($_.Name)=$(Get-FileSha256Hex $_.FullName)" }
    return ($entries -join "|")
}

# With -Sign, every unsigned DLL a publish produces is signed once and the
# signed copy is kept by the hash of the unsigned original. Later publishes
# (the final GUI and CLI folders) get those same signed bytes instead of a
# second signature, whose new timestamp would change the hash again. A DLL
# that already carries a signature (Microsoft's) is left as it is.
$script:SignedNatives = @{}
function Use-SignedNatives {
    param([Parameter(Mandatory=$true)][string]$Dir)
    if (-not $Sign) { return }
    $cache = Join-Path $StageDir "signed-natives"
    foreach ($dll in Get-ChildItem $Dir -Filter *.dll -File) {
        $original = Get-FileSha256Hex $dll.FullName
        if (-not $script:SignedNatives.ContainsKey($original)) {
            if ((Get-AuthenticodeSignature -LiteralPath $dll.FullName).Status -ne 'NotSigned') { continue }
            $slot = Join-Path $cache $original
            New-Item -ItemType Directory -Force -Path $slot | Out-Null
            $signed = Join-Path $slot $dll.Name
            Copy-Item -LiteralPath $dll.FullName -Destination $signed -Force
            try { Invoke-Signing -ExePaths @($signed) }
            catch {
                Write-Host "  [ERROR] Signing $($dll.Name) failed: $_" -ForegroundColor Red
                Read-Host "  Press Enter to exit"
                exit 1
            }
            $script:SignedNatives[$original] = $signed
            Write-Host "  [OK] Signed $($dll.Name)" -ForegroundColor Green
        }
        Copy-Item -LiteralPath $script:SignedNatives[$original] -Destination $dll.FullName -Force
    }
}

# With -Sign, nothing unsigned ships: every exe and DLL in the release folder
# must carry a signature (the build's own, or the vendor's).
function Assert-EveryPeSigned {
    param([Parameter(Mandatory=$true)][string]$Dir)
    if (-not $Sign) { return }
    $unsigned = @(Get-ChildItem $Dir -File | Where-Object { $_.Extension -in '.exe', '.dll' } |
        Where-Object { (Get-AuthenticodeSignature -LiteralPath $_.FullName).Status -eq 'NotSigned' } |
        ForEach-Object Name)
    if ($unsigned.Count -gt 0) {
        Write-Host "  [ERROR] Unsigned files in the release: $($unsigned -join ', ')" -ForegroundColor Red
        Read-Host "  Press Enter to exit"
        exit 1
    }
    Write-Host "  [OK] Every exe and DLL in the release is signed" -ForegroundColor Green
}

# The DLLs come from NuGet packages unchanged, so a first publish gives their
# hashes and a second one embeds them. Both outputs must list the same DLLs.
function Publish-WithNativeManifest {
    param(
        [Parameter(Mandatory=$true)][string]$Project,
        [Parameter(Mandatory=$true)][string]$Name,
        [Parameter(Mandatory=$true)][string]$Label,
        [string[]]$Properties = @()
    )
    $probeDir = Join-Path $StageDir "$Name-probe"
    $finalDir = Join-Path $StageDir $Name
    Invoke-StagedPublish -Project $Project -Output $probeDir -Label $Label -Properties $Properties
    # Signed before hashing: each exe embeds its DLLs' hashes and refuses to
    # start when the bytes differ, so a DLL can't be signed after the fact.
    Use-SignedNatives $probeDir
    $natives = Get-NativeManifest $probeDir
    Remove-Item $probeDir -Recurse -Force
    $withManifest = @($Properties)
    if ($natives) { $withManifest += "-p:DeepPurgeNativeManifest=$natives" }
    Invoke-StagedPublish -Project $Project -Output $finalDir -Label $Label -Properties $withManifest
    Use-SignedNatives $finalDir
    if ((Get-NativeManifest $finalDir) -ne $natives) {
        Write-Host "  [ERROR] $Label native DLLs changed between the two publishes." -ForegroundColor Red
        Read-Host "  Press Enter to exit"
        exit 1
    }
    return @{ Dir = $finalDir; Natives = $natives }
}

# The committed notices name every package the two exes ship. The copy in the
# release also carries the notice files bundled in those exact packages and in
# the runtime packs, so it always matches what shipped. A lockfile package the
# committed file doesn't name stops the build.
function Write-ThirdPartyNotices {
    $sourcePath = Join-Path $ProjectRoot "THIRD-PARTY-NOTICES.txt"
    if (-not (Test-Path -LiteralPath $sourcePath)) { throw "THIRD-PARTY-NOTICES.txt is missing from the repo root." }
    $notices = [IO.File]::ReadAllText($sourcePath)
    $missing = [System.Collections.Generic.List[string]]::new()
    $sources = [System.Collections.Generic.List[object]]::new()
    foreach ($project in @($AppProject, $CliProject)) {
        $projectDir = Split-Path -Parent $project
        $lock = Get-Content -Raw -LiteralPath (Join-Path $projectDir "packages.lock.json") | ConvertFrom-Json
        $assets = Get-Content -Raw -LiteralPath (Join-Path $projectDir "obj\project.assets.json") | ConvertFrom-Json
        $packagesRoot = $assets.project.restore.packagesPath
        foreach ($framework in $lock.dependencies.PSObject.Properties) {
            foreach ($dep in $framework.Value.PSObject.Properties) {
                if ($dep.Value.type -eq "Project" -or -not $dep.Value.resolved) { continue }
                $label = "$($dep.Name) $($dep.Value.resolved)"
                if ($notices -notmatch "(?m)^$([regex]::Escape($label)) \|") { $missing.Add($label) }
                $sources.Add(@{ Label = $label; Dir = Join-Path $packagesRoot "$($dep.Name.ToLowerInvariant())\$($dep.Value.resolved)"; Required = $false })
            }
        }
        $downloads = @($assets.project.frameworks.PSObject.Properties | ForEach-Object { $_.Value.downloadDependencies })
        foreach ($pack in @("Microsoft.NETCore.App.Runtime.win-x64", "Microsoft.WindowsDesktop.App.Runtime.win-x64")) {
            $dependency = $downloads | Where-Object { $_.name -eq $pack } | Select-Object -First 1
            if (-not $dependency) { continue }
            $packVersion = (($dependency.version -replace '[\[\]\s]', '') -split ',')[0]
            $sources.Add(@{
                Label = "$pack $packVersion"
                Dir = Join-Path $packagesRoot "$($pack.ToLowerInvariant())\$packVersion"
                Required = $pack -like "Microsoft.NETCore.App.*"
            })
        }
    }
    if ($missing.Count -gt 0) {
        throw "THIRD-PARTY-NOTICES.txt doesn't list: $(($missing | Sort-Object -Unique) -join ', ')"
    }

    # Many packages ship the same runtime notices file; print each text once.
    $bundled = [ordered]@{}
    foreach ($source in $sources) {
        $files = @()
        if (Test-Path -LiteralPath $source.Dir) {
            $files = @(Get-ChildItem -LiteralPath $source.Dir -File |
                Where-Object { $_.Name -match '^(THIRD-PARTY-NOTICES|ThirdPartyNotices)\.txt$' })
        }
        if ($files.Count -eq 0 -and $source.Required) {
            throw "$($source.Label) has no THIRD-PARTY-NOTICES.TXT in $($source.Dir)"
        }
        foreach ($file in $files) {
            $hash = Get-FileSha256Hex $file.FullName
            if (-not $bundled.Contains($hash)) {
                $bundled[$hash] = @{ Labels = [System.Collections.Generic.List[string]]::new(); Text = [IO.File]::ReadAllText($file.FullName) }
            }
            if (-not $bundled[$hash].Labels.Contains($source.Label)) { $bundled[$hash].Labels.Add($source.Label) }
        }
    }

    $builder = [System.Text.StringBuilder]::new($notices.TrimEnd())
    foreach ($entry in $bundled.Values) {
        $heading = "Notices carried by $($entry.Labels -join ', ')"
        [void]$builder.Append("`n`n`n$heading`n$('=' * [Math]::Min(80, $heading.Length))`n`n")
        [void]$builder.Append(($entry.Text -replace "`r`n", "`n").TrimEnd())
    }
    [void]$builder.Append("`n")
    $outPath = Join-Path $BuildDir "THIRD-PARTY-NOTICES.txt"
    [IO.File]::WriteAllText($outPath, $builder.ToString(), [System.Text.UTF8Encoding]::new($false))
    Write-Host "  [OK] THIRD-PARTY-NOTICES.txt covers every shipped package ($($bundled.Count) bundled notice file(s) appended)" -ForegroundColor Green
    return $outPath
}

function Invoke-OptionalSigning {
    param([Parameter(Mandatory=$true)][string]$Path)
    if (-not $Sign) { return }
    try {
        Invoke-Signing -ExePaths @($Path)
        Write-Host "  [OK] Signed $(Split-Path $Path -Leaf)" -ForegroundColor Green
    } catch {
        # Fatal: the next step hashes these bytes into the GUI, and a
        # release asked to be signed must not ship half signed.
        Write-Host "  [ERROR] Signing failed: $_" -ForegroundColor Red
        Read-Host "  Press Enter to exit"
        exit 1
    }
}

if (-not $Sign) {
    Write-Host "  [i] Skipping signing (-Sign not passed). Release builds should sign." -ForegroundColor DarkGray
}

Write-Host "  [*] Building CLI companion (DeepPurgeCli.exe)..." -ForegroundColor Yellow
$cliStage = Publish-WithNativeManifest -Project $CliProject -Name "cli" -Label "CLI"
$stagedCli = Join-Path $cliStage.Dir "DeepPurgeCli.exe"
Invoke-OptionalSigning $stagedCli
# Hashed after signing: the GUI checks the exact bytes users receive.
$companion = "DeepPurgeCli.exe=$(Get-FileSha256Hex $stagedCli)"
if ($cliStage.Natives) { $companion += "|$($cliStage.Natives)" }

Write-Host "  [*] Building GUI (DeepPurge.exe)..." -ForegroundColor Yellow
$guiStage = Publish-WithNativeManifest -Project $AppProject -Name "gui" -Label "GUI" `
    -Properties @("-p:DeepPurgeCompanionManifest=$companion")
Invoke-OptionalSigning (Join-Path $guiStage.Dir "DeepPurge.exe")

# One flat folder with both exes and every DLL. A DLL both exes ship
# (e_sqlite3.dll) must be byte-identical, since each checks its own hash.
Get-ChildItem $BuildDir -Exclude "staging" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
foreach ($stage in @($cliStage, $guiStage)) {
    foreach ($file in Get-ChildItem $stage.Dir -File) {
        $dest = Join-Path $BuildDir $file.Name
        if (Test-Path $dest) {
            if ((Get-FileSha256Hex $dest) -ne (Get-FileSha256Hex $file.FullName)) {
                Write-Host "  [ERROR] $($file.Name) differs between the GUI and CLI builds." -ForegroundColor Red
                Read-Host "  Press Enter to exit"
                exit 1
            }
            continue
        }
        Copy-Item $file.FullName $dest
    }
}
Remove-Item $StageDir -Recurse -Force
Assert-EveryPeSigned $BuildDir

try { $noticesPath = Write-ThirdPartyNotices }
catch {
    Write-Host "  [ERROR] $_" -ForegroundColor Red
    Read-Host "  Press Enter to exit"
    exit 1
}

$releaseVersion = Get-CsprojVersion $AppProject "src/DeepPurge.App/DeepPurge.App.csproj:Version"
$zipPath = Join-Path $BuildDir "DeepPurge-v$releaseVersion-win-x64.zip"
$payload = @(Get-ChildItem $BuildDir -File |
    Where-Object { $_.Extension -in ".exe", ".dll" -or $_.FullName -eq $noticesPath } |
    Sort-Object Name)
Compress-Archive -Path $payload.FullName -DestinationPath $zipPath -CompressionLevel Optimal -Force

# ── Verify Output ──────────────────────────────────────────────
$exePath = Join-Path $BuildDir "DeepPurge.exe"
$cliPath = Join-Path $BuildDir "DeepPurgeCli.exe"
if (Test-Path $exePath) {
    $guiInfo = Get-Item $exePath
    $guiSizeMB = [math]::Round($guiInfo.Length / 1MB, 1)
    $cliSizeMB = 0
    if (Test-Path $cliPath) { $cliSizeMB = [math]::Round((Get-Item $cliPath).Length / 1MB, 1) }

    $zipSizeMB = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
    # The zip is the download. Each file is listed too, so verify-checksum
    # can check an unzipped copy.
    $checksumPath = Write-Sha256Sums -ArtifactPaths (@($zipPath) + $payload.FullName)
    if ($ValidateRelease) {
        if (-not (Invoke-ReleaseReadinessValidation)) { exit 1 }
    }

    Write-Host ""
    Write-Host "  ============================================" -ForegroundColor Green
    Write-Host "    BUILD SUCCESSFUL" -ForegroundColor Green
    Write-Host "  ============================================" -ForegroundColor Green
    Write-Host ""
    Write-Host "    GUI:      $exePath ($guiSizeMB MB)" -ForegroundColor White
    Write-Host "    CLI:      $cliPath ($cliSizeMB MB)" -ForegroundColor White
    Write-Host "    ZIP:      $zipPath ($zipSizeMB MB)" -ForegroundColor White
    Write-Host "    SHA256:   $checksumPath" -ForegroundColor White
    Write-Host ""
    Write-Host "    Portable: unzip anywhere and run DeepPurge.exe." -ForegroundColor Gray
    Write-Host "    Keep the DLLs beside the exes; each exe checks them at start." -ForegroundColor Gray
    Write-Host "    Requires: Windows 11 x64, or a Windows 10 LTSC/IoT edition .NET 10 supports" -ForegroundColor Gray
    Write-Host "    Must run as: Administrator" -ForegroundColor Gray
    Write-Host ""

    if ($OpenOutput) {
        Start-Process explorer.exe -ArgumentList "/select,`"$exePath`""
    }
}
else {
    Write-Host "  [ERROR] Output exe not found at: $exePath" -ForegroundColor Red
    Write-Host ""
    Write-Host "  Build output:" -ForegroundColor Gray
    Write-Host $buildOutput -ForegroundColor Gray
    Read-Host "  Press Enter to exit"
    exit 1
}
