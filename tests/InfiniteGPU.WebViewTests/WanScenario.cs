namespace InfiniteGPU.WebViewTests;

internal sealed partial class SelectorScenario
{
    internal async Task RunWanAsync(WanRequests requests)
    {
        var destinations = new[]
        {
            ("InfiniteGPU network", "/api", "Maximum charge"),
            ("My PCs", "/api/personal", "My PCs"),
            ("Mixed", "/api/mixed", "Maximum network charge"),
        };
        foreach (var (destination, prefix, heading) in destinations)
        foreach (var image in new[] { false, true })
        {
            string operation = image ? "image-to-video" : "text-to-video";
            Console.WriteLine($"SELECT {operation} on {destination}");
            requests.Begin(prefix, image);
            await OpenModelAsync(destination);
            await keys.ActivateAsync(Text);
            await keys.FindAsync("textbox", Model, field => field.Value == ModelFixture.Wan);
            await keys.ActivateAsync("Next");
            await keys.FindAsync("heading", "text-to-video · Distributed");
            if (image)
            {
                await ChangeOperationAsync(WanRequests.Prompt);
                await keys.FindAsync("heading", "image-to-video · Distributed");
                await requests.AttachImageAsync();
                await keys.FindAsync("StaticText", "input.png");
            }
            else await keys.FillAsync("Prompt", WanRequests.Prompt);
            await keys.VerifyRevisionAsync(requests.Revision);
            await keys.ActivateAsync("Next");
            await keys.FindAsync("heading", heading);
            await keys.FindAsync("heading", ModelFixture.Wan);
            await requests.VerifyUploadAsync();
            await keys.ActivateAsync(prefix == "/api/personal" ? "Run on my PCs" : "Request execution");
            await keys.UntilAsync("simulated creation", nodes => requests.Submitted && !nodes.Any(n => n.Role == "dialog"));
            proof.Pass($"{operation} on {destination}, reviewed and submitted with matching revision and charge");
        }
        if (proof.Inspections.Count == 0 || proof.Runs?.Count != 6 || !proof.Routes.Contains("GET /api/task-limits"))
            throw new SmokeFailure("Incomplete Wan request campaign.");
    }
}
