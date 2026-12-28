using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using global::Onnx;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal static partial class OnnxCapture
{
    internal static void Check(ModelProto model, CaptureManifest manifest)
    {
        if (model.IrVersion != manifest.Graph.IrVersion ||
            !model.OpsetImport.Any(d => (d.Domain is "" or "ai.onnx") && d.Version == manifest.Graph.Opset) ||
            model.Graph.Input.Count != manifest.Inputs.Length || model.Graph.Output.Count != manifest.Outputs.Length)
            throw new InvalidDataException("The graph signature does not match the capture.");
        CheckPorts(model.Graph.Input, manifest.Inputs);
        CheckPorts(model.Graph.Output, manifest.Outputs);
    }

    private static void CheckPorts(IEnumerable<ValueInfoProto> actual, CapturePort[] ports)
    {
        var declarations = ports.ToDictionary(port => port.Name, StringComparer.Ordinal);
        foreach (var value in actual)
        {
            var tensor = value.Type?.TensorType;
            if (tensor?.Shape == null || !declarations.Remove(value.Name, out var port) ||
                (int)port.Describe().Element != tensor.ElemType || tensor.Shape.Dim.Count != port.Shape.Length)
                throw new InvalidDataException("Captured tensor type or rank mismatch.");
            for (int i = 0; i < port.Shape.Length; i++)
            {
                var dim = tensor.Shape.Dim[i];
                if (port.Shape[i].Size is { } size &&
                    (dim.ValueCase != Dimension.ValueOneofCase.DimValue || dim.DimValue != size) ||
                    port.Shape[i].Symbol is { } symbol && dim.DimParam != symbol)
                    throw new InvalidDataException("Captured tensor dimensions do not match.");
            }
        }
    }
}
