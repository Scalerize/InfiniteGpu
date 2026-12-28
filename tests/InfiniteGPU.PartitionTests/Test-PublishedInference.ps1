[CmdletBinding(DefaultParameterSetName = 'Verify')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Verify')][string] $PublishDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Probe')][string] $ProbeDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Probe')][string] $WorkerDirectory,
    [string] $BertPath
)

# Use only on a trusted local build. Loads the published probe directly, without
# starting WinUI, signing in, contacting the API or registering a GPU provider.
$ErrorActionPreference = 'Stop'
$modelLibraries = @('InfiniteGPU.ModelContracts.dll', 'InfiniteGPU.Operators.dll', 'InfiniteGPU.Formats.Checkpoints.dll',
    'InfiniteGPU.Isolation.Worker.dll', 'InfiniteGPU.Runtime.dll', 'InfiniteGPU.Formats.PyTorch.dll', 'InfiniteGPU.Formats.Tokenizers.dll',
    'InfiniteGPU.Formats.Media.dll', 'InfiniteGPU.Compute.dll', 'InfiniteGPU.Formats.HuggingFace.dll')
$managed = $modelLibraries + @('InfiniteGPU.Contracts.dll', 'InfiniteGPU.Isolation.Windows.dll',
    'InfiniteGPU.Desktop.Execution.dll', 'InfiniteGPU.Desktop.Models.dll', 'InfiniteGPU.Desktop.Workers.dll',
    'InfiniteGPU.Desktop.Windows.dll', 'InfiniteGPU.ClientBridge.dll', 'InfiniteGPU.WindowsRelease.dll',
    'InfiniteGPU.Runtime.OnnxRuntime.dll', 'InfiniteGPU.Runtime.Delegation.dll', 'InfiniteGPU.Formats.Onnx.Training.dll',
    'InfiniteGPU.Runtime.Media.dll', 'InfiniteGPU.Runtime.Training.dll', 'InfiniteGPU.Formats.Onnx.dll',
    'InfiniteGPU.Formats.Onnx.Graph.dll', 'InfiniteGPU.Runtime.OnnxRuntime.Admission.dll',
    'InfiniteGPU.Runtime.Dxgi.dll', 'InfiniteGPU.Runtime.Windows.dll',
    'Google.Protobuf.dll', 'System.Numerics.Tensors.dll', 'Microsoft.ML.OnnxRuntime.dll',
    'WinRT.Runtime.dll', 'SharpGen.Runtime.dll', 'SharpGen.Runtime.COM.dll',
    'Vortice.Mathematics.dll', 'Vortice.DirectX.dll', 'Vortice.DXGI.dll')
if ($PSCmdlet.ParameterSetName -eq 'Probe') {
    foreach ($name in @('DirectML.dll', 'onnxruntime_providers_shared.dll', 'onnxruntime.dll')) {
        $null = [System.Runtime.InteropServices.NativeLibrary]::Load((Join-Path $ProbeDirectory $name))
    }
    foreach ($name in $managed) {
        $file = Join-Path $ProbeDirectory $name
        $library = [System.Reflection.Assembly]::LoadFrom($file)
        if ($library.Location -ine $file) { throw "Unexpected managed module $name" }
    }
    [Microsoft.ML.OnnxRuntime.OrtEnv]::Instance().DisableTelemetryEvents()
    $hostPath = Join-Path $ProbeDirectory 'InfiniteGPU.Desktop.dll'
    $desktop = [System.Reflection.Assembly]::LoadFrom($hostPath)
    if ($desktop.Location -ine $hostPath) { throw 'Unexpected desktop assembly.' }
    $workers = [System.Reflection.Assembly]::LoadFrom((Join-Path $ProbeDirectory 'InfiniteGPU.Desktop.Workers.dll'))
    $flags = [System.Reflection.BindingFlags]'Static,NonPublic,Public'
    $hardware = [System.Reflection.Assembly]::LoadFrom((Join-Path $ProbeDirectory 'InfiniteGPU.Runtime.Windows.dll'))
    $admission = [System.Reflection.Assembly]::LoadFrom((Join-Path $ProbeDirectory 'InfiniteGPU.Runtime.OnnxRuntime.Admission.dll'))
    $selection = $hardware.GetType('InfiniteGPU.Desktop.Services.AcceleratorSelection', $true)
    $adapter = $selection.GetMethod('SelectGpu', $flags).Invoke($null, @([int]-2, [Threading.CancellationToken]::None))
    if ($null -eq $adapter -or $adapter.Luid -eq 0 -or $adapter.Info.Gflops -le 0) {
        throw 'No verified physical DirectML adapter.'
    }
    $devices = $admission.GetType('InfiniteGPU.Desktop.Services.Inference.InferenceDevices', $true)
    $probe = $devices.GetMethod('Probe', $flags)
    if (!$probe.Invoke($null, @([int]$adapter.Index))) { throw 'DirectML MatMul did not run on the selected adapter.' }
    $modules = [System.Diagnostics.Process]::GetCurrentProcess().Modules
    foreach ($name in @('DirectML.dll', 'onnxruntime.dll')) {
        $actual = @($modules | Where-Object ModuleName -EQ $name)
        if ($actual.Count -ne 1 -or $actual[0].FileName -ine (Join-Path $ProbeDirectory $name)) {
            throw "Unexpected native module $name"
        }
    }
    Write-Output "Published DirectML probe passed on DXGI $($adapter.Index) $($adapter.Info.Name)."
    & (Join-Path $PSScriptRoot 'Test-PublishedWorker.ps1') -Assembly $workers -Admission $admission -Adapter $adapter -Directory $WorkerDirectory -BertPath $BertPath
    return
}

function Assert-Amd64Image([string] $Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if ($pe.PEHeaders.CoffHeader.Machine -ne [System.Reflection.PortableExecutable.Machine]::Amd64) {
                throw "Expected an x64 executable or native module at $Path"
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}

function Invoke-InferenceProbe([string] $Path) {
    # Keep module lifetime independent of both a build directory and a temporary extraction.
    $probeArgs = @('-NoProfile', '-File', $PSCommandPath, '-ProbeDirectory', $Path, '-WorkerDirectory', $pub)
    if ($BertPath) { $probeArgs += @('-BertPath', (Resolve-Path -LiteralPath $BertPath).Path) }
    & (Join-Path $PSHOME 'pwsh.exe') @probeArgs
    if ($LASTEXITCODE -ne 0) { throw 'Published inference verification failed.' }
}

$pub = (Resolve-Path -LiteralPath $PublishDirectory).Path
$exe = Join-Path $pub 'InfiniteGPU.Desktop.exe'
Assert-Amd64Image $exe
$inference = $pub
if (!(Test-Path -LiteralPath (Join-Path $inference 'InfiniteGPU.Inference.Worker.exe') -PathType Leaf)) {
    $inference = Join-Path $pub 'Inference'
}
Assert-Amd64Image (Join-Path $inference 'InfiniteGPU.Inference.Worker.exe')
foreach ($directory in @($inference, (Join-Path $pub 'Language'))) {
    foreach ($library in $modelLibraries) {
        $libraryPath = Join-Path $directory $library
        $identity = [System.Reflection.AssemblyName]::GetAssemblyName($libraryPath)
        if ($identity.Name -cne [System.IO.Path]::GetFileNameWithoutExtension($library)) {
            throw "Unexpected managed worker dependency $libraryPath."
        }
    }
}
foreach ($extension in @('dll', 'deps.json', 'runtimeconfig.json')) {
    $component = Join-Path $inference "InfiniteGPU.Inference.Worker.$extension"
    if (!(Test-Path -LiteralPath $component -PathType Leaf) -or (Get-Item -LiteralPath $component).Length -lt 1) {
        throw "Missing inference worker dependency $component."
    }
}
Assert-Amd64Image (Join-Path $inference 'DirectML.dll')
Assert-Amd64Image (Join-Path $inference 'onnxruntime.dll')
if ((Get-Item -LiteralPath (Join-Path $inference 'onnxruntime.dll')).VersionInfo.FileVersion -notlike '1.24.*') {
    throw 'Unexpected isolated inference runtime.'
}
foreach ($folder in 'Training', 'Python') {
    $payload = Join-Path $pub $folder
    if (!(Test-Path -LiteralPath (Join-Path $payload 'InfiniteGPU.Isolation.Worker.dll') -PathType Leaf) -or
        (Test-Path -LiteralPath (Join-Path $payload 'InfiniteGPU.Isolation.Windows.dll'))) {
        throw "Unexpected isolation dependencies in $folder."
    }
}
foreach ($library in 'InfiniteGPU.Runtime.Training', 'InfiniteGPU.ModelContracts', 'InfiniteGPU.Runtime',
    'InfiniteGPU.Operators', 'InfiniteGPU.Formats.Checkpoints') {
    if (!(Test-Path -LiteralPath (Join-Path $pub "Training/$library.dll") -PathType Leaf)) {
        throw "Missing training dependency $library."
    }
}
Assert-Amd64Image (Join-Path $pub 'Training/InfiniteGPU.Training.Worker.exe')
$training = Join-Path $pub 'Training/onnxruntime.dll'
Assert-Amd64Image $training
if ((Get-Item -LiteralPath $training).VersionInfo.FileVersion -notlike '1.19.*') { throw 'Unexpected training runtime.' }
foreach ($worker in @('InfiniteGPU.Node.exe', 'torch_cpu.dll', 'LibTorchSharp.dll', 'tokenizers_proto.dll')) {
    Assert-Amd64Image (Join-Path $pub "Language/$worker")
}
foreach ($library in @('InfiniteGPU.DirectX.dll', 'InfiniteGPU.Language.dll', 'InfiniteGPU.Peer.dll',
        'InfiniteGPU.Runtime.Media.dll', 'InfiniteGPU.Runtime.Tokenizers.dll', 'InfiniteGPU.Isolation.Windows.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path $pub "Language/$library") -PathType Leaf)) {
        throw "Missing language worker dependency $library."
    }
}
Write-Output 'Verified isolated x64 training and language worker payloads.'

$sdk = Join-Path (Split-Path (Get-Command dotnet).Source) "sdk/$(dotnet --version)"
$null = [System.Reflection.Assembly]::LoadFrom((Join-Path $sdk Microsoft.NET.HostModel.dll))
[long] $offset = 0
$bundled = [Microsoft.NET.HostModel.Bundle.Bundler]::IsBundle($exe, [ref]$offset)
$native = @('DirectML.dll', 'onnxruntime_providers_shared.dll', 'onnxruntime.dll', 'OpenCvSharpExtern.dll')
$names = $native + $managed + @('InfiniteGPU.Desktop.dll')
# WinAppSDK may deploy its catalog in the native application directory or as a
# bundle entry. Only check the binaries. Do not initialize a catalog from PowerShell.
$catalogNative = 'Microsoft.Windows.AI.MachineLearning.dll'
foreach ($fileName in @($catalogNative, 'Microsoft.Windows.AI.MachineLearning.Projection.dll')) {
    $external = Join-Path $pub $fileName
    if (Test-Path -LiteralPath $external -PathType Leaf) {
        if ($fileName -eq $catalogNative) { Assert-Amd64Image $external }
        Write-Output "Windows ML file $fileName deployed alongside the app."
    } else {
        $names += $fileName
        if ($fileName -eq $catalogNative) { $native += $fileName }
    }
}
if (!$bundled) {
    foreach ($name in $names) {
        $file = Join-Path $pub $name
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing runtime file $name." }
        if ($name -in $native) { Assert-Amd64Image $file }
        $item = Get-Item -LiteralPath $file
        $version = $item.VersionInfo.FileVersion
        Write-Output "$name $($item.Length) $version"
        if ($name -eq 'onnxruntime.dll' -and $version -notlike '1.24.*') { throw 'Unexpected inference runtime.' }
    }
    Invoke-InferenceProbe $pub
    return
}
$directory = [System.IO.Directory]::CreateTempSubdirectory('InfiniteGPU.Publish.')
try {
    $reader = [System.IO.BinaryReader]::new([System.IO.File]::OpenRead($exe))
    try {
        $reader.BaseStream.Position = $offset
        $major = $reader.ReadUInt32()
        $minor = $reader.ReadUInt32()
        $count = $reader.ReadInt32()
        $null = $reader.ReadString()
        if ($major -ne 6 -or $minor -ne 0 -or $count -gt 8192) { throw 'Unexpected bundle metadata.' }
        $reader.BaseStream.Position += 40 # deps/runtimeconfig offsets and sizes, flags
        $found = @()
        for ($i = 0; $i -lt $count; $i++) {
            $location = $reader.ReadInt64()
            $length = $reader.ReadInt64()
            $compressed = $reader.ReadInt64()
            $null = $reader.ReadByte()
            $name = $reader.ReadString()
            if ($name -notin $names) { continue }
            if ($name -in $found) { throw "Duplicate $name" }
            if ($length -gt 128MB -or $compressed -ne 0) { throw 'Expected uncompressed files under 128 MiB.' }
            $found += $name
            $current = $reader.BaseStream.Position
            $reader.BaseStream.Position = $location
            $bytes = $reader.ReadBytes($length)
            $reader.BaseStream.Position = $current
            $file = Join-Path $directory.FullName $name
            [System.IO.File]::WriteAllBytes($file, $bytes)
            if ($name -in $native) { Assert-Amd64Image $file }
            $version = (Get-Item -LiteralPath $file).VersionInfo.FileVersion
            Write-Output "$name $length $version"
            if ($name -eq 'onnxruntime.dll' -and $version -notlike '1.24.*') { throw 'Unexpected inference runtime.' }
        }
        if ($found.Count -ne $names.Count) {
            $missing = $names | Where-Object { $_ -notin $found }
            throw "Missing runtime files: $($missing -join ', ')."
        }
    } finally { $reader.Dispose() }

    Invoke-InferenceProbe $directory.FullName
} finally {
    foreach ($name in $names) { [System.IO.File]::Delete((Join-Path $directory.FullName $name)) }
    $directory.Delete($false)
}
