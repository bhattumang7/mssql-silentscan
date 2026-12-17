using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class SystemProcedureShadowingEngineAgreementTests : OracleTestFixture
{
    private const string Sql = """
        CREATE PROCEDURE dbo.sp_who @Code VARCHAR(20)
        AS
        BEGIN
            SELECT @Code;
        END
        GO
        CREATE PROCEDURE dbo.sp_whoelse @Code VARCHAR(20)
        AS
        BEGIN
            SELECT @Code;
        END
        GO
        CREATE PROCEDURE dbo.usp_CallsShadowed
        AS
        BEGIN
            DECLARE @LocalCode NVARCHAR(20) = N'日本語abc';
            EXEC sp_who @LocalCode;
        END
        GO
        CREATE PROCEDURE dbo.usp_CallsShadowedQualified
        AS
        BEGIN
            DECLARE @LocalCode NVARCHAR(20) = N'日本語abc';
            EXEC dbo.sp_who @LocalCode;
        END
        GO
        CREATE PROCEDURE dbo.usp_CallsOwn
        AS
        BEGIN
            DECLARE @LocalCode NVARCHAR(20) = N'日本語abc';
            EXEC sp_whoelse @LocalCode;
        END
        """;

    protected override string Ddl => Sql;

    [Fact]
    public async Task ASystemProcedureNameResolvesToTheSystemProcedureAndAUserProcedureNamedLikeOneIsNotTheCallee()
    {
        Assert.Equal(8145, await SqlErrorNumberAsync("EXEC dbo.sp_who @Code = 'x';"));
        Assert.Equal(8145, await SqlErrorNumberAsync("EXEC sp_who @Code = 'x';"));
        Assert.Null(await SqlErrorNumberAsync("EXEC sp_whoelse @Code = 'x';"));

        var report = await EngineAuthoritativeScan.ScanAsync(Sql);

        var findings = report.Find<ProcCallArgumentMismatchFinding>("ProcCallArgumentMismatchScanner");
        var finding = Assert.Single(findings);
        Assert.Equal("dbo.usp_CallsOwn", finding.CallerScopeQualifiedName);
        Assert.Equal("dbo.sp_whoelse", finding.CalleeQualifiedName);
    }
}
