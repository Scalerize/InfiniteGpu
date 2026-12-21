using System.Globalization;
using System.Text;
using static InfiniteGPU.Installer.Infrastructure.MsiNative;

namespace InfiniteGPU.Installer.Infrastructure;

internal sealed record BinarySource(string File);

internal sealed class MsiDatabase : IDisposable
{
    private readonly MsiHandle _database;

    public MsiDatabase(string path, bool create = false)
    {
        if (create && File.Exists(path)) throw new IOException("An MSI already exists at the requested destination.");
        Check(MsiOpenDatabase(path, create ? 3 : 0, out uint handle), $"Opening {path}");
        _database = new MsiHandle(handle);
    }

    public void Dispose() => _database.Dispose();

    public void Commit() => Check(MsiDatabaseCommit(_database.Id), "Saving MSI database");

    public void Define(string scratch, IEnumerable<Table> tables)
    {
        // Schema imports contain only ASCII. Actual values are supplied through the wide-string API.
        Import(scratch, "CodePage", "\r\n\r\n65001\t_ForceCodepage\r\n");
        foreach (var table in tables)
        {
            string schema = string.Join('\t', table.Columns) + "\r\n" + string.Join('\t', table.Types)
                + "\r\n" + table.Name + "\t" + string.Join('\t', table.Keys) + "\r\n";
            Import(scratch, table.Name, schema);
        }
    }

    private void Import(string scratch, string name, string content)
    {
        string file = name + ".idt";
        File.WriteAllText(Path.Combine(scratch, file), content, Encoding.ASCII);
        Check(MsiDatabaseImport(_database.Id, scratch, file), $"Creating {name}");
    }

    public void Insert(string name, IEnumerable<object?[]> rows)
    {
        using var view = Select("*", name);
        foreach (var cells in rows)
        {
            using var record = new MsiHandle(MsiCreateRecord((uint)cells.Length));
            for (int i = 0; i < cells.Length; i++)
            {
                uint field = (uint)i + 1;
                uint result = cells[i] switch
                {
                    null => 0u,
                    string value => MsiRecordSetString(record.Id, field, value),
                    int value => MsiRecordSetInteger(record.Id, field, value),
                    BinarySource stream => MsiRecordSetStream(record.Id, field, stream.File),
                    _ => throw new InvalidDataException($"Unsupported field type in {name}.")
                };
                Check(result, $"Preparing {name} field {field}");
            }
            Check(MsiViewModify(view.Id, 1, record.Id), $"Inserting {name} row {cells[0]}");
        }
    }

    public IEnumerable<string[]> Rows(string table, params string[] columns)
    {
        using var view = Select(string.Join(',', columns.Select(column => $"`{column}`")), table);
        while (Fetch(view.Id) is { } record)
        {
            using (record)
            {
                var fields = new string[columns.Length];
                for (int i = 0; i < fields.Length; i++) fields[i] = Read(record.Id, (uint)i + 1);
                yield return fields;
            }
        }
    }

    public void Extract(string table, string key, string destination, long limit)
    {
        using var view = Select("`Name`,`Data`", table, key);
        using var record = Fetch(view.Id) ?? throw new InvalidDataException($"Missing {table} stream {key}.");
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        byte[] buffer = new byte[128 * 1024];
        while (true)
        {
            uint length = (uint)buffer.Length;
            Check(MsiRecordReadStream(record.Id, 2, buffer, ref length), $"Reading {key}");
            if (length == 0) break;
            if (output.Length + length > limit) throw new InvalidDataException($"Oversized {key} stream.");
            output.Write(buffer, 0, (int)length);
        }
        if (output.Length == 0) throw new InvalidDataException($"Empty {table} stream {key}.");
    }

    private MsiHandle Select(string fields, string table, string? name = null)
    {
        string query = $"SELECT {fields} FROM `{table}`" + (name is null ? "" : " WHERE `Name` = ?");
        Check(MsiDatabaseOpenView(_database.Id, query, out uint view), $"Reading {table}");
        var result = new MsiHandle(view);
        try
        {
            using var parameters = name is null ? null : new MsiHandle(MsiCreateRecord(1));
            if (parameters != null) Check(MsiRecordSetString(parameters.Id, 1, name!), $"Selecting {name}");
            Check(MsiViewExecute(view, parameters?.Id ?? 0), $"Selecting {table}");
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static MsiHandle? Fetch(uint view)
    {
        uint result = MsiViewFetch(view, out uint row);
        if (result == 259) return null;
        Check(result, "Reading MSI row");
        return new MsiHandle(row);
    }

    private static string Read(uint record, uint field)
    {
        var buffer = new StringBuilder(512);
        uint capacity = (uint)buffer.Capacity;
        var result = MsiRecordGetString(record, field, buffer, ref capacity);
        if (result == 234 && capacity <= 65535)
        {
            capacity++;
            buffer.EnsureCapacity((int)capacity);
            result = MsiRecordGetString(record, field, buffer, ref capacity);
        }
        Check(result, $"Reading field {field}");
        return buffer.ToString();
    }

    public void WriteSummary(string name, string manufacturer)
    {
        Check(MsiGetSummaryInformation(_database.Id, null, 16, out uint id), "Creating MSI summary");
        using var summary = new MsiHandle(id);
        Integer(1, 1252, 2); // ANSI metadata. File names live in the UTF-8 database.
        Text(2, "Installation Database");
        Text(3, name);
        Text(4, manufacturer);
        Text(5, "Installer");
        Text(6, $"Windows x64 installer for {name}");
        Text(7, "x64;1033");
        Text(9, Guid.NewGuid().ToString("B").ToUpperInvariant());
        Integer(14, 500);
        Integer(15, 2); // compressed, long file names, elevated per-machine
        Integer(16, 0);
        Text(18, "InfiniteGPU.Installer");
        Integer(19, 2);
        Check(MsiSummaryInfoPersist(id), "Saving summary");
        return;

        void Integer(uint key, int value, uint type = 3) =>
            Check(MsiSummaryInfoSetProperty(id, key, type, value, 0, null), $"Writing summary field {key}");
        void Text(uint key, string value) =>
            Check(MsiSummaryInfoSetProperty(id, key, 30, 0, 0, value), $"Writing summary field {key}");
    }

    public string Summary(uint property)
    {
        Check(MsiGetSummaryInformation(_database.Id, null, 0, out uint id), "Opening MSI summary");
        using var summary = new MsiHandle(id);
        var text = new StringBuilder(512);
        uint count = (uint)text.Capacity;
        Check(MsiSummaryInfoGetProperty(id, property, out uint type, out int number, 0, text, ref count),
            $"Reading summary property {property}");
        return type is 2 or 3 ? number.ToString(CultureInfo.InvariantCulture) : text.ToString();
    }
}
