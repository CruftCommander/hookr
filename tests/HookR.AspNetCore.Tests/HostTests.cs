namespace HookR.AspNetCore.Tests;

/// <summary>
/// Every test class that starts a <c>WebApplicationFactory&lt;Program&gt;</c> host. Program uses top-level statements,
/// so the factory finds its host by listening to a process-wide DiagnosticListener while Program runs, and two hosts
/// starting at once can each catch the other's. One run of the M3c-03 suite saw a startup-failure test receive a
/// validly configured host. Classes in this collection run one at a time and never beside another collection.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HostTests
{
    public const string Name = "Hosts";
}
