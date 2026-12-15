using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskFormatReturnsNullRuleId)]
public sealed class FormatReturnsNullPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("time-with-an-unescaped-colon", Module("FORMAT(Tm, 'hh:mm')"), Statement),
        new("decimal-with-d-specifier", Module("FORMAT(D, 'D5')"), Statement),
        new("integer-with-r-specifier", Module("FORMAT(I, 'R')"), Statement),
        new("time-with-a-meridiem-designator", Module("FORMAT(Tm, 'tt')"), Statement),
        new("time-with-a-single-custom-letter", Module("FORMAT(Tm, 'h')"), Statement),
        new("integer-with-an-unknown-standard-letter", Module("FORMAT(I, 'Z')"), Statement),
        new("float-with-d-specifier", Module("FORMAT(Fl, 'D')"), Statement),
        new("datetime-with-an-unknown-single-letter", Module("FORMAT(Dt, 'x')"), Statement),
        new("datetime-with-an-unterminated-quote", Module("FORMAT(Dt, 'yyyy''')"), Statement),
        new("datetime-with-eight-fraction-digits", Module("FORMAT(Dt, 'ffffffff')"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("time-with-an-escaped-colon", Module("FORMAT(Tm, 'hh\\:mm')"), Statement), "time-with-an-unescaped-colon", OwnSetup: true),
        new(new("integer-with-d-specifier", Module("FORMAT(I, 'D5')"), Statement), "time-with-an-unescaped-colon", OwnSetup: true),
        new(new("datetime-with-a-colon", Module("FORMAT(Dt, 'HH:mm')"), Statement), "time-with-an-unescaped-colon", OwnSetup: true),
        new(new("float-with-r-specifier", Module("FORMAT(Fl, 'R')"), Statement), "time-with-an-unescaped-colon", OwnSetup: true),
        new(new("datetime-with-a-custom-pattern", Module("FORMAT(Dt, 'yyyy-MM-dd HH:mm')"), Statement), "time-with-an-unescaped-colon", OwnSetup: true),
        new(new("datetime-with-a-standard-letter", Module("FORMAT(Dt, 'G')"), Statement), "time-with-an-unescaped-colon", OwnSetup: true),
        new(new("time-with-a-quoted-literal", Module("FORMAT(Tm, 'hh''h''mm')"), Statement), "time-with-an-unescaped-colon", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, Tm TIME(0) NOT NULL, Dt DATETIME2(0) NOT NULL, D DECIMAL(10,2) NOT NULL, Fl FLOAT NOT NULL);\nGO\nINSERT INTO dbo.T (I, Tm, Dt, D, Fl) VALUES (5, '14:05:00', '2024-03-05T14:05:00', 12.50, 1.5);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
