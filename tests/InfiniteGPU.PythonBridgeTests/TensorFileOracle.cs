using System.IO.Compression;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class TensorFileOracle
{
    private static byte[] Sample => MemoryMarshal.AsBytes((ReadOnlySpan<float>)[1.25f, -0f, .5f, -2f, 4f, 3f]).ToArray();

    internal static void Contracts()
    {
        var proof = new SignatureEvidence();
        foreach (var (name, overload) in AtenOperations.FileSignatures)
        {
            var schema = AtenOperations.Resolve(name, overload) ?? throw Invalid();
            proof.Verify(schema, () =>
            {
                var files = new TensorFiles(8192);
                var input = Sample;
                files.AddInput("input0.bin", input);
                input[0] ^= 0xff;
                if (AtenOperations.FileCommand(schema with { }) != null) throw Invalid();
                Reject(() => files.Read("../input0.bin", ScalarType.Float32, 6));
                Reject(() => files.Read("input0.bin", ScalarType.Float32, 7));
                Reject(() => files.ReadInto("input0.bin", ScalarType.Float32, 6, new byte[23]));
                Reject(() => files.AddInput("input0.bin", Sample));
                Reject(() => files.Save("input0.bin", new(ScalarType.Float32, [2, 3]), Sample));
                if (name == "save")
                {
                    var spec = new TensorSpec(ScalarType.Float32, [2, 3]);
                    files.Save("result.pt", spec, Sample);
                    var archive = files.Saved("result.pt");
                    Reject(() => files.Save("result.pt", spec, new byte[1]));
                    if (!files.Saved("result.pt").AsSpan().SequenceEqual(archive)) throw Invalid();
                    using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
                    var payload = zip.GetEntry("archive/data/0") ?? throw Invalid();
                    if (zip.Entries.Count != 4 || payload.Length != Sample.Length ||
                        zip.GetEntry("archive/data.pkl") == null) throw Invalid();
                    using var body = payload.Open();
                    body.ReadExactly(input);
                    if (!input.AsSpan().SequenceEqual(Sample)) throw Invalid();
                    proof.TensorFile(schema, archive);
                    return;
                }
                if (overload == "") input = files.Read("input0.bin", ScalarType.Float32, 6);
                else files.ReadInto("input0.bin", ScalarType.Float32, 6, input);
                if (!input.AsSpan().SequenceEqual(Sample)) throw Invalid();
                proof.TensorFile(schema, input);
            });
        }
        proof.Complete(nameof(TensorFileOracle));
    }

    private static void Reject(Action call)
    {
        try { call(); }
        catch (InvalidDataException) { return; }
        throw Invalid();
    }

    internal static void Compare(nint torch, nint aten, List<string> failures)
    {
        foreach (var (name, overload) in AtenOperations.FileSignatures)
        {
            try
            {
                using var f = new Frame();
                var files = new SessionFiles(f, torch, aten, f.Import("builtins"));
                var schema = AtenOperations.Resolve(name, overload)!;
                var codec = new Tensors(f, torch);
                var data = codec.Write(new(FxElementType.Float32, [2, 3], Sample));
                using var scope = files.Enter(f.Tuple([data]));
                var kwargs = f.Own(Api.PyDict_New());
                int budget = 8192;
                if (name == "save")
                {
                    var archive = new TensorFiles();
                    archive.Save("tensor.pt", new(ScalarType.Float32, [2, 3]), Sample);
                    byte[] content = archive.Saved("tensor.pt");
                    files.Execute(f, schema, f.Tuple([data, f.String("tensor.pt")]), kwargs, default);
                    if (Api.PyDict_SetItemString(kwargs, "dtype", f.Attr(torch, "uint8")) != 0) throw Frame.Failed();
                    var bytes = files.Execute(f, AtenOperations.Resolve("from_file", "")!,
                        f.Tuple([f.String("tensor.pt"), f.Boolean(false), f.Integer(content.Length)]), kwargs, default);
                    var saved = codec.Read(bytes, ref budget);
                    if (!saved.Data.AsSpan().SequenceEqual(content)) throw Invalid();
                    var stream = f.Invoke(f.Import("io"), "BytesIO", f.Bytes(saved.Data));
                    var restored = f.CallNamed(f.Attr(torch, "load"), stream, ("weights_only", f.Boolean(true)));
                    if (Frame.Int64(f.Invoke(torch, "equal", data, restored)) != 1) throw Invalid();
                }
                else
                {
                    var outTensor = f.Invoke(torch, "zeros", f.Integer(6));
                    if (overload == "out" && Api.PyDict_SetItemString(kwargs, "out", outTensor) != 0) throw Frame.Failed();
                    var output = files.Execute(f, schema, f.Tuple([f.String("input0.bin"), f.Boolean(false), f.Integer(6)]),
                        kwargs, default);
                    if (overload == "out" && output != outTensor ||
                        !codec.Read(output, ref budget).Data.AsSpan().SequenceEqual(Sample)) throw Invalid();
                }
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{name}.{overload} attachment ({error.GetType().Name})");
            }
        }
    }

    private static InvalidDataException Invalid() => new("Incorrect tensor file contents.");
}
