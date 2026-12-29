using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Installer.Application;
using InfiniteGPU.Installer.Domain;
using InfiniteGPU.Installer.Infrastructure;

if (args is ["--localized-upgrade", var publication])
{
    LocalizedUpgradeChecks.Run(publication);
    return;
}
if (args is ["--capture-layout", _, _] or ["--capture-layout", _, _, _])
{
    CaptureChecks.CheckInstallation(args[1], args[2], args.Length == 4 ? args[3] : null);
    return;
}
if (args is ["--release-image", _, _, _] or ["--release-image", _, _, _, _])
{
    await ReleaseImageChecks.Run(args[1], args[2], args[3], args.Length == 5 ? args[4] : null);
    return;
}
if (args is ["--release-sessions", _, _] or ["--release-sessions", _, _, _])
{
    string currentPath = Path.GetFullPath(args[2]);
    string? formerPath = args.Length == 4 ? Path.GetFullPath(args[3]) : null;
    var verifier = new InstallerService(new PackageSource(), new WindowsPackage());
    Console.WriteLine(verifier.Verify(Path.GetFullPath(args[1]), currentPath, formerPath));
    RestrictedSessionChecks.Run(currentPath);
    if (formerPath != null) RestrictedSessionChecks.Run(currentPath, formerPath);
    return;
}
if (args.Length > 1) throw new ArgumentException("Expected an optional path to the previous MSI.");
string? previous = args.Length == 0 ? null : Path.GetFullPath(args[0]);
using var temporary = new Workspace();
NoticeChecks.Run(temporary.Root);
const string multilingual = "1028,2052,1066,1091,1056,1058,1152,1092,1033";
if (PackageSource.FileLanguage(multilingual) != multilingual ||
    PackageSource.FileLanguage("1036") != "1036" || PackageSource.FileLanguage("") != "0")
    throw new InvalidDataException("A multilingual DLL has an invalid MSI language list.");
var reader = new PackageSource();
var windows = new WindowsPackage();
var service = new InstallerService(reader, windows);
string publish = Path.Combine(temporary.Root, "Publié 作品");
string release = Path.Combine(temporary.Root, "Versión nouvelle");
string app = Path.Combine(publish, Product.Executable);
const string fileName = "InfiniteGPU.Desktop-2.0.0.0-x64.msi";
string msi = Path.Combine(release, fileName);
Directory.CreateDirectory(Path.Combine(publish, "Assets"));
Directory.CreateDirectory(Path.Combine(publish, "東京 – aperçu"));
foreach (var folder in new[] { "Training", "Language", "ThirdPartyNotices" })
    Directory.CreateDirectory(Path.Combine(publish, folder));
string? archive = Environment.GetEnvironmentVariable("INFINITEGPU_VC_REDIST_VSIX");
await VisualCppPackage.StageAsync(publish, string.IsNullOrWhiteSpace(archive) ? null : archive);
File.Copy(Path.Combine(AppContext.BaseDirectory, "InfiniteGPU.Installer.Tests.exe"), app);
File.Copy(Path.Combine(AppContext.BaseDirectory, "logo-blue.ico"), Path.Combine(publish, Product.Icon));
File.WriteAllText(Path.Combine(publish, "Assets", "ErrorPage.html"), "<p>Example</p>");
File.WriteAllBytes(Path.Combine(publish, "empty"), []);
string unicode = Path.Combine(publish, "東京 – aperçu", "données 中文 № 1.txt");
File.WriteAllText(unicode, "Payload with spaces. こんにちは.");
File.WriteAllText(Path.Combine(publish, "opaque name & ü.dat"), "Other payload");
File.WriteAllBytes(Path.Combine(publish, "payload.bin"), RandomNumberGenerator.GetBytes(128 * 1024));
File.SetAttributes(unicode, FileAttributes.ReadOnly);
try { Console.WriteLine(service.Build(publish, release, previous)); }
finally { File.SetAttributes(unicode, FileAttributes.Normal); }
// The deployment script owns signature verification. Structural verification reads the MSI and manifest.
File.WriteAllBytes(Path.Combine(release, "release.json.sig"), new byte[64]);
Console.WriteLine(service.Verify(publish, msi, previous));
string manifest = Path.Combine(release, Product.Manifest);
var json = JsonDocument.Parse(File.ReadAllText(manifest)).RootElement;
if (json.EnumerateObject().Count() != 4 || json.GetProperty("version").GetString() != "2.0.0.0" ||
    json.GetProperty("fileName").GetString() != fileName ||
    json.GetProperty("size").GetInt64() != new FileInfo(msi).Length ||
    !string.Equals(json.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(msi))),
        StringComparison.OrdinalIgnoreCase))
    throw new InvalidDataException("Incorrect release manifest.");
using (var database = new MsiDatabase(msi))
{
    if (database.Rows("File", "Version", "Language").Any(r => r[0].Length > 0 && r[1].Length == 0))
        throw new InvalidDataException("A versioned executable has no language.");
    var actions = database.Rows("InstallExecuteSequence", "Action", "Sequence")
        .ToDictionary(r => r[0], r => int.Parse(r[1]));
    if (actions["FindRelatedProducts"] >= actions["AppSearch"] ||
        actions["InstallInitialize"] >= actions["RemoveExistingProducts"] ||
        actions["RemoveExistingProducts"] >= actions["ProcessComponents"] ||
        actions["AppSearch"] >= actions["LaunchConditions"] ||
        actions["LaunchConditions"] >= actions["InstallInitialize"] ||
        actions["InstallFiles"] >= actions["InstallFinalize"] ||
        database.Rows("_Tables", "Name").Any(r => r[0] == "CustomAction") ||
        !database.Rows("LaunchCondition", "Condition").Any(r => r[0].Contains("RollbackDisabled")))
        throw new InvalidDataException("Unsafe major-upgrade transaction.");
    if (database.Rows("Signature", "Signature").Any() || database.Rows("_Tables", "Name").Any(r => r[0] == "DrLocator"))
        throw new InvalidDataException("A bundled runtime must not require system-wide libraries.");
    var registry = database.Rows("RegLocator", "Signature_", "Root", "Key", "Name", "Type").ToArray();
    var webView = registry.Where(r => r[3] == "pv").ToArray();
    var search = database.Rows("AppSearch", "Property", "Signature_").ToDictionary(r => r[1], r => r[0]);
    var conditions = database.Rows("LaunchCondition", "Condition").Select(r => r[0]).ToArray();
    if (!webView.Select(r => r[1]).ToHashSet().SetEquals(["1", "2"]) || webView.Any(r =>
            !r[2].EndsWith(@"{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}", StringComparison.Ordinal)
            || r[4] != "2" || !search.ContainsKey(r[0])) ||
        search.Count != 4 ||
        search.Values.Any(name => !conditions.Any(condition => condition.Contains(name, StringComparison.Ordinal))) ||
        conditions.Any(c => !c.StartsWith("Installed OR ", StringComparison.Ordinal)))
        throw new InvalidDataException("Incomplete native dependency checks or blocked uninstall.");
    var identity = registry.Where(r => r[1] == "2" && r[4] == "18" &&
        r[2] == @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\[INFINITE_OLDER]")
        .ToDictionary(r => r[3], r => search[r[0]]);
    const string expected = "(NOT (INFINITE_OLDER >< \";\") AND IG_PREVIOUS_NAME = \"InfiniteGpu\" " +
        "AND IG_PREVIOUS_PUBLISHER = \"Scalerize\")";
    var checks = database.Rows("InstallExecuteSequence", "Action", "Condition").ToDictionary(r => r[0], r => r[1]);
    if (identity.GetValueOrDefault("DisplayName") != "IG_PREVIOUS_NAME" ||
        identity.GetValueOrDefault("Publisher") != "IG_PREVIOUS_PUBLISHER" ||
        !conditions.Contains("Installed OR NOT INFINITE_OLDER OR " + expected) ||
        checks["RemoveExistingProducts"] != "NOT Installed AND INFINITE_OLDER AND " + expected ||
        checks["MigrateFeatureStates"] != checks["RemoveExistingProducts"])
        throw new InvalidDataException("An ambiguous related product could be removed during an upgrade.");
    var upgrade = database.Rows("Upgrade", "VersionMin", "VersionMax", "Attributes", "ActionProperty")
        .ToDictionary(r => r[3]);
    if (upgrade["INFINITE_OLDER"][1] != "2.0.0" || upgrade["INFINITE_OLDER"][2] != "1" ||
        upgrade["INFINITE_NEWER"][0] != "2.0.0" || upgrade["INFINITE_NEWER"][2] != "258")
        throw new InvalidDataException("Invalid upgrade and downgrade boundaries.");
    var startup = database.Rows("Registry", "Root", "Key", "Name", "Value", "Component_")
        .Single(r => r[1] == @"Software\Microsoft\Windows\CurrentVersion\Run");
    if (startup[0] != "2" || startup[2] != Product.Name || startup[3] != "\"[#MainExe]\" --tray" ||
        startup[4] != "MainExeComponent" || actions["RemoveRegistryValues"] >= actions["RemoveFiles"] ||
        actions["WriteRegistryValues"] <= actions["InstallFiles"])
        throw new InvalidDataException("Invalid machine-wide launch at Windows logon.");
    var entry = database.Rows("Registry", "Key", "Value").Single(r => r[0] == @"infinitegpu\shell\open\command");
    if (entry[1] != "\"[#MainExe]\" \"%1\"" ||
        database.Rows("Shortcut", "Component_", "Target").Count(r =>
            r[0] == "MainExeComponent" && r[1] == "ProductFeature") != 2)
        throw new InvalidDataException("Invalid integration with the Windows shell.");
}
RestrictedSessionChecks.Run(msi);
var plan = reader.Read(publish);
CaptureChecks.CheckInventory(plan.Files[0]);
var split = plan with { Cabinets = PackageSource.Split(plan.Files, limit: 8192) };
if (split.Cabinets.Count < 2) throw new InvalidDataException("The split cabinet fixture is ineffective.");
string multiple = Path.Combine(temporary.Root, "multi.msi");
windows.Build(split, multiple);
windows.Verify(split, multiple, previous);

// Model a self-contained publication with many assemblies, localized resources and repeated leaf names.
string many = Directory.CreateDirectory(Path.Combine(publish, "many-files")).FullName;
for (int group = 0; group < 32; group++)
{
    string folder = Directory.CreateDirectory(Path.Combine(many, $"Resources {group:D2}")).FullName;
    for (int file = 0; file < 65; file++)
        File.WriteAllText(Path.Combine(folder, $"assembly.{file:D3}.resources"), $"{group}/{file}");
}
string largeMsi = Path.Combine(temporary.Root, "many.msi");
var largePlan = reader.Read(publish);
if (largePlan.Files.Count != plan.Files.Count + 32 * 65 || largePlan.Cabinets.Count != 2)
    throw new InvalidDataException("A publication or cabinet omitted files.");
var tables = PackageTables.Create(largePlan);
var features = tables.Single(t => t.Name == "Feature").Rows;
var memberships = tables.Single(t => t.Name == "FeatureComponents").Rows;
if (features.Count != 2 ||
    features.Skip(1).Any(f => !Equals(f[1], Product.Feature) || !Equals(f[4], 0) || !Equals(f[7], 18)) ||
    memberships.GroupBy(f => f[0]).Any(group => group.Count() > 1600) ||
    memberships.Select(f => f[1]).Distinct().Count() != largePlan.Files.Count + 1 ||
    memberships.Any(f => f[1] is "MainExeComponent" or "ProtocolHandler" && !Equals(f[0], Product.Feature)))
    throw new InvalidDataException("Invalid feature membership for a large MSI.");
windows.Build(largePlan, largeMsi);
windows.Verify(largePlan, largeMsi, previous);
RestrictedSessionChecks.Run(largeMsi);
Directory.Move(many, Path.Combine(temporary.Root, "saved-files"));
Console.WriteLine($"Verified {largePlan.Files.Count} files in two embedded cabinets.");

ExpectFailure(() => service.Build(publish, release, previous));
ExpectFailure(() => service.Build(publish, Path.Combine(publish, "output"), previous));
ExpectFailure(() => service.Verify(publish, msi, msi));
string rejected = Path.Combine(temporary.Root, "rejected");
ExpectFailure(() => service.Build(publish, rejected, msi));
if (Directory.Exists(rejected)) throw new IOException("An invalid build left a release behind.");
Product.ValidateVersion(new Version(2, 0, 0, 0));
ExpectFailure(() => Product.ValidateVersion(new Version(1, 99, 99, 0)));
ExpectFailure(() => Product.ValidateVersion(new Version(2, 0, 0, 1), new Version(2, 0, 0, 0)));
ExpectFailure(() => Product.ValidateVersion(new Version(2, 0, 0, 0), new Version(2, 0, 1, 0)));
ExpectFailure(() => Product.ValidateVersion(new Version(256, 1, 0, 0)));
foreach (string name in new[] { "local.PFX", ".env", ".env.local", "secrets.json", "export.bacpac" })
{
    string fixture = Path.Combine(publish, "Assets", name);
    File.WriteAllText(fixture, "synthetic fixture");
    ExpectFailure(() => reader.Read(publish));
    File.Delete(fixture);
}
string renamed = Path.Combine(publish, "RenamedDesktop.exe");
File.Move(app, renamed);
ExpectFailure(() => reader.Read(publish));
File.Move(renamed, app);
string metadata = File.ReadAllText(manifest);
File.WriteAllText(manifest, metadata.Replace("{", "{\"version\":\"2.0.0.0\",", StringComparison.Ordinal));
ExpectFailure(() => service.Verify(publish, msi, previous));
File.WriteAllText(manifest, metadata);
string data = File.ReadAllText(unicode);
File.WriteAllText(unicode, data.Replace("Payload", "PAYLOAD", StringComparison.Ordinal));
ExpectFailure(() => service.Verify(publish, msi, previous));
File.WriteAllText(unicode, data);
File.AppendAllText(msi, "unexpected trailing data");
ExpectFailure(() => service.Verify(publish, msi, previous));
Console.WriteLine("Passed native MSI structure, rollback ordering, cabinet extraction, Unicode, path and integrity checks.");

static void ExpectFailure(Action action)
{
    try { action(); }
    catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or JsonException) { return; }
    throw new InvalidOperationException("The invalid fixture was accepted.");
}
