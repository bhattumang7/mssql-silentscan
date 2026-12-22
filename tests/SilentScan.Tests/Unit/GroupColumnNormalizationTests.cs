using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class GroupColumnNormalizationTests
{
    private const double Limit = 1.0;

    private sealed class Directory : GroupColumnDirectory
    {
        public HashSet<int> Unregistered { get; } = [];

        public Dictionary<int, object> Tables { get; } = [];

        public override bool IsRegistered(ColRefId column) => !Unregistered.Contains(column.Value);

        public override object? OwningTable(ColRefId column) => Tables.GetValueOrDefault(column.Value);
    }

    private static ColRefId C(int id) => new(id);

    private static ColRefSet Set(params int[] ids) => ColRefSet.From(ids.Select(C));

    private static ColRefId?[] Columns(params int?[] ids) => [.. ids.Select(id => id is { } value ? C(value) : (ColRefId?)null)];

    private static GroupKeys Keys(params int[][] keyPerGroup) => new(
        Enumerable.Range(0, keyPerGroup.Length).ToHashSet(),
        [.. keyPerGroup.Select(key => new GroupKeyGroup([[.. key.Select(C)]], null))]);

    private static GroupColumnNormalization Build(
        GroupKeys? keys = null,
        ColumnEquivalences? equivalences = null,
        double maximum = 100,
        ColRefSet constants = default,
        Directory? directory = null) => new()
        {
            Directory = directory ?? new Directory(),
            MaximumRows = maximum,
            ConstantRowLimit = Limit,
            OutputColumns = Set(1, 2, 3, 4, 5),
            ConstantColumns = constants,
            Equivalences = equivalences,
            Keys = keys,
        };

    private static ColumnEquivalences Classes(params int[][] classes) => new([.. classes.Select(c => Set(c))], ColRefSet.Empty);

    [Theory]
    [InlineData(1, true)]
    [InlineData(6, false)]
    public void OutputMembership(int column, bool expected) => Assert.Equal(expected, Build().IsOutput(C(column)));

    [Fact]
    public void NullColumnIsNotOutput() => Assert.False(Build().IsOutput(null));

    [Theory]
    [InlineData(1.0, true)]
    [InlineData(0.5, true)]
    [InlineData(2.0, false)]
    [InlineData(double.NaN, false)]
    public void RowLimitMakesColumnsConstant(double maximum, bool expected) =>
        Assert.Equal(expected, Build(maximum: maximum).IsConstant(C(1)));

    [Fact]
    public void ConstantSetsAreBothConsulted()
    {
        var target = Build(equivalences: new([], Set(2)), constants: Set(1));
        Assert.True(target.IsConstant(C(1)));
        Assert.True(target.IsConstant(C(2)));
        Assert.False(target.IsConstant(C(3)));
        Assert.False(target.IsConstant(null));
        Assert.False(Build().IsConstant(C(2)));
    }

    [Fact]
    public void RepresentativeIsFirstRegisteredMemberOfFirstClass()
    {
        var directory = new Directory();
        directory.Unregistered.Add(1);
        var target = Build(equivalences: Classes([1, 2, 3], [3, 4]), directory: directory);
        Assert.Equal(C(2), target.Representative(C(3)));
        Assert.Equal(C(5), target.Representative(C(5)));
        Assert.Null(target.Representative(null));
        Assert.Equal(C(3), Build().Representative(C(3)));
        directory.Unregistered.Add(2);
        directory.Unregistered.Add(3);
        Assert.Equal(C(3), target.Representative(C(3)));
    }

    [Fact]
    public void FunctionalDependency()
    {
        object table = new();
        var directory = new Directory();
        directory.Tables[1] = table;
        directory.Tables[2] = new object();
        directory.Tables[3] = table;
        directory.Tables[4] = new object();
        var target = Build(equivalences: Classes([2, 3]), directory: directory);
        Assert.True(target.IsFunctionallyDependent(null, C(5)));
        Assert.False(target.IsFunctionallyDependent(table, C(5)));
        Assert.True(target.IsFunctionallyDependent(table, C(1)));
        Assert.True(target.IsFunctionallyDependent(table, C(2)));
        Assert.False(target.IsFunctionallyDependent(table, C(4)));
        Assert.False(Build(directory: directory).IsFunctionallyDependent(table, C(2)));
    }

    [Fact]
    public void HiddenDuplicateAndRepeatedEmptyEntriesAreRemoved()
    {
        var columns = Columns(6, 1, 1, null);
        var result = Build().Normalize(columns, GroupColumnNormalization.DistinctMode);
        Assert.Equal(Columns(null, 1, null, null), columns);
        Assert.Equal(new ColumnNormalization(1, false, false), result);
    }

    [Fact]
    public void RepresentativeReplacesAndReports()
    {
        var columns = Columns(2, 1);
        var result = Build(equivalences: Classes([1, 2])).Normalize(columns, GroupColumnNormalization.DistinctMode);
        Assert.Equal(Columns(1, null), columns);
        Assert.Equal(new ColumnNormalization(1, true, false), result);
    }

    [Fact]
    public void ConstantsAreRemoved()
    {
        var columns = Columns(1, 2);
        var result = Build(constants: Set(1)).Normalize(columns, GroupColumnNormalization.DistinctMode);
        Assert.Equal(Columns(null, 2), columns);
        Assert.Equal(1, result.Remaining);
    }

    [Fact]
    public void DistinctModeKeepsOnlyKeyPositions()
    {
        var columns = Columns(3, 1, 2);
        var result = Build(Keys([1])).Normalize(columns, GroupColumnNormalization.DistinctMode);
        Assert.Equal(Columns(null, 1, null), columns);
        Assert.Equal(new ColumnNormalization(1, false, true), result);
    }

    [Fact]
    public void CompactModeDropsEverythingAfterTheKey()
    {
        var columns = Columns(3, 1, 2);
        var result = Build(Keys([1])).Normalize(columns, GroupColumnNormalization.CompactMode);
        Assert.Equal(Columns(3, 1, null), columns);
        Assert.Equal(new ColumnNormalization(2, false, true), result);
    }

    [Fact]
    public void MissingKeyColumnIsNotDistinct()
    {
        var columns = Columns(3, 2);
        Assert.False(Build(Keys([1])).Normalize(columns, GroupColumnNormalization.CompactMode).Distinct);
        Assert.Equal(Columns(3, 2), columns);
    }

    [Fact]
    public void EveryFullKeyGroupMustMatch()
    {
        Assert.False(Build(Keys([1], [2])).IsDistinct([C(1)]));
        Assert.True(Build(Keys([1], [2])).IsDistinct([C(1), C(2)]));
    }

    [Fact]
    public void GroupOutsideFullKeySetDoesNotCover()
    {
        var keys = new GroupKeys(new HashSet<int> { 1 }, Keys([1], [2]).Groups);
        var columns = Columns(1, 2);
        Build(keys).Normalize(columns, GroupColumnNormalization.DistinctMode);
        Assert.Equal(Columns(null, 2), columns);
    }

    [Fact]
    public void WithoutFullKeyNothingIsDistinct()
    {
        var keys = new GroupKeys(new HashSet<int>(), Keys([1]).Groups);
        var columns = Columns(1, 2);
        Assert.False(Build(keys).Normalize(columns, GroupColumnNormalization.CompactMode).Distinct);
        Assert.Equal(Columns(1, 2), columns);
    }

    [Theory]
    [InlineData(new[] { 1, 2 }, new[] { 3 }, 3)]
    [InlineData(new[] { 3 }, new[] { 1, 2 }, 3)]
    public void ShortestPrefixKeyWins(int[] first, int[] second, int survivor)
    {
        var keys = new GroupKeys(new HashSet<int> { 0 }, [new GroupKeyGroup([[.. first.Select(C)], [.. second.Select(C)]], null)]);
        var columns = Columns(3, 1, 2);
        Build(keys).Normalize(columns, GroupColumnNormalization.DistinctMode);
        Assert.Equal(Columns(survivor, null, null), columns);
    }

    [Fact]
    public void TieGoesToTheKeyWithFewerColumns()
    {
        var keys = new GroupKeys(new HashSet<int> { 0 }, [new GroupKeyGroup([[C(1), C(2)], [C(2)]], null)]);
        var columns = Columns(1, 2);
        Build(keys).Normalize(columns, GroupColumnNormalization.DistinctMode);
        Assert.Equal(Columns(null, 2), columns);
    }

    [Fact]
    public void ConstantKeyColumnCountsAsPresent()
    {
        var columns = Columns(2);
        Assert.True(Build(Keys([1, 2]), constants: Set(1)).Normalize(columns, GroupColumnNormalization.DistinctMode).Distinct);
    }

    [Theory]
    [InlineData(GroupColumnNormalization.DistinctMode, null, 1, null)]
    [InlineData(GroupColumnNormalization.CompactMode, 2, 1, null)]
    [InlineData(2, 2, 1, null)]
    public void DependentColumnsOfTheChosenTable(int mode, int? first, int second, int? third)
    {
        object table = new();
        var directory = new Directory();
        directory.Tables[1] = table;
        directory.Tables[2] = table;
        directory.Tables[3] = table;
        var keys = new GroupKeys(new HashSet<int>(), [new GroupKeyGroup([[C(1)]], table)]);
        var columns = Columns(2, 1, 3);
        var result = Build(keys, directory: directory).Normalize(columns, mode);
        Assert.Equal(Columns(first, second, third), columns);
        Assert.False(result.Distinct);
    }

    [Fact]
    public void DistinctTest()
    {
        Assert.True(Build(maximum: Limit).IsDistinct(null));
        Assert.False(Build(maximum: 0.5).IsDistinct(null));
        Assert.False(Build().IsDistinct([C(1)]));
        Assert.False(Build(Keys()).IsDistinct([C(1)]));
        Assert.False(Build(Keys([1])).IsDistinct(null));
        Assert.False(Build(Keys([1])).IsDistinct([]));
        Assert.True(Build(Keys([1])).IsDistinct([C(1)]));
        Assert.False(Build(Keys([1])).IsDistinct([C(2)]));
    }
}
