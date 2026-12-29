"""Verify the cURL, Python and .NET playground examples without sending any requests.

Run with Python, Node 22+, HTTPX, Bash (Git Bash on Windows) and the .NET 11 SDK.
"""
import argparse
import json
import os
import shutil
import subprocess
import tempfile
from pathlib import Path
from unittest.mock import patch

import httpx

root = Path(__file__).resolve().parents[3] / 'InfiniteGPU'
key = 'local-test-key'
blob = 'https://storage.example.test/file?sig=temp'
slot = {'maxBytes': 100, 'uploadId': 'example', 'uploadUrl': blob}
slot_response = {**slot, 'files': [slot, slot], 'uploadGroup': 'group'}
cases = json.loads(subprocess.check_output(['node', '--input-type=module', '-e', r"""
import assert from "node:assert/strict";
import { operations, buildRequest, example, api, quoteRequest, withQuote } from './landing/examples.js';
const id = "46ee7e64-0a0a-47ef-aa50-a43eb7be94e0";
const data = [];
function record(spec) {
    const snippets = Object.fromEntries(["curl", "py", "cs"].map(lang => [lang, example(lang, spec)]));
    data.push({spec, snippets, url: api + "/v1" + spec.path, file: !!operations[spec.op].file});
}
for (const [op, operation] of Object.entries(operations)) {
    const values = Object.fromEntries(Object.entries(operation.fields)
        .map(([name, field]) => [name, field.value ?? field.options?.[0] ?? ""]));
    Object.assign(values, {cap: "0.01", tokens: "16", runId: id, modelId: id});
    if (values.template !== undefined) values.template = id;
    if (values.prompt) values.prompt = "It's $HOME. $(printf danger) true null 🌍";
    if (operation.file) values.file = {name: op === "upload" ? "file.onnx" : "file.png"};
    if (op === "upload") Object.assign(values, {role: "ONNX model and input", extraFile: {name: "input.npy"}});
    record(buildRequest(op, values));
    if (op === "result") {
        const page = buildRequest(op, {...values, offset: "32"});
        assert.equal(page.path, "/runs/" + id + "?offset=32");
        assert.equal(page.method, "GET");
        assert.equal(page.paid, false);
        assert.equal(page.body, undefined);
        record(page);
        for (const offset of [-1, 0.1, 100001, "https://foreign.test", "1&key=a"])
            assert.throws(() => buildRequest(op, {...values, offset}));
        const runId = "cmpl-" + id.replaceAll("-", "");
        assert.equal(buildRequest(op, {runId, offset: 32}).path, "/completions/" + runId);
    }
    if (!operation.quote) continue;
    const items = op === "onnx"
        ? [{x: [[1, 2], [3, 4]]}, {x: [[-5, 6], [7, 0]]}]
        : [{prompt: "It's $HOME. $(printf danger) true null 🌍"}, {prompt: "Second"}];
    const make = input => buildRequest(op, {...values, inputs: JSON.stringify(input)});
    const batch = make(items);
    const payload = spec => op === "template" ? spec.body : spec.body.run;
    assert.deepEqual(payload(batch), {items, max_cost_usd: 0.01});
    assert.deepEqual(payload(make(items[0])), {inputs: items[0], max_cost_usd: 0.01});
    assert.deepEqual(payload(make([items[0]])).items, [items[0]]);
    for (const invalid of [[], [null], [1], [items[0], []], null, "test"])
        assert.throws(() => make(invalid), /array of objects/);
    if (op === "template") {
        assert.equal(batch.body.definition, undefined);
        assert.equal(payload(make(Array(129).fill(items[0]))).items.length, 129);
    } else {
        const limit = op === "onnx" ? 1024 : 128;
        assert.equal(batch.body.definition.maxItems, items.length);
        assert.equal(make(Array(limit).fill(items[0])).body.definition.maxItems, limit);
        assert.throws(() => make(Array(limit + 1).fill(items[0])), /items per/);
    }
    const quote = quoteRequest(batch);
    assert.equal(quote.paid, false);
    assert.equal(quote.path, op === "template" ? "/templates/" + id + "/quotes" : "/quotes");
    const run = withQuote(batch, "fixture-quote");
    assert.deepEqual(payload(run), {...payload(quote), quoteId: "fixture-quote"});
    assert.equal(payload(quote).quoteId, undefined);
    record(quote);
    record(run);
}
console.log(JSON.stringify(data));
"""], cwd=root))


def compare(actual):
    for case in cases:
        spec = case['spec']
        request = actual.pop(0)
        assert request['url'] == case['url'], spec['op']
        assert request['method'] == spec['method'], spec['op']
        assert request['body'] == spec.get('body'), spec['op']
        assert request['auth'] == 'Bearer ' + key, spec['op']
        assert bool(request['id']) == spec['paid'], spec['op']
        assert (request['prefer'] == 'respond-async') == spec.get('async', False), spec['op']
        for _ in range(2 if spec['op'] == 'upload' else int(case['file'])):
            put = actual.pop(0)
            assert put['url'] == blob and put['method'] == 'PUT' and not put['auth']
    assert not actual


def python_examples():
    actual = []

    def accept(client, request, **kwargs):
        headers = request.headers
        data = request.read()
        if request.method == 'PUT':
            assert headers['x-ms-blob-type'] == 'BlockBlob' and data == b'example'
        actual.append({'url': str(request.url), 'method': request.method,
                       'auth': headers.get('authorization'), 'id': headers.get('idempotency-key'),
                       'prefer': headers.get('prefer'),
                       'body': json.loads(data) if request.method == 'POST' and data else None})
        return httpx.Response(200, request=request, json=slot_response)

    with patch.object(httpx.Client, 'send', accept), \
            patch('socket.getaddrinfo', side_effect=AssertionError('No network')), \
            patch('socket.socket.connect', side_effect=AssertionError('No network')), \
            patch('builtins.print'):
        for case in cases:
            exec(compile(case['snippets']['py'], case['spec']['op'], 'exec'), {})
    compare(actual)


def curl_examples(work):
    bash = 'C:/Program Files/Git/bin/bash.exe' if os.name == 'nt' else shutil.which('bash')
    script = r"""
set -eu
curl() {
  printf '%s\0' "$@" __END__ >&2
  printf '%s' "$SLOT"
}
jq() {
  case "$2" in
    .files*) printf '%s' "$SLOT" ;;
    .uploadUrl) printf '%s' "$BLOB" ;;
    *) printf '%s' test ;;
  esac
}
"""
    script += '\n'.join(case['snippets']['curl'] for case in cases)
    captured = subprocess.run([bash, '--noprofile', '--norc', '-s'], input=script.encode(),
                              env={**os.environ, 'SLOT': json.dumps(slot_response), 'BLOB': blob},
                              capture_output=True, check=True, cwd=work).stderr.decode()
    actual = []
    for line in captured.split('__END__\0')[:-1]:
        args = line.rstrip('\0').split('\0')
        url, = [arg for arg in args if arg.startswith('https://')]
        headers = dict(args[i+1].split(': ', 1) for i, v in enumerate(args) if v == '-H')
        data = json.loads(args[args.index('--data-raw') + 1]) if '--data-raw' in args else None
        method = 'PUT' if '-T' in args else 'POST' if data or '-X' in args else 'GET'
        actual.append({'url': url, 'method': method, 'body': data, 'auth': headers.get('Authorization'),
                       'id': headers.get('Idempotency-Key'), 'prefer': headers.get('Prefer')})
    compare(actual)


def dotnet_examples(work):
    (work / 'Offline.csproj').write_text("""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>""")
    (work / 'NuGet.Config').write_text('<configuration><packageSources><clear /></packageSources></configuration>')
    source = "using System.Net.Http.Headers;\nusing System.Text;\nusing System.Text.Json;\n"
    handler = 'new HttpClientHandler { AllowAutoRedirect = false }'
    for case in cases:
        snippet = case['snippets']['cs']
        assert snippet.count(handler) == 1
        source += "{\n" + snippet.split('\n\n', 1)[1].replace(handler, 'new Offline()') + "\n}\n"
    source += """
class Offline : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        string Read(string name) => req.Headers.TryGetValues(name, out var values) ? values.Single() : null;
        Console.WriteLine("WIRE:" + JsonSerializer.Serialize(new {
            url = req.RequestUri.AbsoluteUri, method = req.Method.Method, auth = Read("Authorization"),
            id = Read("Idempotency-Key"), prefer = Read("Prefer"),
            body = req.Method == HttpMethod.Post && req.Content != null ?
                JsonDocument.Parse(await req.Content.ReadAsStringAsync(token)) : null
        }));
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
            Content = new StringContent(Environment.GetEnvironmentVariable("SLOT"))
        };
    }
}
"""
    (work / 'Program.cs').write_text(source, encoding='utf-8')
    env = {**os.environ, 'SLOT': json.dumps(slot_response), 'DOTNET_CLI_TELEMETRY_OPTOUT': '1'}
    build = subprocess.run(['dotnet', 'build', 'Offline.csproj', '-c', 'Release', '-m:1', '--nologo'],
                           cwd=work, capture_output=True, env=env)
    assert build.returncode == 0, (build.stderr + build.stdout).decode(errors='replace')
    result = subprocess.run(['dotnet', 'bin/Release/net11.0/Offline.dll'],
                            cwd=work, capture_output=True, env=env)
    assert result.returncode == 0, (result.stderr + result.stdout).decode(errors='replace')
    compare([json.loads(line[5:]) for line in result.stdout.splitlines() if line.startswith(b'WIRE:')])


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--skip-dotnet', action='store_true', help='Run only the cURL and Python transports.')
args = parser.parse_args()
with tempfile.TemporaryDirectory() as folder:
    directory = Path(folder)
    file = directory / 'input file.onnx'
    file.write_bytes(b'example')
    with patch.dict(os.environ, {'INFINITEGPU_API_KEY': key, 'INFINITEGPU_FILE': str(file),
                                 'INFINITEGPU_INPUT': str(file)}):
        python_examples()
        curl_examples(directory)
        if not args.skip_dotnet:
            dotnet_examples(directory)
print('PASS', len(cases), 'requests ×', 2 if args.skip_dotnet else 3, 'languages, with HTTP transports intercepted')
