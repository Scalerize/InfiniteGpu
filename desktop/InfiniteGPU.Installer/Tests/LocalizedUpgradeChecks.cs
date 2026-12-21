using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using InfiniteGPU.Installer.Domain;
using InfiniteGPU.Installer.Infrastructure;
using Microsoft.Win32;
using static InfiniteGPU.Installer.Infrastructure.MsiNative;

/// <summary>
/// Explicit opt-in only. Generates per-user MSI fixtures with unrelated random
/// identities, two private copies of WinUI DLLs and no shell or application integration.
/// This test never passes an existing package or a caller-supplied product code to MSI.
/// </summary>
internal static class LocalizedUpgradeChecks
{
    private const string Prefix = "InfiniteGPU-Localized-Test-";
    private const string LegacyLanguages = "1033,1028,2052,1066";
    private const int Installed = 5, Unknown = -1;
    private const int PerUserUnmanaged = 2;
    private const int CompressedWithoutElevation = 2 | 8;
    private static readonly (string Name, string Sha256)[] Binaries =
    [
        ("Microsoft.ui.xaml.dll", "2ED4180AF105EAAC4B64943F34E669C47608C8DEA6BB7317C561EB7EA7B86D9E"),
        ("Microsoft.UI.Xaml.Phone.dll", "A165E191A685D85AD436DB4B3AC01A7D57BBEF449BA3AF469B69C3F4BA766D48")
    ];

    private sealed record Fixture(string Code, string Version, string Path)
    {
        internal bool CheckWebView => System.Version.Parse(Version) >= new System.Version(1, 1, 2, 0);
    }
    private static string NewCode() => Guid.NewGuid().ToString("B").ToUpperInvariant();

    internal static void Run(string publication)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!Environment.Is64BitProcess || !Environment.UserInteractive || identity.IsSystem ||
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
            AlwaysElevated(Registry.LocalMachine) && AlwaysElevated(Registry.CurrentUser))
            throw new InvalidOperationException("Use an interactive, non-elevated Windows x64 test account.");

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local) || !Directory.Exists(local) || IsLink(local) ||
            new DriveInfo(Path.GetPathRoot(local)!).DriveType != DriveType.Fixed)
            throw new InvalidOperationException("LocalAppData must be a physical local folder.");

        string source = Path.GetFullPath(publication);
        RunUpgrade(source, local, fromLegacy: false);
        RunUpgrade(source, local, fromLegacy: true);
    }

    private static void RunUpgrade(string publication, string local, bool fromLegacy)
    {
        string run = Guid.NewGuid().ToString("N");
        string folder = Prefix + run;
        string root = Path.Combine(local, folder);
        string installation = Path.Combine(root, "Installed");
        string name = "InfiniteGPU Test Only - WinUI Languages " + run[..8];
        string upgrade = NewCode();
        string[] versions = fromLegacy ? ["1.0.16.0", "1.1.2.0"] : ["1.1.0.0", "1.1.1.0", "1.1.2.0"];
        var products = versions.Select(version =>
            new Fixture(NewCode(), version, Path.Combine(root, $"WinUI-Test-{version}.msi"))).ToArray();
        if (Path.Exists(root) || products.Any(p => MsiQueryProductState(p.Code) != Unknown))
            throw new InvalidOperationException("A generated test identity is already in use.");
        RequireNoRegistration(upgrade);

        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        Directory.CreateDirectory(root);
        try
        {
            Console.WriteLine($"Test-only per-user installation {folder}.");
            var files = CopyFiles(publication, root);
            var cabinet = new Cabinet(1, files);
            string compressed = CabinetFiles.Pack(cabinet, root);
            CabinetFiles.Verify(compressed, cabinet, root);
            for (int i = 0; i < products.Length; i++)
            {
                // 1.0.16 used the full language list but different component GUIDs.
                // Only our random test identities participate in either scenario.
                var payload = fromLegacy && i == 0
                    ? cabinet with { Files = files.Select(f => f with { ComponentCode = NewCode() }).ToArray() }
                    : cabinet;
                Build(root, folder, name, upgrade, products[i], i == 0 ? null : products[i - 1].Code,
                    payload, compressed, truncate: !fromLegacy && i < 2);
            }

            Install(0);
            CopySatelliteResources(Path.Combine(root, "Source"), installation);
            VerifyFiles(installation, files, "fresh " + versions[0]);
            Install(1);
            if (fromLegacy)
            {
                VerifyFiles(installation, files, "1.0.16 -> 1.1.2 with different component identities");
                return;
            }
            int missing = files.Count(f => !File.Exists(Path.Combine(installation, f.Path)));
            Console.WriteLine($"Legacy 1.1.0 -> 1.1.1, missing DLLs: {missing}/{files.Length}.");
            if (missing > 0) Repair(1);
            VerifyFiles(installation, files, "complete 1.1.1 before upgrade");
            Install(2);
            VerifyFiles(installation, files, "1.1.1 -> 1.1.2 with all 86 languages");

            // Check that a missing key path is recoverable from the test MSI.
            string ownFile = Path.Combine(installation, files[1].Path);
            if (IsLink(root) || IsLink(installation) || IsLink(ownFile)) throw new IOException("Unexpected link.");
            File.Delete(ownFile);
            Repair(2);
            VerifyFiles(installation, files, "1.1.2 standard repair");
            if (missing != files.Length)
                throw new InvalidDataException("This machine did not reproduce both legacy omissions.");
        }
        finally
        {
            try
            {
                UninstallAll(root, products, upgrade);
                bool clean = Binaries.All(f => !File.Exists(Path.Combine(installation, f.Name)));
                RemoveScratch(local, root, folder);
                if (!clean || Directory.Exists(root)) throw new IOException("Incomplete localized test cleanup.");
                Console.WriteLine("PASS all test products uninstalled, no related registrations or private files remain.");
            }
            finally { Console.CancelKeyPress -= handler; }
        }

        void Install(int index)
        {
            cancel.Token.ThrowIfCancellationRequested();
            var product = products[index];
            string log = Path.Combine(root, $"install-{index}.log");
            RunInstaller("/i", product.Path, log);
            VerifyRegistration(product, name);
            if (product.CheckWebView)
            {
                string trace = File.ReadAllText(log);
                if (!trace.Contains("AppSearch", StringComparison.Ordinal) ||
                    !trace.Contains("IG_WEBVIEW_", StringComparison.Ordinal))
                    throw new InvalidDataException("Windows Installer did not run the WebView2 search.");
                Console.WriteLine("PASS production AppSearch and WebView2 launch condition with an empty Signature table.");
            }
            if (index > 0 && MsiQueryProductState(products[index - 1].Code) != Unknown)
                throw new InvalidDataException("The previous test product was not removed.");
        }

        void Repair(int index)
        {
            cancel.Token.ThrowIfCancellationRequested();
            VerifyRegistration(products[index], name);
            RunInstaller("/fomus", products[index].Code, Path.Combine(root, $"repair-{index}.log"));
        }
    }

    private static bool AlwaysElevated(RegistryKey root)
    {
        using var policy = root.OpenSubKey(@"Software\Policies\Microsoft\Windows\Installer");
        return policy?.GetValue("AlwaysInstallElevated") is 1;
    }

    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    // Win32 discovers the full language set through the matching .mui resource
    // directories. The two DLLs alone report just one LANGID. Keep these inert
    // satellites outside the MSI so the fixture still has exactly two key paths.
    private static void CopySatelliteResources(string source, string destination)
    {
        if (IsLink(source) || IsLink(destination)) throw new IOException("Unexpected link.");
        int count = 0;
        foreach (var culture in new DirectoryInfo(source).EnumerateDirectories())
        {
            if (IsLink(culture.FullName)) throw new IOException("Unexpected resource link.");
            foreach (var (name, _) in Binaries)
            {
                string path = Path.Combine(culture.FullName, name + ".mui");
                if (!File.Exists(path)) continue;
                if (IsLink(path) || new FileInfo(path).Length > 128 * 1024 || ++count > 172)
                    throw new InvalidDataException("Unexpected WinUI satellite resources.");
                var target = Directory.CreateDirectory(Path.Combine(destination, culture.Name));
                if (IsLink(target.FullName)) throw new IOException("Unexpected resource link.");
                File.Copy(path, Path.Combine(target.FullName, name + ".mui"), overwrite: false);
            }
        }
        if (count != 172) throw new InvalidDataException("Missing WinUI .mui resource directories.");
    }

    private static Payload[] CopyFiles(string publication, string root)
    {
        if (IsLink(publication)) throw new InvalidDataException("Expected the physical publication folder.");
        string source = Directory.CreateDirectory(Path.Combine(root, "Source")).FullName;
        CopySatelliteResources(publication, source);
        var files = new Payload[Binaries.Length];
        for (int i = 0; i < Binaries.Length; i++)
        {
            var (name, hash) = Binaries[i];
            string original = Path.Combine(publication, name);
            string path = Path.Combine(source, name);
            if (IsLink(original)) throw new InvalidDataException("The fixture must be a physical WinUI DLL.");
            File.Copy(original, path, overwrite: false);
            if (Digest(path) != hash) throw new InvalidDataException($"Use a publication with the pinned WinUI version for {name}.");
            var metadata = PackageSource.ReadMetadata(path);
            var version = new StringBuilder(128);
            var languages = new StringBuilder(1024);
            uint v = (uint)version.Capacity, l = (uint)languages.Capacity;
            Check(MsiGetFileVersion(path, version, ref v, languages, ref l), "Reading native WinUI languages");
            if (metadata.Version != version.ToString() || metadata.Language != languages.ToString() ||
                languages.Length != 430 || metadata.Language.Split(',').Length != 86)
                throw new InvalidDataException($"Incomplete native language metadata for {name}. " +
                    $"Parsed version {metadata.Version} ({metadata.Language?.Length} characters), " +
                    $"Windows version {version} ({languages.Length} characters), LANGIDs {languages.ToString().Split(',').Length}.");
            files[i] = new Payload(path, name, $"LOC{i}.DLL|{name}", $"TestFile{i}", $"TestComponent{i}",
                NewCode(), "TestDestination", checked((int)new FileInfo(path).Length), i + 1,
                hash, metadata.Version, metadata.Language, null);
        }
        Console.WriteLine("PASS both WinUI DLLs preserve all 430 characters / 86 native languages.");
        return files;
    }

    private static string Digest(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void VerifyFiles(string directory, IEnumerable<Payload> files, string stage)
    {
        if (!Directory.Exists(directory) || IsLink(directory)) throw new InvalidDataException($"Missing folder at {stage}.");
        foreach (var file in files)
        {
            string target = Path.Combine(directory, file.Path);
            if (!File.Exists(target) || IsLink(target) || Digest(target) != file.Sha256)
                throw new InvalidDataException($"Missing or different {file.Path} at {stage}.");
            if (PackageSource.ReadMetadata(target).Language?.Length != 430)
                throw new InvalidDataException($"Missing installed languages for {file.Path} at {stage}.");
        }
        Console.WriteLine($"PASS both WinUI DLLs match SHA-256 after {stage}.");
    }

    private static Table[] WebViewSearch(Version version, Table launch)
    {
        var requirements = PackageTables.Requirements(version);
        var signatures = requirements.Single(t => t.Name == "Signature");
        var registry = requirements.Single(t => t.Name == "RegLocator");
        var search = requirements.Single(t => t.Name == "AppSearch");
        if (signatures.Rows.Count != 0 || requirements.Any(t => t.Name == "DrLocator"))
            throw new InvalidDataException("A bundled runtime requires an empty Signature table and no DrLocator.");

        // Keep only the two read-only WebView2 probes. The real application's
        // upgrade identity and uninstall registration are outside this fixture.
        registry.Rows.RemoveAll(r => r[0] is not ("WebViewMachine" or "WebViewUser"));
        search.Rows.RemoveAll(r => r[0] is not ("IG_WEBVIEW_MACHINE" or "IG_WEBVIEW_USER"));
        if (registry.Rows.Count != 2 || search.Rows.Count != 2)
            throw new InvalidDataException("Both machine and per-user WebView2 searches are required.");
        launch.Add(requirements.Single(t => t.Name == "LaunchCondition").Rows.Single(r =>
            r[0] is string condition && condition.StartsWith("Installed OR ", StringComparison.Ordinal) &&
            condition.Contains("IG_WEBVIEW_MACHINE", StringComparison.Ordinal) &&
            condition.Contains("IG_WEBVIEW_USER", StringComparison.Ordinal)));
        return [signatures, registry, search];
    }

    private static void Build(string root, string folder, string name, string upgrade, Fixture product,
        string? previous, Cabinet cabinet, string compressed, bool truncate)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "tables-" + product.Version)).FullName;
        var properties = new Table("Property", "Property", "Property:s72 Value:l0");
        properties.Add("ProductName", name);
        properties.Add("Manufacturer", "Local WinUI tests");
        properties.Add("ProductCode", product.Code);
        properties.Add("ProductLanguage", "1033");
        properties.Add("ProductVersion", product.Version);
        properties.Add("UpgradeCode", upgrade);
        properties.Add("SecureCustomProperties", "PREVIOUSTEST");
        var launch = new Table("LaunchCondition", "Condition", "Condition:s255 Description:l255");
        launch.Add("NOT ALLUSERS", "This test can only run in the current user's profile.");
        launch.Add("Installed OR (NOT RollbackDisabled AND NOT DISABLEROLLBACK)", "Rollback required.");
        string expected = previous == null ? "NOT PREVIOUSTEST" : $"PREVIOUSTEST = \"{previous}\"";
        launch.Add("Installed OR (" + expected + ")", "Unexpected test product.");
        var upgrades = new Table("Upgrade", "UpgradeCode,VersionMin,VersionMax,Language,Attributes",
            "UpgradeCode:s38 VersionMin:S20 VersionMax:S20 Language:S255 Attributes:i4 Remove:S255 ActionProperty:s72");
        upgrades.Add(upgrade, null, Version.Parse(product.Version).ToString(3), "1033", 1, null, "PREVIOUSTEST");
        var directory = new Table("Directory", "Directory", "Directory:s72 Directory_Parent:S72 DefaultDir:l255");
        directory.Add("TARGETDIR", null, "SourceDir");
        directory.Add("LocalAppDataFolder", "TARGETDIR", ".");
        directory.Add("TestRoot", "LocalAppDataFolder", "IGUTST~1|" + folder);
        directory.Add("TestDestination", "TestRoot", "INSTAL~1|Installed");

        var feature = new Table("Feature", "Feature",
            "Feature:s38 Feature_Parent:S38 Title:L64 Description:L255 Display:I2 Level:i2 Directory_:S72 Attributes:i2");
        feature.Add("TestFeature", null, "WinUI test DLLs", null, 2, 1, "TestDestination", 0);
        var links = new Table("FeatureComponents", "Feature_,Component_", "Feature_:s38 Component_:s72");
        var components = new Table("Component", "Component",
            "Component:s72 ComponentId:S38 Directory_:s72 Attributes:i2 Condition:S255 KeyPath:S72");
        var files = new Table("File", "File",
            "File:s72 Component_:s72 FileName:l255 FileSize:i4 Version:S72 Language:S20 Attributes:I2 Sequence:i4");
        foreach (var f in cabinet.Files)
        {
            links.Add("TestFeature", f.Component);
            components.Add(f.Component, f.ComponentCode, f.Directory, 256, null, f.Id);
            files.Add(f.Id, f.Component, f.Name, f.Size, f.Version, truncate ? LegacyLanguages : f.Language, 512, f.Sequence);
        }
        var media = new Table("Media", "DiskId",
            "DiskId:i2 LastSequence:i4 DiskPrompt:L64 Cabinet:S255 VolumeLabel:S32 Source:S72");
        media.Add(1, cabinet.Files.Count, null, "#" + cabinet.Name, null, null);

        // Mirror the production ordering of cost and removal. Only the exact prior test
        // ProductCode can be removed, and only inside the rollback transaction.
        var sequence = new Table("InstallExecuteSequence", "Action", "Action:s72 Condition:S255 Sequence:I2");
        string safe = previous == null ? "0" : "NOT Installed AND " + expected;
        sequence.Add("FindRelatedProducts", null, 25);
        Table[] searches = product.CheckWebView ? WebViewSearch(Version.Parse(product.Version), launch) : [];
        if (product.CheckWebView) sequence.Add("AppSearch", null, 50);
        sequence.Add("LaunchConditions", null, 100);
        sequence.Add("CostInitialize", null, 800);
        sequence.Add("FileCost", null, 900);
        sequence.Add("CostFinalize", null, 1000);
        sequence.Add("MigrateFeatureStates", safe, 1200);
        sequence.Add("InstallValidate", null, 1400);
        sequence.Add("InstallInitialize", null, 1500);
        sequence.Add("RemoveExistingProducts", safe, 1501);
        sequence.Add("ProcessComponents", null, 1600);
        sequence.Add("UnpublishFeatures", null, 1800);
        sequence.Add("RemoveFiles", null, 3500);
        sequence.Add("RemoveFolders", null, 3600);
        sequence.Add("CreateFolders", null, 3700);
        sequence.Add("InstallFiles", null, 4000);
        sequence.Add("RegisterUser", null, 6000);
        sequence.Add("RegisterProduct", null, 6100);
        sequence.Add("PublishFeatures", null, 6300);
        sequence.Add("PublishProduct", null, 6400);
        sequence.Add("InstallFinalize", null, 6600);
        Table[] tables = [properties, launch, upgrades, directory, feature, components, links, files, media, .. searches, sequence];
        using (var database = new MsiDatabase(product.Path, create: true))
        {
            database.Define(work, tables);
            database.WriteSummary(name, "Local WinUI tests");
            foreach (var table in tables) database.Insert(table.Name, table.Rows);
            database.Insert("_Streams", [[cabinet.Name, new BinarySource(compressed)]]);
            database.Commit();
        }
        // The shipping package is per-machine. Override its summary for this fixture
        // before any installer operation and verify the resulting least-privilege flag.
        Check(MsiOpenDatabase(product.Path, 1, out uint handle), "Opening test package summary");
        using (var db = new MsiHandle(handle))
        {
            Check(MsiGetSummaryInformation(db.Id, null, 1, out uint id), "Opening summary information");
            using (var summary = new MsiHandle(id))
            {
                Check(MsiSummaryInfoSetProperty(id, 15, 3, CompressedWithoutElevation, 0, null), "Setting per-user flag");
                Check(MsiSummaryInfoPersist(id), "Persisting least-privilege flag");
            }
            Check(MsiDatabaseCommit(db.Id), "Saving test package");
        }
        using var check = new MsiDatabase(product.Path);
        var rows = check.Rows("File", "File", "Language").ToDictionary(r => r[0], r => r[1]);
        if (check.Summary(15) != "10" || check.Rows("Property", "Property").Any(x => x[0] == "ALLUSERS") ||
            !check.Rows("_Tables", "Name").Select(x => x[0]).ToHashSet().SetEquals(tables.Select(t => t.Name)) ||
            (product.CheckWebView && check.Rows("Signature", "Signature").Any()) ||
            rows.Count != cabinet.Files.Count ||
            !cabinet.Files.All(f => rows[f.Id] == (truncate ? LegacyLanguages : f.Language)))
            throw new InvalidDataException("Unsafe or incomplete localized test package.");
    }

    private static void VerifyRegistration(Fixture product, string name)
    {
        if (MsiQueryProductState(product.Code) != Installed || Read("InstalledProductName") != name ||
            Read("VersionString") != product.Version)
            throw new InvalidDataException($"Missing per-user test registration for {product.Version}.");

        string Read(string property)
        {
            var value = new StringBuilder(128);
            uint length = (uint)value.Capacity;
            Check(MsiGetProductInfoEx(product.Code, null, PerUserUnmanaged, property, value, ref length),
                "Checking current-user test registration");
            return value.ToString();
        }
    }

    private static void RequireNoRegistration(string upgrade)
    {
        if (MsiEnumRelatedProducts(upgrade, 0, 0, new StringBuilder(39)) != 259)
            throw new InvalidDataException("A related test product remains registered.");
    }

    private static void RunInstaller(string verb, string target, string log)
    {
        // Only a test MSI path or our own newly generated GUID can reach this call.
        for (int attempt = 0; ; attempt++)
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(log)!,
                ArgumentList = { verb, target, "/qn", "/norestart", "/L*v", log }
            };
            using var process = Process.Start(start) ?? throw new IOException("Unable to start Windows Installer.");
            process.WaitForExit();
            if (process.ExitCode == 0) return;
            if (process.ExitCode == 1618 && attempt < 30)
            {
                Thread.Sleep(1000);
                continue;
            }
            throw new InvalidOperationException($"Windows Installer {verb} failed ({process.ExitCode}) in {Path.GetFileName(log)}.");
        }
    }

    private static void UninstallAll(string root, Fixture[] products, string upgrade)
    {
        List<Exception> errors = [];
        foreach (var product in products.Reverse())
        {
            if (MsiQueryProductState(product.Code) == Unknown) continue;
            try
            {
                RunInstaller("/x", product.Code, Path.Combine(root, $"remove-{product.Version}.log"));
                if (MsiQueryProductState(product.Code) != Unknown)
                    throw new InvalidOperationException("The test product is still installed.");
            }
            catch (Exception error) { errors.Add(error); }
        }
        if (errors.Count != 0) throw new AggregateException("Test package removal failed.", errors);
        RequireNoRegistration(upgrade);
    }

    private static void RemoveScratch(string parent, string root, string folder)
    {
        var dir = new DirectoryInfo(root);
        if (!folder.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(folder[Prefix.Length..], "N", out _) || dir.Parent?.FullName != parent ||
            dir.Name != folder || IsLink(root)) throw new IOException("Invalid test folder.");
        CheckChildren(dir);
        dir.Delete(recursive: true);

        static void CheckChildren(DirectoryInfo directory)
        {
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unexpected link.");
                if (item is DirectoryInfo child) CheckChildren(child);
            }
        }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiQueryProductState(string product);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiEnumRelatedProducts(string upgrade, uint reserved, uint index, StringBuilder product);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfoEx(string product, string? user, int context, string property,
        StringBuilder value, ref uint length);
}
