# Build a self-contained offline worker from the CPython embeddable distribution and pinned wheels.
[CmdletBinding()]
param(
    [string] $Python = 'python',
    [string] $OutputDirectory,
    [string] $CacheDirectory,
    [switch] $Offline
)
$ErrorActionPreference = 'Stop'
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repository 'artifacts\hf' }
if (-not $CacheDirectory) { $CacheDirectory = Join-Path $repository 'artifacts\hf' }
$null = New-Item -ItemType Directory -Force -Path $OutputDirectory
$null = New-Item -ItemType Directory -Force -Path $CacheDirectory
$embedded = Join-Path $CacheDirectory 'python-3.12.10-embed-amd64.zip'
if (-not (Test-Path -LiteralPath $embedded)) {
    if ($Offline) { throw 'CPython is missing from the offline cache.' }
    Invoke-WebRequest 'https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip' -OutFile $embedded
}
if ((Get-FileHash -LiteralPath $embedded -Algorithm SHA256).Hash -ne
    '4ACBED6DD1C744B0376E3B1CF57CE906F9DC9E95E68824584C8099A63025A3C3') { throw 'Unexpected CPython distribution' }

# Check the publisher before packaging. Never execute the downloaded interpreter during the build.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$executable = Join-Path $OutputDirectory ("verify-python-" + [Guid]::NewGuid().ToString("N") + ".exe")
$archive = [IO.Compression.ZipFile]::OpenRead($embedded)
try {
    [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry("python.exe"), $executable)
    $signature = Get-AuthenticodeSignature -FilePath $executable
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Python Software Foundation') {
        throw 'Invalid CPython signature'
    }
}
finally {
    $archive.Dispose()
    if (Test-Path -LiteralPath $executable) { Remove-Item -LiteralPath $executable }
}

$builder = Join-Path $PSScriptRoot 'package.py'
$options = @('--cache', $CacheDirectory, '--output', $OutputDirectory)
if ($Offline) { $options += '--offline' }
& $Python -B $builder @options
if ($LASTEXITCODE) { throw 'Offline worker packaging failed' }
