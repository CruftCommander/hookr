namespace HookR.Core;

/// <summary>
/// Identifies the library. A placeholder from card M1-01 so the assembly has executable lines
/// and one branch for the coverage gate to measure; later cards add the real ports.
/// </summary>
public static class HookRInfo
{
    /// <summary>The product name.</summary>
    public const string Name = "HookR";

    /// <summary>SCRATCH (M1-01 acceptance): an ASP.NET Core dependency the architecture test must reject.</summary>
    public static readonly Microsoft.AspNetCore.Http.HttpContext? ScratchContext;

    /// <summary>Returns the product name, followed by <paramref name="version"/> when one is given.</summary>
    /// <param name="version">A version string such as <c>0.1.0</c>, or null or blank for none.</param>
    public static string Describe(string? version) =>
        string.IsNullOrWhiteSpace(version) ? Name : $"{Name} {version}";
}
