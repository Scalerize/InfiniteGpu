using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

internal static partial class AndroidPackage
{
    // Verify the exact entry point in the packaged ELF, including the binding, visibility,
    // executable section and offset. A matching string in some other table is insufficient.
    internal static void VerifyKernelExport(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        VerifyKernelExport(ReadElfImage(stream, entry.Length));
    }

    private static byte[] ReadElfImage(Stream input, long bytes)
    {
        Require(bytes is >= 128 and <= 32 << 20, "Unexpected native image size.");
        byte[] image = new byte[checked((int)bytes)];
        input.ReadExactly(image);
        return image;
    }

    internal static void VerifyKernelFile(string path)
    {
        using var stream = File.OpenRead(path);
        Require(stream.Length is >= 128 and <= 32 << 20, "Unexpected kernel size.");
        ulong alignment = VerifyElf(stream);
        stream.Position = 0;
        var image = ReadElfImage(stream, stream.Length);
        VerifyKernelExport(image);
        stream.Position = 0;
        string digest = Hash(stream);
        int offset = image.AsSpan().IndexOf("ANativeService_onCreate\0"u8);
        Require(offset >= 0, "Missing kernel entry point.");
        image[offset] ^= 1;
        try { VerifyKernelExport(image); }
        catch (InvalidDataException)
        {
            Console.WriteLine($"PASS ARM64 kernel SHA256 {digest}, alignment {alignment}, changed export rejected.");
            return;
        }
        throw new InvalidDataException("A modified native service entry point was accepted.");
    }

    private static void VerifyKernelExport(byte[] image)
    {
        Require(image.AsSpan().IndexOf(":\\Users\\"u8) < 0 && image.AsSpan().IndexOf("/Users/"u8) < 0 &&
            image.AsSpan().IndexOf("/home/"u8) < 0 && image.AsSpan().IndexOf("InfiniteGPU.ClientBridge.dll"u8) < 0,
            "The isolated service contains build paths or an unexpected client assembly.");
        RequireExports(image, ["ANativeService_onCreate"]);
    }

    private static void RequireExports(byte[] image, string[] exports, bool data = false)
    {
        var expected = new HashSet<string>(exports, StringComparer.Ordinal);
        Require(expected.Count > 0 && expected.Count == exports.Length, "Invalid native entry point list.");
        int maxName = exports.Max(s => s.Length);
        var found = new HashSet<string>(StringComparer.Ordinal);
        Require(image.AsSpan().StartsWith("\u007fELF\u0002\u0001"u8) && Short(16) == 3 &&
            Short(18) is 183 or 62 && Short(58) == 64, "Expected a 64-bit Android shared object.");
        int table = checked((int)Long(40)), count = Short(60);
        Require(count is > 0 and <= 2048 && table >= 64 && table <= image.Length - count * 64,
            "Invalid native section table.");
        for (int i = 0; i < count; i++)
        {
            int section = table + 64 * i;
            if (Word(section + 4) != 11) continue; // SHT_DYNSYM
            int linked = checked((int)Word(section + 40));
            Require(Long(section + 56) == 24 && linked < count && Word(table + 64 * linked + 4) == 3,
                "Invalid dynamic symbol table.");
            var (offset, size) = Bounds(section);
            var (names, length) = Bounds(table + 64 * linked);
            Require(size % 24 == 0 && size <= 24 * 65536, "Invalid native symbol count.");
            for (int symbol = offset; symbol < offset + size; symbol += 24)
            {
                int name = checked((int)Word(symbol));
                Require(name < length, "Invalid native symbol name.");
                var span = image.AsSpan(names + name, Math.Min(length - name, maxName + 1));
                int end = span.IndexOf((byte)0);
                if (end <= 0) continue;
                string export = Encoding.ASCII.GetString(span[..end]);
                if (!expected.Contains(export)) continue;
                int index = Short(symbol + 6);
                Require(image[symbol + 4] == (data ? 0x11 : 0x12) && (image[symbol + 5] & 3) == 0 &&
                    index > 0 && index < count, "Wrong type, visibility or definition of " + export);
                int code = table + index * 64;
                ulong start = Long(code + 16), address = Long(symbol + 8);
                var (_, bytes) = Bounds(code);
                ulong flags = Long(code + 8) & 7;
                Require((data ? flags is 2 or 3 : flags == 6) && address >= start && address - start < (ulong)bytes &&
                    Long(symbol + 16) <= (ulong)bytes - (address - start) && (!data || Long(symbol + 16) > 0),
                    "Invalid code or data section for " + export);
                Require(found.Add(export), "Duplicate native entry point: " + export);
            }
        }
        Require(found.Count == expected.Count, "Missing native entry points: " + string.Join(", ", expected.Except(found)));

        ushort Short(int pos) => BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(pos));
        uint Word(int pos) => BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(pos));
        ulong Long(int pos) => BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(pos));
        (int Offset, int Size) Bounds(int section)
        {
            int offset = checked((int)Long(section + 24)), size = checked((int)Long(section + 32));
            Require(offset <= image.Length - size, "Native section outside ELF.");
            return (offset, size);
        }
    }
}
