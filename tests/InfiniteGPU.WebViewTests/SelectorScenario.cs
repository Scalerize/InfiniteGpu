namespace InfiniteGPU.WebViewTests;

internal sealed partial class SelectorScenario(Keyboard keys, OfflineSite site, Evidence proof)
{
    private const string Model = "Hugging Face model ID";
    private const string TaskName = "What would you like to do?";
    private const string Text = "Text to video";
    private const string Image = "Image to video";
    private const string Open = "New request";

    internal async Task RunAsync()
    {
        if (proof.UpdateTarget != null)
        {
            await keys.FindAsync("button", "Restart to update", observe: "Simulated update is ready");
            await keys.FindAsync("StaticText", proof.UpdateTarget);
            if (!proof.Methods.Contains("updates:start")) throw new SmokeFailure("The prior client missed the update.");
            proof.Pass("Old client offers the required version without opening an installer");
        }
        await OpenModelAsync();
        await keys.FocusAsync("textbox", Model);
        await keys.PressAsync("Tab");
        await keys.FindAsync("button", "Chat", item => item.Focused, "First keyboard example");
        await keys.ActivateAsync(Text);
        await keys.FindAsync("button", Text, item => item.Pressed == true, "Wan example selected");
        await keys.FindAsync("textbox", Model, item => item.Value == ModelFixture.Wan, "Wan ID");
        await InspectAsync(ModelFixture.Wan);
        await ChangeOperationAsync();
        proof.Pass("Wan example, keyboard focus, options and compatible prompt");

        await keys.ActivateAsync("Previous");
        await keys.FillAsync(Model, "");
        await keys.ActivateAsync("Next");
        await keys.FindAsync("alert", "", item => item.Focused, "Empty model error");
        await keys.FindAsync("StaticText", "Enter the Hugging Face model ID in owner/model format.");
        if (proof.Inspections.Count != 1) throw new SmokeFailure("Invalid ID reached model inspection.");
        proof.Pass("Empty ID stays local and moves focus to the validation message");

        await keys.ActivateAsync("ONNX file", "radio");
        await keys.UntilAsync("ONNX source", nodes => nodes.Any(item => item.Name == "ONNX model") &&
            !nodes.Any(item => item.Role == "textbox" && item.Name == Model));
        if (proof.UpdateTarget != null && Version.Parse(proof.Desktop!) < new Version(1, 2, 12, 0))
        {
            await keys.ActivateAsync("Use a local Python model", "DisclosureTriangle");
            await keys.ActivateAsync("Export to ONNX");
            await keys.FindAsync("StaticText", "Finish updating InfiniteGPU Desktop to use this feature.",
                observe: "Unsupported command remains local");
            if (proof.Methods.Any(name => name.StartsWith("runtime:", StringComparison.Ordinal)))
                throw new SmokeFailure("The old desktop received an unsupported model command.");
            proof.Pass("Unsupported export is stopped before contacting the previous client");
        }
        await keys.ActivateAsync("Hugging Face", "radio");
        string other = "offline-lab/Architecture-" + proof.Sha256["index.html"][..10];
        await keys.FillAsync(Model, other);
        await keys.FindAsync("button", Text, item => item.Pressed == false, "Example selection cleared");
        await InspectAsync(other);
        await keys.FindAsync("textbox", "Prompt", item => item.Value.Length == 0, "Previous inputs cleared");
        await ChangeOperationAsync();
        await RequireTwoPcsAsync();
        await CloseAsync();
        proof.Pass("Source toggle, independent arbitrary ID, operation change and guidance selection");

        await OpenModelAsync();
        await keys.FillAsync(Model, ModelFixture.Delayed);
        await keys.ActivateAsync("Next");
        await keys.UntilAsync("delayed model inspection", nodes => proof.Inspections.Count == 3 &&
            nodes.Any(item => item.Role == "status") && nodes.Any(item => item.Name == "Next" && item.Disabled));
        await keys.FindAsync("StaticText", "Inspecting model inputs and outputs…", observe: "Pending model status");
        await CloseAsync();
        await site.VerifyCancellationAsync();
        if (!proof.Inspections.SequenceEqual([ModelFixture.Wan, other, ModelFixture.Delayed]))
            throw new SmokeFailure("Unexpected inspections or duplicate traffic after a task switch.");
        await keys.UntilAsync("dismissed request", nodes => !nodes.Any(item => item.Role == "dialog"));
        proof.Pass("Cancel aborts pending inspection and restores opener focus");
    }

    private async Task OpenModelAsync(string destination = "InfiniteGPU network")
    {
        await keys.ActivateAsync(Open);
        const string network = "InfiniteGPU network";
        var tree = await keys.UntilAsync("execution location", items => items.Any(item => item.Name is "Run now" or network));
        if (!tree.Any(item => item.Role == "radio" && item.Name == network)) await keys.ActivateAsync("Next");
        await keys.ActivateAsync(destination, "radio");
        if (destination != network) await keys.FindAsync("StaticText", "Offline PC");
        await keys.ActivateAsync("Next");
        await keys.ActivateAsync("Hugging Face", "radio");
        await keys.FindAsync("textbox", Model, observe: "Named Hugging Face input");
    }

    private async Task InspectAsync(string model)
    {
        await keys.ActivateAsync("Next");
        await keys.FindAsync("combobox", TaskName, item => item.Expanded == false, "Task picker collapsed");
        await keys.FindAsync("StaticText", ModelFixture.Revision(model)[..10]);
        await keys.UntilAsync("inspected model ID", nodes =>
            nodes.Any(item => item.Role == "StaticText" && item.Name.Contains(model, StringComparison.Ordinal)));
        if (proof.Inspections.LastOrDefault() != model) throw new SmokeFailure("Wrong model inspected.");
    }

    private async Task ChangeOperationAsync(string prompt = "A river at sunrise")
    {
        await keys.FillAsync("Prompt", prompt);
        await keys.FocusAsync("combobox", TaskName);
        await keys.PressAsync("Enter");
        await keys.FindAsync("option", Text, option => option.Focused && option.Selected == true, "Active text option");
        await keys.PressAsync("End");
        await keys.FindAsync("option", Image, option => option.Focused, "Keyboard end");
        await keys.PressAsync("Escape");
        await RestoredAsync("Option cancelled");
        await keys.FindAsync("textbox", "Prompt", field => field.Value == prompt);
        await keys.PressAsync("Enter");
        await keys.FindAsync("option", Text, option => option.Focused);
        await keys.PressAsync("End");
        await keys.FindAsync("option", Image, option => option.Focused);
        await keys.PressAsync("Enter");
        await RestoredAsync("Image task selected");
        await keys.FindAsync("textbox", "Prompt (optional)", field => field.Value == prompt, "Compatible prompt retained");
        await keys.UntilAsync("image input", items => items.Any(item => item.Name == "Image" && item.Role == "button"));
    }

    private Task<Control> RestoredAsync(string step) =>
        keys.FindAsync("combobox", TaskName, item => item.Focused && item.Expanded == false, step);

    private async Task RequireTwoPcsAsync()
    {
        const string control = "Prompt guidance";
        await keys.ActivateAsync("Distribute this model", "DisclosureTriangle");
        await keys.FocusAsync("combobox", control);
        await keys.PressAsync("Enter");
        await keys.FindAsync("option", "One PC per step", item => item.Focused && item.Selected == true, "Default guidance");
        await keys.PressAsync("End");
        await keys.FindAsync("option", "Require two PCs", item => item.Focused, "Parallel guidance");
        await keys.PressAsync("Enter");
        await keys.FindAsync("combobox", control, item => item.Focused && item.Expanded == false, "Guidance focus restored");
        await keys.UntilAsync("selected guidance", items =>
            items.Any(item => item.Name.Contains("The run can start only with a compatible pair", StringComparison.Ordinal)));
    }

    private async Task CloseAsync()
    {
        await keys.ActivateAsync("Cancel");
        await keys.FindAsync("button", Open, item => item.Focused, "Opener focus restored");
    }
}
