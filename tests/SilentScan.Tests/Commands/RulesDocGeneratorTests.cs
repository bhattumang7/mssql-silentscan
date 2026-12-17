using SilentScan.Cli.Commands;

namespace SilentScan.Tests.Commands;

public sealed class RulesDocGeneratorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"silentscan-rules-doc-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void WriteAll_RegeneratedAgainstRepoRoot_MatchesCommittedDocs()
    {
        var repoRoot = FindRepoRoot() ?? throw new InvalidOperationException("Could not locate repo root from test output directory.");
        var tempIndexPath = Path.Combine(_tempDir, "rules.md");
        var tempRulesDir = Path.Combine(_tempDir, "rules");

        RulesDocGenerator.WriteAll(repoRoot, tempIndexPath, tempRulesDir);

        var committedIndexPath = Path.Combine(repoRoot, "docs", "rules.md");
        var committedRulesDir = Path.Combine(repoRoot, "docs", "rules");

        Assert.Equal(File.ReadAllText(committedIndexPath), File.ReadAllText(tempIndexPath));

        var expectedFiles = Directory.GetFiles(committedRulesDir, "*.md").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToList();
        var actualFiles = Directory.GetFiles(tempRulesDir, "*.md").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToList();
        Assert.Equal(expectedFiles, actualFiles);

        foreach (var fileName in expectedFiles)
        {
            Assert.Equal(
                File.ReadAllText(Path.Combine(committedRulesDir, fileName!)),
                File.ReadAllText(Path.Combine(tempRulesDir, fileName!)));
        }
    }

    [Fact]
    public void WriteAll_OrphanedPageInRulesDir_IsPruned()
    {
        var repoRoot = FindRepoRoot() ?? throw new InvalidOperationException("Could not locate repo root from test output directory.");
        var tempIndexPath = Path.Combine(_tempDir, "rules.md");
        var tempRulesDir = Path.Combine(_tempDir, "rules");
        Directory.CreateDirectory(tempRulesDir);
        var orphanPath = Path.Combine(tempRulesDir, "no-longer-a-real-rule.md");
        File.WriteAllText(orphanPath, "stale");

        var prunedCount = RulesDocGenerator.WriteAll(repoRoot, tempIndexPath, tempRulesDir);

        Assert.Equal(1, prunedCount);
        Assert.False(File.Exists(orphanPath));
    }

    [Fact]
    public void LandingPage_StatesTheCatalogRuleCount()
    {
        var repoRoot = FindRepoRoot() ?? throw new InvalidOperationException("Could not locate repo root from test output directory.");
        var landing = File.ReadAllText(Path.Combine(repoRoot, "docs", "index.md"));

        Assert.Contains($"{SilentScan.Core.Reporting.RuleCatalog.BaseRules.Count} rules in", landing, StringComparison.Ordinal);
        Assert.Contains($"| {SilentScan.Core.Reporting.RuleCatalog.BaseRules.Count} | rules, one schema |", landing, StringComparison.Ordinal);
    }

    [Fact]
    public void LandingPage_LinksEveryCatalogFamilySection()
    {
        var repoRoot = FindRepoRoot() ?? throw new InvalidOperationException("Could not locate repo root from test output directory.");
        var landing = File.ReadAllText(Path.Combine(repoRoot, "docs", "index.md"));

        foreach (var family in SilentScan.Core.Reporting.RuleFamilies.All)
        {
            Assert.Contains($"](rules.md#{family.Slug})", landing, StringComparison.Ordinal);
        }

        Assert.Equal(SilentScan.Core.Reporting.RuleFamilies.All.Count, landing.Split("](rules.md#").Length - 1);
    }

    [Fact]
    public void WriteAll_IndexInsideRulesDir_IsNotPruned()
    {
        var repoRoot = FindRepoRoot() ?? throw new InvalidOperationException("Could not locate repo root from test output directory.");
        var indexPath = Path.Combine(_tempDir, "rules.md");

        RulesDocGenerator.WriteAll(repoRoot, indexPath, _tempDir);

        Assert.True(File.Exists(indexPath));
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SilentScan.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
