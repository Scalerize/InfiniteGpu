using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class OnnxSignatureReader
{
    private readonly Dictionary<string, long> _imageVersions = new(StringComparer.Ordinal);
    private HashSet<string>? _byteVectors;
    private List<NodeProto>? _decoders;
    private int _imageMetadata = OnnxEnvelope.MaxInputMetadataBytes;

    // Protobuf fields can arrive in any order. Keep only a proven top-level decoder's
    // short operands and format, and defer association until model imports and weights
    // are known. Do not copy initializers, arbitrary attribute bodies or a complete graph.
    private void ReadImageNode(long start, long end, string domain)
    {
        if (_imageMetadata < 0) return;
        try
        {
            if (_decoders?.Count >= OnnxEnvelope.MaxEndpoints || end - start > _imageMetadata)
            {
                _imageMetadata = -1;
                return;
            }
            _imageMetadata -= (int)(end - start);
            var node = new NodeProto { OpType = "ImageDecoder", Domain = domain };
            source.Position = start;
            while (NextMessage(end, out int field, out long next))
            {
                if (field is NodeProto.InputFieldNumber or NodeProto.OutputFieldNumber)
                {
                    var names = field == NodeProto.InputFieldNumber ? node.Input : node.Output;
                    if (names.Count > 0) { _imageMetadata = -1; return; }
                    names.Add(ReadName(next));
                }
                else if (field == NodeProto.AttributeFieldNumber)
                {
                    long count = next - source.Position;
                    if (count > 256 || node.Attribute.Count > 0) { _imageMetadata = -1; return; }
                    byte[] data = new byte[(int)count];
                    source.ReadExactly(data);
                    node.Attribute.Add(AttributeProto.Parser.ParseFrom(data));
                }
                Skip(next);
            }
            (_decoders ??= []).Add(node);
        }
        catch (InvalidProtocolBufferException)
        {
            _imageMetadata = -1;
        }
        finally { source.Position = end; }
    }

    private void DescribeImages()
    {
        if (_decoders == null || _byteVectors == null || _imageMetadata < 0 ||
            _inputs.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != _inputs.Count) return;
        _byteVectors.ExceptWith(_weights);
        var streams = ImageDecoderPlan.Inspect(_decoders, _imageVersions, _byteVectors, _inputs.Count, token);
        if (streams == null) return;
        for (int i = 0; i < _inputs.Count; i++) _inputs[i] = _inputs[i].DescribeImage(streams);
    }
}
