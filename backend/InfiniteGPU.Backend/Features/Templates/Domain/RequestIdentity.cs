using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;

namespace InfiniteGPU.Backend.Features.Templates.Domain;

internal static class RequestIdentity
{
    internal static string Hash<T>(T value)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            Write(json, JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));
        }
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) Write(writer, item);
                writer.WriteEndArray();
                break;
            default: element.WriteTo(writer); break;
        }
    }

    internal static string Key(string user, Guid? keyId, string operation, Guid template, string? value)
    {
        if (value == null) value = Guid.NewGuid().ToString("N");
        if (value.Length is < 1 or > 128 || value.Any(c => char.IsControl(c)))
            throw new AdmissionException(422, "Invalid Idempotency-Key.");
        return Hash(new { user, keyId, operation, template, value });
    }
}
