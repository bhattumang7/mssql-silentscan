using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TablePartialBindTests
{
    private const uint Procedure = 0x2050;

    private sealed class NoDatabaseAccess : ICatalogAccess
    {
        public object? Snapshot => null;

        public ICatalogDatabase Database(uint databaseId) => new FakeDatabase();

        public IMetadataObject? Find(int id) => null;
    }

    private sealed class Source : IPartialBindSource
    {
        public Dictionary<string, FakeObject> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> Synonyms { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<TableBinding> Copies { get; } = [];

        public ICatalogAccess Access { get; set; } = new FakeAccess();

        public bool SkipsDatabaseLookup => true;

        public bool NativelyCompiled { get; set; }

        public bool InCreate { get; set; }

        public ICatalogObject? ModuleObject { get; set; }

        public TableVariableMatch Match { get; set; }

        public FakeObject? Variable { get; set; }

        public ICatalogObject? Find(string qualifiedName) => Objects.GetValueOrDefault(qualifiedName);

        public SynonymTarget TargetOfSynonym(string qualifiedName)
        {
            var target = Synonyms[qualifiedName];
            return new SynonymTarget(target, target[(target.IndexOf('.') + 1)..], 2);
        }

        public TableVariableMatch FindTableVariable(string name) => Match;

        public ICatalogObject? FindTableVariableObject(uint databaseId, uint objectId) => Variable;

        public void RegisterSynonymCopy(QueryBindState query, TableBinding copy) => Copies.Add(copy);

        public Source With(string name, uint type, uint objectId = 100)
        {
            Objects[name] = FakeObject.Of(type, 5, objectId);
            return this;
        }

        public Source Synonym(string name, string target, uint objectId)
        {
            With(name, TableObjectKinds.Synonym, objectId);
            Objects[name].Relation = null;
            Synonyms[name] = target;
            return this;
        }
    }

    private sealed record Outcome(bool Bound, string Name, TableBinding Table, QueryBindState Query, BindErrors Errors)
    {
        public (int Number, int? Severity, int? State)[] Raised =>
            [.. Errors.Raised.Select(error => (error.Number, error.Severity, error.State))];
    }

    private static Outcome Run(Source source, string name, TableBinding? table = null, QueryBindState? query = null)
    {
        table ??= new TableBinding();
        query ??= new QueryBindState();
        var errors = new BindErrors();
        var bound = TablePartialBind.Bind(table, name, query, source, errors, out var boundName);
        return new Outcome(bound, boundName, table, query, errors);
    }

    private static FakeRelation Relation(Source source, string name) => (FakeRelation)source.Objects[name].Relation!;

    [Theory]
    [InlineData("dbo.t", 1)]
    [InlineData("dbo.#t", 0)]
    public void AnUnknownNameRaisesInvalidObjectName(string name, int state)
    {
        var outcome = Run(new Source(), name);

        Assert.False(outcome.Bound);
        Assert.Equal([(208, 16, state)], outcome.Raised);
    }

    [Fact]
    public void AnObjectThatIsNotARowSourceIsRefused()
    {
        var outcome = Run(new Source().With("dbo.p", Procedure), "dbo.p");

        Assert.False(outcome.Bound);
        Assert.Equal([(208, 16, 0xe0)], outcome.Raised);
    }

    [Fact]
    public void ASynonymBindsItsTargetAndKeepsItsOwnMetadata()
    {
        var source = new Source().With("dbo.plain", TableObjectKinds.UserTable, 100).Synonym("dbo.alias", "dbo.plain", 200);

        var outcome = Run(source, "dbo.alias");

        Assert.True(outcome.Bound);
        Assert.Empty(outcome.Raised);
        Assert.Equal("dbo.plain", outcome.Name);
        Assert.Equal((100u, "plain"), (outcome.Table.ObjectId, outcome.Table.DisplayName));
        Assert.True(outcome.Table.IsBoundViaSynonym);
        Assert.Equal((200u, TableObjectKinds.Synonym), (outcome.Table.Enclosing!.ObjectId, outcome.Table.Enclosing.TypeCode));
        Assert.Equal(200u, outcome.Table.LogicalIdentityObjectId);
        Assert.Same(outcome.Table.Enclosing, Assert.Single(source.Copies));
    }

    [Fact]
    public void ASynonymOfAMissingObjectNamesAnInvalidSynonymTarget()
    {
        var outcome = Run(new Source().Synonym("dbo.alias", "dbo.none", 200), "dbo.alias");

        Assert.False(outcome.Bound);
        Assert.Equal([(5313, 16, 1)], outcome.Raised);
    }

    [Theory]
    [InlineData("dbo.second")]
    [InlineData("dbo.first")]
    public void ASynonymOfASynonymIsRefused(string secondTarget)
    {
        var source = new Source()
            .With("dbo.t", TableObjectKinds.UserTable)
            .Synonym("dbo.first", "dbo.second", 200)
            .Synonym("dbo.second", secondTarget == "dbo.first" ? "dbo.first" : "dbo.t", 201);

        var outcome = Run(source, "dbo.first");

        Assert.False(outcome.Bound);
        Assert.Equal([(470, 16, 1), (470, 25, 1)], outcome.Raised);
    }

    [Fact]
    public void ABulkInsertTargetIsNotLookedUp()
    {
        var outcome = Run(new Source(), "dbo.t", new TableBinding { BulkInsertTarget = true });

        Assert.True(outcome.Bound);
        Assert.Null(outcome.Table.Found);
        Assert.Empty(outcome.Raised);
    }

    [Fact]
    public void AnAttachedObjectIsNotLookedUpAgain()
    {
        var table = new TableBinding { Found = new FakeObject(), TypeCode = TableObjectKinds.UserTable };
        table.Hints = new TableHintState { EffectiveFlags = 0x80 };

        var outcome = Run(new Source(), "dbo.t", table);

        Assert.True(outcome.Bound);
        Assert.Empty(outcome.Raised);
    }

    [Theory]
    [InlineData("noexpand")]
    [InlineData("NOEXPAND")]
    public void ANoExpandArgumentOnATableAddsTheHintAndIsRefused(string argument)
    {
        var outcome = Run(
            new Source().With("dbo.t", TableObjectKinds.UserTable), "dbo.t", new TableBinding { SoleArgumentName = argument });

        Assert.False(outcome.Bound);
        Assert.Equal([(8171, 16, 2)], outcome.Raised);
        Assert.Equal((0x4000UL, 0x4000UL), (outcome.Table.Hints!.ParsedFlags, outcome.Table.Hints.EffectiveFlags));
    }

    [Theory]
    [InlineData("nolock")]
    [InlineData(null)]
    public void AnotherArgumentAddsNoHint(string? argument)
    {
        var outcome = Run(
            new Source().With("dbo.t", TableObjectKinds.UserTable), "dbo.t", new TableBinding { SoleArgumentName = argument });

        Assert.True(outcome.Bound);
        Assert.Null(outcome.Table.Hints);
    }

    [Fact]
    public void ANoExpandArgumentOnAFunctionIsIgnored()
    {
        var outcome = Run(
            new Source().With("dbo.f", TableObjectKinds.MultiStatementFunction),
            "dbo.f",
            new TableBinding { SoleArgumentName = "noexpand" });

        Assert.True(outcome.Bound);
        Assert.Null(outcome.Table.Hints);
    }

    [Fact]
    public void ANoExpandArgumentOnAnIndexedViewIsMergedIntoTheHints()
    {
        var source = new Source().With("dbo.v", TableObjectKinds.View);
        Relation(source, "dbo.v").Indexes.Add(new FakeIndex());
        var table = new TableBinding
        {
            SoleArgumentName = "noexpand",
            Hints = new TableHintState { ParsedFlags = 2, EffectiveFlags = 2, IndexHintWord = 5 },
        };

        var outcome = Run(source, "dbo.v", table);

        Assert.True(outcome.Bound);
        Assert.Empty(outcome.Raised);
        Assert.Equal((0x4002UL, 0x4002UL, 0UL), (table.Hints.ParsedFlags, table.Hints.EffectiveFlags, table.Hints.IndexHintWord));
    }

    [Theory]
    [InlineData(0x40000000UL, 1UL, 2UL, 0U, 10750)]
    [InlineData(0x40000000UL, 1UL, 1UL, 0U, 0)]
    [InlineData(0x44000000UL, 0UL, 0UL, 0U, 10746)]
    [InlineData(0x04000000UL, 0UL, 0UL, 1U, 10747)]
    [InlineData(0x04000000UL, 0UL, 0UL, 0U, 0)]
    [InlineData(0x40000000UL, 1UL, 1UL, 1U, 10746)]
    [InlineData(0x4000UL, 0UL, 0UL, 1U, 0)]
    public void MergedHintsAreCheckedForConflicts(ulong flags, ulong head, ulong tail, uint count, int number)
    {
        var errors = new BindErrors();
        var hints = new TableHintState { EffectiveFlags = flags, IndexHintWord = head, IndexHintTail = tail, IndexHintCount = count };

        TablePartialBind.CheckMergedHints(hints, errors);

        Assert.Equal(
            number == 0 ? [] : [(number, (int?)15, (int?)1)],
            errors.Raised.Select(error => (error.Number, error.Severity, error.State)));
    }

    [Theory]
    [InlineData(TableObjectKinds.UserTable, (byte)0, false)]
    [InlineData(TableObjectKinds.UserTable, (byte)4, true)]
    [InlineData(TableObjectKinds.View, (byte)0, true)]
    [InlineData(TableObjectKinds.InlineFunction, (byte)0, true)]
    public void ASnapshotHintNeedsAMemoryOptimizedTable(ushort type, byte byte23, bool bound)
    {
        var source = new Source().With("dbo.t", type);
        Relation(source, "dbo.t").Attributes = new RelationAttributes(byte23, 0);
        var table = new TableBinding { Hints = new TableHintState { EffectiveFlags = 0x80 } };

        var outcome = Run(source, "dbo.t", table);

        Assert.Equal(bound, outcome.Bound);
        Assert.Equal(bound ? [] : [(367, (int?)16, (int?)1)], outcome.Raised);
    }

    [Theory]
    [InlineData(TableObjectKinds.UserTable, (byte)0, false, false)]
    [InlineData(TableObjectKinds.UserTable, (byte)4, false, true)]
    [InlineData(TableObjectKinds.InlineFunction, (byte)0, true, true)]
    [InlineData(TableObjectKinds.InlineFunction, (byte)0, false, false)]
    public void ANativelyCompiledModuleReadsOnlyMemoryOptimizedTables(ushort type, byte byte23, bool nativeFunction, bool bound)
    {
        var source = new Source { NativelyCompiled = true }.With("dbo.t", type);
        source.Objects["dbo.t"].IsNativelyCompiledModule = nativeFunction;
        Relation(source, "dbo.t").Attributes = new RelationAttributes(byte23, 0);

        var outcome = Run(source, "dbo.t");

        Assert.Equal(bound, outcome.Bound);
        Assert.Equal(bound ? [] : [(10775, (int?)16, (int?)1)], outcome.Raised);
    }

    [Theory]
    [InlineData((byte)4, (byte)0, (byte)1)]
    [InlineData((byte)0, (byte)2, (byte)0x80)]
    [InlineData((byte)0, (byte)4, (byte)0x80)]
    [InlineData((byte)0, (byte)1, (byte)0)]
    public void TheRelationAttributesMarkTheQuery(byte byte23, byte byte28, byte flags)
    {
        var source = new Source().With("dbo.t", TableObjectKinds.UserTable);
        Relation(source, "dbo.t").Attributes = new RelationAttributes(byte23, byte28);

        Assert.Equal(flags, Run(source, "dbo.t").Query.SecurityFlags);
    }

    [Fact]
    public void AMemoryOptimizedTableRefusesAHintItDoesNotSupport()
    {
        var source = new Source().With("dbo.t", TableObjectKinds.UserTable);
        Relation(source, "dbo.t").Attributes = new RelationAttributes(4, 0);

        var outcome = Run(source, "dbo.t", new TableBinding { Hints = new TableHintState { ParsedFlags = 1 } });

        Assert.False(outcome.Bound);
        Assert.Equal([(10794, 16, 82)], outcome.Raised);
    }

    [Theory]
    [InlineData(TableObjectKinds.View, 3U, (byte)0, (byte)0x80)]
    [InlineData(TableObjectKinds.View, 4U, (byte)0, (byte)0x80)]
    [InlineData(TableObjectKinds.View, 1U, (byte)0, (byte)0)]
    [InlineData(TableObjectKinds.UserTable, 4U, (byte)0, (byte)0)]
    [InlineData(TableObjectKinds.UserTable, 1U, (byte)0x40, (byte)0x40)]
    public void SystemViewsAndSwitchedTablesMarkTheQuery(ushort type, uint schema, byte byte21E, byte flags)
    {
        var source = new Source().With("dbo.t", type);
        source.Objects["dbo.t"].SchemaId = schema;

        var outcome = Run(source, "dbo.t", new TableBinding { AttributeByte21E = byte21E });

        Assert.Equal(flags, outcome.Query.ReferenceFlags);
    }

    [Theory]
    [InlineData(false, 0UL, false, 0, 0UL)]
    [InlineData(true, 0UL, false, 0, 0x4200UL)]
    [InlineData(true, 0UL, true, 0, 0UL)]
    [InlineData(true, 0x4000UL, true, 0, 0x4200UL)]
    [InlineData(false, 0x4000UL, false, 4525, 0x4000UL)]
    [InlineData(false, 2UL, false, 4526, 2UL)]
    [InlineData(true, 2UL, false, 4526, 2UL)]
    public void ASnapshotViewIsCheckedBeforeItIsExpanded(bool refreshed, ulong hints, bool optionFlag, int number, ulong after)
    {
        var source = new Source().With("dbo.v", TableObjectKinds.View);
        var relation = Relation(source, "dbo.v");
        relation.IsSnapshotView = true;
        relation.IsRefreshedSnapshotView = refreshed;
        relation.Indexes.Add(new FakeIndex());
        var table = new TableBinding { Hints = hints == 0 ? null : new TableHintState { ParsedFlags = hints, EffectiveFlags = hints } };

        var outcome = Run(source, "dbo.v", table, new QueryBindState { SnapshotViewOptionFlag = optionFlag });

        Assert.Equal(number == 0, outcome.Bound);
        Assert.Equal(number == 0 ? [] : [(number, (int?)16, (int?)1)], outcome.Raised);
        Assert.Equal(after, table.EffectiveHintFlags);
    }

    [Fact]
    public void AServiceQueueIsNotReadThroughASynonym()
    {
        var source = new Source().With("dbo.q", TableObjectKinds.ServiceQueue).Synonym("dbo.alias", "dbo.q", 200);

        var outcome = Run(source, "dbo.alias");

        Assert.True(outcome.Bound);
        Assert.Equal([(4135, 16, 1), (4135, 25, 1)], outcome.Raised);
    }

    [Theory]
    [InlineData(9U, (byte)0x20, true, true, new int[0])]
    [InlineData(9U, (byte)0x20, false, false, new int[0])]
    [InlineData(9U, (byte)0, true, false, new[] { 1087 })]
    [InlineData(9U, (byte)0, false, false, new int[0])]
    public void ATableVariableIsDeclaredByTheLookup(uint objectId, byte byte21D, bool first, bool declared, int[] numbers)
    {
        var source = new Source
        {
            Match = new TableVariableMatch(objectId, 2, first, false),
            Variable = FakeObject.Of(TableObjectKinds.UserTable, 2, objectId),
        };

        var outcome = Run(source, "@t", new TableBinding { IsTableVariable = true, AttributeByte21D = byte21D });

        Assert.True(outcome.Bound);
        Assert.Equal(declared, outcome.Table.ScopeDeclared);
        Assert.Equal(numbers, outcome.Errors.Raised.Select(error => error.Number));
        Assert.Equal((byte)1, outcome.Query.TableVariableFlags);
        Assert.Equal(objectId, outcome.Table.ObjectId);
    }

    [Fact]
    public void AnUndeclaredTableVariableIsReportedAndNotAttached()
    {
        var outcome = Run(new Source(), "@t", new TableBinding { IsTableVariable = true });

        Assert.False(outcome.Bound);
        Assert.Equal([(1087, 16, 1), (208, 16, 0xdf)], outcome.Raised);
    }

    [Fact]
    public void ATableVariableWithoutADatabaseIsInvalid()
    {
        var source = new Source { Access = new NoDatabaseAccess(), Match = new TableVariableMatch(9, 0, false, false) };

        var outcome = Run(source, "@t", new TableBinding { IsTableVariable = true });

        Assert.False(outcome.Bound);
        Assert.Equal([(208, 16, 0xde)], outcome.Raised);
    }

    [Fact]
    public void TheSecondLookupFlagAndTheParameterBitMarkTheQuery()
    {
        var source = new Source
        {
            Match = new TableVariableMatch(9, 2, false, true),
            Variable = FakeObject.Of(TableObjectKinds.UserTable, 2, 9),
        };

        var outcome = Run(source, "@t", new TableBinding { IsTableVariable = true, AttributeByte21D = 1 });

        Assert.True(outcome.Table.VariableLookupFlag);
        Assert.Equal((byte)1, outcome.Query.SecurityFlags);
        Assert.Equal((byte)3, outcome.Query.TableVariableFlags);
    }

    [Fact]
    public void TheReturnTableOfAFunctionIsTheModuleObject()
    {
        var source = new Source { ModuleObject = FakeObject.Of(TableObjectKinds.MultiStatementFunction, 5, 77) };

        var outcome = Run(source, "@t", new TableBinding { IsTableVariable = true, ScopeDeclared = true });

        Assert.True(outcome.Bound);
        Assert.Empty(outcome.Raised);
        Assert.Equal(77u, outcome.Table.ObjectId);
    }
}
