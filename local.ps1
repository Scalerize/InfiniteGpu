#requires -Version 7.4
[CmdletBinding()]
param([switch]$Stop, [switch]$RebuildDesktop)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows x64 and SQL Server LocalDB are required.' }
$stage = Join-Path $env:LOCALAPPDATA 'InfiniteGPU.Desktop.LocalPreview'
$work = Join-Path $stage 'Services'
$data = Join-Path $stage 'PreviewData'
$app = Join-Path $stage 'Apps/Local'
$logs = Join-Path $work 'Logs'
$state = Join-Path $work 'local-processes.json'
$api = 'http://localhost:5116'
$web = 'http://localhost:5173'
$frontend = Join-Path $PSScriptRoot 'frontend'
$server = Join-Path $work 'Backend/Local'
$desktop = Join-Path $app 'InfiniteGPU.Desktop.exe'
$services = @()

function Get-LocalService($Entry) {
    $child = Get-Process -Id $Entry.Id -ErrorAction SilentlyContinue
    if ($child -and $child.StartTime.ToUniversalTime().Ticks -eq $Entry.Ticks -and $child.Path -eq $Entry.Path) {
        return $child
    }
}

function Stop-LocalServices {
    foreach ($entry in $services) {
        $child = Get-LocalService $entry
        if ($child) {
            $child.Kill($true)
            $child.WaitForExit()
        }
    }
}

if (Test-Path -LiteralPath $state) {
    $services = @(Get-Content -LiteralPath $state -Raw | ConvertFrom-Json)
}
if ($Stop) {
    Stop-LocalServices
    Write-Host 'Local servers stopped. Close the local desktop window separately.'
    return
}

function Get-LocalSecret([string]$Name) {
    $file = Join-Path $data "$Name.key"
    if (!(Test-Path -LiteralPath $file)) {
        $random = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
        ConvertFrom-SecureString (ConvertTo-SecureString $random -AsPlainText -Force) |
            Set-Content -LiteralPath $file -NoNewline
    }
    $secret = Get-Content -LiteralPath $file -Raw | ConvertTo-SecureString
    return [Net.NetworkCredential]::new('', $secret).Password
}

function Start-LocalService($Name, $Executable, $Directory, $Arguments, $Settings) {
    $child = Start-Process -FilePath $Executable -ArgumentList $Arguments -WorkingDirectory $Directory `
        -Environment $Settings -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput "$logs/$Name.log" -RedirectStandardError "$logs/$Name.err.log"
    $script:services += [pscustomobject]@{ Id = $child.Id; Ticks = $child.StartTime.ToUniversalTime().Ticks; Path = $Executable }
    ConvertTo-Json -InputObject $script:services | Set-Content -LiteralPath $state
    return $child
}

function Wait-LocalService($Child, $Url) {
    $deadline = [datetime]::UtcNow.AddSeconds(90)
    while (!$Child.HasExited -and [datetime]::UtcNow -lt $deadline) {
        try {
            $response = Invoke-WebRequest $Url -TimeoutSec 3 -SkipHttpErrorCheck -MaximumRedirection 0
            if ($response.StatusCode -in 200,204 -or ($Url -like '*:10000/*' -and $response.StatusCode -eq 400)) { return }
        } catch { }
        Start-Sleep -Milliseconds 400
    }
    throw "Local service unavailable at $Url. See $logs"
}

if (!$RebuildDesktop -and $services.Count -eq 3) {
    $running = @($services | ForEach-Object { Get-LocalService $_ })
    if ($running.Count -eq 3) {
        Wait-LocalService $running[1] "$api/health/ready"
        Wait-LocalService $running[2] $web
        Start-Process -FilePath $desktop -WorkingDirectory $app
        Write-Host "InfiniteGPU · Local   $web   $api"
        return
    }
}

$ports = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port
foreach ($port in 5116,5173,10000) {
    if ($port -in $ports) { throw "Port $port already in use. To stop this script's servers run .\local.ps1 -Stop" }
}
$services = @()
$blob = [IO.Directory]::CreateDirectory((Join-Path $data 'Blob')).FullName
[void][IO.Directory]::CreateDirectory($logs)
$node = (Get-Command node.exe).Source
$azurite = Join-Path $PSScriptRoot 'artifacts/api-test-azurite'
$storage = Join-Path $azurite 'node_modules/azurite/dist/src/blob/main.js'
if (!(Test-Path -LiteralPath $storage)) {
    npm.cmd install --prefix $azurite --no-save azurite@3.35.0
    if ($LASTEXITCODE) { throw 'Azurite installation failed.' }
}
$vite = Join-Path $frontend 'node_modules/vite/bin/vite.js'
if (!(Test-Path -LiteralPath $vite)) {
    npm.cmd ci --prefix $frontend
    if ($LASTEXITCODE) { throw 'Frontend installation failed.' }
}
if ($RebuildDesktop -or !(Test-Path -LiteralPath $desktop)) {
    dotnet publish "$PSScriptRoot/desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.csproj" `
        -c Release -r win-x64 --self-contained true --artifacts-path "$work/Build" -o $app -m:1 `
        -p:InfiniteGpuLocalPreview=true -p:Platform=x64 -p:PublishProfile=win-x64 -p:PublishReadyToRun=false `
        -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true -p:PublishSingleFile=false `
        -p:PublishTrimmed=false -p:EnableLanguageNode=true -p:DebugType=None -p:DebugSymbols=false -p:GenerateAppxPackageOnBuild=false
    if ($LASTEXITCODE) { throw 'Desktop publish failed. Close the local app before rebuilding.' }
}
$backend = Join-Path $PSScriptRoot 'backend/InfiniteGPU.Backend'
dotnet publish "$backend/InfiniteGPU.Backend.csproj" -c Release -o $server -p:UseAppHost=false
if ($LASTEXITCODE) { throw 'Backend publish failed.' }
Copy-Item -LiteralPath "$backend/appsettings.Development.json" -Destination $server

$az = [Convert]::ToBase64String([Convert]::FromHexString((Get-LocalSecret 'Storage')))
# Reuse the local preview's database, storage and DPAPI keys across launches.
$settings = @{
    ASPNETCORE_ENVIRONMENT = 'Development'; DOTNET_ENVIRONMENT = 'Development'
    INFINITEGPU_LOAD_LOCAL_ENV = '0'; AllowedHosts = 'localhost;127.0.0.1;[::1]'
    ConnectionStrings__DefaultConnection = 'Server=(localdb)\MSSQLLocalDB;Database=InfiniteGPU_Preview_Native_20261225;Integrated Security=true;TrustServerCertificate=True;MultipleActiveResultSets=true;'
    Database__ApplyMigrationsOnStartup = 'true'
    AzureStorage__ConnectionString = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=$az;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;"
    Jwt__Key = Get-LocalSecret 'JWT'
    ServiceKeys__MasterSecret = Get-LocalSecret 'ServiceKeys'
    ServiceKeys__MigrateLegacyOnStartup = 'false'
    Mailgun__ApiKey = ''; Mailgun__BaseUrl = 'http://127.0.0.1:1/'
    Stripe__SecretKey = ''; Stripe__WebhookSecret = ''; Stripe__ConnectWebhookSecret = ''
    Newsletter__ApiKey = ''; Newsletter__SegmentId = ''; Acquisition__ClientSecret = ''
    Frontend__BaseUrl = "$web/"; Frontend__AllowedOrigins__0 = $web
}
try {
    $store = Start-LocalService 'LocalBlob' $node $blob `
        @(('"{0}"' -f $storage), '--disableTelemetry', '--silent', '--skipApiVersionCheck', '--blobHost', '127.0.0.1', '--blobPort', '10000') `
        @{ AZURITE_ACCOUNTS = "devstoreaccount1:$az" }
    Wait-LocalService $store 'http://127.0.0.1:10000/'
    $back = Start-LocalService 'LocalApi' (Get-Command dotnet.exe).Source $server `
        @('InfiniteGPU.Backend.dll', '--urls', $api) $settings
    $front = Start-LocalService 'LocalWeb' $node $frontend `
        @(('"{0}"' -f $vite), '--host', 'localhost', '--port', '5173', '--strictPort') `
        @{ VITE_BACKEND_URL = $api; VITE_STRIPE_PUBLISHABLE_KEY = ''; NODE_ENV = 'development' }
    Wait-LocalService $back "$api/health/ready"
    Wait-LocalService $front $web
    Start-Process -FilePath $desktop -WorkingDirectory $app
    Write-Host "InfiniteGPU · Local   $web   $api   Logs: $logs" -ForegroundColor Cyan
    Write-Host 'Stop the servers with .\local.ps1 -Stop'
} catch {
    Stop-LocalServices
    throw
}
