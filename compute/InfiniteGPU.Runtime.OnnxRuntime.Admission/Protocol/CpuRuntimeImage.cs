using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace InfiniteGPU.Desktop.Services.Isolation;

/// <summary>Pin the Microsoft CPU extension independently of the DirectML installation.</summary>
internal static class CpuRuntimeImage
{
    internal const string Name = "InfiniteGPU.Inference.Worker.Cpu.dll";

    internal static FileStream OpenVerified(string directory)
    {
        string digest = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "348C3D29D6995EEE37E3451825EADDB7EA7400BE3AFDA6CA2286B12BC775F042",
            Architecture.Arm64 => "D9DB6113549A3BD1EAE55DBCB96BD95EE1F35C2823F39A42972664ABAB6517D2",
            _ => throw new PlatformNotSupportedException()
        };
        var file = new FileInfo(Path.Combine(directory, Name));
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
            file.Length is < 1 or > 64 * 1024 * 1024) throw new InvalidDataException("Missing CPU runtime.");
        var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!SHA256.HashData(stream).AsSpan().SequenceEqual(Convert.FromHexString(digest)))
                throw new InvalidDataException("Unexpected CPU runtime.");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
