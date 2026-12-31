#requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
Import-Module (Join-Path $root 'tools/signing/OfflineUnsignedBeta.psm1') -Force
$offlineModule = Get-Module -Name OfflineUnsignedBeta
$allowlistPath = Join-Path $root 'tools/signing/OfflineNuGetAllowlist.json'
$checkedIn = Get-Content -LiteralPath $allowlistPath -Raw | ConvertFrom-Json -AsHashtable
$dotnetCommand = Get-Command dotnet -ErrorAction Stop
$dotnetRoot = Split-Path -Parent $dotnetCommand.Source
$hashProvider = Get-OfflineNuGetHashProvider -DotNetRoot $dotnetRoot -DotNetVersion ([string]$checkedIn.hashProvider.sdkVersion) -Allowlist $checkedIn
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('hostagent-nuget-version-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $fixtureRoot
$passed = 0
function Assert-VersionCase([bool]$Condition, [string]$Name) {
    if (-not $Condition) { throw ('offline_nuget_version_range:' + $Name) }
    $script:passed++
    Write-Output ('PASS ' + $Name)
}
function New-VersionFixture([string]$Path, [string]$Version) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $false)
    try {
        $entry = $archive.CreateEntry('sample.package.nuspec')
        $entryStream = $entry.Open()
        try {
            $xml = '<package><metadata><id>sample.package</id><version>' + $Version + '</version></metadata></package>'
            $bytes = [Text.Encoding]::UTF8.GetBytes($xml)
            $entryStream.Write($bytes, 0, $bytes.Length)
        } finally { $entryStream.Dispose() }
    } finally { $archive.Dispose(); $stream.Dispose() }
}
function Get-FixturePin([string]$Path, [string]$Version) {
    $hashes = Get-OfflineNuGetPackageHashes -LiteralPath $Path -HashProvider $hashProvider
    return [ordered]@{
        id = 'sample.package'; version = $Version
        archiveSha256 = $hashes.ArchiveSha256; archiveSha512 = $hashes.ArchiveSha512
        nugetContentHash = $hashes.NuGetContentHash
    }
}
function Get-FixtureAllowlist([System.Collections.IDictionary[]]$Pins) {
    return [ordered]@{ format = 2; feed = 'https://api.nuget.org/v3/index.json'; hashProvider = $checkedIn.hashProvider; packages = @($Pins) }
}
try {
    foreach ($version in @('1.2.3', '1.2.3-preview.4', '10.0.19041.57')) {
        $caseRoot = Join-Path $fixtureRoot ([guid]::NewGuid().ToString('N'))
        $null = New-Item -ItemType Directory -Path $caseRoot
        $package = Join-Path $caseRoot 'sample.package.nupkg'
        New-VersionFixture -Path $package -Version $version
        $identity = & $offlineModule { param($Path) Get-OfflineNupkgIdentity -LiteralPath $Path } $package
        try {
            Assert-VersionCase ($identity.Version -ceq $version) ('nuspec_identity_' + $version)
        } finally { $identity.Archive.Dispose() }
        $pin = Get-FixturePin -Path $package -Version $version
        $inventory = Assert-OfflineNuGetSource -LiteralPath $caseRoot -Allowlist (Get-FixtureAllowlist -Pins @($pin)) -HashProvider $hashProvider
        Assert-VersionCase ($inventory.PackageCount -eq 1 -and $inventory.Packages[0].version -ceq $version) ('allowlist_accepts_' + $version)
        Remove-Item -LiteralPath $caseRoot -Recurse -Force
    }

    $invalidRoot = Join-Path $fixtureRoot 'invalid'
    $null = New-Item -ItemType Directory -Path $invalidRoot
    $invalidPackage = Join-Path $invalidRoot 'sample.package.nupkg'
    New-VersionFixture -Path $invalidPackage -Version '1.2.3.4.5'
    $identityRejected = $false
    try { $null = & $offlineModule { param($Path) Get-OfflineNupkgIdentity -LiteralPath $Path } $invalidPackage }
    catch { $identityRejected = $_.Exception.Message -ceq 'beta_offline_nupkg_identity_invalid' }
    Assert-VersionCase $identityRejected 'nuspec_rejects_five_numeric_components'
    $syntacticallyValidPin = [ordered]@{ id = 'sample.package'; version = '1.2.3.4.5'; archiveSha256 = 'A' * 64; archiveSha512 = [Convert]::ToBase64String([byte[]]::new(64)); nugetContentHash = [Convert]::ToBase64String([byte[]]::new(64)) }
    $allowlistRejected = $false
    try { $null = Assert-OfflineNuGetSource -LiteralPath $invalidRoot -Allowlist (Get-FixtureAllowlist -Pins @($syntacticallyValidPin)) -HashProvider $hashProvider }
    catch { $allowlistRejected = $_.Exception.Message -ceq 'beta_offline_nuget_allowlist_invalid' }
    Assert-VersionCase $allowlistRejected 'allowlist_rejects_five_numeric_components'

    $mismatchRoot = Join-Path $fixtureRoot 'hash-mismatch'
    $null = New-Item -ItemType Directory -Path $mismatchRoot
    $mismatchPackage = Join-Path $mismatchRoot 'sample.package.nupkg'
    New-VersionFixture -Path $mismatchPackage -Version '10.0.19041.57'
    $badPin = Get-FixturePin -Path $mismatchPackage -Version '10.0.19041.57'
    $badPin.archiveSha256 = '0' * 64
    $hashRejected = $false
    try { $null = Assert-OfflineNuGetSource -LiteralPath $mismatchRoot -Allowlist (Get-FixtureAllowlist -Pins @($badPin)) -HashProvider $hashProvider }
    catch { $hashRejected = $_.Exception.Message -ceq 'beta_offline_nuget_hash_mismatch' }
    Assert-VersionCase $hashRejected 'four_component_version_retains_archive_hash_enforcement'
    $wrongVersionPin = Get-FixturePin -Path $mismatchPackage -Version '10.0.19041.58'
    $versionRejected = $false
    try { Assert-OfflineNupkg -LiteralPath $mismatchPackage -Pin $wrongVersionPin }
    catch { $versionRejected = $_.Exception.Message -ceq 'beta_dependency_hash_mismatch' }
    Assert-VersionCase $versionRejected 'four_component_version_retains_exact_pin_matching'
} finally {
    if (Test-Path -LiteralPath $fixtureRoot) { Remove-Item -LiteralPath $fixtureRoot -Recurse -Force }
    Remove-Module OfflineUnsignedBeta -ErrorAction SilentlyContinue
}
Write-Output ("RESULT passed=$passed failed=0")
