using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace InfiniteGPU.WebViewTests;

/// <summary>Exercise the multimodal Studio composer without a real account, storage, inference or tool execution.</summary>
internal sealed class ToolsScenario(CoreWebView2 core, Keyboard keys, Evidence proof)
{
    internal const string Output = "artifacts/mcp/webview";
    private const string StudioId = "ddfffeee-0011-4234-88ef-811111111111";
    private const string ThreadId = "bbfffeee-0011-4234-88ef-811111111111";
    private const string Studio = "/api/studios/" + StudioId;
    private const string Conversation = Studio + "/conversations/" + ThreadId;
    internal const string Route = "/studio/" + StudioId + "/conversations/" + ThreadId;
    private static readonly string[] Names = ["web_search", "read_page", "run_javascript", "library_lookup"];

    private static object Function(string name) => new
    {
        type = "function",
        function = new
        {
            name, description = "Fixture for " + name,
            parameters = new { type = "object", properties = new { }, additionalProperties = false }
        }
    };

    internal static object Catalog(JsonElement payload)
    {
        if (payload.EnumerateObject().Count() != 1 || !Guid.TryParse(payload.GetProperty("operationId").GetString(), out _))
            throw new SmokeFailure("Discovery should send only its operation ID.");
        return new
        {
            tools = Names.Select(name => new
            {
                definition = Function(name), schemaId = "example", sensitive = true,
                serverId = name == "library_lookup" ? "example" : null,
                unavailable = name == "library_lookup" ? "Connect the library server in Settings." : null
            }),
            servers = new[] { new { id = "example", name = "Library" } },
            searchProvider = "brave"
        };
    }

    internal static object Reply(string path)
    {
        if (path == "/api/studios") return Array.Empty<object>();
        if (path is not (Studio or Conversation)) throw new SmokeFailure("Unexpected Studio request.");
        return new
        {
            template = new { id = StudioId, name = "Research", state = "Published", revision = 1 },
            definition = new
            {
                source = "pipeline", pipeline = "image-text-to-text", model = "Qwen/Qwen3.5-0.8B",
                inputs = new object[]
                {
                    new { name = "image", kind = "image", format = "png,jpg", optional = true },
                    new { name = "prompt", kind = "text", optional = true }
                },
                outputs = new[] { new { name = "text", kind = "text" } },
                target = "Mixed", maxCostUsd = 0.015m,
                toolPolicy = new { version = 1, tools = Names.Select(Function), choice = "auto", parallel = true }
            },
            version = 1,
            conversations = new[]
            {
                new { id = ThreadId, title = "Calculation", version = 1, busy = false, updatedAtUtc = DateTime.UtcNow }
            },
            turns = Array.Empty<object>()
        };
    }

    internal async Task RunAsync()
    {
        await keys.FindAsync("textbox", "prompt", observe: "Multimodal prompt");
        await keys.UntilAsync("empty message", nodes => nodes.Any(n => n.Role == "button" && n.Name == "Send" && n.Disabled));
        await CaptureAsync("welcome");
        await keys.FillAsync("prompt", "What is six times seven?");
        await keys.FindAsync("button", "Send");
        await keys.ActivateAsync("Tools");
        await keys.FindAsync("button", "Close tools", n => n.Focused, "Keyboard opens the picker");
        await keys.PressAsync("Escape");
        await keys.FindAsync("button", "Tools", n => n.Focused, "Escape restores the opener");
        proof.Pass("Prompt, Add image and Tools on a multimodal model, keyboard opening and dismissal");

        var target = await keys.FindAsync("button", "Tools");
        await TouchAsync(target);
        var tree = await keys.UntilAsync("native catalog", nodes =>
            nodes.Any(n => n.Role == "checkbox" && n.Name.StartsWith("Run JavaScript") && !n.Disabled) &&
            nodes.Any(n => n.Role == "checkbox" && n.Name.StartsWith("library_lookup") && n.Disabled));
        var option = tree.Single(n => n.Role == "checkbox" && n.Name.StartsWith("Run JavaScript"));
        await keys.FocusAsync(option.Role, option.Name);
        await keys.PressAsync("Space");
        await keys.UntilAsync("one tool selected", nodes =>
            string.Concat(nodes.Where(n => n.Role == "StaticText").Select(n => n.Name)).Contains("1 selected"));
        await CaptureAsync("selection");
        await keys.ActivateAsync("Apply");
        await keys.FindAsync("button", "Tools (1)", n => n.Focused, "Apply restores the selected tool count");
        await keys.FindAsync("textbox", "prompt", n => n.Value == "What is six times seven?");
        await CaptureAsync("compose");
        await keys.ActivateAsync("Tools (1)");
        await keys.FindAsync("button", "Cancel");
        await keys.ActivateAsync("Cancel");
        await keys.FindAsync("button", "Tools (1)", n => n.Focused, "Cancel keeps the applied selection");
        if (!proof.Methods.Contains("tools:list") || proof.Methods.Any(m => m.StartsWith("tools:") && m is not ("tools:list" or "tools:cancel")) ||
            proof.Routes.Any(r => r.StartsWith("POST /api/")))
            throw new SmokeFailure("Unexpected native action or Studio write.");
        proof.Pass("Touch, disabled server, selection, rotation, focus and preserved prompt without submission");
    }

    private Task<string> Call(string method, object parameters) =>
        core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters));

    private async Task TouchAsync(Control target)
    {
        using var box = JsonDocument.Parse(await Call("DOM.getBoxModel", new { backendNodeId = target.Node }));
        var bounds = box.RootElement.GetProperty("model").GetProperty("border");
        var x = (bounds[0].GetDouble() + bounds[4].GetDouble()) / 2;
        var y = (bounds[1].GetDouble() + bounds[5].GetDouble()) / 2;
        await Call("Emulation.setTouchEmulationEnabled", new { enabled = true, maxTouchPoints = 1 });
        await Call("Input.dispatchTouchEvent", new { type = "touchStart", touchPoints = new[] { new { x, y } } });
        await Call("Input.dispatchTouchEvent", new { type = "touchEnd", touchPoints = Array.Empty<object>() });
    }

    private async Task CaptureAsync(string state)
    {
        foreach (var (label, width, height) in new[] { ("desktop", 1280, 800), ("portrait", 360, 740), ("landscape", 740, 360) })
        {
            await Call("Emulation.setDeviceMetricsOverride", new { width, height, deviceScaleFactor = 1, mobile = false });
            foreach (string theme in new[] { "light", "dark" })
            {
                string name = $"tools-{label}-{theme}-{state}.png";
                await Call("Emulation.setEmulatedMedia", new
                {
                    media = "screen", features = new[] { new { name = "prefers-color-scheme", value = theme } }
                });
                await Call("Runtime.evaluate", new
                {
                    expression = """
                        (async () => {
                          await document.fonts.ready;
                          await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
                          await Promise.allSettled(document.getAnimations().filter(a => a instanceof CSSTransition).map(a => a.finished));
                        })()
                        """,
                    awaitPromise = true
                });
                await CheckLayoutAsync(name, state, width, height, theme);
                using var picture = JsonDocument.Parse(await Call("Page.captureScreenshot", new
                {
                    format = "png", fromSurface = true, captureBeyondViewport = true,
                    clip = new { x = 0, y = 0, width, height, scale = 1 }
                }));
                var bytes = picture.RootElement.GetProperty("data").GetBytesFromBase64();
                if (bytes.Length < 5000) throw new SmokeFailure("The WebView capture was empty.");
                Directory.CreateDirectory(Output);
                await File.WriteAllBytesAsync(Path.Combine(Output, name), bytes);
                proof.Measure(name, bytes);
            }
        }
        proof.Pass($"WebView2 {state}, matched action styles, light and dark across three desktop viewports");
    }

    private async Task CheckLayoutAsync(string name, string state, int width, int height, string theme)
    {
        var result = await core.ExecuteScriptAsync($$"""
            (() => {
              if (innerWidth !== {{width}} || innerHeight !== {{height}} ||
                  document.documentElement.scrollWidth > innerWidth) return "viewport";
              if (!matchMedia("(prefers-color-scheme: {{theme}})").matches) return "theme";
              const style = node => {
                const s = getComputedStyle(node);
                return JSON.stringify([s.height, s.fontSize, s.fontWeight, s.color, s.gap, s.padding, s.borderWidth,
                  node.querySelector("svg").getBoundingClientRect().width]);
              };
              const image = [...document.querySelectorAll("form label")].find(n => n.textContent.includes("Add image"));
              const tools = [...document.querySelectorAll("form button")].find(n => n.textContent.startsWith("Tools"));
              if (!image || !tools || style(image) !== style(tools)) return "actions";
              const a = image.getBoundingClientRect(), b = tools.getBoundingClientRect();
              if (a.right > b.left || Math.abs(a.top - b.top) > 2 || b.right > innerWidth || b.bottom > innerHeight)
                return "action alignment";
              if ("{{state}}" === "selection") {
                const apply = [...document.querySelectorAll("button")].find(n => n.textContent === "Apply");
                if (!apply || apply.getBoundingClientRect().bottom > innerHeight ||
                    document.querySelectorAll('input[type="checkbox"]:checked').length !== 1) return "selection footer";
              }
              return "ok";
            })()
            """);
        if (result != "\"ok\"") throw new SmokeFailure($"Studio layout error in {name} ({result}).");
    }
}
