using System.CodeDom.Compiler;
using System.Reflection;
using System.Runtime.CompilerServices;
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
            .SelectMany(other => HiddenTypes(Solution.LoadModule(other), other))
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
    public void Module_declaresTypes_onlyInItsOwnNamespace(string module) =>
        MisplacedTypes(Solution.LoadModule(module), module).ShouldBeEmpty();

    [Fact]
    public void CompilerGeneratedTypes_sharedByName_areNotTreatedAsModuleTypes()
    {
        const string module = "CashBridge.ArchitectureTests";
        var assembly = typeof(CompilerGeneratedSamples).Assembly;
        assembly.GetTypes().ShouldContain(type => type.Namespace == null, "the samples no longer produce shared types");

        var hiddenTypes = HiddenTypes(assembly, module).ToList();

        hiddenTypes.ShouldContain(typeof(CompilerGeneratedSamples).FullName!);
        hiddenTypes.ShouldAllBe(name => name.StartsWith($"{module}.", StringComparison.Ordinal));
    }

    [Fact]
    public void SourceGeneratedTypes_outsideModuleNamespace_areNotReportedAsMisplaced()
    {
        var assembly = typeof(CompilerGeneratedSamples).Assembly;
        const string generatedNamespace = "System.Text.RegularExpressions.Generated";
        assembly.GetTypes().ShouldContain(type => type.Namespace == generatedNamespace, "the sample no longer produces such types");

        MisplacedTypes(assembly, "CashBridge.ArchitectureTests")
            .ShouldNotContain(name => name.StartsWith(generatedNamespace, StringComparison.Ordinal));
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

    // The namespace condition skips compiler-generated types that have the same name in every assembly.
    private static IEnumerable<string> HiddenTypes(Assembly assembly, string module) =>
        assembly.GetTypes()
            .Where(type => IsInNamespace(type, module) && !IsContract(type, module))
            .Select(type => type.FullName!);

    private static IEnumerable<string> MisplacedTypes(Assembly assembly, string module) =>
        assembly.GetTypes()
            .Where(type => !IsInNamespace(type, module) && !IsGenerated(type))
            .Select(type => type.FullName!);

    private static bool IsContract(Type type, string module) => IsInNamespace(type, $"{module}.Contracts");

    private static bool IsInNamespace(Type type, string parent) =>
        type.Namespace is { } ns && (ns == parent || ns.StartsWith($"{parent}.", StringComparison.Ordinal));

    // A type nested in a generated one, such as a static array layout, does not carry the attribute itself.
    private static bool IsGenerated(Type type) =>
        type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
        || type.IsDefined(typeof(GeneratedCodeAttribute), inherit: false)
        || (type.DeclaringType is { } declaringType && IsGenerated(declaringType));

    private static string ShortName(string module) => module["CashBridge.".Length..];
}
