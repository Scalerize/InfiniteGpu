using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static class ProcessorBinding
{
    internal static bool Matches(InputProcessor kind, CheckpointSnapshot snapshot, CaptureManifest manifest,
        string className, string sha256) =>
        snapshot is { Library: "transformers", Processor: { } source } && source.Kind == kind &&
        manifest is { Mode: "inference", Source.Kind: "transformers", Capture: { Pipeline: null, Processor: { } proof } } &&
        proof.Sha256 == source.Sha256 && sha256 == proof.Sha256 && className == proof.ClassName &&
        className is { Length: > 0 and <= 128 } && char.IsAsciiLetter(className[0]) &&
        className.All(c => c == '_' || char.IsAsciiLetterOrDigit(c)) &&
        manifest.Dimensions.TryGetValue("batch", out var batch) && batch.Min <= 1 && batch.Max >= 1;

    internal static TokenDecoder? Decoder(CheckpointSnapshot snapshot, CaptureManifest manifest)
    {
        if (manifest.Capture?.Generation is not { } settings) return null;
        if (snapshot.Processor == null || manifest.Capture.Processor == null ||
            (snapshot.Processor.Kind == InputProcessor.Text) != (settings.EncoderInput == null))
            throw new InvalidDataException("The selected processor does not match the decoder.");
        var decoder = new TokenDecoder(settings.TokenizerClass ?? manifest.Capture.Processor.ClassName,
            snapshot.Processor.VocabularySha256(), Convert.ToHexStringLower(SHA256.HashData(snapshot.Configuration)),
            settings.VocabSize, settings.MaxNewTokens);
        return decoder.IsValid() ? decoder : throw new InvalidDataException("Invalid decoder.");
    }
}
