"""Synthetic InfiniteGPU inference lab. Python 3.10+, standard library only."""
import argparse
import getpass
import hashlib
import json
import math
import os
import signal
import sys
import threading
import warnings
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from datetime import datetime, timezone
from decimal import Decimal
from pathlib import Path

from cases import validate
from catalog import discover
from gateway import Gateway, LabError, decode, guid, require
from runner import Batch, Budget, cancel, record_status, ticket

ROOT = Path(__file__).resolve().parent


def parser():
    cli = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    actions = cli.add_subparsers(dest="action", required=True)
    hub = actions.add_parser("discover", help="Read public Hub metadata and freeze a cohort")
    hub.add_argument("--tag", action="append", help="Repeat for per-tag cohorts. Default covers all tags.")
    hub.add_argument("--pool", type=int, default=100, help="Rows per cohort. 0 traverses all pages.")
    hub.add_argument("--count", type=int, default=5, help="Number to select per cohort")
    hub.add_argument("--selection", choices=("sample", "top"), default="sample")
    hub.add_argument("--seed", type=int, default=42)
    hub.add_argument("--out", type=Path, required=True)
    run = actions.add_parser("run", allow_abbrev=False, help="Plan offline unless a mode is supplied")
    run.add_argument("manifest", type=Path, nargs="?", default=ROOT / "smoke.json")
    mode = run.add_mutually_exclusive_group()
    mode.add_argument("--inspect", dest="mode", action="store_const", const="inspect",
                      help="Resolve signatures. Direct ONNX uploads the model.")
    mode.add_argument("--quote", dest="mode", action="store_const", const="quote",
                      help="Stage inputs and request price ceilings")
    mode.add_argument("--execute", dest="mode", action="store_const", const="execute",
                      help="Submit billable synthetic runs within an explicit cumulative budget")
    run.set_defaults(mode="plan")
    run.add_argument("--budget-usd", help="Cumulative USD ceiling, required with --execute")
    run.add_argument("--per-run-usd", help="Optional additional USD ceiling per job")
    run.add_argument("--workers", type=int, default=1, choices=range(1, 5))
    run.add_argument("--timeout", type=int, default=600, help="Cancel after this many seconds of polling")
    run.add_argument("--file", action="append", default=[], metavar="ALIAS=PATH", help="Allow a local file")
    run.add_argument("--report", type=Path, help="New JSONL report. Automatic with --execute.")
    for name in ("status", "cancel"):
        command = actions.add_parser(name, help=name.capitalize() + " one synthetic job")
        command.add_argument("task_id")
    return cli


def client():
    value = os.getenv("INFINITEGPU_SYNTHETIC_KEY")
    if not value:
        require(sys.stdin.isatty(), "interactive_key_required")
        with warnings.catch_warnings():
            warnings.simplefilter("error", getpass.GetPassWarning)
            value = getpass.getpass("Synthetic API key (hidden) > ")
    api = Gateway(value)
    api.authenticate()
    return api


def summary(rows, sampled=False):
    n = len(rows)
    verified = [r for r in rows if r.get("completedPcs") and r.get("referencePassed")
                and r.get("outputChecked") and r.get("status") == "Completed" and not r.get("error")]
    result = {"selected": n, "inspected": sum(bool(r.get("inspected")) for r in rows),
              "quoted": sum("maximumUsd" in r for r in rows),
              "completed": sum(r.get("status") == "Completed" for r in rows),
              "outputsChecked": sum(bool(r.get("outputChecked")) for r in rows),
              "referencesPassedOnPc": len(verified),
              "singlePc": sum(r["completedPcs"] == 1 for r in verified),
              "multiplePcs": sum(r["completedPcs"] > 1 for r in verified),
              "unknownCharges": sum(("taskId" in r or r.get("submissionUnknown", False))
                                    and "chargedUsd" not in r for r in rows),
              "errors": Counter(r["error"] for r in rows if "error" in r)}
    result["totalQuotedUsd"] = str(sum(Decimal(r.get("maximumUsd", "0")) for r in rows))
    for label in ("reservedUsd", "chargedUsd"):
        result[label] = str(sum(Decimal(r.get(label, "0")) for r in rows))
    if sampled and n and result["completed"] and len({r["model"] for r in rows if "model" in r}) == n:
        p, z = len(verified) / n, 1.959963984540054
        lower = (p + z*z/(2*n) - z*math.sqrt((p*(1-p) + z*z/(4*n))/n)) / (1 + z*z/n)
        result["wilson95Lower"] = round(max(0, lower), 6)
    return result


def perform(args):
    if args.mode == "execute":
        require(args.budget_usd, "explicit_budget_required")
        budget = Budget(args.budget_usd, args.per_run_usd)
        if args.report is None:
            timestamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
            args.report = ROOT.parents[1] / "artifacts" / "inference-lab" / (timestamp + ".jsonl")
    else:
        require(args.budget_usd is None and args.per_run_usd is None, "budget_for_execution_only")
        budget = None
    require(0 < args.timeout <= 86400, "invalid_timeout")
    paths = {}
    for pair in args.file:
        alias, _, path = pair.partition("=")
        require(alias and path and alias not in paths, "invalid_file_alias")
        paths[alias] = Path(path)
    raw = args.manifest.read_bytes()
    manifest = decode(raw)
    cases = manifest["cases"]
    require(isinstance(cases, list) and cases, "empty_manifest")
    for case in cases:
        validate(case)
    api = None if args.mode == "plan" else client()
    if api and api.templates_only:
        require(all("template" in c for c in cases), "template_only_key")
    lock = threading.Lock()
    with ExitStack() as context:
        report = None
        if args.report:
            args.report.parent.mkdir(parents=True, exist_ok=True)
            report = context.enter_context(args.report.open("x", encoding="utf-8"))
            print("Report", args.report, file=sys.stderr)

        def emit(event, data):
            line = json.dumps(dict(data, event=event, synthetic=True, utc=datetime.now(timezone.utc).isoformat()),
                              separators=(",", ":"))
            with lock:
                if report:
                    print(line, file=report, flush=True)
                print(line, flush=True)

        batch = Batch(args.mode, api, paths, emit, budget, args.timeout)
        emit("start", {"mode": args.mode, "count": len(cases), "workers": args.workers,
                       "manifestSha256": hashlib.sha256(raw).hexdigest(),
                       "budgetUsd": str(budget.total) if budget else None})
        previous = signal.signal(signal.SIGINT, lambda *_: batch.stop.set())
        context.callback(signal.signal, signal.SIGINT, previous)
        with ThreadPoolExecutor(max_workers=args.workers) as pool:
            rows = list(pool.map(batch.process, enumerate(cases, 1)))
        cohorts = manifest.get("cohorts", {})
        sampled = manifest.get("selection") == "sample"
        if len(cohorts) > 1:
            for tag in cohorts:
                subset = [r for r in rows if r.get("pipeline") == tag]
                emit("cohort", {"pipeline": tag, **summary(subset, sampled)})
        emit("summary", summary(rows, sampled and len(cohorts) == 1))
        return 1 if any("error" in row for row in rows) else 0


def main(argv=None):
    cli = parser()
    if argv is None:
        argv = sys.argv[1:]
    args = cli.parse_args(argv or ["run"])
    try:
        if args.action == "discover":
            require(args.pool >= 0 and args.count > 0 and (not args.pool or args.count <= args.pool),
                    "invalid_sample_size")
            require(not args.out.exists(), "output_exists")
            data = discover(args.tag, args.pool, args.count, args.selection, args.seed)
            args.out.parent.mkdir(parents=True, exist_ok=True)
            with args.out.open("x", encoding="utf-8") as file:
                json.dump(data, file, indent=2)
            print(json.dumps(data["cohorts"]))
            return 0 if data["cases"] else 1
        if args.action == "run":
            return perform(args)
        task = guid(args.task_id)
        page = (cancel if args.action == "cancel" else ticket)(client(), task)
        report = {"taskId": task, "synthetic": True}
        record_status(report, page)
        print(json.dumps(report))
        return 0
    except LabError as exc:
        print(str(exc), file=sys.stderr)
    except FileExistsError:
        print("output_exists", file=sys.stderr)
    except (OSError, EOFError, ValueError, TypeError, KeyError, AttributeError, getpass.GetPassWarning):
        print("Check the manifest, file paths and terminal.", file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main())
