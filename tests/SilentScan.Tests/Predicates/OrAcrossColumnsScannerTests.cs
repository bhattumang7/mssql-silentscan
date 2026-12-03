using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Predicates;

public sealed class OrAcrossColumnsScannerTests
{
    private const string JoinPrefix = "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON ";

    private const string Arms = "o.BuyerId = a.AccountId OR o.SellerId = a.AltId";

    private static CatalogColumn Col(string name, SqlType? type = null, bool nullable = false) =>
        new(name, type ?? new SqlType(SqlTypeCategory.Int), IsNullable: nullable, IsIdentity: false, IsComputed: false, IsPersisted: false);

    private static CatalogIndex Index(string name, params string[] keys) =>
        new(name, CatalogIndexKind.Index, IsUnique: false, KeyColumns: keys, IncludedColumns: []);

    private static SqlType Varchar() => new(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));

    private static SqlType Nvarchar() => new(SqlTypeCategory.NVarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));

    private static CatalogTable Table(string name, IReadOnlyList<CatalogColumn> columns, IReadOnlyList<CatalogIndex> indexes, CatalogTableKind kind = CatalogTableKind.Table, bool memoryOptimized = false) =>
        new("dbo", name, kind, columns, indexes, SourcePath: $"dbo.{name}", SourceLine: 1, IsMemoryOptimized: memoryOptimized);

    private static DatabaseCatalog Catalog(
        IReadOnlyList<CatalogIndex>? ordersIndexes = null, CatalogTableKind ordersKind = CatalogTableKind.Table, bool memoryOptimized = false)
    {
        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(Table(
            "Orders",
            [Col("OrderId"), Col("BuyerId"), Col("SellerId"), Col("Memo"), Col("Code", Varchar()), Col("Pad", Varchar())],
            ordersIndexes ??
            [
                new("PK_Orders", CatalogIndexKind.PrimaryKey, IsUnique: true, KeyColumns: ["OrderId"], IncludedColumns: []),
                Index("IX_Buyer", "BuyerId"),
                Index("IX_Seller", "SellerId"),
                Index("IX_Code", "Code"),
            ],
            ordersKind,
            memoryOptimized));
        catalog.AddOrReplace(Table(
            "Accounts",
            [Col("AccountId"), Col("AltId"), Col("Tier"), Col("CodeN", Nvarchar())],
            [new("PK_Accounts", CatalogIndexKind.PrimaryKey, IsUnique: true, KeyColumns: ["AccountId"], IncludedColumns: [])]));
        return catalog;
    }

    private static IReadOnlyList<OrAcrossColumnsFinding> Scan(string sql, DatabaseCatalog? catalog = null)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return OrAcrossColumnsScanner.Scan(result, catalog ?? Catalog());
    }

    private static string OnJoin(string condition) => JoinPrefix + condition + ";";

    [Fact]
    public void JoinOn_ArmsOnTwoIndexedColumnsReadingAnotherTable_FiresOnTheInnerTable()
    {
        var finding = Assert.Single(Scan(OnJoin(Arms)));

        Assert.Equal(OrAcrossColumnsForm.JoinOn, finding.Form);
        Assert.Equal("dbo.Orders", finding.TableQualifiedName);
        Assert.Equal("o", finding.TableAlias);
        Assert.Equal(["BuyerId", "SellerId"], finding.ArmColumns);
    }

    [Fact]
    public void JoinOn_InnerTableWrittenFirst_StillFiresOnce()
    {
        var finding = Assert.Single(Scan("SELECT 1 FROM dbo.Orders AS o JOIN dbo.Accounts AS a ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;"));

        Assert.Equal("dbo.Orders", finding.TableQualifiedName);
    }

    [Fact]
    public void JoinOn_UnqualifiedOuterColumnsAndNoAliases_Fires()
    {
        var finding = Assert.Single(Scan("SELECT AccountId FROM dbo.Accounts JOIN dbo.Orders ON BuyerId = AccountId OR SellerId = AltId;"));

        Assert.Equal("Orders", finding.TableAlias);
        Assert.Equal(["BuyerId", "SellerId"], finding.ArmColumns);
    }

    [Fact]
    public void JoinOn_BothTablesCouldBeTheInnerOne_ReportsTheOrOnce()
    {
        var catalog = Catalog();
        catalog.AddOrReplace(Table(
            "Accounts",
            [Col("AccountId"), Col("AltId"), Col("Tier"), Col("CodeN", Nvarchar())],
            [new("PK_Accounts", CatalogIndexKind.PrimaryKey, IsUnique: true, KeyColumns: ["AccountId"], IncludedColumns: []), Index("IX_Alt", "AltId")]));

        Assert.Single(Scan(OnJoin("o.BuyerId = a.AccountId OR o.SellerId = a.AltId"), catalog));
    }

    [Fact]
    public void EveryArmComparingTheSameIndexedColumnOfTheOtherTable_StaysSilentBecauseTheOtherTableCanBeTheSeekedSide()
    {
        const string SameOuterColumn = "o.BuyerId = a.AccountId OR o.SellerId = a.AccountId";
        Assert.Empty(Scan(OnJoin(SameOuterColumn)));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE " + SameOuterColumn + ");"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a CROSS APPLY (SELECT o.OrderId FROM dbo.Orders AS o WHERE " + SameOuterColumn + ") AS x;"));
        Assert.Empty(Scan("SELECT 1 FROM (SELECT AccountId FROM dbo.Accounts) AS a JOIN dbo.Orders AS o ON " + SameOuterColumn + ";"));
        Assert.Single(Scan(OnJoin("o.BuyerId = a.Tier OR o.SellerId = a.Tier")));
        Assert.Single(Scan(OnJoin("o.BuyerId = a.AccountId OR o.SellerId = a.AccountId + 1")));
    }

    [Fact]
    public void JoinOn_SelfJoin_FiresOnTheAliasWhoseColumnsDiffer()
    {
        var finding = Assert.Single(Scan("SELECT 1 FROM dbo.Orders AS x JOIN dbo.Orders AS y ON y.BuyerId = x.Memo OR y.SellerId = x.OrderId;"));

        Assert.Equal("y", finding.TableAlias);
    }

    [Fact]
    public void JoinOn_BetweenInAndRangeArms_Fires()
    {
        Assert.Single(Scan(OnJoin("o.BuyerId BETWEEN a.AccountId AND a.AltId OR o.SellerId IN (a.AccountId, a.AltId) OR o.BuyerId < a.Tier")));
    }

    [Fact]
    public void JoinOn_ParenthesizedOrAndParenthesizedArms_Fires()
    {
        Assert.Single(Scan(OnJoin("((o.BuyerId = a.AccountId) OR (o.SellerId = a.AltId))")));
    }

    [Fact]
    public void JoinOn_OneArmAConstantAndTheOtherCorrelated_Fires()
    {
        Assert.Single(Scan(OnJoin("o.BuyerId = a.AccountId OR o.SellerId = 7")));
    }

    [Fact]
    public void JoinOn_OneArmADeclaredVariable_Fires()
    {
        Assert.Single(Scan("DECLARE @p INT = 7; " + OnJoin("o.BuyerId = a.AccountId OR o.SellerId = @p + 1")));
    }

    [Fact]
    public void JoinOn_OneArmAnUndeclaredVariable_StaysSilentBecauseItsTypeIsUnknown()
    {
        Assert.Empty(Scan(OnJoin("o.BuyerId = a.AccountId OR o.SellerId = @p")));
    }

    [Fact]
    public void JoinOn_UnindexedConjunctBesideTheOr_Fires()
    {
        Assert.Single(Scan(OnJoin("o.Pad = 'x' AND (" + Arms + ")")));
    }

    [Fact]
    public void JoinOn_LeftJoinNullSupplyingTable_Fires()
    {
        Assert.Single(Scan("SELECT 1 FROM dbo.Accounts AS a LEFT JOIN dbo.Orders AS o ON " + Arms + ";"));
    }

    [Fact]
    public void JoinOn_RightJoinNullSupplyingTable_Fires()
    {
        Assert.Single(Scan("SELECT 1 FROM dbo.Orders AS o RIGHT JOIN dbo.Accounts AS a ON " + Arms + ";"));
    }

    [Fact]
    public void JoinOn_PreservedSideOfOuterJoinAndFullJoin_StaysSilent()
    {
        Assert.Empty(Scan("SELECT 1 FROM dbo.Orders AS o LEFT JOIN dbo.Accounts AS a ON " + Arms + ";"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a RIGHT JOIN dbo.Orders AS o ON " + Arms + ";"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a FULL JOIN dbo.Orders AS o ON " + Arms + ";"));
    }

    [Fact]
    public void JoinOn_ThirdTableJoinedOnItsKey_FiresOnlyOnTheTableWithoutAnotherJoinKey()
    {
        var finding = Assert.Single(Scan(
            "SELECT 1 FROM dbo.Orders AS p JOIN dbo.Accounts AS a ON a.AccountId = p.OrderId JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = p.OrderId;"));

        Assert.Equal("o", finding.TableAlias);
    }

    [Fact]
    public void JoinOn_SeekableConjunctOnALeadingKey_StaysSilent()
    {
        Assert.Empty(Scan(OnJoin("o.OrderId = a.AccountId AND (" + Arms + ")")));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON " + Arms + " WHERE o.OrderId = 5;"));
    }

    [Fact]
    public void JoinOn_EqualityJoinKeyBesideTheOr_StaysSilent()
    {
        Assert.Empty(Scan(OnJoin("o.Memo = a.AltId AND (" + Arms + ")")));
    }

    [Fact]
    public void SameColumnArmsInListUncorrelatedAndNullArms_StaySilent()
    {
        Assert.Empty(Scan(OnJoin("o.BuyerId = a.AccountId OR o.BuyerId = a.AltId")));
        Assert.Empty(Scan(OnJoin("o.BuyerId IN (a.AccountId, a.AltId)")));
        Assert.Empty(Scan(OnJoin("o.BuyerId = 5 OR o.SellerId = 7")));
        Assert.Empty(Scan(OnJoin("o.BuyerId = a.AccountId OR o.BuyerId IS NULL")));
    }

    [Fact]
    public void ArmsThatAreConjunctionsInequalitiesOrWrapped_StaySilent()
    {
        Assert.Empty(Scan(OnJoin("(o.BuyerId = a.AccountId AND o.Memo > 0) OR o.SellerId = a.AltId")));
        Assert.Empty(Scan(OnJoin("o.BuyerId <> a.AccountId OR o.SellerId = a.AltId")));
        Assert.Empty(Scan(OnJoin("ABS(o.BuyerId) = a.AccountId OR o.SellerId = a.AltId")));
        Assert.Empty(Scan(OnJoin("o.BuyerId = a.AccountId OR o.SellerId = (SELECT MAX(AltId) FROM dbo.Accounts)")));
        Assert.Empty(Scan(OnJoin("o.BuyerId = o.SellerId OR o.SellerId = a.AltId")));
    }

    [Fact]
    public void ArmColumnWithoutAnIndexLead_StaysSilent()
    {
        Assert.Empty(Scan(OnJoin("o.BuyerId = a.AccountId OR o.Memo = a.AccountId")));
    }

    [Fact]
    public void ArmColumnIndexThatIsDisabledFilteredOrNotLeading_StaysSilent()
    {
        var pk = new CatalogIndex("PK_Orders", CatalogIndexKind.PrimaryKey, IsUnique: true, KeyColumns: ["OrderId"], IncludedColumns: []);

        Assert.Empty(Scan(OnJoin(Arms), Catalog([pk, Index("IX_Buyer", "BuyerId") with { IsDisabled = true }, Index("IX_Seller", "SellerId")])));
        Assert.Empty(Scan(OnJoin(Arms), Catalog([pk, Index("IX_Buyer", "BuyerId") with { IsFiltered = true }, Index("IX_Seller", "SellerId")])));
        Assert.Empty(Scan(OnJoin(Arms), Catalog([pk, Index("IX_Buyer", "Memo", "BuyerId"), Index("IX_Seller", "SellerId")])));
        Assert.Single(Scan(OnJoin(Arms), Catalog([pk, Index("IX_Buyer", "BuyerId", "Memo"), Index("IX_Seller", "SellerId")])));
    }

    [Fact]
    public void ArmComparedWithATypeThatConvertsTheColumn_StaysSilent()
    {
        Assert.Empty(Scan(OnJoin("o.Code = a.CodeN OR o.SellerId = a.AltId")));
    }

    [Fact]
    public void InnerTableThatIsNotAnOrdinaryBaseTable_StaysSilent()
    {
        Assert.Empty(Scan(OnJoin(Arms), Catalog(ordersKind: CatalogTableKind.TemporaryTable)));
        Assert.Empty(Scan(OnJoin(Arms), Catalog(memoryOptimized: true)));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a JOIN dbo.Missing AS o ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a JOIN (SELECT BuyerId, SellerId FROM dbo.Orders) AS o ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;"));
        Assert.Empty(Scan("WITH Orders AS (SELECT BuyerId, SellerId FROM dbo.Orders) SELECT 1 FROM dbo.Accounts AS a JOIN Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;"));
    }

    [Fact]
    public void SeekHintsOnTheInnerTable_StaySilentButOtherHintsDoNot()
    {
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a JOIN dbo.Orders AS o WITH (FORCESEEK) ON " + Arms + ";"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a JOIN dbo.Orders AS o WITH (FORCESCAN) ON " + Arms + ";"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a JOIN dbo.Orders AS o WITH (INDEX(IX_Buyer)) ON " + Arms + ";"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON " + Arms + " OPTION (TABLE HINT(o, FORCESEEK));"));
        Assert.Single(Scan("SELECT 1 FROM dbo.Accounts AS a JOIN dbo.Orders AS o WITH (NOLOCK) ON " + Arms + ";"));
        Assert.Single(Scan("SELECT 1 FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON " + Arms + " OPTION (MAXDOP 1);"));
    }

    [Fact]
    public void InlineHintOnTheOuterTable_DoesNotSilenceTheInnerTable()
    {
        Assert.Single(Scan("SELECT 1 FROM dbo.Accounts AS a WITH (FORCESCAN) JOIN dbo.Orders AS o ON " + Arms + ";"));    }

    [Fact]
    public void CrossApply_PlainSubqueryOverOneTable_Fires()
    {
        var finding = Assert.Single(Scan(
            "SELECT 1 FROM dbo.Accounts AS a CROSS APPLY (SELECT o.OrderId FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId) AS x;"));

        Assert.Equal(OrAcrossColumnsForm.CrossApplySubquery, finding.Form);
        Assert.Equal("dbo.Orders", finding.TableQualifiedName);
        Assert.Equal("o", finding.TableAlias);
    }

    [Fact]
    public void CrossApply_UnqualifiedColumnsAndStarSelectList_Fires()
    {
        Assert.Single(Scan("SELECT 1 FROM dbo.Accounts CROSS APPLY (SELECT * FROM dbo.Orders WHERE BuyerId = AccountId OR SellerId = AltId) AS x;"));
    }

    [Fact]
    public void CrossApply_RowShapingOuterApplyOrExtraTables_StaysSilent()
    {
        const string Where = " WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId";
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a OUTER APPLY (SELECT o.OrderId FROM dbo.Orders AS o" + Where + ") AS x;"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a CROSS APPLY (SELECT TOP (1) o.OrderId FROM dbo.Orders AS o" + Where + ") AS x;"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a CROSS APPLY (SELECT DISTINCT o.OrderId FROM dbo.Orders AS o" + Where + ") AS x;"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a CROSS APPLY (SELECT COUNT(*) AS N FROM dbo.Orders AS o" + Where + ") AS x;"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a CROSS APPLY (SELECT o.OrderId FROM dbo.Orders AS o" + Where + " ORDER BY o.OrderId OFFSET 0 ROWS) AS x;"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a CROSS APPLY (SELECT o.OrderId FROM dbo.Orders AS o JOIN dbo.Accounts AS b ON b.AccountId = o.Memo" + Where + ") AS x;"));
    }

    [Fact]
    public void CrossApply_ArmsThatReadNoOuterColumn_StaySilent()
    {
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a CROSS APPLY (SELECT o.OrderId FROM dbo.Orders AS o WHERE o.BuyerId = 5 OR o.SellerId = 7) AS x;"));
    }

    [Fact]
    public void CorrelatedExists_TopLevelConjunctOfTheWhere_Fires()
    {
        var finding = Assert.Single(Scan(
            "SELECT 1 FROM dbo.Accounts AS a WHERE a.Tier = 1 AND EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId);"));

        Assert.Equal(OrAcrossColumnsForm.CorrelatedExistsSubquery, finding.Form);
        Assert.Equal("dbo.Orders", finding.TableQualifiedName);
    }

    [Fact]
    public void CorrelatedExists_UnindexedConjunctInsideTheSubquery_Fires()
    {
        Assert.Single(Scan("SELECT 1 FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.Memo > 5 AND (o.BuyerId = a.AccountId OR o.SellerId = a.AltId));"));
    }

    [Fact]
    public void CorrelatedExists_NegatedOrUnderOrOrInTheSelectListOrSeekableConjunct_StaysSilent()
    {
        const string Inner = "(SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId)";
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a WHERE NOT EXISTS " + Inner + ";"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a WHERE a.Tier = 2 OR EXISTS " + Inner + ";"));
        Assert.Empty(Scan("SELECT CASE WHEN EXISTS " + Inner + " THEN 1 ELSE 0 END FROM dbo.Accounts AS a;"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.OrderId = a.AccountId AND (o.BuyerId = a.AccountId OR o.SellerId = a.AltId));"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId) OR EXISTS (SELECT 1 FROM dbo.Orders AS p WHERE p.SellerId = a.AltId);"));
    }

    [Fact]
    public void CorrelatedExists_ArmsReadingOnlyTheInnerTableOrConstants_StaySilent()
    {
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = 5 OR o.SellerId = 7);"));
        Assert.Empty(Scan("SELECT 1 FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = o.Memo OR o.SellerId = 7);"));
    }

    [Fact]
    public void Join_OuterReferenceFromAnEnclosingQuery_StaysSilent()
    {
        Assert.Empty(Scan(
            "SELECT 1 FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Accounts AS b JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId);"));
    }

    [Fact]
    public void DataModificationStatementsWithTableHintOption_StaySilent()
    {
        Assert.Empty(Scan(
            "INSERT INTO dbo.Accounts (AccountId, AltId, Tier, CodeN) SELECT a.AccountId, 1, 1, N'x' FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON " + Arms + " OPTION (TABLE HINT(o, FORCESEEK));"));
        Assert.Single(Scan(
            "INSERT INTO dbo.Accounts (AccountId, AltId, Tier, CodeN) SELECT a.AccountId, 1, 1, N'x' FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON " + Arms + ";"));
    }

    [Fact]
    public void InsideAProcedureBody_ReportsTheOrAtItsOwnLine()
    {
        var finding = Assert.Single(Scan(
            "CREATE PROCEDURE dbo.P AS BEGIN\nSELECT a.AccountId\nFROM dbo.Accounts AS a\nJOIN dbo.Orders AS o ON " + Arms + ";\nEND"));

        Assert.Equal(4, finding.Line);
    }
}
