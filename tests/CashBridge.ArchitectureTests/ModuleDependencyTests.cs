using System.Reflection;
using CashBridge.SharedKernel.Events;

namespace CashBridge.ArchitectureTests;

public sealed class ModuleDependencyTests
{
    /// <summary>Which modules a module may use. A new direction is an architecture decision and must not create a cycle.</summary>
    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        ["Participants"] = [],
        ["Devices"] = ["Participants"],
        ["Providers"] = ["Participants"],
        ["Sessions"] = ["Participants", "Devices"],
        ["Transactions"] = ["Participants", "Devices", "Providers", "Sessions"],
        ["Ledger"] = ["Participants", "Transactions"],
        ["Settlement"] = ["Participants", "Transactions", "Ledger"],
        ["Reconciliation"] = ["Participants", "Devices", "Providers", "Transactions", "Ledger"],
        ["Notifications"] = ["Participants", "Transactions"],
    };

    public static TheoryData<string> Modules => [.. Solution.ModuleNames];

    [Theory]
    [MemberData(nameof(Modules))]
    public void Module_usesOtherModules_onlyInAllowedDirections(string module)
    {
        // References of the compiled code. A project file also passes on the references of referenced projects.
        var used = Solution.LoadModule(module).GetReferencedAssemblies()
            .Select(reference => reference.Name!)
            .Intersect(Solution.ModuleNames);

        used.Except(Allowed[module["CashBridge.".Length..]].Select(name => $"CashBridge.{name}")).ShouldBeEmpty();
    }

    /// <summary>Events stay in the outbox and reach every module, so secrets and customer data do not belong there.</summary>
    [Theory]
    [MemberData(nameof(Modules))]
    public void Event_declaredByModule_carriesNoSecretsOrCustomerData(string module)
    {
        string[] forbidden = ["token", "secret", "password", "customerref", "claimkey"];

        var suspicious = Solution.LoadModule(module).GetTypes()
            .Where(type => type.IsAssignableTo(typeof(IIntegrationEvent)))
            .SelectMany(type => type.GetProperties(), (type, property) => $"{type.Name}.{property.Name}")
            .Where(name => forbidden.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)));

        suspicious.ShouldBeEmpty();
    }

    [Fact]
    public void NamesStoredInDatabase_ofEventsAndHandlers_areUniqueInThePlatform()
    {
        var types = Solution.ModuleNames.SelectMany(module => Solution.LoadModule(module).GetTypes()).ToList();
        var events = types.Select(type => type.GetCustomAttribute<EventNameAttribute>()?.Name).OfType<string>().ToList();
        var handlers = types.Select(type => type.GetCustomAttribute<EventHandlerNameAttribute>()?.Name).OfType<string>().ToList();

        events.ShouldNotBeEmpty();
        events.ShouldBeUnique();
        handlers.ShouldNotBeEmpty();
        handlers.ShouldBeUnique();
    }

    [Fact]
    public void Transactions_usesSessions_soTheRulesSeeRealReferences() =>
        Solution.LoadModule("CashBridge.Transactions").GetReferencedAssemblies()
            .ShouldContain(reference => reference.Name == "CashBridge.Sessions");
}
