namespace InfiniteGPU.Compute.Operators;

/// <summary>Facts available from a tensor descriptor without copying or executing its payload.</summary>
public enum TensorProperty
{
    Rank, Dimensions, Dimension, Strides, Stride, ElementCount, FirstDimension, StorageOffset,
    IsContiguous, IsFloatingPoint, IsSigned, IsComplex, IsConjugated, SameShape,
    QuantizationScale, QuantizationZeroPoint, ChannelAxis, QuantizationScheme,
    SparseAxes, DenseAxes, CooSparseAxes, CooDenseAxes, StoredEntries, ElementSize,
    NonOverlappingAndDense, MatchesStrides,
    NegativeView, Coalesced, InternalOverlap, SameStorageView, SameStorageElements, ShallowCopy,
    Item, AsBoolean, AsInteger, AsFloat, ImplicitInteger, ImplicitFloat, ImplicitScalar, ImplicitComplex,
    ComplexParts, ComplexReal, ComplexImaginary, AllEqual, AllClose, LeftAligned, RaggedAxis,
    CheckCompressedIndices, CheckBlockColumns, CheckBlockRows, CheckCompressedMatrix,
    CheckCoordinates, CheckColumns, CheckRows, CheckLinearStatus,
    AssertAsync, AssertMetadata, AssertWithDependency, AssertScalarWithDependency,
    RangeWithDependency, SizeWithDependency,
    DeviceIndex, CudnnAcceptable, Distributed, Pinned, Leaf, Inference, ZeroTensor, OutputNumber, Version,
    IntegerList, QuantizationParameters, RetainsGradient, CachedMinimumShape, CachedMaximumShape,
    CompressedAllocation
}

public enum TensorOrder { RowMajor, ChannelsLast2D, ChannelsLast3D }
