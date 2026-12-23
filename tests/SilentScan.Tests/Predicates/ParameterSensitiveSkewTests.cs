using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class ParameterSensitiveSkewTests
{
    private const string Module = """
        CREATE TABLE dbo.Big (Id INT NOT NULL, CustomerId INT NOT NULL);
        CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);
        GO
        CREATE PROCEDURE dbo.P @CustomerId INT, @ids dbo.IdList READONLY AS
        SELECT b.Id FROM dbo.Big b WHERE b.CustomerId = @CustomerId AND EXISTS (SELECT 1 FROM @ids i WHERE i.Id = b.Id);
        """;

    private static CatalogHistogramStep Step(int key, double equalRows, double rangeRows = 0.0, double distinct = 0.0) =>
        new(key, key.ToString(System.Globalization.CultureInfo.InvariantCulture), rangeRows, equalRows, distinct, distinct == 0.0 ? 1.0 : rangeRows / distinct);

    private static List<QueryAntiPatternFinding> Scan(params CatalogHistogramStep[] steps)
    {
        var result = SqlScriptParser.ParseText("test.sql", Module);
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = 160;
        var table = catalog.Find("dbo.Big")!;
        catalog.AddOrReplace(table with
        {
            RowCount = 200000,
            Statistics = [new CatalogStatisticsInfo("s", false, true, ["CustomerId"], HistogramStepsRaw: steps)],
        });

        return QueryAntiPatternScanner.Scan(result, catalog).Where(finding => finding.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip).ToList();
    }

    [Theory]
    [InlineData(100000.0, 1.0, 100000.0)]
    [InlineData(99999.0, 1.0, 99999.0)]
    [InlineData(500.0, 0.0, 1.0)]
    public void MaxMinRatio_DividesTheLargestFrequencyByTheSmallest(double most, double least, double expected) =>
        Assert.Equal(expected, ParameterSensitiveSkew.MaxMinRatio([Step(1, most), Step(2, least)], legacyEstimator: false));

    [Fact]
    public void MaxMinRatio_OfASingleValue_IsItsRowCount() =>
        Assert.Equal(200000.0, ParameterSensitiveSkew.MaxMinRatio([Step(1, 200000.0)], legacyEstimator: false));

    [Fact]
    public void MaxMinRatio_CountsTheAverageOfARange() =>
        Assert.Equal(1000.0, ParameterSensitiveSkew.MaxMinRatio([Step(1, 10000.0), Step(100, 50.0, 500.0, 50.0)], legacyEstimator: false));

    [Fact]
    public void MaxMinRatio_UnderTheLegacyEstimator_SkipsAStepWithoutEqualRows() =>
        Assert.Equal(2.0, ParameterSensitiveSkew.MaxMinRatio([Step(1, 100.0), Step(2, 50.0), Step(3, 0.0)], legacyEstimator: true));

    [Theory]
    [InlineData(199996.0, 100000.0)]
    [InlineData(100.0, 1000.0)]
    [InlineData(500.0, 1000.0)]
    [InlineData(1000.0, 1000.0)]
    [InlineData(12345.0, 10000.0)]
    public void Boundaries_ArePowersOfTen(double frequency, double high) =>
        Assert.Equal(new PspBoundaries(100.0, high), ParameterSensitiveSkew.Boundaries(frequency));

    [Fact]
    public void DispatcherFrequency_IsTheFrequencyAtNinetyPercentOfTheRows() =>
        Assert.Equal(199996.0, ParameterSensitiveSkew.DispatcherFrequency([Step(1, 199996.0), Step(2, 1.0), Step(5, 1.0, 2.0, 2.0)]));

    [Fact]
    public void SkewedHistogram_ReportsTheBoundaries()
    {
        var finding = Assert.Single(Scan(Step(1, 199999.0), Step(2, 1.0)));

        Assert.Contains("low boundary 100, high boundary 100000", finding.DetailText, StringComparison.Ordinal);
    }

    [Fact]
    public void EvenHistogram_IsNotReported() => Assert.Empty(Scan(Step(1, 100000.0), Step(2, 100000.0)));
}
