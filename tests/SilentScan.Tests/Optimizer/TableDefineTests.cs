using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Optimizer;

public sealed class TableDefineTests
{
    private readonly BindSession session = new();

    private readonly FakeHost host = new();

    private DdlStatementBinder Binder => new(session, StringComparer.OrdinalIgnoreCase);

    private TableDefineErrors Errors(TableDefineState state) => new(Binder, host, state);

    private static TableDefineState State(TableOperations operation = TableOperations.None) =>
        new() { Operation = operation, TableName = "t", ObjectId = 7 };

    private void Raises(int number, int state, Action action)
    {
        var thrown = Assert.Throws<EngineErrorException>(action);
        Assert.Equal(number, thrown.Number);
        Assert.Equal((int?)state, session.Errors.Raised[^1].State);
    }

    private void Reported(int number, int severity, int state, params object?[] arguments)
    {
        var error = session.Errors.Raised[^1];
        Assert.Equal((number, (int?)severity, (int?)state), (error.Number, error.Severity, error.State));
        Assert.Equal(arguments, error.Arguments.ToArray());
    }

    [Theory]
    [InlineData(false, 0, 0u, 0u, false, 0)]
    [InlineData(true, 2, 0u, 0u, true, 0)]
    [InlineData(true, 3, 0u, 0u, false, 0xc)]
    public void ConstructorSetsTheEligibilityReason(bool altering, int configuration, uint options88, uint options94, bool eligible, int reason)
    {
        var normalized = 0;
        var state = TableDefineState.Create(
            altering ? TableOperations.Alter : TableOperations.None,
            skipsNormalization: false,
            argument4: false,
            new TableStatementBits(options88, options94),
            configuration,
            () => normalized++);

        Assert.Equal((eligible, reason, -1, 1), (state.EligibilityFlag, state.EligibilityReason, state.ColumnSetId, normalized));
    }

    [Fact]
    public void ConstructorReadsStatementBitsAndCanSkipNormalization()
    {
        var state = TableDefineState.Create(
            TableOperations.None,
            skipsNormalization: true,
            argument4: true,
            new TableStatementBits(1u << 10, (1u << 19) | (1u << 26)),
            0,
            () => Assert.Fail("normalized"));

        Assert.True(state.MemoryOptimized);
        Assert.True(state.GraphNode);
        Assert.False(state.GraphEdge);
        Assert.False(state.StatementBit25);
        Assert.True(state.StatementBit26);
        Assert.True(state.Argument4);
    }

    [Theory]
    [InlineData(1025, 0, 1025, 1, 1702, 1)]
    [InlineData(10, 0, 500000, 0, 1714, 1)]
    [InlineData(1000, 25, 1025, 0, 1702, 2)]
    public void ColumnCountLimits(int regular, int sparse, int total, int dropped, int number, int errorState)
    {
        var state = State();
        state.ColumnCount = total;

        var thrown = Assert.Throws<EngineErrorException>(() =>
            TableDefineColumnChecks.ValidateColumnIdAndCount(state, Errors(state), regular, sparse, dropped, "c"));

        Assert.Equal(number, thrown.Number);
        Assert.Equal((int?)errorState, session.Errors.Raised[^1].State);
        Assert.Equal(0u, state.ObjectId);
    }

    [Fact]
    public void ColumnSetRaisesTheSparseLimit()
    {
        var state = State();
        state.ColumnSetId = 3;
        state.ColumnCount = 30000;

        Assert.True(TableDefineColumnChecks.ValidateColumnIdAndCount(state, Errors(state), 1000, 29000, 0, "c"));
        Raises(1702, 2, () => TableDefineColumnChecks.ValidateColumnIdAndCount(state, Errors(state), 1000, 29001, 0, "c"));
        Reported(1702, 16, 2, "c", "t", 30000);
    }

    [Fact]
    public void ADeferredColumnLimitReturnsFalseAndClearsTheObject()
    {
        var state = State(TableOperations.Alter);
        state.ColumnCount = 1030;
        host.Delays = true;

        Assert.False(TableDefineColumnChecks.ValidateColumnIdAndCount(state, Errors(state), 1025, 0, 10, "c"));
        Assert.Empty(session.Errors.Raised);
        Assert.Equal(0u, state.ObjectId);
        Raises(1702, 1, () => TableDefineColumnChecks.ValidateColumnIdAndCount(state, Errors(state), 1025, 0, 1, "c"));
    }

    [Theory]
    [InlineData(false, true, true, 10, true, null, true)]
    [InlineData(true, false, true, 10, true, null, true)]
    [InlineData(true, true, false, 10, true, null, true)]
    [InlineData(true, true, true, 0xf0, true, null, true)]
    [InlineData(true, true, true, 10, false, null, true)]
    [InlineData(true, true, true, 10, true, null, false)]
    [InlineData(true, true, true, 10, true, 6L, false)]
    [InlineData(true, true, true, 10, true, 5L, true)]
    public void EncryptedColumnKeyVersions(bool versioning, bool checks, bool encrypted, int type, bool notExempt, long? version, bool passes)
    {
        var state = State(checks ? TableOperations.ChecksColumnKeyVersions : TableOperations.None);
        host.Versioning = versioning;
        host.KeyVersion = version;

        var column = new DefinedColumnEncryption(type, encrypted, !notExempt, 1, 5);

        Assert.Equal(passes, TableDefineColumnChecks.CheckColumnEncryptionKeys(state, host, [column]));
    }

    [Fact]
    public void TemporalColumnsAreProcessedInKindOrder()
    {
        var seen = new List<(int, string)>();

        TableDefineColumnChecks.ProcessTemporalGeneratedColumns("a", "b", "c", "d", (kind, slot) => seen.Add((kind, slot)));

        Assert.Equal([(3, "a"), (4, "b"), (5, "c"), (6, "d")], seen);
    }

    [Theory]
    [InlineData(false, false, true, false, 13509)]
    [InlineData(false, false, false, true, 0)]
    [InlineData(false, true, true, false, 0)]
    [InlineData(true, false, false, true, 13509)]
    [InlineData(true, true, false, false, 0)]
    public void CreateAndAlterRequireAPeriod(bool altering, bool period, bool sid, bool name, int number)
    {
        var state = State(altering ? TableOperations.Alter : TableOperations.None);
        state.HasSystemTimePeriod = period;
        var added = new SuserGeneratedColumns(sid, false, name, false);
        var relation = new FakeRelation();
        void Run() => TableDefineColumnChecks.ValidateTemporalGeneratedColumns(state, Binder, added, () => relation);

        if (number == 0)
        {
            Run();
            return;
        }

        Raises(number, 1, Run);
    }

    [Theory]
    [InlineData(3, "SUSER_SID START")]
    [InlineData(4, "SUSER_SID END")]
    [InlineData(5, "SUSER_SNAME START")]
    [InlineData(6, "SUSER_SNAME END")]
    public void AlterRejectsASecondGeneratedColumn(int kind, string keyword)
    {
        var state = State(TableOperations.Alter);
        var relation = new FakeRelation { Period = true, ExistingKind = kind };
        var added = new SuserGeneratedColumns(true, true, true, true);

        Raises(13733, 1, () => TableDefineColumnChecks.ValidateTemporalGeneratedColumns(state, Binder, added, () => relation));
        Reported(13733, 16, 1, keyword);
    }

    [Fact]
    public void TableObjectIsNotLookedUpAfterAFailedAlter()
    {
        var state = State(TableOperations.Alter);
        state.ObjectId = 0;

        Assert.Null(TableDefineColumnChecks.GetTableImedObject(state, host));
        state.ObjectId = 4;
        state.SecondaryDatabaseId = 9;
        Assert.Equal((ushort)0, TableDefineColumnChecks.GetTableImedObject(state, host));
        state.Operation |= TableOperations.UsesSecondaryDatabase;
        Assert.Equal((ushort)9, TableDefineColumnChecks.GetTableImedObject(state, host));
    }

    [Theory]
    [InlineData(true, false, false, 0u, true, 40, 47314)]
    [InlineData(false, true, false, 0u, true, 40, 47312)]
    [InlineData(false, false, true, 0u, true, 40, 47313)]
    [InlineData(false, false, false, 3u, true, 40, 47313)]
    [InlineData(false, false, false, 0u, false, 40, 102)]
    [InlineData(false, false, false, 0u, true, 41, 47307)]
    public void DataDeletionFilterErrors(bool system, bool history, bool ledger, uint ledgerTable, bool changes, int type, int number)
    {
        host.SystemDatabase = system;
        var relation = new FakeRelation { History = history, Ledger = ledger, LedgerTable = ledgerTable, ColumnType = type };
        var flag = changes;

        var thrown = Assert.Throws<EngineErrorException>(() => TableDefineStorageChecks.CheckDataDeletionValidity(
            State(), Binder, host, new DatabaseReference("d", 5), relation, "c", ref flag));

        Assert.Equal(number, thrown.Number);
    }

    [Fact]
    public void ABlockedTableRejectsDataDeletion()
    {
        var state = State();
        state.DataDeletionBlocked = true;
        var changes = true;

        Raises(47313, 1, () => TableDefineStorageChecks.CheckDataDeletionValidity(
            state, Binder, host, new DatabaseReference("d", 5), new FakeRelation(), "c", ref changes));
    }

    [Fact]
    public void DataDeletionFilterChangesTheOldColumn()
    {
        var relation = new FakeRelation { ColumnType = 42, FilterColumn = 1, NamedColumn = 2 };
        var changes = true;

        TableDefineStorageChecks.CheckDataDeletionValidity(State(), Binder, host, new DatabaseReference("d", 5), relation, "c", ref changes);

        Assert.True(changes);
        Assert.Equal(["remove", "set 1 False"], relation.Writes);

        relation.NamedColumn = 1;
        TableDefineStorageChecks.CheckDataDeletionValidity(State(), Binder, host, new DatabaseReference("d", 5), relation, "c", ref changes);
        Assert.False(changes);

        relation.NamedColumn = -1;
        changes = true;
        Raises(47308, 2, () => TableDefineStorageChecks.CheckDataDeletionValidity(
            State(), Binder, host, new DatabaseReference("d", 5), relation, "c", ref changes));
    }

    [Fact]
    public void ReadOnlyFilegroupClassification()
    {
        var writable = new FakeSpace();
        var readOnly = new FakeSpace { FilegroupReadOnly = true };
        var lobScheme = new FakeSpace { FilegroupReadOnly = true, PartitionScheme = new FakeScheme(writable) };
        var spaces = new FakeSpaces { [1] = writable, [2] = readOnly, [3] = lobScheme, [4] = new FakeSpace { PartitionScheme = new FakeScheme(writable, readOnly) } };

        ReadOnlyFilegroupKind Run(FakeIndex index, int partition = 0) =>
            TableDefineStorageChecks.CheckReadOnlyFilegroup([index], spaces, partition, out _);

        Assert.Equal(ReadOnlyFilegroupKind.Index, Run(new FakeIndex(1, 2)));
        Assert.Equal(ReadOnlyFilegroupKind.Partition, Run(new FakeIndex(1, 4)));
        Assert.Equal(ReadOnlyFilegroupKind.None, Run(new FakeIndex(1, 4), 1));
        Assert.Equal(ReadOnlyFilegroupKind.PartitionedLargeObject, Run(new FakeIndex(1, 1, lob: 3)));
        Assert.Equal(ReadOnlyFilegroupKind.LargeObject, Run(new FakeIndex(0, 1, lob: 2)));
        Assert.Equal(ReadOnlyFilegroupKind.None, Run(new FakeIndex(2, 1, lob: 2)));
        Assert.Equal(ReadOnlyFilegroupKind.None, Run(new FakeIndex(1, 2, skipped: true)));
        Assert.Equal(
            ReadOnlyFilegroupKind.None,
            TableDefineStorageChecks.CheckReadOnlyFilegroup([new FakeIndex(1, 1), new FakeIndex(1, 2)], spaces, 0, out var reported));
        Assert.Same(writable, reported);
    }

    [Fact]
    public void HekatonCheckIgnoresDiskTables()
    {
        var layout = new FakeLayout { Size = 9000 };
        TableDefineHekatonColumnCheck.Check(State(TableOperations.Alter), Binder, null, layout, Input());
        Assert.Empty(layout.Calls);
    }

    [Theory]
    [InlineData(false, 41832)]
    [InlineData(true, 41833)]
    public void HekatonAlterRowSize(bool clustered, int number)
    {
        var state = State(TableOperations.Alter);
        state.MemoryOptimized = true;
        state.Facts = clustered ? TableDefinitionFacts.ClusteredKey : TableDefinitionFacts.None;
        var layout = new FakeLayout { Size = 8061 };

        Raises(number, 1, () => TableDefineHekatonColumnCheck.Check(state, Binder, new FakeRelation(), layout, Input()));
        Reported(number, 16, 1, "pk", "t", 8060, 8060);
    }

    [Fact]
    public void HekatonAlterWalksExistingKeysAndColumns()
    {
        var state = State(TableOperations.Alter);
        state.MemoryOptimized = true;
        var layout = new FakeLayout();

        TableDefineHekatonColumnCheck.Check(state, Binder, new FakeRelation(), layout, Input() with { AlteredColumnId = 2 });

        Assert.Equal(["key c1", "column 1", "check n"], layout.Calls);
    }

    [Fact]
    public void HekatonColumnErrors()
    {
        var state = State(TableOperations.Alter);
        state.MemoryOptimized = true;
        Raises(12349, 1, () => TableDefineHekatonColumnCheck.Check(
            state, Binder, new FakeRelation { Clustered = true }, new FakeLayout(), Input()));

        var created = State();
        created.MemoryOptimized = true;
        created.Facts = TableDefinitionFacts.ClusteredKey;
        Raises(41844, 2, () => TableDefineHekatonColumnCheck.Check(
            created, Binder, null, new FakeLayout(), Input() with { Columns = [new HekatonNewColumn("n", true)] }));

        created.ReservesBigintRowSpace = true;
        Raises(13740, 1, () => TableDefineHekatonColumnCheck.Check(created, Binder, null, new FakeLayout { Size = 8053 }, Input()));
        Reported(13740, 16, 1, 8052);
    }

    private static HekatonColumnInput Input() =>
        new([new HekatonNewColumn("n", false)], null, null, new CompiledConstraintName("pk"));

    private TableConstraintResult Compile(TableDefineState state, FakeRelation? existing, params PendingConstraint[] constraints) =>
        new TableDefineConstraintCompilation(state, Errors(state), Binder, host)
            .Compile(constraints, existing, hasRowLayout: true, name => host.Calls.Add($"key {name}"));

    private static PendingConstraint Constraint(int kind, PendingConstraintOptions flags = PendingConstraintOptions.None) =>
        new(kind) { Flags = flags, Name = "k" };

    [Fact]
    public void PrimaryKeyDefaultsToClusteredAndUniqueDoesNot()
    {
        var state = State();
        var primary = Constraint(1);
        var unique = Constraint(2);

        Compile(state, null, primary, unique);

        Assert.Equal(PendingConstraintOptions.Clustered, primary.Flags);
        Assert.Equal(PendingConstraintOptions.None, unique.Flags);
        Assert.Equal(
            TableDefinitionFacts.PrimaryKey | TableDefinitionFacts.ClusteredKey | TableDefinitionFacts.Unique | TableDefinitionFacts.NonclusteredKey,
            state.Facts);
    }

    [Fact]
    public void ExistingClusteredKeyKeepsAlteredPrimaryKeyNonclustered()
    {
        var state = State(TableOperations.Alter);
        state.Facts = TableDefinitionFacts.ClusteredKey;
        var primary = Constraint(1);

        Compile(state, null, primary);

        Assert.Equal(PendingConstraintOptions.None, primary.Flags);
    }

    [Theory]
    [InlineData(1, true, false, 0u, 13558, 1)]
    [InlineData(1, false, false, 4u, 37375, 1)]
    [InlineData(2, true, false, 0u, 13583, 1)]
    [InlineData(2, false, false, 4u, 37375, 2)]
    [InlineData(1, false, true, 0u, 1779, 0)]
    public void KeyErrorsOnAlteredTables(int kind, bool history, bool hasPrimary, uint ledgerTable, int number, int errorState)
    {
        var state = State(TableOperations.Alter);
        state.Facts = hasPrimary ? TableDefinitionFacts.PrimaryKey : TableDefinitionFacts.None;
        var relation = new FakeRelation { History = history, LedgerTable = ledgerTable };

        var thrown = Assert.Throws<EngineErrorException>(() => Compile(state, relation, Constraint(kind)));

        Assert.Equal(number, thrown.Number);
        Assert.Equal((int?)errorState, session.Errors.Raised[^1].State);
    }

    [Fact]
    public void ADeferredSecondPrimaryKeyIsNotCompiled()
    {
        var state = State(TableOperations.Alter);
        state.Facts = TableDefinitionFacts.PrimaryKey;
        host.Delays = true;

        Compile(state, new FakeRelation(), Constraint(1));

        Assert.DoesNotContain("index", host.Calls);
    }

    [Fact]
    public void PeriodConstraintNeedsPermission()
    {
        var constraint = new PendingConstraint(2) { PeriodName = "p" };

        Raises(13795, 1, () => Compile(State(), null, constraint));
        var state = State();
        state.AllowsPeriodOverlapConstraint = true;
        Compile(state, null, constraint);
        Assert.Contains("period", host.Calls);
    }

    [Theory]
    [InlineData(29, 10785, 2, "ALTER TABLE DROP INDEX")]
    [InlineData(9, 10785, 1, "ALTER TABLE ADD INDEX")]
    [InlineData(28, 10785, 3, "ALTER TABLE ALTER INDEX")]
    public void DiskTableIndexOperationsNeedMemoryOptimization(int kind, int number, int errorState, string operation)
    {
        Raises(number, errorState, () => Compile(State(TableOperations.Alter), null, Constraint(kind)));
        Reported(number, 16, errorState, 35420, operation, 35472);
    }

    [Theory]
    [InlineData(PendingConstraintOptions.AddsRowGuid, TableOperations.HasRowGuidColumn, 4925)]
    [InlineData(PendingConstraintOptions.DropsRowGuid, TableOperations.None, 4926)]
    [InlineData(PendingConstraintOptions.AddsRowGuid, TableOperations.None, 0)]
    [InlineData(PendingConstraintOptions.DropsRowGuid, TableOperations.HasRowGuidColumn, 0)]
    public void RowGuidAlteration(PendingConstraintOptions flags, TableOperations operation, int number)
    {
        if (number == 0)
        {
            Compile(State(operation), null, Constraint(15, flags));
            Assert.Contains("Alter", host.Calls);
            return;
        }

        Raises(number, 0, () => Compile(State(operation), null, Constraint(15, flags)));
    }

    [Fact]
    public void ForeignKeyOnATemporaryTableIsSkipped()
    {
        var state = State();
        state.TableName = "#t";
        state.EligibilityFlag = true;

        Compile(state, null, new PendingConstraint(3));

        var printed = Assert.Single(host.Printed);
        Assert.Equal((1756, (int?)10, (int?)0), (printed.Number, printed.Severity, printed.State));
        Assert.Equal("#t", Assert.Single(printed.Arguments));
        Assert.Equal((TableDefinitionFacts.None, 2, false), (state.Facts, state.EligibilityReason, state.EligibilityFlag));
    }

    [Theory]
    [InlineData(4, TableDefinitionFacts.Check, 3)]
    [InlineData(3, TableDefinitionFacts.ForeignKey, 2)]
    [InlineData(5, TableDefinitionFacts.Default, 0)]
    [InlineData(37, TableDefinitionFacts.Edge, 1)]
    public void ConstraintFactsAndReason(int kind, TableDefinitionFacts facts, int reason)
    {
        var state = State();
        state.EligibilityFlag = true;

        Compile(state, null, Constraint(kind));

        Assert.Equal((facts, reason), (state.Facts, state.EligibilityReason));
        Assert.Equal(kind == 5, state.EligibilityFlag);
    }

    [Fact]
    public void ADefaultNameIsDroppedWhenNormalizationWasSkipped()
    {
        var state = State();
        state.SkipsNormalization = true;
        var constraint = Constraint(5);

        Compile(state, null, constraint);

        Assert.Empty(constraint.Name);
    }

    [Fact]
    public void CompressionJoinsTheClusteredKeyWhicheverComesFirst()
    {
        var first = Compile(State(), null, Constraint(23), Constraint(41), Constraint(2, PendingConstraintOptions.Clustered));
        var second = Compile(State(), null, Constraint(2, PendingConstraintOptions.Clustered), Constraint(23), Constraint(41));

        Assert.Null(first.PendingDataCompression);
        Assert.Null(second.PendingXmlCompression);
        Assert.Equal(2, host.Calls.Count(call => call == "join data"));
        Assert.Equal(2, host.Calls.Count(call => call == "join xml"));
    }

    [Fact]
    public void FailedBindingsClearTheObject()
    {
        host.BindFails = true;
        foreach (var kind in new[] { 23, 41 })
        {
            var state = State();
            Compile(state, null, Constraint(kind));
            Assert.Equal(0u, state.ObjectId);
        }

        var memory = State();
        memory.MemoryOptimized = true;
        memory.Facts = TableDefinitionFacts.PrimaryKey | TableDefinitionFacts.NonclusteredKey;
        Compile(memory, null, Constraint(28));
        Assert.Equal(0u, memory.ObjectId);
    }

    [Fact]
    public void RemainingKindsAreKeptOrIgnored()
    {
        var last = Constraint(10, PendingConstraintOptions.Bit10);
        var result = Compile(
            State(),
            null,
            new PendingConstraint(19) { TableOptionValue = 2 },
            Constraint(24),
            Constraint(7),
            Constraint(16),
            last);

        Assert.Equal(PendingConstraintOptions.Bit10 | PendingConstraintOptions.Bit11, last.Flags);
        Assert.Equal(2, result.TableOptionValue);
        Assert.Equal(["rebuild", "Alter"], host.Calls);
    }

    [Fact]
    public void LedgerKindIsRemembered()
    {
        var state = State();
        Compile(state, new FakeRelation { Ledger = true }, Constraint(14));
        Assert.True(state.LedgerConstraintSeen);
    }

    [Theory]
    [InlineData(true, false, 10791)]
    [InlineData(false, true, 35319)]
    [InlineData(false, false, 8747)]
    public void ClusteredIndexObjectErrors(bool waits, bool incompatible, int number)
    {
        host.Index = new FakeCompiled(host)
        {
            RejectsLowPriorityWait = waits,
            Columnstore = !waits,
            DataCompression = incompatible ? new object() : null,
            XmlCompression = number == 8747 ? new object() : null,
        };
        host.Compatible = !incompatible;

        Raises(number, 1, () => Compile(State(), null, Constraint(9, PendingConstraintOptions.Clustered)));
    }

    [Theory]
    [InlineData(0, TableDefinitionFacts.NonclusteredKey, 41321, 7)]
    [InlineData(0, TableDefinitionFacts.PrimaryKey, 41327, 7)]
    [InlineData(1, TableDefinitionFacts.ClusteredKey | TableDefinitionFacts.NonclusteredKey, 35320, 1)]
    public void MemoryOptimizedTableRequirements(int durabilityClass, TableDefinitionFacts facts, int number, int errorState)
    {
        var state = State();
        state.MemoryOptimized = true;
        state.DurabilityClass = durabilityClass;
        state.Facts = facts;

        Raises(number, errorState, () => Compile(state, null));
    }

    [Fact]
    public void DeclaredDurabilityAndHekatonKeyNames()
    {
        var state = State();
        state.MemoryOptimized = true;
        var key = new PendingConstraint(1)
        {
            Flags = PendingConstraintOptions.Nonclustered,
            Index = new ConstraintIndexShape([new ConstraintKeyColumn("a", 0)], true, false),
        };

        Compile(state, null, key, new PendingConstraint(27) { DurabilityValue = 1 });

        Assert.Equal(1, state.Durability);
        Assert.Contains("lookup a", host.Calls);
        Assert.Contains("key a", host.Calls);
        Assert.Contains("hekaton", host.Calls);
    }

    [Theory]
    [InlineData(0x800000u, true, false, false)]
    [InlineData(0x1000000u, true, false, false)]
    [InlineData(0u, true, false, true)]
    [InlineData(0x800000u, false, false, true)]
    [InlineData(0x800000u, true, true, true)]
    public void GraphTablesGetAUniqueIdIndexUnlessOneExists(uint flags, bool unique, bool filtered, bool creates)
    {
        var state = State();
        state.GraphNode = true;
        var index = new PendingConstraint(9)
        {
            Index = new ConstraintIndexShape([new ConstraintKeyColumn("id", flags)], unique, filtered),
        };

        Compile(state, null, index);

        Assert.Equal(creates, host.Calls.Contains("graph"));
    }

    private sealed class FakeHost : ITableDefineErrorHost, IColumnKeyVersionHost, ITableImedHost, IDataDeletionHost, ITableConstraintHost
    {
        public List<string> Calls { get; } = [];

        public List<EngineError> Printed { get; } = [];

        public bool Delays { get; set; }

        public bool Versioning { get; set; }

        public long? KeyVersion { get; set; }

        public bool SystemDatabase { get; set; }

        public bool BindFails { get; set; }

        public bool Compatible { get; set; } = true;

        public FakeCompiled? Index { get; set; }

        public bool DelaysError(int number) => Delays;

        public bool MetadataVersioningEnabled(ushort databaseId) => Versioning;

        public long? ColumnKeyCreateVersion(ushort databaseId, ushort columnKeyId) => KeyVersion;

        public object? TableDescriptor(ushort databaseId, uint objectId) => null;

        public object InitializeRelation(object? descriptor, ushort databaseId, ushort secondaryDatabaseId, int columnSetId) =>
            secondaryDatabaseId;

        public bool IsSystemDatabase(DatabaseReference database) => SystemDatabase;

        public ICompiledIndexConstraint CompileIndexConstraint(PendingConstraint constraint)
        {
            Calls.Add("index");
            return Index ?? new FakeCompiled(this);
        }

        public void Append(PendingConstraintAction action, PendingConstraint constraint) => Calls.Add(action.ToString());

        public void MarkStatementHasCheckConstraint() => Calls.Add("statement check");

        public void Print(EngineError message) => Printed.Add(message);

        public void ValidatePeriodWithoutOverlaps(PendingConstraint constraint) => Calls.Add("period");

        public void CompileRebuildInfo(PendingConstraint constraint) => Calls.Add("rebuild");

        public object? BindDataCompression(PendingConstraint constraint) => BindFails ? null : new object();

        public object? BindXmlCompression(PendingConstraint constraint) => BindFails ? null : new object();

        public bool BindAlterIndex(PendingConstraint constraint) => !BindFails;

        public void CompileAlterIndex() => Calls.Add("alter index");

        public void LookupColumnName(string name) => Calls.Add($"lookup {name}");

        public void ValidateHekatonConstraint(PendingConstraint constraint, bool hasExistingRelation) => Calls.Add("hekaton");

        public void CreateUniqueGraphIndex() => Calls.Add("graph");

        public bool CompressionCompatible(object dataCompression) => Compatible;
    }

    private sealed class FakeCompiled(FakeHost host) : ICompiledIndexConstraint
    {
        public bool RejectsLowPriorityWait { get; init; }

        public bool Columnstore { get; init; }

        public object? DataCompression { get; init; }

        public object? XmlCompression { get; init; }

        public void JoinDataCompression(object options) => host.Calls.Add("join data");

        public void JoinXmlCompression(object options) => host.Calls.Add("join xml");
    }

    private sealed class FakeRelation : IDefinedRelation, IDefinedRelationIndex
    {
        public List<string> Writes { get; } = [];

        public bool History { get; init; }

        public bool Period { get; init; }

        public bool Ledger { get; init; }

        public uint LedgerTable { get; init; }

        public bool Clustered { get; init; }

        public int ExistingKind { get; init; }

        public int ColumnType { get; init; } = 40;

        public int FilterColumn { get; init; } = -1;

        public int NamedColumn { get; set; } = 2;

        public string FullName => "dbo.t";

        public bool IsTemporalHistory => History;

        public bool HasTemporalSystemTimePeriod => Period;

        public bool IsLedger => Ledger;

        public uint LedgerCurrentTableId => LedgerTable;

        public bool HasClusteredIndex => Clustered;

        public IReadOnlyList<IDefinedRelationIndex> Indexes => [this];

        public int KeyCount => 2;

        public int ColumnCount => 2;

        public int RetentionFilterColumnId => FilterColumn;

        public int KeyColumnId(int ordinal) => ordinal;

        public DefinedTableColumn NthColumn(int ordinal) => Column(ordinal);

        public DefinedTableColumn Column(int columnId) => new(columnId, $"c{columnId}");

        public int ColumnSystemType(int columnId) => ColumnType;

        public int ColumnIdFromName(string name) => NamedColumn;

        public int GeneratedAlwaysColumnId(int kind) => kind == ExistingKind ? 1 : -1;

        public void RemoveRetentionFilterColumnId() => Writes.Add("remove");

        public void SetRetentionFilterColumn(int columnId, bool value) => Writes.Add($"set {columnId} {value}");
    }

    private sealed class FakeLayout : IHekatonRowLayout
    {
        public List<string> Calls { get; } = [];

        public int Size { get; init; }

        public bool HasRowIdColumn { get; set; }

        public void AddRowIdColumn() => Calls.Add("row id");

        public void AddKeyColumnName(string name) => Calls.Add($"key {name}");

        public void AddExistingColumn(DefinedTableColumn column) => Calls.Add($"column {column.ColumnId}");

        public void CheckColumn(HekatonNewColumn column) => Calls.Add($"check {column.Name}");

        public int MinimumPossibleSize() => Size;
    }

    private sealed class FakeSpace : IDestinationDataSpace
    {
        public bool FilegroupReadOnly { get; init; }

        public IPartitionDestinations? PartitionScheme { get; init; }
    }

    private sealed class FakeScheme(params IDestinationDataSpace[] destinations) : IPartitionDestinations
    {
        public int DestinationCount => destinations.Length;

        public IDestinationDataSpace Destination(int ordinal) => destinations[ordinal - 1];
    }

    private sealed class FakeSpaces : Dictionary<uint, IDestinationDataSpace>, IDataSpaceLookup
    {
        public IDestinationDataSpace? DataSpace(uint dataSpaceId) => this.GetValueOrDefault(dataSpaceId);
    }

    private sealed class FakeIndex(int indexId, uint dataSpace, uint? lob = null, bool skipped = false) : IIndexRowsetEntry
    {
        public int IndexId => indexId;

        public uint DataSpaceId => dataSpace;

        public uint? LobDataSpaceId => lob;

        public bool SkippedBySlot58 => false;

        public bool SkippedBySlot78 => skipped;

        public bool SkippedBySlot80 => false;
    }
}
