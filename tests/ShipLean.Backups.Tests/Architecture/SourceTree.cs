using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ShipLean.Backups.Tests.Architecture;

// Reads the source of the package, not its build.
internal static partial class SourceTree
{
    public static string PackageFolder([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "..", "src", "ShipLean.Backups"));

    public static IReadOnlyList<string> Files(string folder, string pattern) =>
        Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .ToList();

    // "file:line" for each line of code that matches. Comment lines, and the namespace and using lines that have to
    // spell the package's own name, don't count.
    public static IReadOnlyList<string> CodeLines(string folder, Regex pattern) =>
        Files(folder, "*.cs")
            .SelectMany(file => File.ReadLines(file)
                .Select((line, index) => (Line: line.Trim(), Where: $"{Path.GetFileName(file)}:{index + 1}"))
                .Where(x => !x.Line.StartsWith("//", StringComparison.Ordinal) && !OwnNamespace().IsMatch(x.Line))
                .Where(x => pattern.IsMatch(x.Line))
                .Select(x => x.Where))
            .ToList();

    [GeneratedRegex(@"^(global\s+)?(namespace|using(\s+static)?)\s+ShipLean\.Backups(\.\w+)*\s*[;{]?$", RegexOptions.None, 1000)]
    private static partial Regex OwnNamespace();
}
