using System.Runtime.InteropServices;

namespace InfiniteGPU.PythonBridge.CPython;

/// <summary>CPython 3.12 x64 API for the verified desktop capture image only.</summary>
internal static unsafe partial class Api
{
    private const string Library = "python312.dll";
    private const StringMarshalling Utf8 = StringMarshalling.Utf8;

    // Keep the 3.12 Windows layout from Include/cpython/initconfig.h. PyConfig is
    // version-specific even when the remaining entry points use the stable ABI.
    [StructLayout(LayoutKind.Sequential)]
    private struct WideList { internal nint Length, Items; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Config
    {
        internal int Kind, Isolated, UseEnvironment, DevMode, Signals, UseHashSeed;
        internal uint HashSeed;
        internal int FaultHandler, TraceMalloc, Perf, ImportTime, DebugRanges, ShowRefs, DumpRefs;
        internal nint DumpFile;
        internal int MallocStats;
        internal nint FileEncoding, FileErrors, Cache;
        internal int ParseArgv;
        internal WideList OriginalArguments, Arguments, Options, Warnings;
        internal int Site, BytesWarnings, WarnEncoding, Inspect, Interactive, Optimization, ParserDebug,
            WriteBytecode, Verbose, Quiet, UserSite, ConfigureStdio, BufferedStdio;
        internal nint StdioEncoding, StdioErrors;
        internal int LegacyStdio;
        internal nint HashMode;
        internal int Frozen, SafePath, MaxDigits, PathWarnings;
        internal nint Program, PythonPath, Home, LibraryDir;
        internal int PathsSet;
        internal WideList Paths;
        internal nint StandardLibrary, Executable, BaseExecutable, Prefix, BasePrefix, ExecPrefix, BaseExecPrefix;
        internal int SkipFirstLine;
        internal nint RunCommand, RunModule, RunFile;
        internal int InstallImports, InitMain, SourceBuild;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        internal int Kind;
        internal nint Function, Message;
        internal int ExitCode;
        internal readonly void Check()
        {
            if (Kind != 0) throw new InvalidOperationException("The isolated Python runtime could not start.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Method
    {
        internal nint Name;
        internal delegate* unmanaged[Cdecl]<nint, nint, nint> Function;
        internal int Flags;
        internal nint Doc;
    }

    internal static nint RuntimeError { get; private set; }

    internal static void Initialize(string image)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The desktop capture runtime requires Windows x64.");
        if (!Path.IsPathFullyQualified(image) ||
            !File.ReadAllLines(Path.Combine(image, "python312._pth")).SequenceEqual(["python312.zip", ".", "packages"]))
            throw new InvalidDataException("Unexpected capture interpreter search path.");
        // A single short-lived worker owns the library for the lifetime of the process.
        nint library = NativeLibrary.Load(Path.Combine(image, Library));
        NativeLibrary.SetDllImportResolver(typeof(Api).Assembly,
            (name, _, _) => name == Library ? library : 0);
        if (Py_IsInitialized() != 0 || Marshal.PtrToStringUTF8(Py_GetVersion())?.StartsWith("3.12.", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Expected a fresh CPython 3.12 worker.");
        Config config;
        PyConfig_InitIsolatedConfig(&config);
        try
        {
            config.WriteBytecode = 0;
            config.Site = 0;
            PyConfig_SetString(&config, &config.Home, image).Check();
            PyConfig_SetString(&config, &config.Program, Path.Combine(image, "python.exe")).Check();
            PyConfig_SetString(&config, &config.Executable, Path.Combine(image, "python.exe")).Check();
            config.PathsSet = 1;
            PyWideStringList_Append(&config.Paths, Path.Combine(image, "python312.zip")).Check();
            PyWideStringList_Append(&config.Paths, image).Check();
            PyWideStringList_Append(&config.Paths, Path.Combine(image, "packages")).Check();
            Py_InitializeFromConfig(&config).Check();
            RuntimeError = Marshal.ReadIntPtr(NativeLibrary.GetExport(library, "PyExc_RuntimeError"));
        }
        finally { PyConfig_Clear(&config); }
    }

    [LibraryImport(Library)] private static partial nint Py_GetVersion();
    [LibraryImport(Library)] private static partial int Py_IsInitialized();
    [LibraryImport(Library)] private static partial void PyConfig_InitIsolatedConfig(Config* config);
    [LibraryImport(Library)] private static partial void PyConfig_Clear(Config* config);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf16)]
    private static partial Status PyConfig_SetString(Config* config, nint* value, string text);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf16)]
    private static partial Status PyWideStringList_Append(WideList* list, string value);
    [LibraryImport(Library)] private static partial Status Py_InitializeFromConfig(Config* config);
    [LibraryImport(Library)] internal static partial int Py_FinalizeEx();
    [LibraryImport(Library)] internal static partial nint PyEval_SaveThread();
    [LibraryImport(Library)] internal static partial void PyEval_RestoreThread(nint thread);
    [LibraryImport(Library)] internal static partial void Py_IncRef(nint obj);
    [LibraryImport(Library)] internal static partial void Py_DecRef(nint obj);
    [LibraryImport(Library)] internal static partial nint PyErr_Occurred();
    [LibraryImport(Library)] internal static partial nint PyErr_GetRaisedException();
    [LibraryImport(Library)] internal static partial void PyErr_Clear();
    [LibraryImport(Library, StringMarshalling = Utf8)] internal static partial void PyErr_SetString(nint error, string message);
    [LibraryImport(Library)] internal static partial nint PyCFunction_NewEx(nint definition, nint self, nint module);
    [LibraryImport(Library, StringMarshalling = Utf8)] internal static partial nint PyImport_ImportModule(string name);
    [LibraryImport(Library, StringMarshalling = Utf8)] internal static partial nint PyObject_GetAttrString(nint obj, string name);
    [LibraryImport(Library, StringMarshalling = Utf8)] internal static partial int PyObject_SetAttrString(nint obj, string name, nint value);
    [LibraryImport(Library)] internal static partial nint PyObject_Call(nint obj, nint arguments, nint keywords);
    [LibraryImport(Library)] internal static partial int PyObject_IsTrue(nint obj);
    [LibraryImport(Library)] internal static partial nint PyObject_Type(nint obj);
    [LibraryImport(Library)] internal static partial nint PyObject_GetIter(nint obj);
    [LibraryImport(Library)] internal static partial nint PyIter_Next(nint obj);
    [LibraryImport(Library)] internal static partial nint PyObject_Size(nint obj);
    [LibraryImport(Library)] internal static partial nint PySequence_GetItem(nint obj, nint index);
    [LibraryImport(Library)] internal static partial nint PySequence_Concat(nint first, nint second);
    [LibraryImport(Library)] internal static partial nint PyTuple_New(nint length);
    [LibraryImport(Library)] internal static partial int PyTuple_SetItem(nint tuple, nint index, nint item);
    [LibraryImport(Library)] internal static partial nint PyDict_New();
    [LibraryImport(Library)] internal static partial int PyDict_Next(nint map, ref nint position, out nint key, out nint value);
    [LibraryImport(Library)] internal static partial int PyDict_SetItem(nint map, nint key, nint value);
    [LibraryImport(Library)] internal static partial void PyDict_Clear(nint map);
    [LibraryImport(Library)] internal static partial int PyDict_Update(nint map, nint source);
    [LibraryImport(Library)] internal static partial int PyList_SetSlice(nint list, nint start, nint stop, nint source);
    [LibraryImport(Library, StringMarshalling = Utf8)] internal static partial int PyDict_SetItemString(nint obj, string key, nint value);
    [LibraryImport(Library)] internal static partial nint PyBool_FromLong(int value);
    [LibraryImport(Library)] internal static partial nint PyLong_FromLong(int value);
    [LibraryImport(Library)] internal static partial long PyLong_AsLongLong(nint value);
    [LibraryImport(Library)] internal static partial double PyFloat_AsDouble(nint value);
    [LibraryImport(Library)] internal static partial nint PyLong_FromLongLong(long value);
    [LibraryImport(Library)] internal static partial ulong PyLong_AsUnsignedLongLong(nint value);
    [LibraryImport(Library)] internal static partial nint PyLong_FromUnsignedLongLong(ulong value);
    [LibraryImport(Library)] internal static partial nint PyFloat_FromDouble(double value);
    [LibraryImport(Library)] internal static partial nint PyComplex_FromDoubles(double real, double imaginary);
    [LibraryImport(Library)] internal static partial double PyComplex_RealAsDouble(nint value);
    [LibraryImport(Library)] internal static partial double PyComplex_ImagAsDouble(nint value);
    [LibraryImport(Library, StringMarshalling = Utf8)] internal static partial nint PyDict_GetItemString(nint dict, string key);
    [LibraryImport(Library, StringMarshalling = Utf8)] internal static partial nint PyUnicode_FromString(string value);
    [LibraryImport(Library)] internal static partial nint PyUnicode_AsUTF8AndSize(nint obj, out nint length);
    [LibraryImport(Library)] internal static partial int PyBytes_AsStringAndSize(nint obj, out nint data, out nint length);
    [LibraryImport(Library)] internal static partial nint PyByteArray_FromStringAndSize(byte* data, nint length);
    [LibraryImport(Library)] internal static partial nint PyByteArray_Size(nint array);
    [LibraryImport(Library)] internal static partial nint PyByteArray_AsString(nint array);
}
