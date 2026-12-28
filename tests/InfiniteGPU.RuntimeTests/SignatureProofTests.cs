using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class SignatureProofTests
{
    [Fact]
    public void SmallFloatDifferencesAreToleratedButChangesOfClassOrSignOfInfinityAreNot()
    {
        var spec = new TensorSpec(ScalarType.Float32, [5]);
        float[] values = [1, -2, float.NaN, float.NegativeInfinity, float.PositiveInfinity];
        bool Compare(params float[] actual) =>
            PlacementWitness.Agrees(spec, MemoryMarshal.AsBytes(values.AsSpan()), MemoryMarshal.AsBytes(actual.AsSpan()));
        Assert.True(Compare(1.00001f, -2, float.NaN, float.NegativeInfinity, float.PositiveInfinity));
        Assert.False(Compare(1.01f, -2, float.NaN, float.NegativeInfinity, float.PositiveInfinity));
        Assert.False(Compare(1, -2, 0, float.NegativeInfinity, float.PositiveInfinity));
        Assert.False(Compare(1, -2, float.NaN, float.PositiveInfinity, float.PositiveInfinity));
        Assert.False(Compare(1, -2, float.NaN, float.NegativeInfinity, float.MaxValue));
        Assert.False(Compare(1, -2, float.NaN, float.NegativeInfinity));
        Assert.False(Compare(1, -2, float.NaN, float.NegativeInfinity, float.PositiveInfinity, 0));
    }

    [Fact]
    public void IntegralAndBooleanOutputsRequireExactBytes()
    {
        var integer = new TensorSpec(ScalarType.Int64, []);
        Assert.True(PlacementWitness.Agrees(integer, BitConverter.GetBytes(long.MaxValue), BitConverter.GetBytes(long.MaxValue)));
        Assert.False(PlacementWitness.Agrees(integer, BitConverter.GetBytes(1L << 32), BitConverter.GetBytes(0L)));
        var boolean = new TensorSpec(ScalarType.Bool, [2]);
        Assert.True(PlacementWitness.Agrees(boolean, [0, 1], [0, 1]));
        Assert.False(PlacementWitness.Agrees(boolean, [0, 1], [0, 2]));
        Assert.False(PlacementWitness.Agrees(boolean, [1], [1]));
    }

    [Fact]
    public void TimingsRequireTheExactNumericalEvidenceAndSeparateColdAndRepeatedResults()
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal) { ["ai.onnx::Abs@13"] = "Abs" };
        string digest = InventoryReview.Digest(table);
        var cpu = new
        {
            Signature = table.Single().Key, Sample = 1, Phase = "Inference", Inputs = "Float32[4]", Steps = "Abs",
            Outputs = "Float32[4]", Processor = "Cpu", Provider = "CPUExecutionProvider", Device = 0,
            Status = "Reference", Sha256 = new string('A', 64)
        };
        var gpu = cpu with { Processor = "Gpu", Provider = "DmlExecutionProvider", Status = "Verified" };
        var directory = Directory.CreateTempSubdirectory("infinitegpu-timings-");
        string folder = Path.Combine(directory.FullName, "timings");
        Directory.CreateDirectory(folder);
        string evidence = Path.Combine(directory.FullName, "Example.json");
        string measurements = Path.Combine(folder, "Example.tsv");
        string csv = Path.Combine(directory.FullName, "operator-performance.csv");
        string header = $"Revision\t{digest}\n" +
            "Signature\tSample\tPhase\tInputs\tSteps\tOutputs\tProcessor\tProvider\tDevice\t" +
            "TensorBytes\tCompileNs\tFirstNs\tWarmMedianNs\tThreadAllocatedBytes\tRepetitions\n";
        string shape = $"{cpu.Signature}\t1\tInference\tFloat32[4]\tAbs\tFloat32[4]\t";
        string a = shape + "Cpu\tCPUExecutionProvider\t0\t32\t100\t75\t25\t44\t5\n";
        string b = shape + "Gpu\tDmlExecutionProvider\t0\t32\t250\t55\t20\t64\t5\n";
        try
        {
            File.WriteAllText(evidence, JsonSerializer.Serialize(new
            {
                Revision = digest, Suite = "Example", Runtime = "1.24.4",
                ManagedRuntime = Environment.Version.ToString(), Rows = new[] { cpu, gpu }
            }));
            void Save(string lines)
            {
                File.WriteAllText(measurements, lines);
                using var summary = new StreamWriter(Stream.Null);
                var proof = SignatureReport.Read(directory.FullName, table);
                proof.Write(directory.FullName, summary, table);
            }

            Save(header + a + b);
            var results = File.ReadAllLines(csv);
            Assert.Equal(3, results.Length);
            Assert.EndsWith("\"175\",\"25\",\"44\",\"5\",\"Oui\",\"Non\"", results[1]);
            Assert.EndsWith("\"305\",\"20\",\"64\",\"5\",\"Non\",\"Oui\"", results[2]);
            Save(header + a + b.Replace("20\t64\t5", "\t\t0"));
            Assert.EndsWith("\"Oui\",\"\"", File.ReadAllLines(csv)[1]);
            Save(header + a);
            Assert.EndsWith("\"\",\"\"", File.ReadAllLines(csv)[1]);
            foreach (string invalid in new[]
            {
                header + a + a, header + a.Replace("Float32[4]", "Float32[5]"),
                header.Replace(digest, new string('B', 64)) + a,
                header + a + b.Replace("DmlExecutionProvider", "CPUExecutionProvider"),
                header + a + b.Replace("\t32\t", "\t16\t"), header + a.Replace("44\t5", "44\t0"),
                header + a.Replace("100\t75", "9223372036854775807\t75")
            })
                Assert.Throws<InvalidDataException>(() => Save(invalid));
        }
        finally
        {
            File.Delete(evidence);
            File.Delete(measurements);
            File.Delete(csv);
            File.Delete(Path.Combine(directory.FullName, "operator-evidence.csv"));
            Directory.Delete(folder);
            directory.Delete();
        }
    }

    [Fact]
    public void OnlyCurrentContractsWithOneCpuReferenceAndConsistentPlacementsAreAccepted()
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal) { ["ai.onnx::Abs@13"] = "Abs" };
        string digest = InventoryReview.Digest(table);
        var cpu = new
        {
            Signature = table.Single().Key, Sample = 1, Phase = "Inference", Inputs = "Float32[4]", Steps = "Abs",
            Outputs = "Float32[4]", Processor = "Cpu", Provider = "CPUExecutionProvider", Device = 0,
            Status = "Reference", Sha256 = new string('A', 64)
        };
        var gpu = cpu with { Processor = "Gpu", Provider = "DmlExecutionProvider", Status = "Verified" };
        var directory = Directory.CreateTempSubdirectory("infinitegpu-reports-");
        string path = Path.Combine(directory.FullName, "Example.json");
        try
        {
            Read(digest, cpu, gpu);
            Read(digest, cpu, gpu with { Status = nameof(RegionOutcome.CompilationUnavailable), Sha256 = "" });
            Assert.Throws<InvalidDataException>(() => Read(new string('F', 64), cpu));
            Assert.Throws<InvalidDataException>(() => Read(digest, cpu, cpu));
            Assert.Throws<InvalidDataException>(() => Read(digest, gpu));
            Assert.Throws<InvalidDataException>(() => Read(digest, cpu with { Signature = "ai.onnx::abs@13" }));
            Assert.Throws<InvalidDataException>(() => Read(digest, cpu, gpu with { Outputs = "Int64[4]" }));
            Assert.Throws<InvalidDataException>(() => Read(digest, cpu, gpu with { Sha256 = "" }));
            Assert.Throws<InvalidDataException>(() => Read(digest, cpu, gpu with { Provider = "CPUExecutionProvider" }));
            Assert.Throws<InvalidDataException>(() => Read(digest, cpu, gpu with { Status = "Mismatch" }));
            Assert.Throws<InvalidDataException>(() => Read(digest, cpu, gpu with { Sample = 2 }));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }

        void Read(string revision, params object[] rows)
        {
            var json = JsonSerializer.Serialize(new { Revision = revision, Suite = "Example", Runtime = "1.24.4", ManagedRuntime = Environment.Version.ToString(), Rows = rows });
            File.WriteAllText(path, json);
            SignatureReport.Read(directory.FullName, table);
        }
    }
}
