using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DateFirstDependentWeekFunctionRuleId)]
public sealed class DateFirstDependentWeekFunctionPairedOracleTests : RuleOracle
{
    private const string DatepartWeekday = "datepart-weekday";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((DateFirstDependentWeekFunctionFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(DatepartWeekday, Module("DATEPART(weekday, CAST('20240515' AS date))"), Statement),
        new("datepart-dw-abbreviation", Module("DATEPART(dw, CAST('20240515' AS date))"), Statement),
        new("datetrunc-week", Module("DATETRUNC(week, CAST('20240515' AS date))"), Statement),
        new("odbc-dayofweek", Module("{fn DAYOFWEEK(CAST('20240515' AS date))}"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(
            new("datefirst-set-in-module", ModulePinned("DATEPART(weekday, CAST('20240515' AS date))"), Statement),
            DatepartWeekday,
            Differing: finding => ((DateFirstDependentWeekFunctionFinding)finding) with { FunctionName = "DATEPART", DatePart = "weekday" },
            OwnSetup: true),
        new(
            new("datediff-week", Module("DATEDIFF(week, CAST('20240511' AS date), CAST('20240513' AS date))"), Statement),
            DatepartWeekday,
            Differing: finding => ((DateFirstDependentWeekFunctionFinding)finding) with { FunctionName = "DATEDIFF", DatePart = "week" },
            OwnSetup: true),
        new(
            new("date-bucket-week", Module("DATE_BUCKET(week, 1, CAST('20240515' AS date))"), Statement),
            DatepartWeekday,
            Differing: finding => ((DateFirstDependentWeekFunctionFinding)finding) with { FunctionName = "DATE_BUCKET", DatePart = "week" },
            OwnSetup: true),
        new(
            new("datepart-iso-week", Module("DATEPART(iso_week, CAST('20240515' AS date))"), Statement),
            DatepartWeekday,
            Differing: finding => ((DateFirstDependentWeekFunctionFinding)finding) with { FunctionName = "DATEPART", DatePart = "iso_week" },
            OwnSetup: true),
    ];

    private static string Module(string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN SELECT {expression}; END\nGO\n";

    private static string ModulePinned(string expression) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN SET DATEFIRST 7; SELECT {expression}; END\nGO\n";
}
