using InfiniteGPU.Contracts.Models;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace InfiniteGPU.ClientBridge;

[Flags]
public enum MobileFeatures
{
    None = 0, FileSave = 1, TextDecoding = 2, ModelEditing = 4, HardwareMetrics = 8, Sharing = 16, Tools = 32
}

public enum BridgeDirection { Method, WebEvent, NativeEvent }

public enum BridgeAccess
{
    Common, Windows, Mobile, DesktopPython, Files, ModelEditing, TextDecoding, HardwareMetrics, Sharing, Tools
}

public readonly record struct BridgeMember(string Name, BridgeDirection Direction, BridgeAccess Access);

/// <summary>Capabilities are selected by native code, never by the received message.</summary>
public sealed class BridgeContract
{
    public const int Revision = 1;
    public const int MaxMessageBytes = 128 * 1024;
    public static ImmutableArray<BridgeMember> Members { get; } =
    [
        new("app:getVersion", BridgeDirection.Method, BridgeAccess.Common),
        new("auth:setToken", BridgeDirection.Method, BridgeAccess.Common),
        new("auth:getSession", BridgeDirection.Method, BridgeAccess.Mobile),
        new("tools:list", BridgeDirection.Method, BridgeAccess.Tools),
        new("tools:manage", BridgeDirection.Method, BridgeAccess.Tools),
        new("tools:search", BridgeDirection.Method, BridgeAccess.Tools),
        new("tools:run", BridgeDirection.Method, BridgeAccess.Tools),
        new("tools:cancel", BridgeDirection.Method, BridgeAccess.Tools),
        new("device:getIdentifier", BridgeDirection.Method, BridgeAccess.Common),
        new("hardware:getMetrics", BridgeDirection.Method, BridgeAccess.HardwareMetrics),
        new("provider:getSharing", BridgeDirection.Method, BridgeAccess.Sharing),
        new("provider:setSharing", BridgeDirection.Method, BridgeAccess.Sharing),
        new("runtime:getState", BridgeDirection.Method, BridgeAccess.Common),
        new("OpenStripeConnect", BridgeDirection.Method, BridgeAccess.Windows),
        new("runtime:parseOnnxModel", BridgeDirection.Method, BridgeAccess.ModelEditing),
        new("runtime:importOnnx", BridgeDirection.Method, BridgeAccess.ModelEditing),
        new("runtime:importMediaGraph", BridgeDirection.Method, BridgeAccess.ModelEditing),
        new("runtime:decodeText", BridgeDirection.Method, BridgeAccess.TextDecoding),
        new("runtime:prepareTraining", BridgeDirection.Method, BridgeAccess.Windows),
        new("runtime:prepareHubTraining", BridgeDirection.Method, BridgeAccess.Windows),
        new("runtime:prepareModuleTraining", BridgeDirection.Method, BridgeAccess.Windows),
        new("runtime:localModule", BridgeDirection.Method, BridgeAccess.Windows),
        new("runtime:preparePython", BridgeDirection.Method, BridgeAccess.DesktopPython),
        new("runtime:quotePython", BridgeDirection.Method, BridgeAccess.DesktopPython),
        new("runtime:startPython", BridgeDirection.Method, BridgeAccess.DesktopPython),
        new("runtime:cancelPython", BridgeDirection.Method, BridgeAccess.DesktopPython),
        new("runtime:pythonSessions", BridgeDirection.Method, BridgeAccess.DesktopPython),
        new("runtime:savePythonResults", BridgeDirection.Method, BridgeAccess.DesktopPython),
        new("files:save", BridgeDirection.Method, BridgeAccess.Files),
        new("files:cancel", BridgeDirection.Method, BridgeAccess.Files),
        new("updates:status", BridgeDirection.Method, BridgeAccess.Windows),
        new("updates:start", BridgeDirection.Method, BridgeAccess.Windows),
        new("updates:cancel", BridgeDirection.Method, BridgeAccess.Windows),
        new("updates:open", BridgeDirection.Method, BridgeAccess.Windows),
        new("frontend:ready", BridgeDirection.WebEvent, BridgeAccess.Common),
        new("frontend:requestRuntimeState", BridgeDirection.WebEvent, BridgeAccess.Common),
        new("runtime:cancelImport", BridgeDirection.WebEvent, BridgeAccess.Common),
        new("error:retry", BridgeDirection.WebEvent, BridgeAccess.Common),
        new("error:close", BridgeDirection.WebEvent, BridgeAccess.Common),
        new("app:changeTheme", BridgeDirection.WebEvent, BridgeAccess.Common),
        new("desktop:runtimeState", BridgeDirection.NativeEvent, BridgeAccess.Common),
        new("app:resume", BridgeDirection.NativeEvent, BridgeAccess.Mobile),
        new("files:progress", BridgeDirection.NativeEvent, BridgeAccess.Files),
        new("updates:progress", BridgeDirection.NativeEvent, BridgeAccess.Windows),
        new("runtime:pythonProgress", BridgeDirection.NativeEvent, BridgeAccess.DesktopPython)
    ];

    private static readonly FrozenDictionary<string, BridgeMember> MembersByName =
        Members.ToFrozenDictionary(entry => entry.Name, StringComparer.Ordinal);
    private readonly MobileFeatures _features;

    public int BridgeVersion => Revision;
    public string Version { get; }
    public DeviceOperatingSystem OperatingSystem { get; }
    public ClientDeviceKind DeviceKind => IsMobile ? ClientDeviceKind.Phone : ClientDeviceKind.Desktop;
    public bool NativeFileSave => !IsMobile || _features.HasFlag(MobileFeatures.FileSave);
    public bool NativeUpdates { get; }
    public bool BackgroundUpdates { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PythonDelegationVersion { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PythonGradients { get; }
    public ImmutableArray<string> BridgeMethods { get; }
    [JsonIgnore] public bool IsMobile => OperatingSystem != DeviceOperatingSystem.Windows;

    public static BridgeContract Windows(Version version, bool backgroundUpdates, bool pythonDelegation = false,
        bool pythonGradients = false) => new(DeviceOperatingSystem.Windows, version, MobileFeatures.None, backgroundUpdates,
            pythonDelegation, pythonGradients);

    public static BridgeContract Phone(DeviceOperatingSystem platform, Version version, MobileFeatures features = MobileFeatures.None)
    {
        if (platform is not (DeviceOperatingSystem.Android or DeviceOperatingSystem.Ios)) throw new ArgumentOutOfRangeException(nameof(platform));
        if ((features & ~(MobileFeatures.FileSave | MobileFeatures.TextDecoding | MobileFeatures.ModelEditing |
            MobileFeatures.HardwareMetrics | MobileFeatures.Sharing | MobileFeatures.Tools)) != 0)
            throw new ArgumentOutOfRangeException(nameof(features));
        return new(platform, version, features, false, false, false);
    }

    private BridgeContract(DeviceOperatingSystem platform, Version version, MobileFeatures features, bool backgroundUpdates,
        bool pythonDelegation, bool pythonGradients)
    {
        if (version.Major > 99999 || version.Minor > 99999 || version.Build > 99999 || version.Revision > 99999)
            throw new ArgumentOutOfRangeException(nameof(version));
        Version = version.ToString();
        OperatingSystem = platform;
        _features = features;
        NativeUpdates = !IsMobile;
        BackgroundUpdates = NativeUpdates && backgroundUpdates;
        PythonDelegationVersion = !IsMobile && pythonDelegation ? 2 : null;
        PythonGradients = PythonDelegationVersion != null && pythonGradients;
        BridgeMethods = [.. Members.Where(m => m.Direction == BridgeDirection.Method && Allows(m.Name, m.Direction))
            .Select(m => m.Name)];
    }

    public bool Allows(string name, BridgeDirection direction)
    {
        if (!MembersByName.TryGetValue(name, out var item) || item.Direction != direction) return false;
        return item.Access switch
        {
            BridgeAccess.Common => true,
            BridgeAccess.Tools => !IsMobile || OperatingSystem == DeviceOperatingSystem.Android && _features.HasFlag(MobileFeatures.Tools),
            BridgeAccess.Windows => !IsMobile,
            BridgeAccess.Mobile => IsMobile,
            BridgeAccess.DesktopPython => PythonDelegationVersion == 2,
            BridgeAccess.Files => NativeFileSave,
            BridgeAccess.HardwareMetrics => !IsMobile || _features.HasFlag(MobileFeatures.HardwareMetrics),
            BridgeAccess.Sharing => !IsMobile || _features.HasFlag(MobileFeatures.Sharing),
            BridgeAccess.ModelEditing => !IsMobile || _features.HasFlag(MobileFeatures.ModelEditing),
            BridgeAccess.TextDecoding => !IsMobile || _features.HasFlag(MobileFeatures.TextDecoding),
            _ => false
        };
    }
}
