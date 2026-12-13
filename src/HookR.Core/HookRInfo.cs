namespace HookR.Core;

/// <summary>
/// Identifies the library. A placeholder from card M1-01 so the assembly has executable lines
/// and one branch for the coverage gate to measure; later cards add the real ports.
/// </summary>
public static class HookRInfo
{
    /// <summary>The product name.</summary>
    public const string Name = "HookR";

    /// <summary>Returns the product name, followed by <paramref name="version"/> when one is given.</summary>
    /// <param name="version">A version string such as <c>0.1.0</c>, or null or blank for none.</param>
    public static string Describe(string? version) =>
        string.IsNullOrWhiteSpace(version) ? Name : $"{Name} {version}";

    /// <summary>SCRATCH (M1b-01 acceptance): untested on purpose so the coverage gate fails; reverted next.</summary>
    /// <param name="value">Any number.</param>
    public static string Scratch(int value) => value > 0 ? "positive" : "not positive";
}
