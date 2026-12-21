param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Directory).Path
$target = Join-Path $root 'LICENCES.txt'
if (Test-Path -LiteralPath $target) { throw 'Existing notice file.' }
$assets = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
$nuget = @($assets.packageFolders.Keys)[0]
$runtime = @($assets.project.frameworks.Values | ForEach-Object downloadDependencies | Where-Object name -EQ 'Microsoft.NETCore.App.Runtime.win-x64')[0]
$version = $runtime.version.TrimStart('[').Split(',')[0].Trim()
if (!$version) { throw 'Unable to detect .NET runtime version.' }
$rt = "microsoft.netcore.app.runtime.win-x64/$version"
$ort = 'microsoft.ml.onnxruntime.directml/1.24.4'
$managed = 'microsoft.ml.onnxruntime.managed/1.24.4'
$dml = 'microsoft.ai.directml/1.15.4'
$notices = foreach ($entry in @("$rt/LICENSE.TXT", "$rt/THIRD-PARTY-NOTICES.TXT",
    "$dml/LICENSE.txt", "$dml/LICENSE-CODE.txt", "$dml/ThirdPartyNotices.txt",
    "$ort/LICENSE", "$ort/Privacy.md", "$ort/ThirdPartyNotices.txt", "$managed/LICENSE.txt")) {
    "===== $entry ====="
    Get-Content -LiteralPath (Join-Path $nuget $entry) -Raw
}
$notices += '===== Google.Protobuf 3.33.2 ====='
$notices += 'Copyright 2015, Google Inc. BSD-3-Clause. See protocolbuffers/protobuf in ONNX Runtime notices.'
$notices += '===== Additional MIT-licensed components ====='
foreach ($name in $assets.libraries.Keys | Where-Object { $_ -match '^(Vortice\.|SharpGen\.|System.Numerics.Tensors/)' }) {
    $package = Get-ChildItem (Join-Path $nuget $name) -Filter '*.nuspec' | Select-Object -First 1
    $info = ([xml](Get-Content -LiteralPath $package.FullName -Raw)).package.metadata
    if ($info.license.InnerText -ne 'MIT') { throw "Unexpected license for $name" }
    $notices += "$name $($info.copyright)"
}
$license = Get-Content -LiteralPath (Join-Path $nuget "$rt/LICENSE.TXT") -Raw
$notices += $license.Substring($license.IndexOf('Permission is hereby granted'))
[IO.File]::WriteAllText($target, ($notices -join "`r`n`r`n"), [Text.UTF8Encoding]::new($true))
