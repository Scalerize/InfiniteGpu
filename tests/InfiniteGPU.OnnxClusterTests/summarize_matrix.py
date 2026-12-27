"""Verify profiled Measure-Matrix.ps1 logs, then write one CSV per measurement level.

Pass a directory of completed profiles and a separate output directory. Numbers
use bytes and milliseconds. PC memory samples combine desktop and isolated
inference worker RSS. The top-level process-tree sample also includes the local
API, requester, Azurite and training workers. Neither includes SQL Server. Cache
samples are logical file lengths in the desktop's private model cache only.
No physical disk allocation or GPU memory counters are available. NA means
unmeasured or not applicable. A repeated range is an identical HTTP 206 interval
on one provider for this request, not simply two overlapping reads.
NPY logical bytes count each file once per authenticated read. NPY bytes are
the sum of actual GET payloads, including repeated header prefixes. Older
profiles do not report these counters, and retain NA for them.
"""

import argparse
import csv
import hashlib
import math
import re
from collections import defaultdict
from pathlib import Path


NPY_FIELDS = ("npyLogicalBytes", "npyBytes", "npyFiles", "npyGets", "npyRanges", "npyPrefixBytes")
CPU_PROJECTION = "quantized-packed-cpu"
QUANTIZED = ("quantized", "quantized-packed", CPU_PROJECTION)


class ProfileError(ValueError):
    """An expected consistency check failed."""


def require(condition, message):
    if not condition:
        raise ProfileError(message)


def one(pattern, text):
    matches = re.findall("^" + pattern + "$", text, re.MULTILINE)
    require(len(matches) == 1, "Expected one " + pattern.split(" ")[0] + " record")
    return matches[0]


def total(rows, field):
    return sum(int(row[field]) for row in rows)


def parse_pc(line, model, split):
    """Only copy validated scalar measurements; never propagate arbitrary log text."""
    fields = dict(item.split("=", 1) for item in line.split())
    require(fields["model"] == model and fields["split"] == split, "Mismatched PC")
    require(fields["local"] in ("True", "False"), "Invalid PC ownership")
    metrics = {name: int(fields[name]) for name in (
        "rank", "pid", "runs", "readBytes", "writeBytes", "peakBytes",
        "workerPeakBytes", "samples", "gets", "puts", "desktopAlloc")}
    for name in ("wallMs", "meanMs", "maxMs", "compileMs", "desktopCpuMs"):
        value = float(fields[name])
        require(math.isfinite(value) and value >= 0, "Invalid timing")
        metrics[name] = value
    require(all(v >= 0 for v in metrics.values()) and all(metrics[key] > 0 for key in
            ("rank", "pid", "wallMs", "readBytes", "writeBytes", "peakBytes", "samples", "gets", "puts")),
            "Missing provider measurements")
    timings = [] if fields["leaseMs"] == "-" else [float(v) for v in fields["leaseMs"].split("/")]
    require(len(timings) == metrics["runs"] and all(math.isfinite(t) and t >= 0 for t in timings),
            "Wrong execution timing count")
    require(abs(max(timings, default=0) - metrics["maxMs"]) <= 0.011 and
            abs(sum(timings) / max(len(timings), 1) - metrics["meanMs"]) <= 0.011, "Inconsistent PC timings")
    for name in ("rangeBytes", "ranges", "duplicateBytes"):
        metrics[name] = int(fields.get(name, "0"))
    require(0 <= metrics["duplicateBytes"] <= metrics["rangeBytes"] and metrics["ranges"] >= 0,
            "Inconsistent repository ranges")
    present = [name in fields for name in NPY_FIELDS]
    require(not any(present) or all(present), "Incomplete NPY transfer profile")
    for name in NPY_FIELDS:
        metrics[name] = int(fields[name]) if name in fields else None
    if all(present):
        require(0 <= metrics["npyPrefixBytes"] <= metrics["npyBytes"] <= metrics["readBytes"] and
                metrics["npyBytes"] <= metrics["npyLogicalBytes"] and
                0 <= metrics["npyFiles"] <= metrics["npyGets"] <= metrics["gets"] and
                0 <= metrics["npyRanges"] <= metrics["npyGets"] and
                bool(metrics["npyRanges"]) == bool(metrics["npyPrefixBytes"]) and
                bool(metrics["npyGets"]) == bool(metrics["npyFiles"]) == bool(metrics["npyBytes"]) and
                (metrics["npyRanges"] or metrics["npyBytes"] == metrics["npyLogicalBytes"]),
                "Inconsistent NPY transfer profile")
    cache = int(fields["cachePeakBytes"]) if "cachePeakBytes" in fields else None
    require(cache is None or cache >= 0, "Negative cache size")
    return dict(metrics, local=fields["local"] == "True", leaseMs=timings, cachePeakBytes=cache,
                physicalDiskBytes=None, vramBytes=None)


def completed(model, split, block):
    values = {"optimizerSteps": 0, "microBatches": None, "sampleCounts": None, "outputs": None, "checkpointBytes": None,
              "matchingStages": None, "matchingStageBytes": None, "restartLoss": None,
              "receiptReplay": None, "intervals": None, "storedPrograms": None, "logicalProgramBytes": None,
              "storedProgramBytes": None, "avoidedUploadBytes": None, "estimatedStagePeakBytes": None}
    values.update(seedMoves=None, intervalMoves=None, packedBytes=None, packedProducts=None,
                  cpuOpset=None, cpuRuntime=None, cpuGrants=None,
                  denseProducts=None, verifiedPrograms=None)
    replay = re.findall(r"^Verified replayed (stage|commit), one receipt per lease and no transfer charge\.$",
                        block, re.MULTILINE)
    require(len(replay) <= 1, "Ambiguous replay")
    if replay:
        values["receiptReplay"] = replay[0]
    target = re.escape(model) + " split=" + re.escape(split) + ", "
    if "\nPASS training " in block:
        steps, runs, links, error, restart = one(
            r"PASS training " + target + r"(\d+) updates, (\d+) runs, (\d+) cross-PC links, "
            r"max parameter error ([\d.Ee+-]+), (exact frozen checkpoint restart|restart loss [\d.Ee+-]+)\.", block)
        if "\nVerified SGD partition" in block:
            batches, records, sizes = one(r"Verified SGD partition, batches=(\d+), samples=(\d+), rows=([\d/]+)\.", block)
            counts = [int(size) for size in sizes.split("/")]
            width, samples = int(batches), int(records)
            require(1 < width == len(counts) <= samples and all(
                count == samples * (rank + 1) // width - samples * rank // width
                for rank, count in enumerate(counts)), "Invalid micro-batch assignment")
            values.update(microBatches=width, sampleCounts=sizes)
        checkpoint = one(r"Verified delivered checkpoint, bytes=(\d+)\.", block)
        matches, size = one(r"Verified matching stages, repeats=(\d+), materializedBytes=(\d+)\.", block)
        require(int(checkpoint) > 0 and int(steps) >= 1 and int(links) > 0 and
                replay == ["stage" if split == "InputPlan" else "commit"], "Unverified training replay")
        values.update(optimizerSteps=int(steps), checkpointBytes=int(checkpoint),
                      matchingStages=int(matches), matchingStageBytes=int(size))
        if restart.startswith("restart loss "):
            values["restartLoss"] = float(restart.split()[-1])
            require(math.isfinite(values["restartLoss"]), "Invalid restart loss")
        else:
            require(model.startswith("frozen-"), "Missing restart loss")
        error = float(error)
    else:
        runs, links, batches = one(
            r"PASS inference " + target + r"(\d+) runs, (\d+) cross-PC links, batch=(\d+)\.", block)
        errors = [float(v) for v in re.findall(r"^Verified .+max absolute error ([\d.Ee+-]+)\.$",
                                              block, re.MULTILINE)]
        require(errors and all(math.isfinite(v) and v >= 0 for v in errors), "Missing verified outputs")
        error = max(errors)
        values.update(microBatches=int(batches), outputs=len(errors))
        if model in QUANTIZED:
            packed, copies, bands, dense, hashes = map(int, one(
                r"Verified four-bit program, packed=(\d+), copies=(\d+), bands=(\d+), dense=(\d+), hashes=(\d+)\.",
                block))
            one(r"Verified scores \[7,4,32\], max absolute error [\d.Ee+-]+\.", block)
            larger = model != "quantized"
            require(packed == (1792 if larger else 224) and copies == 1 and
                    bands == (2 if split == "InputTensor" and larger else 1) and
                    dense == (2 if split == "InputTensor" and not larger else 1) and
                    int(batches) == 3 and hashes * 3 == int(runs) and len(errors) == 1 and error <= 1e-6,
                    "Invalid four-bit execution")
            values.update(packedBytes=packed, packedProducts=bands, denseProducts=dense,
                          verifiedPrograms=hashes, sampleCounts="2/2/3")
            if model == CPU_PROJECTION:
                opset, runtime, programs, grants = one(
                    r"Verified CPU extension, opset=(\d+), runtime=([\d.]+), programs=(\d+), grants=(\d+)\.",
                    block)
                require(int(opset) == 26 and runtime == "1.32.0" and int(programs) == hashes and
                        int(grants) == int(runs) + 1, "Incomplete CPU extension measurements")
                values.update(cpuOpset=int(opset), cpuRuntime=runtime, cpuGrants=int(grants))
        if split.startswith("Intervals"):
            totals = one(r"Verified intervals, groups=(\d+), programs=(\d+), batches=(\d+), "
                         r"logicalBytes=(\d+), storedBytes=(\d+), avoidedUploadBytes=(\d+), peak=(\d+)\.", block)
            groups, programs, shards, logical, stored, avoided, peak = map(int, totals)
            require(split == f"Intervals{groups}" and programs == 2 and int(batches) == shards and
                    int(runs) == shards * (groups + 1) and logical == stored + avoided and
                    min(stored, avoided, peak) > 0 and replay == ["stage"], "Invalid interval reuse")
            if "\nVerified state transfers" in block:
                seed, moves = map(int, one(r"Verified state transfers, seedMoves=(\d+), intervalMoves=(\d+)\.", block))
                require(seed <= shards and moves <= shards * (groups - 1) and seed + moves <= int(links),
                        "State transfers disagree with dependencies")
                values.update(seedMoves=seed, intervalMoves=moves)
            if model == "recurrence-migration":
                require(values["intervalMoves"] and shards == 1, "The state never reached another PC")
            values.update(intervals=groups, storedPrograms=programs, logicalProgramBytes=logical,
                          storedProgramBytes=stored, avoidedUploadBytes=avoided, estimatedStagePeakBytes=peak)
        if model.startswith("generation-"):
            require(len(errors) == 2 and error == 0, "Inexact token identifiers or lengths")
            token_rows, width = map(int, one(r"Verified generated_ids \[(\d+),(\d+)\], max absolute error [\d.Ee+-]+\.", block))
            lengths = int(one(r"Verified generated_length \[(\d+)\], max absolute error [\d.Ee+-]+\.", block))
            require(token_rows == lengths == 5 and width > 0, "Inconsistent token and length shapes")
    require(math.isfinite(error) and error >= 0, "Invalid numerical result")
    return dict(values, runs=int(runs), crossPcLinks=int(links), maxAbsoluteError=error)


def kernel_profile(model, block, leases, required):
    generation = model.startswith("generation-")
    recurrence = generation or model in ("recurrence", "recurrence-migration")
    captured = generation or model == "portable-bert"
    quantized = model in QUANTIZED
    if "Verified kernel profile" not in block:
        require(not required or not (recurrence or captured or quantized), "Missing kernel capability verification")
        return dict(kernelOperators=None, kernelTypes=None, profiledGrants=None)
    operators, types, grants = map(int, one(
        r"Verified kernel profile, operators=(\d+), types=(\d+), grants=(\d+)\.", block))
    require(operators and leases == grants > 0, "Not all leases preserved the kernel profile")
    require(not captured or operators & 1, "Missing capture capability")
    require(not recurrence or operators & 8, "Missing control flow capability")
    require(not generation or types & (1 << 7), "Missing generated identifier wire type")
    require(model not in ("generation-audio", "generation-image") or types & (1 << 1),
            "Missing floating-point processor input wire type")
    require(not quantized or (operators == (64 | 256) and types == 2),
            "The quantized projection lost its fusion or quantization capability")
    return dict(kernelOperators=operators, kernelTypes=types, profiledGrants=grants)


def request(scope, block, order, verify_kernels=False):
    model, split, personal, mixed = one(
        r"Submitted ([A-Za-z0-9][A-Za-z0-9_-]*), split=([A-Za-z0-9]+), personal=(True|False), mixed=(True|False)\.",
        block)
    mode = scope["mode"]
    require((personal == "True") == (mode == "personal") and (mixed == "True") == (mode == "mixed"),
            "Wrong task mode")
    info = dict(scope, model=model, split=split, launchOrder=order)
    pcs = [dict(info, **parse_pc(line, model, split))
           for line in re.findall(r"^PC (.+)$", block, re.MULTILINE)]
    measurements = completed(model, split, block)
    if scope["case"].startswith("sgd-frozen-"):
        require(scope["case"] == "sgd-" + model and total(pcs, "ranges") > 0 and total(pcs, "rangeBytes") > 0,
                "Missing immutable model ranges")
    if scope["case"].startswith("generation-") or scope["case"] in (
            "recurrence", "recurrence-migration", *QUANTIZED):
        require(scope["case"] == model, "Mismatched inference fixture")
    devices, runs, local, leases = map(int, one(
        r"Verified assignment scope, devices=(\d+), runs=(\d+), local=(\d+), leases=(\d+)\.", block))
    require(devices >= 2 and len([pc for pc in pcs if pc["runs"]]) == devices and
            len({pc["pid"] for pc in pcs}) == len({pc["rank"] for pc in pcs}) == len(pcs) and
            len({pc["wallMs"] for pc in pcs}) == 1, "Incomplete provider profile")
    require(total(pcs, "runs") == runs == measurements["runs"] and
            leases == runs + max(1, measurements["optimizerSteps"]) and
            sum(pc["runs"] for pc in pcs if pc["local"]) == local, "Lease totals disagree")
    require({"network": local == 0, "personal": local == runs, "mixed": 0 < local < runs}[mode],
            "Assignment escaped selected scope")
    times = sorted(t for pc in pcs for t in pc["leaseMs"])
    cache = [pc["cachePeakBytes"] for pc in pcs]
    summary = dict(info, **measurements, devices=devices, personalRuns=local, leases=leases,
                   wallMs=pcs[0]["wallMs"], meanLeaseMs=round(sum(times) / runs, 2),
                   p95LeaseMs=times[math.ceil(0.95 * runs) - 1], p99LeaseMs=times[math.ceil(0.99 * runs) - 1],
                   maxLeaseMs=max(times), maxPcPeakBytes=max(p["peakBytes"] for p in pcs),
                   maxWorkerPeakBytes=max(p["workerPeakBytes"] for p in pcs),
                   maxPcCacheBytes=None if None in cache else max(cache), physicalDiskBytes=None, vramBytes=None)
    summary.update(kernel_profile(model, block, leases, verify_kernels))
    for name in NPY_FIELDS:
        measured = [pc[name] is not None for pc in pcs]
        require(not any(measured) or all(measured), "Missing NPY measurements for one PC")
        summary[name] = total(pcs, name) if all(measured) else None
    for name in ("readBytes", "writeBytes", "gets", "puts", "rangeBytes", "ranges", "duplicateBytes",
                 "compileMs", "desktopCpuMs", "desktopAlloc"):
        summary[name] = round(sum(pc[name] for pc in pcs), 2)
    for pc in pcs:
        pc["leaseMs"] = "/".join(str(t) for t in pc["leaseMs"]) or None
    return summary, pcs


def validate_totals(case, summaries, pcs, text):
    if case.startswith("sgd-"):
        expected = {"InputPlan", "InputTensor", "InputLayers"}
    elif case == "recurrence-migration":
        expected = {"Intervals3"}
    elif case.startswith("generation-") or case == "recurrence":
        expected = {"Inputs", "Intervals2", "Intervals3"}
    elif case.startswith("strategies-"):
        expected = {"InputTensor", "InputLayers", "Auto"}
    elif case.startswith("infer-"):
        expected = {"Inputs", "Tensor", "Layers"}
    else:
        expected = {"Inputs", "InputTensor", "InputLayers"}
    require(len(summaries) == len(expected) and {s["split"] for s in summaries} == expected,
            "Missing or duplicate splits")
    pids = re.findall(r"^PID (\d+): (\d+) inference jobs, 0 trainers, 0 reducers, (\d+) gradient commits, "
                      r"(\d+) process starts, (\d+) model changes, (\d+) session reuses, "
                      r"(\d+) B read, (\d+) B written\.$", text, re.MULTILINE)
    active = {pc["pid"] for pc in pcs if pc["runs"]}
    require(len(pids) == len(active) and {int(p[0]) for p in pids} == active, "Missing final PC counters")
    commits = 0
    for report in pids:
        pid, runs, updates, starts, changes, reuses, read, sent = map(int, report)
        rows = [pc for pc in pcs if pc["pid"] == pid]
        require(starts + changes + reuses == runs == total(rows, "runs") and
                total(rows, "readBytes") == read and total(rows, "writeBytes") == sent,
                "Final PC counters disagree with measurements")
        commits += updates
    require(commits == total(summaries, "optimizerSteps"), "Isolated worker update count changed")


def native_transport(text, submissions, runs, local, samples, required):
    seen = "\nVerified native grants" in text or "\nVerified process samples" in text
    if not seen and not required:
        return dict(nativeGrants=None, personalGrants=None, compilerGrants=None,
                    captureAbsent=None, interpreterSamples=None)
    receipts, personal, compiler, absent = one(
        r"Verified native grants, total=(\d+), personal=(\d+), compiler=(\d+), "
        r"dataOnly=True, captureAbsent=(True|False)\.", text)
    observations, interpreters = map(int, one(r"Verified process samples, total=(\d+), python=(\d+)\.", text))
    require(int(receipts) == submissions == int(compiler) + runs and
            local <= int(personal) <= local + int(compiler), "Native grants disagree with measured assignments")
    if local in (0, runs):
        require(int(personal) == (submissions if local else 0), "Compiler grant escaped the selected scope")
    require(observations == samples and not interpreters, "Unexpected interpreter or missing process observations")
    require(not required or absent == "True", "Missing verification with no capture package")
    return dict(nativeGrants=submissions, personalGrants=int(personal), compilerGrants=int(compiler),
                captureAbsent=absent == "True", interpreterSamples=interpreters)


def profile(path, compute_only=False, all_oracles=False, verify_kernels=False):
    data = path.read_bytes()
    text = data.decode("utf-8-sig").replace("\r\n", "\n")
    mode, case, stamp = one(r"Mode=(personal|mixed|network) case=([a-z][a-z0-9-]+) date=(\d{4}-[\d.T:Z-]+)", text)
    scope = dict(mode=mode, case=case, date=stamp, logSha256=hashlib.sha256(data).hexdigest())
    one(r"PASS ONNX desktop cluster, authenticated HTTP \+ SignalR \+ LocalDB \+ Azurite\.", text)
    blocks = re.split(r"(?=^Submitted )", text, flags=re.MULTILINE)
    if case in QUANTIZED:
        error = float(one(r"Verified four-bit reference, rows=7, channels=7, width=32, error=([\d.Ee+-]+)\.",
                          blocks[0]))
        require(math.isfinite(error) and 0 <= error <= 1e-6, "Invalid four-bit reference")
    if case.startswith("generation-"):
        model, torch, ort = one(r"Verified generation reference, model=([a-z0-9-]+), torchRows=(\d+), ortRows=(\d+)\.",
                                blocks[0])
        require(model == case and 0 < int(torch) <= int(ort) == 5, "Wrong generation reference")
        require(not all_oracles or int(torch) == int(ort), "Missing independent generation reference rows")
        scope.update(torchRows=int(torch), ortRows=int(ort))
    else:
        scope.update(torchRows=None, ortRows=None)
    summaries, pcs = [], []
    for order, block in enumerate(blocks[1:], 1):
        summary, rows = request(scope, block, order, verify_kernels)
        summaries.append(summary)
        pcs.extend(rows)
    validate_totals(case, summaries, pcs, text)
    submissions, compiler, worker = map(int, one(
        r"SignalR server durations: .+, (\d+) submissions .+, 0 errors\. "
        r"Peak declared bytes: compiler (\d+), worker (\d+)\.", text))
    require(submissions == total(summaries, "leases"), "SignalR and SQL totals disagree")
    samples, children, resident, private, elapsed = map(int, one(
        r"Samples=(\d+) maxWorkers=(\d+) peakWorkingBytes=(\d+) peakPrivateBytes=(\d+) elapsedMs=(\d+) exit=0", text))
    require(min(samples, resident, private, elapsed) > 0, "Missing process-tree samples")
    peak = dict(scope, submissions=submissions, compilerDeclaredBytes=compiler, workerDeclaredBytes=worker,
                samples=samples, maxWorkers=children, peakWorkingBytes=resident, peakPrivateBytes=private,
                elapsedMs=elapsed, physicalDiskBytes=None, vramBytes=None)
    peak["hostMinimumAvailableKiB"] = (int(one(r"Verified host memory, minimumAvailableKiB=(\d+)\.", text))
                                       if "Verified host memory," in text else None)
    peak.update(native_transport(text, submissions, total(summaries, "runs"), total(summaries, "personalRuns"),
                                 samples, compute_only))
    return summaries, pcs, peak


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reports", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--all-scopes", action="store_true", help="Require every observed case and split in all modes")
    parser.add_argument("--expected-profiles", type=int)
    parser.add_argument("--compute-only", action="store_true", help="Require a build with no sender capture package")
    parser.add_argument("--all-oracles", action="store_true", help="Require a PyTorch reference for every generated row")
    parser.add_argument("--verify-kernels", action="store_true", help="Require V5 kernel profiles for captures and loops")
    args = parser.parse_args()
    summaries, providers, peaks = [], [], []
    modes = defaultdict(set)
    for path in sorted(args.reports.glob("*.log")):
        try:
            rows, pcs, peak = profile(path, args.compute_only, args.all_oracles, args.verify_kernels)
        except ProfileError as error:
            raise SystemExit(f"{path.name}: {error}") from None
        except (ValueError, KeyError):
            raise SystemExit(f"{path.name}: Invalid numeric measurement or missing column") from None
        for row in rows:
            seen = modes[row["case"], row["model"], row["split"]]
            require(row["mode"] not in seen, "Duplicate combination of mode, case, model and split")
            seen.add(row["mode"])
        peaks.append(peak)
        summaries.extend(rows)
        providers.extend(pcs)
    require(peaks and (args.expected_profiles is None or len(peaks) == args.expected_profiles), "Unexpected profile count")
    require(not args.all_scopes or all(len(seen) == 3 for seen in modes.values()), "Missing execution scope")
    args.output.mkdir(parents=True, exist_ok=True)
    for name, rows in (("summary", summaries), ("pcs", providers), ("peaks", peaks)):
        with (args.output / f"profile-{name}.csv").open("w", encoding="utf-8", newline="") as stream:
            writer = csv.DictWriter(stream, fieldnames=rows[0].keys())
            writer.writeheader()
            writer.writerows({k: "NA" if value is None else value for k, value in row.items()} for row in rows)
    print(f"{len(peaks)} profiles, {len(summaries)} requests, {total(summaries, 'runs')} runs, "
          f"{total(summaries, 'leases')} leases, {total(summaries, 'optimizerSteps')} updates, "
          f"{total(summaries, 'crossPcLinks')} cross-PC links.")


if __name__ == "__main__":
    main()
