using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;
using InfiniteGPU.Runtime.LiteRT;

internal static partial class AndroidPackage
{
    private static readonly string[] LiteRtLibraries =
    [
        "libLiteRt.so", "libLiteRtClGlAccelerator.so",
        "libLiteRtCompilerPlugin_google_tensor.so", "libLiteRtDispatch_GoogleTensor.so",
        "libLiteRtCompilerPlugin_MediaTek.so", "libLiteRtDispatch_MediaTek.so",
        "libLiteRtCompilerPlugin_Qualcomm.so", "libLiteRtDispatch_Qualcomm.so"
    ];

    private static readonly string[] OptionalDrivers =
    [
        "libOpenCL.so", "libOpenCL-pixel.so", "libOpenCL-car.so",
        "libQnnHtp.so", "libQnnSystem.so", "libcdsprpc.so",
        "libedgetpu_util.so", "libedgetpu_litert.so",
        "libneuronusdk_adapter.mtk.so", "libneuron_sys_util.mtk.so"
    ];

    // Read the emitted C bindings, including generated LibraryImport stubs. Never load a target
    // library or an OEM driver on the host. A renamed or newly imported function is checked too.
    private static string[] LiteRtEntryPoints()
    {
        using var pe = new PEReader(File.OpenRead(typeof(LiteRtRegionBackend).Assembly.Location));
        var metadata = pe.GetMetadataReader();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in metadata.MethodDefinitions)
        {
            var method = metadata.GetMethodDefinition(handle);
            if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0) continue;
            var import = method.GetImport();
            if (metadata.GetString(metadata.GetModuleReference(import.Module).Name) == "libLiteRt")
                names.Add(metadata.GetString(import.Name));
        }
        Require(names.Contains("LiteRtRunCompiledModel") &&
            names.Contains("LiteRtCompiledModelIsNonCpuFullyAccelerated") &&
            names.Contains("LiteRtCompiledModelGetDelegationMetrics"), "Missing required LiteRT placement checks.");
        return names.Order(StringComparer.Ordinal).ToArray();
    }

    private static int VerifyLiteRtExports(string library, Stream input, long bytes, bool negativeControl = false)
    {
        string[] exports = library switch
        {
            "libLiteRt.so" => LiteRtEntryPoints(),
            "libLiteRtClGlAccelerator.so" => ["LiteRtAcceleratorImpl"],
            _ when library.StartsWith("libLiteRtCompilerPlugin_", StringComparison.Ordinal) =>
                ["LiteRtCompilerPluginQueryInterface"],
            _ when library.StartsWith("libLiteRtDispatch_", StringComparison.Ordinal) =>
                ["LiteRtDispatchQueryInterface"],
            _ => throw new InvalidDataException("Unknown LiteRT library.")
        };
        bool data = library == "libLiteRtClGlAccelerator.so";
        var image = ReadElfImage(input, bytes);
        RequireExports(image, exports, data);
        if (negativeControl)
        {
            // Mangle a required name in memory only. The original signed inputs must remain intact.
            byte[] needle = System.Text.Encoding.ASCII.GetBytes(exports[0] + "\0");
            int offset = 0, changed = 0;
            while (true)
            {
                int index = image.AsSpan(offset).IndexOf(needle);
                if (index < 0) break;
                image[offset + index] ^= 1;
                offset += index + needle.Length;
                changed++;
            }
            Require(changed != 0, "No test entry point to alter.");
            try { RequireExports(image, exports, data); }
            catch (InvalidDataException) { return exports.Length; }
            throw new InvalidDataException("Altered LiteRT entry point accepted.");
        }
        return exports.Length;
    }

    private static void RequireLiteRt(SortedDictionary<string, ulong> native, SortedDictionary<string, string> notices)
    {
        foreach (var name in LiteRtLibraries) Require(native.ContainsKey(name), "Missing packaged native library: " + name);
        foreach (var name in OptionalDrivers) Require(!native.ContainsKey(name), "Expected system-only driver: " + name);
        foreach (var name in new[] { "Vortice.Vulkan.txt", "MAUI.txt", "AndroidX-WebKit.md", "ONNXRuntime.txt",
                     "ONNXRuntime-third-party.txt", "KernelCatalog.txt", "OperatorSchemas.txt", "Google.FlatBuffers.txt",
                     "LiteRT.txt", "LiteRT-third-party.txt", "LiteRT-GoogleTensor.txt", "LiteRT-MediaTek.txt", "LiteRT-Qualcomm.txt" })
            Require(notices.ContainsKey(name), "Missing packaged notice: " + name);
        Require(notices["ONNXRuntime.txt"] == "c250d6278f0b47a6439fb7592b08b58a55eb9f535aa49a1db63211c3f982b674" &&
            notices["ONNXRuntime-third-party.txt"] == "bf8073fd6a112ac2a656bb60799652127e881689e51d37ad20df446cd5188b2d",
            "The ONNX runtime notices must match the packaged version.");
    }

    private static string[] RequireDrivers(XElement application)
    {
        XNamespace android = "http://schemas.android.com/apk/res/android";
        Require((bool?)application.Attribute(android + "extractNativeLibs") == true, "Missing native library extraction.");
        var entries = application.Elements("uses-native-library").ToArray();
        Require(entries.All(entry => (bool?)entry.Attribute(android + "required") == false),
            "An optional driver is required for installation.");
        var names = entries.Select(entry => entry.Attribute(android + "name")!.Value).Order(StringComparer.Ordinal).ToArray();
        foreach (var name in OptionalDrivers)
            Require(names.Contains(name, StringComparer.Ordinal), "Missing optional driver: " + name);
        Require(!names.Contains("libenn_public_api_cpp.so"), "Samsung diagnostic overlay leaked into the app.");
        return names;
    }

    internal static async Task VerifyLiteRtBuildAsync(string root, string manifest, string report)
    {
        var native = new SortedDictionary<string, ulong>(StringComparer.Ordinal);
        var exports = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var notices = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var drivers = RequireDrivers(XDocument.Load(manifest).Root!.Element("application")!);
        foreach (var module in new[] { "litert", "litert-gpu", "litert-npu-runtime-google-tensor",
                     "litert-npu-runtime-mediatek", "litert-npu-runtime-qualcomm" })
        {
            string path = Path.Combine(root, module);
            foreach (var file in Directory.EnumerateFiles(Path.Combine(path, "jni", "arm64-v8a"), "*.so"))
            {
                using var contents = File.OpenRead(file);
                string library = Path.GetFileName(file);
                native.Add(library, VerifyElf(contents));
                contents.Position = 0;
                exports.Add(library, VerifyLiteRtExports(library, contents, contents.Length, negativeControl: true));
            }
            foreach (var notice in new[] { "LICENSE", "THIRD_PARTY_NOTICE.txt" })
            {
                using var contents = File.OpenRead(Path.Combine(path, notice));
                Require(contents.Length > 0, "Empty LiteRT notice.");
                notices.Add(module + "/" + notice, Hash(contents));
            }
            var overlay = XDocument.Load(Path.Combine(path, "AndroidManifest.xml"));
            XNamespace android = "http://schemas.android.com/apk/res/android";
            foreach (var required in overlay.Descendants("uses-native-library"))
                Require(drivers.Contains(required.Attribute(android + "name")!.Value), "Missing vendor declaration.");
        }
        Require(native.Count == LiteRtLibraries.Length && LiteRtLibraries.All(native.ContainsKey),
            "Incomplete ARM64 LiteRT inventory.");
        Require(notices.Where(item => item.Key.EndsWith("/LICENSE", StringComparison.Ordinal))
            .Select(item => item.Value).Distinct().Count() == 1, "The LiteRT licenses must be packaged separately.");
        Require(notices["litert/THIRD_PARTY_NOTICE.txt"] == notices["litert-gpu/THIRD_PARTY_NOTICE.txt"],
            "GPU requires its own notices.");
        var proof = new { minLoadAlignment = native, requiredExports = exports, optionalDrivers = drivers, noticesSha256 = notices };
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(proof, new JsonSerializerOptions { WriteIndented = true })
            + Environment.NewLine);
        Console.WriteLine($"PASS LiteRT 5 AARs, {native.Count} ARM64 ELF files aligned to 16 KiB, " +
            $"{exports.Values.Sum()} verified exports and {exports.Count} altered images rejected, " +
            $"{drivers.Length} optional libraries, {notices.Values.Distinct().Count()} distinct notice files.");
    }
}
