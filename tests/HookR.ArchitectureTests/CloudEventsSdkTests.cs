using System.Reflection;
using NetArchTest.Rules;
using Shouldly;

namespace HookR.ArchitectureTests;

/// <summary>
/// HookR owns its CloudEvents envelope (Jeff's decision, December 13, 2026; card M3c-03). The CloudEvents SDK is a test
/// dependency only, an independent check that the envelope matches CloudEvents 1.0, so no shipped assembly may use it.
/// </summary>
public class CloudEventsSdkTests
{
    private const string Sdk = "CloudNative.CloudEvents";

    public static TheoryData<string> ShippedAssemblies() => new(ShippedAssemblyNames());

    [Fact]
    public void Every_src_project_is_checked() =>
        ShippedAssemblyNames().ShouldBe(
            ["HookR.AspNetCore", "HookR.Core", "HookR.Host", "HookR.Sinks.Aws", "HookR.Sinks.Http", "HookR.Storage.Postgres", "HookR.Storage.SqlServer", "HookR.Verifiers"]);

    private static string[] ShippedAssemblyNames() =>
        Directory.EnumerateFiles(AppContext.BaseDirectory, "HookR.*.dll")
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Where(name => !name.EndsWith("Tests", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

    [Theory]
    [MemberData(nameof(ShippedAssemblies))]
    public void No_shipped_assembly_depends_on_the_CloudEvents_SDK(string assemblyName)
    {
        var assembly = Assembly.Load(assemblyName);

        var result = Types.InAssembly(assembly).ShouldNot().HaveDependencyOn(Sdk).GetResult();

        result.IsSuccessful.ShouldBeTrue($"{assemblyName} uses the CloudEvents SDK in: {string.Join(", ", result.FailingTypeNames ?? [])}");
        assembly.GetReferencedAssemblies().Select(reference => reference.Name).ShouldNotContain(Sdk);
    }
}
