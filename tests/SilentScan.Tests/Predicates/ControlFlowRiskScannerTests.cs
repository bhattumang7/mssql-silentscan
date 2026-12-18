using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class ControlFlowRiskScannerTests
{
    private static IReadOnlyList<ControlFlowRiskFinding> Scan(string sql, DatabaseCatalog? catalog = null)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return ControlFlowRiskScanner.Scan(result, catalog ?? new DatabaseCatalog());
    }

    [Fact]
    public void NoLockInsideCursorDefiningSelectInTrigger_StillFiresDirtyRead()
    {

        var findings = Scan("""
            CREATE TRIGGER dbo.Trg ON dbo.T AFTER INSERT AS
            BEGIN
                DECLARE cur CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM dbo.Other WITH (NOLOCK);
                OPEN cur;
                CLOSE cur;
                DEALLOCATE cur;
            END
            """);

        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.DirtyReadIsolationHint);
    }

    [Fact]
    public void NoLockHint_Fires()
    {
        var findings = Scan("SELECT A FROM dbo.T WITH (NOLOCK);");

        var finding = Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.DirtyReadIsolationHint);
        Assert.Equal(FindingConfidence.Low, finding.Confidence);
    }

    [Fact]
    public void NoLockHintOnSessionLocalTemporaryTable_NeverFires()
    {
        var findings = Scan("CREATE TABLE #t (A INT); SELECT A FROM #t WITH (NOLOCK);");

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.DirtyReadIsolationHint);
    }

    [Fact]
    public void NoLockHintOnGlobalTemporaryTable_StillFires()
    {
        var findings = Scan("SELECT A FROM ##t WITH (NOLOCK);");

        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.DirtyReadIsolationHint);
    }

    [Fact]
    public void ReadUncommittedHint_Fires()
    {
        var findings = Scan("SELECT A FROM dbo.T WITH (READUNCOMMITTED);");

        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.DirtyReadIsolationHint);
    }

    [Fact]
    public void SetIsolationLevelReadUncommitted_Fires()
    {
        var findings = Scan("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;");

        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.DirtyReadIsolationHint);
    }

    [Fact]
    public void SetIsolationLevelReadCommitted_NeverFires()
    {
        var findings = Scan("SET TRANSACTION ISOLATION LEVEL READ COMMITTED;");

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.DirtyReadIsolationHint);
    }

    [Fact]
    public void NoTableHint_NeverFiresDirtyRead()
    {
        var findings = Scan("SELECT A FROM dbo.T;");

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.DirtyReadIsolationHint);
    }

    [Fact]
    public void AtAtIdentityReference_Fires()
    {
        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                INSERT INTO dbo.T (A) VALUES (1);
                SELECT @@IDENTITY;
            END
            """);

        var finding = Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.LegacyIdentityIntrinsic);
        Assert.Equal(FindingConfidence.Medium, finding.Confidence);
    }

    [Fact]
    public void ScopeIdentityReference_NeverFires()
    {
        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                INSERT INTO dbo.T (A) VALUES (1);
                SELECT SCOPE_IDENTITY();
            END
            """);

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.LegacyIdentityIntrinsic);
    }

    [Fact]
    public void SimpleCaseWithNoElse_Fires()
    {
        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                DECLARE @x INT = 1;
                SELECT CASE @x WHEN 1 THEN 'a' WHEN 2 THEN 'b' END;
            END
            """);

        var finding = Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
        Assert.Equal(FindingConfidence.High, finding.Confidence);
    }

    private static DatabaseCatalog CalendarCatalog(string? checkDefinition, bool isNotTrusted = false, bool isDisabled = false)
    {
        var ddl = SqlScriptParser.ParseText("ddl.sql", "CREATE TABLE dbo.Cal (D INT NOT NULL, Flag BIT NOT NULL, Name VARCHAR(10) NOT NULL);");
        var catalog = CatalogBuilder.Build([ddl]);
        if (checkDefinition is not null)
        {
            catalog.AddCheckConstraint(new CatalogCheckConstraint("CK_Cal_D", "dbo.Cal", isNotTrusted, isDisabled, checkDefinition));
        }

        return catalog;
    }

    private static string CalendarCase(string input, string whenValues) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN SELECT CASE {input} {string.Join(" ", whenValues.Split(',').Select(v => $"WHEN {v} THEN 'x'"))} END FROM dbo.Cal; END";

    [Theory]
    [InlineData("DATEPART(dw, GETDATE())", "1,2,3,4,5,6,7")]
    [InlineData("DATEPART(weekday, GETDATE())", "7,6,5,4,3,2,1")]
    [InlineData("DATEPART(QUARTER, GETDATE())", "1,2,3,4")]
    [InlineData("DATEPART(month, GETDATE())", "1,2,3,4,5,6,7,8,9,10,11,12")]
    [InlineData("DATEPART(hour, GETDATE())", "0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23")]
    [InlineData("MONTH(GETDATE())", "1,2,3,4,5,6,7,8,9,10,11,12")]
    [InlineData("Flag", "0,1")]
    public void SimpleCaseWhoseWhenValuesCoverTheInputsWholeDomain_NeverFiresMissingElse(string input, string whenValues)
    {
        var findings = Scan(CalendarCase(input, whenValues), CalendarCatalog(null));

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Theory]
    [InlineData("DATEPART(dw, GETDATE())", "1,2,3,4,5,6")]
    [InlineData("DATEPART(dw, GETDATE())", "1,2,3,4,5,5,7")]
    [InlineData("DATEPART(dw, GETDATE())", "0,1,2,3,4,5,6")]
    [InlineData("DATEPART(dayofyear, GETDATE())", "1,2,3,4,5,6,7")]
    [InlineData("DATEPART(year, GETDATE())", "1,2,3,4,5,6,7")]
    [InlineData("MONTH(GETDATE())", "1,2,3,4,5,6,7,8,9,10,11")]
    [InlineData("Flag", "1")]
    [InlineData("D", "1,2,3,4,5,6,7")]
    public void SimpleCaseWhoseWhenValuesLeaveAnInputValueUnmatched_StillFiresMissingElse(string input, string whenValues)
    {
        var findings = Scan(CalendarCase(input, whenValues), CalendarCatalog(null));

        Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Theory]
    [InlineData("([D]>=(1) AND [D]<=(7))", "1,2,3,4,5,6,7")]
    [InlineData("([D]>=(1) AND [D]<=(7))", "7,6,5,4,3,2,1,9")]
    [InlineData("([D]>=(0) AND [D]<=(6))", "0,1,2,3,4,5,6")]
    [InlineData("([D]=(1) OR [D]=(2) OR [D]=(3))", "1,2,3")]
    public void SimpleCaseOverAColumnWhoseTrustedCheckDomainIsCovered_NeverFiresMissingElse(string check, string whenValues)
    {
        var findings = Scan(CalendarCase("D", whenValues), CalendarCatalog(check));

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Theory]
    [InlineData("([D]>=(1) AND [D]<=(7))", "1,2,3,4,5,6", false, false)]
    [InlineData("([D]>=(1) AND [D]<=(7))", "1,2,3,4,5,6,7", true, false)]
    [InlineData("([D]>=(1) AND [D]<=(7))", "1,2,3,4,5,6,7", false, true)]
    [InlineData("([D]>=(1))", "1,2,3,4,5,6,7", false, false)]
    [InlineData("([D]>(0) AND [D]<(8))", "1,2,3,4,5,6", false, false)]
    public void SimpleCaseOverAColumnWhoseCheckDomainIsNotCoveredOrNotTrusted_StillFiresMissingElse(string check, string whenValues, bool isNotTrusted, bool isDisabled)
    {
        var findings = Scan(CalendarCase("D", whenValues), CalendarCatalog(check, isNotTrusted, isDisabled));

        Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Fact]
    public void SimpleCaseWithANonLiteralWhenOverACoveredDomain_StillFiresMissingElse()
    {
        var findings = Scan(
            "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v INT = 7; SELECT CASE D WHEN 1 THEN 'x' WHEN 2 THEN 'x' WHEN @v THEN 'x' END FROM dbo.Cal; END",
            CalendarCatalog("([D]>=(1) AND [D]<=(3))"));

        Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Fact]
    public void SimpleCaseWithElse_NeverFires()
    {
        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                DECLARE @x INT = 1;
                SELECT CASE @x WHEN 1 THEN 'a' WHEN 2 THEN 'b' ELSE 'c' END;
            END
            """);

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Fact]
    public void SearchedCaseWithNoElse_NeverFiresMissingElse()
    {

        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                DECLARE @x INT = 1;
                SELECT CASE WHEN @x = 1 THEN 'a' WHEN @x = 2 THEN 'b' END;
            END
            """);

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Fact]
    public void NewIdAsSimpleCaseInput_Fires()
    {
        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                SELECT CASE NEWID()
                    WHEN '00000000-0000-0000-0000-000000000000' THEN 'a'
                    WHEN '11111111-1111-1111-1111-111111111111' THEN 'c'
                    ELSE 'b'
                END;
            END
            """);

        var finding = Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.NonDeterministicCaseInput);
        Assert.Equal(FindingConfidence.High, finding.Confidence);
        Assert.Contains("NEWID", finding.DetailText);
    }

    [Fact]
    public void RandAsSimpleCaseInput_Fires()
    {
        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                SELECT CASE RAND() WHEN 0.5 THEN 'a' WHEN 0.7 THEN 'c' ELSE 'b' END;
            END
            """);

        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.NonDeterministicCaseInput);
    }

    [Theory]
    [InlineData("RAND(5)")]
    [InlineData("RAND(@seed)")]
    public void SeededRandAsSimpleCaseInput_NeverFires(string input)
    {
        var findings = Scan($"""
            CREATE PROCEDURE dbo.P @seed INT AS
            BEGIN
                SELECT CASE {input} WHEN 0.5 THEN 'a' WHEN 0.7 THEN 'b' ELSE 'c' END;
            END
            """);

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.NonDeterministicCaseInput);
    }

    [Fact]
    public void CryptGenRandomAsSimpleCaseInput_Fires()
    {
        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                SELECT CASE CRYPT_GEN_RANDOM(1) WHEN 0x00 THEN 'a' WHEN 0x01 THEN 'c' ELSE 'b' END;
            END
            """);

        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.NonDeterministicCaseInput);
    }

    [Fact]
    public void OrdinaryColumnAsSimpleCaseInput_NeverFiresNonDeterministic()
    {
        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                SELECT CASE Status WHEN 1 THEN 'a' ELSE 'b' END FROM dbo.T;
            END
            """);

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.NonDeterministicCaseInput);
    }

    [Fact]
    public void GetDateAsSimpleCaseInput_NeverFiresNonDeterministic()
    {

        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                SELECT CASE GETDATE() WHEN '2026-01-01' THEN 'a' ELSE 'b' END;
            END
            """);

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.NonDeterministicCaseInput);
    }

    [Theory]
    [InlineData("D IN (1,2)")]
    [InlineData("D = 1")]
    [InlineData("D IN (1,2) AND Name = 'a'")]
    [InlineData("D BETWEEN 1 AND 2")]
    [InlineData("(Name = 'a' AND (D = 2))")]
    public void SimpleCaseWhoseWhenValuesCoverTheWhereRestrictedValues_NeverFiresMissingElse(string where)
    {
        var findings = Scan(
            $"CREATE PROCEDURE dbo.P AS BEGIN SELECT CASE D WHEN 1 THEN 'x' WHEN 2 THEN 'x' END FROM dbo.Cal WHERE {where}; END",
            CalendarCatalog(null));

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Theory]
    [InlineData("D IN (1,2,3)")]
    [InlineData("D = 1 OR D = 2")]
    [InlineData("D IN (1,2) OR Name = 'a'")]
    [InlineData("D NOT IN (3)")]
    [InlineData("D > 0")]
    [InlineData("D BETWEEN 1 AND 3")]
    [InlineData("Name = 'a'")]
    public void SimpleCaseWhoseWhenValuesDoNotCoverTheWhereRestriction_StillFiresMissingElse(string where)
    {
        var findings = Scan(
            $"CREATE PROCEDURE dbo.P AS BEGIN SELECT CASE D WHEN 1 THEN 'x' WHEN 2 THEN 'x' END FROM dbo.Cal WHERE {where}; END",
            CalendarCatalog(null));

        Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Fact]
    public void SimpleCaseInASubquery_IsNotRestrictedByTheOuterWhere()
    {
        var findings = Scan(
            "CREATE PROCEDURE dbo.P AS BEGIN SELECT (SELECT CASE c2.D WHEN 1 THEN 'x' END FROM dbo.Cal c2) FROM dbo.Cal c WHERE c.D = 1; END",
            CalendarCatalog(null));

        Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Theory]
    [InlineData("Flag | Flag")]
    [InlineData("(Flag & Flag)")]
    [InlineData("Flag ^ (Flag | Flag)")]
    public void SimpleCaseOverBitwiseCombinationOfBitColumns_NeverFiresMissingElse(string input)
    {
        var findings = Scan(CalendarCase(input, "0,1"), CalendarCatalog(null));

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Theory]
    [InlineData("Flag | D")]
    [InlineData("D | D")]
    public void SimpleCaseOverBitwiseCombinationWithANonBitOperand_StillFiresMissingElse(string input)
    {
        var findings = Scan(CalendarCase(input, "0,1"), CalendarCatalog(null));

        Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.CaseExpressionMissingElse);
    }

    [Theory]
    [InlineData("#Work", 0)]
    [InlineData("##Work", 1)]
    [InlineData("dbo.Work", 1)]
    public void ReadCommittedLockHint_IsReportedOnlyWhereAnotherSessionCanWrite(string table, int expected)
    {
        var catalog = new DatabaseCatalog { IsReadCommittedSnapshotOn = true };

        var findings = Scan($"SELECT Id FROM {table} WITH (READCOMMITTEDLOCK);", catalog);

        Assert.Equal(expected, findings.Count(f => f.Kind == ControlFlowRiskFindingKind.ReadCommittedLockRevertsRowVersioning));
    }

    [Fact]
    public void NonDeterministicCaseInput_MessageDoesNotClaimBranchesAreUnreachable()
    {
        var findings = Scan("SELECT CASE ABS(CHECKSUM(NEWID())) % 3 WHEN 0 THEN 'a' WHEN 1 THEN 'b' WHEN 2 THEN 'c' END;");

        var finding = Assert.Single(findings, f => f.Kind == ControlFlowRiskFindingKind.NonDeterministicCaseInput);

        Assert.DoesNotContain("unreachable", finding.DetailText, StringComparison.Ordinal);
    }

    [Fact]
    public void SingleWhenOverANonDeterministicInput_NeverFires()
    {
        var findings = Scan("""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                SELECT CASE ABS(CHECKSUM(NEWID())) % 2 WHEN 0 THEN 'a' ELSE 'b' END;
            END
            """);

        Assert.DoesNotContain(findings, f => f.Kind == ControlFlowRiskFindingKind.NonDeterministicCaseInput);
    }

    [Theory]
    [InlineData("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ;", "dbo.Work", 0)]
    [InlineData("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;", "dbo.Work", 0)]
    [InlineData("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE; SET TRANSACTION ISOLATION LEVEL READ COMMITTED;", "dbo.Work", 1)]
    [InlineData("SET TRANSACTION ISOLATION LEVEL SNAPSHOT;", "dbo.Work", 1)]
    [InlineData("", "OtherDb.dbo.Work", 0)]
    [InlineData("", "Linked.OtherDb.dbo.Work", 0)]
    [InlineData("", "Here.dbo.Work", 1)]
    public void ReadCommittedLockHint_NeedsAVersionedReadInThisDatabase(string setting, string table, int expected)
    {
        var catalog = new DatabaseCatalog { IsReadCommittedSnapshotOn = true, CurrentDatabaseName = "Here" };

        var findings = Scan($"{setting} SELECT Id FROM {table} WITH (READCOMMITTEDLOCK);", catalog);

        Assert.Equal(expected, findings.Count(f => f.Kind == ControlFlowRiskFindingKind.ReadCommittedLockRevertsRowVersioning));
    }

    [Theory]
    [InlineData("INSERT INTO dbo.Plain (V) VALUES (1); SELECT @@IDENTITY;", 0)]
    [InlineData("INSERT INTO dbo.Plain (V) VALUES (1); DECLARE @i INT; SET @i = @@IDENTITY;", 0)]
    [InlineData("INSERT INTO dbo.Audited (V) VALUES (1); SELECT @@IDENTITY;", 1)]
    [InlineData("INSERT INTO dbo.Plain (V) SELECT 1; SELECT @@IDENTITY;", 1)]
    [InlineData("INSERT INTO dbo.Plain (V) VALUES (1); EXEC dbo.Other; SELECT @@IDENTITY;", 1)]
    [InlineData("INSERT INTO dbo.NoIdentity (V) VALUES (1); SELECT @@IDENTITY;", 1)]
    [InlineData("SELECT @@IDENTITY;", 1)]
    public void IdentityIntrinsic_IsSilentOnlyRightAfterAnInsertThatCannotDiverge(string sql, int expected)
    {
        var ddl = SqlScriptParser.ParseText(
            "ddl.sql",
            "CREATE TABLE dbo.Plain (Id INT IDENTITY PRIMARY KEY, V INT);\n"
            + "CREATE TABLE dbo.Audited (Id INT IDENTITY PRIMARY KEY, V INT);\n"
            + "CREATE TABLE dbo.NoIdentity (V INT);");
        var catalog = SilentScan.Core.Catalog.CatalogBuilder.Build([ddl]);
        catalog.AddTriggerEvent(new SilentScan.Core.Catalog.CatalogTriggerEvent(
            "dbo.tr", "dbo.Audited", "INSERT", IsInsteadOf: false, IsDisabled: false, IsFirst: false, IsLast: false, "ddl.sql", 1));

        var findings = Scan(sql, catalog);

        Assert.Equal(expected, findings.Count(f => f.Kind == ControlFlowRiskFindingKind.LegacyIdentityIntrinsic));
    }

    [Theory]
    [InlineData("DECLARE @b BIT = 0; IF @b = '' SELECT 1;", true)]
    [InlineData("DECLARE @t TIME = '00:00:00'; IF @t = '' SELECT 1;", true)]
    [InlineData("DECLARE @dto DATETIMEOFFSET = '1900-01-01 00:00:00 +00:00'; IF @dto = '' SELECT 1;", false)]
    public void EmptyStringComparedAsZero_FiresForBitAndTime_ButNotDateTimeOffset(string sql, bool expected)
    {
        var findings = Scan(sql, new DatabaseCatalog());

        Assert.Equal(expected, findings.Any(f => f.Kind == ControlFlowRiskFindingKind.EmptyStringComparedAsZero));
    }

    [Theory]
    [InlineData("DECLARE @d DECIMAL(10, 2) = 1.23; SELECT FORMAT(@d, 'R');")]
    [InlineData("DECLARE @m MONEY = 1.23; SELECT FORMAT(@m, 'R');")]
    [InlineData("DECLARE @t TIME = '12:34:56'; SELECT FORMAT(@t, 'H');")]
    public void FormatReturnsNull_FiresForDecimalMoneyRoundTripAndTimeSingleCharH(string sql)
    {
        var findings = Scan(sql, new DatabaseCatalog());

        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.FormatReturnsNull);
    }

    [Theory]
    [InlineData("SELECT { fn SPACE(-1) };", ControlFlowRiskFindingKind.StringBuiltinNullForLiteral)]
    [InlineData("SELECT { fn REPEAT('a', -1) };", ControlFlowRiskFindingKind.StringBuiltinNullForLiteral)]
    [InlineData("DECLARE @a INT = 1, @b INT = 2; SELECT { fn ROUND(@a / @b, 0) };", ControlFlowRiskFindingKind.IntegerQuotientRounded)]
    [InlineData("SELECT { fn RADIANS(45) };", ControlFlowRiskFindingKind.IntegerRadiansDegrees)]
    public void OdbcFunctionCall_EnforcesControlFlowRiskRules(string sql, ControlFlowRiskFindingKind expected)
    {
        var findings = Scan(sql, new DatabaseCatalog());

        Assert.Contains(findings, f => f.Kind == expected);
    }

    [Fact]
    public void DirtyReadIsolationHint_SuppressedOnDmlFromTarget_StillFiresOnJoinedSource()
    {
        const string sql = """
            UPDATE t SET t.A = u.A FROM dbo.T AS t WITH (NOLOCK) JOIN dbo.U AS u WITH (READUNCOMMITTED) ON u.Id = t.Id;
            DELETE t FROM dbo.T AS t WITH (NOLOCK);
            """;

        var findings = Scan(sql, new DatabaseCatalog())
            .Where(f => f.Kind == ControlFlowRiskFindingKind.DirtyReadIsolationHint)
            .ToList();

        var single = Assert.Single(findings);
        Assert.Equal(1, single.Line);
    }
}
