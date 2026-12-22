using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Optimizer;

public sealed class WindowTypingTests
{
    private const string Columns =
        "i int NULL, d decimal(10,2) NULL, t tinyint NULL, b bit NULL, dt date NULL, v varchar(20) NULL, x xml NULL, tx text NULL, " +
        "v_cs varchar(20) COLLATE Latin1_General_CS_AS NULL, v_bin varchar(20) COLLATE Latin1_General_BIN2 NULL, nv_bin nvarchar(20) COLLATE Latin1_General_BIN2 NULL, " +
        "h hierarchyid NULL, g geography NULL, js json NULL, u8 varchar(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NULL";

    private static readonly DatabaseCatalog Catalog =
        CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", $"CREATE TABLE dbo.T ({Columns});")]);

    [Theory]
    [InlineData("SUM(i) OVER ()", "Int")]
    [InlineData("AVG(d) OVER (PARTITION BY i)", "Decimal(38,6)")]
    [InlineData("COUNT(*) OVER ()", "Int")]
    [InlineData("STDEV(i) OVER ()", "Float")]
    [InlineData("VAR(i) OVER ()", "Float")]
    [InlineData("PRODUCT(t) OVER ()", "Int")]
    [InlineData("ROW_NUMBER() OVER (ORDER BY i)", "BigInt")]
    [InlineData("RANK() OVER (ORDER BY i)", "BigInt")]
    [InlineData("DENSE_RANK() OVER (ORDER BY i)", "BigInt")]
    [InlineData("NTILE(4) OVER (ORDER BY i)", "BigInt")]
    [InlineData("PERCENT_RANK() OVER (ORDER BY i)", "Float")]
    [InlineData("CUME_DIST() OVER (ORDER BY i)", "Float")]
    [InlineData("LAG(d) OVER (ORDER BY i)", "Decimal(10,2)")]
    [InlineData("LAG(d, 1, 1) OVER (ORDER BY i)", "Decimal(10,2)")]
    [InlineData("LEAD(v, 2) OVER (ORDER BY i)", "VarChar(20)")]
    [InlineData("LAG(NULL) IGNORE NULLS OVER (ORDER BY i)", "Int")]
    [InlineData("FIRST_VALUE(v) OVER (ORDER BY i)", "VarChar(20)")]
    [InlineData("LAST_VALUE(d) OVER (ORDER BY i)", "Decimal(10,2)")]
    [InlineData("PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY i) OVER ()", "Float")]
    [InlineData("PERCENTILE_DISC(0.5) WITHIN GROUP (ORDER BY v) OVER ()", "VarChar(20)")]
    [InlineData("APPROX_PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY i)", "Float")]
    [InlineData("APPROX_PERCENTILE_DISC(0.5) WITHIN GROUP (ORDER BY i DESC)", "Int")]
    [InlineData("STRING_AGG(v, ',')", "VarChar(8000)")]
    [InlineData("STRING_AGG(v, ',') WITHIN GROUP (ORDER BY i)", "VarChar(8000)")]
    [InlineData("JSON_ARRAYAGG(i)", "NVarChar(max)")]
    [InlineData("JSON_OBJECTAGG(v:i)", "NVarChar(max)")]
    [InlineData("SUM(i) OVER w FROM dbo.T WINDOW w AS (PARTITION BY d)", "Int")]
    [InlineData("SUM(i) OVER w3 FROM dbo.T WINDOW w AS (PARTITION BY i), w2 AS (w ORDER BY d), w3 AS (w2 ROWS UNBOUNDED PRECEDING)", "Int")]
    [InlineData("LAG(d) OVER w FROM dbo.T WINDOW w AS (ORDER BY i)", "Decimal(10,2)")]
    [InlineData("APPROX_PERCENTILE_CONT(0.5, i, 0)", "Float")]
    [InlineData("APPROX_PERCENTILE_DISC(0.5, i, 0)", "Int")]
    [InlineData("NTILE(5.) OVER (ORDER BY i)", "BigInt")]
    [InlineData("SUM(ALL i) OVER ()", "Int")]
    [InlineData("APPROX_COUNT_DISTINCT(ALL i)", "BigInt")]
    [InlineData("JSON_ARRAYAGG(js)", "Json")]
    [InlineData("JSON_ARRAYAGG(i ORDER BY i RETURNING json)", "Json")]
    [InlineData("JSON_OBJECTAGG(v:js)", "Json")]
    [InlineData("JSON_OBJECTAGG(v:i RETURNING json)", "Json")]
    [InlineData("JSON_ARRAYAGG(js) OVER ()", "NVarChar(max)")]
    [InlineData("COUNT(h) OVER ()", "Int")]
    [InlineData("COUNT_BIG(h) OVER ()", "BigInt")]
    [InlineData("MIN(h) OVER (PARTITION BY h ORDER BY h)", "HierarchyId")]
    [InlineData("UPPER(u8)", "VarChar(160)")]
    [InlineData("SUBSTRING(u8, 1, 3)", "VarChar(20)")]
    [InlineData("SUBSTRING(u8, NULL, 1)", "VarChar(8)")]
    public void DerivesTheTypeOfWindowAndOrderedCalls(string expression, string expected) =>
        Assert.Equal(expected, Describe(Derive(expression)));

    [Theory]
    [InlineData("SUM(b) OVER ()", 8117)]
    [InlineData("APPROX_COUNT_DISTINCT(DISTINCT i)", 16200)]
    [InlineData("APPROX_COUNT_DISTINCT(i) OVER ()", 4113)]
    [InlineData("APPROX_COUNT_DISTINCT(tx)", 8117)]
    [InlineData("COUNT(DISTINCT tx)", 8117)]
    [InlineData("STRING_AGG(v, ',') OVER ()", 4113)]
    [InlineData("ROW_NUMBER() OVER ()", 4112)]
    [InlineData("ROW_NUMBER() OVER (ORDER BY i ROWS UNBOUNDED PRECEDING)", 10752)]
    [InlineData("ROW_NUMBER() OVER (ORDER BY 1)", 5308)]
    [InlineData("ROW_NUMBER() OVER (ORDER BY NULL)", 5309)]
    [InlineData("SUM(i) OVER (ORDER BY 'a')", 5309)]
    [InlineData("SUM(i) OVER (PARTITION BY x)", 305)]
    [InlineData("SUM(i) OVER (ORDER BY tx)", 306)]
    [InlineData("NTILE(i) OVER (ORDER BY i)", 4195)]
    [InlineData("NTILE(0) OVER (ORDER BY i)", 4116)]
    [InlineData("NTILE(1.5) OVER (ORDER BY i)", 4116)]
    [InlineData("LAG(dt, 1, 1) OVER (ORDER BY i)", 206)]
    [InlineData("LAG(i) OVER ()", 4112)]
    [InlineData("FIRST_VALUE(i) OVER ()", 4112)]
    [InlineData("FIRST_VALUE(NULL) OVER (ORDER BY i)", 8117)]
    [InlineData("PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY 1) OVER ()", 5308)]
    [InlineData("PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY v) OVER ()", 402)]
    [InlineData("PERCENTILE_DISC(0.5) WITHIN GROUP (ORDER BY x) OVER ()", 305)]
    [InlineData("APPROX_PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY 1.5)", 5309)]
    [InlineData("STRING_AGG(i, x)", 8116)]
    [InlineData("v_cs + nv_bin", 451)]
    [InlineData("SUM(i) OVER w", 5362)]
    [InlineData("ROW_NUMBER() OVER w", 5362)]
    [InlineData("SUM(i) OVER w FROM dbo.T WINDOW w AS (ORDER BY i), z AS (nothere)", 5362)]
    [InlineData("SUM(i) OVER w FROM dbo.T WINDOW w AS (w2), w2 AS (w)", 5365)]
    [InlineData("SUM(i) OVER w2 FROM dbo.T WINDOW w AS (ORDER BY i), w2 AS (w ORDER BY d)", 5367)]
    [InlineData("SUM(i) OVER (w ORDER BY d) FROM dbo.T WINDOW w AS (ORDER BY i)", 4123)]
    [InlineData("SUM(i) OVER (w PARTITION BY v) FROM dbo.T WINDOW w AS (PARTITION BY i)", 4123)]
    [InlineData("ROW_NUMBER() OVER (w ORDER BY d) FROM dbo.T WINDOW w AS (ORDER BY i)", 4123)]
    [InlineData("ROW_NUMBER() OVER w FROM dbo.T WINDOW w AS (PARTITION BY i)", 5366)]
    [InlineData("LAG(i) OVER w FROM dbo.T WINDOW w AS (ORDER BY i ROWS UNBOUNDED PRECEDING)", 4106)]
    [InlineData("RANK() OVER w FROM dbo.T WINDOW w AS (ORDER BY i ROWS UNBOUNDED PRECEDING)", 4106)]
    [InlineData("FIRST_VALUE(i) OVER w FROM dbo.T WINDOW w AS (PARTITION BY i)", 5366)]
    [InlineData("SUM(i) OVER (w ROWS UNBOUNDED PRECEDING) FROM dbo.T WINDOW w AS (PARTITION BY i)", 5364)]
    [InlineData("STRING_AGG(v, ',') WITHIN GROUP (ORDER BY 1)", 5308)]
    [InlineData("STRING_AGG(v, ',') WITHIN GROUP (ORDER BY 'a')", 5309)]
    [InlineData("STRING_AGG(v, ',') WITHIN GROUP (ORDER BY x)", 305)]
    [InlineData("STRING_AGG(v, ',') WITHIN GROUP (ORDER BY i, tx)", 306)]
    [InlineData("STRING_AGG(v, ',') WITHIN GROUP (ORDER BY js)", 13636)]
    [InlineData("STRING_AGG(v, ',') WITHIN GROUP (ORDER BY g)", 249)]
    [InlineData("JSON_ARRAYAGG(v ORDER BY 1)", 5308)]
    [InlineData("JSON_ARRAYAGG(v ORDER BY x)", 305)]
    [InlineData("NTILE() OVER (ORDER BY i)", 4114)]
    [InlineData("APPROX_PERCENTILE_CONT(0.5, 1)", 10754)]
    [InlineData("tx COLLATE Latin1_General_100_CI_AS_SC", 4189)]
    public void RefusesWhatTheEngineRefuses(string expression, int error)
    {
        var derived = Derive(expression);
        Assert.True(derived.Refused, derived.Unsupported);
        Assert.Equal(error, derived.ErrorNumber);
    }

    [Theory]
    [InlineData("SUM", 0, false, null, false, false, false, null, 174)]
    [InlineData("SUM", 1, false, 1, false, false, false, null, 10757)]
    [InlineData("SUM", 1, false, null, true, false, true, null, 10756)]
    [InlineData("SUM", 1, false, null, true, true, true, null, null)]
    [InlineData("SUM", 1, false, null, true, false, false, true, 16208)]
    [InlineData("SUM", 1, true, null, false, false, false, true, 16208)]
    [InlineData("LAG", 1, true, null, true, true, false, true, 195)]
    [InlineData("SUM", 1, true, null, true, false, false, null, 10759)]
    [InlineData("PERCENTILE_DISC", 1, false, 1, true, true, false, null, 10758)]
    [InlineData("LAG", 4, false, null, true, true, false, null, 10755)]
    [InlineData("LAG", 1, false, 1, true, true, false, null, 10757)]
    [InlineData("LAG", 1, false, null, false, false, false, null, 10753)]
    [InlineData("LAG", 1, false, null, true, true, true, null, 10752)]
    [InlineData("LAG", 1, false, null, true, true, false, true, null)]
    [InlineData("FIRST_VALUE", 1, false, 1, true, true, false, null, 10757)]
    [InlineData("LAST_VALUE", 1, false, null, false, false, false, null, 10753)]
    [InlineData("LAST_VALUE", 2, false, null, true, true, false, null, 174)]
    [InlineData("STRING_AGG", 1, false, null, false, false, false, null, 174)]
    [InlineData("PERCENTILE_CONT", 2, false, 1, true, false, false, null, 174)]
    [InlineData("PERCENTILE_CONT", 1, false, 1, false, false, false, null, 10753)]
    [InlineData("PERCENTILE_CONT", 1, false, 1, true, false, true, null, 10752)]
    [InlineData("PERCENTILE_CONT", 1, false, null, true, false, false, null, 10754)]
    [InlineData("PERCENTILE_CONT", 1, false, 2, true, false, false, null, 10751)]
    [InlineData("PERCENTILE_CONT", 1, false, 1, true, false, false, true, 16208)]
    [InlineData("APPROX_COUNT_DISTINCT", 1, false, 1, false, false, false, null, 10757)]
    [InlineData("APPROX_COUNT_DISTINCT", 2, false, null, false, false, false, null, 174)]
    [InlineData("APPROX_PERCENTILE_DISC", 1, false, null, false, false, false, null, 10754)]
    [InlineData("APPROX_PERCENTILE_DISC", 1, false, 1, true, false, false, null, 4113)]
    [InlineData("APPROX_PERCENTILE_DISC", 0, false, 1, false, false, false, null, 174)]
    [InlineData("APPROX_PERCENTILE_DISC", 1, false, 2, false, false, false, null, 10751)]
    [InlineData("ROW_NUMBER", 0, false, null, false, false, false, null, 10753)]
    [InlineData("ROW_NUMBER", 1, false, null, true, true, false, null, 4114)]
    [InlineData("NTILE", 0, false, null, true, true, false, null, 4114)]
    [InlineData("RANK", 0, false, null, true, true, false, true, 16208)]
    public void ACallIsCheckedInTheEngineOrder(
        string name, int arguments, bool distinct, int? within, bool over, bool ordered, bool framed, bool? ignoresNulls, int? number)
    {
        var call = new AggregateCall(
            Constants(arguments),
            false,
            within is { } count ? Constants(count) : null,
            false,
            over ? new WindowShape(Constants(0), Constants(ordered ? 1 : 0), framed, false) : null,
            ignoresNulls);
        Assert.Equal(number, AggregateCallCheck.Check(name, call, distinct, 160)?.Number);
    }

    [Theory]
    [InlineData("PERCENTILE_CONT", 100, 10762)]
    [InlineData("APPROX_PERCENTILE_CONT", 100, 10762)]
    [InlineData("PERCENTILE_CONT", 110, 10753)]
    public void PercentilesNeedALevel(string name, int level, int number) =>
        Assert.Equal(
            number,
            AggregateCallCheck.Check(name, new AggregateCall(Constants(1), false, Constants(1), false, null, null), false, level)!.Number);

    [Theory]
    [InlineData(AggregateKinds.PercentileContinuous, false, true, false, false, 5363)]
    [InlineData(AggregateKinds.PercentileDiscrete, false, false, true, false, 4106)]
    [InlineData(AggregateKinds.PercentileContinuous, false, false, false, false, null)]
    [InlineData(AggregateKinds.Lag + 1, false, false, false, false, null)]
    [InlineData(AggregateKinds.Lag, false, false, false, false, 5366)]
    public void AFunctionIsCheckedAgainstItsNamedWindow(int kind, bool partition, bool order, bool frame, bool writtenOrder, int? number)
    {
        var window = new NamedWindow(null, new WindowClauses(partition, order, frame), new WindowClauses(false, writtenOrder, false), true);
        Assert.Equal(number, NamedWindowCheck.CheckAggregate(kind, window)?.Number);
    }

    [Theory]
    [InlineData("LAG", 1, false, true, 195, 10)]
    [InlineData("FIRST_VALUE", 1, true, false, 195, 10)]
    [InlineData("SUM", 2, false, true, null, null)]
    public void AQuantifiedCallSkipsTheArgumentChecks(string name, int arguments, bool distinct, bool all, int? number, int? state)
    {
        var window = new WindowShape(Constants(0), Constants(1), false, false);
        var call = new AggregateCall(Constants(arguments), false, null, false, window, null) { All = all };
        var refused = AggregateCallCheck.Check(name, call, distinct, 160);
        Assert.Equal(number, refused?.Number);
        Assert.Equal(state, refused?.State);
    }

    [Fact]
    public void AnUnfoldedOrderingConstantIsNotDecided() =>
        Assert.StartsWith("not evaluated", Derive("STRING_AGG(v, ',') WITHIN GROUP (ORDER BY 1 + 1)").Unsupported, StringComparison.Ordinal);

    [Fact]
    public void ANamedWindowStandsInForTheOrder()
    {
        var call = new AggregateCall(Constants(1), false, null, false, new WindowShape(Constants(0), Constants(0), false, true), null);
        Assert.Null(AggregateCallCheck.Check("LAG", call, false, 160));
    }

    [Theory]
    [InlineData(TdsTypeCode.Text, 0, 306)]
    [InlineData(TdsTypeCode.NText, 0, 306)]
    [InlineData(TdsTypeCode.Image, 0, 306)]
    [InlineData(TdsTypeCode.Xml, 0, 305)]
    [InlineData(TdsTypeCode.Json, 0, 13636)]
    [InlineData(TdsTypeCode.VarChar, 3, 451)]
    [InlineData(TdsTypeCode.VarChar, 2, null)]
    [InlineData(TdsTypeCode.SqlInt, 3, null)]
    [InlineData(TdsTypeCode.UserDefined, 0, 249)]
    public void OnlyComparableTypesOrderAWindow(byte xvt, byte coercibility, int? number) =>
        Assert.Equal(number, ClauseExpressionCheck.NotComparable(TypeInfoConstruction.Init(xvt), coercibility));

    private static EquatableList<ScalarOp> Constants(int count) =>
        EquatableList.From(Enumerable.Range(0, count).Select(ScalarOp (value) => new ScaConst(value, null, false)));

    private static DerivedScalarType Derive(string expression)
    {
        var text = expression.Contains(" FROM ", StringComparison.Ordinal)
            ? $"SELECT {expression.Replace(" FROM ", " AS x FROM ", StringComparison.Ordinal)};"
            : $"SELECT {expression} AS x FROM dbo.T;";
        var parsed = SqlScriptParser.ParseText("q.sql", text);
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, Catalog);
        return ScalarTypeBinder.DeriveType(Find(bound.Root, bound.ColRefs), bound.ColRefs, BindSession.For(Catalog));
    }

    private static ScalarOp Find(RelOp op, ColRefTable colRefs) => op switch
    {
        RelProject project when project.Assignments.Count > 0 => project.Assignments[^1].Expression,
        RelProject { OutputCols.Count: 1 } project => Column(project.OutputCols[0], colRefs),
        RelProject project => Find(project.Child, colRefs),
        RelSelect select => Find(select.Child, colRefs),
        RelSort sort => Find(sort.Child, colRefs),
        RelTop top => Find(top.Child, colRefs),
        RelGroupBy { OutputCols.Count: 1 } group => Column(group.OutputCols[0], colRefs),
        _ => throw new NotSupportedException(op.GetType().Name),
    };

    private static ScalarOp Column(ColRefId id, ColRefTable colRefs) => colRefs.Get(id).DefiningExpression ?? new ScaColRef(id);

    private static string Describe(DerivedScalarType derived)
    {
        if (derived.Type is not { } type)
        {
            return derived.Unsupported ?? $"error {derived.ErrorNumber}";
        }

        var size = type.IsMax ? "max" : type.Length?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return type.Category switch
        {
            SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar => $"{type.Category}({size})",
            SqlTypeCategory.Decimal => $"Decimal({type.Precision},{type.Scale ?? 0})",
            _ => type.Category.ToString(),
        };
    }
}
