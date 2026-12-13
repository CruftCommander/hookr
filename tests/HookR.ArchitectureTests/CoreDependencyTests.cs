using System.Reflection;
using HookR.Core;
using NetArchTest.Rules;
using Shouldly;

namespace HookR.ArchitectureTests;

/// <summary>
/// HookR.Core is the inner ring: it holds the envelope, the ports, and the state machine, and depends
/// on no other HookR project and on no web, ORM, database, or AWS package (CLAUDE.md, Architecture boundaries).
/// </summary>
public class CoreDependencyTests
{
    // Prefixes NetArchTest matches against every type HookR.Core references.
    private static readonly string[] ForbiddenFrameworkNamespaces =
    [
        "Microsoft.AspNetCore",
        "Microsoft.EntityFrameworkCore",
        "Npgsql",
        "Microsoft.Data.SqlClient",
        "Amazon",
    ];

    private static readonly Assembly Core = typeof(HookRInfo).Assembly;

    [Fact]
    public void Core_depends_on_no_web_orm_database_or_aws_namespace()
    {
        var result = Types.InAssembly(Core)
            .ShouldNot()
            .HaveDependencyOnAny(ForbiddenFrameworkNamespaces)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Describe(result));
    }

    [Fact]
    public void Core_depends_on_no_other_HookR_assembly()
    {
        // Every HookR.*.dll beside this test assembly, so a project added later is covered
        // as soon as this test project references it, without editing the rule.
        var otherHookRAssemblies = OtherHookRAssemblyNames();
        otherHookRAssemblies.ShouldNotBeEmpty("the test output should hold at least this test assembly");

        var result = Types.InAssembly(Core)
            .ShouldNot()
            .HaveDependencyOnAny(otherHookRAssemblies)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Describe(result));

        Core.GetReferencedAssemblies()
            .Select(reference => reference.Name)
            .Where(name => name is not null && name.StartsWith("HookR.", StringComparison.Ordinal))
            .ShouldBeEmpty();
    }

    private static string[] OtherHookRAssemblyNames() =>
        Directory.EnumerateFiles(AppContext.BaseDirectory, "HookR.*.dll")
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Where(name => !string.Equals(name, Core.GetName().Name, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string Describe(NetArchTest.Rules.TestResult result) =>
        result.IsSuccessful
            ? "no violations"
            : "violating types: " + string.Join(", ", result.FailingTypeNames ?? []);
}
