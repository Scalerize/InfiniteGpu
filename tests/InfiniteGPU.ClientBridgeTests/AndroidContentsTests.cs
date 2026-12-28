using System.IO.Compression;
using System.Xml.Linq;

internal static class AndroidContentsTests
{
    internal static void Run()
    {
        Check("base/assets/wwwroot/index.html", "<html></html>", true);
        Check("assets/wwwroot/app.js", "const format = 'PyTorch';", true);
        Check("lib/arm64-v8a/libpython3.11.so", "", false);
        Check("base/assets/init.py", "", false);
        Check("assets/.env.local", "", false);
        Check("assets/signing.jks", "", false);
        Check("base/assets/wwwroot/main.js", "AccountKey=" + new string('x', 32), false);
        Check("assets/../file", "", false);
        Check("base/res/raw/recipe_ca.cer", "", false);
        Check("res/xml/recipe_trust.xml", "", false);
        Check("res/raw-v30/fixture_root.der", "", false);
        Check("base/assets/ca/test_ca.crt", "", false);
        Check("assets/wwwroot/app.js", "https://api.mobile.test", false);
        Check("base/assets/wwwroot/manifest.json", "http://127.0.0.1:43877", false);
        Check("META-INF/CERT.RSA", "", true);
        Check("META-INF/CERT.EC", "", true);
        Check("META-INF/signing.cer", "", true);
        Check("base/res/raw/androidx_component.cer", "", true);
        Check("res/raw/system_certificate.crt", "", true);
        AndroidPackage.RequireReleaseManifest(XElement.Parse("<manifest><application /></manifest>"));
        RejectManifest(XElement.Parse("""
            <manifest xmlns:a="http://schemas.android.com/apk/res/android">
              <application><provider a:name="ai.onnxruntime.TelemetryInitializer" /></application>
            </manifest>
            """));
        RejectManifest(XElement.Parse("""
            <manifest xmlns:a="http://schemas.android.com/apk/res/android">
              <application a:networkSecurityConfig="@xml/recipe_trust" />
            </manifest>
            """));
        RejectManifest(AndroidPackage.ParseManifestTree("""
            E: manifest (line=2)
              E: application (line=3)
                A: android:networkSecurityConfig(0x01010527)=@0x7f130001
            """));
        RejectManifest(XElement.Parse("""
            <manifest xmlns:a="http://schemas.android.com/apk/res/android">
              <instrumentation a:name="example.Reader" a:targetPackage="example.client" />
              <application />
            </manifest>
            """));
        RejectManifest(AndroidPackage.ParseManifestTree("""
            E: manifest (line=2)
              E: application (line=3)
              E: instrumentation (line=4)
                A: android:name(0x01010003)="example.Reader"
            """));
        NativeExtraction();
        Console.WriteLine("PASS Android system trust, test runner and resource exclusion, package path, credential and Python checks.");
    }

    private static void NativeExtraction()
    {
        AndroidPackage.RequireBundleExtraction("""{"optimizations":{"uncompressNativeLibraries":{"enabled":false}}}""");
        AndroidPackage.RequireBundleExtraction("""{"optimizations":{"uncompressNativeLibraries":{}}}""");
        Reject(() => AndroidPackage.RequireBundleExtraction("{}"));
        Reject(() => AndroidPackage.RequireBundleExtraction("""{"optimizations":{}}"""));
        Reject(() => AndroidPackage.RequireBundleExtraction("""{"optimizations":{"uncompressNativeLibraries":{"enabled":true}}}"""));
        Reject(() => AndroidPackage.RequireBundleExtraction("""{"optimizations":{"uncompressNativeLibraries":null}}"""));
        const string manifest = """
            E: manifest (line=1)
              E: application (line=2)
                A: android:extractNativeLibs(0x010104ea)=true
            """;
        AndroidPackage.RequireNativeExtraction(AndroidPackage.ParseManifestTree(manifest));
        Reject(() => AndroidPackage.RequireNativeExtraction(AndroidPackage.ParseManifestTree(manifest.Replace("true", "false"))));
        Reject(() => AndroidPackage.RequireNativeExtraction(XElement.Parse("<manifest><application /></manifest>")));

        static void Reject(Action verify)
        {
            try { verify(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("A bundle without an extraction guarantee was accepted.");
        }
    }

    private static void RejectManifest(XElement manifest)
    {
        try { AndroidPackage.RequireReleaseManifest(manifest); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Unexpected test manifest accepted.");
    }

    private static void Check(string path, string value, bool expected)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry(path).Open()))
            writer.Write(value);
        buffer.Position = 0;
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        try { AndroidPackage.VerifyContents(archive); }
        catch (InvalidDataException) when (!expected) { return; }
        if (!expected) throw new InvalidDataException("Unsafe Android archive accepted.");
    }
}
