namespace CashBridge.ArchitectureTests;

/// <summary>
/// Ordinary code for which the compiler emits helper types with the same names in every assembly.
/// </summary>
internal static class CompilerGeneratedSamples
{
    public static int[] ArrayData() => [1, 2, 3, 4, 5, 6, 7, 8, 9];

    public static object AnonymousType(int id) => new { Id = id };

    public static IReadOnlyList<int> ReadOnlyList(int first) => [first, 2, 3];
}
