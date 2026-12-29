namespace CashBridge.ArchitectureTests;

public sealed class ProjectReferenceTests
{
    public static TheoryData<string> Simulators => [.. Solution.SimulatorNames];

    [Theory]
    [MemberData(nameof(Simulators))]
    public void Simulator_referencesProjects_neverModules(string simulator) =>
        Solution.ProjectReferencesOf($"simulators/{simulator}").Intersect(Solution.ModuleNames).ShouldBeEmpty();

    [Fact]
    public void BackOffice_referencesProjects_neverModules() =>
        Solution.ProjectReferencesOf("src/CashBridge.BackOffice").Intersect(Solution.ModuleNames).ShouldBeEmpty();

    [Fact]
    public void SharedKernel_referencesProjects_none() =>
        Solution.ProjectReferencesOf("src/CashBridge.SharedKernel").ShouldBeEmpty();
}
