"""Offline contract check of all bundled Python examples using OpenAI + HTTPX."""

import ast
import json
import os
import struct
import tempfile
from contextlib import ExitStack
from html.parser import HTMLParser
from pathlib import Path
from unittest.mock import patch
from uuid import UUID, uuid4

import httpx
import openai

try:
    import httpx2
except ImportError:
    httpx2 = None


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


text_template, file_template = str(uuid4()), str(uuid4())
text_run, file_run, generation_id = str(uuid4()), str(uuid4()), str(uuid4())
quote_id, upload_id = str(uuid4()), str(uuid4())
api_key = "local-contract-test"
upload_uri = 'https://storage.example.test/test.npy?temporary=yes'
graph_uri = 'https://storage.example.test/model.onnx?temporary=yes'
graph_payload = b'local ONNX fixture'
tasks = {}
# A valid NumPy 1.0 file with two float32 values, without a NumPy dependency.
header = b"{'descr': '<f4', 'fortran_order': False, 'shape': (1, 2), }".ljust(117) + b'\n'
storage_payload = b'\x93NUMPY\x01\x00' + struct.pack('<H', len(header)) + header + struct.pack('<ff', 1, 2)
text_path = '/v1/templates/' + text_template
file_path = '/v1/templates/' + file_template
run_path = '/v1/runs/' + file_run
text_body = {'version': 3, 'inputs': {'prompt': 'The capital of Spain is'}, 'max_cost_usd': 0.01}
items = [{'index': i, 'outputs': {'y': [i]}} for i in range(33)]
requests = []
operations = set()


def check_key(value):
    assert str(UUID(value)) == value and value not in operations
    operations.add(value)


def reply(client, request, **kwargs):
    transport = httpx2 if httpx2 and isinstance(client, httpx2.Client) else httpx
    url = request.url
    requests.append((request.method, url.path))
    assert url.scheme == 'https'

    def result(data, code=200, **headers):
        return transport.Response(code, json=data, headers=headers, request=request)

    if request.method == 'PUT':
        assert str(url) in (upload_uri, graph_uri)
        payload = graph_payload if str(url) == graph_uri else storage_payload
        assert 'authorization' not in request.headers and 'x-api-key' not in request.headers
        assert all(api_key not in value for value in request.headers.values())
        assert request.headers['x-ms-blob-type'] == "BlockBlob"
        assert int(request.headers['content-length']) == len(payload)
        assert request.read() == payload
        return result({}, 201)

    assert url.host == 'api.infinite-gpu.scalerize.fr'
    assert request.headers['authorization'] == 'Bearer ' + api_key
    body = json.loads(request.read()) if request.method == 'POST' else {}
    if url.path.startswith('/v1/tasks/'):
        assert request.method == 'POST'
        task_id = str(UUID(body['taskId']))
        if url.path == '/v1/tasks/training/quote':
            assert body == {'taskId': task_id, 'source': 'huggingface', 'maxTrainingSteps': 4}
            tasks['lora'] = task_id
            return result({'quoteId': quote_id, 'maximumUsd': '0.0004'})
        if url.path == '/v1/tasks/upload-url':
            assert body['fileType'] == 'Model' and body['inputName'] == 'model' and body['fileExtension'] == 'onnx'
            tasks['onnx'] = task_id
            tasks['subtask'] = str(UUID(body['subtaskId']))
            return result({'uploadUri': graph_uri, 'blobUri': 'graph-reference'})
        assert url.path == '/v1/tasks/create'
        if body['source'] == 'huggingface':
            assert task_id == tasks['lora'] and body['type'] == 'Train'
            assert body['quoteId'] == quote_id and body['maxTrainingSteps'] == 4 and body['maxCostUsd'] == 0.01
            assert body['adapterRank'] == 4 and body['model'] and body['prompt']
        else:
            assert body['source'] == 'onnx' and requests[-2] == ('PUT', '/model.onnx')
            assert task_id == tasks['onnx'] and body['initialSubtaskId'] == tasks['subtask']
            assert body['modelUrl'] == 'graph-reference' and body['type'] == 'Inference'
            assert json.loads(body['inference']['bindings'][0]['payload']) == [[1, 2]]
        return result({'id': task_id, 'status': 'Pending'}, 201)
    if url.path == text_path:
        assert request.method == 'GET'
        return result({'version': 3, 'inputs': [{'name': 'prompt', 'kind': 'text'}]})
    if url.path == text_path + '/quotes':
        assert body == text_body
        return result({'quoteId': quote_id, 'maximumUsd': '0.00037'})
    if url.path == file_path + '/inputs':
        assert body == {'field': 'x', 'extension': 'npy'}
        return result({'uploadId': upload_id, 'uploadUrl': upload_uri, 'maxBytes': len(storage_payload), 'version': 7})
    if url.path == run_path:
        assert request.method == 'GET'
        count = requests.count(('GET', run_path))
        assert url.query == (b'offset=32' if count == 3 else b'')
        if count == 1:
            return result({'status': 'Pending', 'terminal': False, 'items': []}, **{'Retry-After': '7'})
        assert count <= 3
        return result({'status': 'Completed', 'terminal': True, 'chargedUsd': '0.0003',
                       'items': items[:32] if count == 2 else items[32:], 'next': 32 if count == 2 else None})
    if request.method == 'POST':
        check_key(request.headers['idempotency-key'])
        assert body['max_cost_usd'] == 0.01
    if url.path == text_path + '/runs':
        assert body == {**text_body, 'quoteId': quote_id}
        return result({'taskId': text_run, 'status': 'Pending'}, 202)
    if url.path == file_path + '/runs':
        assert requests[-2] == ('PUT', '/test.npy')
        assert body == {'version': 7, 'inputs': {'x': {'uploadId': upload_id}}, 'max_cost_usd': 0.01}
        return result({'taskId': file_run, 'status': 'Pending'}, 202)
    if url.path == '/v1/completions':
        if isinstance(body['prompt'], list):
            assert request.headers['prefer'] == 'respond-async' and len(body['prompt']) == 2
            return result({'id': 'cmpl-example'}, 202, **{'X-InfiniteGPU-Task-Id': generation_id, 'Retry-After': '1'})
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
        return transport.Response(200, text=sse, headers={'content-type': 'text/event-stream'}, request=request)
    assert request.method == 'GET' and url.path == '/v1/completions/cmpl-example'
    return result({'id': 'cmpl-example', 'status': 'running'}, 202)


page = Path(__file__).resolve().parents[3] / 'InfiniteGPU' / 'landing' / 'public-inference-api.html'
html = page.read_text(encoding='utf-8')
assert '/api/inference' not in html.lower() and 'x-api-key' not in html.lower()
assert '/tasks/language' not in html
samples = Snippets()
samples.feed(html)
assert len(samples.values) == 8
env = {'INFINITEGPU_API_KEY': api_key, 'INFINITEGPU_TEMPLATE_ID': text_template}
with tempfile.TemporaryDirectory() as work, patch.dict(os.environ, env, clear=True), ExitStack() as stack:
    for module in filter(None, [httpx, httpx2]):
        stack.enter_context(patch.object(module.Client, 'send', reply))
    for target in ['socket.socket.connect', 'socket.getaddrinfo']:
        stack.enter_context(patch(target, side_effect=AssertionError('Network is forbidden in this test')))
    sleep = stack.enter_context(patch('time.sleep'))
    cwd = os.getcwd()
    try:
        os.chdir(work)
        Path('input.npy').write_bytes(storage_payload)
        Path('model.onnx').write_bytes(graph_payload)
        scope = {}
        for index, value in enumerate(samples.values):
            code = ast.parse(value, f"sample {index+1}")
            exec(compile(code, f"sample {index+1}", 'exec'), scope)
            if index == 0:
                assert scope['task_id'] == text_run
                os.environ['INFINITEGPU_TEMPLATE_ID'] = file_template
                scope = {}
            elif index in (1, 2):
                assert scope['task']['id'] == scope['task_id'] == tasks['lora' if index == 1 else 'onnx']
                scope = {}
            elif index == 3:
                assert scope['task_id'] == file_run
            elif index == 4:
                sleep.assert_called_once_with(7)
                assert scope['outputs'] == [item['outputs'] for item in items]
                scope = {}
            elif index == 5:
                assert scope['result'].choices[0].text == ' Celsius'
                stack.callback(scope['client'].close)
            elif index == 6:
                assert scope['event'].usage.total_tokens == 27
                scope = {}
            elif index == 7:
                assert scope['state'].status_code == 202
    finally:
        os.chdir(cwd)
assert len(requests) == 18 and len(operations) == 5
print("PASS", len(samples.values), "Python examples with OpenAI", openai.__version__, "and", len(requests), "offline requests")
