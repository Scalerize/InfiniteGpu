import {
  api,
  buildRequest,
  example,
  operations,
  quoteRequest,
  runPath,
  taskId,
  withQuote,
} from "./examples.js";

// This markup is constant. API data and editable fields always go through textContent or value.
document.getElementById("playground").innerHTML = `
  <div class="w-editor">
    <div class="w-params">
      <fieldset id="w-definition">
        <label class="w-field">Operation<select id="w-op"></select></label>
        <div class="w-param-note" hidden id="w-instructions"></div>
        <fieldset id="w-fields"></fieldset>
        <div class="short" id="w-limits">
          <label class="w-field" id="w-token-field">Max tokens
            <input id="w-tokens" type="number" step="1" min="1" max="4096" value="16">
          </label>
          <label class="w-field">Max cost (USD)
            <input id="w-cap" type="number" step="any" min="0.000000000001" max="100000" value="0.01">
          </label>
        </div>
      </fieldset>
      <div class="w-run" id="w-runarea">
        <label class="w-field" for="w-key">API key · optional for a demo</label>
        <div class="w-key">
          <input type="password" id="w-key" placeholder="Paste a key for a live request" autocomplete="off" autocapitalize="off" spellcheck="false">
          <button type="button" id="w-clear">Clear</button>
        </div>
        <span class="w-small" id="w-destination"></span>
        <div class="w-flex">
          <button class="w-primary" id="w-run">Run demo</button>
          <span class="w-small" id="w-price"></span>
        </div>
      </div>
      <div class="w-runhelp" id="w-help" hidden>
        <strong id="w-env-title"></strong>
        <span id="w-env-copy"></span><code>INFINITEGPU_API_KEY</code>
        <button class="w-line" id="w-back">Try in cURL</button>
      </div>
      <p class="w-small" id="w-warning" role="alert" hidden></p>
    </div>
    <div class="w-codebox">
      <div class="w-topbar">
        <div class="w-languages" role="group" aria-label="Code example">
          <button data-lang="curl" aria-pressed="true">cURL</button>
          <button data-lang="py" aria-pressed="false">Python</button>
          <button data-lang="cs" aria-pressed="false">.NET</button>
        </div>
        <button id="w-copy" aria-label="Copy example">
          <svg aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.7" viewBox="0 0 20 20"><rect x="7" y="7" width="10" height="10" rx="2"/><path d="M4 13H3V3h10v1"/></svg>
          <span id="w-copylabel" role="status">Copy</span>
        </button>
      </div>
      <pre class="w-src" id="w-src" aria-label="Code sample" tabindex="0"></pre>
      <div class="w-codefoot">
        <span id="w-footnote"></span>
        <div id="w-reply" hidden>
          <div class="w-reply-head" role="status"><strong id="w-status"></strong><span id="w-charge"></span></div>
          <div class="w-result" id="w-answer" tabindex="0"></div>
          <nav class="w-flex" id="w-pages" aria-label="Result pages" hidden>
            <button type="button" id="w-prev" aria-controls="w-answer" aria-label="Previous page">Previous</button>
            <span id="w-position" role="status"></span>
            <button type="button" id="w-next" aria-controls="w-answer" aria-label="Next page">Next</button>
          </nav>
          <div class="w-flex" id="w-downloads" hidden></div>
          <div class="w-flex" id="w-tools">
            <button id="w-use" hidden>Use these fields</button>
            <button id="w-watch" hidden>Stop watching</button>
            <button id="w-cancel" hidden>Cancel run</button>
            <button id="w-receipt" hidden>Read receipt</button>
          </div>
        </div>
      </div>
    </div>
  </div>`;

const byId = (id) => document.getElementById("w-" + id);
const op = byId("op"),
  key = byId("key"),
  run = byId("run"),
  code = byId("src");
const languageButtons = document.querySelectorAll("[data-lang]");
const toastTimers = new WeakMap();

async function copy(element, label) {
  try {
    await navigator.clipboard.writeText(element.textContent);
    label.textContent = "Copied";
  } catch {
    const range = document.createRange();
    range.selectNodeContents(element);
    getSelection().removeAllRanges();
    getSelection().addRange(range);
    label.textContent = "Selected";
  }
  clearTimeout(toastTimers.get(label));
  toastTimers.set(
    label,
    setTimeout(() => {
      label.textContent = "Copy";
    }, 2500),
  );
}

function highlight(content) {
  // Never interpret API inputs as markup, even inside code samples.
  const parts = document.createDocumentFragment();
  const tokens =
    /"(?:\\.|[^"\\])*"|--?[\w-]+|\b(?:curl|import|from|using|await|var|new|true|false|True|False)\b|\b\d+(?:\.\d+)?\b/g;
  let index = 0;
  for (const match of content.matchAll(tokens)) {
    const value = match[0];
    const token = document.createElement("span");
    token.className = value.startsWith('"')
      ? value.includes("INFINITEGPU_")
        ? "w-env"
        : "w-str"
      : value.startsWith("-")
        ? "w-arg"
        : /^\d/.test(value)
          ? "w-num"
          : "w-verb";
    token.textContent = value;
    parts.append(content.slice(index, match.index), token);
    index = match.index + value.length;
  }
  parts.append(content.slice(index));
  code.replaceChildren(parts);
}

function showError(message) {
  byId("warning").textContent = message;
  byId("warning").hidden = !message;
}

function reply(title, content, amount = "") {
  byId("reply").hidden = false;
  byId("status").textContent = title;
  byId("status").dataset.tone = /failed|cancelled/i.test(title)
    ? "error"
    : /pending|running|progress|streaming|queued|sending|uploading/i.test(title)
      ? "active"
      : "success";
  byId("answer").textContent = typeof content === "string" ? content : JSON.stringify(content, null, 2);
  byId("answer").scrollTop = 0;
  byId("pages").hidden = true;
  byId("charge").textContent = amount;
  const downloads = byId("downloads");
  downloads.replaceChildren();
  for (const item of content?.items ?? []) {
    for (const [name, field] of Object.entries(item.outputs || {})) {
      if (!field?.url) continue;
      const link = document.createElement("a");
      const url = signedBlob(field.url);
      if (!url) continue;
      link.textContent = "Download " + name + " · item " + (item.index + 1);
      link.href = url.href;
      link.target = "_blank";
      link.rel = "noopener noreferrer";
      downloads.append(link);
    }
  }
  downloads.hidden = !downloads.childElementCount;
}

let language = "curl",
  watcher,
  quoteTimer,
  controller,
  task,
  page,
  quote,
  operationId;
let watching = false,
  replayId,
  directFields,
  templateFields;
const clearTask = () => {
  watching = false;
  clearTimeout(watcher);
  task = null;
  page = null;
  byId("pages").hidden = true;
  byId("receipt").textContent = "Read receipt";
  byId("watch").hidden = byId("cancel").hidden = byId("receipt").hidden = true;
};

function reset() {
  controller?.abort();
  controller = null;
  clearTask();
  clearTimeout(quoteTimer);
  quote = operationId = null;
  replayId = crypto.randomUUID();
  byId("downloads").replaceChildren();
  byId("use").hidden = byId("reply").hidden = true;
  byId("use").onclick = null;
  byId("answer").textContent = "";
  byId("definition").disabled = key.readOnly = false;
  showError("");
}

function field(name, definition, value) {
  const { type = "text", label, options, placeholder } = definition;
  const wrapper = document.createElement("label");
  wrapper.className = "w-field";
  const input = document.createElement(options ? "select" : type === "textarea" ? "textarea" : "input");
  if (options) for (const item of options) input.add(new Option(item, item));
  else if (type !== "textarea") input.type = type;
  if (type === "number") {
    input.min = definition.min ?? 1;
    if (definition.max !== undefined) input.max = definition.max;
  }
  if (type === "textarea") input.rows = 3;
  input.autocomplete = "off";
  input.spellcheck = false;
  input.id = "w-" + name;
  if (placeholder) input.placeholder = placeholder;
  if (type !== "file") input.value = value ?? definition.value ?? options?.[0] ?? "";
  wrapper.append(label, input);
  if (definition.help) {
    const help = document.createElement("span");
    help.className = "w-param-note";
    help.id = input.id + "-help";
    help.textContent = definition.help;
    input.setAttribute("aria-label", label);
    input.setAttribute("aria-describedby", help.id);
    wrapper.append(help);
  }
  return wrapper;
}

function choose(name, initial = {}) {
  reset();
  op.value = name;
  const { fields, hint, generation, quote } = operations[name];
  byId("fields").replaceChildren(
    ...Object.entries(fields).map(([id, entry]) => field(id, entry, initial[id])),
  );
  byId("fields").hidden = !Object.keys(fields).length;
  byId("limits").hidden = !(generation || quote);
  byId("token-field").hidden = !generation && name !== "hub";
  byId("instructions").hidden = !hint;
  byId("instructions").textContent = hint || "";
  refresh();
}

function values() {
  const result = { cap: byId("cap").value, tokens: byId("tokens").value };
  for (const name of Object.keys(operations[op.value].fields)) {
    const input = byId(name);
    result[name] = input.files ? input.files[0] : name === "prompt" ? input.value : input.value.trim();
  }
  return result;
}

const money = (value) =>
  "$" + Number(value).toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 12 });

function actionLabel(live, needsQuote, generation, file) {
  if (controller) return ["Working…", ""];
  if (!live) return ["Run demo", "Simulated · $0.00"];
  if (task?.active) return ["Run in progress", ""];
  if (task && (generation || needsQuote)) return ["Prepare another run", ""];
  if (needsQuote && !quote) return ["Get quote", "No charge"];
  if (generation || needsQuote) {
    const cap = money(quote?.maximumUsd ?? byId("cap").value);
    return [(operationId ? "Retry" : "Run request") + " · max " + cap, "Paid request"];
  }
  if (file) return ["Upload file", "Free transfer"];
  return [op.value === "cancel" ? "Cancel run" : "Send request", ""];
}

function action() {
  const { generation, quote: needsQuote, file } = operations[op.value];
  const live = Boolean(key.value.trim());
  const exceeds = Boolean(quote && +quote.maximumUsd > +byId("cap").value);
  byId("clear").disabled = !key.value;
  byId("destination").textContent = live
    ? "HTTPS · " + new URL(api).host + (file ? " + signed Azure upload" : " · Key held in this tab")
    : "Demo stays in this tab. No data is sent.";
  const [label, price] = actionLabel(live, needsQuote, generation, file);
  byId("price").textContent = exceeds ? "" : price;
  run.disabled = Boolean(controller || exceeds || task?.active || byId("copy").disabled);
  byId("receipt").disabled = Boolean(controller);
  byId("prev").disabled = Boolean(controller || !page?.offset);
  byId("next").disabled = Boolean(controller || page?.next == null);
  byId("answer").setAttribute("aria-busy", String(Boolean(controller)));
  run.textContent = exceeds ? "Over budget" : label;
}

function refresh() {
  const options = operations[op.value];
  if (op.value === "hub") directFields = values();
  if (op.value === "template") templateFields = values();
  if (op.value === "result")
    byId("offset").parentElement.hidden = /^(chat)?cmpl-/i.test(byId("runId").value.trim());
  if (op.value === "upload") {
    const isModel = byId("role").value === "ONNX model";
    byId("field").parentElement.hidden = isModel;
    byId("file").accept = byId("role").value === "Model input" ? "" : ".onnx";
    byId("extraFile").parentElement.hidden = byId("role").value !== "ONNX model and input";
  }
  byId("runarea").hidden = language !== "curl";
  byId("help").hidden = language === "curl";
  byId("env-title").textContent = language === "py" ? "Python · httpx" : ".NET · C# 11 or later";
  byId("env-copy").textContent =
    (language === "py" ? "Install httpx with pip. " : "Use a console app. ") +
    "Set your key in the environment.";
  byId("footnote").textContent = options.file
    ? "Set INFINITEGPU_FILE" +
      (byId("role")?.value === "ONNX model and input" ? " and INFINITEGPU_INPUT" : "") +
      " to local file paths. The cURL example uses jq."
    : options.generation || options.quote
      ? "Set INFINITEGPU_API_KEY. Reuse the same Idempotency-Key for retries."
      : "Set INFINITEGPU_API_KEY in your environment. Copied code never includes the key from this tab.";
  try {
    const spec = buildRequest(op.value, values(), true);
    byId("route").textContent = "/v1" + spec.path;
    byId("verb").textContent = spec.method;
    highlight(example(language, spec, replayId));
    byId("copy").disabled = false;
  } catch (error) {
    byId("route").textContent = byId("verb").textContent = "";
    code.textContent = "Complete the fields to preview this request.";
    byId("copy").disabled = true;
    showError(error.message);
  }
  action();
}

const transport = {
  credentials: "omit",
  redirect: "error",
  referrerPolicy: "no-referrer",
  cache: "no-store",
};
const errors = {
  400: "Check the names and values in your request.",
  401: "Check the API key or create another one.",
  402: "Check your balance and the cost limit.",
  403: "This operation is outside the scope of the key.",
  404: "Check the ID and the selected API key.",
  409: "Check the task state, template version and available capacity.",
  413: "The input is too large.",
  422: "Check the model signature, inputs and file IDs.",
  429: "Too many requests. Wait before retrying.",
};
class ApiError extends Error {}

// All routes are built from fixed paths and validated UUIDs. Never forward a key to Location or a file URL.
async function send(spec, signal) {
  const headers = { Authorization: "Bearer " + key.value.trim() };
  if (spec.body) headers["Content-Type"] = "application/json";
  if (spec.async) headers.Prefer = "respond-async";
  if (spec.paid) headers["Idempotency-Key"] = operationId ??= replayId;
  const response = await fetch(api + "/v1" + spec.path, {
    ...transport,
    method: spec.method,
    headers,
    signal,
    body: JSON.stringify(spec.body),
  });
  if (!response.ok)
    throw new ApiError(
      "HTTP " +
        response.status +
        " · " +
        (errors[response.status] || "The service could not complete this request."),
    );
  return response;
}

function signedBlob(value) {
  try {
    const url = new URL(value);
    if (
      url.protocol === "https:" &&
      /^[a-z0-9]+\.blob\.core\.windows\.net$/.test(url.hostname) &&
      !url.username &&
      !url.password &&
      !url.port &&
      url.searchParams.has("sig")
    )
      return url;
  } catch {
    /* discard invalid storage references */
  }
  return null;
}

function bindUpload(draft, field, uploadId) {
  let inputs;
  try {
    inputs = JSON.parse(draft?.inputs);
  } catch {
    /* start with the supplied file */
  }
  const bind = (item) => ({ ...item, [field]: { uploadId } });
  return JSON.stringify(Array.isArray(inputs) ? inputs.map(bind) : bind(inputs));
}

async function upload(data, signal) {
  const valuesNow = values();
  const files =
    valuesNow.role === "ONNX model and input" ? [valuesNow.file, valuesNow.extraFile] : [valuesNow.file];
  const slots = data.files ?? [data];
  if (slots.length !== files.length) throw new ApiError("Unexpected number of upload slots.");
  for (const [i, slot] of slots.entries()) {
    const file = files[i];
    const url = signedBlob(slot.uploadUrl);
    if (!url || slot.method !== "PUT") throw new ApiError("Invalid storage destination.");
    if (!file.size || file.size > slot.maxBytes) throw new ApiError("Check the file size for this input.");
    reply("Uploading…", "Sending " + file.size.toLocaleString() + " bytes to " + url.host + ".");
    const response = await fetch(url.href, {
      ...transport,
      signal,
      method: "PUT",
      body: file,
      headers: { "x-ms-blob-type": "BlockBlob", "Content-Type": "application/octet-stream" },
    });
    if (!response.ok) throw new ApiError("Upload failed. Request a fresh upload slot.");
  }
  const { uploadGroup } = data;
  reply(
    "Uploaded",
    {
      uploadGroup,
      files: slots.map(({ field, uploadId, expiresUtc, version }) => ({
        field,
        uploadId,
        expiresUtc,
        version,
      })),
    },
    "No charge",
  );
  const [slot, extra] = slots;
  if (slot.model) {
    const initial = { modelId: slot.uploadId, uploadGroup };
    if (extra) {
      initial.signature = JSON.stringify({
        inputs: [{ name: extra.field, kind: "binary" }],
        outputs: [{ name: "y", kind: "json" }],
      });
      initial.inputs = bindUpload(null, extra.field, extra.uploadId);
    }
    useFields("Run this ONNX graph", "onnx", initial);
  } else if (op.value === "templateFile") {
    const draft = templateFields?.template === valuesNow.template ? templateFields : null;
    useFields(draft?.inputs.startsWith("[") ? "Use for every item" : "Use in template", "template", {
      template: valuesNow.template,
      version: slot.version,
      inputs: bindUpload(draft, valuesNow.field, slot.uploadId),
    });
  } else
    useFields(directFields?.inputs.startsWith("[") ? "Use for every item" : "Use in Hugging Face run", "hub", {
      ...directFields,
      uploadGroup,
      inputs: bindUpload(directFields, valuesNow.field, slot.uploadId),
    });
}

function track(id, active, offset = 0) {
  runPath(id);
  task = { id, active, offset };
  byId("watch").hidden = byId("cancel").hidden = !active;
  byId("watch").textContent = watching ? "Stop watching" : "Resume watching";
  byId("receipt").hidden = active;
  byId("receipt").textContent = "Read receipt";
}

// Keep offsets only. A page may contain expiring file URLs, so fetch it afresh when going back.
const pageSize = 32;
function showPage(data, offset, demoCount = 0) {
  let next = data.next ?? null;
  if (next !== null && (!Number.isInteger(next) || next <= offset || next > 100000)) {
    next = null;
    showError("The service returned an invalid result offset.");
  }
  const previous = page?.previous ?? [];
  if (page && offset > page.offset) previous.push(page.offset);
  if (page && offset < page.offset) previous.pop();
  page = { offset, next, previous, demoCount };
  const first = data.items[0]?.index;
  const last = data.items.at(-1)?.index;
  byId("position").textContent = first == null ? "No items" :
    first === last ? "Item " + (first + 1) : "Items " + (first + 1) + "–" + (last + 1);
  byId("pages").hidden = !offset && next === null;
  if (op.value === "result" && !demoCount) {
    byId("offset").value = offset || "";
    refresh();
  }
}

async function changePage(forward) {
  if (controller || !page) return;
  const offset = forward ? page.next : (page.previous.at(-1) ?? Math.max(0, page.offset - pageSize));
  if (offset == null || offset === page.offset) return;
  if (page.demoCount) demo(page.demoCount, offset);
  else await perform("result", offset);
  if (byId("pages").hidden) return;
  const control = byId(forward ? "next" : "prev");
  (control.disabled ? byId(forward ? "prev" : "next") : control).focus({ preventScroll: true });
}

async function stream(response) {
  let partial = "",
    text = "",
    id,
    usage;
  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
  try {
    while (true) {
      const chunk = await reader.read();
      if (chunk.done) throw new ApiError("Stream interrupted. Read the result before retrying.");
      const lines = (partial + chunk.value).split("\n");
      partial = lines.pop();
      for (const line of lines) {
        if (!line.startsWith("data:")) continue;
        const data = line.slice(5).trim();
        if (data === "[DONE]") return { id, usage, choices: [{ message: { content: text } }] };
        const item = JSON.parse(data);
        if (item.error) throw new ApiError("Stream interrupted. Check the task status.");
        id = item.id;
        usage = item.usage || usage;
        text += item.choices?.[0]?.delta?.content || "";
        if (id && text) {
          watching = true;
          track(id, true);
          reply("Streaming · " + id, text);
        }
      }
    }
  } finally {
    await reader.cancel();
  }
}

function useFields(label, name, initial) {
  const button = byId("use");
  button.hidden = false;
  button.textContent = label;
  button.onclick = () => {
    choose(name, initial);
    op.focus();
  };
}

function signature(data) {
  const required = data.inputs.filter((item) => !item.optional);
  // A multimodal model may accept text or an image, but an empty request is invalid.
  const examples = required.length
    ? required
    : data.inputs.filter((item) => item.name === "prompt" && item.kind === "text");
  const documentInput = data.source !== "onnx" && examples.some(field => field.name === "word_boxes");
  const inputs = Object.fromEntries(examples.map(({ name, kind }) => {
    if (documentInput && name === "word_boxes") return [name, [["Total", [25, 30, 150, 70]], ["$12", [160, 30, 210, 70]]]];
    if (documentInput && name === "question") return [name, "What is the total?"];
    if (kind === "text") return [name, "Example text"];
    if (kind !== "json") return [name, { uploadId: "" }];
    return [name, data.source !== "onnx" && name === "labels" ? ["science", "sports"] : [1]];
  }));
  const fields = { inputs: JSON.stringify(inputs) };
  if (op.value === "signature")
    useFields("Use this template", "template", {
      ...fields,
      template: data.id,
      version: data.version,
    });
  else
    useFields("Use this signature", "hub", {
      ...fields,
      repository: data.model,
      signature: JSON.stringify({
        inputs: data.inputs,
        outputs: data.outputs,
        pipeline: data.pipeline,
        revision: data.revision,
      }),
    });
}

function schedule(delay) {
  clearTimeout(watcher);
  if (!watching || !task?.active) return;
  watcher = setTimeout(() => perform("result"), Math.max(1000, delay * 1000));
}

function showQuote(data, count) {
  const remaining = Date.parse(data.expiresAtUtc) - Date.now();
  if (!data.quoteId || !(remaining > 0) || !(+data.maximumUsd >= 0))
    throw new ApiError("Invalid or expired quote. Request a fresh one.");
  quote = data;
  const expires = new Date(data.expiresAtUtc).toLocaleTimeString();
  reply(
    "Quote · " + money(data.maximumUsd) + " maximum",
    (count > 1 ? "All " + count + " items · " : "") + "Valid until " +
      expires +
      " · Rate card " +
      data.rateVersion +
      "\nCheck the maximum before starting the paid request.",
  );
  if (+data.maximumUsd > +byId("cap").value) showError("The quote is above your limit. No run was started.");
  clearTimeout(quoteTimer);
  quoteTimer = setTimeout(() => {
    if (controller || task || operationId) return;
    quote = null;
    reply("Quote expired", "Get another quote before running.");
    action();
  }, remaining);
}

async function display(spec, response, signal) {
  const data = spec.stream ? await stream(response) : await response.json();
  if (signal.aborted) return;
  if (operations[spec.op].file) return upload(data, signal);
  if (spec.path.endsWith("/quotes")) return showQuote(data, (spec.body.run ?? spec.body).items?.length);
  if (spec.op === "cancel") {
    clearTask();
    reply("Run cancelled", data);
    return;
  }
  if (spec.op === "inspect" || spec.op === "signature") signature(data);
  if (spec.paid || spec.op === "result") {
    const active = response.status === 202 || data.terminal === false;
    watching = active;
    track(data.id ?? data.taskId, active, spec.offset);
    if (active) schedule(Number(response.headers.get("Retry-After")) || 3);
    if (!active && data.choices) {
      // The OpenAI response has token usage. The metered charge lives on the task receipt.
      try {
        const receipt = await send(buildRequest("receipt", { runId: task.id }), signal);
        const { chargedUsd } = await receipt.json();
        if (chargedUsd != null) data.chargedUsd = chargedUsd;
      } catch {
        /* The output remains available if billing is temporarily unavailable. */
      }
    }
  }
  if (signal.aborted) return;
  const amount =
    data.chargedUsd != null
      ? money(data.chargedUsd) + " charged"
      : data.maximumUsd != null
        ? money(data.maximumUsd) + " maximum"
        : "";
  reply(data.status || (data.choices ? "Completed" : "HTTP " + response.status), data, amount);
  if (spec.op === "result" && !task.active && Array.isArray(data.items)) showPage(data, spec.offset ?? 0);
  if (spec.op === "receipt" && page && task) {
    task.receipt = true;
    byId("receipt").textContent = "Back to results";
  }
}

async function perform(follow = "", offset = task?.offset) {
  if (controller || !key.value.trim()) return;
  let spec;
  try {
    spec = follow ? buildRequest(follow, { runId: task.id, offset }) : buildRequest(op.value, values());
  } catch (error) {
    showError(error.message);
    return;
  }
  if (!follow) {
    clearTask();
    if (operations[spec.op].quote) spec = quote ? withQuote(spec, quote.quoteId) : quoteRequest(spec);
    byId("use").hidden = true;
  }
  const current = (controller = new AbortController());
  const signal = AbortSignal.any([
    current.signal,
    AbortSignal.timeout(operations[spec.op].file || spec.stream ? 300000 : 65000),
  ]);
  byId("definition").disabled = key.readOnly = true;
  action();
  showError("");
  if (!follow) reply("Sending…", spec.method + " " + api + "/v1" + spec.path);
  try {
    const response = await send(spec, signal);
    await display(spec, response, signal);
    if (spec.paid && controller === current) {
      clearTimeout(quoteTimer);
      operationId = quote = null;
    }
  } catch (error) {
    if (current.signal.aborted) return;
    watching = false;
    clearTimeout(watcher);
    if (task?.active) byId("watch").textContent = "Resume watching";
    if (!task) byId("reply").hidden = true;
    if (operationId && !task && error instanceof ApiError && /^HTTP 40[029]/.test(error.message)) {
      quote = null;
      clearTimeout(quoteTimer);
    }
    const reason =
      error instanceof ApiError
        ? error.message
        : signal.aborted
          ? "Request timed out."
          : "Could not reach the service.";
    showError(reason + (operationId && !task ? " Retry keeps the same idempotency key." : ""));
  } finally {
    if (controller === current) {
      controller = null;
      byId("definition").disabled = key.readOnly = false;
      action();
    }
  }
}

function pause() {
  watching = false;
  clearTimeout(watcher);
  controller?.abort();
  controller = null;
  byId("definition").disabled = key.readOnly = false;
  byId("watch").textContent = "Resume watching";
  byId("status").textContent = "Watching paused · The task may still run";
  action();
}

function demoContent(operation, count, offset) {
  switch (operation) {
    case "text":
      return { choices: [{ text: " Celsius." }] };
    case "chat":
    case "stream":
      return { choices: [{ message: { content: "Paris, France." } }] };
    case "models":
      return { data: operations.text.fields.model.options.map((id) => ({ id })) };
    case "inspect":
    case "signature":
      return { inputs: [{ name: "prompt", kind: "text" }], outputs: [{ name: "text", kind: "text" }] };
    case "key":
      return { templatesOnly: false };
    case "cancel":
      return { status: "cancelled" };
    case "upload":
    case "templateFile":
      return { uploadId: "example", fileSent: false };
    case "receipt":
      return { chargedUsd: "0", transfersBilled: false };
    case "topology":
      return { nodes: ["PC A", "PC B", "PC C"] };
    default: {
      const outputs = operation === "onnx" ? { y: [[3]] } : { text: "Madrid." };
      const length = Math.min(pageSize, count - offset);
      const items = Array.from({ length }, (_, i) => ({ index: offset + i, outputs }));
      return { taskId: "example", terminal: true, items, next: offset + length < count ? offset + length : null };
    }
  }
}

function demo(count = 0, offset = 0) {
  if (!count) {
    const { body } = buildRequest(op.value, values(), true);
    count = (body?.run ?? body)?.items?.length ?? 1;
    page = null;
  }
  const data = demoContent(op.value, count, offset);
  reply("Simulated response · fixed example", data, "$0.00");
  if (data.items) showPage(data, offset, count);
  action();
}

function selectLanguage(value) {
  language = value;
  for (const button of languageButtons)
    button.setAttribute("aria-pressed", String(button.dataset.lang === value));
  refresh();
}

for (const [name, { label }] of Object.entries(operations)) op.add(new Option(label, name));
for (const button of languageButtons) button.onclick = () => selectLanguage(button.dataset.lang);
for (const link of document.querySelectorAll("[data-example]"))
  link.onclick = () => {
    choose(link.dataset.example);
    op.focus({ preventScroll: true });
  };
for (const button of document.querySelectorAll(".sample [data-copy]"))
  button.onclick = () => copy(button.closest(".sample").querySelector("code"), button);
byId("copy").onclick = () => copy(code, byId("copylabel"));
byId("back").onclick = () => selectLanguage("curl");
byId("definition").oninput = (event) => {
  if (event.target === op) choose(op.value);
  else {
    reset();
    refresh();
  }
};
key.oninput = () => {
  reset();
  refresh();
};
byId("clear").onclick = () => {
  key.value = "";
  reset();
  refresh();
  key.focus();
};
window.addEventListener("pagehide", () => {
  key.value = "";
  directFields = templateFields = null;
  reset();
  refresh();
});
byId("watch").onclick = () => (watching ? pause() : perform("result"));
byId("cancel").onclick = () => {
  pause();
  perform("cancel");
};
byId("receipt").onclick = () => perform(task?.receipt ? "result" : "receipt");
byId("prev").onclick = () => changePage(false);
byId("next").onclick = () => changePage(true);
run.onclick = async () => {
  if (language !== "curl") return;
  if (task && !task.active && (operations[op.value].quote || operations[op.value].generation)) {
    reset();
    refresh();
    op.focus();
    return;
  }
  if (key.value.trim()) await perform();
  else demo();
  const target = byId("warning").hidden ? byId("reply") : byId("warning");
  if (target.getBoundingClientRect().bottom > innerHeight)
    target.scrollIntoView({ block: "nearest", behavior: "instant" });
};
choose("text");
