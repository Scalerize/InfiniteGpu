using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace InfiniteGPU.WebViewTests;

internal sealed record Control(int Node, string Role, string Name, string Value, bool Focused,
    bool? Expanded, bool? Selected, bool? Pressed, bool Disabled)
{
    internal static Control Parse(JsonElement entry)
    {
        static string Read(JsonElement data, string key) =>
            data.TryGetProperty(key, out var item) && item.TryGetProperty("value", out var value) ? value.ToString() : "";
        bool? State(string key)
        {
            if (entry.TryGetProperty("properties", out var list))
                foreach (var item in list.EnumerateArray())
                    if (item.GetProperty("name").GetString() == key && bool.TryParse(Read(item, "value"), out bool flag))
                        return flag;
            return null;
        }
        return new Control(entry.TryGetProperty("backendDOMNodeId", out var node) ? node.GetInt32() : 0,
            Read(entry, "role"), Read(entry, "name"), Read(entry, "value"), State("focused") == true,
            State("expanded"), State("selected"), State("pressed"), State("disabled") == true);
    }
}

/// <summary>Scope keyboard events and accessibility queries to the test WebView, independent of OS focus.</summary>
internal sealed class Keyboard(CoreWebView2 core, Evidence proof)
{
    private Task<string> Call(string method, object? arguments = null) =>
        core.CallDevToolsProtocolMethodAsync(method, arguments == null ? "{}" : JsonSerializer.Serialize(arguments));

    internal async Task InitializeAsync()
    {
        await Call("DOM.enable");
        await Call("Accessibility.enable");
        await Call("Emulation.setFocusEmulationEnabled", new { enabled = true });
    }

    private async Task<Control[]> TreeAsync()
    {
        using var tree = JsonDocument.Parse(await Call("Accessibility.getFullAXTree"));
        return tree.RootElement.GetProperty("nodes").EnumerateArray()
            .Where(item => !item.GetProperty("ignored").GetBoolean()).Select(Control.Parse).ToArray();
    }

    internal async Task CaptureReviewAsync(string target, bool file)
    {
        const string reminder = "Keep this PC on until the task finishes.";
        string sample = file ? "npy" : "json";
        string name = $"python-{target}-{sample}";
        await FindAsync("StaticText", reminder, observe: name + " reminder");
        var tree = await TreeAsync();
        // Chromium can expose each React child as a separate StaticText node.
        var text = string.Concat(tree.Where(item => item.Role == "StaticText").Select(item => item.Name));
        if (!text.Contains("PyTorch inference · model.py", StringComparison.Ordinal))
            throw new SmokeFailure("The model source was missing from the Python review.");
        if (tree.Any(item => item.Name.Contains("Run locally", StringComparison.OrdinalIgnoreCase)))
            throw new SmokeFailure("Unexpected local-only execution action.");

        // Capture just the test WebView, never a desktop window or the system clipboard.
        using var metrics = JsonDocument.Parse(await Call("Page.getLayoutMetrics"));
        var viewport = metrics.RootElement.GetProperty("cssLayoutViewport");
        var width = viewport.GetProperty("clientWidth").GetInt32();
        var height = viewport.GetProperty("clientHeight").GetInt32();
        if (width <= 0 || height <= 0) throw new SmokeFailure("The WebView has no viewport.");
        using var picture = JsonDocument.Parse(await Call("Page.captureScreenshot", new
        {
            format = "png",
            fromSurface = true,
            captureBeyondViewport = true,
            clip = new { x = 0, y = 0, width, height, scale = 1 }
        }).WaitAsync(TimeSpan.FromSeconds(8)));
        var bytes = picture.RootElement.GetProperty("data").GetBytesFromBase64();
        if (bytes.Length < 10000) throw new SmokeFailure("Empty review capture.");
        var directory = Directory.CreateDirectory("output/playwright/webview-review");
        File.WriteAllBytes(Path.Combine(directory.FullName, name + ".png"), bytes);
        proof.Measure(name + ".png", bytes);
        Console.WriteLine($"Captured {name}.png");
    }

    internal async Task<Control[]> UntilAsync(string step, Func<Control[], bool> condition)
    {
        var clock = Stopwatch.StartNew();
        Control[] tree;
        do
        {
            if (proof.Failure != null) throw new SmokeFailure(proof.Failure);
            tree = await TreeAsync();
            if (condition(tree)) return tree;
            await Task.Delay(75);
        } while (clock.Elapsed < TimeSpan.FromSeconds(proof.Tools ? 30 : 10));
        var focus = tree.FirstOrDefault(n => n.Focused)?.Role ?? "none";
        int menus = tree.Count(n => n.Role == "listbox");
        throw new SmokeFailure($"Accessibility state did not settle for {step} (focus {focus}, listboxes {menus}).");
    }

    internal async Task<Control> FindAsync(string role, string name, Func<Control, bool>? state = null,
        string? observe = null)
    {
        bool Match(Control item) => item.Role == role && item.Name == name && !item.Disabled && (state?.Invoke(item) ?? true);
        var tree = await UntilAsync(observe ?? $"{role} {name}", nodes => nodes.Any(Match));
        var found = tree.First(Match);
        if (observe != null)
        {
            if (found.Focused) await VerifyDomFocusAsync(found, observe);
            proof.Accessibility.Add(new(observe, role, name, found.Focused, found.Expanded, found.Selected, found.Pressed));
        }
        return found;
    }

    private async Task<int> DocumentAsync()
    {
        using var root = JsonDocument.Parse(await Call("DOM.getDocument", new { depth = 0 }));
        return root.RootElement.GetProperty("root").GetProperty("nodeId").GetInt32();
    }

    internal async Task AttachNpyAsync(string path)
    {
        using var field = JsonDocument.Parse(await Call("DOM.querySelector",
            new { nodeId = await DocumentAsync(), selector = "input[type=file][accept='.npy']" }));
        int nodeId = field.RootElement.GetProperty("nodeId").GetInt32();
        if (nodeId == 0) throw new SmokeFailure("Missing NPY input on the Inputs step.");
        await Call("DOM.setFileInputFiles", new { nodeId, files = new[] { path } });
    }

    internal async Task VerifyRevisionAsync(string revision)
    {
        using var fields = JsonDocument.Parse(await Call("DOM.querySelectorAll",
            new { nodeId = await DocumentAsync(), selector = "code[title]" }));
        foreach (var node in fields.RootElement.GetProperty("nodeIds").EnumerateArray())
        {
            using var attributes = JsonDocument.Parse(await Call("DOM.getAttributes", new { nodeId = node.GetInt32() }));
            var pairs = attributes.RootElement.GetProperty("attributes");
            for (int i = 0; i + 1 < pairs.GetArrayLength(); i += 2)
                if (pairs[i].GetString() == "title" && pairs[i + 1].GetString() == revision) return;
        }
        throw new SmokeFailure("The displayed commit does not match the catalog revision.");
    }

    private async Task VerifyDomFocusAsync(Control target, string step)
    {
        // An active descendant can receive accessibility focus while the DOM focus stays on a parent.
        // The current selection widgets deliberately move both to the same option.
        int document = await DocumentAsync();
        using var current = JsonDocument.Parse(await Call("DOM.querySelector", new { nodeId = document, selector = ":focus" }));
        int nodeId = current.RootElement.GetProperty("nodeId").GetInt32();
        if (nodeId == 0) throw new SmokeFailure($"Lost DOM focus during {step}.");
        using var details = JsonDocument.Parse(await Call("DOM.describeNode", new { nodeId, depth = 0 }));
        if (details.RootElement.GetProperty("node").GetProperty("backendNodeId").GetInt32() != target.Node)
            throw new SmokeFailure($"DOM and accessibility focus differ during {step}.");
        ++proof.DomFocusChecks;
    }

    internal async Task FocusAsync(string role, string name)
    {
        var target = await FindAsync(role, name);
        if (target.Node <= 0) throw new SmokeFailure("Missing focus target.");
        await Call("DOM.focus", new { backendNodeId = target.Node });
        await FindAsync(role, name, item => item.Focused);
    }

    internal async Task PressAsync(string code, int modifiers = 0)
    {
        var (key, number, text) = code switch
        {
            "Enter" => (code, 13, "\r"), "Space" => (" ", 32, " "), "Tab" => (code, 9, ""),
            "Home" => (code, 36, ""), "End" => (code, 35, ""), "Backspace" => (code, 8, ""),
            "ArrowUp" => (code, 38, ""), "ArrowDown" => (code, 40, ""),
            "Escape" => (code, 27, ""), _ => throw new ArgumentOutOfRangeException(nameof(code))
        };
        await Call("Input.dispatchKeyEvent", new
        {
            type = text == "" ? "rawKeyDown" : "keyDown", code, key, windowsVirtualKeyCode = number, modifiers, text
        });
        await Call("Input.dispatchKeyEvent", new { type = "keyUp", code, key, windowsVirtualKeyCode = number, modifiers });
    }

    internal async Task ActivateAsync(string name, string role = "button")
    {
        await FocusAsync(role, name);
        await PressAsync(role == "radio" ? "Space" : "Enter");
    }

    internal async Task FillAsync(string name, string value, string role = "textbox")
    {
        await FocusAsync(role, name);
        await PressAsync("Home");
        await PressAsync("End", modifiers: 8); // Shift+End
        await PressAsync("Backspace");
        if (value.Length != 0) await Call("Input.insertText", new { text = value });
        await FindAsync(role, name, field => field.Value == value);
    }

    internal async Task SelectAsync(string label, string value, string[]? expected = null, bool retained = true)
    {
        await ActivateAsync(label, "combobox");
        var tree = await UntilAsync($"options for {label}", nodes => nodes.Any(n => n.Role == "option" && n.Focused));
        string[] names = tree.Where(node => node.Role == "option" && !node.Disabled).Select(n => n.Name).ToArray();
        int target = Array.IndexOf(names, value);
        if (target < 0 || names.Count(n => n == value) != 1 || expected != null && !names.SequenceEqual(expected))
            throw new SmokeFailure($"Unexpected or ambiguous options in {label}.");
        int step = target < names.Length / 2 ? 1 : -1;
        int start = step == 1 ? 0 : names.Length - 1;
        await PressAsync(step == 1 ? "Home" : "End");
        for (int i = start; i != target; i += step)
        {
            await FindAsync("option", names[i], option => option.Focused);
            await PressAsync(step == 1 ? "ArrowDown" : "ArrowUp");
        }
        await FindAsync("option", value, option => option.Focused, "Selected by keyboard");
        await PressAsync("Enter");
        await UntilAsync($"closed {label}", nodes => !nodes.Any(item => item.Role == "option"));
        // The listbox can disappear a frame before Radix restores the trigger. Otherwise
        // the next Enter may open the same listbox instead of activating the next button.
        if (retained) await FindAsync("combobox", label, n => n.Focused && n.Expanded == false);
    }
}
