"""Budgeted, cancellable synthetic inference with metadata-only progress events."""
import re
import threading
import time
from decimal import Decimal
from uuid import uuid4

from cases import check_output, prepare, validate
from gateway import LabError, guid, require

STATES = ("Pending", "Assigned", "InProgress", "Completed", "Failed")


def usd(amount):
    require(re.fullmatch(r"[0-9]{1,6}(?:\.[0-9]{1,16})?", str(amount)), "invalid_usd")
    value = Decimal(str(amount))
    require(0 < value <= 100000, "invalid_usd")
    return value


class Budget:
    """Reserve quoted maxima atomically, retaining them even after timeouts or failed submissions."""
    def __init__(self, total, per_run=None):
        self.total = usd(total)
        self.per_run = usd(per_run) if per_run is not None else self.total
        self.reserved = Decimal(0)
        self._lock = threading.Lock()

    def reserve(self, amount):
        with self._lock:
            require(amount <= self.per_run and self.reserved + amount <= self.total, "budget_exceeded")
            self.reserved += amount


def ticket(api, task, offset=0):
    url = "/runs/" + guid(task)
    page = api.call(url + (f"?offset={offset}" if offset else ""))
    require(guid(page["taskId"]) == task and page["synthetic"] is True, "not_synthetic")
    require(page["status"] in STATES and type(page["terminal"]) is bool)
    return page


def cancel(api, task):
    page = ticket(api, task)
    if not page["terminal"]:
        try:
            api.call("/runs/" + task + "/cancel", {})
        except LabError as exc:
            if str(exc) != "http_409":
                raise
        page = ticket(api, task)
    require(page["terminal"], "cancel_unconfirmed")
    return page


def record_status(report, page):
    report.update(status=page["status"], terminal=page["terminal"])
    if page.get("chargedUsd") is not None:
        charge = page["chargedUsd"]
        report["chargedUsd"] = str(usd(charge)) if Decimal(charge) else "0"


def monitor(api, report, stop, timeout, emit):
    task = report["taskId"]
    deadline = time.monotonic() + timeout
    while True:
        page = ticket(api, task)
        previous = report.get("status")
        record_status(report, page)
        if page["terminal"]:
            break
        if previous != page["status"]:
            emit("progress", report)
        remaining = deadline - time.monotonic()
        require(remaining > 0, "timeout")
        require(not stop.wait(min(3, remaining)), "interrupted")
    require(page["status"] == "Completed", "run_failed")
    graph = api.call("/runs/" + task + "/topology")
    require(guid(graph["taskId"]) == task and graph["synthetic"] is True)
    # A replaced attempt is not evidence that the final job used another device.
    pcs = {node["pc"] for node in graph["nodes"] if node.get("pc") and
           not node.get("replacedBy") and node["status"] == "Completed"}
    report["completedPcs"] = len(pcs)
    if report.get("engine") == "onnx" and report.get("itemCount") == 1:
        stages = [node for node in graph["nodes"] if type(node.get("stage")) is int
                  and node["status"] == "Completed" and not node.get("replacedBy")]
        if stages:
            last = max(node["stage"] for node in stages)
            terminals = [node for node in stages if node["stage"] == last]
            count = terminals[0].get("itemCount")
            require(type(count) is int and 1 <= count <= 1024 and len(terminals) == count
                    and all(node.get("itemCount") == count and type(node.get("itemIndex")) is int for node in terminals)
                    and {node["itemIndex"] for node in terminals} == set(range(count)), "invalid_microbatches")
            report["microbatchCount"] = count
    items = list(page["items"])
    offset = 0
    while page.get("next") is not None:
        require(offset < page["next"] <= 1024, "invalid_cursor")
        offset = page["next"]
        page = ticket(api, task, offset)
        items.extend(page["items"])
    require(all(type(item.get("index")) is int for item in items)
            and {item["index"] for item in items} == set(range(len(items))), "invalid_result_index")
    return sorted(items, key=lambda item: item["index"])


class Batch:
    def __init__(self, mode, api, paths, emit, budget=None, timeout=600):
        self.mode, self.api, self.paths = mode, api, paths
        self.emit, self.budget, self.timeout = emit, budget, timeout
        self.stop = threading.Event()

    def process(self, entry):
        index, case = entry
        report = {"index": index, "synthetic": True}
        start = time.monotonic()
        try:
            report.update(validate(case))
            require(not self.stop.is_set(), "interrupted")
            if self.mode != "plan":
                self._run(case, report)
        except Exception as exc:
            # Neither urllib errors, JSON payloads nor local paths belong in the audit report.
            report["error"] = str(exc) if isinstance(exc, LabError) else "invalid_data"
            if report["error"] in ("unexpected_admission", "charge_above_limit", "not_synthetic",
                                   "http_401", "http_402", "http_429"):
                self.stop.set()
            if report.get("reservedUsd") and not report.get("taskId"):
                rejected = report["error"].startswith("http_4") and report["error"] != "http_408"
                if not rejected and report["error"] != "interrupted":
                    self.stop.set()
                    report["submissionUnknown"] = True
            if report.get("taskId") and not report.get("terminal"):
                try:
                    record_status(report, cancel(self.api, report["taskId"]))
                    report["cancelChecked"] = True
                except Exception:
                    self.stop.set()
                    report["cancelChecked"] = False
        report["wallSeconds"] = round(time.monotonic() - start, 3)
        self.emit("result", report)
        return report

    def _run(self, case, report):
        request = prepare(self.api, case, self.paths, report, self.mode == "inspect")
        if self.mode == "inspect":
            return
        prefix, body, run, outputs = request
        require(not self.stop.is_set(), "interrupted")
        quote = self.api.call(prefix + "/quotes", body)
        require(quote.get("currency") == "USD" and quote.get("transfersBilled") is False
                and quote.get("quoteId"), "invalid_quote")
        amount = usd(quote["maximumUsd"])
        report["maximumUsd"] = str(amount)
        if quote.get("profile") in ("cpu", "gpu", "memory", "unified", "decoder", "decoder-hybrid", "decoder-cpu", "training-gpu"):
            report["priceProfile"] = quote["profile"]
        if quote.get("unit") in ("token", "item", "step"):
            report["unit"] = quote["unit"]
            for key in ("units", "outputUnits"):
                if type(quote.get(key)) is int:
                    report[key] = quote[key]
        if self.mode == "quote":
            return
        require(self.mode == "execute" and self.budget is not None, "execution_disabled")
        require(Decimal(str(float(amount))) == amount, "unrepresentable_usd")
        run.update(quoteId=quote["quoteId"], max_cost_usd=float(amount))
        require(not self.stop.is_set(), "interrupted")
        self.budget.reserve(amount)
        report["reservedUsd"] = str(amount)
        self.emit("reservation", report)
        require(not self.stop.is_set(), "interrupted")
        accepted = self.api.call(prefix + "/runs", body, replay=uuid4().hex)
        report["taskId"] = guid(accepted["taskId"])
        self.emit("submitted", report)
        require(accepted["synthetic"] is True and usd(accepted["maximumUsd"]) <= amount,
                "unexpected_admission")
        items = monitor(self.api, report, self.stop, self.timeout, self.emit)
        require(Decimal(report["chargedUsd"]) <= amount, "charge_above_limit")
        check_output(self.api, items, outputs, case, report)
