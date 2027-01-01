"""Check the real Python SDK against an isolated, loopback-only InfiniteGPU server."""
import json
import sys
import uuid
from urllib.parse import urlsplit

import httpx
import openai


def verify_tools(client: openai.OpenAI) -> None:
    """Three real generations, no external tool traffic. Only the client knows the new reading."""
    model = "Qwen/Qwen2.5-0.5B-Instruct"
    assert client.models.retrieve(model).capabilities["tools"]
    declarations = [dict(type="function", function=dict(
        name="get_temperature", description="Get the current temperature in Celsius for a city.",
        parameters={"type": "object", "properties": {"city": {"type": "string"}},
                    "required": ["city"], "additionalProperties": False}))]
    options = dict(model=model, temperature=0, max_tokens=96, tools=declarations, extra_body={"worker_count": 1})
    chat = client.chat.completions.create
    ordinary = chat(**options, messages=[dict(role="user", content="What is 2 + 2? Answer with the number.")])
    assert ordinary.choices[0].finish_reason == "stop" and not ordinary.choices[0].message.tool_calls
    assert "4" in (ordinary.choices[0].message.content or "")
    print("PASS Qwen ordinary answer with tools enabled, 0/1 false calls.", flush=True)

    messages = [dict(role="user", content="What is the current temperature in Paris? Use get_temperature for Paris.")]
    request = dict(**options, messages=messages, extra_headers={"Idempotency-Key": str(uuid.uuid4())})
    chunks = list(chat(**request, stream=True, stream_options={"include_usage": True}))
    assert chunks[-1].usage and not chunks[-1].choices
    assert [c.finish_reason for event in chunks for c in event.choices if c.finish_reason] == ["tool_calls"]
    calls = [call for event in chunks for c in event.choices for call in (c.delta.tool_calls or [])]
    assert len(calls) == 1 and calls[0].index == 0
    candidate = chat(**request)
    assistant = candidate.choices[0].message
    assert candidate.id == chunks[0].id and candidate.usage == chunks[-1].usage
    assert assistant.content is None and len(assistant.tool_calls) == 1
    call = assistant.tool_calls[0]
    assert call.id == calls[0].id and call.function.arguments == calls[0].function.arguments
    assert call.function.name == "get_temperature" and json.loads(call.function.arguments) == {"city": "Paris"}
    print("PASS Qwen 1/1 expected call, 0 format failures, SDK SSE and JSON replay agree.", flush=True)

    reading = f"{10 + uuid.uuid4().int % 19}.{10 + uuid.uuid4().int % 90}"
    messages.extend([assistant.model_dump(include={"role", "content", "tool_calls"}),
                     dict(role="tool", tool_call_id=call.id, content=json.dumps({"temperature_celsius": reading}))])
    final = chat(**options, messages=messages)
    assert final.choices[0].finish_reason == "stop" and not final.choices[0].message.tool_calls
    assert reading in (final.choices[0].message.content or "")
    print("PASS Qwen copied the unseen client measurement into the final answer.", flush=True)


def verify() -> None:
    url = urlsplit(sys.argv[1])
    if url.scheme != "http" or url.hostname != "127.0.0.1" or not url.port or url.path != "/v1/":
        raise ValueError("An isolated test host is required")
    base = f"http://127.0.0.1:{url.port}/v1/"
    token = sys.stdin.readline().strip()
    if not token.startswith("local-") or len(token) != 54:
        raise ValueError("Expected an ephemeral test credential")
    timeout = 600 if "--tools" in sys.argv else 200
    transport = httpx.Client(timeout=timeout, follow_redirects=False, trust_env=False)
    with openai.OpenAI(api_key=token, base_url=base, http_client=transport, timeout=timeout, max_retries=0) as client:
        if "--tools" in sys.argv:
            return verify_tools(client)
        model = "HuggingFaceTB/SmolLM2-135M"
        assert model in {entry.id for entry in client.models.list().data}
        assert client.models.retrieve(model).id == model
        single = dict(model=model, prompt="Water freezes at zero degrees", temperature=0, stop=[", but"], max_tokens=5,
                      extra_headers={"Idempotency-Key": str(uuid.uuid4())}, extra_body={"worker_count": 3})
        stream = client.completions.create(**single, stream=True, stream_options={"include_usage": True})
        parts = list(stream)
        assert len({part.id for part in parts}) == 1
        assert "".join(c.text for part in parts for c in part.choices) == " Celsius"
        assert [c.finish_reason for part in parts for c in part.choices if c.finish_reason] == ["stop"]
        usage = parts[-1].usage
        assert not parts[-1].choices and (usage.prompt_tokens, usage.completion_tokens, usage.total_tokens) == (5, 3, 8)
        cached = client.completions.create(**single)
        assert cached.id == parts[0].id and cached.choices[0].text == " Celsius"
        assert cached.usage == usage
        print(f"PASS openai {openai.__version__} streaming, replay, stop and usage. Next word: Celsius (5 + 3 tokens).", flush=True)

        batch = client.completions.create(
            model=model, prompt=["The capital of France is", "Water freezes at zero degrees"],
            temperature=0, max_tokens=3, extra_body={"worker_count": 3})
        assert [c.index for c in batch.choices] == [0, 1]
        assert [c.text for c in batch.choices] == [" the capital of", " Celsius, but"]
        assert batch.usage.completion_tokens == 6 and all(c.finish_reason == "length" for c in batch.choices)
        print("PASS openai ordered batch and completion counters.", flush=True)

        if "--chat" in sys.argv:
            # No stop string or token cap. Both independent calls must end on the same real
            # model EOS, with separate job IDs even when the prompt bytes are identical.
            request = dict(
                model=model + "-Instruct", temperature=0, extra_body={"worker_count": 3},
                messages=[{"role": "user", "content": "What is the capital of France? Reply with the city name."}])
            events = list(client.chat.completions.create(**request, stream=True, stream_options={"include_usage": True}))
            assert any(c.delta.role == "assistant" for event in events for c in event.choices)
            text = "".join(c.delta.content or "" for event in events for c in event.choices)
            assert len({event.id for event in events}) == 1
            assert "Paris" in text and all(marker not in text for marker in ("<|im_end|>", "<|endoftext|>", "</s>"))
            assert [c.finish_reason for event in events for c in event.choices if c.finish_reason] == ["stop"]
            used = events[-1].usage
            assert used.completion_tokens > 1 and used.prompt_tokens + used.completion_tokens == used.total_tokens
            ordinary = client.chat.completions.create(**request)
            assert ordinary.id != events[0].id and ordinary.usage == used
            assert ordinary.choices[0].finish_reason == "stop" and ordinary.choices[0].message.content == text
            print(f"PASS openai chat stream and JSON, two distinct tasks, EOS. "
                  f"{used.prompt_tokens} + {used.completion_tokens} = {used.total_tokens} tokens. "
                  + ascii(text)[:180], flush=True)


if __name__ == "__main__":
    try:
        verify()
    except Exception as error:
        # Do not log request headers, keys or unfiltered HTTP responses.
        line = error.__traceback__
        while line.tb_next and line.tb_next.tb_frame.f_code.co_filename == __file__:
            line = line.tb_next
        print(f"SDK failure at line {line.tb_lineno}: {type(error).__name__} (status {getattr(error, 'status_code', '-')})")
        sys.exit(1)
