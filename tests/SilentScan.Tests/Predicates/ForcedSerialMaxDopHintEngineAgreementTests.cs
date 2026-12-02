using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public abstract class ForcedSerialMaxDopHintEngineAgreementTests(ForcedSerialHintDatabase database)
{
    private const string MaxDopOne = "MaxDOPSetToOne";

    private const string Join = "FROM dbo.BigTable a JOIN dbo.BigTable b ON a.Id = b.Id + 0";

    private const string Grouped = "SELECT a.Grp, COUNT_BIG(*) AS Cnt " + Join + " GROUP BY a.Grp";

    private const string KeyedSource = "(SELECT a.Id FROM dbo.BigTable a JOIN dbo.BigTable b ON a.Grp = b.Grp WHERE a.Id % 50 = 0 AND b.Id % 50 = 0 GROUP BY a.Id)";

    private const string KeyedPairSource = "(SELECT a.Id, a.Grp FROM dbo.BigTable a JOIN dbo.BigTable b ON a.Grp = b.Grp WHERE a.Id % 50 = 0 AND b.Id % 50 = 0 GROUP BY a.Id, a.Grp)";

    private const string TableVariable = "DECLARE @t TABLE (Grp INT, Cnt BIGINT);\n";

    private const string Hinted = "SELECT COUNT_BIG(*) AS Hinted FROM dbo.BigTable OPTION (MAXDOP 1);\n";

    private static readonly (string Text, bool Serial)[] AllHints =
    [
        (string.Empty, false),
        (" OPTION (MAXDOP 0)", false),
        (" OPTION (MAXDOP 4)", false),
        (" OPTION (MAXDOP 4, RECOMPILE)", false),
        (" OPTION (RECOMPILE)", false),
        (" OPTION (MAXDOP 1)", true),
        (" OPTION (MAXDOP 01)", true),
        (" option (maxdop 1)", true),
        (" OPTION (MAXDOP 1, RECOMPILE)", true),
        (" OPTION (RECOMPILE, MAXDOP 1)", true),
        (" OPTION (USE HINT('DISALLOW_BATCH_MODE'), MAXDOP 1)", true),
        (" OPTION (MAXDOP 1, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))", true),
    ];

    private static readonly (string Text, bool Serial)[] CoreHints =
    [
        (string.Empty, false),
        (" OPTION (MAXDOP 4)", false),
        (" OPTION (MAXDOP 1)", true),
    ];

    private static readonly Dictionary<ForcedSerialFindingKind, string> ReasonByKind = new()
    {
        [ForcedSerialFindingKind.NonParallelizableIntrinsic] = "NonParallelizableIntrinsicFunction",
        [ForcedSerialFindingKind.FastForwardCursor] = "NoParallelFastForwardCursor",
        [ForcedSerialFindingKind.TableVariableModification] = "TableVariableTransactionsDoNotSupportParallelNestedTransaction",
        [ForcedSerialFindingKind.OutputReturnedToClient] = "DMLQueryReturnsOutputToClient",
        [ForcedSerialFindingKind.UpdatingWritebackVariable] = "UpdatingWritebackVariable",
    };

    private static readonly Dictionary<string, HintCase> Cases = BuildCases();

    public static TheoryData<string> IntrinsicCases() => Names(ForcedSerialFindingKind.NonParallelizableIntrinsic);

    public static TheoryData<string> CursorCases() => Names(ForcedSerialFindingKind.FastForwardCursor);

    public static TheoryData<string> TableVariableCases() => Names(ForcedSerialFindingKind.TableVariableModification);

    public static TheoryData<string> OutputCases() => Names(ForcedSerialFindingKind.OutputReturnedToClient);

    public static TheoryData<string> WritebackCases() => Names(ForcedSerialFindingKind.UpdatingWritebackVariable);

    public static TheoryData<string> ControlCases() => Names(null);

    [Theory]
    [MemberData(nameof(WritebackCases))]
    [Trait("Rule", FindingRuleIds.ForcedSerialUpdatingWritebackVariableRuleId)]
    public Task Writeback_ScannerAgreesWithTheEngineOnWhetherTheConstructForcesTheSerialPlan(string name) => AssertAgreementAsync(Cases[name]);

    [Theory]
    [MemberData(nameof(IntrinsicCases))]
    [Trait("Rule", FindingRuleIds.ForcedSerialNonParallelizableIntrinsicRuleId)]
    public Task Intrinsic_ScannerAgreesWithTheEngineOnWhetherTheConstructForcesTheSerialPlan(string name) => AssertAgreementAsync(Cases[name]);

    [Theory]
    [MemberData(nameof(CursorCases))]
    [Trait("Rule", FindingRuleIds.ForcedSerialFastForwardCursorRuleId)]
    public Task Cursor_ScannerAgreesWithTheEngineOnWhetherTheConstructForcesTheSerialPlan(string name) => AssertAgreementAsync(Cases[name]);

    [Theory]
    [MemberData(nameof(TableVariableCases))]
    [Trait("Rule", FindingRuleIds.ForcedSerialTableVariableModificationRuleId)]
    public Task TableVariable_ScannerAgreesWithTheEngineOnWhetherTheConstructForcesTheSerialPlan(string name) => AssertAgreementAsync(Cases[name]);

    [Theory]
    [MemberData(nameof(OutputCases))]
    [Trait("Rule", FindingRuleIds.ForcedSerialOutputReturnedToClientRuleId)]
    public Task Output_ScannerAgreesWithTheEngineOnWhetherTheConstructForcesTheSerialPlan(string name) => AssertAgreementAsync(Cases[name]);

    [Theory]
    [MemberData(nameof(ControlCases))]
    public Task StatementsWithoutAnyConstruct_GoParallelUnlessTheHintForbidsIt_AndTheScannerStaysSilent(string name) => AssertAgreementAsync(Cases[name]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Rule", FindingRuleIds.ForcedSerialNonParallelizableIntrinsicRuleId)]
    public async Task Intrinsic_HintOnTheOuterOrTheDynamicStatement_NeverSilencesTheOther(bool outerHinted)
    {
        const string Predicate = " WHERE a.Id % 3 = @@TRANCOUNT GROUP BY a.Grp";
        var outer = $"SELECT a.Grp, COUNT_BIG(*) AS OuterRows {Join}{Predicate}{(outerHinted ? " OPTION (MAXDOP 1)" : string.Empty)};";
        var inner = $"SELECT a.Grp, COUNT_BIG(*) AS InnerRows {Join}{Predicate}{(outerHinted ? string.Empty : " OPTION (MAXDOP 1)")}";
        var batch = $"{outer}\nEXEC(N'{inner}');";

        var plans = await database.ExecutedPlansAsync(batch);
        var outerReason = ReasonOfExecuted(plans, "SELECT a.Grp, COUNT_BIG(*) AS OuterRows");
        var innerReason = ReasonOfExecuted(plans, "SELECT a.Grp, COUNT_BIG(*) AS InnerRows");
        Assert.Equal(outerHinted ? MaxDopOne : ReasonByKind[ForcedSerialFindingKind.NonParallelizableIntrinsic], outerReason);
        Assert.Equal(outerHinted ? ReasonByKind[ForcedSerialFindingKind.NonParallelizableIntrinsic] : MaxDopOne, innerReason);

        var parsed = SqlScriptParser.ParseText("dynamic.sql", batch);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var report = ScanReportBuilder.BuildFromParseResults([parsed], CatalogBuilder.Build([parsed]));
        var findings = report.Find<ForcedSerialFinding>(nameof(ForcedSerialScanner))
            .Where(f => f.Kind == ForcedSerialFindingKind.NonParallelizableIntrinsic)
            .ToList();

        var finding = Assert.Single(findings);
        Assert.Equal(outerHinted, finding.DynamicSqlCallSite is not null);
    }

    private static string? ReasonOfExecuted(IReadOnlyList<XDocument> plans, string prefix) =>
        PlanOf(Assert.Single(plans, plan => plan.Descendants().Any(e => e.Name.LocalName is "StmtSimple" && ((string?)e.Attribute("StatementText"))?.TrimStart().StartsWith(prefix, StringComparison.Ordinal) == true)), prefix).Reason;

    private async Task AssertAgreementAsync(HintCase hintCase)
    {
        var parsed = SqlScriptParser.ParseText("case.sql", hintCase.Batch);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));

        var plan = await database.ShowPlanAsync(hintCase.Batch);
        var observed = hintCase.Statements.Select(s => (Statement: s, Plan: PlanOf(plan, s.Prefix))).ToList();

        foreach (var (statement, statementPlan) in observed)
        {
            Assert.True(
                statement.Reason == statementPlan.Reason && statement.Parallel == statementPlan.Parallel,
                $"engine half: '{statement.Prefix}' expected reason '{statement.Reason}' parallel {statement.Parallel}, observed reason '{statementPlan.Reason}' parallel {statementPlan.Parallel}.");
        }

        var findings = ForcedSerialScanner.Scan(parsed).ToList();
        var lines = hintCase.Batch.Split('\n');
        foreach (var (statement, statementPlan) in observed)
        {
            var line = Array.FindIndex(lines, l => l.TrimStart(' ', ';').StartsWith(statement.Prefix, StringComparison.Ordinal)) + 1;
            Assert.True(line > 0, $"statement '{statement.Prefix}' is not on a line of its own.");
            var flagged = findings.Any(f => f.Line == line && IsKindOfCase(hintCase, f.Kind));
            var engineForcesSerial = statementPlan.Reason is not null && ReasonByKind.ContainsValue(statementPlan.Reason) && IsReasonOfCase(hintCase, statementPlan.Reason);
            Assert.True(
                flagged == engineForcesSerial,
                $"scanner half: '{statement.Prefix}' engine reason '{statementPlan.Reason}', scanner {(flagged ? "flags" : "stays silent")}.\n{string.Join('\n', findings.Select(f => $"{f.Kind} line {f.Line}"))}");
        }

        if (hintCase.Kind is null)
        {
            Assert.Empty(findings);
        }
    }

    private static bool IsKindOfCase(HintCase hintCase, ForcedSerialFindingKind kind) => hintCase.Kind is null || hintCase.Kind == kind;

    private static bool IsReasonOfCase(HintCase hintCase, string reason) => hintCase.Kind is { } kind && ReasonByKind[kind] == reason;

    private static (string? Reason, bool Parallel) PlanOf(XDocument plan, string prefix)
    {
        var statement = plan.Descendants()
            .Where(e => e.Name.LocalName is "StmtSimple" or "StmtCursor" or "StmtCond")
            .Single(e => WithoutLeadingVariableDeclarations((string?)e.Attribute("StatementText") ?? string.Empty).StartsWith(prefix, StringComparison.Ordinal));
        var queryPlan = statement.Descendants().First(e => e.Name.LocalName == "QueryPlan");
        var parallel = queryPlan.Descendants().Any(e => e.Name.LocalName == "RelOp" && (string?)e.Attribute("PhysicalOp") == "Parallelism");
        return ((string?)queryPlan.Attribute("NonParallelPlanReason"), parallel);
    }

    private static string WithoutLeadingVariableDeclarations(string text)
    {
        char[] separators = [' ', ';', '\n', '\r'];
        var trimmed = text.TrimStart(separators);
        while (true)
        {
            if (trimmed.StartsWith("DECLARE @", StringComparison.Ordinal) && trimmed.IndexOf(';', StringComparison.Ordinal) is var end and >= 0)
            {
                trimmed = trimmed[(end + 1)..].TrimStart(separators);
            }
            else if (trimmed.StartsWith("BEGIN", StringComparison.Ordinal) && trimmed.Length > 5 && char.IsWhiteSpace(trimmed[5]))
            {
                trimmed = trimmed[5..].TrimStart(separators);
            }
            else
            {
                return trimmed;
            }
        }
    }

    private static TheoryData<string> Names(ForcedSerialFindingKind? kind) =>
        [.. Cases.Values.Where(c => c.Kind == kind).Select(c => c.Key)];

    private static Dictionary<string, HintCase> BuildCases()
    {
        var cases = new List<HintCase>();
        AddIntrinsic(cases);
        AddCommonTableExpressionIntrinsic(cases);
        AddCommonTableExpressionConstructs(cases);
        AddCursor(cases);
        AddTableVariable(cases);
        AddOutput(cases);
        AddWriteback(cases);
        AddControls(cases);
        return cases.ToDictionary(c => c.Key, StringComparer.Ordinal);
    }

    private static void AddIntrinsic(List<HintCase> cases)
    {
        const ForcedSerialFindingKind kind = ForcedSerialFindingKind.NonParallelizableIntrinsic;
        var tranCount = " WHERE a.Id % 3 = @@TRANCOUNT";
        foreach (var (hint, serial) in AllHints)
        {
            cases.Add(Single(kind, $"plain @@TRANCOUNT{hint}", $"SELECT a.Grp, COUNT_BIG(*) AS Cnt {Join}{tranCount} GROUP BY a.Grp{hint};", "SELECT a.Grp", serial));
        }

        foreach (var (hint, serial) in CoreHints)
        {
            cases.Add(Single(kind, $"OBJECT_ID{hint}", $"SELECT a.Grp, COUNT_BIG(*) AS Cnt {Join} WHERE a.Id % 3 = OBJECT_ID('dbo.BigTable') GROUP BY a.Grp{hint};", "SELECT a.Grp", serial));
            cases.Add(Single(kind, $"subquery{hint}", $"SELECT a.Grp, COUNT_BIG(*) AS Cnt {Join} WHERE a.Id IN (SELECT Id FROM dbo.BigTable WHERE Grp = @@TRANCOUNT) GROUP BY a.Grp{hint};", "SELECT a.Grp", serial));
            cases.Add(Single(kind, $"common table expression{hint}", $"WITH x AS (SELECT a.Id, a.Grp {Join}{tranCount}) SELECT Grp, COUNT_BIG(*) AS Cnt FROM x GROUP BY Grp{hint};", "WITH x", serial));
            cases.Add(Single(kind, $"derived table{hint}", $"SELECT x.Grp, COUNT_BIG(*) AS Cnt FROM (SELECT a.Id, a.Grp {Join}{tranCount}) x GROUP BY x.Grp{hint};", "SELECT x.Grp", serial));
            cases.Add(Single(kind, $"second union branch{hint}", $"SELECT a.Grp, COUNT_BIG(*) AS Cnt {Join} GROUP BY a.Grp UNION ALL SELECT a.Grp, COUNT_BIG(*) AS Cnt {Join}{tranCount} GROUP BY a.Grp{hint};", "SELECT a.Grp", serial));
            cases.Add(Single(kind, $"insert select{hint}", $"CREATE TABLE #o (Grp INT, Cnt BIGINT);\nINSERT #o SELECT a.Grp, COUNT_BIG(*) AS Cnt {Join}{tranCount} GROUP BY a.Grp{hint};", "INSERT #o", serial));
            cases.Add(Single(kind, $"select into variable{hint}", $"DECLARE @v BIGINT;\nSELECT @v = COUNT_BIG(*) {Join}{tranCount}{hint};", "SELECT @v", serial));
        }

        var plain = $"SELECT a.Grp, COUNT_BIG(*) AS {{0}} {Join}{tranCount} GROUP BY a.Grp";
        cases.Add(new HintCase(
            "hint on a different statement of the batch", kind,
            Hinted + string.Format(System.Globalization.CultureInfo.InvariantCulture, plain, "Second") + ";",
            [new("SELECT COUNT_BIG(*) AS Hinted", MaxDopOne, false), new("SELECT a.Grp", ReasonByKind[kind], false)]));
        cases.Add(new HintCase(
            "hint on a sibling statement inside an IF body", kind,
            "IF @@SPID > 0 BEGIN\n"
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, plain, "First") + " OPTION (MAXDOP 1);\n"
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, plain, "Second") + ";\nEND",
            [new("SELECT a.Grp, COUNT_BIG(*) AS First", MaxDopOne, false), new("SELECT a.Grp, COUNT_BIG(*) AS Second", ReasonByKind[kind], false)]));
        cases.Add(new HintCase(
            "hint on a preceding cursor", kind,
            $"DECLARE c CURSOR LOCAL STATIC FOR {Grouped} OPTION (MAXDOP 1);\n" + string.Format(System.Globalization.CultureInfo.InvariantCulture, plain, "Second") + ";",
            [new("DECLARE c", MaxDopOne, false), new("SELECT a.Grp", ReasonByKind[kind], false)]));
        cases.Add(new HintCase(
            "hint on a sibling statement inside a WHILE body", kind,
            "WHILE @@SPID > 0 BEGIN\n"
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, plain, "First") + " OPTION (MAXDOP 1);\n"
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, plain, "Second") + ";\nEND",
            [new("SELECT a.Grp, COUNT_BIG(*) AS First", MaxDopOne, false), new("SELECT a.Grp, COUNT_BIG(*) AS Second", ReasonByKind[kind], false)]));
        cases.Add(new HintCase(
            "hint on the statement before an IF EXISTS", kind,
            string.Format(System.Globalization.CultureInfo.InvariantCulture, plain, "First") + " OPTION (MAXDOP 1);\n"
            + $"IF EXISTS (SELECT 1 {Join}{tranCount}) PRINT 1;",
            [new("SELECT a.Grp, COUNT_BIG(*) AS First", MaxDopOne, false), new("IF EXISTS", ReasonByKind[kind], false)]));
        cases.Add(new HintCase(
            "hint on the statement before a SET with a subquery", kind,
            "DECLARE @v BIGINT;\n"
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, plain, "First") + " OPTION (MAXDOP 1);\n"
            + $"SET @v = (SELECT COUNT_BIG(*) {Join}{tranCount});",
            [new("SELECT a.Grp, COUNT_BIG(*) AS First", MaxDopOne, false), new("SET @v", ReasonByKind[kind], false)]));
    }

    private static void AddCommonTableExpressionIntrinsic(List<HintCase> cases)
    {
        const ForcedSerialFindingKind kind = ForcedSerialFindingKind.NonParallelizableIntrinsic;
        const string cte = "WITH x AS (SELECT a.Id, a.Grp " + Join + " WHERE a.Id % 3 = @@TRANCOUNT) ";
        foreach (var (hint, serial) in CoreHints)
        {
            cases.Add(Single(kind, $"common table expression feeding an insert{hint}", $"CREATE TABLE #o (Grp INT, Cnt BIGINT);\n{cte}INSERT #o SELECT Grp, COUNT_BIG(*) AS Cnt FROM x GROUP BY Grp{hint};", "WITH x", serial));
            cases.Add(Single(kind, $"common table expression feeding an update{hint}", $"{cte}UPDATE w SET Grp = x.Grp FROM dbo.Work w JOIN x ON x.Id = w.Id{hint};", "WITH x", serial));
            cases.Add(Single(kind, $"common table expression feeding a delete{hint}", $"{cte}DELETE w FROM dbo.Work w JOIN x ON x.Id = w.Id{hint};", "WITH x", serial));
            cases.Add(Single(kind, $"common table expression feeding a merge{hint}", $"{cte}MERGE dbo.Work AS t USING x ON t.Id = x.Id WHEN MATCHED THEN UPDATE SET Grp = x.Grp{hint};", "WITH x", serial));
        }
    }

    private static void AddCommonTableExpressionConstructs(List<HintCase> cases)
    {
        foreach (var (hint, serial) in CoreHints)
        {
            cases.Add(Single(
                ForcedSerialFindingKind.TableVariableModification,
                $"common table expression feeding an insert into a table variable{hint}",
                $"{TableVariable}WITH x AS (SELECT a.Grp, COUNT_BIG(*) AS Cnt {Join} GROUP BY a.Grp) INSERT @t SELECT Grp, Cnt FROM x{hint};", "WITH x", serial));
            cases.Add(Single(
                ForcedSerialFindingKind.OutputReturnedToClient,
                $"common table expression feeding an insert with output{hint}",
                $"WITH x AS (SELECT a.Id, a.Grp {Join}) INSERT dbo.Work (Id, Grp) OUTPUT inserted.Id SELECT Id, Grp FROM x{hint};", "WITH x", serial));
        }
    }

    private static void AddCursor(List<HintCase> cases)
    {
        const ForcedSerialFindingKind kind = ForcedSerialFindingKind.FastForwardCursor;
        foreach (var (hint, serial) in AllHints)
        {
            cases.Add(Single(kind, $"FAST_FORWARD{hint}", $"DECLARE c CURSOR LOCAL FAST_FORWARD FOR {Grouped}{hint};", "DECLARE c", serial));
        }

        foreach (var (hint, serial) in CoreHints)
        {
            cases.Add(Single(kind, $"READ_ONLY FORWARD_ONLY{hint}", $"DECLARE c CURSOR LOCAL READ_ONLY FORWARD_ONLY FOR {Grouped}{hint};", "DECLARE c", serial));
            cases.Add(Single(kind, $"FOR READ ONLY{hint}", $"DECLARE c CURSOR LOCAL FOR {Grouped} FOR READ ONLY{hint};", "DECLARE c", serial));
            cases.Add(Single(kind, $"cursor variable{hint}", $"DECLARE @c CURSOR;\nSET @c = CURSOR LOCAL FAST_FORWARD FOR {Grouped}{hint};", "SET @c", serial));
        }

        cases.Add(new HintCase(
            "hint on a different cursor", kind,
            $"DECLARE c1 CURSOR LOCAL FAST_FORWARD FOR {Grouped} OPTION (MAXDOP 1);\nDECLARE c2 CURSOR LOCAL FAST_FORWARD FOR {Grouped};",
            [new("DECLARE c1", MaxDopOne, false), new("DECLARE c2", ReasonByKind[kind], false)]));
        cases.Add(new HintCase(
            "hint on a statement after the cursor", kind,
            $"DECLARE c CURSOR LOCAL FAST_FORWARD FOR {Grouped};\n{Hinted}",
            [new("DECLARE c", ReasonByKind[kind], false), new("SELECT COUNT_BIG(*) AS Hinted", MaxDopOne, false)]));
        cases.Add(new HintCase(
            "hint on a statement before the cursor", kind,
            $"{Hinted}DECLARE c CURSOR LOCAL FAST_FORWARD FOR {Grouped};",
            [new("SELECT COUNT_BIG(*) AS Hinted", MaxDopOne, false), new("DECLARE c", ReasonByKind[kind], false)]));
    }

    private static void AddTableVariable(List<HintCase> cases)
    {
        const ForcedSerialFindingKind kind = ForcedSerialFindingKind.TableVariableModification;
        foreach (var (hint, serial) in AllHints)
        {
            cases.Add(Single(kind, $"insert into a table variable{hint}", $"{TableVariable}INSERT @t SELECT a.Grp, COUNT_BIG(*) {Join} GROUP BY a.Grp{hint};", "INSERT @t", serial));
        }

        foreach (var (hint, serial) in CoreHints)
        {
            cases.Add(Single(kind, $"update of a table variable{hint}", $"{TableVariable}UPDATE @t SET Cnt = (SELECT COUNT_BIG(*) {Join}){hint};", "UPDATE @t", serial));
            cases.Add(Single(kind, $"update through an alias{hint}", $"{TableVariable}UPDATE t SET Cnt = (SELECT COUNT_BIG(*) {Join}) FROM @t AS t{hint};", "UPDATE t", serial));
            cases.Add(Single(kind, $"delete through an alias{hint}", $"{TableVariable}DELETE t FROM @t t WHERE t.Grp IN (SELECT a.Grp {Join}){hint};", "DELETE t", serial));
            cases.Add(Single(kind, $"update through an alias inside a join{hint}", $"{TableVariable}UPDATE t SET Cnt = x.Cnt FROM ({Grouped}) x JOIN @t t ON t.Grp = x.Grp{hint};", "UPDATE t", serial));
            cases.Add(Single(kind, $"update through a derived table{hint}", $"{TableVariable}UPDATE d SET Cnt = (SELECT COUNT_BIG(*) {Join}) FROM (SELECT Cnt FROM @t) AS d{hint};", "UPDATE d", serial));
            cases.Add(Single(kind, $"update through a common table expression{hint}", $"{TableVariable}WITH w AS (SELECT Cnt FROM @t) UPDATE w SET Cnt = (SELECT COUNT_BIG(*) {Join}){hint};", "WITH w", serial));
            cases.Add(Single(kind, $"delete through a common table expression{hint}", $"{TableVariable}WITH w AS (SELECT Grp FROM @t) DELETE w WHERE Grp IN (SELECT a.Grp {Join}){hint};", "WITH w", serial));
            cases.Add(Single(kind, $"delete from a table variable{hint}", $"{TableVariable}DELETE @t WHERE Grp IN (SELECT a.Grp {Join}){hint};", "DELETE @t", serial));
            cases.Add(Single(kind, $"merge into a table variable{hint}", $"{TableVariable}MERGE @t AS t USING ({Grouped}) AS s ON t.Grp = s.Grp WHEN NOT MATCHED THEN INSERT (Grp, Cnt) VALUES (s.Grp, s.Cnt){hint};", "MERGE @t", serial));
            cases.Add(Single(kind, $"output into a table variable{hint}", $"DECLARE @o TABLE (Id INT);\nDELETE w OUTPUT deleted.Id INTO @o FROM dbo.Work w JOIN {KeyedSource} x ON x.Id = w.Id{hint};", "DELETE w", serial));
        }

        cases.Add(new HintCase(
            "update of a real table that only reads a table variable", null,
            $"{TableVariable}UPDATE w SET Grp = x.Grp FROM dbo.Work w JOIN {KeyedPairSource} x ON x.Id = w.Id LEFT JOIN @t t ON t.Grp = x.Grp;",
            [new("UPDATE w", null, false)]));
        cases.Add(new HintCase(
            "hint on a different statement of the batch", kind,
            $"{TableVariable}{Hinted}INSERT @t SELECT a.Grp, COUNT_BIG(*) {Join} GROUP BY a.Grp;",
            [new("SELECT COUNT_BIG(*) AS Hinted", MaxDopOne, false), new("INSERT @t", ReasonByKind[kind], false)]));
    }

    private static void AddOutput(List<HintCase> cases)
    {
        const ForcedSerialFindingKind kind = ForcedSerialFindingKind.OutputReturnedToClient;
        foreach (var (hint, serial) in AllHints)
        {
            cases.Add(Single(kind, $"delete output{hint}", $"DELETE w OUTPUT deleted.Id FROM dbo.Work w JOIN {KeyedSource} x ON x.Id = w.Id{hint};", "DELETE w", serial));
        }

        foreach (var (hint, serial) in CoreHints)
        {
            cases.Add(Single(kind, $"update output{hint}", $"UPDATE w SET Grp = w.Grp + 1 OUTPUT inserted.Id FROM dbo.Work w JOIN {KeyedSource} x ON x.Id = w.Id{hint};", "UPDATE w", serial));
            cases.Add(Single(kind, $"merge output{hint}", $"MERGE dbo.Work AS t USING {KeyedPairSource} AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET Grp = s.Grp + 1 OUTPUT inserted.Id{hint};", "MERGE dbo.Work", serial));
        }

        cases.Add(new HintCase(
            "hint on a different statement of the batch", kind,
            $"{Hinted}DELETE w OUTPUT deleted.Id FROM dbo.Work w JOIN {KeyedSource} x ON x.Id = w.Id;",
            [new("SELECT COUNT_BIG(*) AS Hinted", MaxDopOne, false), new("DELETE w", ReasonByKind[kind], false)]));
    }

    private static void AddWriteback(List<HintCase> cases)
    {
        const ForcedSerialFindingKind kind = ForcedSerialFindingKind.UpdatingWritebackVariable;
        foreach (var (hint, serial) in CoreHints)
        {
            cases.Add(Single(kind, $"variable accumulated over a join{hint}", $"DECLARE @v BIGINT = 0;\nSELECT @v = @v + a.Id {Join}{hint};", "SELECT @v", serial));
            cases.Add(Single(kind, $"variable accumulated from an aggregate over a join{hint}", $"DECLARE @v BIGINT = 0;\nSELECT @v = @v + SUM(a.Id) {Join}{hint};", "SELECT @v", serial));
            cases.Add(Single(null, $"variable assigned from an aggregate{hint}", $"DECLARE @v BIGINT = 0;\nSELECT @v = SUM(a.Id) {Join}{hint};", "SELECT @v", serial, parallelWithoutHint: false));
        }
    }

    private static void AddControls(List<HintCase> cases)
    {
        foreach (var (hint, serial) in CoreHints.Where(h => h.Text.Length == 0 || h.Serial))
        {
            cases.Add(Single(null, $"plain join{hint}", $"{Grouped}{hint};", "SELECT a.Grp", serial));            cases.Add(Single(null, $"static cursor{hint}", $"DECLARE c CURSOR LOCAL STATIC FOR {Grouped}{hint};", "DECLARE c", serial));
            cases.Add(Single(null, $"insert into a temp table{hint}", $"CREATE TABLE #t (Grp INT, Cnt BIGINT);\nINSERT #t {Grouped}{hint};", "INSERT #t", serial));
            cases.Add(Single(null, $"output into a temp table{hint}", $"CREATE TABLE #o (Id INT);\nDELETE w OUTPUT deleted.Id INTO #o FROM dbo.Work w JOIN {KeyedSource} x ON x.Id = w.Id{hint};", "DELETE w", serial, parallelWithoutHint: false));
        }
    }

    private static HintCase Single(
        ForcedSerialFindingKind? kind, string name, string batch, string prefix, bool serial, bool parallelWithoutHint = true) =>
        new(name, kind, batch, [new(prefix, serial ? MaxDopOne : kind is { } k ? ReasonByKind[k] : null, kind is null && !serial && parallelWithoutHint)]);

    private sealed record HintCase(string Name, ForcedSerialFindingKind? Kind, string Batch, IReadOnlyList<JudgedStatement> Statements)
    {
        public string Key => $"{Kind?.ToString() ?? "NoConstruct"}: {Name}";
    }

    private sealed record JudgedStatement(string Prefix, string? Reason, bool Parallel);
}

public abstract class ForcedSerialHintDatabase : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.BigTable (Id INT NOT NULL, Grp INT NOT NULL, Val VARCHAR(100) NOT NULL);
        GO
        CREATE TABLE dbo.Work (Id INT NOT NULL, Grp INT NOT NULL);
        GO
        """;

    protected override async Task SeedAsync()
    {
        await using var connection = await OpenConnectionAsync();
        await using var seed = new SqlCommand(
            """
            INSERT INTO dbo.BigTable (Id, Grp, Val)
            SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
                   ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100, REPLICATE('x', 50)
            FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            INSERT INTO dbo.Work (Id, Grp) SELECT Id, Grp FROM dbo.BigTable;
            CREATE STATISTICS StatsBigTableId ON dbo.BigTable (Id) WITH FULLSCAN;
            CREATE STATISTICS StatsBigTableGrp ON dbo.BigTable (Grp) WITH FULLSCAN;
            CREATE STATISTICS StatsWorkId ON dbo.Work (Id) WITH FULLSCAN;
            CREATE STATISTICS StatsWorkGrp ON dbo.Work (Grp) WITH FULLSCAN;
            UPDATE STATISTICS dbo.BigTable WITH FULLSCAN;
            UPDATE STATISTICS dbo.Work WITH FULLSCAN;
            """, connection)
        { CommandTimeout = 300 };
        await seed.ExecuteNonQueryAsync();
    }

    public SqlServerOptions Server => Options;

    public string Database => DatabaseName;

    public async Task<XDocument> ShowPlanAsync(string batch)
    {
        await using var connection = await OpenOwnSessionAsync();
        await ExecuteAsync(connection, "SET SHOWPLAN_XML ON;");
        var plans = await ReadPlansAsync(connection, batch);
        return XDocument.Parse(Assert.Single(plans));
    }

    public async Task<IReadOnlyList<XDocument>> ExecutedPlansAsync(string batch)
    {
        await using var connection = await OpenOwnSessionAsync();
        await ExecuteAsync(connection, "SET STATISTICS XML ON;");
        return [.. (await ReadPlansAsync(connection, batch)).Select(XDocument.Parse)];
    }

    private async Task<SqlConnection> OpenOwnSessionAsync()
    {
        var builder = new SqlConnectionStringBuilder(Options.BuildConnectionString(DatabaseName)) { Pooling = false };
        var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<List<string>> ReadPlansAsync(SqlConnection connection, string batch)
    {
        var plans = new List<string>();
        await using var command = new SqlCommand(batch, connection) { CommandTimeout = 120 };
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string) && reader.GetString(0) is var value && value.Contains("ShowPlanXML", StringComparison.Ordinal))
                {
                    plans.Add(value);
                }
            }
        }
        while (await reader.NextResultAsync());

        return plans;
    }
}

public sealed class ForcedSerialHintDockerDatabase : ForcedSerialHintDatabase
{
}

public sealed class ForcedSerialHintLatestDatabase : ForcedSerialHintDatabase
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}

public sealed class ForcedSerialMaxDopHintEngineAgreementOnDockerTests(ForcedSerialHintDockerDatabase database)
    : ForcedSerialMaxDopHintEngineAgreementTests(database), IClassFixture<ForcedSerialHintDockerDatabase>
{
}

public sealed class ForcedSerialMaxDopHintEngineAgreementOnLatestTests(ForcedSerialHintLatestDatabase database)
    : ForcedSerialMaxDopHintEngineAgreementTests(database), IClassFixture<ForcedSerialHintLatestDatabase>
{
}
