using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Desktop.Services.Updates;
using InfiniteGPU.Installer.Domain;
using InfiniteGPU.Installer.Infrastructure;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.RollbackCheck;

internal static class WindowsTransaction
{
    private const uint RollBack = 0; // MSITRANSACTIONSTATE_ROLLBACK
    private const uint Silent = 2;  // INSTALLUILEVEL_NONE
    private const uint NoMoreItems = 259;
    private const int Installed = 5, Unknown = -1;

    internal static void RequireOnly(ReleaseImage original, ReleaseImage candidate)
    {
        var related = new StringBuilder(39);
        if (MsiQueryProductStateW(original.ProductCode) != Installed ||
            MsiQueryProductStateW(candidate.ProductCode) != Unknown ||
            MsiEnumRelatedProductsW(Product.UpgradeCode, 0, 0, related) != 0 ||
            related.ToString() != original.ProductCode ||
            MsiEnumRelatedProductsW(Product.UpgradeCode, 0, 1, related) != NoMoreItems)
            throw new InvalidDataException("Expected a single, fully installed baseline.");

        using var entry = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + original.ProductCode);
        using var run = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
        using var url = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\infinitegpu\shell\open\command");
        string main = $"\"{UpdateHandoff.DesktopPath}\"";
        if (entry?.GetValue("DisplayName") as string != Product.Name ||
            entry.GetValue("Publisher") as string != Product.Manufacturer ||
            entry.GetValue("DisplayVersion") as string != original.Version.ToString(4) ||
            entry.GetValue("WindowsInstaller") is not 1 ||
            run?.GetValue(Product.Name) as string != main ||
            url?.GetValue(null) as string != main + " \"%1\"")
            throw new InvalidDataException("Unexpected registration, startup entry or protocol.");
    }

    internal static void Exercise(ReleaseImage original, ReleaseImage candidate,
        PreferenceSnapshot preferences, Report proof)
    {
        uint prior = MsiSetInternalUI(Silent, 0);
        if (prior == 0) throw new InvalidOperationException("Cannot suppress installer prompts.");
        try
        {
            proof.BeginCode = MsiBeginTransactionW("InfiniteGPU G5 disposable rollback", 0,
                out var transaction, out var ownerChange);
            if (proof.BeginCode != 0) return;
            try
            {
                proof.InstallCode = MsiInstallProductW(candidate.PathOnGuest,
                    "REBOOT=ReallySuppress MSIRESTARTMANAGERCONTROL=Disable");
                // Even a reboot-required result is not a clean exercise.
                if (proof.InstallCode != 0) return;
                proof.Candidate = candidate.VerifyInstalled(original.PathOnGuest);
                if (proof.Candidate.TreeSha256 == proof.Before!.TreeSha256)
                    throw new InvalidDataException("The update did not replace the installed files.");
                preferences.VerifyUnchanged();

                // The simulated post-install health check rejects the candidate.
                // There is deliberately no branch that commits this transaction.
                proof.HealthCheckRejected = true;
            }
            finally
            {
                try { proof.RollbackCode = MsiEndTransaction(RollBack); }
                finally
                {
                    MsiNative.MsiCloseHandle(transaction);
                    using var handle = new SafeWaitHandle(ownerChange, ownsHandle: true);
                }
            }
        }
        finally { MsiSetInternalUI(prior, 0); }
    }

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MsiQueryProductStateW(string productCode);
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiEnumRelatedProductsW(string upgradeCode, uint reserved, uint index,
        StringBuilder productCode);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiSetInternalUI(uint level, nint owner);
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiBeginTransactionW(string name, uint attributes, out uint transaction, out nint ownerChange);
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiInstallProductW(string msiPath, string properties);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiEndTransaction(uint state);
}
