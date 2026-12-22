"""Build a pinned, auditable cohort from public Hugging Face model metadata."""
import hashlib
import heapq
import itertools
import re
from collections import Counter
from datetime import datetime, timezone
from urllib.parse import urlencode
from urllib.request import Request

from gateway import HUB, decode, fetch, require

REPO = re.compile(r"[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)?")
TAG = re.compile(r"[a-z0-9-]{1,80}")
SHA = re.compile(r"[0-9a-f]{40}")


def pages(tag, pool):
    params = {"sort": "downloads", "direction": -1, "limit": min(1000, pool or 1000),
              "expand": ["sha", "pipeline_tag", "downloads", "private", "gated"]}
    if tag:
        params["pipeline_tag"] = tag
    url = HUB + "?" + urlencode(params, doseq=True)
    while url:
        require(url.startswith(HUB + "?"), "unexpected_hub_origin")
        raw, headers = fetch(Request(url))
        values = decode(raw)
        require(isinstance(values, list), "invalid_hub_page")
        yield from values
        next_page = re.search(r'<([^>]+)>;\s*rel="next"', headers.get("Link", ""))
        require(not next_page or next_page.group(1) != url, "repeated_hub_page")
        url = next_page.group(1) if next_page else None


def eligible(tag, pool, stats):
    seen = set()
    for model in itertools.islice(pages(tag, pool), pool or None):
        stats["scanned"] += 1
        repo = model.get("id", "")
        task = model.get("pipeline_tag") or ""
        if model.get("private") is not False or model.get("gated") is not False:
            stats["restrictedOrUnknown"] += 1
        elif not TAG.fullmatch(task):
            stats["missingTag"] += 1
        elif not REPO.fullmatch(repo) or not SHA.fullmatch(model.get("sha") or ""):
            stats["missingIdentity"] += 1
        elif repo in seen:
            stats["duplicate"] += 1
        else:
            seen.add(repo)
            stats["eligible"] += 1
            yield {"model": repo, "revision": model["sha"], "pipeline": task,
                   "rank": stats["scanned"], "downloads": model.get("downloads")}


def discover(tags, pool, count, selection, seed):
    data = {"capturedUtc": datetime.now(timezone.utc).isoformat(), "pool": pool, "seed": seed,
            "selection": selection, "requestedPerTag": count, "cohorts": {}, "cases": []}

    def ordering(model):
        if selection == "top":
            return model["rank"]
        return hashlib.sha256(f"{seed}/{model['model']}".encode()).digest()

    for tag in dict.fromkeys(tags or [None]):
        require(tag is None or TAG.fullmatch(tag), "invalid_tag")
        stats = Counter()
        models = heapq.nsmallest(count, eligible(tag, pool, stats), key=ordering)
        data["cohorts"][tag or "all"] = dict(stats, selected=len(models))
        data["cases"].extend(models)
    return data
