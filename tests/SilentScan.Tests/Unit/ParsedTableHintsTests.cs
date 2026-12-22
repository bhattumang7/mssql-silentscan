using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class ParsedTableHintsTests
{
    [Fact]
    public void AReferenceWithoutHintsHasNone()
    {
        Assert.Null(Parse("SELECT 1 FROM t;", HintTarget.FromClause).Hints);
    }

    [Theory]
    [InlineData("NOLOCK", 0x40UL, 0x40UL)]
    [InlineData("READUNCOMMITTED", 0x100000UL, 0x100040UL)]
    [InlineData("HOLDLOCK", 0x80000000UL, 0x100UL)]
    [InlineData("ROWLOCK, UPDLOCK", 0x21UL, 0x21UL)]
    [InlineData("FORCESEEK", 0x4000000UL, 0x4000000UL)]
    [InlineData("FORCESCAN", 0x40000000UL, 0x40000000UL)]
    [InlineData("NOEXPAND", 0x4000UL, 0x4000UL)]
    [InlineData("NOLOCK, NOLOCK", 0x40UL, 0x40UL)]
    public void LockWordsSetTheirFlags(string hints, ulong parsed, ulong effective)
    {
        var (state, errors) = Parse($"SELECT 1 FROM t WITH ({hints});", HintTarget.FromClause);

        Assert.Empty(errors.Raised);
        Assert.Equal((parsed, effective), (state!.ParsedFlags, state.EffectiveFlags));
    }

    [Fact]
    public void IndexHintsKeepNamesAndNumbers()
    {
        var (state, errors) = Parse("SELECT 1 FROM t WITH (INDEX(1, ix), FORCESEEK);", HintTarget.FromClause);

        Assert.Empty(errors.Raised);
        Assert.Equal([new IndexHint(null, 1), new IndexHint("ix", -1)], state!.Indexes);
        Assert.Equal(0x4000000UL, state.EffectiveFlags);
    }

    [Fact]
    public void ForceSeekWithColumnsSetsNoFlag()
    {
        var (state, errors) = Parse("SELECT 1 FROM t WITH (FORCESEEK(ix(a, b)));", HintTarget.FromClause);

        Assert.Empty(errors.Raised);
        Assert.Equal((0UL, 2U), (state!.EffectiveFlags, state.IndexHintCount));
        Assert.Equal(["a", "b"], state.SeekColumns);
    }

    [Theory]
    [InlineData("NOLOCK, TABLOCK", 1047)]
    [InlineData("READUNCOMMITTED, HOLDLOCK", 1047)]
    [InlineData("TABLOCK, TABLOCKX", 1047)]
    [InlineData("FORCESEEK, FORCESCAN", 10746)]
    [InlineData("FORCESCAN, FORCESEEK(ix(a))", 10746)]
    [InlineData("FORCESEEK(ix(a)), FORCESEEK", 10747)]
    [InlineData("FORCESEEK, FORCESEEK(ix(a))", 10747)]
    [InlineData("FORCESEEK(ix(a)), INDEX(j)", 10747)]
    [InlineData("INDEX(j), FORCESEEK(ix(a))", 10747)]
    [InlineData("FORCESEEK(ix(a)), FORCESEEK(j(a))", 10748)]
    [InlineData("FORCESEEK(0(a))", 10749)]
    [InlineData("FORCESCAN, INDEX(a, b)", 10750)]
    [InlineData("INDEX(a, b), FORCESCAN", 10750)]
    [InlineData("SPATIAL_WINDOW_MAX_CELLS = 2, SPATIAL_WINDOW_MAX_CELLS = 3", 1017)]
    public void ConflictingHintsStopTheStatement(string hints, int number)
    {
        Assert.Equal(number, Fails($"SELECT 1 FROM t WITH ({hints});", HintTarget.FromClause));
    }

    [Theory]
    [InlineData("NOLOCK", 1065)]
    [InlineData("READUNCOMMITTED", 1065)]
    [InlineData("FORCESEEK", 10724)]
    [InlineData("FORCESCAN", 10745)]
    public void AModificationTargetRefusesSomeHints(string hints, int number)
    {
        Assert.Equal(number, Fails($"SELECT 1 FROM t WITH ({hints});", HintTarget.UpdateOrDeleteTarget));
    }

    [Fact]
    public void ReadPastIsRefusedOnlyOutsideUpdateAndDeleteTargets()
    {
        Assert.Empty(Parse("SELECT 1 FROM t WITH (READPAST);", HintTarget.UpdateOrDeleteTarget).Errors.Raised);
        Assert.Equal(4102, Fails("SELECT 1 FROM t WITH (READPAST);", HintTarget.OtherModificationTarget));
    }

    [Fact]
    public void AHintOutsideTheEngineTableIsUnrecognized()
    {
        var raised = Assert.Throws<EngineErrorException>(() => ParsedTableHints.Parse(
            [new TableHint { HintKind = TableHintKind.FastFirstRow }],
            null,
            new HintParseContext(HintTarget.FromClause, false, false, 1),
            new BindErrors()));

        Assert.Equal(321, raised.Number);
    }

    [Theory]
    [InlineData("TABLESAMPLE (5)", 0x28000UL)]
    [InlineData("TABLESAMPLE (5 PERCENT)", 0x28000UL)]
    [InlineData("TABLESAMPLE SYSTEM (5 ROWS)", 0x30000UL)]
    public void ASampleClauseAddsItsFlags(string clause, ulong effective)
    {
        var (state, errors) = Parse($"SELECT 1 FROM t {clause} WITH (NOLOCK);", HintTarget.FromClause);

        Assert.Empty(errors.Raised);
        Assert.Equal((0x40UL, effective | 0x40), (state!.ParsedFlags, state.EffectiveFlags));
    }

    [Theory]
    [InlineData(HintTarget.UpdateOrDeleteTarget, false, 475)]
    [InlineData(HintTarget.FromClause, true, 478)]
    public void ASampleClauseIsRefused(HintTarget target, bool inView, int number)
    {
        var errors = new BindErrors();

        var raised = Assert.Throws<EngineErrorException>(() => ParsedTableHints.Parse(
            [],
            new TableSampleClause(),
            new HintParseContext(target, false, inView, 1),
            errors));

        Assert.Equal(number, raised.Number);
        Assert.Equal([(number, (int?)16), (number, (int?)25)], errors.Raised.Select(error => (error.Number, error.Severity)));
    }

    [Theory]
    [InlineData("WITH (NOLOCK)", 1)]
    [InlineData("WITH (HOLDLOCK)", 1)]
    [InlineData("WITH (FORCESEEK)", 0)]
    [InlineData("WITH (FORCESCAN)", 0)]
    [InlineData("WITH (SPATIAL_WINDOW_MAX_CELLS = 2)", 1)]
    [InlineData("TABLESAMPLE (5)", 1)]
    public void ANativelyCompiledModuleRefusesMostHints(string clause, int count)
    {
        var (state, errors) = Parse($"SELECT 1 FROM t {clause};", HintTarget.FromClause, nativelyCompiled: true);

        Assert.NotNull(state);
        Assert.Equal(Enumerable.Repeat(10794, count), errors.Raised.Select(error => error.Number));
    }

    private static int Fails(string sql, HintTarget target) =>
        Assert.Throws<EngineErrorException>(() => Parse(sql, target)).Number;

    private static (TableHintState? Hints, BindErrors Errors) Parse(string sql, HintTarget target, bool nativelyCompiled = false)
    {
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        var named = (NamedTableReference)((QuerySpecification)statement.QueryExpression).FromClause.TableReferences[0];
        var errors = new BindErrors();
        var hints = ParsedTableHints.Parse(
            named.TableHints, named.TableSampleClause, new HintParseContext(target, nativelyCompiled, false, 1), errors);
        return (hints, errors);
    }
}
