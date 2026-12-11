using SilentScan.Core.Catalog;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Predicates;

public sealed class DynamicSqlParameterDeclarationsTests
{
    [Fact]
    public void TryParse_SingleParameter_ResolvesDeclaredType()
    {
        var declared = DynamicSqlParameterDeclarations.TryParse("@DisplayName nvarchar(40)");

        Assert.NotNull(declared);
        Assert.True(declared.TryGetValue("@DisplayName", out var type));
        Assert.Equal(SqlTypeCategory.NVarChar, type!.Category);
    }

    [Fact]
    public void TryParse_MultipleParametersWithOutput_ResolvesAll()
    {
        var declared = DynamicSqlParameterDeclarations.TryParse("@Id int, @Name varchar(50) OUTPUT");

        Assert.NotNull(declared);
        Assert.Equal(2, declared.Count);
        Assert.Equal(SqlTypeCategory.Int, declared["@Id"]!.Category);
        Assert.Equal(SqlTypeCategory.VarChar, declared["@Name"]!.Category);
    }

    [Fact]
    public void TryParse_CaseInsensitiveParameterNameLookup()
    {
        var declared = DynamicSqlParameterDeclarations.TryParse("@DisplayName nvarchar(40)");

        Assert.NotNull(declared);
        Assert.True(declared.ContainsKey("@displayname"));
    }

    [Fact]
    public void TryParse_MalformedDeclaration_ReturnsNull()
    {
        var declared = DynamicSqlParameterDeclarations.TryParse("this is not a parameter list $$$");

        Assert.Null(declared);
    }

    [Fact]
    public void TryParse_EmptyDeclaration_ReturnsEmptyDictionary()
    {
        var declared = DynamicSqlParameterDeclarations.TryParse(string.Empty);

        Assert.NotNull(declared);
        Assert.Empty(declared);
    }

    [Theory]
    [InlineData("@x nvarchar", SqlTypeCategory.NVarChar)]
    [InlineData("@x varchar", SqlTypeCategory.VarChar)]
    [InlineData("@x varbinary", SqlTypeCategory.VarBinary)]
    public void TryParse_UnsizedStringOrBinaryParameter_DefaultsLengthToOne(string declaration, SqlTypeCategory expectedCategory)
    {
        var declared = DynamicSqlParameterDeclarations.TryParse(declaration);

        Assert.NotNull(declared);
        var type = declared["@x"];
        Assert.NotNull(type);
        Assert.Equal(expectedCategory, type.Category);
        Assert.Equal(1, type.Length);
        Assert.True(type.LengthKnown);
    }
}
