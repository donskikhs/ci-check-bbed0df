using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Donskikh.App.Tests;

/// <summary>0.19.11: поток с пониженным приоритетом задерживает сборку мусора, а с ней и звук (см. BackgroundThreads).</summary>
public class BackgroundThreadsTests
{
    [Fact]
    public void NoThreadRunsBelowNormalPriority()
    {
        var src = Path.Combine(Here(), "..", "..", "src");
        Assert.SkipUnless(Directory.Exists(src), "нет исходников рядом с тестами");
        var bad = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"ThreadPriority\.(Lowest|BelowNormal)"))
            .Select(Path.GetFileName).ToList();
        Assert.Empty(bad);
    }

    private static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
