using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>One uploaded tensor. Both format names are kept for older requesters.</summary>
public sealed record OutputReceipt(
    [property: JsonPropertyName("tensorName")] string TensorName,
    [property: JsonPropertyName("fileUrl")] string FileUrl,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("payloadType")] string PayloadType,
    [property: JsonPropertyName("fileFormat"), JsonPropertyOrder(1)] string FileFormat)
{
    [JsonPropertyName("format")]
    public string Format => FileFormat;
}

[JsonSerializable(typeof(OutputReceipt))]
internal sealed partial class TensorReceiptJson : JsonSerializerContext;

/// <summary>Wire format and serialized size of the file receipts in a stage completion.</summary>
public static class TensorFileResult
{
    // Reserve room in the 256 KiB completion envelope for metrics, lease and SignalR framing.
    public const int OutputBudget = 252 * 1024;
    private static readonly string EmptyUrl =
        ArtifactReference.Create(Guid.Empty, Guid.Empty, TaskUploadFileType.Output, "", "igt");
    private static readonly int FixedBytes = JsonSerializer.SerializeToUtf8Bytes(
        Create("", EmptyUrl, new string('0', 64), nameof(InferencePayloadType.Binary), "igt"),
        TensorReceiptJson.Default.OutputReceipt).Length + 1;

    public static OutputReceipt Create(string tensorName, string fileUrl, string sha256, string payloadType, string fileFormat) =>
        new(tensorName, fileUrl, sha256, payloadType, fileFormat);

    /// <summary>One descriptor including its separator. A negative result means
    /// that the canonical URL cannot carry this name.</summary>
    public static int ActivationBytes(string name)
    {
        if (!ArtifactReference.ValidName(name)) return -1;
        // The task and stage IDs and the digest have fixed lengths. The name
        // occurs twice, once in JSON and once escaped in the reference URL.
        int plain = name.Length, escaped = 0;
        foreach (char c in name)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') escaped++;
            else if (c is '/' or ':' or ' ') escaped += 3;
            else
            {
                plain = JsonEncodedText.Encode(name).EncodedUtf8Bytes.Length;
                escaped = Uri.EscapeDataString(name).Length;
                break;
            }
        }
        return EmptyUrl.Length + escaped > ArtifactReference.MaximumLength ? -1 : FixedBytes + plain + escaped;
    }

    public static bool FitsActivations(IEnumerable<string> names)
    {
        int remaining = OutputBudget;
        foreach (var name in names)
        {
            int length = ActivationBytes(name);
            if (length < 0 || length > remaining) return false;
            remaining -= length;
        }
        return true;
    }
}
