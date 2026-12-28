using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace InfiniteGPU.WebViewTests;

// No interpreter, network or filesystem reads in this receiver. Validate what the
// production bundle handed to WebView2 before returning the simulated quote.
internal sealed class PythonFixture
{
    private Guid _task;
    private Guid _model;
    private string? _target;
    internal string? Target => _target;
    private int _quotes;

    internal object Handle(string method, JsonElement payload, IReadOnlyList<object>? files)
    {
        Guid taskId = payload.GetProperty("taskId").GetGuid();
        if (payload.GetProperty("version").GetInt32() != 1 || taskId == Guid.Empty)
            throw new SmokeFailure("Invalid Python bridge envelope.");
        const string mode = "inference";
        string[] outputs = ["prediction"];
        int[] shape = [1, 3];
        var expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(3);
        if (method == "runtime:preparePython")
        {
            _target = payload.GetProperty("target").GetString();
            if (_task != Guid.Empty || files is { Count: > 0 } || payload.GetProperty("mode").GetString() != mode ||
                _target is not ("network" or "personal" or "mixed") || payload.TryGetProperty("inputs", out _))
                throw new SmokeFailure("Preparing the model must not submit data.");
            _task = taskId;
            _model = Guid.NewGuid();
            _quotes = 0;
            return new
            {
                status = "ready",
                model = new
                {
                    version = 1, taskId, target = _target, mode, modelId = _model, expiresAtUtc, fileCount = 2,
                    inputs = new[] { new { name = "sample", dtype = "float32", shape, bytes = 0 } }, outputs
                }
            };
        }
        if (_task != taskId) throw new SmokeFailure("The model selection changed between steps.");
        if (method == "runtime:cancelPython")
        {
            if (_quotes != 2) throw new SmokeFailure("Expected two distinct input reviews before cancellation.");
            _task = Guid.Empty;
            return new { status = "canceled" };
        }
        var entries = payload.GetProperty("inputs");
        if (method != "runtime:quotePython" || payload.GetProperty("modelId").GetGuid() != _model ||
            entries.GetArrayLength() != 1 || entries[0].GetProperty("name").GetString() != "sample")
            throw new SmokeFailure("Invalid input binding.");
        bool matches = _quotes switch
        {
            0 => files is not { Count: > 0 } && entries[0].GetProperty("json").GetString() == "[[1,2,3]]",
            1 => files is [CoreWebView2File file] && Path.GetFileName(file.Path) == "sample.npy" &&
                entries[0].EnumerateObject().Count() == 1,
            _ => false
        };
        if (!matches) throw new SmokeFailure("Expected JSON first and a single WebView2 NPY file handle second.");
        ++_quotes;
        return new
        {
            status = "ready",
            quote = new
            {
                version = 1, taskId, mode, target = _target, quoteId = Guid.NewGuid(), expiresAtUtc,
                unitPriceUsd = _target == "personal" ? "0" : "0.00025",
                maxChargeUsd = _target == "personal" ? "0" : "1.024", fileCount = 3,
                inputs = new[] { new { name = "sample", dtype = "float32", shape, bytes = 140 } }, outputs,
                maxDurationSeconds = 360, maxCalls = 4096, maxOperations = 1048576, maxTransferBytes = 2147483648L
            }
        };
    }
}

internal sealed partial class SelectorScenario
{
    private async Task PythonInputsAsync(string destination, string target)
    {
        int quotes = proof.Methods.Count(m => m == "runtime:quotePython");
        int cancels = proof.Methods.Count(m => m == "runtime:cancelPython");
        await OpenModelAsync(destination);
        await keys.ActivateAsync("Python / PyTorch", "radio");
        await keys.FillAsync("Name", "Offline inference");
        await keys.ActivateAsync("Choose PyTorch files");
        await keys.FindAsync("StaticText", "model.py · 2 files", observe: "Model without samples");
        await keys.ActivateAsync("Next");
        await keys.FillAsync("JSON values", "[[1,2,3]]");
        if (proof.Methods.Count(m => m == "runtime:quotePython") != quotes) throw new SmokeFailure("Premature quote.");
        await keys.ActivateAsync("Next");
        if (proof.PythonDestinations.LastOrDefault() != target) throw new SmokeFailure("Incorrect Python destination.");
        await keys.CaptureReviewAsync(target, file: false);
        await keys.ActivateAsync("Previous");
        await keys.SelectAsync("Data type", "File", ["JSON", "File"]);
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-Input-");
        string path = Path.Combine(folder.FullName, "sample.npy");
        try
        {
            using (var file = new BinaryWriter(File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                file.Write(new byte[] { 0x93, 78, 85, 77, 80, 89, 1, 0, 118, 0 });
                file.Write(Encoding.ASCII.GetBytes("{'descr': '<f4', 'fortran_order': False, 'shape': (1, 3), }".PadRight(117) + "\n"));
                file.Write(1f);
                file.Write(2f);
                file.Write(3f);
            }
            await keys.AttachNpyAsync(path);
            await keys.FindAsync("StaticText", "sample.npy", observe: "NPY selected on Inputs");
            await keys.ActivateAsync("Next");
            await keys.CaptureReviewAsync(target, file: true);
            await CloseAsync();
            await keys.UntilAsync("release of Python draft",
                _ => proof.Methods.Count(m => m == "runtime:cancelPython") == cancels + 1);
            proof.Pass($"{destination}, PyTorch JSON and native NPY, keep-awake reminder and cancellation before launch");
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
    }
}
