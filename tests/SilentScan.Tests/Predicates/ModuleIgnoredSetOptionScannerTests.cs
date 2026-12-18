using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class ModuleIgnoredSetOptionScannerTests
{
    private static IReadOnlyList<ModuleIgnoredSetOptionFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return ModuleIgnoredSetOptionScanner.Scan(result, catalog);
    }

    [Fact]
    public void Fires_SetAnsiNullsOff_And_SetQuotedIdentifierOff_InsideProcedure()
    {
        const string sql = """
            CREATE PROCEDURE dbo.P
            AS
            BEGIN
                SET ANSI_NULLS OFF;
                SET QUOTED_IDENTIFIER OFF;
                SELECT 1;
            END
            """;

        var findings = Scan(sql);
        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => f.OptionName == "ANSI_NULLS" && f.RequestedSetting == "OFF");
        Assert.Contains(findings, f => f.OptionName == "QUOTED_IDENTIFIER" && f.RequestedSetting == "OFF");
    }

    [Fact]
    public void Silent_SetAnsiNullsOff_InAdHocBatch_Or_MatchingCreateSettingInProcedure()
    {
        const string sql = """
            SET ANSI_NULLS OFF;
            SELECT 1;
            GO
            CREATE PROCEDURE dbo.P
            AS
            BEGIN
                SET ANSI_NULLS ON;
                SET QUOTED_IDENTIFIER ON;
                SELECT 1;
            END
            """;

        Assert.Empty(Scan(sql));
    }
}
