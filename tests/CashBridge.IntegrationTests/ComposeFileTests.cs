using CashBridge.IntegrationTests.Infrastructure;

namespace CashBridge.IntegrationTests;

public sealed class ComposeFileTests
{
    [Fact]
    public void ComposeDatabase_compared_usesTheSameImageAsTests()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "compose.yaml")))
        {
            directory = directory.Parent;
        }

        directory.ShouldNotBeNull("compose.yaml was not found above the test output");
        var postgresImages = File.ReadLines(Path.Combine(directory.FullName, "compose.yaml"))
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("image: postgres:", StringComparison.Ordinal));

        postgresImages.ShouldBe([$"image: {PostgresFixture.Image}"]);
    }
}
