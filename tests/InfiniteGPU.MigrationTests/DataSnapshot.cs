namespace InfiniteGPU.MigrationTests;

/// <summary>
/// Capture the database as it exists at a particular migration, before its mapped CLR types exist.
/// All identifiers are produced by QUOTENAME in our isolated fixture. Values are never logged.
/// </summary>
internal sealed class DataSnapshot
{
    private sealed record Column(string Name, string SqlType, short Bytes, byte Precision, byte Scale,
        bool Nullable, int Ordinal, int Key, string? Collation);

    private sealed class Table(string name)
    {
        internal readonly List<Column> Columns = [];
        internal readonly List<object[]> Rows = [];
        internal string Name { get; } = name;

        internal string Select
        {
            get
            {
                var fields = string.Join(", ", Columns.Select(c => c.Name));
                var keys = Columns.Where(c => c.Key > 0).OrderBy(c => c.Key).ToArray();
                Require(keys.Length > 0);
                return $"SELECT {fields} FROM [dbo].{Name} ORDER BY {string.Join(", ", keys.Select(c => c.Name))};";
            }
        }
    }

    private readonly Dictionary<string, Table> _tables = new(StringComparer.Ordinal);

    internal int Tables => _tables.Count;
    internal int Rows => _tables.Values.Sum(t => t.Rows.Count);
    internal int Cells => _tables.Values.Sum(t => t.Rows.Count * t.Columns.Count);
    internal int RowCount(string table) => _tables[$"[{table}]"].Rows.Count;
    internal bool AllPopulated => _tables.Values.All(t => t.Rows.Count > 0);

    internal static async Task<DataSnapshot> ReadAsync(LocalCatalog db, CancellationToken ct)
    {
        var snapshot = new DataSnapshot();
        await using var connection = await db.ConnectAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT QUOTENAME(t.name), QUOTENAME(c.name), TYPE_NAME(c.user_type_id),
                c.max_length, c.precision, c.scale, c.is_nullable, c.column_id,
                CONVERT(int, COALESCE(ic.key_ordinal, 0)), c.collation_name
            FROM sys.tables AS t
            INNER JOIN sys.columns AS c ON c.object_id = t.object_id
            LEFT JOIN sys.indexes AS ix ON ix.object_id = t.object_id AND ix.is_primary_key = 1
            LEFT JOIN sys.index_columns AS ic ON ic.object_id = ix.object_id AND
                ic.index_id = ix.index_id AND ic.column_id = c.column_id
            WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.is_ms_shipped = 0 AND t.name <> N'__EFMigrationsHistory'
            ORDER BY t.name, c.column_id;
            """;
        await using (var fields = await command.ExecuteReaderAsync(ct))
        {
            while (await fields.ReadAsync(ct))
            {
                var name = fields.GetString(0);
                if (!snapshot._tables.TryGetValue(name, out var table))
                    snapshot._tables.Add(name, table = new Table(name));
                table.Columns.Add(new(fields.GetString(1), fields.GetString(2), fields.GetInt16(3), fields.GetByte(4),
                    fields.GetByte(5), fields.GetBoolean(6), fields.GetInt32(7), fields.GetInt32(8),
                    fields.IsDBNull(9) ? null : fields.GetString(9)));
            }
        }

        Require(snapshot.Tables > 0);
        command.CommandText = string.Join(Environment.NewLine, snapshot._tables.Values.Select(t => t.Select));
        await using var rows = await command.ExecuteReaderAsync(ct);
        var index = 0;
        foreach (var table in snapshot._tables.Values)
        {
            if (index++ > 0) Require(await rows.NextResultAsync(ct));
            Require(rows.FieldCount == table.Columns.Count);
            while (await rows.ReadAsync(ct))
            {
                var values = new object[rows.FieldCount];
                Require(rows.GetValues(values) == rows.FieldCount);
                table.Rows.Add(values);
            }
        }
        Require(!await rows.NextResultAsync(ct));
        return snapshot;
    }

    internal void Validate(DataSnapshot after, bool exact = false)
    {
        if (exact) Require(Tables == after.Tables);
        foreach (var prior in _tables.Values)
        {
            var next = after._tables[prior.Name];
            if (exact) Require(prior.Columns.Count == next.Columns.Count);
            Require(prior.Rows.Count == next.Rows.Count);
            // Permit only a widening decimal conversion. Every historical amount is still compared below.
            var positions = prior.Columns.Select(c => next.Columns.FindIndex(n => n == c || !exact &&
                c.SqlType == "decimal" && c.Precision == 18 && c.Scale is 2 or 6 && n.Precision == 28 && n.Scale == 12 &&
                n == c with { Precision = 28, Scale = 12, Bytes = n.Bytes })).ToArray();
            Require(positions.All(p => p >= 0));
            for (var row = 0; row < prior.Rows.Count; row++)
            for (var field = 0; field < positions.Length; field++)
            {
                var left = prior.Rows[row][field];
                var right = next.Rows[row][positions[field]];
                var equal = (left, right) switch
                {
                    (byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b),
                    (DateTimeOffset a, DateTimeOffset b) => a.EqualsExact(b),
                    _ => Equals(left, right)
                };
                if (!equal) throw new InvalidDataException(
                    $"Value changed in {prior.Name}.{prior.Columns[field].Name} at row position {row}.");
            }
        }
    }
}
