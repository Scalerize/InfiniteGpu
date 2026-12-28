using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public static partial class CollectionMath
{
    /// <summary>Project a bounded dictionary into a single row. Keys never pass through floating point.</summary>
    public static CollectionValue Vectorize(FeatureProjection plan, CollectionValue map)
    {
        if (map.Kind != CollectionKind.Map || plan.Layout == FeatureLayout.LabeledRows) throw Unsupported();
        var entries = map.Entries;
        foreach (var (key, value) in entries)
        {
            if (key.TensorOrdinal.HasValue || value.TensorOrdinal.HasValue || key.Type != plan.KeyType ||
                (plan.InputType == ScalarType.Float32
                    ? value.Type != ScalarType.Float64 || (double)(float)value.Numeric.Real != value.Numeric.Real
                    : value.Type != plan.InputType)) throw Unsupported();
        }

        int width = plan.Layout == FeatureLayout.OrderedKeys ? entries.Length : plan.Columns;
        var row = new ModelElement[width];
        if (plan.Layout == FeatureLayout.OrderedKeys)
        {
            var sorted = entries.Sort(static (a, b) => a.Key.Numeric.Integer.CompareTo(b.Key.Numeric.Integer));
            for (int i = 0; i < width; i++) row[i] = ColumnValue(sorted[i].Value, plan.OutputType);
            return new CollectionValue(ImmutableCollectionsMarshal.AsImmutableArray(row));
        }

        var pad = plan.OutputType switch
        {
            ScalarType.String => new ModelElement(plan.Layout == FeatureLayout.Indexed ? "0.f" : ""),
            ScalarType.Int64 => new ModelElement(new ScalarValue(0L)),
            _ => new ModelElement(new ScalarValue(0d))
        };
        if (plan.Layout == FeatureLayout.Indexed)
        {
            Array.Fill(row, pad);
            foreach (var (key, value) in entries)
            {
                long index = key.Numeric.Integer;
                if (index < 0) throw Unsupported();
                if (index < width) row[index] = ColumnValue(value, plan.OutputType);
            }
        }
        else
        {
            var values = new Dictionary<ModelElement, ModelElement>(entries.Length);
            foreach (var entry in entries) values.Add(entry.Key, entry.Value);
            for (int i = 0; i < width; i++) row[i] = values.GetValueOrDefault(plan.Keys[i], pad);
        }
        return new CollectionValue(ImmutableCollectionsMarshal.AsImmutableArray(row));
    }

    public static ImmutableArray<CollectionValue> LabelRows(FeatureProjection plan, ReadOnlySpan<float> values,
        ReadOnlySpan<long> shape)
    {
        if (plan.Layout != FeatureLayout.LabeledRows || shape.Length is < 1 or > 2 ||
            shape[^1] != plan.Columns || values.Length > CollectionValue.Limit) throw Unsupported();
        long rows = shape.Length == 1 ? 1 : shape[0];
        if (rows is < 0 or > CollectionValue.Limit || rows * plan.Columns != values.Length) throw Unsupported();

        var result = ImmutableArray.CreateBuilder<CollectionValue>((int)rows);
        for (int offset = 0; offset < values.Length; offset += plan.Columns)
        {
            var entries = ImmutableArray.CreateBuilder<ModelEntry>(plan.Columns);
            for (int i = 0; i < plan.Columns; i++)
                entries.Add(new(plan.Keys[i], new ModelElement(new ScalarValue((double)values[offset + i]))));
            result.Add(new(CollectionKind.Map, entries.MoveToImmutable()));
        }
        return result.MoveToImmutable();
    }

    private static ModelElement ColumnValue(ModelElement value, ScalarType target)
    {
        var format = CultureInfo.InvariantCulture;
        if (value.Text is { } text)
        {
            if (target == ScalarType.String) return value;
            if (target == ScalarType.Float32 &&
                float.TryParse(text, NumberStyles.Float, format, out float real) && float.IsFinite(real))
                return new(new ScalarValue((double)real));
            if (target == ScalarType.Int64 && long.TryParse(text, NumberStyles.Integer, format, out long index))
                return new(new ScalarValue(index));
            throw Unsupported();
        }
        double number = value.Numeric.Real;
        return target switch
        {
            ScalarType.Float32 => value,
            ScalarType.Int64 when number is >= long.MinValue and < 9223372036854775808d =>
                new(new ScalarValue((long)number)),
            ScalarType.String => new(number.ToString("F6", format)),
            _ => throw Unsupported()
        };
    }
}
