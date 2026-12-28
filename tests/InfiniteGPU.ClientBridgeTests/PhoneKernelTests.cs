using InfiniteGPU.Compute.Operators;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using System.IO.Compression;
using System.Text.Json;
using Region = InfiniteGPU.Runtime.TensorRegion;

internal static class PhoneKernelTests
{
    internal static async Task RunAsync()
    {
        VerifySchemaMetadata();
        KernelManifestTests.Run();
        await KernelIsolationTests.RunAsync();
        await KernelWireTests.RunAsync();
        await using (var channel = new TestKernelHost.TestChannel())
            await new PortableTensorTests(channel, CancellationToken.None).RunAsync();
        const long ram = 512L << 20;
        const long wire = 256L << 20;
        var graph = new Region([new(ScalarType.Float32, [1])],
            [new(new TensorOperation(OperationKind.Add), [0, 0])], [1], 16);
        PhoneKernel.RequireBudget(graph, ram, wire, 8, 64);
        await Refused<InvalidDataException>(() => Budget(graph, 1, wire, 8));
        await Refused<InvalidDataException>(() => Budget(graph, ram, 1, 8));
        await Refused<InvalidDataException>(() => Budget(graph, ram, wire, 7));
        var oversized = new Region([new(ScalarType.Float32, [512, 512])],
            [new(new TensorOperation(OperationKind.MatMul), [0, 0])], [1], 4 << 20);
        await Refused<InvalidDataException>(() => Budget(oversized, ram, wire, null));
        foreach (var invalid in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity, float.MaxValue })
            await Refused<InvalidDataException>(() => PhoneKernel.ExecuteAsync(graph, [BitConverter.GetBytes(invalid)],
                new(1, false, false), null, default));
        await Refused<InvalidDataException>(() => PhoneKernel.ExecuteAsync(graph, [new byte[3]], new(1, false, false), null, default));
        await Refused<InvalidDataException>(() => PhoneKernel.ExecuteAsync(graph, [new byte[4]], new(5, false, false), null, default));

        using var owner = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var blocked = PhoneKernel.RunOnceAsync(_ =>
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            return 15;
        }, owner.Token, TimeSpan.FromSeconds(30));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await owner.CancelAsync();
            await Refused<OperationCanceledException>(() => blocked);
            if (!PhoneKernel.Draining) throw new Exception("Stalled driver was not quarantined.");
            await Refused<InvalidOperationException>(() => PhoneKernel.RunOnceAsync(_ => 1, default, TimeSpan.FromSeconds(2)));
        }
        finally { release.Set(); }
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (PhoneKernel.Draining) await Task.Delay(10, wait.Token);
        await Refused<TimeoutException>(() => PhoneKernel.RunOnceAsync(token =>
        {
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
            return 1;
        }, default, TimeSpan.FromMilliseconds(120)));
        while (PhoneKernel.Draining) await Task.Delay(10, wait.Token);
        var result = await PhoneKernel.ExecuteAsync(graph, [BitConverter.GetBytes(2f)], new(1, false, false), null, default);
        if (BitConverter.ToSingle(result.Tensors[0]) != 4f) throw new Exception("CPU did not recover.");
        Console.WriteLine("PASS phone execution quotas, finite I/O, stalled native work quarantine, timeout and clean recovery.");

        static Task Budget(Region graph, long ram, long wire, long? tensors)
        {
            PhoneKernel.RequireBudget(graph, ram, wire, tensors, 64);
            return Task.CompletedTask;
        }

        static async Task Refused<T>(Func<Task> run) where T : Exception
        {
            try { await run(); }
            catch (T) { return; }
            throw new Exception("An invalid workload was not rejected.");
        }
    }

    // The NativeAOT worker cannot fall back to reflection. Compare its generated contract
    // with the original Web defaults on every pinned ONNX and ATen signature.
    private static void VerifySchemaMetadata()
    {
        using var resource = typeof(LibrarySchemas).Assembly.GetManifestResourceStream("InfiniteGPU.Compute.OperatorSchemas")
            ?? throw new InvalidDataException();
        using var archive = new GZipStream(resource, CompressionMode.Decompress);
        using var document = JsonDocument.Parse(archive);
        var schemas = LibrarySchemas.Standard.EnumerateSignatures()
            .ToDictionary(schema => (schema.Domain, schema.Name, schema.Overload, schema.Since));
        int count = 0;
        foreach (var item in document.RootElement.GetProperty("operators").EnumerateArray())
        {
            var expected = item.Deserialize<LibrarySchema>(JsonSerializerOptions.Web) ?? throw new InvalidDataException();
            if (!schemas.Remove((expected.Domain, expected.Name, expected.Overload, expected.Since), out var actual) ||
                JsonSerializer.Serialize(expected) != JsonSerializer.Serialize(actual))
                throw new InvalidDataException("A generated operator contract changed the pinned schema.");
            count++;
        }
        if (schemas.Count != 0 || count == 0) throw new InvalidDataException("Incomplete operator table.");
        Console.WriteLine($"PASS generated JSON contracts match the {count} pinned operator schemas.");
    }
}
