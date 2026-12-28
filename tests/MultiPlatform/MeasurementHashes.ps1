# PowerShell 7. A manifest uses local, relative paths only and contains no build paths or account data.
function Get-MeasurementHash {
    param([string] $File)
    $stream = [IO.File]::OpenRead($File)
    try { return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
}

function Get-MeasurementRelativePath {
    param([string] $Root, [string] $File)
    $relative = [IO.Path]::GetRelativePath($Root, $File).Replace('\', '/')
    if ([IO.Path]::IsPathRooted($relative) -or $relative -match '^\.\./|[\r\n]') {
        throw 'Measurement input is outside the expected tree.'
    }
    return $relative
}

function Get-MeasurementPackageRoot {
    if ($env:NUGET_PACKAGES) { return [IO.Path]::GetFullPath($env:NUGET_PACKAGES) }
    return Join-Path $HOME '.nuget/packages'
}

function Confirm-MeasurementBuild {
    param([string] $Root, [string] $ArtifactsPath)
    foreach ($item in 'sources','binaries') {
        $base = if ($item -eq 'sources') { $Root } else { $ArtifactsPath }
        $file = Join-Path $ArtifactsPath "$item.sha256"
        $rows = [IO.File]::ReadAllLines($file)
        if (!$rows.Length) { throw "Empty manifest $item." }
        foreach ($row in $rows) {
            if ($row -notmatch '^([A-F0-9]{64})  (.+)$') { throw "Invalid manifest $item." }
            $hash = $Matches[1]
            $name = $Matches[2]
            $folder = $base
            if ($item -eq 'sources' -and $name.StartsWith('@packages/')) {
                $folder = Get-MeasurementPackageRoot
                $name = $name.Substring('@packages/'.Length)
            }
            $path = [IO.Path]::GetFullPath($name, $folder)
            if ((Get-MeasurementRelativePath $folder $path) -cne $name -or (Get-MeasurementHash $path) -ne $hash) {
                throw "Changed $item input $name. Rebuild before measuring."
            }
        }
    }
}

function Copy-MeasurementManifest {
    param([string] $Root, [string] $ArtifactsPath, [string] $Destination)
    Confirm-MeasurementBuild $Root $ArtifactsPath
    foreach ($item in 'sources.sha256','binaries.sha256') {
        Copy-Item -LiteralPath (Join-Path $ArtifactsPath $item) -Destination $Destination
    }
}
