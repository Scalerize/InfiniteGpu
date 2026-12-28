using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class LayerWrapperTests
{
    private static readonly FxTensor[] Inputs =
    [
        Tensor(3,2,2),Tensor(8,2),Tensor(8,2),Tensor(8),Tensor(8),Tensor(1,2,2),Tensor(1,2,2)
    ];

    private static FxTensor Tensor(params int[] sizes) =>
        new(FxElementType.Float32,sizes,new byte[sizes.Aggregate(4,(a,b) => a*b)]);

    private static FxRegion Layer(int mode = 2,bool backwards = false,int width = 2)
    {
        AtenArguments settings = new(new AtenInteger("mode",mode),new AtenFlag("bidirectional",false),
            new AtenFlag("reverse",backwards),new AtenIntegers("batch_sizes",[]),new AtenInteger("hidden_size",width),
            new AtenFlag("batch_first",false),new AtenInteger("num_layers",1),new AtenFlag("has_biases",true),
            new AtenFlag("train",true));
        var call = new FxAtenCall("mkldnn_rnn_layer","",[0,1,2,3,4,5,6],settings);
        return new(0,7,[.. Enumerable.Range(0,4).Select(p => new FxStep(FxOp.Aten,0,Call:call with { Output=p }))],[7,8,9]);
    }

    private static FxBinding Bind(FxRegion graph) => FxBinding.ForExecution(graph,Inputs,1<<20,false,default);

    [Fact]
    public void IFCOParametersAndStatesUseOneLayerAndNoOpaqueReserve()
    {
        var region = Bind(Layer()).Program;
        Assert.Equal(3,region.Steps.Length);
        for (int p = 0; p < 3; ++p)
        {
            var step = region.Steps[p];
            Assert.Equal(new[] {0,5,6,1,2,3,4},step.Inputs.ToArray());
            Assert.Equal((RecurrentOutput)p,Assert.IsType<RecurrentLayer>(step.Operation).Output);
            Assert.Equal("mkldnn_rnn_layer",step.Contract?.Schema?.Name);
            Assert.Equal(p > 0,region.SharesRecurrent(p));
        }
    }

    [Fact]
    public void BackendWorkspacesCannotEscapeOrFeedUnrelatedOperands()
    {
        var graph = Layer();
        Assert.Throws<NotSupportedException>(() => Bind(graph with { Outputs = [7,10] }));
        Assert.Throws<NotSupportedException>(() => Bind(graph with
        {
            Steps = [..graph.Steps,new(FxOp.Aten,10,Call:new("clone","",[10],new()))], Outputs = [7,11]
        }));
        Assert.Throws<NotSupportedException>(() => Bind(Layer(mode:3)));
        Assert.Throws<NotSupportedException>(() => Bind(Layer(backwards:true)));
        Assert.Throws<InvalidDataException>(() => Bind(Layer(width:3)));
    }
}
