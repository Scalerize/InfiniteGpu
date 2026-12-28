using InfiniteGPU.LoraTests;
using InfiniteGPU.Node;
using Microsoft.Extensions.Configuration;

using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(30));
Console.CancelKeyPress += (_, cancel) => { cancel.Cancel = true; limit.Cancel(); };
if (args is ["training-phases"])
{
    TorchSharp.torch.set_num_threads(1);
    await TrainingTests.VerifyTrainingProfilesAndArchiveAsync(limit.Token);
    return 0;
}
if (args is ["tensor-training"])
{
    TorchSharp.torch.set_num_threads(1);
    await TrainingTests.VerifyTensorTrainingAsync(limit.Token);
    return 0;
}
if (args is ["phases", var phaseRepository, var ranks, var task, .. var limits])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("AppContainers require Windows.");
    if (task is not ("train" or "decode")) throw new ArgumentException("Expected train or decode.");
    long? spare = limits switch
    {
        [] => null,
        ["--rows", var bytes] when long.TryParse(bytes, out var value) && value >= 0 => value,
        _ => throw new ArgumentException("Expected --rows <additional bytes>.")
    };
    await IsolatedPhaseChecks.RunAsync(phaseRepository, int.Parse(ranks), task == "train", spare, limit.Token);
    return 0;
}
if (args is ["phase-channel"])
{
    await PhaseChannelChecks.RunAsync(limit.Token);
    return 0;
}
if (args is ["checkpoint-replay", var rounds])
{
    TorchSharp.torch.set_num_threads(1);
    int count = int.Parse(rounds);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
    for (int i = 0; i < count; ++i) await TrainingTests.VerifyActivationCheckpointsAsync(limit.Token);
    return 0;
}
if (args is ["long-context", var directory, var length, var chunk, .. var tokens])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("AppContainers require Windows.");
    bool measure = tokens is ["--measure", ..];
    await DecoderLongCheck.RunAsync(directory, int.Parse(length), int.Parse(chunk),
        tokens.Skip(measure ? 1 : 0).Select(int.Parse).ToArray(), measure, limit.Token);
    return 0;
}
if (args is ["hybrid-lora", var adapterFixture, .. var flags])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("AppContainers require Windows.");
    int pageRows = 0;
    if (flags is [.. var modes, "--page", var rows])
    {
        pageRows = int.Parse(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageRows);
        flags = modes;
    }
    if (flags is not ([] or ["--planned"] or ["--planned", "--checkpoint"]))
        throw new ArgumentException("Expected [--planned [--checkpoint]] [--page rows].");
    await DecoderAdapterCheck.RunAsync(adapterFixture, limit.Token, flags.Length != 0, flags.Length == 2, pageRows);
    return 0;
}
if (args is ["codes", var codeFixture])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("AppContainers require Windows.");
    await DecoderCodebookCheck.RunAsync(codeFixture, limit.Token);
    return 0;
}
if (args is ["media", var mediaFixture])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("AppContainers require Windows.");
    await DecoderMediaCheck.RunAsync(mediaFixture, limit.Token);
    return 0;
}
if (args is ["media-projection", var mediaModel, var mediaCapture])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("AppContainers require Windows.");
    await DecoderMediaCheck.ReplayAsync(mediaModel, mediaCapture, true, limit.Token);
    return 0;
}
if (args.Length == 0)
{
    await TrainingTests.RunAsync(limit.Token);
    return 0;
}
var config = new ConfigurationBuilder().AddCommandLine(args[1..]).Build();
if (args[0] == "join")
{
    var options = LanguageBenchmark.Settings(1);
    config.GetRequiredSection("Compute").Bind(options);
    options.Validate();
    return await WorkerHost.JoinAsync(config, options, limit.Token);
}
if (args[0] != "bench") throw new ArgumentException("Expected no arguments or bench --model <folder> --cache <folder>.");
await LanguageBenchmark.RunAsync(config, limit.Token);
return 0;
