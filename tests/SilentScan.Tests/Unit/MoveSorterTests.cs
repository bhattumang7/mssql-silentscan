using SilentScan.Core.Optimizer.Engine;

namespace SilentScan.Tests.Unit;

public sealed class MoveSorterTests
{
    [Fact]
    public void Sort_TakesTheFirstStrictlyGreatestOfTheRestAndSwaps()
    {
        var moves = new List<(string Name, bool Substitution, int Promise)>
        {
            ("a", false, 1),
            ("b", false, 1),
            ("c", false, 2),
        };

        MoveSorter.Sort(moves, static move => (move.Substitution, move.Promise));

        Assert.Equal(["c", "b", "a"], moves.Select(static move => move.Name));
    }

    [Fact]
    public void Sort_PutsSubstitutionRulesBeforeHigherPromises()
    {
        var moves = new List<(string Name, bool Substitution, int Promise)>
        {
            ("implementation", false, 436),
            ("substitution", true, 1),
        };

        MoveSorter.Sort(moves, static move => (move.Substitution, move.Promise));

        Assert.Equal(["substitution", "implementation"], moves.Select(static move => move.Name));
    }

    [Theory]
    [InlineData(
        "ROJsm:434 ROJhs:436 LOJnl:431 LOJsm:434 LOJhs:436 LookupLeft:432 LookupWhere:432",
        "ROJhs LOJhs LOJsm ROJsm LookupLeft LookupWhere LOJnl")]
    [InlineData(
        "RASJsm:434 RASJhs:436 LASJnl:431 LASJsm:434 LASJhs:436 LookupLeft:435 LookupWhere:435",
        "RASJhs LASJhs LookupLeft LookupWhere RASJsm LASJsm LASJnl")]
    [InlineData(
        "RSJsm:434 RSJhs:436 Remap:1 LSJnl:431 LSJsm:434 LSJhs:436 LookupLeft:432 LookupWhere:432",
        "RSJhs LSJhs LSJsm RSJsm LookupLeft LookupWhere LSJnl Remap")]
    [InlineData(
        "CommutedNl:49 CommutedSm:434 CommutedIdxLookup:435 CommutedLookup:435 Nl:49 Sm:434 Hs:436 IdxLookup:432 Lookup:432",
        "Hs CommutedIdxLookup CommutedLookup CommutedSm Sm IdxLookup Lookup Nl CommutedNl")]
    [InlineData(
        "CommutedNl:457 CommutedHs:456 CommutedIdxLookup:458 CommutedLookup:458 Nl:457 Hs:456 IdxLookup:458 Lookup:458",
        "CommutedIdxLookup CommutedLookup IdxLookup Lookup Nl CommutedNl Hs CommutedHs")]
    public void Sort_GivesTheMeasuredRuleOrders(string listed, string executed)
    {
        var moves = listed.Split(' ')
            .Select(static entry => entry.Split(':'))
            .Select(static parts => (Name: parts[0], Promise: int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)))
            .ToList();

        MoveSorter.Sort(moves, static move => (false, move.Promise));

        Assert.Equal(executed.Split(' '), moves.Select(static move => move.Name));
    }

    [Theory]
    [InlineData(500, 500, 409.0, 432)]
    [InlineData(500, 500, 9.0, 435)]
    [InlineData(1, 1, 409.0, 458)]
    public void IdxLookupPromise_DependsOnTheInnerTablePages(double outerRows, double innerRows, double innerPages, int expected)
    {
        Assert.Equal(expected, JoinImplementationPromise.IdxLookup(outerRows, innerRows, innerPages));
    }
}
