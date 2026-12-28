using System;
using System.Collections.Generic;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

/// <summary>
/// A graph output may be an unmodified graph input. ORT can return a view of that
/// buffer. Hold the input pins through the last output copy, not just the native Run.
/// </summary>
internal sealed class PinnedInferenceInputs : IDisposable
{
    internal long Bytes { get; private set; }
    internal string[] Names { get; }
    internal FixedBufferOnnxValue[] Values { get; }

    internal PinnedInferenceInputs(IReadOnlyList<NamedOnnxValue> inputs, InferenceLayout? layout = null)
    {
        layout ??= new InferenceLayout(inputs);
        Names = new string[inputs.Count];
        Values = new FixedBufferOnnxValue[inputs.Count];
        try
        {
            for (int i = 0; i < inputs.Count; ++i)
            {
                Names[i] = inputs[i].Name;
                Values[i] = layout.Pin(i, inputs[i], out long bytes);
                Bytes = checked(Bytes + bytes);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var value in Values) value?.Dispose();
    }
}
