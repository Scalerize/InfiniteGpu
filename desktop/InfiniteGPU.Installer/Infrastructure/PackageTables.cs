using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Installer.Infrastructure;

internal sealed class Table(string name, string keys, string columns)
{
    internal string Name { get; } = name;
    internal string[] Keys { get; } = keys.Split(',');
    internal string[] Columns { get; } = columns.Split(' ').Select(c => c.Split(':')[0]).ToArray();
    internal string[] Types { get; } = columns.Split(' ').Select(c => c.Split(':')[1]).ToArray();
    internal List<object?[]> Rows { get; } = [];

    internal void Add(params object?[] fields)
    {
        if (fields.Length != Columns.Length) throw new InvalidDataException($"Invalid column count in {Name}.");
        Rows.Add(fields);
    }
}

/// <summary>Portable IDT schema names and the standard actions of a per-machine major upgrade.</summary>
internal static class PackageTables
{
    // The historical UpgradeCode is a sample GUID. Never remove an ambiguous list of products
    // or a different application's registration just because the version and GUID also match.
    private const string PriorIdentity = "(NOT (INFINITE_OLDER >< \";\") AND IG_PREVIOUS_NAME = \"" +
        Product.Name + "\" AND IG_PREVIOUS_PUBLISHER = \"" + Product.Manufacturer + "\")";
    private const string SafeUpgrade = "NOT Installed AND INFINITE_OLDER AND " + PriorIdentity;

    internal static IReadOnlyList<Table> Create(Package package)
    {
        var property = new Table("Property", "Property", "Property:s72 Value:l0");
        property.Add("ALLUSERS", "1");
        property.Add("ARPNOMODIFY", "1");
        property.Add("ARPPRODUCTICON", Product.IconId);
        property.Add("LIMITUI", "1");
        // A client update must never reboot the user's PC. MSI reports a pending reboot to the caller.
        if (package.Version >= new Version(1, 1, 2, 0)) property.Add("REBOOT", "ReallySuppress");
        property.Add("Manufacturer", Product.Manufacturer);
        property.Add("ProductCode", package.ProductCode);
        property.Add("ProductLanguage", Product.Locale);
        property.Add("ProductName", Product.Name);
        property.Add("ProductVersion", package.Version.ToString(4));
        property.Add("UpgradeCode", Product.UpgradeCode);
        property.Add("SecureCustomProperties", "INFINITE_OLDER;INFINITE_NEWER");

        var upgrade = new Table("Upgrade", "UpgradeCode,VersionMin,VersionMax,Language,Attributes",
            "UpgradeCode:s38 VersionMin:S20 VersionMax:S20 Language:S255 Attributes:i4 Remove:S255 ActionProperty:s72");
        string version = package.Version.ToString(3);
        // The first row finds potential upgrades. The second only detects same/newer installations.
        upgrade.Add(Product.UpgradeCode, null, version, Product.Locale, 1, null, "INFINITE_OLDER");
        upgrade.Add(Product.UpgradeCode, version, null, Product.Locale, 2 | 256, null, "INFINITE_NEWER");

        var directory = new Table("Directory", "Directory", "Directory:s72 Directory_Parent:S72 DefaultDir:l255");
        directory.Add("TARGETDIR", null, "SourceDir");
        directory.Add("ProgramFiles64Folder", "TARGETDIR", "PFiles64");
        directory.Add("ManufacturerFolder", "ProgramFiles64Folder", "SCALER~1|Scalerize");
        directory.Add(Product.InstallFolder, "ManufacturerFolder", "INFGPU~1|InfiniteGpu");
        directory.Add("DesktopFolder", "TARGETDIR", ".");
        directory.Add("ProgramMenuFolder", "TARGETDIR", ".");
        foreach (var folder in package.Folders) directory.Add(folder.Id, folder.Parent, folder.Name);

        var feature = new Table("Feature", "Feature",
            "Feature:s38 Feature_Parent:S38 Title:L64 Description:L255 Display:I2 Level:i2 Directory_:S72 Attributes:i2");
        feature.Add(Product.Feature, null, "InfiniteGpu Desktop", null, 2, 1, Product.InstallFolder, 0);
        var links = new Table("FeatureComponents", "Feature_,Component_", "Feature_:s38 Component_:s72");
        var components = new Table("Component", "Component",
            "Component:s72 ComponentId:S38 Directory_:s72 Attributes:i2 Condition:S255 KeyPath:S72");
        var file = new Table("File", "File",
            "File:s72 Component_:s72 FileName:l255 FileSize:i4 Version:S72 Language:S20 Attributes:I2 Sequence:i4");
        var hashes = new Table("MsiFileHash", "File_",
            "File_:s72 Options:i2 HashPart1:i4 HashPart2:i4 HashPart3:i4 HashPart4:i4");
        // Windows Installer caps a feature at 1600 components. Keep the advertised
        // exe and protocol handler on the original feature, including on upgrade.
        const int featureLimit = 1600;
        const int followParent = 2, disallowAbsent = 16;
        int mainSlots = featureLimit - 2, grouped = 0;
        foreach (var payload in package.Files)
        {
            string owner = Product.Feature;
            if (payload.Id != "MainExe")
            {
                if (mainSlots > 0 && !payload.Path.StartsWith(@"Capture\", StringComparison.OrdinalIgnoreCase))
                    mainSlots--;
                else
                {
                    owner = "RuntimeFiles" + (grouped / featureLimit + 1);
                    if (grouped++ % featureLimit == 0)
                        feature.Add(owner, Product.Feature, null, null, 0, 1, Product.InstallFolder,
                            followParent | disallowAbsent);
                }
            }
            links.Add(owner, payload.Component);
            components.Add(payload.Component, payload.ComponentCode, payload.Directory, 256, null, payload.Id);
            file.Add(payload.Id, payload.Component, payload.Name, payload.Size, payload.Version, payload.Language,
                512, payload.Sequence);
            if (payload.Hash is { } hash) hashes.Add(payload.Id, 0, hash[0], hash[1], hash[2], hash[3]);
        }
        var media = new Table("Media", "DiskId",
            "DiskId:i2 LastSequence:i4 DiskPrompt:L64 Cabinet:S255 VolumeLabel:S32 Source:S72");
        foreach (var cab in package.Cabinets)
            media.Add(cab.Number, cab.Files[^1].Sequence, null, "#" + cab.Name, null, null);

        var icon = new Table("Icon", "Name", "Name:s72 Data:v0");
        icon.Add(Product.IconId, new BinarySource(package.Icon.Source));
        var shortcuts = new Table("Shortcut", "Shortcut", "Shortcut:s72 Directory_:s72 Name:l128 Component_:s72 " +
            "Target:s72 Arguments:S255 Description:L255 Hotkey:I2 Icon_:S72 IconIndex:I2 ShowCmd:I2 WkDir:S72 " +
            "DisplayResourceDLL:S255 DisplayResourceId:I2 DescriptionResourceDLL:S255 DescriptionResourceId:I2");
        // An advertised feature points at MainExeComponent's file key path for both common shell folders.
        Shortcut("DesktopShortcut", "DesktopFolder");
        Shortcut("StartMenuShortcut", "ProgramMenuFolder");

        links.Add(Product.Feature, "ProtocolHandler");
        components.Add("ProtocolHandler", Product.ProtocolCode, Product.InstallFolder, 256 | 4, null, "ProtocolUrl");
        var registry = new Table("Registry", "Registry",
            "Registry:s72 Root:i2 Key:l255 Name:L255 Value:L0 Component_:s72");
        registry.Add("ProtocolUrl", 0, "infinitegpu", "URL Protocol", null, "ProtocolHandler");
        registry.Add("ProtocolCommand", 0, @"infinitegpu\shell\open\command", null,
            "\"[#MainExe]\" \"%1\"", "ProtocolHandler");
        registry.Add("LaunchAtLogon", 2, @"Software\Microsoft\Windows\CurrentVersion\Run",
            Product.Name, "\"[#MainExe]\"", "MainExeComponent");
        return [property, directory, feature, components, links, file, hashes, media, icon, shortcuts,
            registry, upgrade, .. Requirements(package.Version), Actions()];

        void Shortcut(string id, string folder) =>
            shortcuts.Add(id, folder, "INFGPU~1|InfiniteGpu", "MainExeComponent", Product.Feature, null,
                "InfiniteGpu Desktop Application", null, Product.IconId, 0, 1, Product.InstallFolder,
                null, null, null, null);
    }

    internal static Table[] Requirements(Version version)
    {
        var launch = new Table("LaunchCondition", "Condition", "Condition:s255 Description:l255");
        launch.Add("Installed OR VersionNT64", "This application requires a 64-bit Windows installation.");
        launch.Add("Installed OR NOT INFINITE_NEWER", "The same or a newer version is already installed.");
        launch.Add("Installed OR NOT INFINITE_OLDER OR (NOT RollbackDisabled AND NOT DISABLEROLLBACK)",
            "Windows Installer rollback must be enabled for an upgrade.");

        var search = new Table("AppSearch", "Property,Signature_", "Property:s72 Signature_:s72");
        // AppSearch queries this table even for raw registry values. An absent row means a
        // registry lookup. An absent table aborts the installation with MSI error 2228.
        var signatures = new Table("Signature", "Signature", "Signature:s72 FileName:s255 MinVersion:S20 " +
            "MaxVersion:S20 MinSize:I4 MaxSize:I4 MinDate:I4 MaxDate:I4 Languages:S255");
        Table[] legacy = VisualCppRuntime.Required(version) ? [] : [SystemRuntime(search, launch, signatures)];

        // Type 2 returns the raw value from the 32-bit registry view. Windows redirects HKLM
        // to WOW6432Node. The per-user WebView2 Runtime is registered under HKCU.
        var registry = new Table("RegLocator", "Signature_", "Signature_:s72 Root:i2 Key:s255 Name:S255 Type:I2");
        const string edgeKey = @"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        registry.Add("WebViewMachine", 2, edgeKey, "pv", 2);
        registry.Add("WebViewUser", 1, edgeKey, "pv", 2);
        search.Add("IG_WEBVIEW_MACHINE", "WebViewMachine");
        search.Add("IG_WEBVIEW_USER", "WebViewUser");
        launch.Add("Installed OR (IG_WEBVIEW_MACHINE AND IG_WEBVIEW_MACHINE <> \"0.0.0.0\") " +
            "OR (IG_WEBVIEW_USER AND IG_WEBVIEW_USER <> \"0.0.0.0\")",
            "Install the Microsoft Edge WebView2 Evergreen Runtime from " +
            "https://developer.microsoft.com/microsoft-edge/webview2/#download-section and run this installer again.");

        // FindRelatedProducts supplies the candidate ProductCode before AppSearch. Read the
        // 64-bit machine registration Windows Installer wrote for this exact product.
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\[INFINITE_OLDER]";
        registry.Add("PreviousName", 2, uninstall, "DisplayName", 16 | 2);
        registry.Add("PreviousPublisher", 2, uninstall, "Publisher", 16 | 2);
        search.Add("IG_PREVIOUS_NAME", "PreviousName");
        search.Add("IG_PREVIOUS_PUBLISHER", "PreviousPublisher");
        launch.Add("Installed OR NOT INFINITE_OLDER OR " + PriorIdentity,
            "Setup could not identify a single older InfiniteGpu installation by Scalerize. " +
            "No product was removed. Check Installed apps or contact support for a manual upgrade.");
        return [signatures, .. legacy, registry, search, launch];
    }

    // Keep the 1.1.0 and 1.1.1 tables byte-for-byte compatible with their published releases.
    private static Table SystemRuntime(Table search, Table launch, Table signatures)
    {
        var folders = new Table("DrLocator", "Signature_,Parent,Path", "Signature_:s72 Parent:S72 Path:S255 Depth:I2");
        string[] runtime = ["msvcp140", "msvcp140_1", "vcruntime140", "vcruntime140_1"];
        foreach (string name in runtime)
        {
            string signature = "Find_" + name;
            signatures.Add(signature, name + ".dll", null, null, 1, null, null, null, null);
            folders.Add(signature, null, "[System64Folder]", 0);
            search.Add("IG_" + name.ToUpperInvariant(), signature);
        }
        string required = string.Join(" AND ", runtime.Select(name => "IG_" + name.ToUpperInvariant()));
        launch.Add($"Installed OR ({required})", "Install the Microsoft Visual C++ x64 Redistributable from " +
            "https://aka.ms/vc14/vc_redist.x64.exe and run this installer again.");
        return folders;
    }

    private static Table Actions()
    {
        var table = new Table("InstallExecuteSequence", "Action", "Action:s72 Condition:S255 Sequence:I2");
        Add("FindRelatedProducts", 25);
        Add("AppSearch", 50);
        Add("LaunchConditions", 100);
        Add("ValidateProductID", 700);
        Add("CostInitialize", 800);
        Add("FileCost", 900);
        Add("CostFinalize", 1000);
        table.Add("MigrateFeatureStates", SafeUpgrade, 1200);
        Add("InstallValidate", 1400);
        Add("InstallInitialize", 1500);
        // The prior installation must be removed inside the transaction, before the first script-generating action.
        table.Add("RemoveExistingProducts", SafeUpgrade, 1501);
        Add("ProcessComponents", 1600);
        Add("UnpublishFeatures", 1800);
        Add("RemoveRegistryValues", 2600);
        Add("RemoveShortcuts", 3200);
        Add("RemoveFiles", 3500);
        Add("RemoveFolders", 3600);
        Add("CreateFolders", 3700);
        Add("InstallFiles", 4000);
        Add("CreateShortcuts", 4500);
        Add("WriteRegistryValues", 5000);
        Add("RegisterUser", 6000);
        Add("RegisterProduct", 6100);
        Add("PublishFeatures", 6300);
        Add("PublishProduct", 6400);
        Add("InstallFinalize", 6600);
        return table;

        void Add(string action, int sequence) => table.Add(action, null, sequence);
    }
}
