using System.Text.Json;

namespace InfiniteGPU.WebViewTests;

internal sealed partial class SelectorScenario
{
    internal async Task RunCatalogAsync(CatalogReplay replay)
    {
        int count = 0;
        foreach (var group in replay.Cases)
        {
            string repository = group[0].Repository;
            Console.WriteLine($"SELECT {repository}");
            await OpenModelAsync();
            await keys.FillAsync(Model, repository);
            string[] operations = [];
            string? revision = null;
            for (int i = 0; i < group.Length; i++)
            {
                var item = group[i];
                await keys.FindAsync("textbox", Model, field => field.Value == item.Model);
                await keys.ActivateAsync("Next");
                int expected = ++count;
                await keys.UntilAsync($"inspection {expected}", _ => replay.Consumed >= expected);
                if (item.Status == 200)
                {
                    revision = item.Response.GetProperty("revision").GetString()!;
                    operations = await VerifySignatureAsync(item, revision);
                }
                else
                {
                    await DiagnosticAsync(item);
                    if (i + 1 < group.Length) await ChooseAsync(item, group[i + 1]);
                }
                if (replay.Consumed != count) throw new SmokeFailure("An action sent duplicate inspection requests.");
            }

            await CloseAsync();
            proof.Catalog.Add(new(repository, group.Length, group[^1].Status, revision, operations,
                group.Where(x => x.Status == 422).Select(x => x.Code).ToArray()));
            proof.Pass($"{repository} returned {group[^1].Status} in {group.Length} inspection(s)");
        }
        if (replay.Consumed != count || proof.Inspections.Count != count || !proof.Routes.Contains("GET /api/task-limits"))
            throw new SmokeFailure("Missing or unexpected catalog traffic.");
        int successes = proof.Catalog.Count(item => item.Status == 200);
        proof.Pass($"Catalog replay, {count} exchanges, {successes} signatures, {proof.Catalog.Count - successes} diagnostics");
    }

    private async Task DiagnosticAsync(Exchange item)
    {
        string message = item.Response.GetProperty("error").GetString()!.Trim();
        await keys.FindAsync("status", "", n => n.Focused, "Inspection diagnostic");
        await keys.UntilAsync($"diagnostic {item.Code}", tree =>
            tree.Any(n => n.Role == "StaticText" && n.Name.Trim() == message) &&
            tree.Any(n => n.Role == "textbox" && n.Name == Model && n.Value == item.Model) &&
            !tree.Any(n => n.Role == "heading" && n.Name == "Outputs"));
    }

    private async Task<string[]> VerifySignatureAsync(Exchange item, string revision)
    {
        // The adapter editor on the preceding page can show the same short commit.
        // Wait for the result step before inspecting the full revision tooltip.
        await keys.FindAsync("heading", "Outputs");
        await keys.FindAsync("StaticText", revision[..10]);
        await keys.VerifyRevisionAsync(revision);
        // Chromium can expose the separator as a separate static-text sibling.
        await keys.UntilAsync("inspected model ID", tree => tree.Any(n => n.Role == "StaticText" &&
            (n.Name.Trim() == item.Model || n.Name.StartsWith(item.Model + " ·", StringComparison.Ordinal))));
        var signature = item.Response;
        await VerifyOperationAsync(signature);

        string active = signature.GetProperty("pipeline").GetString()!;
        if (!HasItems(signature, "operations") || signature.GetProperty("operations").GetArrayLength() < 2)
        {
            await keys.UntilAsync("single task", tree => !tree.Any(n => n.Role == "combobox" && n.Name == TaskName));
            return [active];
        }

        var choices = signature.GetProperty("operations").EnumerateArray().ToArray();
        string[] pipelines = choices.Select(op => op.GetProperty("pipeline").GetString()!).ToArray();
        if (pipelines.Count(name => name == active) != 1) throw new SmokeFailure("Ambiguous default operation.");
        string[] labels = pipelines.Select(name => Label(name, '-')).ToArray();
        foreach (var operation in choices)
        {
            string pipeline = operation.GetProperty("pipeline").GetString()!;
            if (pipeline == active) continue;
            await keys.SelectAsync(TaskName, Label(pipeline, '-'), labels);
            await RestoredAsync("Catalog operation changed");
            await VerifyOperationAsync(operation);
            await keys.VerifyRevisionAsync(revision);
        }
        return pipelines;
    }

    private async Task VerifyOperationAsync(JsonElement operation)
    {
        string placement = operation.GetProperty("distributed").GetBoolean() ? "Distributed" : "Single PC per item";
        await keys.FindAsync("heading", operation.GetProperty("pipeline").GetString() + " · " + placement);
        foreach (var input in operation.GetProperty("inputs").EnumerateArray())
        {
            string name = Label(input.GetProperty("name").GetString()!, '_');
            if (input.TryGetProperty("optional", out var optional) && optional.ValueKind == JsonValueKind.True)
                name += " (optional)";
            bool inline = input.GetProperty("kind").GetString() is "text" or "json";
            await keys.FindAsync(inline ? "textbox" : "button", name);
        }
        await keys.FindAsync("heading", "Outputs");
        foreach (var output in operation.GetProperty("outputs").EnumerateArray())
            await keys.FindAsync("StaticText", output.GetProperty("name").GetString()!);
    }

    private static string Label(string name, char separator) =>
        char.ToUpperInvariant(name[0]) + name[1..].Replace(separator, ' ');

    private static bool HasItems(JsonElement source, string name) =>
        source.TryGetProperty(name, out var fields) && fields.ValueKind == JsonValueKind.Array && fields.GetArrayLength() > 0;
}
