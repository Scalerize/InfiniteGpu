using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Finance.Models;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    // Two forward regions (gate, selected branch) and a backward region per epoch.
    private const int Epochs = 2;
    internal const int TrainingRegions = Epochs * 3;
    private const float Rate = .1f;

    internal async Task RunTrainingRegionsAsync(string fixture, RegionTrainingRecovery? recovery, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!DelegatedModule.IsAvailable || CaptureImage.Digest(Path.GetFullPath(fixture)) !=
            CaptureImage.Digest(CaptureImage.Package(AppContext.BaseDirectory)))
            throw new InvalidOperationException("Build with TestInputCapture set to the matching trusted Capture directory.");

        var source = DelegationFixture.ReadFixture("ReviewedFixture", "BRANCH", DelegationFixture.Digest);
        var request = """
            {"version":1,"source":{"kind":"module","path":"model.py"},
             "inputs":[{"name":"x","shape":[2,2],"dtype":"float32"}],
             "outputs":["prediction","loss"],
             "training":{"loss":"loss","artifacts":"sgd","parameters":["scale"],"inputs":["x"]}}
            """u8.ToArray();
        var target = Personal ? RunTarget.Personal : _mixedOwner != null ? RunTarget.Mixed : RunTarget.Network;
        var passes = new List<TrainingPass>();
        var draft = await Prepare(request, null);
        float[] x = [-.2f, -1.4f, -.3f, .1f];
        if (recovery == null)
            await Run(draft, x, Epochs, last: true);
        else
        {
            var resumed = await Run(draft, x, 1, last: false);
            // Change the order of the examples, preserving the analytical gradient.
            await Run(resumed, [x[2], x[3], x[0], x[1]], 1, last: true);
            if (passes[0].Quote.QuoteId == passes[1].Quote.QuoteId ||
                passes[0].Quote.ScopeSha256 == passes[1].Quote.ScopeSha256)
                throw new InvalidDataException("A resumed checkpoint reused a previous approval.");
        }
        Console.WriteLine("PASS region training final checkpoint reopens with the reviewed source and fresh inputs.");
        var receipts = await _grants.VerifyTrainingAsync(recovery, ct);
        await VerifyTrainingChargesAsync(target, passes, receipts, ct);

        async Task<LocalModuleBundle> Prepare(byte[] metadata, byte[]? checkpoint)
        {
            var files = new Dictionary<string, byte[]> { ["model.py"] = source, ["request.json"] = metadata };
            if (checkpoint != null) files.Add("state.safetensors", checkpoint);
            var selected = await LocalModuleBundle.ReadAsync(files.Keys.ToArray(), false,
                (name, _, _) => Task.FromResult(files[name]), ct, prepareTraining: true, omitSamples: true);
            return await selected.ForDelegatedTrainingAsync(ct);
        }

        async Task<LocalModuleBundle> Run(LocalModuleBundle draft, float[] x, int epochs, bool last)
        {
            var batch = await draft.WithInputsAsync(new Dictionary<string, byte[]>
                { ["x"] = NumpyTensor.Encode(x, [2, 2], 1024) }, ct);
            var scope = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { Nonce = Guid.NewGuid(), target, epochs, Rate, batch.Files })));
            var limits = new RegionQuoteRequest(epochs * 3 + 1, 1 << 20, 360, scope)
                { TrainingPhases = true, MaxOperations = 64 };
            var api = new RegionApi(_http, () => _token, new RegionStorage(this));
            var offer = await api.QuoteAsync(target, limits, ct);
            decimal maximum = decimal.Parse(offer.Quote.MaximumUsd, CultureInfo.InvariantCulture);
            if (last && recovery != null)
            {
                var before = await SummaryAsync(ct);
                if (before.ReservedUsd != 0) throw new InvalidDataException("The previous training session retained a hold.");
                (Guid Task, decimal Held)? original = null;
                recovery.Arm(target, async (id, token) =>
                {
                    var active = await ReceiptAsync(id, token);
                    var current = await SummaryAsync(token);
                    decimal unit = Usd(offer.Quote.UnitPriceUsd);
                    decimal reserved = Usd(active.ReservedUsd);
                    if (active.TaskId != id || active.Lines.Length != 0 || Usd(active.ChargedUsd) != 0 ||
                        reserved > unit || current.TotalDebits != before.TotalDebits || current.Balance != before.Balance ||
                        current.ReservedUsd != maximum - unit + reserved ||
                        current.AvailableBalance != current.Balance - current.ReservedUsd ||
                        original.HasValue && original.Value != (id, current.ReservedUsd))
                        throw new InvalidDataException("An admission retry changed the training reservation.");
                    original = (id, current.ReservedUsd);
                });
            }
            RegionProgress progress = default;
            byte[] result;
            await using (var session = offer.Accept(scope, target, maximum, offer.Quote.MaxOperations, p => progress = p, ct))
            {
                var executor = new FxRegionExecutor(session, session.Policy, 1 << 20, training: true);
                result = await DelegatedModule.TrainAsync(batch, executor, session.MaxCalls, epochs, Rate, ct);
            }
            if (progress.Calls != epochs * 3 || progress is not { Operations: > 5 and <= 64, ReservedBytes: > 0 } ||
                progress.ReservedBytes > limits.MaxTransferBytes || progress.EstimatedCost > maximum)
                throw new InvalidDataException("Training exceeded its approved quote or skipped a region.");
            Console.WriteLine($"PASS region training via {target}, {progress.Calls} calls, {progress.Operations} operations, " +
                $"{progress.ReservedBytes} bytes, all receipts within the approved budget.");

            using var archive = new ZipArchive(new MemoryStream(result, writable: false), ZipArchiveMode.Read);
            var state = Read("state.safetensors");
            VerifyTrainingState(x, state, Read, last);
            var resumed = await Prepare(Read("request.json"), state);
            if (resumed.SourceSha256 != draft.SourceSha256 ||
                resumed.Review.Inputs is not [{ Name: "x", HasValue: false }] ||
                resumed.Files.Single(file => file.Name == "state.safetensors").Sha256 != Convert.ToHexStringLower(SHA256.HashData(state)))
                throw new InvalidDataException("The private checkpoint could not be reopened without training samples.");
            passes.Add(new(offer.Quote, progress));
            return resumed;

            byte[] Read(string name)
            {
                var entry = archive.GetEntry(name) ?? throw new InvalidDataException("Missing training result.");
                if (entry.Length is < 1 or > LocalModuleBundle.MaximumResultBytes) throw new InvalidDataException();
                using var stream = entry.Open();
                var bytes = new byte[entry.Length];
                stream.ReadExactly(bytes);
                return bytes;
            }
        }
    }

    private sealed record TrainingPass(RegionQuoteDto Quote, RegionProgress Settled);

    private async Task VerifyTrainingChargesAsync(RunTarget target, IReadOnlyList<TrainingPass> passes,
        ComputeGrants.TrainingGrant[] grants, CancellationToken ct)
    {
        var summary = await SummaryAsync(ct);
        int index = 0, debits = 0;
        decimal total = 0;
        foreach (var pass in passes)
        {
            decimal paid = 0;
            var quoteId = Guid.ParseExact(pass.Quote.QuoteId, "N");
            for (int i = 0; i < pass.Settled.Calls; i++)
            {
                var grant = grants[index++];
                var receipt = await ReceiptAsync(grant.TaskId, ct);
                decimal amount = Usd(receipt.ChargedUsd);
                var ledger = summary.LedgerEntries.Where(entry => entry.TaskId == grant.TaskId).ToArray();
                if (grant.Scope != RegionSourceDigests.ScopeFor(quoteId, grant.Phase) ||
                    target != RunTarget.Mixed && grant.Personal != (target == RunTarget.Personal) ||
                    receipt.Lines is not [{ Engine: "cpu" } line] || line.SubtaskId != grant.Job ||
                    Usd(receipt.ReservedUsd) != 0 || amount != Usd(line.ChargedUsd) ||
                    (grant.Personal ? amount != 0 || ledger.Length != 0 :
                        amount <= 0 || ledger is not [{ Kind: FinanceLedgerEntryKind.Debit } entry] || entry.Amount != amount))
                    throw new InvalidDataException("A replay changed a region's destination, lease, charge or debit.");
                if (amount > 0) debits++;
                paid += amount;
            }
            if (paid != pass.Settled.EstimatedCost || paid > Usd(pass.Quote.MaximumUsd))
                throw new InvalidDataException("Receipts do not match the authorized training budget.");
            total += paid;
        }
        if (index != TrainingRegions || summary.ReservedUsd != 0 || summary.AvailableBalance != summary.Balance ||
            summary.LedgerEntries.Count != debits || summary.TotalDebits != total || summary.TotalCredits != 0 ||
            summary.Balance != (Personal ? 0 : OpeningBalance) - total ||
            target == RunTarget.Mixed && passes.Count == 2 && debits is 0 or TrainingRegions)
            throw new InvalidDataException("Unexpected account or device usage after closing the training sessions.");
        Console.WriteLine($"PASS region training {target}, {passes.Count} closed quotes, {debits} external debits, " +
            $"{TrainingRegions - debits} personal completions, no open hold or duplicate charge.");
    }

    private static void VerifyTrainingState(float[] x, byte[] state, Func<string, byte[]> read, bool last)
    {
        float[] Values(string name) => NumpyTensor.Decode(name, read(name)).AsTensor<float>().ToArray();
        var predictions = Values("output000.npy");
        var loss = Values("output001.npy").Single();
        var scaleGradient = Values("output002.npy");
        var inputGradient = Values("output003.npy");
        var scale = SafeTensorReader.IndexBuffer(state).Values.Single();
        if (scale is not { Name: "scale", DType: "F32", Length: 8 } ||
            predictions.Length != 4 || scaleGradient.Length != 2 || inputGradient.Length != 4)
            throw new InvalidDataException("Unexpected trained parameter or gradient shape.");

        // Independent derivatives of mean((x * scale)^2). The exported outputs are those
        // of the second forward pass, while the checkpoint is already one update ahead.
        float[] initial = [2f, -.5f];
        float initialLoss = 0, expectedLoss = 0;
        for (int j = 0; j < initial.Length; j++)
        {
            var sum = x[j] * x[j] + x[j + 2] * x[j + 2];
            var afterFirst = last ? initial[j] - Rate * .5f * initial[j] * sum : initial[j];
            var gradient = .5f * afterFirst * sum;
            initialLoss += .25f * sum * initial[j] * initial[j];
            expectedLoss += .25f * sum * afterFirst * afterFirst;
            Near(gradient, scaleGradient[j]);
            Near(afterFirst - Rate * gradient, BitConverter.ToSingle(state.AsSpan((int)scale.Offset + j * 4)));
            for (int i = j; i < x.Length; i += 2)
            {
                Near(MathF.Pow(x[i] * afterFirst, 2), predictions[i]);
                Near(.5f * x[i] * afterFirst * afterFirst, inputGradient[i]);
            }
        }
        Near(expectedLoss, loss);
        if (!last) return;
        if (!(loss < initialLoss)) throw new InvalidDataException("Training did not decrease the loss.");
        Console.WriteLine(FormattableString.Invariant(
            $"PASS region training loss {initialLoss:R} to {loss:R}, predictions, both gradients and two sender SGD updates verified."));

        static void Near(float expected, float actual)
        {
            if (!(MathF.Abs(expected - actual) <= 1e-6f))
                throw new InvalidDataException("Incorrect training value after checkpoint resume.");
        }
    }
}
