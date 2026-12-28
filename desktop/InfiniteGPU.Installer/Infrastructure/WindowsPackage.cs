using System.Globalization;
using System.Security.Cryptography;
using InfiniteGPU.Installer.Application;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Installer.Infrastructure;

internal sealed class WindowsPackage(Action<Payload, Stream>? onVerifiedFile = null) : IPackageWriter
{
    public void Build(Package package, string destination)
    {
        VisualCppRuntime.Verify(package);
        using var scratch = new Workspace();
        using var database = new MsiDatabase(destination, create: true);
        var tables = PackageTables.Create(package);
        database.Define(scratch.Root, tables);
        database.WriteSummary(Product.Name, Product.Manufacturer);
        foreach (var table in tables) database.Insert(table.Name, table.Rows);
        foreach (var cab in package.Cabinets)
        {
            string file = CabinetFiles.Pack(cab, scratch.Root);
            database.Insert("_Streams", [[cab.Name, new BinarySource(file)]]);
        }
        database.Commit();
    }

    public void Verify(Package package, string msi, string? previous)
    {
        VisualCppRuntime.Verify(package);
        if (previous != null) VerifyPrevious(previous, package);
        using var scratch = new Workspace();
        using var database = new MsiDatabase(msi);
        if (database.Summary(7) != "x64;1033" || database.Summary(14) != "500" || database.Summary(15) != "2" ||
            !Guid.TryParse(database.Summary(9), out var id) || id == Guid.Parse(package.ProductCode))
            throw new InvalidDataException("Invalid package architecture, compression or installer version.");

        var tables = PackageTables.Create(package);
        var names = database.Rows("_Tables", "Name").Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
        if (!names.SetEquals(tables.Select(table => table.Name)))
            throw new InvalidDataException($"Unexpected MSI schema. Found {string.Join(", ", names.Order())}.");
        var streams = database.Rows("_Streams", "Name").Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
        var expectedStreams = package.Cabinets.Select(c => c.Name)
            .Append("Icon." + Product.IconId).Append("\u0005SummaryInformation");
        if (!streams.SetEquals(expectedStreams)) throw new InvalidDataException("Unexpected embedded MSI streams.");
        foreach (var table in tables) VerifyRows(database, table);

        string icon = Path.Combine(scratch.Root, "app.ico");
        database.Extract("Icon", Product.IconId, icon, package.Icon.Size);
        using (var stream = File.OpenRead(icon))
            if (Convert.ToHexString(SHA256.HashData(stream)) != package.Icon.Sha256)
                throw new InvalidDataException("The MSI icon differs from the published icon.");
        foreach (var cabinet in package.Cabinets)
        {
            string path = Path.Combine(scratch.Root, cabinet.Name);
            database.Extract("_Streams", cabinet.Name, path, int.MaxValue);
            CabinetFiles.Verify(path, cabinet, scratch.Root, onVerifiedFile);
            File.Delete(path);
        }
    }

    private static void VerifyRows(MsiDatabase database, Table expected)
    {
        string[] columns = expected.Name == "Icon" ? ["Name"] : expected.Columns;
        var rows = database.Rows(expected.Name, columns)
            .Select(row => string.Join('\t', row)).ToHashSet(StringComparer.Ordinal);
        foreach (var values in expected.Rows)
        {
            string key = string.Join('\t', values.Take(columns.Length)
                .Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)));
            if (!rows.Remove(key))
                throw new InvalidDataException($"Incorrect or missing MSI row in {expected.Name}. {values[0]}");
        }
        if (rows.Count != 0) throw new InvalidDataException($"Unexpected MSI rows in {expected.Name}.");
    }

    private static void VerifyPrevious(string path, Package package)
    {
        using var previous = new MsiDatabase(path);
        var values = previous.Rows("Property", "Property", "Value").ToDictionary(r => r[0], r => r[1]);
        if (values.GetValueOrDefault("UpgradeCode") != Product.UpgradeCode ||
            values.GetValueOrDefault("Manufacturer") != Product.Manufacturer ||
            values.GetValueOrDefault("ProductName") != Product.Name ||
            values.GetValueOrDefault("ALLUSERS") != "1" ||
            values.GetValueOrDefault("ProductLanguage") != Product.Locale ||
            previous.Summary(7) != "x64;1033" ||
            !Guid.TryParse(values.GetValueOrDefault("ProductCode"), out var id) || id == Guid.Parse(package.ProductCode) ||
            !Version.TryParse(values.GetValueOrDefault("ProductVersion"), out var version) || version.Build < 0)
            throw new InvalidDataException("The previous MSI is not a compatible InfiniteGPU x64 installation.");
        Product.ValidateVersion(version);
        Product.ValidateVersion(package.Version, version);
        var directories = previous.Rows("Directory", "Directory", "Directory_Parent", "DefaultDir")
            .ToDictionary(r => r[0], r => (Parent: r[1], Name: r[2].Split('|')[^1]));
        if (directories.GetValueOrDefault(Product.InstallFolder) != ("ManufacturerFolder", Product.Name) ||
            directories.GetValueOrDefault("ManufacturerFolder") != ("ProgramFiles64Folder", Product.Manufacturer) ||
            !previous.Rows("Feature", "Feature").Any(r => r[0] == Product.Feature) ||
            !previous.Rows("Registry", "Root", "Key", "Name").Any(r =>
                r[0] == "0" && r[1] == "infinitegpu" && r[2] == "URL Protocol"))
            throw new InvalidDataException("The previous MSI has a different install path, feature or URL handler.");
        var shortcuts = previous.Rows("Shortcut", "Directory_", "Name")
            .Where(s => s[1].Split('|')[^1] == Product.Name).Select(s => s[0]).ToHashSet(StringComparer.Ordinal);
        if (!shortcuts.SetEquals(["DesktopFolder", "ProgramMenuFolder"]))
            throw new InvalidDataException("The previous MSI has different shortcut locations.");
    }
}
