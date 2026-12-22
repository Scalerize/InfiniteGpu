// The same wire request drives the browser and all three snippets.
// Credentials are supplied by the transport, never by these examples.
export const api = "https://api.infinite-gpu.scalerize.fr";
const models = ["HuggingFaceTB/SmolLM2-135M", "Qwen/Qwen2.5-0.5B", "Qwen/Qwen2.5-14B"];
const chatModels = [...models.map((model) => model + "-Instruct"), "TinyLlama/TinyLlama-1.1B-Chat-v1.0"];
const template = { label: "Template ID", placeholder: "Published template UUID" };
const repository = { label: "Hugging Face repository", value: models[0] };
const inputs = {
  label: "Inputs or batch · JSON",
  type: "textarea",
  value: '{"prompt":"The capital of Spain is"}',
  help: "Enter one object or an array of objects. The template sets the batch limit.",
};
const uploadGroup = { label: "Upload group · optional", placeholder: "For uploaded model inputs" };
const field = { label: "Input name", value: "image" };
const file = { type: "file", label: "Local file" };
const runId = { label: "Task or completion ID", placeholder: "Task UUID, cmpl-… or chatcmpl-…" };
const prompt = { label: "Prompt", value: "Water freezes at zero degrees" };
const chat = {
  model: { label: "Model", options: chatModels },
  prompt: { label: "Message", value: "Where is the Louvre?" },
};

export const operations = {
  text: {
    label: "Text completion",
    generation: true,
    fields: {
      model: { label: "Model", options: models },
      prompt,
    },
  },
  chat: { label: "Chat completion", generation: true, fields: chat },
  stream: { label: "Chat · stream tokens", generation: true, fields: chat },
  models: { label: "List completion models", fields: {} },
  inspect: { label: "Inspect a Hugging Face model", fields: { repository } },
  hub: {
    label: "Hugging Face · direct run",
    quote: true,
    fields: {
      repository,
      inputs: { ...inputs, help: "Enter one object or an array of up to 128 objects." },
      uploadGroup,
      signature: {
        label: "Model signature · JSON",
        type: "textarea",
        value: '{"inputs":[{"name":"prompt","kind":"text"}],"outputs":[{"name":"text","kind":"text"}]}',
      },
    },
    hint: "Use Inspect to load the signature and editable inputs for another model.",
  },
  onnx: {
    label: "ONNX · direct run",
    quote: true,
    fields: {
      modelId: { label: "ONNX model upload ID", placeholder: "Upload an ONNX file first" },
      signature: {
        label: "Tensor signature · JSON",
        type: "textarea",
        value: '{"inputs":[{"name":"x","kind":"json"}],"outputs":[{"name":"y","kind":"json"}]}',
      },
      uploadGroup,
      inputs: {
        ...inputs,
        value: '{"x":[[1,2]]}',
        help: "Enter one object or an array of up to 1,024 objects. Keep tensors inside each object.",
      },
    },
    hint: "Match the input and output names to your graph.",
  },
  signature: { label: "Read a template signature", fields: { template } },
  template: {
    label: "Run a template · ONNX or Hugging Face",
    quote: true,
    fields: {
      template,
      version: { label: "Version · optional", type: "number", placeholder: "Current published version" },
      inputs,
    },
  },
  upload: {
    label: "Upload a model or input",
    file: true,
    fields: {
      role: { label: "File type", options: ["ONNX model", "ONNX model and input", "Model input"] },
      field,
      file,
      extraFile: { type: "file", label: "Binary input" },
    },
  },
  templateFile: { label: "Upload a template input", file: true, fields: { template, field, file } },
  result: {
    label: "Read a result",
    fields: {
      runId,
      offset: { label: "Result offset · optional", type: "number", min: 0, max: 100000, placeholder: "Start at 0" },
    },
  },
  topology: { label: "Read the task graph", fields: { runId } },
  receipt: { label: "Read the receipt", fields: { runId } },
  cancel: { label: "Cancel a run", fields: { runId } },
  key: { label: "Check API key permissions", fields: {} },
};

const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const completion = /^(chat)?cmpl-([0-9a-f]{32})$/i;
const exampleId = "00000000-0000-0000-0000-000000000000";

function id(value, preview, name) {
  if (!value && preview) return exampleId;
  if (!uuid.test(value) || value === exampleId) throw Error("Enter a valid " + name + " ID.");
  return value;
}

export function runPath(value, preview = false) {
  const match = completion.exec(value);
  if (match) return (match[1] ? "/chat" : "") + "/completions/" + value;
  return "/runs/" + id(value, preview, "task");
}

export function taskId(value) {
  const match = completion.exec(value);
  return match ? match[2].replace(/^(.{8})(.{4})(.{4})(.{4})(.*)$/, "$1-$2-$3-$4-$5") : value;
}

const isObject = (value) => value !== null && typeof value === "object" && !Array.isArray(value);

function parse(value) {
  try {
    return JSON.parse(value);
  } catch {
    return null;
  }
}

function runInputs(value, op) {
  const data = parse(value);
  if (isObject(data)) return { inputs: data };
  if (!Array.isArray(data) || !data.length || !data.every(isObject))
    throw Error("Enter a JSON object or a non-empty array of objects.");
  if (op === "onnx" && data.length > 1024) throw Error("Use up to 1,024 items per ONNX run.");
  if (op === "hub" && data.length > 128) throw Error("Use up to 128 items per Hugging Face run.");
  return { items: data };
}

function integer(value, max) {
  if (!Number.isInteger(+value) || +value < 1 || +value > max)
    throw Error("Use a whole number from 1 to " + max + ".");
  return +value;
}

function request(op, v, preview) {
  const operation = operations[op];
  if (op === "models" || op === "key") return { path: "/" + op };
  if (op === "cancel") return { path: runPath(v.runId, preview) + "/cancel", method: "POST" };
  if (op === "result") {
    const path = runPath(v.runId, preview);
    if (!path.startsWith("/runs/")) return { path };
    const offset = Number(v.offset ?? 0);
    if (!Number.isInteger(offset) || offset < 0 || offset > 100000)
      throw Error("Enter a whole number from 0 to 100,000 for the result offset.");
    return { path: path + (offset ? "?offset=" + offset : ""), offset };
  }
  if (op === "receipt" || op === "topology")
    return {
      path: "/runs/" + id(taskId(v.runId), preview, "task") + "/" + op,
    };
  if (op === "inspect" || op === "hub") {
    if (!/^[\w.-]+\/[\w.-]+$/.test(v.repository))
      throw Error("Enter a Hugging Face repository in owner/model format.");
    if (op === "inspect") return { path: "/models/inspect", body: { model: v.repository } };
  }
  const route = v.template !== undefined ? "/templates/" + id(v.template, preview, "template") : "";
  if (op === "signature") return { path: route };
  if (operation.file) {
    const paired = v.role === "ONNX model and input";
    const model = v.role === "ONNX model" || paired;
    if (!v.file && !preview) throw Error("Choose a local file.");
    const extension = v.file
      ? /\.([a-z0-9]{1,16})$/i.exec(v.file.name)?.[1].toLowerCase()
      : model
        ? "onnx"
        : "png";
    if (!extension || (model && extension !== "onnx"))
      throw Error("Choose a file with the expected extension.");
    if ((!model || paired) && !v.field) throw Error("Enter the input name.");
    const slot = { field: model ? "model" : v.field, extension };
    if (route) return { path: route + "/inputs", body: slot };
    const files = [{ ...slot, model }];
    if (paired) {
      if (!v.extraFile && !preview) throw Error("Choose a binary input file.");
      const ext = v.extraFile ? /\.([a-z0-9]{1,16})$/i.exec(v.extraFile.name)?.[1].toLowerCase() : "npy";
      if (!ext) throw Error("Choose a file with an extension.");
      files.push({ field: v.field, extension: ext, model: false });
    }
    return { path: "/uploads", body: { files } };
  }
  const max_cost_usd = +v.cap;
  if (!/^\d+(?:\.\d{1,12})?$/.test(v.cap) || max_cost_usd <= 0 || max_cost_usd > 100000)
    throw Error("Set a positive USD limit up to $100,000 with up to 12 decimal places.");
  if (operation.generation) {
    if (!v.prompt.trim()) throw Error("Enter your prompt or message.");
    const stream = op === "stream";
    return {
      path: op === "text" ? "/completions" : "/chat/completions",
      body: {
        model: v.model,
        ...(op === "text" ? { prompt: v.prompt } : { messages: [{ role: "user", content: v.prompt }] }),
        max_tokens: integer(v.tokens, 4096),
        max_cost_usd,
        ...(stream ? { stream, stream_options: { include_usage: true } } : {}),
      },
      stream,
      async: !stream,
    };
  }
  const run = { ...runInputs(v.inputs, op), max_cost_usd };
  if (op === "template") {
    if (v.version) run.version = integer(v.version, 2147483647);
    return { path: route + "/runs", body: run };
  }
  const signature = parse(v.signature);
  if (!isObject(signature)) throw Error("Enter a JSON object for the model signature.");
  const { inputs, outputs, pipeline, revision } = signature;
  if (![inputs, outputs].every((fields) => Array.isArray(fields) && fields.length))
    throw Error("The signature needs inputs and outputs arrays.");
  const definition =
    op === "onnx"
      ? { source: "onnx", model: id(v.modelId, preview, "model upload"), inputs, outputs }
      : {
          source: "huggingface",
          model: v.repository,
          pipeline,
          revision,
          inputs,
          outputs,
          maxNewTokens: integer(v.tokens, 4096),
        };
  if (run.items) definition.maxItems = run.items.length;
  const group = v.uploadGroup ? { uploadGroup: id(v.uploadGroup, false, "upload group") } : {};
  return { path: "/runs", body: { definition, run, ...group } };
}

export function buildRequest(op, fields, preview = false) {
  const options = request(op, fields, preview);
  const flags = operations[op];
  return {
    op,
    method: options.body ? "POST" : "GET",
    paid: Boolean(flags.generation || flags.quote),
    ...options,
  };
}

export function quoteRequest(spec) {
  return { ...spec, path: spec.path.replace(/\/runs$/, "/quotes"), paid: false };
}

export function withQuote(spec, quoteId) {
  const body = spec.body;
  return { ...spec, body: body.run ? { ...body, run: { ...body.run, quoteId } } : { ...body, quoteId } };
}

function fileVariables(spec) {
  return spec.body.files?.length === 2 ? ["INFINITEGPU_FILE", "INFINITEGPU_INPUT"] : ["INFINITEGPU_FILE"];
}

function curl(spec, replayId) {
  const url = api + "/v1" + spec.path;
  const lines = [
    "curl --fail-with-body -sS" +
      (spec.stream ? " -N" : "") +
      (spec.method === "POST" && !spec.body ? " -X POST" : "") +
      " " +
      (spec.path.includes("?") ? "'" + url + "'" : url),
    '  -H "Authorization: Bearer $INFINITEGPU_API_KEY"',
  ];
  if (spec.paid) lines.push('  -H "Idempotency-Key: ' + replayId + '"');
  if (spec.async) lines.push("  -H 'Prefer: respond-async'");
  if (spec.body) {
    // All user data is inside a single-quoted JSON argument, including dollar signs and backticks.
    const payload = JSON.stringify(spec.body, null, 2).replaceAll("'", "'\"'\"'");
    lines.push("  -H 'Content-Type: application/json'", "  --data-raw '" + payload + "'");
  }
  const command = lines.join(" \\\n");
  if (!operations[spec.op].file) return command;
  // A subshell keeps local variables and errors in the upload example.
  const upload = ["(", "slots=$(" + command + ") || exit 1"];
  if (spec.op === "upload") upload.push('printf "%s" "$slots" | jq -r ".uploadGroup"');
  for (const [index, variable] of fileVariables(spec).entries()) {
    upload.push(
      spec.op === "upload"
        ? 'slot=$(printf "%s" "$slots" | jq -e ".files[' + index + ']") || exit 1'
        : 'slot="$slots"',
      'url=$(printf "%s" "$slot" | jq -er ".uploadUrl") || exit 1',
      'curl --fail -sS --proto "=https" -H "x-ms-blob-type: BlockBlob" \\',
      '  -T "$' + variable + '" "$url" || exit 1',
      'printf "%s" "$slot" | jq -r ".uploadId"',
    );
  }
  return [...upload, ")"].join("\n");
}

function python(spec) {
  const file = operations[spec.op].file;
  const lines = ["import os", "import httpx"];
  if (spec.paid) lines.push("from uuid import uuid4");
  lines.push(
    "",
    'url = "' + api + "/v1" + spec.path + '"',
    'headers = {"Authorization": "Bearer " + os.environ["INFINITEGPU_API_KEY"]}',
  );
  if (spec.paid) lines.push('headers["Idempotency-Key"] = str(uuid4())');
  if (spec.async) lines.push('headers["Prefer"] = "respond-async"');
  if (spec.body) {
    // Change JSON literals only outside quoted strings.
    const body = JSON.stringify(spec.body, null, 4).replace(
      /"(?:\\.|[^"\\])*"|true|false|null/g,
      (part) => ({ true: "True", false: "False", null: "None" })[part] ?? part,
    );
    lines.push("data = " + body);
  }
  const args = "url, headers=headers" + (spec.body ? ", json=data" : "") + ", timeout=210";
  if (spec.stream)
    lines.push(
      'with httpx.stream("POST", ' + args + ") as response:",
      "    response.raise_for_status()",
      "    for line in response.iter_lines():",
      "        print(line, flush=True)",
    );
  else {
    lines.push(
      "response = httpx." + spec.method.toLowerCase() + "(" + args + ")",
      "response.raise_for_status()",
    );
    if (spec.op === "upload") lines.push('print(response.json()["uploadGroup"])');
    if (file)
      lines.push(
        spec.op === "upload" ? 'files = response.json()["files"]' : "files = [response.json()]",
        "paths = " + JSON.stringify(fileVariables(spec)),
        "for index, slot in enumerate(files):",
        '    with open(os.environ[paths[index]], "rb") as source:',
        "        size = os.fstat(source.fileno()).st_size",
        '        if size > slot["maxBytes"]:',
        '            raise ValueError("File too large")',
        "        try:",
        '            sent = httpx.put(slot["uploadUrl"], content=source, timeout=300,',
        '                headers={"x-ms-blob-type": "BlockBlob", "Content-Length": str(size)})',
        "        except httpx.HTTPError:",
        '            raise RuntimeError("Storage unavailable") from None',
        "        if not sent.is_success:",
        '            raise RuntimeError(f"Upload failed ({sent.status_code})")',
        '        print(slot["uploadId"])',
      );
    else lines.push("print(response.json())");
  }
  return lines.join("\n");
}

function dotnet(spec) {
  const file = operations[spec.op].file;
  const lines = [
    "using System.Net.Http.Headers;",
    "using System.Text;",
    "using System.Text.Json;",
    "",
    "using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });",
    "client.Timeout = TimeSpan.FromMinutes(5);",
    "using var request = new HttpRequestMessage(HttpMethod." +
      (spec.method === "POST" ? "Post" : "Get") +
      ",",
    '    "' + api + "/v1" + spec.path + '");',
    'request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",',
    '    Environment.GetEnvironmentVariable("INFINITEGPU_API_KEY"));',
  ];
  if (spec.paid) lines.push('request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());');
  if (spec.async) lines.push('request.Headers.Add("Prefer", "respond-async");');
  if (spec.body)
    lines.push(
      'request.Content = new StringContent("""',
      JSON.stringify(spec.body, null, 2),
      '""", Encoding.UTF8, "application/json");',
    );
  lines.push(
    "using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);",
    "response.EnsureSuccessStatusCode();",
  );
  if (spec.stream)
    lines.push(
      "using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());",
      "while (await reader.ReadLineAsync() is string line)",
      "    Console.WriteLine(line);",
    );
  else if (file)
    lines.push(
      "using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());",
      'string[] paths = { "' + fileVariables(spec).join('", "') + '" };',
      "for (int i = 0; i < paths.Length; ++i)",
      "{",
      "    var slot = body.RootElement" + (spec.op === "upload" ? '.GetProperty("files")[i]' : "") + ";",
      "    using var source = File.OpenRead(Environment.GetEnvironmentVariable(paths[i])!);",
      '    if (source.Length > slot.GetProperty("maxBytes").GetInt64()) throw new IOException("File too large");',
      '    using var put = new HttpRequestMessage(HttpMethod.Put, slot.GetProperty("uploadUrl").GetString());',
      '    put.Headers.Add("x-ms-blob-type", "BlockBlob");',
      "    put.Content = new StreamContent(source);",
      "    using var sent = await client.SendAsync(put);",
      "    sent.EnsureSuccessStatusCode();",
      '    Console.WriteLine(slot.GetProperty("uploadId"));',
      "}",
    );
  else lines.push("Console.WriteLine(await response.Content.ReadAsStringAsync());");
  if (spec.op === "upload") lines.push('Console.WriteLine(body.RootElement.GetProperty("uploadGroup"));');
  return lines.join("\n");
}

export function example(language, spec, replayId = crypto.randomUUID()) {
  return { curl, py: python, cs: dotnet }[language](spec, replayId);
}
