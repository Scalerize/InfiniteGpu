"""Offline contract check of all bundled Python examples using OpenAI + HTTPX."""

import ast
import json
import os
import tempfile
from html.parser import HTMLParser
from pathlib import Path
from unittest.mock import patch
from uuid import UUID, uuid4

import httpx
import openai


class Snippets(HTMLParser):
    def __init__(self):
        super().__init__()
        self.values = []
        self.inside = False

    def handle_starttag(self, tag, attrs):
        if tag == 'pre' and dict(attrs).get('aria-label', '').startswith('Python'):
            self.inside = True
            self.values.append('')

    def handle_data(self, data):
        if self.inside:
            self.values[-1] += data

    def handle_endtag(self, tag):
        if tag == 'pre':
            self.inside = False


task, item = str(uuid4()), str(uuid4())
api_key = "local-contract-test"
upload_uri = 'https://storage.example.test/test.npy'
storage_payload = b'local example'
requests = []
operations = set()


def check_key(value):
    assert str(UUID(value)) == value and value not in operations
    operations.add(value)


def reply(client, request, **kwargs):
    del client, kwargs
    url = request.url
    requests.append((request.method, url.path))
    assert url.scheme == 'https'

    def result(data, code=200, **headers):
        return httpx.Response(code, json=data, headers=headers, request=request)

    if request.method == 'PUT':
        assert str(url) == upload_uri + '?temporary=yes'
        assert 'authorization' not in request.headers and 'x-api-key' not in request.headers
        assert request.headers['x-ms-blob-type'] == "BlockBlob"
        assert int(request.headers['content-length']) == len(storage_payload)
        assert request.read() == storage_payload
        return result({}, 201)

    assert url.host == 'api.infinite-gpu.scalerize.fr'
    body = json.loads(request.read()) if request.method == 'POST' else {}
    if url.path.startswith('/v1/'):
        assert request.headers['authorization'] == 'Bearer ' + api_key
        if request.method == 'POST':
            check_key(request.headers['idempotency-key'])
        if url.path == '/v1/completions':
            if isinstance(body['prompt'], list):
                assert request.headers['prefer'] == 'respond-async' and len(body['prompt']) == 2
                return result({'id': 'cmpl-example'}, 202, **{'X-InfiniteGPU-Task-Id': task, 'Retry-After': '1'})
            assert body['max_tokens'] == 1 and body['worker_count'] == 2
            return result({'id': 'cmpl-example', 'object': 'text_completion', 'model': body['model'],
                           'created': 1, 'choices': [{'index': 0, 'text': ' Celsius', 'finish_reason': 'length'}],
                           'usage': {'prompt_tokens': 5, 'completion_tokens': 1, 'total_tokens': 6}})
        if url.path == '/v1/chat/completions':
            assert body['stream'] and body['stream_options']['include_usage']
            assert body['messages'][-1]['role'] == 'user'
            common = {'id': 'chatcmpl-example', 'object': 'chat.completion.chunk', 'created': 1, 'model': body['model']}
            events = [
                {'choices': [{'index': 0, 'delta': {'content': 'Paris'}, 'finish_reason': None}]},
                {'choices': [{'index': 0, 'delta': {}, 'finish_reason': 'stop'}]},
                {'choices': [], 'usage': {'prompt_tokens': 25, 'completion_tokens': 2, 'total_tokens': 27}},
            ]
            sse = ''.join('data: ' + json.dumps({**common, **part}) + '\n\n' for part in events) + 'data: [DONE]\n\n'
            return httpx.Response(200, text=sse, headers={'content-type': 'text/event-stream'}, request=request)
        assert request.method == 'GET' and url.path == '/v1/completions/cmpl-example'
        return result({'id': 'cmpl-example', 'status': 'running'}, 202)
    assert request.headers['x-api-key'] == api_key
    base = '/api/inference/tasks/' + task
    if url.path == base + '/input-url':
        assert body == {'tensorName': 'x', 'fileExtension': 'npy'}
        return result({'blobUri': upload_uri, 'uploadUri': upload_uri + '?temporary=yes'})
    if url.path == base:
        assert request.headers['prefer'] == 'respond-async'
        check_key(body['requestId'])
        binding, = body['bindings']
        assert binding['tensorName'] == 'x'
        if binding['payloadType'] == 'Json':
            assert json.loads(binding['payload']) == [[1, 2]]
        else:
            assert binding['payloadType'] == 'Binary' and binding['fileUrl'] == upload_uri
        return result({'id': item, 'state': 'pending'})
    assert request.method == 'GET' and url.path == '/api/inference/subtasks/' + item
    return result({'id': item, 'state': 'success', 'data': {'x': 42}})


page = Path(__file__).resolve().parents[2] / 'landing' / 'public-inference-api.html'
samples = Snippets()
samples.feed(page.read_text(encoding='utf-8'))
assert len(samples.values) == 6
env = {'INFINITEGPU_API_KEY': api_key, 'INFINITEGPU_TASK_ID': task}
with tempfile.TemporaryDirectory() as work, patch.dict(os.environ, env, clear=True), \
        patch.object(httpx.Client, 'send', reply), \
        patch('socket.socket.connect', side_effect=AssertionError('Network is forbidden in this test')):
    cwd = os.getcwd()
    try:
        os.chdir(work)
        Path('input.npy').write_bytes(storage_payload)
        scope = {}
        for index, value in enumerate(samples.values):
            code = ast.parse(value, f"sample {index+1}")
            exec(compile(code, f"sample {index+1}", 'exec'), scope)
            if index == 0:
                assert scope['result'].choices[0].text == ' Celsius'
            if index == 1:
                scope['client'].close()
        assert scope['result'] == {'x': 42}
    finally:
        os.chdir(cwd)
assert len(requests) == 9 and len(operations) == 5
print("PASS", len(samples.values), "Python examples with OpenAI", openai.__version__, "and", len(requests), "offline requests")
