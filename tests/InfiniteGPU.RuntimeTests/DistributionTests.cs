using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class DistributionTests
{
    [Fact]
    public void AdaptiveDrawBudgetsIncludeRejectionAndLeavePaddingUnobservable()
    {
        const long half = 1L << 52;
        var counts = new float[3];
        long[] words = [half,half,half,half,half,half];
        int used = DrawReservation.CountEvents(SampleLaw.Poisson,[0,1,2],[],words,counts,default);
        Assert.Equal(5,used);
        Assert.Equal(new float[] {0,1,2},counts);
        Assert.Throws<InvalidDataException>(() =>
            DrawReservation.CountEvents(SampleLaw.Poisson,[2],[],[half],default,default));
        Assert.Equal(0, DrawReservation.CountEvents(SampleLaw.Binomial,[0,3,3],[.5f,0,1],[],counts,default));
        Assert.Equal(new float[] {0,0,3},counts);

        var op = new SampleTransform(SampleLaw.Poisson,SampleInputs.Like,ScalarType.Float32,0,0);
        var values = new TensorSpec(ScalarType.Float32, [3]);
        var trace = new TensorSpec(ScalarType.Int64,[DrawReservation.Words(op.Law,3)]);
        byte[] raw = new byte[trace.Bytes], result = new byte[values.Bytes];
        byte[] input = MemoryMarshal.AsBytes<float>(new float[] {0,1,2}.AsSpan()).ToArray();
        words.AsSpan(0,used).CopyTo(MemoryMarshal.Cast<byte,long>(raw));
        void Run() => ManagedArithmetic.Run(op,[values,trace],[input,raw],values,result,default);
        Run();
        Assert.Equal(new float[] {0,1,2},MemoryMarshal.Cast<byte,float>(result).ToArray());
        raw[^1] = 1;
        Assert.Throws<InvalidDataException>(Run);
    }

    [Fact]
    public void InvalidParametersAndExhaustedStreamsNeverProducePartialResults()
    {
        static void Validate(SampleLaw law, float[] values, float[] p) =>
            DrawReservation.Validate(law,values,p,values.Length,default);
        Assert.Throws<InvalidDataException>(() => Validate(SampleLaw.StandardGamma,[.124f],[]));
        Assert.Throws<InvalidDataException>(() => Validate(SampleLaw.Poisson,[4.01f],[]));
        Assert.Throws<InvalidDataException>(() => Validate(SampleLaw.Binomial,[3.5f],[.25f]));
        Assert.Throws<InvalidDataException>(() => Validate(SampleLaw.Binomial,[3],[float.NaN]));
        Assert.Throws<InvalidDataException>(() => Validate(SampleLaw.Multinomial,[0,0],[]));
        Assert.Throws<InvalidDataException>(() => DrawReservation.Words(SampleLaw.Dirichlet,257));
        int attempts = 0;
        var proposal = new double[3];
        Assert.Throws<InvalidDataException>(() => DrawReservation.ProposeGamma(1,true,proposal,isNormal =>
        {
            ++attempts;
            return isNormal ? -100 : .5;
        }));
        Assert.Equal(32,attempts);
        DrawReservation.ProposeGamma(1,false,proposal,isNormal => isNormal ? 0 : .5);
        Assert.Equal(new double[] {0,0,.5},proposal);
    }

    [Fact]
    public void PermutationRejectsDuplicateOrOutOfRangeDraws()
    {
        var op = new SampleTransform(SampleLaw.Permutation, SampleInputs.Fixed, ScalarType.Int64, 0, 0);
        var shape = new TensorSpec(ScalarType.Int32, [5]);
        var output = new TensorSpec(ScalarType.Int64, [5]);
        byte[] words = new byte[shape.Bytes], result = new byte[output.Bytes];
        void Run() => ManagedArithmetic.Run(op, [shape], [words], output, result, default);
        Run();
        Assert.Equal(new long[] {0,1,2,3,4}, MemoryMarshal.Cast<byte,long>(result).ToArray());
        for (int i = 0; i < 5; ++i)
        {
            MemoryMarshal.Cast<byte,int>(words)[i] = 5-i;
            Assert.Throws<InvalidDataException>(Run);
            MemoryMarshal.Cast<byte,int>(words)[i] = -1;
            Assert.Throws<InvalidDataException>(Run);
            MemoryMarshal.Cast<byte,int>(words)[i] = 0;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(16)]
    [InlineData(193)]
    [InlineData(65539)]
    public void ProbabilitiesFollowScalarComparisonAndRejectMalformedLanesAndTails(int n)
    {
        var shape = new TensorSpec(ScalarType.Float32, [n]);
        var integers = new TensorSpec(ScalarType.Int32, [n]);
        var probabilities = new byte[shape.Bytes];
        var bits = new byte[integers.Bytes];
        var output = new byte[shape.Bytes];
        var op = new SampleTransform(SampleLaw.Bernoulli, SampleInputs.Probabilities, shape.Type, 0, 0);
        void Project() => ManagedArithmetic.Run(op, [shape, integers], [probabilities, bits], shape, output, default);
        var p = MemoryMarshal.Cast<byte, float>(probabilities);
        var words = MemoryMarshal.Cast<byte, int>(bits);
        for (int i = 0; i < n; ++i)
        {
            words[i] = unchecked(i * 1817723) & (SampleTransform.Resolution - 1);
            p[i] = i % 3 == 0 ? words[i] / 16777216f : (i & 7) * .125f;
        }
        Project();
        for (int i = 0; i < n; ++i)
            Assert.Equal(words[i] / 16777216d < p[i] ? 1f : 0f, MemoryMarshal.Cast<byte, float>(output)[i]);
        foreach (int i in new[] { 0, n - 1 })
        {
            foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, -1, 1.01f })
            {
                p[i] = invalid;
                Assert.Throws<InvalidDataException>(Project);
            }
            p[i] = .5f;
            words[i] = SampleTransform.Resolution;
            Assert.Throws<InvalidDataException>(Project);
            words[i] = 0;
        }
    }

    [Fact]
    public void ScalarProbabilitiesAndTransformationsRetainAll53BitsAndChargeTheExtraInput()
    {
        var shape = new TensorSpec(ScalarType.Float32, [3]);
        var wide = new TensorSpec(ScalarType.Int64, [3]);
        var samples = new byte[wide.Bytes];
        var words = MemoryMarshal.Cast<byte, long>(samples);
        words[0] = (1L << 52) - 1;
        words[1] = 1L << 52;
        words[2] = SampleTransform.WideResolution - 1;
        var output = new byte[shape.Bytes];
        var op = new SampleTransform(SampleLaw.Bernoulli, SampleInputs.Like, shape.Type, .5f, 0);
        void Project() => ManagedArithmetic.Run(op, [shape,wide], [new byte[shape.Bytes],samples], shape, output, default);
        Project();
        Assert.Equal(new float[] { 1,0,0 }, MemoryMarshal.Cast<byte,float>(output).ToArray());
        var graph = new Region([shape,wide], [new(op,[0,1])], [2], 48);
        Assert.Equal(48, graph.TensorBytes);
        Assert.Throws<InvalidDataException>(() => new Region([shape,wide], [new(op,[0,1])], [2], 47));
        words[2] = SampleTransform.WideResolution;
        Assert.Throws<InvalidDataException>(Project);
        words[2] = -1;
        Assert.Throws<InvalidDataException>(Project);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [shape,new(ScalarType.Int32,[3])]));
    }

    [Fact]
    public void HighLimitAndPrivateScalarDefaultsAreBoundByTheOriginalSchema()
    {
        var like = new TensorSpec(ScalarType.Float32, [4]);
        var boundary = new TensorSpec(ScalarType.Int64, []);
        var narrow = new TensorSpec(ScalarType.Int32, [4]);
        var source = new TensorSpec[] { like,boundary,narrow };
        var function = AtenOperations.Resolve("randint_like", "Tensor")!;
        var op = AtenOperations.BindCall(function, source, new()).Operation;
        void Project(long high) => ManagedArithmetic.Run(op, source,
            [new byte[16], BitConverter.GetBytes(high), new byte[16]], like, new byte[16], default);
        foreach (long invalid in new long[] { long.MinValue, 0, 3, 1L << 25, long.MaxValue })
            Assert.Throws<InvalidDataException>(() => Project(invalid));
        Project(1);
        Project(1 << 24);
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(op, [like, new(ScalarType.Int64,[1]), narrow]));
        var step = new FxStep(FxOp.Aten, 0, Call: new("bernoulli","p",[0],new(new AtenNumber("p",.5))));
        var graph = new FxRegion(0, 2, [step], [2]);
        var input = new FxTensor(FxElementType.Float32, [4], new byte[16]);
        var words = new FxTensor(FxElementType.Int64, [4], new byte[32]);
        _ = FxBinding.ForExecution(graph, [input,words], 128, false, default);
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(graph,
            [input, new(FxElementType.Int32,[4], new byte[16])], 128, false, default));
    }
}
