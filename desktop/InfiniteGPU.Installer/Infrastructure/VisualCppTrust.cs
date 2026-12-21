using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace InfiniteGPU.Installer.Infrastructure;

/// <summary>Validate the embedded Windows signature after matching the pinned release digest.</summary>
internal static class VisualCppTrust
{
    internal static void Verify(string path)
    {
        using var file = File.OpenRead(path);
        using var image = new PEReader(file, PEStreamOptions.LeaveOpen);
        var header = image.PEHeaders.CoffHeader;
        if (header.Machine != Machine.Amd64 || !header.Characteristics.HasFlag(Characteristics.Dll) ||
            image.PEHeaders.PEHeader?.CertificateTableDirectory.Size is not > 0)
            throw new InvalidDataException($"Expected a signed x64 DLL for {Path.GetFileName(path)}.");

        using var signer = VerifySignature(path);
        if (signer.GetNameInfo(X509NameType.SimpleName, false) != "Microsoft Windows Software Compatibility Publisher" ||
            !signer.SubjectName.EnumerateRelativeDistinguishedNames().Any(rdn =>
                !rdn.HasMultipleElements && rdn.GetSingleElementType().Value == "2.5.4.10" &&
                rdn.GetSingleElementValue() == "Microsoft Corporation"))
            throw new InvalidDataException($"Unexpected Visual C++ signer on {Path.GetFileName(path)}.");
    }

    private static X509Certificate2 VerifySignature(string path)
    {
        // WINTRUST_ACTION_GENERIC_VERIFY_V2. Inspect the signer of the verified chain.
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var info = new FileInfoNative { Size = Marshal.SizeOf<FileInfoNative>() };
        var trust = new TrustData
        {
            Size = Marshal.SizeOf<TrustData>(),
            UiChoice = 2, // WTD_UI_NONE
            Choice = 1, // WTD_CHOICE_FILE
            StateAction = 1, // WTD_STATEACTION_VERIFY
            Flags = 0x1000 // WTD_CACHE_ONLY_URL_RETRIEVAL
        };
        try
        {
            info.Path = Marshal.StringToCoTaskMemUni(path);
            trust.File = Marshal.AllocCoTaskMem(info.Size);
            Marshal.StructureToPtr(info, trust.File, false);
            int result = WinVerifyTrust(-1, ref action, ref trust);
            if (result != 0)
                throw new InvalidDataException($"Invalid Authenticode signature on {Path.GetFileName(path)} (0x{result:X8}).");
            nint provider = trust.State == 0 ? 0 : WTHelperProvDataFromStateData(trust.State);
            nint signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, 0, 0);
            nint leaf = signer == 0 ? 0 : WTHelperGetProvCertFromChain(signer, 0);
            if (leaf == 0 || Marshal.ReadInt32(leaf) < 2 * IntPtr.Size)
                throw new InvalidDataException("Missing Authenticode signer.");
            // CRYPT_PROVIDER_CERT starts with cbStruct and a naturally aligned PCCERT_CONTEXT.
            // X509Certificate2 duplicates the context before we close the provider state.
            return new X509Certificate2(Marshal.ReadIntPtr(leaf, IntPtr.Size));
        }
        finally
        {
            if (trust.State != 0)
            {
                trust.StateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(-1, ref action, ref trust);
            }
            Marshal.FreeCoTaskMem(trust.File);
            Marshal.FreeCoTaskMem(info.Path);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        public int Size;
        public nint Path, Handle, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size;
        public nint Policy, Callbacks;
        public int UiChoice, RevocationChecks, Choice;
        public nint File;
        public int StateAction;
        public nint State, Url;
        public int Flags, Context;
        public nint SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, int index, int counterSigner, int counterIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, int index);
}
