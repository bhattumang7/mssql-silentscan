using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class NAryStarJoinTests
{
    private const int Tags = 0;
    private const int Names = 1;
    private const int Other = 2;

    [Fact]
    public void Fact_IsTheTableWithTheMostPages_AndNeedsAHundred()
    {
        Assert.Equal(Names, NAryJoinSnowflake.ChooseFact([3.0, 1000.0, 421.0], anySize: false));
        Assert.Equal(0, NAryJoinSnowflake.ChooseFact([500.0, 500.0, 2.0], anySize: false));
        Assert.Equal(-1, NAryJoinSnowflake.ChooseFact([1.0, 99.0, 2.0], anySize: false));
        Assert.Equal(1, NAryJoinSnowflake.ChooseFact([1.0, 99.0, 2.0], anySize: true));
    }

    [Fact]
    public void H20r_BranchesAreSortedBySelectivity()
    {
        var info = NAryJoinSnowflake.Build(
            3,
            Names,
            static (from, to) => from == Names || to == Names,
            static (_, to) => to == Tags ? 8000.0 : 200000.0,
            static _ => 200000.0);

        Assert.Equal([Tags, Other], info.Branches.Select(branch => branch.FirstTable));
        Assert.Equal(0.04, info.Branches[0].Selectivity, 10);
        Assert.Equal(1.0, info.Branches[1].Selectivity, 10);
    }

    [Fact]
    public void X3_TwoDimensionsKeepTheirSelectivities()
    {
        var info = NAryJoinSnowflake.Build(
            3,
            Names,
            static (from, to) => from == Names || to == Names,
            static (_, to) => to == Tags ? 8000.0 : 20000.0,
            static _ => 200000.0);

        Assert.Equal([Tags, Other], info.Branches.Select(branch => branch.FirstTable));
        Assert.Equal(0.1, info.Branches[1].Selectivity, 10);
    }

    [Fact]
    public void ChainBelowADimension_JoinsThatDimensionAndMultipliesSelectivities()
    {
        var info = NAryJoinSnowflake.Build(
            3,
            0,
            static (from, to) => Math.Abs(from - to) == 1,
            static (from, _) => from == 0 ? 500.0 : 50.0,
            static table => table == 0 ? 1000.0 : 100.0);

        var branch = Assert.Single(info.Branches);
        Assert.Equal(1, branch.FirstTable);
        Assert.Equal(0.25, branch.Selectivity, 10);
        Assert.Equal([2, 1], branch.Tables);
    }

    [Theory]
    [InlineData(1, 3.0, 0.024)]
    [InlineData(2, 7.0, 0.044)]
    public void ProbeFilter_CostsThreeUnitsPerProbeAndOneForTheConjunction(int probes, double units, double cpuAtDopFour)
    {
        var filter = new RelProbeFilter(
            new RelConstTableGet(1, EquatableList<ColRefId>.Empty),
            null,
            EquatableList.From(Enumerable.Range(1, probes).Select(id => new BitmapProbe(new ColRefId(id), id))));

        var counted = ScanPredicateCost.TryUnits(filter.Condition());

        Assert.Equal(units, counted);
        Assert.Equal(cpuAtDopFour, ScanPredicateCost.PerExecutionCpu(200000.0, counted!.Value) / 4.0, 10);
    }
}
