using Android.OS;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Mobile.Diagnostics;

internal static class SamsungRuntime
{
    // One optional manufacturer library, requested by the diagnostic manifest only.
    private const string Library = "libenn_public_api_cpp.so";

    internal static string Describe()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)) return "Vérification Samsung ENN indisponible avant Android 12.";
        if (!string.Equals(Build.SocModel, "s5e9925", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Build.SocModel, "Exynos 2200", StringComparison.OrdinalIgnoreCase))
            return "Test Samsung ENN réservé à l’Exynos 2200.";

        const string prefix = "Exynos 2200 · Samsung ENN · ";
        try
        {
            // The public package inventory can omit native libraries. Ask the Android linker
            // for the one declared soname in this app's namespace, without scanning directories.
            if (!NativeLibrary.TryLoad(Library, out var handle))
                return prefix + "bibliothèque indisponible pour cette application.";
            NativeLibrary.Free(handle);
            return prefix + "bibliothèque accessible, aucun calcul ENN testé.";
        }
        catch (Exception)
        {
            // An optional runtime must not block NNAPI. Loader errors can include private paths.
            return prefix + "vérification indisponible.";
        }
    }
}
