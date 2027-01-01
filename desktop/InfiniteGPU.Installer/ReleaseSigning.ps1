#requires -Version 7.4
using namespace System.IO
using namespace System.Security.Cryptography
using namespace System.Text.Json

[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Initialize','Sign','Verify')][string] $Operation,
    [string] $Directory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$keyName = 'InfiniteGPU.Desktop.Stable.Manifest.v1'
$provider = [CngProvider]::MicrosoftSoftwareKeyStorageProvider
$publicPath = Join-Path $PSScriptRoot 'ReleasePublicKey.txt'
$format = [DSASignatureFormat]::IeeeP1363FixedFieldConcatenation
$hash = [HashAlgorithmName]::SHA256

function Open-InfiniteGpuSigningKey {
    if (!$IsWindows -or ![CngKey]::Exists($keyName, $provider)) {
        throw 'Missing Windows user signing key. Never replace a published key. See desktop/InfiniteGPU.Installer/README.fr.md.'
    }
    $key = [CngKey]::Open($keyName, $provider)
    try { return [ECDsaCng]::new($key) }
    finally { $key.Dispose() }
}

function Read-InfiniteGpuDescriptor([byte[]] $Bytes) {
    $stream = [MemoryStream]::new($Bytes, $false)
    try {
        $json = [JsonDocument]::Parse($stream)
        try {
            $root = $json.RootElement
            $names = @($root.EnumerateObject() | ForEach-Object { $_.Name } | Sort-Object -CaseSensitive)
            if (($names -join ',') -cne 'fileName,sha256,size,version') { throw 'Unexpected release fields.' }
            $version = $root.GetProperty('version').GetString()
            $file = $root.GetProperty('fileName').GetString()
            $size = $root.GetProperty('size').GetInt64()
            $digest = $root.GetProperty('sha256').GetString()
            $v = [version]::Parse($version)
            $expectedFile = "InfiniteGPU.Windows-$($v.ToString(3))-full.nupkg"
            if ($v.ToString(4) -cne $version -or $v.Major -gt 255 -or $v.Minor -gt 255 -or
                $v.Build -gt 65535 -or $v.Revision -gt 65535 -or $size -le 0 -or $size -gt [int]::MaxValue -or
                $file -cne $expectedFile -or $digest -cnotmatch '\A[a-f0-9]{64}\z') {
                throw 'Invalid version, package name, size or digest.'
            }
            return [pscustomobject]@{ FileName = $file; Size = $size; Sha256 = $digest }
        } finally { $json.Dispose() }
    } finally { $stream.Dispose() }
}

if ($Operation -eq 'Initialize') {
    if (!$IsWindows) { throw 'The signing key requires Windows CNG.' }
    if ([File]::Exists($publicPath)) { throw 'A trust anchor already exists. Initialization is disabled.' }
    if (![CngKey]::Exists($keyName, $provider)) {
        $parameters = [CngKeyCreationParameters]::new()
        $parameters.Provider = $provider
        $parameters.KeyUsage = [CngKeyUsages]::Signing
        # The user can back up the key in encrypted form only. Never write a private key to the project.
        $parameters.ExportPolicy = [CngExportPolicies]::AllowExport
        $created = [CngKey]::Create([CngAlgorithm]::ECDsaP256, $keyName, $parameters)
        $created.Dispose()
    }
    $signer = Open-InfiniteGpuSigningKey
    try {
        $public = $signer.ExportSubjectPublicKeyInfo()
        $anchor = [File]::Open($publicPath, [FileMode]::CreateNew, [FileAccess]::Write, [FileShare]::None)
        try {
            $text = [System.Text.Encoding]::ASCII.GetBytes([Convert]::ToBase64String($public) + [Environment]::NewLine)
            $anchor.Write($text, 0, $text.Length)
        } finally { $anchor.Dispose() }
        Write-Output ("Windows user key initialized. Public SPKI SHA-256 " + [Convert]::ToHexString([SHA256]::HashData($public)))
    } finally { $signer.Dispose() }
    return
}

if ([string]::IsNullOrWhiteSpace($Directory)) { throw 'Specify a directory with a verified release.' }
$path = (Resolve-Path -LiteralPath $Directory).ProviderPath
$manifest = 'windows.json'
$descriptor = [FileInfo]::new((Join-Path $path $manifest))
$signatureFile = [FileInfo]::new((Join-Path $path "$manifest.sig"))
if (!$descriptor.Exists -or $descriptor.Length -notin 1..4096 -or $descriptor.Attributes.HasFlag([FileAttributes]::ReparsePoint)) {
    throw 'Invalid release manifest.'
}
$bytes = [File]::ReadAllBytes($descriptor.FullName)
$expected = [File]::ReadAllText($publicPath).Trim()
$verifier = [ECDsa]::Create()
try {
    $spki = [Convert]::FromBase64String($expected)
    $consumed = 0
    $verifier.ImportSubjectPublicKeyInfo($spki, [ref]$consumed)
    if ($consumed -ne $spki.Length -or $verifier.KeySize -ne 256) { throw 'Invalid trust anchor.' }
    if ($Operation -eq 'Verify') {
        if (!$signatureFile.Exists -or $signatureFile.Length -ne 64) { throw 'Missing or invalid signature.' }
        $signature = [File]::ReadAllBytes($signatureFile.FullName)
        if (!$verifier.VerifyData($bytes, $signature, $hash, $format)) { throw 'Invalid release signature.' }
    }
    $package = Read-InfiniteGpuDescriptor $bytes
    $file = [FileInfo]::new((Join-Path $path $package.FileName))
    if (!$file.Exists -or $file.Attributes.HasFlag([FileAttributes]::ReparsePoint) -or $file.Length -ne $package.Size) {
        throw 'Missing or invalid package.'
    }
    $source = $file.OpenRead()
    try {
        if ([Convert]::ToHexString([SHA256]::HashData($source)) -ne $package.Sha256) { throw 'Package digest mismatch.' }
        if ($Operation -eq 'Sign') {
            $signer = Open-InfiniteGpuSigningKey
            try {
                if ([Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) -cne $expected) {
                    throw 'The key does not match the application trust anchor.'
                }
                $signature = $signer.SignData($bytes, $hash, $format)
                if (!$verifier.VerifyData($bytes, $signature, $hash, $format)) { throw 'Signing self-test failed.' }
                $output = $signatureFile.Open([FileMode]::CreateNew, [FileAccess]::Write, [FileShare]::None)
                try { $output.Write($signature, 0, $signature.Length) }
                finally { $output.Dispose() }
            } finally { $signer.Dispose() }
        }
        Write-Output ("$Operation OK for " + $package.FileName)
    } finally { $source.Dispose() }
} finally { $verifier.Dispose() }
