using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Installer.Domain;
using InfiniteGPU.Installer.Infrastructure;
using Microsoft.Win32;
using static InfiniteGPU.Installer.Infrastructure.MsiNative;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal static class RestrictedSessionChecks
{
    // A restricted handle can perform prerequisite searches and costing without installing a product.
    private const uint IgnoreMachineState = 1;
    private const uint NoInstallerUi = 2;

    internal static void Run(string fixture, string? previous = null)
    {
        string[] conditions;
        string upgrade;
        string[] features;
        string[] components;
        bool needsSystemRuntime;
        string? existing = null;
        if (previous != null)
        {
            using var prior = new MsiDatabase(previous);
            existing = prior.Rows("Property", "Property", "Value").Single(r => r[0] == "ProductCode")[1];
            if (!Guid.TryParse(existing, out _)) throw new InvalidDataException("Invalid previous product code.");
        }
        using (var database = new MsiDatabase(fixture))
        {
            conditions = database.Rows("LaunchCondition", "Condition").Select(row => row[0]).ToArray();
            needsSystemRuntime = database.Rows("AppSearch", "Property").Any(row => row[0] == "IG_MSVCP140");
            features = database.Rows("Feature", "Feature").Select(row => row[0]).ToArray();
            components = database.Rows("Component", "Component", "Condition").Select(row =>
                row[1].Length == 0 ? row[0] : throw new InvalidDataException("A component has a separate launch condition.")).ToArray();
            var owners = database.Rows("FeatureComponents", "Component_", "Feature_")
                .ToDictionary(row => row[0], row => row[1], StringComparer.Ordinal);
            if (features.Length == 0 || components.Length == 0 || owners.Count != components.Length ||
                components.Any(name => !owners.TryGetValue(name, out string? feature) || !features.Contains(feature)))
                throw new InvalidDataException("Each component must belong to exactly one selected feature.");
            upgrade = database.Rows("InstallExecuteSequence", "Action", "Condition")
                .Single(row => row[0] == "RemoveExistingProducts")[1];
        }

        uint apartment = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? 2u : 0u;
        const int installed = 5; // INSTALLSTATE_DEFAULT
        bool registered = existing != null && MsiQueryProductState(existing) == installed;
        Marshal.ThrowExceptionForHR(CoInitializeEx(0, apartment));
        uint previousUi = MsiSetInternalUI(NoInstallerUi, 0);
        try
        {
            Check(MsiOpenPackageEx(fixture, IgnoreMachineState, out uint id), "Opening restricted session");
            using var session = new MsiHandle(id);
            // MigrateFeatureStates needs the related-products search, even if the
            // ProductCode has already been read from the previous MSI.
            if (registered)
                Check(MsiDoAction(id, "FindRelatedProducts"), "Discovering the registered version");
            Check(MsiDoAction(id, "AppSearch"), "Searching installed runtimes");
            CheckRuntimes(id, needsSystemRuntime);
            if (registered)
            {
                if (!string.Equals(Get(id, "INFINITE_OLDER"), existing, StringComparison.OrdinalIgnoreCase) ||
                    Get(id, "INFINITE_NEWER").Length != 0 || Get(id, "IG_PREVIOUS_NAME") != Product.Name ||
                    Get(id, "IG_PREVIOUS_PUBLISHER") != Product.Manufacturer || MsiEvaluateCondition(id, upgrade) != 1)
                    throw new InvalidDataException("The upgrade did not recognize the registered previous product.");
                Check(MsiDoAction(id, "LaunchConditions"), "Checking registered upgrade requirements");
            }
            else CheckConditions(id, conditions, upgrade, needsSystemRuntime, existing);
            Check(MsiDoAction(id, "CostInitialize"), "Initializing file costing");
            Check(MsiDoAction(id, "FileCost"), "Calculating file sizes");
            Check(MsiDoAction(id, "CostFinalize"), "Resolving the installation folder");
            string expected = Path.Combine(Get(id, "ProgramFiles64Folder"), Product.Manufacturer, Product.Name);
            string actual = Path.TrimEndingDirectorySeparator(Get(id, Product.InstallFolder));
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The default installation folder changed.");
            // Observe the actual default selection after costing. A restricted
            // session has no execution transaction and can leave individual
            // component actions unknown, so verify their owners and conditions.
            if (registered)
                Check(MsiDoAction(id, "MigrateFeatureStates"), "Checking upgrade feature selection");
            else
                Check(MsiSetInstallLevel(id, 0), "Evaluating the default install level");
            CheckSelections(id, features);
        }
        finally
        {
            MsiSetInternalUI(previousUi, 0);
            CoUninitialize();
        }
        string path = previous == null ? "fresh installation" : registered ? "registered upgrade" : "simulated upgrade";
        Console.WriteLine($"Passed restricted MSI {path}, conditions, target folder, {features.Length} features and {components.Length} components.");
    }

    private static void CheckSelections(uint id, string[] features)
    {
        const int local = 3; // INSTALLSTATE_LOCAL
        foreach (string feature in features)
        {
            Check(MsiGetFeatureState(id, feature, out _, out int action), "Reading feature state");
            if (action != local) throw new InvalidDataException($"Feature {feature} would not be installed locally ({action}).");
        }
    }

    private static void CheckRuntimes(uint id, bool needsSystemRuntime)
    {
        string system = Get(id, "System64Folder");
        if (!Path.IsPathFullyQualified(system)) throw new InvalidDataException("Missing x64 system directory.");
        foreach (string name in new[] { "msvcp140", "msvcp140_1", "vcruntime140", "vcruntime140_1" })
        {
            string file = Path.Combine(system, name + ".dll");
            string expected = needsSystemRuntime && File.Exists(file) && new FileInfo(file).Length > 0 ? file : "";
            string found = Get(id, "IG_" + name.ToUpperInvariant());
            if (!string.Equals(found, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"AppSearch disagrees with the x64 system directory for {name}.");
        }
        foreach (var (hive, key) in new[] { (RegistryHive.LocalMachine, "IG_WEBVIEW_MACHINE"),
                     (RegistryHive.CurrentUser, "IG_WEBVIEW_USER") })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry32);
            using var runtime = root.OpenSubKey(@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}");
            if (Get(id, key) != (runtime?.GetValue("pv") as string ?? ""))
                throw new InvalidDataException($"AppSearch did not return the installed runtime for {key}.");
        }
    }

    private static void CheckConditions(uint id, string[] conditions, string upgrade, bool needsSystemRuntime,
        string? existing)
    {
        // Set only in-memory session properties to model other machines and registered products.
        foreach (string name in new[] { "IG_MSVCP140", "IG_MSVCP140_1", "IG_VCRUNTIME140", "IG_VCRUNTIME140_1" })
            Set(name, "found");
        Set("IG_WEBVIEW_USER", "");
        Set("IG_WEBVIEW_MACHINE", "0.0.0.0");
        Expect("absent WebView2", false);
        Set("IG_WEBVIEW_USER", "123.0.1.0");
        Expect("user WebView2", true);
        Set("IG_WEBVIEW_USER", "");
        Set("IG_WEBVIEW_MACHINE", "123.0.1.0");
        Expect("new installation", true);
        Check(MsiDoAction(id, "LaunchConditions"), "Checking installation requirements");
        Set("IG_VCRUNTIME140_1", "");
        Expect("missing system runtime", !needsSystemRuntime);
        Set("IG_VCRUNTIME140_1", "found");
        string older = existing ?? "{FBC993A1-35E2-4C5D-AE55-D508DB205CAE}";
        Set("INFINITE_OLDER", older);
        Expect("unidentified product", false);
        Set("IG_PREVIOUS_NAME", Product.Name);
        Set("IG_PREVIOUS_PUBLISHER", "Different vendor");
        Expect("different publisher", false);
        Set("IG_PREVIOUS_PUBLISHER", Product.Manufacturer);
        Set("IG_PREVIOUS_NAME", "Different product");
        Expect("different name", false);
        Set("IG_PREVIOUS_NAME", Product.Name);
        Set("INFINITE_OLDER", older + ";{D48225C3-A593-42EE-A438-A24E3E944967}");
        Expect("ambiguous upgrade", false);
        Set("INFINITE_OLDER", older);
        Set("DISABLEROLLBACK", "1");
        Expect("unsafe rollback", false);
        Set("DISABLEROLLBACK", "");
        if (Get(id, "RollbackDisabled").Length == 0) Expect("recognized upgrade", true, remove: true);
        Set("INFINITE_NEWER", older);
        Expect("downgrade", false);
        Set("Installed", "1");
        Set("IG_MSVCP140", "");
        Expect("uninstall without prerequisites", true);
        Set("Installed", "");
        Set("INFINITE_OLDER", "");
        Set("INFINITE_NEWER", "");
        Set("IG_MSVCP140", "found");
        if (existing != null)
        {
            Set("INFINITE_OLDER", existing);
            Expect("approved upgrade", true, remove: true);
            Check(MsiDoAction(id, "LaunchConditions"), "Checking upgrade requirements");
        }

        void Set(string name, string value) => Check(MsiSetProperty(id, name, value), $"Setting test property {name}");

        void Expect(string scenario, bool allowed, bool remove = false)
        {
            bool valid = conditions.All(Evaluate);
            if (valid != allowed || (valid && Evaluate(upgrade)) != remove)
                throw new InvalidDataException($"Unexpected MSI condition result for {scenario}.");
        }

        bool Evaluate(string condition) => MsiEvaluateCondition(id, condition) switch
        {
            0 => false, 1 => true, _ => throw new InvalidDataException("Invalid Windows Installer condition.")
        };
    }

    private static string Get(uint id, string property)
    {
        var value = new StringBuilder(1024);
        uint size = (uint)value.Capacity;
        Check(MsiGetProperty(id, property, value, ref size), $"Checking property {property}");
        return value.ToString();
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("msi.dll")]
    private static extern uint MsiSetInternalUI(uint level, nint owner);
    [DllImport("msi.dll")]
    private static extern uint MsiSetInstallLevel(uint id, int level);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiQueryProductState(string productCode);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenPackageEx(string path, uint flags, out uint id);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiDoAction(uint id, string action);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProperty(uint id, string property, StringBuilder value, ref uint size);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiSetProperty(uint id, string property, string value);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiEvaluateCondition(uint id, string condition);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetFeatureState(uint id, string feature, out int installed, out int action);

}
