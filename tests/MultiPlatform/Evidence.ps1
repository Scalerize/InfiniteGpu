# Only fixed markers enter the report. Never forward a provider's stdout, stderr,
# model text, exception, URI, local path, access token or process command line.
function Add-MatrixEvidence {
    param([hashtable]$Evidence, [string]$Line)
    if ($Line.Length -gt 4096) { return }
    switch -CaseSensitive -Regex ($Line.Trim()) {
        '^PASS worker protocol V6, profiled registration\.$' { $Evidence.V6 = 1 }
        '^PASS ONNX desktop cluster, authenticated HTTP \+ SignalR \+ LocalDB \+ Azurite\.$' { $Evidence.Cluster = 1 }
        '^PASS Mixed overlapping delegated leases, owner and network, independent results\.$' { $Evidence.Overlap = 1 }
        '^PASS region output reuse (Network|Personal|Mixed), no extra upload and full transfer ceiling\.$' {
            $Evidence["OutputReuse-$($Matches[1])"] = 1
        }
        '^PASS region same-provider reuse, 2 grants, 1 process, 1 compiled session, [1-9][0-9]* bytes read\.$' {
            $Evidence.WarmSession = 1
        }
        '^PASS region output, switched provider, two grants, read [1-9][0-9]* bytes per provider, no sender retry\.$' {
            $Evidence.OutputMove = 1
        }
        '^PASS region one SignalR release retired the isolated worker before its idle deadline\.$' {
            $Evidence.SessionRelease = 1
        }
        '^PASS region output, different provider, winning attempt, ETag, expiry, ownership, replay and read-only access\.$' {
            $Evidence.OutputLease = 1
        }
        '^PASS qualified pure phases only, CPU-only training steps, frozen projections without premium, unverified meters refused\.$' {
            $Evidence.TrainingProfiles = 1
        }
        '^PASS CPU compilation, ONNX step and reduction pools, unqualified compilers rejected\.$' {
            $Evidence.CompilerRates = 1
        }
        '^PASS ONNX compiler rejects token, accelerator and shared memory counters before settlement\.$' {
            $Evidence.CompilerCounters = 1
        }
        '^PASS maximum phase quote across authorized processors, missing probes keep physical CPU price in all destinations\.$' {
            $Evidence.PhasePrices = 1
        }
        '^PASS phase qualification requires matching phase, device, CPU sizes, consent and all arithmetic families\.$' {
            $Evidence.PhaseCoverage = 1
        }
        '^PASS measured (Network|Personal|Mixed) (forward|backward) (gpu|npu), fresh profile, placement, memory, storage, replay and frozen debit\.$' {
            # The personal fixture deliberately reverses the two measured devices.
            $Evidence["Measured-$($Matches[1])-$($Matches[2])-$($Matches[3])"] = 1
        }
        '^PASS concurrent phase probe swap before SQL completion invalidates the settlement\.$' {
            $Evidence.PhaseRace = 1
        }
        '^PASS revoked GPU training probe blocks heartbeat and output, fresh CPU grant preserves phase and debits once\.$' {
            $Evidence.PhaseRecovery = 1
        }
        '^PASS unqualified training profiles rejected before hold and invalid worker or reducer accelerator reports rejected before settlement\.$' {
            $Evidence.StepAdmission = 1
        }
        '^PASS region (Network|Personal|Mixed) no mapped read after the consuming task left the session head\.$' {
            $Evidence["Retired-$($Matches[1])"] = 1
        }
        '^Verified native grants, total=([1-9][0-9]{0,5}), personal=([0-9]{1,6}), compiler=([0-9]+), dataOnly=True, captureAbsent=(False|True)\.$' {
            $all = [int]$Matches[1]
            $own = [int]$Matches[2]
            if ($own -le $all) {
                $Evidence.DataOnly = 1
                if ($own -gt 0) { $Evidence.Owner = 1 }
                if ($own -lt $all) { $Evidence.Network = 1 }
                if ($Matches[3] -eq '0' -and $all -in 3,5,14) {
                    $Evidence["RegionGrants-$all"] = 1
                    if ($own -eq 0) { $Evidence['Only-Network'] = 1 }
                    if ($own -eq $all) { $Evidence['Only-Personal'] = 1 }
                }
                if ($Matches[4] -eq 'True') { $Evidence.CaptureAbsent = 1 }
            }
        }
        '^PASS delegated Python branch with (2|3|5|14) calls via (Network|Personal|Mixed), outputs and transfer ceilings verified\.$' {
            $Evidence["Branch-$($Matches[1])-$($Matches[2])"] = 1
        }
        '^Verified region ([1-9]|1[0-4]), \1 operations, [1-9][0-9]* bytes\.$' {
            $Evidence["SingleOp-$($Matches[1])"] = 1
        }
        '^PASS region wide (Network|Personal|Mixed), 129 outputs in order, two forward grants and one backward grant\.$' {
            $Evidence["Wide-$($Matches[1])"] = 1
        }
        '^PASS region wide, five uploads, verified predecessor, separate phase, exact operation budget and closed hold\.$' {
            $Evidence.WideAccounting = 1
        }
        '^PASS region training loss [0-9]+\.[0-9]+ to [0-9]+\.[0-9]+, predictions, both gradients and two sender SGD updates verified\.$' {
            $Evidence.SgdWeights = 1
        }
        '^PASS region training final checkpoint reopens with the reviewed source and fresh inputs\.$' { $Evidence.SgdCheckpoint = 1 }
        '^PASS region training, four forward and two backward CPU grants\. All updates stayed on the requester\.$' { $Evidence.SgdCpuPhases = 1 }
        '^PASS region recovery, both wrong destinations rejected, one identical HTTP retry, one SignalR disconnect, new device and lease, duplicate result acknowledged\.$' {
            $Evidence.SgdRetry = 1
        }
        '^PASS region training (Network|Personal|Mixed), 2 closed quotes, ([0-6]) external debits, ([0-6]) personal completions, no open hold or duplicate charge\.$' {
            $mode = $Matches[1]
            $billed = [int]$Matches[2]
            if ($billed + [int]$Matches[3] -eq 6 -and (
                ($mode -eq 'Network' -and $billed -eq 6) -or ($mode -eq 'Personal' -and $billed -eq 0) -or
                ($mode -eq 'Mixed' -and $billed -gt 0 -and $billed -lt 6))) {
                $Evidence["SgdBudget-$mode"] = 1
            }
        }
        '^Verified region ([1-3]), ([0-9]+) operations, [1-9][0-9]* bytes\.$' {
            $index = [int]$Matches[1]
            if ($Matches[2].Length -le 8 -and [int]$Matches[2] -ge @(0,2,5,6)[$index]) {
                $Evidence["Region-$index"] = 1
            }
        }
        '^Submitted (onnx-bert|portable-bert|paired-onnx), split=(Inputs|Tensor|Layers), personal=(True|False), mixed=(True|False)\.$' {
            $target = if ($Matches[3] -eq 'True') { 'Personal' } elseif ($Matches[4] -eq 'True') { 'Mixed' } else { 'Network' }
            if ($Matches[3] -ne 'True' -or $Matches[4] -ne 'True') {
                $Evidence["$target-$($Matches[1])-$($Matches[2])"] = 1
            }
        }
        '^PASS inference (onnx-bert|portable-bert) split=(Inputs|Tensor|Layers), [1-9][0-9]* runs, [0-9]+ cross-PC links, batch=[1-9][0-9]*\.$' {
            $Evidence["Passed-$($Matches[1])-$($Matches[2])"] = 1
        }
        '^PASS training paired-onnx split=(Inputs|Tensor|Layers), 2 updates, [1-9][0-9]* runs, [0-9]+ cross-PC links, max parameter error [0-9.E+-]+, restart loss [0-9.E+-]+\.$' {
            $Evidence["Passed-paired-onnx-$($Matches[1])"] = 1
        }
        '^PASS 1 . 4 . 4 . 3 native workers, identical predictions, warm cache, retry and released SQL leases\.$' {
            $Evidence.Decoder = 1
        }
        '^PASS 2 training stages, same restored adapter version and predictions on 1 and 4 workers\.$' { $Evidence.Adapter = 1 }
        '^PASS LoRA frozen base SHA-256 unchanged, checkpoint repartitioned from 4 to 3 ranks\.$' { $Evidence.FrozenBase = 1 }
        '^PASS tensor update (4|8), loss [0-9.,E+-]+, [0-9]+ factors, max error [0-9.,E+-]+\.$' {
            $Evidence["Version-$($Matches[1])"] = 1
        }
        '^PASS LoRA (Network|Personal|Mixed) bound to the accepted training quote\.$' {
            $Evidence["LoraQuote-$($Matches[1])"] = 1
        }
        '^PASS LoRA (Network|Personal|Mixed) exact expiry refused before admission, refreshed quote retained the ceiling\.$' {
            $Evidence["LoraExpiry-$($Matches[1])"] = 1
        }
        '^PASS LoRA (Network|Personal|Mixed) same factors on 1, 2 and 4 workers, unchanged after rank retry at resume\.$' {
            $Evidence["LoraRecovery-$($Matches[1])"] = 1
        }
        '^PASS native (Inference|Train) (Network|Personal|Mixed) owner offline during retry, old tickets refused, failed rank uncharged\.$' {
            $Evidence["Retry-$($Matches[1])-$($Matches[2])"] = 1
        }
        '^PASS offline decoder and LoRA via (Network|Personal|Mixed), verified grants and restored checkpoints\.$' {
            $Evidence["Native-$($Matches[1])"] = 1
        }
        '^PASS cluster HTTP, JWT, SignalR, native participants\. [1-9][0-9]* isolated artifacts\.$' { $Evidence.Native = 1 }
        '^PASS decoder (Network|Personal|Mixed) settled within the token ceiling on observed grants only\.$' {
            $Evidence["DecoderPrice-$($Matches[1])"] = 1
        }
        '^PASS (Network|Personal|Mixed): 4 v6 training leases, stale protocol excludes authorization, cohort and payment\.$' {
            $Evidence["StaleLoRA-$($Matches[1])"] = 1
        }
        '^PASS SQL recovery and simultaneous re-admission, stale controls and links cannot retire a new group\.$' {
            $Evidence.BrokerRecovery = 1
        }
        '^PASS offline follower alone replaced, leader and other peer retain their identities\.$' {
            $Evidence.BrokerFollower = 1
        }
        '^PASS connection changes, leader or peer lease expiration while loading, missing link after Begin\.$' {
            $Evidence.BrokerDeadline = 1
        }
        '^PASS zero relay, concurrent hourly budget and rollover\.$' { $Evidence.BrokerBudget = 1 }
        '^PASS ONNX (Network|Personal|Mixed) automatic CPU/GPU/NPU, active VRAM, CPU-only, no surcharge\.$' {
            $Evidence["Placement-$($Matches[1])"] = 1
        }
        '^PASS ONNX consent revoked after reconnect and new grant remains CPU\.$' { $Evidence.Consent = 1 }
        '^PASS ONNX (Network|Personal|Mixed) disconnected PC, profile loss, timeout, CPU replacement, replay and balance\.$' {
            $Evidence["Recovered-$($Matches[1])"] = 1
        }
        '^OK typed V6 SignalR registration, V4/V5 refused, owner limits and rejection before lease\.$' {
            $Evidence.Registration = 1
        }
        '^OK independent V6 engines, V4/V5 refused, unified memory, bandwidth, consent and lease revocation\.$' {
            $Evidence.Profiles = 1
        }
        '^OK decoder and LoRA planning, private offers and all three destinations, one SELECT each\.$' { $Evidence.Offers = 1 }
        '^OK phone sharing\. Authenticated session, live off/on/off/on, public only when enabled, private refused, desktop retained\.$' {
            $Evidence.Phone = 1
        }
        '^PASS region (Network|Personal|Mixed) (inference|forward) offline owner, exact expiry, profile loss, retry, cancelled without charge\.$' {
            $Evidence["Offline-$($Matches[2])-$($Matches[1])"] = 1
        }
        '^PASS region (Network|Personal|Mixed) backward timeout, forward retained, no extra quota or duplicate payment\.$' {
            $Evidence["Backward-$($Matches[1])"] = 1
        }
        '^PASS direct region signaling, owner, consent, active lease, connection, single-use response\.$' {
            $Evidence.Direct = 1
        }
        '^PASS direct answer revoked on disconnect, consent withdrawal, suspend and lease completion\.$' {
            $Evidence.RevokedAnswer = 1
        }
        '^PASS region (Network|Personal|Mixed), exact hold, replay, billed once, bounded return, close\.$' {
            $Evidence["Hold-$($Matches[1])"] = 1
        }
        '^PASS configured Python quota 8192 calls, 2097152 operations, exact ceiling and no charge\.$' {
            $Evidence.ConfiguredQuota = 1
        }
        '^PASS three simultaneous simulated Network offers, NPU upload 100 to 10 Mbps, GPU dedicated VRAM boundary minus 1 byte, CPU retry, 1 debit\.$' {
            $Evidence['Capacity-Network'] = 1
        }
        '^PASS three simultaneous simulated (Personal|Mixed) offers, NPU upload 100 to 10 Mbps, GPU shared RAM boundary minus 1 byte, CPU retry, 0 debit\.$' {
            $Evidence["Capacity-$($Matches[1])"] = 1
        }
        '^PASS region (Network|Personal|Mixed), exact cumulative operation budget across retries\.$' {
            $Evidence["Operations-$($Matches[1])"] = 1
        }
        '^PASS task cancellation and expiration release current and unused region holds\.$' { $Evidence.Expiry = 1 }
        '^PASS automatic CPU queue while busy, no early slot or accelerator hold, cancellation\.$' { $Evidence.Queue = 1 }
        '^PASS staged SGD tensor=(True|False), batches=[0-9]+, width=[0-9]+, pinned=(True|False), two bound rounds, stale workload, graph, lease, parent and duplicate receipts\.$' {
            $Evidence.Sgd = 1
        }
        '^PASS unquoted ONNX training refused before reservation on all three destinations\.$' { $Evidence.Unquoted = 1 }
        '^PASS ONNX training exact quote expiry on three destinations and insufficient funds on paid routes, no hold\.$' {
            $Evidence.TrainingExpiry = 1
        }
        '^PASS ONNX training (Network|Personal|Mixed) worker disconnected, reduced profile rejected, timeout and stale checkpoint refused\.$' {
            $Evidence["TrainingRecovery-$($Matches[1])"] = 1
        }
        '^PASS authenticated training quotes, owner/task/source/step binding, ceiling and refreshed replay\.$' {
            $Evidence.TrainingQuote = 1
        }
        '^PASS personal training on two PCs with different sharing states\. No debits or credits\.$' {
            $Evidence.OwnCost = 1
        }
        '^PASS local-SGD 4\+1 epochs, verified worker shares and fixed 10% reduction pool\.$' {
            $Evidence.LocalSgd = 1
        }
        '^PASS partial synchronous batch, verified worker shares and fixed 10% reduction pool\.$' {
            $Evidence.SyncSgd = 1
        }
        '^PASS 4 concurrent replays share the last hold\. 6 requests admit 2 by balance and 3 by key\. Cancellation frees both\.$' {
            $Evidence.Cancellation = 1
        }
        '^PASS revoked capability expires and reassigns without a duplicate receipt or debit\.$' { $Evidence.Reassignment = 1 }
        '^PASS V6 model and stage authorization, owner reads, stale upload refused before storage\.$' {
            $Evidence.ProfileRevoked = 1
        }
        '^PASS uploaded image retains the vision pipeline and returns text\.$' { $Evidence.Vision = 1 }
        '^PASS (Network|Personal|Mixed) batch, image first = (True|False), queued = (True|False), single-row results preserved\.$' {
            $Evidence["Vision-$($Matches[1])"] = 1
        }
        '^PASS Mixed prompt only with limited disk uses a tensor split on two PCs\.$' { $Evidence.MixedText = 1 }
        '^Removed only the database created for this run\.$' { $Evidence.Cleanup = 1 }
        # A failed run may print a free-form reason after the status. Keep only the enum.
        '^Batch -?[0-9]{1,6}: (Pending|Assigned|Executing|Completed|Failed)(?: |$)' {
            $Evidence["Diagnostic-$($Matches[1])"] = 1
        }
        '^(?:Provider [0-9]{1,10}: )?Worker failure in (RunConnectionLoopAsync|RunWorkerLoopAsync|ProcessExecutionRequestAsync) \(' {
            $Evidence["Worker-$($Matches[1])"] = 1
        }
        '^Unhandled exception\. System\.TimeoutException\b' { $Evidence.TerminalTimeout = 1 }
        'TimeoutException\b' { $Evidence.TimeoutDiagnostic = 1 }
        '^Unhandled exception\.' { $Evidence.Unhandled = 1 }
        '\b(InvalidOperationException|HttpRequestException|SqlException|InvalidDataException|IOException|TaskCanceledException|OperationCanceledException|FileNotFoundException|InsufficientMemoryException|OutOfMemoryException)\b' {
            $Evidence[$Matches[1]] = 1
        }
        '[\\/](ClusterScenario|TensorClusterFixture|Program|MixedRegionOverlap|RemoteRegionSession|RegionApi|Region(?:Automatic|Direct|Portable|Session)Scenarios|RegionRendezvous|PhoneSharingScenarios|DeviceProfileScenarios|Requester\.(?:InferenceMatrix|Matrix|Sgd|Regions|WideRegions))\.cs:(?:line|ligne) ([0-9]{1,5})\b' {
            $Evidence["$($Matches[1])-$($Matches[2])"] = 1
        }
        'Failed: (reuse the exact worker ranges on replay|grant owner and local execution flag|language worker destination|live events|language task destination|distinct providers|placement|idempotent submit|revoked tensor lease cannot rejoin)$' {
            $Evidence[($Matches[1] -replace ' ','-')] = 1
        }
        'Local request /api/(?:mixed/|personal/)?tasks/language(?:/plan)? returned (Forbidden|BadRequest|Unauthorized|Conflict|InternalServerError|PaymentRequired):' {
            $Evidence["Language-$($Matches[1])"] = 1
        }
        '\berror ((?:CS|NETSDK|MSB|NU)[0-9]{3,5}):' { $Evidence[$Matches[1]] = 1 }
    }
}

function Get-MatrixOutcome {
    param([hashtable]$Evidence, [string[]]$Required, [int]$ExitCode, [bool]$TimedOut)
    if ($TimedOut) { return 'Timeout' }
    if ($ExitCode -ne 0 -or $Evidence.ContainsKey('Unhandled')) { return 'Failed' }
    if ($Evidence.ContainsKey('TimeoutDiagnostic')) { return 'Review' }
    foreach ($marker in $Required) {
        if (!$Evidence.ContainsKey($marker)) { return 'Incomplete' }
    }
    return 'Passed'
}
