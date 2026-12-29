using System.Text.RegularExpressions;

namespace CashBridge.ArchitectureTests;

/// <summary>
/// Ordinary code for which the compiler or a source generator emits helper types outside the namespace of the module.
/// </summary>
internal static partial class CompilerGeneratedSamples
{
    public static int[] ArrayData() => [1, 2, 3, 4, 5, 6, 7, 8, 9];

    public static object AnonymousType(int id) => new { Id = id };

    public static IReadOnlyList<int> ReadOnlyList(int first) => [first, 2, 3];

    [GeneratedRegex("^[0-9]{4}$")]
    public static partial Regex SourceGeneratedRegex();
}
