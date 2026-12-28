using System.Xml.Linq;

internal static class KernelManifestTests
{
    internal static void Run()
    {
        const string package = "com.scalerize.infinitegpu";
        const string manifest = """
            <manifest xmlns:android="http://schemas.android.com/apk/res/android">
              <uses-permission android:name="android.permission.INTERNET" />
              <uses-permission android:name="android.permission.ACCESS_NETWORK_STATE" />
              <uses-permission android:name="android.permission.ACCESS_LOCAL_NETWORK" />
              <uses-permission android:name="android.permission.FOREGROUND_SERVICE" />
              <uses-permission android:name="android.permission.FOREGROUND_SERVICE_SPECIAL_USE" />
              <uses-permission android:name="android.permission.POST_NOTIFICATIONS" />
              <uses-permission android:name="android.permission.WAKE_LOCK" />
              <application>
                <processes>
                  <process />
                  <process android:process=":kernel">
                    <deny-permission android:name="android.permission.INTERNET" />
                  </process>
                </processes>
                <service android:name="com.scalerize.infinitegpu.SharingService" android:exported="false"
                    android:stopWithTask="true" android:foregroundServiceType="specialUse">
                  <property android:name="android.app.PROPERTY_SPECIAL_USE_FGS_SUBTYPE" android:value="User sharing" />
                </service>
                <service android:name="com.scalerize.infinitegpu.KernelService" android:exported="false" android:process=":kernel" />
                <service android:name="com.scalerize.infinitegpu.IsolatedKernel" android:exported="false"
                    android:isolatedProcess="true" android:nativeService="true">
                  <property android:name="android.app.PROPERTY_NATIVE_SERVICE_LIBRARY_NAME" android:value="libig_region_kernel.so" />
                  <property android:name="android.app.PROPERTY_NATIVE_SERVICE_FUNCTION_NAME" android:value="ANativeService_onCreate" />
                </service>
                <provider android:name="mono.MonoRuntimeProvider_1" android:exported="false" android:process=":kernel" />
              </application>
            </manifest>
            """;
        AndroidPackage.RequireSharingManifest(XElement.Parse(manifest), package);
        Reject("deny-permission", "allow-permission");
        Reject("android:process=\":kernel\"", "android:process=\":other\"");
        Reject("android:exported=\"false\" android:process", "android:exported=\"true\" android:process");
        Reject("android.permission.INTERNET", "android.permission.ACCESS_NETWORK_STATE");
        Reject("android.permission.ACCESS_LOCAL_NETWORK", "android.permission.NEARBY_WIFI_DEVICES");
        Reject("<uses-permission android:name=\"android.permission.ACCESS_LOCAL_NETWORK\" />", "");
        Reject("<process />", "<process /><process />");
        Reject("<provider ", "<provider android:grantUriPermissions=\"true\" ");
        Reject("mono.MonoRuntimeProvider_1", "other.MonoRuntimeProvider_1");
        Reject("android:isolatedProcess=\"true\"", "android:isolatedProcess=\"false\"");
        Reject("android:nativeService=\"true\"", "android:nativeService=\"false\"");
        Reject("libig_region_kernel.so", "libunknown.so");
        Reject("ANativeService_onCreate", "unknown");
        Reject("android:nativeService=\"true\"", "android:nativeService=\"true\" android:process=\":kernel\"");
        Reject("<service android:name=\"com.scalerize.infinitegpu.KernelService\"",
            "<service android:name=\"com.scalerize.infinitegpu.KernelService\" android:isolatedProcess=\"true\"");
        Reject("<application>", "<application android:process=\":kernel\">");
        Reject("</application>", "<activity android:name=\"Test\" android:process=\":kernel\" /></application>");
        Console.WriteLine("PASS Android manifest kernel process, component, permission and non-export checks.");

        static void Reject(string source, string replacement)
        {
            try { AndroidPackage.RequireSharingManifest(XElement.Parse(manifest.Replace(source, replacement)), package); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Unsafe Android process accepted.");
        }
    }
}
