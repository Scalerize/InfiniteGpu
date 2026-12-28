using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal static partial class AndroidPackage
{
    internal static async Task VerifyAsync(string apk, string reference, string tools, string java, string report, bool diagnostic)
    {
        apk = Path.GetFullPath(apk);
        string Tool(string name) => Path.Combine(tools, OperatingSystem.IsWindows() ? name + ".exe" : name);
        var signer = await SignerAsync(apk, tools, java);
        await RunAsync(Tool("zipalign"), "-c", "-P", "16", "4", apk);
        var badging = await RunAsync(Tool("aapt2"), "dump", "badging", apk);
        const string identity = @"package: name='(com\.scalerize\.infinitegpu(?:\.(?:isolated|diagnostics))?)' versionCode='(\d+)' versionName='([\d.]+)'";
        var package = Regex.Match(badging, identity);
        Require(package.Success && badging.Contains("native-code: 'arm64-v8a'", StringComparison.Ordinal), "Unexpected package or ABI.");
        bool online = badging.Contains("uses-permission: name='android.permission.INTERNET'", StringComparison.Ordinal);
        Require(online || package.Groups[1].Value != "com.scalerize.infinitegpu.isolated",
            "The isolated test client must use the connected Android profile.");
        string[] permissions = [];
        using var archive = ZipFile.OpenRead(apk);
        VerifyContents(archive);
        const string prefix = "assets/wwwroot/";
        var packed = archive.Entries.Where(entry => entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(entry => entry.FullName[prefix.Length..], StringComparer.Ordinal);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string? previousVersionCode = null;
        Require(diagnostic == (package.Groups[1].Value == "com.scalerize.infinitegpu.diagnostics"), "Wrong verification mode.");
        var manifest = await RunAsync(Tool("aapt2"), "dump", "xmltree", apk, "--file", "AndroidManifest.xml");
        var tree = ParseManifestTree(manifest);
        RequireReleaseManifest(tree);
        if (diagnostic)
        {
            var previous = Regex.Match(await RunAsync(Tool("aapt2"), "dump", "badging", reference), identity);
            Require(previous.Success && previous.Groups[1].Value == package.Groups[1].Value &&
                long.Parse(previous.Groups[2].Value) < long.Parse(package.Groups[2].Value), "Invalid diagnostic upgrade.");
            previousVersionCode = previous.Groups[2].Value;
            Require(signer == await SignerAsync(reference, tools, java), "Diagnostic signing identity changed.");
            Require(!online && packed.Count == 0, "Hardware diagnostics must not ship web assets or network access.");
            var optional = Regex.Match(manifest, @"E: uses-native-library[^\r\n]*(?:\r?\n\s+A:[^\r\n]*)+");
            Require(optional.Success && optional.Value.Contains("libenn_public_api_cpp.so", StringComparison.Ordinal)
                && Regex.IsMatch(optional.Value, @"android:required[^\r\n]*=(?:false|\(type 0x12\)0x0)"),
                "Missing optional Samsung runtime declaration.");
        }
        else VerifyBundle(reference, packed, files);

        var native = NativeInventory(archive, "");
        Require(native.ContainsKey("libig_region_kernel.so") == (online && !diagnostic),
            "The isolated kernel must be present only in the two online client profiles.");
        var notices = NoticeInventory(archive, "");
        var directLibrarySha256 = VerifyDirect(archive, "", notices, online);
        if (!diagnostic)
        {
            RequireLiteRt(native, notices);
            if (online) permissions = RequireSharingManifest(tree, package.Groups[1].Value);
            else Require(!manifest.Contains(SharingService, StringComparison.Ordinal) &&
                !manifest.Contains(IsolatedKernel, StringComparison.Ordinal) &&
                !manifest.Contains(KernelService, StringComparison.Ordinal) &&
                !manifest.Contains("android.permission.FOREGROUND_SERVICE", StringComparison.Ordinal),
                "The offline preview cannot offer background sharing.");
            RequireNativeExtraction(tree);
            var optional = Regex.Matches(manifest, @"E: uses-native-library[^\r\n]*(?:\r?\n\s+A:[^\r\n]*)+");
            foreach (var name in OptionalDrivers)
                Require(optional.Any(entry => entry.Value.Contains("\"" + name + "\"", StringComparison.Ordinal)
                    && Regex.IsMatch(entry.Value, @"android:required[^\r\n]*=(?:false|\(type 0x12\)0x0)")),
                    "Missing optional runtime declaration: " + name);
            Require(!manifest.Contains("libenn_public_api_cpp.so", StringComparison.Ordinal),
                "Samsung diagnostic runtime leaked into the client.");
        }
        using var packageBytes = File.OpenRead(apk);
        var proof = new
        {
            package = package.Groups[1].Value, versionCode = package.Groups[2].Value, version = package.Groups[3].Value,
            apkSha256 = Hash(packageBytes), bytes = packageBytes.Length, internetPermission = online, permissions,
            previousVersionCode, signatureV3 = true, signerCertificateSha256 = signer, zipAlignedKiB = 16,
            minimumLoadAlignmentByLibrary = native, webFileCount = files.Count,
            webSha256 = files, noticesSha256 = notices, directLibrarySha256
        };
        var json = JsonSerializer.Serialize(proof, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(report, json + Environment.NewLine);
        Console.WriteLine($"PASS {proof.package} {proof.version}, {files.Count} web files, {native.Count} ARM64 libraries, signature v3 and 16 KiB alignment.");
    }

    internal static async Task VerifyPlayBundleAsync(string bundle, string web, string bundleTool, string javaHome,
        string expectedCertificate, string report, bool development)
    {
        string Tool(string name) => Path.Combine(javaHome, "bin", OperatingSystem.IsWindows() ? name + ".exe" : name);
        Require(Regex.IsMatch(expectedCertificate, @"\A[\da-fA-F]{64}\z"), "Expected a public signing certificate SHA-256.");
        string file = Path.GetFullPath(bundle);
        bundleTool = Path.GetFullPath(bundleTool);
        string argument = "--bundle=" + file;
        using var source = File.OpenRead(file);
        using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        VerifyContents(archive);
        await RunAsync(Tool("java"), "-jar", bundleTool, "validate", argument);
        string xml = await RunAsync(Tool("java"), "-jar", bundleTool, "dump", "manifest", "--module=base", argument);
        var manifest = XElement.Parse(xml);
        RequireReleaseManifest(manifest);
        XNamespace android = "http://schemas.android.com/apk/res/android";
        const string product = "com.scalerize.infinitegpu";
        Require((string?)manifest.Attribute("package") == product, "The AAB must use the product ID.");
        var version = (string?)manifest.Attribute(android + "versionName");
        long code = (long?)manifest.Attribute(android + "versionCode") ?? 0;
        var sdk = manifest.Element("uses-sdk");
        var application = manifest.Element("application");
        Require(code is > 0 and <= 2100000000 && Version.TryParse(version, out _), "Invalid Android version.");
        Require((int?)sdk?.Attribute(android + "targetSdkVersion") >= 36, "Check the Google Play target API level.");
        Require(application != null && (bool?)application.Attribute(android + "debuggable") != true &&
            (bool?)application.Attribute(android + "usesCleartextTraffic") == false &&
            (bool?)application.Attribute(android + "allowBackup") == false, "Unexpected application profile.");
        var permissions = RequireSharingManifest(manifest, product);

        string signature = await RunAsync(Tool("jarsigner"), "-J-Duser.language=en", "-J-Duser.country=US", "-verify", file);
        Require(signature.Contains("jar verified.", StringComparison.OrdinalIgnoreCase) &&
            !signature.Contains("unsigned entries", StringComparison.OrdinalIgnoreCase), "Incomplete AAB signature.");
        var certs = await RunAsync(Tool("keytool"), "-printcert", "-rfc", "-jarfile", file);
        using var leaf = X509Certificate2.CreateFromPem(certs);
        Require(expectedCertificate.Equals(leaf.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase),
            "Unexpected certificate.");
        if (!development)
            Require(!leaf.Subject.Contains("Android Debug", StringComparison.OrdinalIgnoreCase),
                "A development certificate cannot authorize a Play upload.");
        Require(archive.Entries.Count(e => Regex.IsMatch(e.FullName, @"\AMETA-INF/[^/]+\.(?:RSA|EC|DSA)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) == 1, "Expected a single signing identity.");

        const string prefix = "base/assets/wwwroot/";
        var resources = archive.Entries.Where(e => e.FullName.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(e => e.FullName[prefix.Length..], StringComparer.Ordinal);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        VerifyBundle(web, resources, files);
        var native = NativeInventory(archive, "base/");
        Require(native.ContainsKey("libig_region_kernel.so"), "Missing isolated kernel for Android 17.");
        var notices = NoticeInventory(archive, "base/");
        var directLibrarySha256 = VerifyDirect(archive, "base/", notices, online: true);
        RequireLiteRt(native, notices);
        RequireDrivers(application!);
        string config = await RunAsync(Tool("java"), "-jar", bundleTool, "dump", "config", argument);
        RequireNativeExtraction(manifest);
        RequireBundleExtraction(config);
        bool requests16K = config.Contains("PAGE_ALIGNMENT_16K", StringComparison.Ordinal);
        source.Position = 0;
        var proof = new
        {
            package = product, version, versionCode = code, aabSha256 = Hash(source), bytes = source.Length, permissions,
            uploadCertificateVerified = !development, developmentCertificateVerified = development,
            requests16K, extractNativeLibs = true, uncompressNativeLibraries = false, minimumLoadAlignmentByLibrary = native,
            noticesSha256 = notices, webSha256 = files, directLibrarySha256
        };
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(proof, new JsonSerializerOptions { WriteIndented = true })
            + Environment.NewLine);
        Console.WriteLine($"PASS {product}, {files.Count} web files, {native.Count} ARM64 libraries, {notices.Count} license files and {(development ? "development" : "upload")} signature.");
        Console.WriteLine(requests16K ? "16 KiB ZIP alignment requested. Verify generated APKs." :
            "No explicit 16 KiB request. Inspect compression and generated APK alignment before distribution.");
    }

    private const string SharingService = "com.scalerize.infinitegpu.SharingService";
    private const string KernelService = "com.scalerize.infinitegpu.KernelService";
    private const string IsolatedKernel = "com.scalerize.infinitegpu.IsolatedKernel";
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";

    internal static void RequireReleaseManifest(XElement manifest)
    {
        Require(!manifest.Descendants("provider").Any(p =>
            ((string?)p.Attribute(Android + "name"))?.StartsWith("ai.onnxruntime.", StringComparison.Ordinal) == true ||
            ((string?)p.Attribute(Android + "authorities"))?.EndsWith(".onnxruntime_telemetry_initializer",
                StringComparison.Ordinal) == true), "Unexpected ONNX Runtime Java initialization provider.");
        Require(!manifest.Elements("instrumentation").Any(),
            "The shipped package must not include an Android test runner.");
        // The shipping profiles rely on Android's trust store. The disposable emulator host uses
        // an app-local CA behind this attribute, whose value may be just a compiled resource ID.
        Require(manifest.Elements("application").ToArray() is [var app] &&
            app.Attribute(Android + "networkSecurityConfig") == null,
            "The application must use Android's default certificate trust.");
    }

    // aapt2 prints the compiled APK as an indented tree. Normalize it so that the APK and the
    // bundletool XML are subject to precisely the same service and permission checks.
    internal static XElement ParseManifestTree(string tree)
    {
        var root = new XElement("root");
        var elements = new Stack<(int Indent, XElement Node)>();
        elements.Push((-1, root));
        using var lines = new StringReader(tree);
        while (lines.ReadLine() is { } line)
        {
            string item = line.TrimStart();
            if (item.StartsWith("E: ", StringComparison.Ordinal))
            {
                int indent = line.Length - item.Length;
                while (elements.Peek().Indent >= indent) elements.Pop();
                var child = new XElement(item[3..].Split(' ', 2)[0]);
                elements.Peek().Node.Add(child);
                elements.Push((indent, child));
            }
            else if (item.StartsWith("A: ", StringComparison.Ordinal))
            {
                var attribute = Regex.Match(item,
                    @"^A: (?:http://schemas.android.com/apk/res/)?android:([A-Za-z0-9_]+)(?:\(0x[0-9a-fA-F]+\))?=(.*)$");
                if (!attribute.Success) continue;
                string value = attribute.Groups[2].Value.Split(" (Raw: ", 2)[0].Trim('"');
                elements.Peek().Node.Add(new XAttribute(Android + attribute.Groups[1].Value, value));
            }
        }
        return root.Elements("manifest").Single();
    }

    internal static string[] RequireSharingManifest(XElement manifest, string package)
    {
        const string subtype = "android.app.PROPERTY_SPECIAL_USE_FGS_SUBTYPE";
        const string keepAlive = "crc64396a3fe5f8138e3f.KeepAliveService";
        string receiver = package + ".DYNAMIC_RECEIVER_NOT_EXPORTED_PERMISSION";
        string[] required = ["android.permission.INTERNET", "android.permission.ACCESS_NETWORK_STATE",
            "android.permission.ACCESS_LOCAL_NETWORK",
            "android.permission.FOREGROUND_SERVICE", "android.permission.FOREGROUND_SERVICE_SPECIAL_USE",
            "android.permission.POST_NOTIFICATIONS", "android.permission.WAKE_LOCK"];
        var requests = manifest.Elements()
            .Where(element => element.Name.LocalName.StartsWith("uses-permission", StringComparison.Ordinal)).ToArray();
        var permissions = requests.Select(element => (string?)element.Attribute(Android + "name") ?? "")
            .Order(StringComparer.Ordinal).ToArray();
        Require(requests.All(element => element.Name == "uses-permission" &&
            element.Attribute(Android + "maxSdkVersion") == null) &&
            permissions.Distinct(StringComparer.Ordinal).Count() == permissions.Length &&
            permissions.Where(name => name != receiver).SequenceEqual(required.Order(StringComparer.Ordinal)),
            "Unexpected Android permissions for phone sharing.");
        var app = manifest.Elements("application").Single();
        var services = app.Elements("service").ToArray();
        string? Attr(XElement service, string name) => (string?)service.Attribute(Android + name);
        Require(services.Length is 3 or 4 && services.Count(s => Attr(s, "name") == SharingService) == 1 &&
            services.Count(s => Attr(s, "name") == IsolatedKernel) == 1 &&
            services.Count(s => Attr(s, "name") == KernelService) == 1 &&
            services.Count(s => Attr(s, "name") == keepAlive) <= 1,
            "Expected a unique sharing service and a private kernel.");
        var groups = app.Elements("processes").ToArray();
        var processes = groups.SelectMany(group => group.Elements()).ToArray();
        var workers = processes.Where(process => Attr(process, "process") == ":kernel").ToArray();
        Require(groups.Length == 1 && processes.Length == 2 && processes.All(process => process.Name == "process") &&
            processes.Count(p => !p.HasElements && !p.HasAttributes) == 1 &&
            workers.Length == 1 && workers[0].Attributes().Count() == 1 &&
            workers[0].Elements().ToArray() is [var denial] && denial.Name == "deny-permission" &&
            !denial.HasElements && denial.Attributes().Count() == 1 && Attr(denial, "name") == "android.permission.INTERNET",
            "Expected the kernel process to have INTERNET removed.");
        var assigned = app.Elements().Where(e => Attr(e, "process") != null).ToArray();
        Require(Attr(app, "process") == null && assigned.Length == 2 &&
            assigned.All(e => Attr(e, "process") == ":kernel" && Attr(e, "exported") == "false") &&
            assigned.Count(e => e.Name == "provider" && !e.HasElements &&
                Regex.IsMatch(Attr(e, "name") ?? "", @"^mono\.MonoRuntimeProvider_\d+$") &&
                Attr(e, "grantUriPermissions") == null) == 1, "Unexpected kernel process component.");
        foreach (var service in services)
        {
            Require(Attr(service, "permission") == null && !service.Elements("intent-filter").Any(),
                "Service privileges and implicit bindings are not supported.");
            if (Attr(service, "name") == IsolatedKernel)
            {
                var metadata = service.Elements().ToArray();
                Require(Attr(service, "exported") == "false" && Attr(service, "isolatedProcess") == "true" &&
                    Attr(service, "nativeService") == "true" && service.Attributes().Count() == 4 &&
                    metadata.Length == 2 && metadata.All(p => p.Name == "property" && !p.HasElements &&
                        p.Attributes().Count() == 2) &&
                    metadata.Count(p => Attr(p, "name") == "android.app.PROPERTY_NATIVE_SERVICE_LIBRARY_NAME" &&
                        Attr(p, "value") == "libig_region_kernel.so") == 1 &&
                    metadata.Count(p => Attr(p, "name") == "android.app.PROPERTY_NATIVE_SERVICE_FUNCTION_NAME" &&
                        Attr(p, "value") == "ANativeService_onCreate") == 1,
                    "Unexpected Android 17 kernel isolation, entry point or privileges.");
                continue;
            }
            if (Attr(service, "name") == KernelService)
            {
                Require(Attr(service, "process") == ":kernel" && Attr(service, "exported") == "false" &&
                    !service.HasElements && service.Attributes().Count() == 3, "Unexpected private kernel service privileges.");
                continue;
            }
            if (Attr(service, "name") == keepAlive)
            {
                // MAUI's private custom-tab helper has no intent filter or foreground capability.
                Require(Attr(service, "exported") is null or "false" && !service.HasElements &&
                    service.Attributes().All(a => a.Name == Android + "name" || a.Name == Android + "exported"),
                    "Unexpected capabilities on the framework service.");
                continue;
            }
            Require(Attr(service, "name") == SharingService && Attr(service, "exported") == "false" &&
                Attr(service, "stopWithTask") == "true" && Attr(service, "enabled") is null or "true" &&
                Attr(service, "foregroundServiceType") is "specialUse" or "0x40000000" or "1073741824",
                "Expected a private specialUse sharing service that stops with the task.");
            var properties = service.Elements().ToArray();
            Require(properties.Length == 1 && properties[0].Name == "property" &&
                Attr(properties[0], "name") == subtype && !string.IsNullOrWhiteSpace(Attr(properties[0], "value")),
                "The specialUse service must describe why phone sharing runs in the foreground.");
        }
        return permissions;
    }

    // Detect misplaced credentials and tools without logging their paths or values.
    // Review the build inputs separately. A pattern scan cannot attest arbitrary binary contents.
    internal static void VerifyContents(ZipArchive archive)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            string path = entry.FullName;
            Require(seen.Add(path) && !path.StartsWith('/') && !path.Contains('\\') &&
                !path.Split('/').Any(part => part is "." or ".."), "Unexpected Android package path.");
            string name = entry.Name.ToLowerInvariant();
            string extension = Path.GetExtension(name);
            // Only reject fixture resources. Signing blocks, META-INF and AndroidX certificates
            // can legitimately contain public keys and certificates.
            if (Regex.IsMatch(path, @"(?:^|/)(?:res/(?:raw|xml)(?:-[^/]+)?|assets(?:/[^/]+)*)/[^/]+$",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking))
                Require(!Regex.IsMatch(name, @"^(?:recipe|webviewtest|test|fixture|k7)[_-](?:ca|trust|root)(?:[_.-]|$)",
                    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
                    "Test trust material in the Android application resources.");
            Require(extension is not (".py" or ".pyd" or ".pyc" or ".pyo" or ".pyz" or ".whl" or ".exe" or
                ".jks" or ".keystore" or ".pfx" or ".p12" or ".key" or ".pem" or ".env") &&
                name != ".env" && !name.StartsWith(".env.", StringComparison.Ordinal) &&
                !name.StartsWith("libpython", StringComparison.Ordinal),
                "Unexpected desktop tool, Python runtime or private configuration in the Android package.");
            if (!path.Contains("assets/wwwroot/", StringComparison.Ordinal) ||
                extension is not (".js" or ".css" or ".html" or ".json" or ".mjs")) continue;
            Require(entry.Length <= 16 << 20, "Oversized web resource.");
            using var reader = new StreamReader(entry.Open());
            string text = reader.ReadToEnd();
            Require(!text.Contains("api.mobile.test", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("127.0.0.1:43877", StringComparison.Ordinal),
                "Emulator endpoint found in a packaged web asset.");
            Require(!Regex.IsMatch(text,
                @"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----|(?:[sr]k_live_|ghp_|github_pat_)[a-zA-Z0-9_]{15,}|(?:AccountKey|SharedAccessSignature)=[^\s""']{16,}",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking), "Potential embedded credential in web assets.");
        }
    }

    private static string? VerifyDirect(ZipArchive archive, string prefix, IDictionary<string, string> notices, bool online)
    {
        var library = archive.GetEntry(prefix + "lib/arm64-v8a/libdatachannel.so");
        Require(online == (library != null), "Direct transport does not match the Android network profile.");
        if (library == null) return null;
        foreach (var name in new[] { "WebRTC.txt", "libdatachannel-libjuice.txt", "plog.txt",
                     "usrsctp.md", "MbedTLS.txt", "NDK-toolchain.txt" })
            Require(notices.ContainsKey(name), "Missing direct transport notice: " + name);
        Require(notices.ContainsKey("NativeAOT.txt") && notices.ContainsKey("NativeAOT-third-party.txt"),
            "Missing isolated kernel runtime notices.");
        using var stream = library.Open();
        return Hash(stream);
    }

    private static SortedDictionary<string, ulong> NativeInventory(ZipArchive archive, string prefix)
    {
        var native = new SortedDictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var item in archive.Entries.Where(e => e.FullName.EndsWith(".so", StringComparison.OrdinalIgnoreCase)))
        {
            Require(item.FullName == prefix + "lib/arm64-v8a/" + item.Name, "Unexpected native ABI or library path.");
            using var stream = item.Open();
            native.Add(item.Name, VerifyElf(stream));
            if (item.Name == "libig_region_kernel.so") VerifyKernelExport(item);
            if (LiteRtLibraries.Contains(item.Name, StringComparer.Ordinal))
            {
                using var lite = item.Open();
                VerifyLiteRtExports(item.Name, lite, item.Length);
            }
            if (item.Name == "libonnxruntime.so")
            {
                using var runtime = item.Open();
                Require(Hash(runtime) == "e19f4de4db144f316b5dd49b1ee9547132941afe2d9278a15ecdf4d68dcc640d",
                    "Unexpected ONNX Runtime binary for ARM64.");
            }
        }
        Require(native.ContainsKey("libonnxruntime.so"), "Missing ONNX Runtime for ARM64.");
        Require(!native.ContainsKey("libonnxruntime4j_jni.so"), "The C# client must only load the native ONNX runtime.");
        Require(!native.ContainsKey("libenn_public_api_cpp.so"), "The Samsung runtime must come from the system.");
        return native;
    }

    private static SortedDictionary<string, string> NoticeInventory(ZipArchive archive, string prefix)
    {
        var notices = new SortedDictionary<string, string>(StringComparer.Ordinal);
        prefix += "assets/licenses/";
        foreach (var item in archive.Entries.Where(e => e.FullName.StartsWith(prefix, StringComparison.Ordinal)))
        {
            Require(item.Length > 0, "Empty notice file.");
            using var stream = item.Open();
            notices.Add(item.FullName[prefix.Length..], Hash(stream));
        }
        return notices;
    }

    private static void VerifyBundle(string web, Dictionary<string, ZipArchiveEntry> packed,
        SortedDictionary<string, string> files)
    {
        foreach (var file in Directory.EnumerateFiles(web, "*", SearchOption.AllDirectories))
        {
            string key = Path.GetRelativePath(web, file).Replace('\\', '/');
            Require(packed.ContainsKey(key), "Missing packaged file: " + key);
            using var source = File.OpenRead(file);
            using var bundled = packed[key].Open();
            string digest = Hash(source);
            Require(Hash(bundled) == digest, "Different packaged file: " + key);
            files.Add(key, digest);
        }
        Require(files.Count == packed.Count && files.ContainsKey("index.html"), "Unexpected web package inventory.");
        string index = File.ReadAllText(Path.Combine(web, "index.html"));
        Require(index.Contains("<head>", StringComparison.Ordinal), "Missing bootstrap anchor.");
        var references = Regex.Matches(index, "(?:src|href)=\"/(assets/[^\"]+)\"");
        Require(references.Count > 0 && references.All(match => files.ContainsKey(match.Groups[1].Value)), "Unresolved HTML assets.");
    }

    private static ulong VerifyElf(Stream input)
    {
        Span<byte> header = stackalloc byte[64];
        input.ReadExactly(header);
        Require(header[..6].SequenceEqual("\u007fELF\u0002\u0001"u8) &&
            BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) == 183, "Expected little-endian ELF64 AArch64.");
        ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(header[32..]);
        ushort size = BinaryPrimitives.ReadUInt16LittleEndian(header[54..]);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(header[56..]);
        Require(offset == 64 && size == 56 && count is > 0 and <= 1024, "Invalid ELF program header table.");
        ulong minimum = ulong.MaxValue;
        for (int i = 0; i < count; i++)
        {
            input.ReadExactly(header[..56]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 1) continue;
            ulong alignment = BinaryPrimitives.ReadUInt64LittleEndian(header[48..]);
            ulong disk = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);
            ulong address = BinaryPrimitives.ReadUInt64LittleEndian(header[16..]);
            Require(alignment >= 16384 && (alignment & (alignment - 1)) == 0 &&
                disk % alignment == address % alignment, "Invalid PT_LOAD alignment.");
            minimum = Math.Min(minimum, alignment);
        }
        Require(minimum != ulong.MaxValue, "Missing ELF load segment.");
        return minimum;
    }

    private static string Hash(Stream stream) => Convert.ToHexStringLower(SHA256.HashData(stream));

    private static async Task<string> SignerAsync(string file, string tools, string java)
    {
        var signed = await RunAsync(java, "-jar", Path.Combine(tools, "lib", "apksigner.jar"),
            "verify", "--verbose", "--print-certs", file);
        Require(signed.Contains("Verified using v3 scheme (APK Signature Scheme v3): true", StringComparison.Ordinal),
            "APK signature v3 verification failed.");
        var digest = Regex.Matches(signed, @"(?:Signer #\d+|V3\.[01] Signer:) certificate SHA-256 digest: ([0-9a-fA-F]{64})");
        Require(digest.Count == 1, "Expected a single APK signer.");
        return digest[0].Groups[1].Value.ToLowerInvariant();
    }

    private static async Task<string> RunAsync(string binary, params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.GetFullPath(binary))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start package verification.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        await Task.WhenAll(output, error);
        Require(process.ExitCode == 0, Path.GetFileName(binary) + " rejected the package.");
        return await output;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
