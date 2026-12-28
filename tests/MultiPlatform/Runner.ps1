function Get-MatrixExecutable {
    param([string]$Root, [string]$Project, [string]$ArtifactsPath)
    $name = [IO.Path]::GetFileName($Project)
    if ($ArtifactsPath) {
        $target = if ($name -eq 'InfiniteGPU.Node') { 'release_win-x64' } else { 'release' }
        return "$ArtifactsPath/bin/$name/$target/$name.exe"
    }
    $target = if ($name -eq 'InfiniteGPU.Node') { 'net11.0/win-x64' } else { 'net11.0' }
    return "$Root/$Project/bin/Release/$target/$name.exe"
}

function Invoke-MatrixProcess {
    param([string]$Root, [string]$Executable, [string[]]$Flags, [string[]]$Required, [int]$WatchdogMinutes,
        [int]$MinimumFreeMiB = 0)
    if ($MinimumFreeMiB -gt 0) {
        $waiting = [Diagnostics.Stopwatch]::StartNew()
        while ((Get-CimInstance Win32_OperatingSystem -ErrorAction Stop).FreePhysicalMemory -lt $MinimumFreeMiB * 1024L) {
            if ($waiting.Elapsed.TotalMinutes -ge $WatchdogMinutes) {
                return [pscustomobject]@{ Outcome = 'Blocked'; Observed = 'LowMemory'; Seconds = 0 }
            }
            Start-Sleep -Seconds 10
        }
    }
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.WorkingDirectory = $Root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['DOTNET_PROCESSOR_COUNT'] = if ($env:DOTNET_PROCESSOR_COUNT -eq '1') { '1' } else { '2' }
    $start.Environment['DOTNET_GCConserveMemory'] = '9'
    $start.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $start.Environment['INFINITEGPU_CLUSTER_TEST_MINUTES'] = '10'
    $start.Environment['HF_HUB_OFFLINE'] = '1'
    $start.Environment['TRANSFORMERS_OFFLINE'] = '1'
    foreach ($flag in $Flags) { $start.ArgumentList.Add($flag) }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = $null
    $state = @{}
    $timedOut = $false
    $code = -1
    try {
        $process = [Diagnostics.Process]::Start($start)
        # Drain both pipes concurrently. The line content stays in memory only for
        # the allowlist check. Child logs can contain credentials and user data.
        $streams = @($process.StandardOutput, $process.StandardError)
        $pending = @($streams[0].ReadLineAsync(), $streams[1].ReadLineAsync())
        do {
            $read = $false
            for ($i = 0; $i -lt 2; $i++) {
                if ($null -eq $pending[$i] -or !$pending[$i].IsCompleted) { continue }
                $read = $true
                $line = $pending[$i].GetAwaiter().GetResult()
                if ($null -eq $line) { $pending[$i] = $null; continue }
                Add-MatrixEvidence $state $line
                $pending[$i] = $streams[$i].ReadLineAsync()
            }
            if ($watch.Elapsed.TotalMinutes -ge $WatchdogMinutes) {
                $timedOut = $true
                break
            }
            if (!$read) { [Threading.Thread]::Sleep(25) }
        } while ($null -ne $pending[0] -or $null -ne $pending[1] -or !$process.HasExited)
        if (!$timedOut) { $code = $process.ExitCode }
    } catch {
        $state.ProcessError = 1
    } finally {
        if ($null -ne $process) {
            try {
                # The harness deadline normally fires first and releases the disposable
                # catalog. A hung process tree must not overlap the next test.
                if (!$process.HasExited) {
                    $process.Kill($true)
                    if (!$process.WaitForExit(30000)) { throw 'The test process did not stop.' }
                }
            } finally { $process.Dispose() }
        }
    }
    [pscustomobject]@{
        Outcome = Get-MatrixOutcome $state $Required $code $timedOut
        Observed = ($state.Keys | Sort-Object) -join ','
        Seconds = [int]$watch.Elapsed.TotalSeconds
    }
}

function Write-MatrixReport {
    param([string]$Folder, $Plans, $Rows)
    $index = @{}
    foreach ($plan in $Plans) { $index[$plan.Id] = $plan }
    $markdown = [Collections.Generic.List[string]]::new()
    $markdown.Add('# K1 · Bancs locaux Windows')
    $markdown.Add('')
    $markdown.Add('Un résultat Passed confirme les assertions du banc indiqué. La qualification K1 complète reste ouverte.')
    $markdown.Add('Les cas Hub et LoRA partagent un même lancement par destination. Les contrôles transversaux restent distincts.')
    $markdown.Add('')
    $markdown.Add('| Charge | Destination | Statut | Banc | Durée (s) | Vérification prévue |')
    $markdown.Add('| --- | --- | --- | --- | ---: | --- |')
    $summary = foreach ($row in $Rows) {
        $bench = $index[$row.Bench]
        $markdown.Add("| $($row.Workload) | $($row.Target) | $($bench.Outcome) | $($row.Bench) | $($bench.Seconds) | $($row.Proof) |")
        [pscustomobject]@{ Workload = $row.Case; Destination = $row.Target; Status = $bench.Outcome
            Bench = $row.Bench; Seconds = $bench.Seconds; Proof = $row.Proof }
    }
    $markdown.Add('')
    $markdown.Add('## Contrôles complémentaires')
    $markdown.Add('')
    $cases = @($Rows | ForEach-Object { $_.Bench })
    foreach ($control in $Plans) {
        if ($control.Id -notin $cases) {
            $markdown.Add("- $($control.Id) · $($control.Outcome)")
        }
    }
    if ($index.ContainsKey('RegionWide-Mixed')) {
        $markdown.Add('Les contrôles séquentiels Mixed autorisent les deux destinations. Seul le contrôle de chevauchement établit leur utilisation simultanée.')
    }
    if (!$index.ContainsKey('Vision')) { $markdown.Add('- Pipeline multimédia hors périmètre de ce lancement.') }
    $markdown.Add('')
    $markdown.Add('## Limites')
    $markdown.Add('')
    $markdown.Add("Les fournisseurs partagent un hôte. Ces bancs ne certifient ni les puces physiques ni Android. Les contrôles de panne, de délai, de solde, de devis expiré, de déconnexion du propriétaire et d’annulation ne sont pas tous répétés sur chaque charge. Les poids externes, la couverture multimédia Mixed et l’import d’un état PyTorch avec architecture demandent encore des preuves dédiées.")
    $summary | Export-Csv -LiteralPath "$Folder/matrix.tsv" -Delimiter ([char]9) -Encoding utf8NoBOM
    $Plans | Select-Object Id, Project, Outcome, Seconds,
        @{ Name = 'Expected'; Expression = { $_.Required -join ',' } }, Observed |
        Export-Csv -LiteralPath "$Folder/benches.tsv" -Delimiter ([char]9) -Encoding utf8NoBOM
    $markdown | Set-Content -LiteralPath "$Folder/matrix.md" -Encoding utf8NoBOM
}
