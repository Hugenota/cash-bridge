using System.Reflection;
using System.Text.Json;

namespace CashBridge.ArchitectureTests;

/// <summary>Finds projects on disk, so the rules cover new modules and simulators automatically.</summary>
internal static class Solution
{
    public static string Root { get; } = FindRoot();

    public static IReadOnlyList<string> ModuleNames { get; } = ProjectNamesIn("src/Modules");

    public static IReadOnlyList<string> SimulatorNames { get; } = ProjectNamesIn("simulators");

    public static Assembly LoadModule(string moduleName) => Assembly.Load(moduleName);

    /// <summary>
    /// Returns all direct and transitive project references as NuGet resolved them. This also sees references
    /// that the compiler drops as unused and references that come from imported props files.
    /// </summary>
    public static IReadOnlyList<string> ProjectReferencesOf(string projectDirectory)
    {
        var assetsPath = Path.Combine(Root, projectDirectory, "obj", "project.assets.json");
        using var assets = JsonDocument.Parse(File.ReadAllText(assetsPath));

        return assets.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(library => library.Value.GetProperty("type").GetString() == "project")
            .Select(library => library.Name.Split('/')[0])
            .ToList();
    }

    private static List<string> ProjectNamesIn(string directory) =>
        Directory.EnumerateFiles(Path.Combine(Root, directory), "*.csproj", SearchOption.AllDirectories)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Order(StringComparer.Ordinal)
            .ToList();

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CashBridge.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("CashBridge.slnx was not found above the test output.");
    }
}
