using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ExpressionCopierTests
{
    private readonly object _arena = new();

    private sealed class Map : ValueReferenceMap
    {
        public BoundExpression? Nested { get; set; }

        public List<string> Log { get; } = [];

        public ValueReferenceMap? Created { get; private set; }

        public ValueReference? Mapped { get; set; }

        public TableMetadata? MappedTable { get; set; }

        public override BoundExpression? NestedSource() => Nested;

        public override ValueReferenceMap CreateNestedMap() => Created = new Map();

        public override ValueReference? MapReference(ValueReference? reference)
        {
            Log.Add("reference");
            return Mapped ?? reference;
        }

        public override TableMetadata MapTable(TableMetadata table) => MappedTable!;

        public override void PrepareTableCopy(TableMetadata table, object arena) => Log.Add("prepare");

        public override uint NextReferenceNumber() => 9;
    }

    private sealed class Table : TableMetadata
    {
        public List<string> Log { get; } = [];

        public override void RebindTableVariable(string name) => Log.Add($"rebind {name}");

        public override void AttachSessionObject() => Log.Add("session");

        public override void SetExpression(BoundExpression expression) => Log.Add("expression");
    }

    private sealed class Special : BoundOperator, ILocatorTableOperator, ICursorTableOperator
    {
        private readonly int _classNo;

        public Special(int classNo)
            : base(new object(), BoundOperator.EmptyType, 1, 0) => _classNo = classNo;

        public override int ClassNo => _classNo;

        public TableMetadata? Table { get; init; }

        public bool HasSecondReference { get; init; }

        public byte CursorFlags { get; init; }

        public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) =>
            new Special(_classNo) { Table = Table };

        public override void AfterCopy(BoundExpression node)
        {
        }
    }

    private BoundExpression Identifier(ValueReference value) => new(new IdentifierOperator(_arena, TypeInfoConstruction.Init(TdsTypeCode.SqlInt), 0, value));

    private static ValueReference CopiedValue(BoundExpression node) => ((IdentifierOperator)node.Operator).Value;

    private BoundExpression Copy(BoundExpression source, object? arena = null, ValueReferenceMap? map = null, RewriteEnvironment? environment = null) =>
        ExpressionCopier.Copy(source, arena ?? _arena, map, null, environment ?? new RewriteEnvironment());

    [Theory]
    [InlineData(0x34e1fUL, 1)]
    [InlineData(0x34e20UL, 0)]
    public void CopyReportsAnExhaustedStackAndGoesOn(ulong available, int errors)
    {
        var environment = new RewriteEnvironment { AvailableStackBytes = available };
        Assert.NotNull(Copy(new BoundExpression(new StubOperator(BoundOperator.EmptyType)), environment: environment));
        Assert.Equal(errors, environment.Errors.Count(e => e == 440));
    }

    [Fact]
    public void CopyKeepsEmptyChildSlotsAndRecordsOnlyKnownSources()
    {
        var child = new BoundExpression(new StubOperator(BoundOperator.EmptyType));
        var source = new BoundExpression(new StubOperator(BoundOperator.EmptyType), child, null);
        var replacements = new Dictionary<BoundExpression, BoundExpression> { [child] = child };
        var copy = ExpressionCopier.Copy(source, _arena, null, replacements, new RewriteEnvironment());
        Assert.Null(copy.Children[1]);
        Assert.Same(copy.Children[0], replacements[child]);
        Assert.False(replacements.ContainsKey(source));
    }

    [Fact]
    public void CopyOfAColumnSharesAVariableInTheSameArenaAndCopiesItElsewhere()
    {
        var variable = new VariableValueReference("@v", 3) { VariableBits = 0x401, Word80 = 5, WordB8 = 6 };
        var source = Identifier(variable);
        Assert.Same(variable, CopiedValue(Copy(source)));
        var other = (VariableValueReference)CopiedValue(Copy(source, new object()));
        Assert.NotSame(variable, other);
        Assert.Equal((0x401, 5UL, 6u, 3), (other.VariableBits, other.Word80, other.WordB8, other.CollationWord));
    }

    [Fact]
    public void CopyAlwaysDuplicatesAFixedColumnAndKeepsTwoNameBits()
    {
        var column = new FixedColumnValueReference("c", 1, ["t"], 4) { NameFlags = 0xf, ObjectNameDropped = 1 };
        var copy = (FixedColumnValueReference)CopiedValue(Copy(Identifier(column)));
        Assert.NotSame(column, copy);
        Assert.Equal((12, 0, 4), (copy.NameFlags, copy.ObjectNameDropped, copy.ColumnWord));
        Assert.Null(((FixedColumnValueReference)CopiedValue(Copy(Identifier(new FixedColumnValueReference("c", 1, null, 0))))).ObjectName);
    }

    [Fact]
    public void CopyRecomputesAMultiPartName()
    {
        var column = new MultiPartValueReference("old", 1, ["a", "b"]) { NameFlags = 0xf };
        var copy = (MultiPartValueReference)CopiedValue(Copy(Identifier(column)));
        Assert.Equal(("a.b", 14), (copy.Name, copy.NameFlags));
    }

    [Theory]
    [InlineData(false, null, "init,type")]
    [InlineData(true, "d", "init,type,derived d,extra")]
    public void CopyOfARemoteColumnInAnotherArenaFollowsItsSteps(bool extra, string? derived, string log)
    {
        var column = new RemoteTableValueReference("c", 1, null, BoundOperator.EmptyType, 7)
        {
            NameFlags = 0xf,
            TableFlags = 0xff,
            SourceFlags = 3,
            DerivedTableName = derived,
        };
        var environment = new RewriteEnvironment { NeedsStep = extra };
        var copy = (RemoteTableValueReference)CopiedValue(Copy(Identifier(column), new object(), environment: environment));
        Assert.Equal((14, 0x33, 1, 7u), (copy.NameFlags, copy.TableFlags, copy.SourceFlags, copy.Word138));
        Assert.Equal(log, string.Join(',', environment.Log));
        Assert.Same(column, CopiedValue(Copy(Identifier(column))));
    }

    [Fact]
    public void CopyOfAColumnCarriesTheHeader()
    {
        var source = Identifier(new VariableValueReference("@v", 1));
        var op = (IdentifierOperator)source.Operator;
        (op.State, op.Coercibility, op.LineNumber, op.DatabaseName) = (0x16, 2, 8, "db");
        var copy = (IdentifierOperator)Copy(source).Operator;
        Assert.Equal((0x15, 2, 8u), (copy.State, copy.Coercibility, copy.LineNumber));
        Assert.Equal("db", copy.DatabaseName);
        Assert.Equal(2, copy.IdentifierFlags);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(8, 4)]
    public void CopyThroughAMapCarriesIdentifierBitsOnlyWhenFlagged(byte mapFlags, byte expected)
    {
        var source = Identifier(new VariableValueReference("@v", 1));
        ((IdentifierOperator)source.Operator).IdentifierFlags = 4;
        var copy = (IdentifierOperator)Copy(source, map: new Map { Flags = mapFlags }).Operator;
        Assert.Equal(expected, copy.IdentifierFlags);
    }

    [Fact]
    public void CopyThroughAMapRenumbersAVariableFromAnotherArena()
    {
        var variable = new VariableValueReference("@v", 1) { Number = 2 };
        var map = new Map();
        Assert.Same(variable, CopiedValue(Copy(Identifier(variable), map: map)));
        Assert.Equal(9u, CopiedValue(Copy(Identifier(variable), new object(), map)).Number);
        Assert.Empty(map.Log);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 413)]
    [InlineData(2, 4129)]
    public void CopyThroughAMapChecksTheContextBeforeMappingAnotherReference(int state, int error)
    {
        var map = new Map { State = state };
        var environment = new RewriteEnvironment();
        var column = new RemoteTableValueReference("c", 1, null, BoundOperator.EmptyType, 7);
        Assert.Same(column, CopiedValue(Copy(Identifier(column), map: map, environment: environment)));
        Assert.Equal(error == 0 ? [] : new[] { error }, environment.Errors);
        Assert.Equal(["reference"], map.Log);
    }

    [Fact]
    public void CopyThroughAMapExpandsAVariableThroughANestedMap()
    {
        var replacement = new BoundExpression(new StubOperator(BoundOperator.EmptyType, 7));
        var map = new Map { Nested = replacement, State = 1, Flags = 8, Reference = "r" };
        var copy = Copy(Identifier(new VariableValueReference("@v", 1)), map: map);
        Assert.Equal(7, copy.Operator.ClassNo);
        Assert.Equal((1, 9, "r"), (map.Created!.State, map.Created.Flags, (string)map.Created.Reference!));
    }

    [Theory]
    [InlineData(true, "prepare")]
    [InlineData(false, "")]
    public void CopyThroughAMapPreparesATableThatExists(bool present, string log)
    {
        var map = new Map();
        Copy(new BoundExpression(new Special(0xef) { Table = present ? new Table() : null }), map: map);
        Assert.Equal(log, string.Join(',', map.Log));
    }

    [Fact]
    public void CopyThroughAMapRestrictsTheSecondAndThirdChildOfTheirOperator()
    {
        var map = new Map();
        var remote = new RemoteTableValueReference("c", 1, null, BoundOperator.EmptyType, 7);
        var environment = new RewriteEnvironment();
        var source = new BoundExpression(new StubOperator(BoundOperator.EmptyType, 0x105), Identifier(remote), Identifier(remote), Identifier(remote), Identifier(remote));
        Copy(source, map: map, environment: environment);
        Assert.Equal([4129, 4129], environment.Errors);
        Assert.Equal(0, map.State);
    }

    [Theory]
    [InlineData(0x40, true, true, 0, "rebind @t")]
    [InlineData(0x40, true, true, 0x400, "session")]
    [InlineData(0, true, true, 0, "")]
    [InlineData(0x40, false, true, 0, "")]
    [InlineData(0x40, true, false, 0, "")]
    public void CopyThroughAMapRebindsALocatorTable(byte flags, bool second, bool nestedPresent, int bits, string log)
    {
        var table = new Table { TableFlags = flags };
        var variable = new VariableValueReference("@t", 1) { VariableBits = (ushort)bits };
        var map = new Map { Nested = nestedPresent ? Identifier(variable) : null };
        Copy(new BoundExpression(new Special(0xcc) { Table = table, HasSecondReference = second }), map: map);
        Assert.Equal(log, string.Join(',', table.Log));
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(1, true)]
    public void CopyThroughAMapRebindsACursorTable(int kind, bool wrapped)
    {
        var fromDefault = new VariableValueReference("d", 1);
        var fromBinding = new VariableValueReference("b", 1);
        var table = new Table
        {
            Binding = new TableSourceBinding { Source = new TableSource { SourceKind = kind, DefaultReference = fromDefault }, Reference = fromBinding },
        };
        var target = new Table { Binding = new TableSourceBinding { Source = new TableSource() } };
        var holder = new BoundExpression(new Special(1) { Table = table });
        var child = wrapped ? new BoundExpression(new Special(0xce), holder) : holder;
        Copy(new BoundExpression(new Special(0xce) { CursorFlags = 8 }, child), map: new Map { MappedTable = target });
        Assert.Same(kind == 3 ? fromBinding : fromDefault, target.Binding.Reference);
        Assert.Equal(["expression"], target.Log);
    }

    [Fact]
    public void CopyThroughAMapLeavesAnUnflaggedCursor()
    {
        var map = new Map();
        var copy = Copy(new BoundExpression(new Special(0xce)), map: map);
        Assert.Equal(0xce, copy.Operator.ClassNo);
    }

    [Fact]
    public void CopyOfAnAssignmentKeepsItsMarker()
    {
        var assign = new AssignOperator(_arena, TypeInfoConstruction.Init(TdsTypeCode.SqlInt), 0x15, 4) { Marker = 1 };
        var copy = (AssignOperator)assign.Copy(new object(), null, new RewriteEnvironment());
        Assert.Equal((0x15, 4u, 1, assign.Type), (copy.State, copy.LineNumber, copy.Marker, copy.Type));
    }

    [Fact]
    public void CopyOfAMultiUpdateKeepsItsData()
    {
        var mutator = new UdtMultiUpdateOperator(_arena, new TypeInfo(TdsTypeCode.UserDefined, 0, 9, 0, 0, 0), 4, true) { Reference40 = "a", Reference48 = "b", Payload = [1, 2] };
        mutator.State = 0x14;
        var copy = (UdtMultiUpdateOperator)mutator.Copy(new object(), null, new RewriteEnvironment());
        Assert.Equal((0x14, 4u, true, mutator.Type), (copy.State, copy.LineNumber, copy.Option, copy.Type));
        Assert.Equal(("a", "b"), ((string)copy.Reference40!, (string)copy.Reference48!));
        Assert.Equal([1, 2], copy.Payload);
        Assert.NotSame(mutator.Payload, copy.Payload);
    }
}
