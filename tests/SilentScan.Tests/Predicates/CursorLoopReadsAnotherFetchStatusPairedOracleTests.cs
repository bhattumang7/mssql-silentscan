using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskCursorLoopReadsAnotherFetchStatusRuleId)]
public sealed class CursorLoopReadsAnotherFetchStatusPairedOracleTests : RuleOracle
{
    private const string InnerLoop = "inner-cursor-loop-after-the-outer-fetch";
    private const string InnerFetch = "another-cursor-fetch-after-the-outer-fetch";

    private const string Statement = "EXEC dbo.P;";

    private const string FetchOuter = "FETCH NEXT FROM o INTO @a;";

    private const string Inner =
        "DECLARE i CURSOR LOCAL STATIC FOR SELECT 1; OPEN i; FETCH NEXT FROM i INTO @b; WHILE @@FETCH_STATUS = 0 FETCH NEXT FROM i INTO @b; CLOSE i; DEALLOCATE i;";

    private const string Unprimed = "second-loop-without-its-own-first-fetch";

    private const string SecondLoop = "WHILE @@FETCH_STATUS = 0\nBEGIN\nFETCH NEXT FROM d INTO @b;\nSET @n += 1;\nEND";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "PRINT 'never written';" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(InnerLoop, Module($"{FetchOuter}\n{Inner}"), Statement),
        new(Unprimed, TwoLoops(SecondLoop), Statement),
        new(InnerFetch, Module($"{FetchOuter}\nDECLARE e CURSOR LOCAL STATIC FOR SELECT 1 WHERE 1 = 0; OPEN e; FETCH NEXT FROM e INTO @b; CLOSE e; DEALLOCATE e;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        Silent("outer-fetch-is-the-last-fetch", $"{Inner}\n{FetchOuter}"),
        Silent("fetch-of-the-same-cursor-after-the-inner-loop", $"{Inner}\n{FetchOuter}\nPRINT 'x';"),
        new(new("second-loop-primed", TwoLoops("FETCH NEXT FROM d INTO @b;\n" + SecondLoop), Statement), Unprimed,
            finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = SecondLoop, ReplacementFragmentText = SecondLoop + " " },
            OwnSetup: true),
    ];

    private static string TwoLoops(string second) =>
        "CREATE TABLE dbo.R (I INT NOT NULL);\nGO\nINSERT INTO dbo.R (I) VALUES (1), (2), (3);\nGO\n"
        + "CREATE PROCEDURE dbo.P AS BEGIN\nDECLARE @a INT, @b INT, @n INT = 0;\n"
        + "DECLARE o CURSOR LOCAL STATIC FOR SELECT I FROM dbo.R; OPEN o; FETCH NEXT FROM o INTO @a;\n"
        + "WHILE @@FETCH_STATUS = 0 FETCH NEXT FROM o INTO @a;\n"
        + "DECLARE d CURSOR LOCAL STATIC FOR SELECT I FROM dbo.R; OPEN d;\n"
        + $"{second}\nSELECT @n AS V;\nEND\nGO\n";

    private static SilentCase Silent(string name, string body) =>
        new(new(name, Module(body), Statement), InnerLoop,
            finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = body, ReplacementFragmentText = body + " " },
            OwnSetup: true);

    private static string Module(string body) =>
        "CREATE TABLE dbo.R (I INT NOT NULL);\nGO\nINSERT INTO dbo.R (I) VALUES (1), (2), (3);\nGO\n"
        + "CREATE PROCEDURE dbo.P AS BEGIN\nDECLARE @a INT, @b INT, @n INT = 0;\n"
        + "DECLARE o CURSOR LOCAL STATIC FOR SELECT I FROM dbo.R; OPEN o; FETCH NEXT FROM o INTO @a;\n"
        + $"WHILE @@FETCH_STATUS = 0\nBEGIN\nSET @n += 1;\n{body}\nEND\nSELECT @n AS V;\nEND\nGO\n";
}
