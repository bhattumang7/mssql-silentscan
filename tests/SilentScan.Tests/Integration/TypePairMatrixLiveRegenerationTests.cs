using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class TypePairMatrixLiveRegenerationTests
{
    [Fact]
    public Task LiveMatrix_MatchesCheckedInSnapshot_ForEveryProbedCell() => AssertMatchesAsync(SqlServerOptions.LocalDocker);

    [Fact]
    public Task LatestEngineMatrix_MatchesCheckedInSnapshot_ForEveryProbedCell() => AssertMatchesAsync(SqlServerOptions.LocalDockerLatest);

    private static async Task AssertMatchesAsync(SqlServerOptions options)
    {
        var generator = new TypeMatrixGenerator(options);
        var (liveEntries, _) = await generator.GenerateAsync(
            TypeMatrixGenerator.NumericFamily,
            TypeMatrixGenerator.DateTimeFamily,
            TypeMatrixGenerator.StringFamily,
            TypeMatrixGenerator.Collations,
            TypeMatrixGenerator.CrossFamilyOther,
            TypeMatrixGenerator.BinaryFamily);

        var snapshot = TypePairProbeSnapshot.Entries;
        var mismatches = new List<string>();

        foreach (var live in liveEntries)
        {
            var pinned = snapshot.FirstOrDefault(e =>
                e.ColumnCategory == live.ColumnCategory && e.OtherCategory == live.OtherCategory && e.CollationName == live.CollationName);
            if (pinned is null)
            {
                mismatches.Add($"{live.ColumnCategory} vs {live.OtherCategory} (collation {live.CollationName ?? "n/a"}): live oracle probed this cell but it is MISSING from the checked-in snapshot.");
                continue;
            }

            if (pinned != live)
            {
                mismatches.Add($"{live.ColumnCategory} vs {live.OtherCategory} (collation {live.CollationName ?? "n/a"}): checked-in {pinned} vs live {live}.");
            }
        }

        foreach (var pinned in snapshot)
        {
            var stillProbed = liveEntries.Any(e =>
                e.ColumnCategory == pinned.ColumnCategory && e.OtherCategory == pinned.OtherCategory && e.CollationName == pinned.CollationName);
            if (!stillProbed)
            {
                mismatches.Add($"{pinned.ColumnCategory} vs {pinned.OtherCategory} (collation {pinned.CollationName ?? "n/a"}): checked-in cell was NOT reproduced by this run's live probe (family/collation list drifted).");
            }
        }

        Assert.True(mismatches.Count == 0, "TypePairProbes.json has drifted from the live oracle:\n" + string.Join("\n", mismatches));
        Assert.Equal(snapshot.Count, liveEntries.Count);
    }
}
