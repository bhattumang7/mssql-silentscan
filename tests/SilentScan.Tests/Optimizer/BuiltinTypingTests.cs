using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Optimizer;

public sealed class BuiltinTypingTests
{
    private const string Columns =
        "b bit NULL, t tinyint NULL, i int NULL, d decimal(10,2) NULL, dt datetime NULL, day_ date NULL, v varchar(20) NULL, " +
        "vm varchar(max) NULL, nv nvarchar(20) NULL, nm nvarchar(max) NULL, c char(10) NULL, x xml NULL";

    private static readonly DatabaseCatalog Catalog =
        CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", $"CREATE TABLE dbo.T ({Columns});")]);

    [Theory]
    [InlineData("CONCAT(i, c)", "VarChar(22)")]
    [InlineData("CONCAT(i, i)", "VarChar(24)")]
    [InlineData("CONCAT(v, nv)", "NVarChar(40)")]
    [InlineData("CONCAT(v, vm)", "VarChar(max)")]
    [InlineData("CONCAT(nm, i)", "NVarChar(max)")]
    [InlineData("CONCAT(NULL, v)", "VarChar(20)")]
    [InlineData("CONCAT(NULL, NULL)", "VarChar(1)")]
    [InlineData("CONCAT_WS(',', v, v, v)", "VarChar(62)")]
    [InlineData("CONCAT_WS(',', v, v)", "VarChar(41)")]
    [InlineData("COUNT(i)", "Int")]
    [InlineData("COUNT(*)", "Int")]
    [InlineData("COUNT_BIG(*)", "BigInt")]
    [InlineData("COUNT(x)", "Int")]
    [InlineData("SUM(t)", "Int")]
    [InlineData("SUM(d)", "Decimal(38,2)")]
    [InlineData("AVG(d)", "Decimal(38,6)")]
    [InlineData("AVG(i)", "Int")]
    [InlineData("MIN(v)", "VarChar(20)")]
    [InlineData("MAX(dt)", "DateTime")]
    [InlineData("MAX(DISTINCT dt)", "DateTime")]
    [InlineData("YEAR(dt)", "Int")]
    [InlineData("MONTH(day_)", "Int")]
    [InlineData("DAY(b)", "Int")]
    [InlineData("DATEPART(day, dt)", "Int")]
    [InlineData("DATENAME(mm, dt)", "NVarChar(30)")]
    [InlineData("DATEDIFF(d, dt, dt)", "Int")]
    [InlineData("DATEADD(day, 1, day_)", "Date")]
    [InlineData("DATETRUNC(month, dt)", "DateTime")]
    [InlineData("ROUND(d, 1)", "Decimal(10,2)")]
    [InlineData("ROUND(d, 1, 1)", "Decimal(10,2)")]
    [InlineData("CHARINDEX('a', v)", "Int")]
    [InlineData("CHARINDEX('a', v, 2)", "Int")]
    [InlineData("QUOTENAME(v)", "NVarChar(258)")]
    [InlineData("STR(d)", "VarChar(10)")]
    [InlineData("LOG(i)", "Float")]
    [InlineData("LOG(i, 10)", "Float")]
    [InlineData("EOMONTH(dt)", "Date")]
    [InlineData("FORMAT(i, 'N2')", "NVarChar(4000)")]
    [InlineData("RAND()", "Float")]
    [InlineData("CURRENT_TIMESTAMP", "DateTime")]
    [InlineData("v || v", "VarChar(40)")]
    [InlineData("USER_NAME()", "NVarChar(128)")]
    [InlineData("CURRENT_USER", "NVarChar(128)")]
    [InlineData("SESSION_USER", "NVarChar(128)")]
    [InlineData("SYSTEM_USER", "NVarChar(128)")]
    [InlineData("USER", "NVarChar(128)")]
    [InlineData("v COLLATE Latin1_General_BIN2", "VarChar(20)")]
    [InlineData("v COLLATE DATABASE_DEFAULT", "VarChar(20)")]
    public void DerivesTheTypeFromStatementText(string expression, string expected) =>
        Assert.Equal(expected, Describe(Derive(expression)));

    [Theory]
    [InlineData("i COLLATE Latin1_General_BIN2", 447)]
    [InlineData("MIN(b)", 8117)]
    [InlineData("COUNT(DISTINCT x)", 8117)]
    [InlineData("CONCAT(x, i)", 257)]
    [InlineData("MAX(x)", 8117)]
    public void RefusesWhatTheEngineRefuses(string expression, int error)
    {
        var derived = Derive(expression);
        Assert.True(derived.Refused, derived.Unsupported);
        Assert.Equal(error, derived.ErrorNumber);
    }

    [Theory]
    [InlineData("DATEPART(nonsense, dt)")]
    public void LeavesWhatIsNotModelledUnsupported(string expression) =>
        Assert.NotNull(Derive(expression).Unsupported);

    [Fact]
    public void AnExplicitCollationIsCarriedByTheResult() =>
        Assert.Equal("Latin1_General_BIN2", Derive("v COLLATE Latin1_General_BIN2").Type!.Collation!.Name);

    [Theory]
    [InlineData("day", 4)]
    [InlineData("YYYY", 0)]
    [InlineData("isoww", 11)]
    [InlineData("tz", 14)]
    [InlineData("fortnight", null)]
    public void DatePartNamesHaveValues(string keyword, int? value) => Assert.Equal(value, DatePartKeywords.ValueOf(keyword));

    [Theory]
    [InlineData("charindex", 2, 3)]
    [InlineData("quotename", 1, 2)]
    [InlineData("str", 1, 3)]
    [InlineData("log", 1, 2)]
    [InlineData("eomonth", 1, 2)]
    [InlineData("format", 2, 3)]
    [InlineData("rand", 0, 1)]
    [InlineData("round", 2, 3)]
    [InlineData("len", 1, 1)]
    [InlineData("concat", 3, 3)]
    public void OmittedArgumentsAreAddedUpToTheMaximum(string name, int written, int completed)
    {
        var entry = BuiltinRuleTable.Find(name, written)!.Value;
        var arguments = Enumerable.Range(0, written).Select(value => BuiltinArguments.IntConstant(new object(), value)).ToList();
        Assert.Equal(completed, BuiltinArguments.Complete(new object(), entry, arguments, true).Length);
    }

    [Theory]
    [InlineData("log", true, "2.718281828459045")]
    [InlineData("log", false, null)]
    [InlineData("round", true, "0")]
    [InlineData("round", false, null)]
    public void LogAndRoundGetValuesOnlyWithTheSwitch(string name, bool switched, string? text)
    {
        var written = name == "log" ? 1 : 2;
        var entry = BuiltinRuleTable.Find(name, written)!.Value;
        var arguments = Enumerable.Range(0, written).Select(value => BuiltinArguments.IntConstant(new object(), value)).ToList();
        var added = (BoundConstant)BuiltinArguments.Complete(new object(), entry, arguments, switched)[^1].Operator;
        Assert.Equal(text, added.Value.Text);
    }

    [Fact]
    public void AnOmittedArgumentIsAnUntypedValueThatIsNotNull()
    {
        var entry = BuiltinRuleTable.Find("round", 2)!.Value;
        var written = Enumerable.Range(0, 2).Select(value => BuiltinArguments.IntConstant(new object(), value)).ToList();
        var omitted = (BoundConstant)BuiltinArguments.Complete(new object(), entry, written, false)[^1].Operator;
        Assert.Equal(0x1f, omitted.Type.Xvt);
        Assert.True(IntrinsicTypeShapes.IsNotNull(omitted.Type));
        Assert.False(omitted.Value.IsNull);
        Assert.Equal(0xff, omitted.Value.Tag);
        Assert.Equal(0, omitted.Coercibility);
    }

    [Theory]
    [InlineData("concat", 483)]
    [InlineData("month", 80)]
    [InlineData("round", 208)]
    public void EntriesThatOnlyAnOdbcEscapeReachesAreNotFoundByName(string name, int id) =>
        Assert.Equal(id, BuiltinRuleTable.Find(name, name == "month" ? 1 : 2)!.Value.Id);

    [Theory]
    [InlineData(0, 0x7a, 24)]
    [InlineData(2, 0x7a, 24)]
    [InlineData(1, 0, 1)]
    [InlineData(4, 0x146, 1)]
    [InlineData(6, 0xc0, 5)]
    [InlineData(10, 0xc0, 5)]
    [InlineData(12, 0xc5, 5)]
    [InlineData(13, 0x94, 1)]
    [InlineData(17, 0x94, 1)]
    [InlineData(18, 0, 1)]
    [InlineData(19, 0x93, 1)]
    [InlineData(20, 0x92, 1)]
    [InlineData(21, 0x95, 3)]
    [InlineData(24, 0x95, 3)]
    [InlineData(25, 0xdb, 1)]
    [InlineData(28, 0xdb, 1)]
    [InlineData(30, 0x15d, 1)]
    [InlineData(33, 0xcc, 1)]
    [InlineData(35, 0xcd, 1)]
    [InlineData(36, 0x9f, 1)]
    [InlineData(43, 0xce, 2)]
    [InlineData(46, 0x147, 1)]
    [InlineData(61, 0x154, 2)]
    [InlineData(67, 0x430, 1)]
    [InlineData(73, 0x475, 1)]
    [InlineData(74, 0, 1)]
    public void AggregateKindsPickTheirRuleRows(int kind, int first, int count) =>
        Assert.Equal((first, count), AggregateKinds.RulesOf(kind, 1));

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, true)]
    [InlineData(TdsTypeCode.Xml, false)]
    [InlineData(TdsTypeCode.Text, false)]
    [InlineData(TdsTypeCode.Image, false)]
    public void OnlySomeTypesCanBeCompared(byte xvt, bool comparable) =>
        Assert.Equal(comparable, ComparableTypes.IsComparable(TypeInfoConstruction.Init(xvt), false, _ => true));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ACharacterTypeNeedsAValidCollationToBeCompared(bool valid, bool comparable) =>
        Assert.Equal(comparable, ComparableTypes.IsComparable(TypeInfoConstruction.Init(TdsTypeCode.VarChar), false, _ => valid));

    [Fact]
    public void TheCatalogDefaultCollationIsAnInput()
    {
        Assert.Throws<NotSupportedException>(() => new BindCollations().CatalogDefaultCollation);
        Assert.Equal(7, new BindCollations { CatalogDefaultCollation = 7 }.CatalogDefaultCollation);
    }

    [Theory]
    [InlineData(16, false)]
    [InlineData(15, false)]
    [InlineData(483, true)]
    public void OnlySomeBuiltinEntriesAreCallableByName(int id, bool callable) =>
        Assert.Equal(callable, BuiltinFlags.IsCallableByName(id));

    private static DerivedScalarType Derive(string expression)
    {
        var parsed = SqlScriptParser.ParseText("q.sql", $"SELECT {expression} AS x FROM dbo.T;");
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, Catalog);
        var op = Find(bound.Root, bound.ColRefs);
        return ScalarTypeBinder.DeriveType(op, bound.ColRefs, BindSession.For(Catalog));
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
