namespace Donskikh.Core.Tests;

/// <summary>Тест для части систем: на остальных он числится пропущенным, а не пройденным (W10 №19).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PlatformFactAttribute : FactAttribute
{
    public PlatformFactAttribute(string? only = null, string? except = null) => Skip = Reason(only, except);

    internal static string? Reason(string? only, string? except) =>
        only != null && !OperatingSystem.IsOSPlatform(only) ? $"только {only}"
        : except != null && OperatingSystem.IsOSPlatform(except) ? $"кроме {except}" : null;
}

/// <inheritdoc cref="PlatformFactAttribute"/>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PlatformTheoryAttribute : TheoryAttribute
{
    public PlatformTheoryAttribute(string? only = null, string? except = null) => Skip = PlatformFactAttribute.Reason(only, except);
}
