using System.Runtime.InteropServices;
using InfiniteGPU.Updater;

internal static partial class UpdateCompletionChecks
{
    [LibraryImport("user32.dll")]
    private static partial int IsWindow(nint window);

    internal static void Run(string root)
    {
        if (OperatingSystem.IsWindows()) CheckOwner();
        static bool NotReady() => false;
        static bool Ready() => true;
        static bool Unexpected() => throw new InvalidOperationException("Unexpected restart or extra wait.");

        foreach (var code in new uint?[] { null, 0 })
        {
            var pending = new Installation(code, null);
            var attempts = 0;
            Require(pending.Confirm(() => attempts == 4, Unexpected, () => ++attempts <= 5) == Outcome.Updated);
            Require(attempts == 4);
            Require(pending.Confirm(NotReady, Unexpected, NotReady) == Outcome.Unknown);
            Require(pending.Confirm(Ready, Unexpected, Unexpected) == Outcome.Updated);
        }

        foreach (var code in new uint[] { 1641, 3010 })
            Require(new Installation(code, null).Confirm(Unexpected, Unexpected, Unexpected) == Outcome.Reboot);
        foreach (var code in new uint[] { 1603, 1618, 1619 })
        {
            Require(new Installation(code, null).Confirm(NotReady, Ready, Unexpected) == Outcome.Restored);
            Require(new Installation(code, null).Confirm(NotReady, NotReady, Unexpected) == Outcome.Unknown);
        }

        Require(new Installation(1602, null).Confirm(NotReady, Ready, Unexpected) == Outcome.Canceled);
        Require(new Installation(null, unchecked((int)0x800704C7)).Confirm(NotReady, Ready, Unexpected) == Outcome.Canceled);
        var invalidArgument = new Installation(null, unchecked((int)0x80070057));
        Require(invalidArgument.Confirm(NotReady, Ready, Unexpected) == Outcome.Restored);

        var folder = Directory.CreateDirectory(Path.Combine(root, "update-trace")).FullName;
        var path = Path.Combine(folder, "last-update.log");
        invalidArgument.Record(folder, new Version(1,1,2,0), new Version(1,2,1,0), Outcome.Restored, 1);
        var line = File.ReadAllText(path);
        Require(line.Contains("launchHr=0x80070057 exit=none") && !line.Contains(root));
        new Installation(0, null).Record(folder, new Version(1,1,2,0), new Version(1,2,1,0), Outcome.Updated, 196000);
        Require(File.ReadAllLines(path).Single().Contains("result=Updated launchHr=none exit=0 elapsedMs=196000"));
        Require(Directory.GetFiles(folder).Length == 1);
        File.Delete(path);
        Directory.Delete(folder);
        Console.WriteLine("PASS installer owner, delayed MSI registration, restart guard, cancellation, rollback, timeout and diagnostic replacement.");
    }

    private static void CheckOwner()
    {
        nint observed = 0;
        var value = InstallerWindow.Invoke(window =>
        {
            Require(window != 0 && IsWindow(window) != 0);
            observed = window;
            return 42;
        });
        Require(value == 42 && observed != 0 && IsWindow(observed) == 0);

        try
        {
            InstallerWindow.Invoke(window =>
            {
                Require(window != 0 && IsWindow(window) != 0);
                observed = window;
                throw new COMException("Test launch rejection", unchecked((int)0x80070057));
            });
            throw new InvalidOperationException("The launch error was swallowed.");
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80070057))
        {
            Require(IsWindow(observed) == 0);
        }
    }

    private static void Require(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? message = null)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
