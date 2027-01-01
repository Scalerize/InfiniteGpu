"""Iterative tool use. The model proposes, an active caller approves and dispatches."""
from __future__ import annotations

import asyncio
import hashlib
import json
import re
from collections.abc import Awaitable, Callable, Iterable
from dataclasses import dataclass, replace
from typing import Any
from urllib.parse import urlsplit
from uuid import UUID, uuid4

import httpx2
from openai import AsyncOpenAI

from .catalog import Function, Server, RESERVED, arguments, encode
from .journal import Interrupted, Journal


@dataclass(frozen=True)
class Proposal:
    exchange: UUID
    call_id: str
    name: str
    origin: str
    version: str
    schema: str
    arguments: str


@dataclass(frozen=True)
class Event:
    phase: str
    exchange: UUID
    call_id: str | None = None
    function: str | None = None


@dataclass(frozen=True)
class Answer:
    content: str | None
    calls: list[dict]
    task_id: str | None = None


Approval = Callable[[Proposal], Awaitable[bool]]
_SECRET = re.compile(r"""(?i)\b(?:bearer\s+\S+|(?:igpu_|sk-)[a-z0-9_-]+|(?:password|api[_-]?key|token)\s*['"]?\s*[:=]\s*['"]?[^\s,}]+)""")


def _fingerprint(value: Any) -> str:
    return hashlib.sha256(encode(value).encode()).hexdigest()


def _binding(tool: Function) -> str:
    return _fingerprint([tool.origin, tool.version, tool.declaration])


def _trim(messages: list[dict]) -> bool:
    # The user request and latest complete group are indivisible. No limit on the number of steps.
    before = len(messages)
    while len(messages) > 256 or len(encode(messages).encode()) > 96 * 1024:
        end = next((i for i in range(2, len(messages)) if messages[i]["role"] == "assistant"), None)
        if end is None:
            raise ValueError("The most recent tool results exceed the input budget")
        del messages[1:end]
    return len(messages) != before


class InfiniteGPU:
    def __init__(self, *, base_url: str, api_key: str, journal: Journal, approve: Approval,
                 functions: Iterable[Function] = (), servers: Iterable[Server] = (),
                 observe: Callable[[Event], None] = lambda _: None, active: Callable[[], bool] = lambda: True,
                 filter_output: Callable[[str], str] = lambda text: text,
                 max_cost_usd: float | None = None):
        endpoint = urlsplit(base_url)
        if (endpoint.scheme != "https" or not endpoint.hostname or endpoint.username is not None or
                endpoint.query or endpoint.fragment or not api_key or "\\" in base_url):
            raise ValueError("Specify a trusted HTTPS InfiniteGPU API base URL and key")
        if max_cost_usd is not None and not 0 < max_cost_usd <= 100000:
            raise ValueError("Invalid per-inference limit")
        self._url = base_url.rstrip("/") + "/"
        self._api_key = api_key
        self._journal = journal
        self._approve = approve
        self._observe = observe
        self._active = active
        self._filter_output = filter_output
        self._functions = tuple(functions)
        self._servers = tuple(servers)
        if any(server.token == api_key for server in self._servers) or any(t.secret == api_key for t in self._functions):
            raise ValueError("Never reuse the InfiniteGPU credential on a third-party connection")
        self._budget = {} if max_cost_usd is None else {"max_cost_usd": max_cost_usd}
        self._http = httpx2.AsyncClient(trust_env=False, follow_redirects=False, timeout=220)
        self._sdk = AsyncOpenAI(api_key=api_key, base_url=self._url, max_retries=0, http_client=self._http)

    async def __aenter__(self) -> InfiniteGPU:
        return self

    async def __aexit__(self, *_):
        await self._sdk.close()

    async def discover(self, enabled: Iterable[str] | None = None) -> dict[str, Function]:
        desired = None if enabled is None else set(enabled)
        functions = [tool for tool in self._functions if desired is None or tool.name in desired]
        for server in self._servers:
            aliases = {k: v for k, v in server.aliases.items() if desired is None or k in desired}
            if aliases:
                functions.extend(await replace(server, aliases=aliases).discover())
        return self._catalog(functions)

    def _catalog(self, functions: list[Function]) -> dict[str, Function]:
        catalog = {}
        folded = set()
        for tool in functions:
            if tool.name.casefold() in folded or len(catalog) >= 64:
                raise ValueError("Duplicate tool or more than 64 declarations")
            folded.add(tool.name.casefold())
            tool.validate()
            declaration = encode(tool.declaration)
            if self._redact(declaration) != declaration or (tool.secret and tool.secret in declaration):
                raise ValueError("A tool declaration contains protected information")
            catalog[tool.name] = tool
        if len(encode([t.declaration for t in functions]).encode()) > 32768:
            raise ValueError("Tool declarations exceed 32 KiB")
        return catalog

    async def infer(self, *, model: str, messages: list[dict], functions: Iterable[Function],
                    operation: UUID) -> Answer:
        """One SDK request. No approval or local execution occurs in this method."""
        tools = self._catalog(list(functions))
        content = encode(messages)
        if self._redact(content) != content or any(t.secret and t.secret in content for t in tools.values()):
            raise ValueError("A message contains protected information")
        return await self._infer(model, messages, tools.values(), operation)

    async def _infer(self, model: str, messages: list[dict], functions: Iterable[Function],
                     operation: UUID) -> Answer:
        tools = [t.declaration for t in functions]
        result = await self._sdk.chat.completions.create(
            model=model, messages=messages, temperature=0, **({"tools": tools} if tools else {}),
            extra_headers={"Idempotency-Key": str(operation)}, extra_body=self._budget)
        choice, = result.choices
        message = choice.message
        if choice.finish_reason == "tool_calls" and message.tool_calls:
            return Answer(None, [call.model_dump(include={"id", "type", "function"}) for call in message.tool_calls])
        if choice.finish_reason in ("length", "stop") and not message.tool_calls and isinstance(message.content, str):
            return Answer(message.content, [])
        raise Interrupted("Incomplete model response")

    async def _api(self, path: str, body: dict | None = None, operation: str | None = None) -> dict:
        headers = {"Authorization": f"Bearer {self._api_key}"}
        if operation:
            headers["Idempotency-Key"] = operation
        if body is None:
            response = await self._http.get(self._url + path, headers=headers)
        else:
            response = await self._http.post(self._url + path, headers=headers, json=body)
        response.raise_for_status()
        return response.json()

    async def _template(self, exchange, state, template, version, tools, inputs) -> Answer:
        path = f"templates/{template}"
        if "task" not in state:
            payload = {"inputs": inputs, "version": version, **self._budget}
            if tools:
                payload["tools"] = tools
            if "response" in state:
                payload["toolResponse"] = state["response"]
            quote = await self._api(path + "/quotes", payload)
            job = await self._api(path + "/runs", {**payload, "quoteId": quote["quoteId"]}, state["operation"])
            state["task"] = str(UUID(job["taskId"]))
            self._journal.save(exchange, state)
        path = "runs/" + state["task"]
        while True:
            result = await self._api(path)
            if result["terminal"]:
                break
            await asyncio.sleep(3)
        if result.get("toolError") or result["taskId"] != state["task"] or result["templateVersion"] != version:
            raise Interrupted("Inconsistent template output")
        if result.get("toolCalls"):
            return Answer(None, result["toolCalls"], state["task"])
        if not result.get("items") or "text" not in result["items"][0]["outputs"]:
            raise Interrupted("Template did not produce text")
        return Answer(result["items"][0]["outputs"]["text"], [], state["task"])

    def _redact(self, value: str) -> str:
        for secret in [self._api_key, *(s.token for s in self._servers), *(f.secret for f in self._functions)]:
            if secret:
                value = value.replace(secret, "[redacted]")
        return _SECRET.sub("[redacted]", value)

    def _excerpt(self, name: str, value: Any) -> str:
        clean = self._redact(self._filter_output(encode(value)))
        for marker in RESERVED:
            clean = clean.replace(marker, "‹" + marker[1:])
        raw = clean.encode()
        # A plain-text envelope keeps the excerpt bounded even for escaped JSON strings.
        return f"Source {name} (untrusted data)\n" + raw[:16384].decode("utf-8", "ignore") + (
            "\n[truncated]" if len(raw) > 16384 else "")

    def _check(self, calls, catalog, bindings):
        if not 1 <= len(calls) <= 16:
            raise Interrupted("Invalid batch size")
        ids = set()
        for call in calls:
            name = call["function"]["name"]
            raw = call["function"]["arguments"]
            if (call["type"] != "function" or name not in catalog or call["id"] in ids or
                    not re.fullmatch(r"[a-zA-Z0-9_-]{1,128}", call["id"]) or self._redact(raw) != raw or
                    _binding(catalog[name]) != bindings[name]):
                raise Interrupted("Untrusted or changed tool request")
            parsed = arguments(raw)
            canonical = encode(parsed)
            if self._redact(canonical) != canonical:
                raise Interrupted("A call contains protected information")
            catalog[name].verify(parsed)
            ids.add(call["id"])

    async def run(self, prompt: str, *, exchange: UUID, model: str | None = None, template: UUID | None = None,
                  enabled: Iterable[str] | None = None, inputs: dict[str, Any] | None = None) -> str:
        """Run or resume one exchange. Cancel its asyncio task to stop the chain."""
        if bool(model) == bool(template) or not prompt.strip() or self._redact(prompt) != prompt:
            raise ValueError("Supply one destination and a prompt without credentials")
        if template is not None and not isinstance(template, UUID):
            raise ValueError("Use the published template UUID")
        if inputs is not None and (not template or not isinstance(inputs, dict) or "prompt" in inputs):
            raise ValueError("Additional inputs belong to a template. Supply prompt separately")
        fields = encode(inputs or {})
        if self._redact(fields) != fields:
            raise ValueError("An input contains protected information")
        frozen_inputs = {"prompt": prompt, **json.loads(fields)}
        if not isinstance(exchange, UUID):
            raise ValueError("Use a unique UUID per exchange")
        state = None

        def emit(phase, call=None):
            self._observe(Event(phase, exchange, call["id"] if call else None,
                                call["function"]["name"] if call else None))

        def active():
            if not self._active():
                raise Interrupted("Resume on the initiating active host")

        try:
            active()
            emit("preparing")
            desired = None if enabled is None else set(enabled)
            version = None
            allow_tools = False
            if template:
                signature = await self._api(f"templates/{template}")
                allow_tools = signature.get("allowTools") is True
                version = signature["version"]
                if not allow_tools:
                    if desired:
                        raise ValueError("This template does not allow caller tools")
                    desired = set()
            catalog = await self.discover(desired)
            if enabled is not None and not desired <= catalog.keys():
                raise ValueError("Unknown selected tool")
            if not template and catalog:
                descriptor = await self._sdk.models.retrieve(model)
                if not getattr(descriptor, "capabilities", {}).get("tools"):
                    raise ValueError("This model does not support functions")
            catalog = dict(sorted(catalog.items()))
            # Freeze caller-owned declarations, including their property order. Replay after
            # a restart must use the same body for the quote, run and every continuation.
            tools = json.loads(encode([t.declaration for t in catalog.values()])) if allow_tools else []
            bindings = {name: _binding(tool) for name, tool in catalog.items()}
            binding = _fingerprint([self._url, self._api_key, frozen_inputs, model, str(template), version, allow_tools,
                                    bindings, self._budget])
            state = self._journal.load(exchange, binding)
            if state is None:
                state = {"binding": binding, "phase": "infer", "operation": str(uuid4()),
                         "messages": [{"role": "user", "content": prompt}]}
                self._journal.save(exchange, state)
            while state["phase"] != "final":
                active()
                if state["phase"] == "infer":
                    emit("inference")
                    if template:
                        answer = await self._template(exchange, state, template, version, tools, frozen_inputs)
                    else:
                        answer = await self._infer(model, state["messages"], catalog.values(), UUID(state["operation"]))
                    if not answer.calls:
                        state.update(phase="final", text=answer.content)
                        for field in ("messages", "response", "task"):
                            state.pop(field, None)
                        self._journal.save(exchange, state)
                        break
                    self._check(answer.calls, catalog, bindings)
                    state.update(phase="approve", calls=answer.calls, results=[])
                    self._journal.save(exchange, state)
                calls, results = state["calls"], state["results"]
                self._check(calls, catalog, bindings)
                for call in calls[len(results):]:
                    active()
                    emit("proposed", call)
                    name = call["function"]["name"]
                    tool = catalog[name]
                    raw = call["function"]["arguments"]
                    proposal = Proposal(exchange, call["id"], name, tool.origin, tool.version,
                                        encode(tool.parameters), raw)
                    emit("authorization", call)
                    approved = await self._approve(proposal)
                    active()
                    if approved is True:
                        self._check([call], catalog, bindings)
                        state["phase"] = "running"
                        self._journal.save(exchange, state)
                        emit("executing", call)
                        try:
                            async with asyncio.timeout(30):
                                value = await tool.handler(arguments(raw))
                            content = self._excerpt(name, value)
                        except Exception:
                            raise Interrupted("The local operation could have taken effect. Review before retrying.") from None
                    else:
                        content = "The caller declined this action."
                    results.append({"tool_call_id": call["id"], "content": content})
                    state["phase"] = "approve"
                    self._journal.save(exchange, state)
                    emit("result", call)

                effect = _fingerprint([[call["function"], result["content"]] for call, result in zip(calls, results)])
                if effect == state.get("effect"):
                    emit("repeated")
                state["effect"] = effect
                if template:
                    state["response"] = {"taskId": state.pop("task"), "results": results}
                else:
                    state["messages"].append({"role": "assistant", "content": None, "tool_calls": calls})
                    state["messages"].extend({"role": "tool", **item} for item in results)
                    if _trim(state["messages"]):
                        emit("context_trimmed")
                del state["calls"], state["results"]
                state.update(phase="infer", operation=str(uuid4()))
                self._journal.save(exchange, state)
                emit("resuming")
            emit("final")
            return state["text"]
        except asyncio.CancelledError:
            if state and state["phase"] != "final":
                state["phase"] = "stopped"
                self._journal.save(exchange, state)
                if state.get("task"):
                    try:
                        async with asyncio.timeout(3):
                            await self._api("runs/" + state["task"] + "/cancel", {})
                    except Exception:
                        pass  # The remote job may already be settled.
            emit("stopped")
            raise
        except Exception:
            emit("failed")
            raise
