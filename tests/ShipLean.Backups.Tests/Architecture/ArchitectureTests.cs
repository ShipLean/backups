using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ShipLean.Backups.Tests.Architecture;

public partial class ArchitectureTests
{
    [Test]
    public void PackageSource_WhenScanned_ShouldNameNoProduct()
    {
        var folder = SourceTree.PackageFolder();

        SourceTree.Files(folder, "*.cs").ShouldNotBeEmpty();
        SourceTree.CodeLines(folder, ProductName()).ShouldBeEmpty();
    }

    [Test]
    public void Scan_WhenANameIsPresent_ShouldReportIt()
    {
        var folder = Directory.CreateTempSubdirectory("backups-scan-");
        try
        {
            File.WriteAllLines(Path.Combine(folder.FullName, "Named.cs"),
            [
                "using ShipLean.Backups.Registration;",
                "namespace ShipLean.Backups;",
                "// A comment may say shiplean.",
                "const string Meter = \"ShipLean\";",
                "const string Prefix = \"SHIPLEAN_BACKUP_\";",
            ]);

            SourceTree.CodeLines(folder.FullName, ProductName()).ShouldBe(["Named.cs:4", "Named.cs:5"]);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public void PackageSource_WhenScanned_ShouldUseNoPeriodicTimer()
    {
        var folder = SourceTree.PackageFolder();

        SourceTree.CodeLines(folder, new Regex("AddSingleton", RegexOptions.None, TimeSpan.FromSeconds(1))).ShouldNotBeEmpty();
        SourceTree.CodeLines(folder, PeriodicTimerUse()).ShouldBeEmpty();
    }

    [Test]
    public void PackageProject_WhenRead_ShouldReferenceNoWebOrOrmLibrary()
    {
        var folder = SourceTree.PackageFolder();
        var references = SourceTree.Files(folder, "*.csproj")
            .SelectMany(file => XDocument.Load(file).Descendants())
            .Where(element => element.Name.LocalName is "PackageReference" or "FrameworkReference" or "ProjectReference")
            .Select(element => element.Attribute("Include")!.Value)
            .ToList();

        references.ShouldContain("Npgsql");
        references.ShouldNotContain(reference => BannedLibrary().IsMatch(reference));
        SourceTree.CodeLines(folder, BannedUsing()).ShouldBeEmpty();
    }

    [GeneratedRegex("shiplean", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ProductName();

    [GeneratedRegex(@"\bPeriodicTimer\b", RegexOptions.None, 1000)]
    private static partial Regex PeriodicTimerUse();

    [GeneratedRegex(@"^(Dapper|Microsoft\.EntityFrameworkCore|Microsoft\.AspNetCore)", RegexOptions.None, 1000)]
    private static partial Regex BannedLibrary();

    [GeneratedRegex(@"^(global\s+)?using\s+(static\s+)?(Dapper|Microsoft\.EntityFrameworkCore|Microsoft\.AspNetCore)\b", RegexOptions.None, 1000)]
    private static partial Regex BannedUsing();
}
