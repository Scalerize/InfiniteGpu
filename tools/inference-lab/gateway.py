"""Narrow transport for synthetic runs. Never print HTTP errors, signed URLs or payloads."""
import io
import json
import re
import threading
import time
from http.client import HTTPException
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener
from uuid import UUID

API = "https://api.infinite-gpu.scalerize.fr/v1"
BLOB = "https://infinitegpu.blob.core.windows.net"
HUB = "https://huggingface.co/api/models"
MIB = 1024 * 1024
_connection = threading.local()


class LabError(Exception):
    """Only use constant error codes or HTTP status numbers in this exception."""


def require(condition, code="invalid_response"):
    if not condition:
        raise LabError(code)


def guid(value):
    try:
        return str(UUID(str(value)))
    except ValueError:
        raise LabError("invalid_id") from None


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def fetch(request, limit=8 * MIB):
    if not hasattr(_connection, "opener"):
        _connection.opener = build_opener(NoRedirect)
    for attempt in range(3):
        try:
            with _connection.opener.open(request, timeout=60) as response:
                data = response.read(limit + 1)
                require(len(data) <= limit, "oversize_response")
                return data, response.headers
        except HTTPError as exc:
            exc.close()
            delay = exc.headers.get("Retry-After", "3")
            if (exc.code != 429 or attempt == 2 or request.get_method() == "PUT"
                    or not re.fullmatch(r"[0-9]{1,2}", delay) or int(delay) > 60):
                raise LabError(f"http_{exc.code}") from None
            time.sleep(max(1, int(delay)))
        except (OSError, HTTPException, ValueError):
            raise LabError("network_error") from None


def decode(data):
    try:
        return json.loads(data)
    except ValueError:
        raise LabError("invalid_json") from None


class Gateway:
    def __init__(self, token):
        require(isinstance(token, str) and re.fullmatch(r"[!-~]{1,512}", token), "invalid_key")
        self._token = token
        self.templates_only = None

    def authenticate(self):
        scope = self.call("/key")
        require(scope.get("synthetic") is True, "synthetic_key_required")
        require(type(scope.get("templatesOnly")) is bool, "missing_key_scope")
        self.templates_only = scope["templatesOnly"]

    def call(self, path, body=None, replay=None):
        require(path == "/key" or self.templates_only is not None, "verify_synthetic_key_first")
        headers = {"Authorization": "Bearer " + self._token, "Accept": "application/json"}
        data = None
        if body is not None:
            data = json.dumps(body, allow_nan=False, separators=(",", ":")).encode()
            headers["Content-Type"] = "application/json"
        if replay:
            headers["Idempotency-Key"] = replay
        request = Request(API + path, data=data, headers=headers)
        # A lost POST response is ambiguous. Retry only with the same idempotency key and bytes.
        for attempt in range(3):
            try:
                raw, _ = fetch(request)
                result = decode(raw)
                require(isinstance(result, dict))
                return result
            except LabError as exc:
                transient = str(exc) in ("network_error", "http_502", "http_503", "http_504")
                if not transient or (body is not None and not replay) or attempt == 2:
                    raise
                time.sleep(2 ** attempt)

    @staticmethod
    def _blob(url):
        parsed = urlsplit(url)
        require(f"{parsed.scheme}://{parsed.netloc}" == BLOB and not parsed.fragment,
                "unexpected_storage_origin")
        return url

    def download(self, url, limit=40 * MIB):
        return fetch(Request(self._blob(url)), limit)[0]

    def _put(self, slot, content):
        require(slot["method"] == "PUT" and slot["headers"].get("x-ms-blob-type") == "BlockBlob")
        url = self._blob(slot["uploadUrl"])
        size = content.stat().st_size if isinstance(content, Path) else len(content)
        require(0 < size <= slot["maxBytes"], "invalid_file_size")
        # ONNX files can exceed 1 GiB. Never load the whole model into RAM.
        with (content.open("rb") if isinstance(content, Path) else io.BytesIO(content)) as stream:
            headers = {"Content-Length": str(size), "x-ms-blob-type": "BlockBlob",
                       "Content-Type": "application/octet-stream"}
            fetch(Request(url, data=stream, headers=headers, method="PUT"))
        return guid(slot["uploadId"])

    def upload(self, files, template=None, version=None):
        """One upload group per direct run. Each template input is bound to its published version."""
        if not files:
            return None, {}
        slots = [{"field": "model" if name == "$model" else name, "extension": ext, "model": name == "$model"}
                 for name, (ext, _) in files.items()]
        ids = {}
        if template:
            for slot, (_, content) in zip(slots, files.values()):
                require(not slot.pop("model"), "unexpected_model")
                response = self.call(template + "/inputs", dict(slot, version=version))
                ids[slot["field"]] = self._put(response, content)
            return None, ids
        response = self.call("/uploads", {"files": slots})
        group = guid(response["uploadGroup"])
        for slot in response["files"]:
            name = "$model" if slot["model"] else slot["field"]
            require(name in files and name not in ids, "invalid_upload_slots")
            ids[name] = self._put(slot, files[name][1])
        require(ids.keys() == files.keys(), "missing_upload_slot")
        return group, ids
