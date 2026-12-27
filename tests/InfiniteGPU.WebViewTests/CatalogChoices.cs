using System.Text.Json;

namespace InfiniteGPU.WebViewTests;

internal sealed partial class SelectorScenario
{
    // Use the next captured request as the user's selection. Only options actually exposed
    // by the preceding response can be chosen, and the final POST must still match in full.
    private async Task ChooseAsync(Exchange item, Exchange next)
    {
        var options = item.Response.GetProperty("alternatives");
        if (next.Model != item.Model)
        {
            string prefix = options.GetProperty("repository").GetString() + "/";
            if (!next.Model.StartsWith(prefix, StringComparison.Ordinal) ||
                !options.GetProperty("variants").EnumerateArray().Any(v => v.GetString() == next.Model))
                throw new SmokeFailure("The requested variant was not offered.");
            await keys.SelectAsync("Available checkpoints", next.Model[prefix.Length..], retained: false);
        }
        else if (HasItems(options, "components"))
            await ChooseComponentsAsync(options, next.Request.GetProperty("componentPins"));
        else if (HasItems(options, "adapterFiles") && next.Request.TryGetProperty("adapter", out var adapter))
            await ChooseAdapterAsync(options, adapter);
        else throw new SmokeFailure("No supported UI choice for this diagnostic.");
    }

    private async Task ChooseAdapterAsync(JsonElement options, JsonElement adapter)
    {
        if (HasItems(options, "programFiles"))
            await keys.ActivateAsync("Use a file as an adapter", "DisclosureTriangle");
        await keys.ActivateAsync("Apply to a complete pipeline");
        string basis = adapter.GetProperty("basis").GetString()!;
        if (adapter.TryGetProperty("basisFile", out var file) && file.ValueKind == JsonValueKind.String)
        {
            int separator = basis.IndexOf('@');
            basis = basis.Insert(separator < 0 ? basis.Length : separator, "/" + file.GetString());
        }
        await keys.FillAsync("Base model", basis);
        await keys.SelectAsync("Adapter file", adapter.GetProperty("file").GetString()!);
        bool hasAlpha = adapter.TryGetProperty("alpha", out var alpha) && alpha.ValueKind == JsonValueKind.Number;
        string scaling = adapter.GetProperty("scaling").GetString() switch
        {
            "baked" => "Weights already include scaling",
            "alphaOverRank" when hasAlpha => "Specify alpha for layers without it",
            "alphaOverRank" => "Read alpha from each layer",
            _ => throw new SmokeFailure("Unknown adapter scaling.")
        };
        await keys.SelectAsync("Weight scaling", scaling);
        if (hasAlpha) await keys.FillAsync("Alpha", alpha.GetRawText(), "spinbutton");
        var scale = adapter.GetProperty("scale");
        if (scale.GetDouble() != 1)
        {
            await keys.ActivateAsync("Adapter settings", "DisclosureTriangle");
            await keys.FillAsync("Adapter strength", scale.GetRawText(), "spinbutton");
        }
    }

    private async Task ChooseComponentsAsync(JsonElement options, JsonElement selected)
    {
        string[] ids = selected.EnumerateObject().Select(pin => pin.Name).ToArray();
        var components = options.GetProperty("components").EnumerateArray().ToArray();
        var offered = components.SelectMany(c => c.GetProperty("candidates").EnumerateArray())
            .Select(c => c.GetString()!).ToHashSet(StringComparer.Ordinal);
        string[] custom = ids.Where(id => !offered.Contains(id)).ToArray();
        foreach (var component in components)
        {
            string role = component.GetProperty("role").GetString()!;
            bool optional = component.GetProperty("optional").GetBoolean();
            string label = role.Replace('_', ' ') + (optional ? " (optional)" : "");
            string[] requested = component.GetProperty("candidates").EnumerateArray()
                .Select(c => c.GetString()!).Where(ids.Contains).ToArray();
            if (requested.Length == 1)
            {
                if (role == "adapter_basis" && options.GetProperty("componentPins").TryGetProperty(requested[0], out _))
                {
                    await keys.FindAsync("StaticText", "Base model confirmed. Choose the components it needs to run.");
                    continue;
                }
                await keys.SelectAsync(label, requested[0]);
            }
            else if (requested.Length == 0 && component.GetProperty("allowCompatibleSource").GetBoolean() && custom.Length == 1)
            {
                await keys.SelectAsync(label, "Another compatible model");
                await keys.FillAsync("Compatible model ID", custom[0]);
            }
            else if (requested.Length == 0 && optional)
                await keys.SelectAsync(label, "Skip this component");
            else throw new SmokeFailure("Component selection is ambiguous or incomplete.");
        }
        await keys.ActivateAsync("Use these components");
    }
}
