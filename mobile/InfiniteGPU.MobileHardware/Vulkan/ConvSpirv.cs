using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Mobile.Diagnostics.Vulkan;

internal enum MatrixBias { None, Scalar, PerColumn, PerRow, PerElement }

/// <summary>Closed Vulkan 1.0 compute modules. Each invocation writes one FP32 output.</summary>
internal static class ConvSpirv
{
    internal const int InputCount = 9;
    internal const int KernelCount = 4;
    internal const int OutputOffset = InputCount + KernelCount;
    internal const int OutputCount = 4;
    internal const int WordCount = OutputOffset + OutputCount;

    // SPIR-V 1.0 core instructions. Generate only this known graph, never arbitrary user code.
    private enum Op : uint
    {
        MemoryModel = 14, EntryPoint = 15, ExecutionMode = 16, Capability = 17, TypeVoid = 19,
        TypeBool = 20, TypeInt = 21, TypeFloat = 22, TypeVector = 23, TypeArray = 28, TypeStruct = 30,
        TypePointer = 32, TypeFunction = 33, Constant = 43, Function = 54, FunctionEnd = 56,
        Variable = 59, Load = 61, Store = 62, AccessChain = 65, Decorate = 71, MemberDecorate = 72,
        CompositeExtract = 81, IAdd = 128, FAdd = 129, IMul = 132, FMul = 133,
        LogicalAnd = 167, Select = 169, ULessThan = 176, FOrdLessThan = 184,
        Phi = 245, LoopMerge = 246, SelectionMerge = 247, Label = 248, Branch = 249, BranchConditional = 250, Return = 253
    }

    private sealed class Section
    {
        internal readonly List<uint> Words = [];
        internal void Emit(Op op, params ReadOnlySpan<uint> operands)
        {
            Words.Add(((uint)(operands.Length + 1) << 16) | (uint)op);
            Words.AddRange(operands);
        }
    }

    internal static uint[] Build(Convolution op)
    {
        ArgumentNullException.ThrowIfNull(op);
        if (op.Axes.Length != 2 || op.Groups != 1 || op.HasBias || op.Padding != PaddingMode.Explicit ||
            op.Axes.Any(axis => axis != new WindowAxis(1, 1, 0, 0)))
            throw new NotSupportedException("Unsupported diagnostic convolution.");
        return Build(0, 0, 0);
    }

    internal static uint[] Matrix(int rows, int inner, int columns,
        MatrixBias bias = MatrixBias.None, bool relu = false)
    {
        if (rows is < 1 or > 512 || columns is < 1 or > 512 || inner is < 1 or > 512)
            throw new NotSupportedException("Unsupported Vulkan matrix dimensions.");
        return Build(rows, inner, columns, bias, relu);
    }

    internal static int BiasElements(MatrixBias bias, int rows, int columns) => bias switch
    {
        MatrixBias.None => 0,
        MatrixBias.Scalar => 1,
        MatrixBias.PerColumn => columns,
        MatrixBias.PerRow => rows,
        MatrixBias.PerElement => checked(rows * columns),
        _ => throw new NotSupportedException()
    };

    private static uint[] Build(int rows, int inner, int columns,
        MatrixBias bias = MatrixBias.None, bool relu = false)
    {
        bool matrix = rows != 0;
        uint group = matrix ? 8u : 1u;
        int biasStart = checked(rows * inner + inner * columns);
        int outputStart = checked(biasStart + BiasElements(bias, rows, columns));
        int length = matrix ? checked(outputStart + rows * columns) : WordCount;
        var head = new Section();
        var attributes = new Section();
        var types = new Section();
        var body = new Section();
        uint nextId = 1;
        uint Id() => nextId++;
        uint main = Id(), invocation = Id(), buffer = Id(), scalar = Id(), integer = Id(), vector = Id(),
            invocationPointer = Id(), array = Id(), block = Id(), blockPointer = Id(), elementPointer = Id(),
            noResult = Id(), function = Id();

        head.Emit(Op.Capability, 1); // Shader
        head.Emit(Op.MemoryModel, 0, 1); // Logical, GLSL450
        head.Emit(Op.EntryPoint, 5, main, 0x6E69616D, 0, invocation); // GLCompute, "main"
        head.Emit(Op.ExecutionMode, main, 17, group, group, 1); // LocalSize

        // Vulkan 1.0 uses Uniform + BufferBlock for a storage buffer. A single descriptor
        // contains left, right, optional bias and a disjoint output range.
        const uint input = 1, uniform = 2;
        attributes.Emit(Op.Decorate, invocation, 11, 28); // BuiltIn GlobalInvocationId
        attributes.Emit(Op.Decorate, array, 6, sizeof(float)); // ArrayStride
        attributes.Emit(Op.Decorate, block, 3); // BufferBlock
        attributes.Emit(Op.MemberDecorate, block, 0, 35, 0); // Offset
        attributes.Emit(Op.Decorate, buffer, 34, 0); // DescriptorSet
        attributes.Emit(Op.Decorate, buffer, 33, 0); // Binding
        types.Emit(Op.TypeVoid, noResult);
        types.Emit(Op.TypeFunction, function, noResult);
        types.Emit(Op.TypeFloat, scalar, 32);
        types.Emit(Op.TypeInt, integer, 32, 0);
        types.Emit(Op.TypeVector, vector, integer, 3);
        types.Emit(Op.TypePointer, invocationPointer, input, vector);
        var constants = new Dictionary<int, uint>();
        void Constant(int value)
        {
            if (!constants.ContainsKey(value))
                types.Emit(Op.Constant, integer, constants[value] = Id(), checked((uint)value));
        }
        uint boolean = 0, zero = 0;
        if (matrix)
        {
            types.Emit(Op.TypeBool, boolean = Id());
            types.Emit(Op.Constant, scalar, zero = Id(), 0);
            foreach (int value in new[] { 0, 1, rows, inner, columns, rows * inner, biasStart, outputStart, length })
                Constant(value);
        }
        else for (int i = 0; i <= WordCount; i++) Constant(i);
        types.Emit(Op.TypeArray, array, scalar, constants[length]);
        types.Emit(Op.TypeStruct, block, array);
        types.Emit(Op.TypePointer, blockPointer, uniform, block);
        types.Emit(Op.TypePointer, elementPointer, uniform, scalar);
        types.Emit(Op.Variable, invocationPointer, invocation, input);
        types.Emit(Op.Variable, blockPointer, buffer, uniform);

        uint Binary(Op instruction, uint left, uint right)
        {
            uint result = Id();
            bool fp32 = instruction is Op.FMul or Op.FAdd;
            if (fp32) attributes.Emit(Op.Decorate, result, 42); // NoContraction
            body.Emit(instruction, fp32 ? scalar : integer, result, left, right);
            return result;
        }

        uint Address(uint index)
        {
            uint pointer = Id();
            body.Emit(Op.AccessChain, elementPointer, pointer, buffer, constants[0], index);
            return pointer;
        }

        uint Load(uint index)
        {
            uint value = Id();
            body.Emit(Op.Load, scalar, value, Address(index));
            return value;
        }

        body.Emit(Op.Function, noResult, main, 0, function);
        uint entry = Id();
        body.Emit(Op.Label, entry);
        uint coords = Id(), x = Id(), y = Id();
        body.Emit(Op.Load, vector, coords, invocation);
        body.Emit(Op.CompositeExtract, integer, x, coords, 0);
        body.Emit(Op.CompositeExtract, integer, y, coords, 1);
        uint valueToStore, offset, outputBase, finish = 0;
        if (matrix)
        {
            // Partial 8×8 workgroups must not access the buffer at all outside [M, N].
            if (rows % 8 != 0 || columns % 8 != 0)
            {
                uint withinX = Id(), withinY = Id(), active = Id(), work = Id();
                finish = Id();
                body.Emit(Op.ULessThan, boolean, withinX, x, constants[columns]);
                body.Emit(Op.ULessThan, boolean, withinY, y, constants[rows]);
                body.Emit(Op.LogicalAnd, boolean, active, withinX, withinY);
                body.Emit(Op.SelectionMerge, finish, 0);
                body.Emit(Op.BranchConditional, active, work, finish);
                body.Emit(Op.Label, work);
                entry = work;
            }
            uint first = Binary(Op.IMul, y, constants[inner]);
            uint second = Binary(Op.IAdd, constants[rows * inner], x);
            offset = Binary(Op.IAdd, Binary(Op.IMul, y, constants[columns]), x);
            outputBase = constants[outputStart];
            uint header = Id(), iteration = Id(), advance = Id(), exit = Id();
            uint index = Id(), next = Id(), sum = Id(), add = Id(), less = Id();
            body.Emit(Op.Branch, header);
            body.Emit(Op.Label, header);
            body.Emit(Op.Phi, integer, index, constants[0], entry, next, advance);
            body.Emit(Op.Phi, scalar, sum, zero, entry, add, advance);
            body.Emit(Op.ULessThan, boolean, less, index, constants[inner]);
            body.Emit(Op.LoopMerge, exit, advance, 0);
            body.Emit(Op.BranchConditional, less, iteration, exit);
            body.Emit(Op.Label, iteration);
            uint left = Load(Binary(Op.IAdd, first, index));
            uint right = Load(Binary(Op.IAdd, second, Binary(Op.IMul, index, constants[columns])));
            uint product = Binary(Op.FMul, left, right);
            attributes.Emit(Op.Decorate, add, 42); // NoContraction
            body.Emit(Op.FAdd, scalar, add, sum, product);
            body.Emit(Op.Branch, advance);
            body.Emit(Op.Label, advance);
            body.Emit(Op.IAdd, integer, next, index, constants[1]);
            body.Emit(Op.Branch, header);
            body.Emit(Op.Label, exit);
            valueToStore = sum;
            if (bias != MatrixBias.None)
            {
                uint position = bias switch
                {
                    MatrixBias.Scalar => constants[0],
                    MatrixBias.PerColumn => x,
                    MatrixBias.PerRow => y,
                    MatrixBias.PerElement => offset,
                    _ => throw new NotSupportedException()
                };
                uint addend = Load(Binary(Op.IAdd, constants[biasStart], position));
                valueToStore = Binary(Op.FAdd, valueToStore, addend);
            }
            if (relu)
            {
                uint negative = Id(), rectified = Id();
                body.Emit(Op.FOrdLessThan, boolean, negative, valueToStore, zero);
                body.Emit(Op.Select, scalar, rectified, negative, zero, valueToStore);
                valueToStore = rectified;
            }
        }
        else
        {
            uint start = Binary(Op.IAdd, Binary(Op.IMul, y, constants[3]), x);
            uint sum = 0;
            for (int row = 0; row < 2; row++)
            for (int column = 0; column < 2; column++)
            {
                uint sample = Load(Binary(Op.IAdd, start, constants[row * 3 + column]));
                uint weight = Load(constants[InputCount + row * 2 + column]);
                uint product = Binary(Op.FMul, sample, weight);
                sum = sum == 0 ? product : Binary(Op.FAdd, sum, product);
            }
            offset = Binary(Op.IAdd, Binary(Op.IMul, y, constants[2]), x);
            outputBase = constants[OutputOffset];
            valueToStore = sum;
        }
        body.Emit(Op.Store, Address(Binary(Op.IAdd, outputBase, offset)), valueToStore);
        if (finish != 0)
        {
            body.Emit(Op.Branch, finish);
            body.Emit(Op.Label, finish);
        }
        body.Emit(Op.Return);
        body.Emit(Op.FunctionEnd);
        return [0x07230203, 0x00010000, 0, nextId, 0, .. head.Words, .. attributes.Words, .. types.Words, .. body.Words];
    }
}
