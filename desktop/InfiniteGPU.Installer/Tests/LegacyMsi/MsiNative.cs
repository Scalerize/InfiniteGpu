using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace InfiniteGPU.Installer.Infrastructure;

/// <summary>Database-only Windows Installer entry points. No installation session or action is opened.</summary>
internal static class MsiNative
{
    private const string Library = "msi.dll";

    internal static void Check(uint result, string operation)
    {
        if (result != 0)
            throw new Win32Exception((int)result, $"{operation} failed ({result}). {new Win32Exception((int)result).Message}");
    }

    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiOpenDatabase(string name, nint mode, out uint database);
    [DllImport(Library)]
    internal static extern uint MsiCloseHandle(uint handle);
    [DllImport(Library)]
    internal static extern uint MsiDatabaseCommit(uint database);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiDatabaseImport(uint database, string folder, string file);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiDatabaseOpenView(uint database, string sql, out uint view);
    [DllImport(Library)]
    internal static extern uint MsiViewExecute(uint view, uint parameters);
    [DllImport(Library)]
    internal static extern uint MsiViewFetch(uint view, out uint row);
    [DllImport(Library)]
    internal static extern uint MsiViewModify(uint view, int mode, uint row);
    [DllImport(Library)]
    internal static extern uint MsiCreateRecord(uint fields);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiRecordSetString(uint row, uint field, string value);
    [DllImport(Library)]
    internal static extern uint MsiRecordSetInteger(uint row, uint field, int value);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiRecordSetStream(uint row, uint field, string file);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiRecordGetString(uint row, uint field, StringBuilder value, ref uint length);
    [DllImport(Library)]
    internal static extern uint MsiRecordReadStream(uint row, uint field, [Out] byte[] buffer, ref uint length);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiGetSummaryInformation(uint database, string? file, uint updates, out uint summary);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiSummaryInfoSetProperty(uint summary, uint property, uint type, int integer,
        nint fileTime, string? text);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiSummaryInfoGetProperty(uint summary, uint property, out uint type, out int integer,
        nint fileTime, StringBuilder text, ref uint length);
    [DllImport(Library)]
    internal static extern uint MsiSummaryInfoPersist(uint summary);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiGetFileVersion(string path, StringBuilder version, ref uint versionLength,
        StringBuilder language, ref uint languageLength);
    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint MsiGetFileHash(string path, uint flags, [In, Out] int[] info);
}

internal sealed class MsiHandle(uint id) : IDisposable
{
    internal uint Id { get; private set; } = id != 0 ? id : throw new InvalidOperationException("Empty MSI handle.");
    public void Dispose()
    {
        if (Id != 0) MsiNative.MsiCloseHandle(Id);
        Id = 0;
    }
}
