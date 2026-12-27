using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

// Display metadata only. The scheduler uses negotiated capabilities, never the form factor.
[JsonConverter(typeof(JsonStringEnumConverter<ClientDeviceKind>))]
public enum ClientDeviceKind
{
    [JsonStringEnumMemberName("desktop")] Desktop,
    [JsonStringEnumMemberName("phone")] Phone
}

[JsonConverter(typeof(JsonStringEnumConverter<DeviceOperatingSystem>))]
public enum DeviceOperatingSystem
{
    [JsonStringEnumMemberName("windows")] Windows,
    [JsonStringEnumMemberName("android")] Android,
    [JsonStringEnumMemberName("ios")] Ios
}
