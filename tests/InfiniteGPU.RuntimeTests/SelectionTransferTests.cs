using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SelectionTransferTests
{
    private static Region Coordinates() => new([new(ScalarType.Float32, [2, 3])],
        [new(new DataSelection(OperationKind.NonZero), [0])], [1], 4096);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6)]
    public async Task ReservesTheUpperBoundButReceivesTheActualCoordinates(int count)
    {
        var region = Coordinates();
        var package = RegionPackage.Describe(region, new(), default);
        byte[][] data = [new byte[24]];
        for (int i = 0; i < count; ++i) BitConverter.GetBytes(1f).CopyTo(data[0], 4 * i);
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default);
        byte[] file = [.. NumpyHeader.Create("<i8", [2, count]), .. actual.Tensors[0]];
        using var service = new Files(file, region.Outputs[0]);
        Assert.Equal(package.DownloadBytes, NumpyHeader.Create("<i8", [2, 6]).Length + 96L);
        Assert.Equal(WorkerEngineProfileDto.PortableRegionProfile, package.Workload.PortableProfile);
        var restored = PortableRegionGraph.Read(package.Graph);
        Assert.True(restored.HasVariableOutputs);
        var output = restored.Values[Assert.Single(restored.Outputs)];
        Assert.True(output.Matches(region.Values[region.Outputs[0]]));
        Assert.Equal(1, output.VariableAxis);
        var header = PortableRegionGraph.Header(output, [2, count]);
        Assert.Equal(NumpyHeader.Create("<i8", [2, count]), header);
        Assert.Equal(file.Length, header.Length + output.CheckedBytes(ScalarType.Int64, [2, count]));
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Header(output, [2, 7]));
        var response = await service.ReadAsync(region, data);
        Assert.Equal(file.LongLength, response.Downloaded);
        Assert.Equal(package.DownloadBytes, service.Reserved);
        Assert.Equal(0, response.DirectBytes);
        Assert.Equal(new long[] { 2, count }, response.Dimensions[0].ToArray());
        Assert.Equal(actual.Tensors[0], response.Tensors[0]);
        Assert.Single(response.Outputs);

        var batch = await RegionBatch.ExecuteAsync(region, data, new(), 1, 8192, 0, 0,
            (_, _, _, _) => Task.FromResult(actual), default);
        Assert.Equal(actual.Tensors[0], batch.Tensors[0]);
        Assert.Equal(new long[] { 2, count }, batch.OutputDimensions[0].ToArray());
    }

    [Theory]
    [InlineData("type")]
    [InlineData("axis")]
    [InlineData("extra")]
    [InlineData("header")]
    [InlineData("digest")]
    [InlineData("extent")]
    [InlineData("rank")]
    [InlineData("wrong-file")]
    public async Task AShortReceiptMustStillBeCanonicalAndBoundToTheCall(string scenario)
    {
        var region = Coordinates();
        int[] shape = scenario switch { "axis" => [1, 2], "rank" => [2], _ => [2, 1] };
        byte[] header = NumpyHeader.Create(scenario == "type" ? "<f8" : "<i8", shape);
        if (scenario == "header") header[^2] = (byte)'\t';
        byte[] file = [.. header, .. new byte[scenario == "extra" ? 17 : 16]];
        using var service = new Files(file, region.Outputs[0], scenario);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ReadAsync(region, [new byte[24]]));
    }

    [Fact]
    public void EmptyBooleanSelectionStillValidatesItsHeaderAndPayload()
    {
        var spec = RegionShapes.Infer(new DataSelection(OperationKind.Compress),
            [new(ScalarType.Bool, [3]), new(ScalarType.Bool, [3])]);
        byte[] empty = NumpyHeader.Create("|b1", [0]);
        Assert.Equal(0, RegionPackage.ResolveVariable(spec, empty).Shape[0]);
        Assert.Throws<InvalidDataException>(() => RegionPackage.ResolveVariable(spec,
            [.. NumpyHeader.Create("|b1", [1]), 2]));
        Assert.Throws<InvalidDataException>(() => RegionPackage.ResolveVariable(spec,
            [.. NumpyHeader.Create("|b1", [4]), 1, 0, 1, 0]));
    }

    private sealed class Files(byte[] file, int slot, string scenario = "valid") : HttpMessageHandler, IRegionArtifacts
    {
        private readonly Guid _task = Guid.NewGuid(), _subtask = Guid.NewGuid(), _scope = Guid.NewGuid();
        internal long Reserved { get; private set; }

        internal async Task<RegionPackage.Received> ReadAsync(Region region, byte[][] data)
        {
            using var http = new HttpClient(this, false) { BaseAddress = new Uri("https://test.invalid") };
            var api = new RegionApi(http, () => "synthetic", this);
            return await RegionPackage.ReadAsync(api, _task, _subtask, _scope, region, data, default);
        }

        public bool IsStorage(Uri address) => false;

        public Task<byte[]> DownloadAsync(string reference, int limit, CancellationToken cancellation)
        {
            Assert.True(ArtifactReference.IsFor(reference, _task, _subtask, TaskUploadFileType.Output, RegionModel.Name(slot), "npy"));
            Reserved = limit;
            return Task.FromResult(file);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/tasks/{_task:D}/results", request.RequestUri!.AbsolutePath);
            string name = RegionModel.Name(slot);
            string fileUrl = ArtifactReference.Create(_task, scenario == "wrong-file" ? Guid.NewGuid() : _subtask,
                TaskUploadFileType.Output, name, "npy");
            string sha256 = scenario == "digest" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(file));
            long? bytes = scenario == "extent" ? file.Length + 1 : null;
            var content = new[] { new { name, format = "npy", fileUrl, sha256, bytes } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { RequestMessage = request, Content = JsonContent.Create(content) });
        }
    }
}
