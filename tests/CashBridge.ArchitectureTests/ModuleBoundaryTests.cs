using Mono.Cecil;
using NetArchTest.Rules;

namespace CashBridge.ArchitectureTests;

public sealed class ModuleBoundaryTests
{
    public static TheoryData<string> Modules => [.. Solution.ModuleNames];

    [Theory]
    [MemberData(nameof(Modules))]
    public void Module_usesAnotherModule_onlyThroughContracts(string module)
    {
        var forbiddenTypes = Solution.ModuleNames
            .Where(other => other != module)
            .SelectMany(other => Solution.LoadModule(other).GetTypes()
                .Where(type => !IsContract(type, other))
                .Select(type => type.FullName!))
            .ToArray();
        forbiddenTypes.ShouldNotBeEmpty();

        var result = Types.InAssembly(Solution.LoadModule(module))
            .ShouldNot()
            .HaveDependencyOnAny(forbiddenTypes)
            .GetResult();

        result.FailingTypes.Select(type => type.FullName).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void Module_exposesPublicTypes_onlyInContracts(string module)
    {
        var registrationClass = $"{module}.{ShortName(module)}Module";

        var leakedTypes = Solution.LoadModule(module).GetExportedTypes()
            .Where(type => !IsContract(type, module) && type.FullName != registrationClass)
            .Select(type => type.FullName);

        leakedTypes.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void Host_starts_registersModuleServicesAndEndpoints(string module)
    {
        using var host = ModuleDefinition.ReadModule(Path.Combine(AppContext.BaseDirectory, "CashBridge.Api.dll"));

        var calledMethods = host.GetMemberReferences()
            .Where(member => member.DeclaringType.FullName == $"{module}.{ShortName(module)}Module")
            .Select(member => member.Name);

        calledMethods.ShouldBe([$"Add{ShortName(module)}Module", $"Map{ShortName(module)}Endpoints"], ignoreOrder: true);
    }

    private static bool IsContract(Type type, string module) =>
        type.Namespace is { } ns
        && (ns == $"{module}.Contracts" || ns.StartsWith($"{module}.Contracts.", StringComparison.Ordinal));

    private static string ShortName(string module) => module["CashBridge.".Length..];
}
