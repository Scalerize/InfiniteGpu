using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class QuantizedLayerTests
{
    [Theory]
    [InlineData(OperationKind.GRU,RecurrentLayout.Stacked)]
    [InlineData(OperationKind.GRU,RecurrentLayout.Packed)]
    [InlineData(OperationKind.LSTM,RecurrentLayout.Stacked)]
    [InlineData(OperationKind.LSTM,RecurrentLayout.Packed)]
    public void CodecPreservesTiesToEvenAndProjectionsShareTheTwoWeightConversions(
        OperationKind kind,RecurrentLayout layout)
    {
        bool gru = kind == OperationKind.GRU;
        var probe = new RecurrentProbe(layout,RecurrentDirection.Forward,gru,true);
        var original = probe.Build(kind,3);
        var normal = new RecurrentProbe(layout,RecurrentDirection.Forward,gru).Build(kind,3);
        var (data,expected) = RecurrentProbe.Data(original,3,7);
        var request = original.Steps[0];
        var layer = Assert.IsType<RecurrentLayer>(request.Operation);
        int n = original.InputCount;
        int matrices = 2 * layer.Gates;
        Assert.Equal(normal.TensorBytes + matrices*(sizeof(float)+sizeof(ushort)),original.TensorBytes);
        var hidden = new RegionStep(layer.Select(RecurrentOutput.Hidden),request.Inputs);
        var program = new Region(original.Values.Take(n).ToArray(),[request,hidden],[n,n+1],2<<20);
        var payload = RegionEncoding.Encode(program,64,64,default);
        var decoded = RegionEncoding.Decode(payload,64,64,2<<20,default);
        Assert.Equal(payload,RegionEncoding.Encode(decoded,64,64,default));
        Assert.Equal(program.TensorBytes,decoded.TensorBytes);
        Assert.True(decoded.SharesRecurrent(1));
        Assert.Equal(layer,decoded.Steps[0].Operation);
        Assert.True(Assert.IsType<RecurrentLayer>(decoded.Steps[1].Operation).HalfWeights);
        Assert.NotEqual(normal.Steps[0].Operation,decoded.Steps[0].Operation);
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(decoded,default)).Graph;
        Assert.Equal(2,graph.Node.Count(node => node.OpType == "Cast" &&
            node.Attribute.Any(a => a.Name == "to" && a.I == (int)TensorProto.Types.DataType.Float16)));
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var result = cpu.Execute(decoded,data,default,default).Tensors;
        var reference = MemoryMarshal.Cast<byte,float>(expected);
        var actual = MemoryMarshal.Cast<byte,float>(result[0]);
        Assert.Equal(reference.Length,actual.Length);
        for (int i = 0; i < reference.Length; ++i) Assert.InRange(MathF.Abs(reference[i]-actual[i]),0,1e-6f);
        Assert.Equal(result[0][^result[1].Length..],result[1]);
        Assert.Throws<InvalidDataException>(() =>
            new Region(original.Values.Take(n).ToArray(),[request],[n],original.TensorBytes-1));
        int first = n-4;
        foreach (int i in new[]{first,first+1})
        {
            var weights = MemoryMarshal.Cast<byte,float>(data[i]);
            float saved = weights[0];
            weights[0] = 65505;
            Assert.Throws<InvalidDataException>(() => decoded.ValidateIndexedInputs(data,default));
            weights[0] = saved;
        }
    }

    [Fact]
    public void FiniteCheckMatchesScalarForShortFullAndPartialVectors()
    {
        var random = new Random(41);
        foreach (int count in new[]{1,3,4,7,8,15,16,17,31,32,63,64,65,257,4097})
        {
            var values = new float[count];
            for (int i = 0; i < count; ++i) values[i] = random.NextSingle() - .5f;
            foreach (int i in new[]{0,count/2,count-1})
            foreach (float x in new[]{-65504f,65504f,-0f,float.Epsilon,float.NaN,float.PositiveInfinity,
                float.NegativeInfinity,MathF.BitIncrement(65504f),MathF.BitDecrement(-65504f)})
            {
                float old = values[i];
                values[i] = x;
                var bytes = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
                if (values.All(v => float.IsFinite(v) && MathF.Abs(v) <= 65504f))
                    Region.CheckHalfWeights(bytes,default);
                else Assert.Throws<InvalidDataException>(() => Region.CheckHalfWeights(bytes,default));
                values[i] = old;
            }
        }
        Assert.Throws<OperationCanceledException>(() => Region.CheckHalfWeights([0,0,0,0],new(true)));
    }

    [Fact]
    public void LegacyTensorListsUnresolvedHandlesAndSaturationAreNotReinterpretations()
    {
        foreach (string name in new[]{"quantized_gru","quantized_lstm"})
        foreach (string mode in new[]{"data","input"})
        {
            var old = AtenOperations.Resolve(name,mode+"_legacy")!;
            Assert.True(AtenOperations.IsTensorListLayer(old));
            Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(old,[],new()));
            var schema = AtenOperations.Resolve(name,mode)!;
            var options = new AtenArguments(new AtenText("params","untrusted"),new AtenInteger("num_layers",1),
                new AtenFlag("has_biases",true),new AtenFlag("train",false),new AtenNumber("dropout",0),
                new AtenFlag("bidirectional",false));
            Assert.Throws<InvalidDataException>(() => options.Validate(schema));
        }
        Assert.Throws<ArgumentException>(() => new RecurrentLayer(OperationKind.LSTM,1,halfWeights:true));
        Assert.Throws<ArgumentException>(() => new RecurrentLayer(OperationKind.RNN,1,
            new(true,false,true,false,false),layout:RecurrentLayout.Stacked,halfWeights:true));
    }
}
