using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public class ViewReferenceTests
{
    private sealed class Scan : ViewDependencyScan
    {
        public bool Marks { get; set; }

        public List<IDependentOperator?> Children { get; } = [];

        protected override bool MarksTableForQuery(QueryBindState query) => Marks;

        protected override IEnumerable<IDependentOperator?> Dependents(TableBinding table) => Children;

        protected override uint LedgerColumnId(TableBinding table) => 0;

        protected override TableBinding CopyToScope(TableBinding parent, object? memoryScope) => new() { MemoryScope = memoryScope, DisplayName = "copy" };
    }

    private sealed class Dependent(bool result) : IDependentOperator
    {
        public bool ScanInView(TableBinding? parent, ViewTableSet view) => result;
    }

    private sealed record Node(int ClassNo, IReadOnlyList<IViewNode> Children, int SplitCount = 0) : IViewNode;

    private sealed class Body : IBoundViewBody
    {
        public IReadOnlyList<BoundColumnShape> Columns { get; set; } = [];

        public List<ViewOutput?> Outputs { get; } = [new ViewOutput(1)];

        public ViewOutput? Output(int index) => Outputs[index];

        public byte SwitchFlags { get; set; }

        public uint? HintWord { get; set; }

        public uint TableOptionWord => 0;

        public IReadOnlyList<TableBinding> Tables { get; set; } = [new TableBinding()];

        public object? XmlContext { get; set; }

        public IReadOnlyList<TableBinding> Securables { get; set; } = [];
    }

    private sealed class Binder(Scan scan) : ViewReferenceBinder(scan)
    {
        public Body? Definition { get; set; } = new();

        public List<StoredColumnShape> Stored { get; } = [];

        public bool Indexable { get; set; } = true;

        public bool Snapshot { get; private set; }

        public int ErrorId { get; private set; }

        public bool Strict { get; private set; }

        public bool Udt { get; set; }

        public bool UdtOk { get; set; } = true;

        public bool Partial { get; set; }

        public int? Mapped { get; set; } = 5;

        public bool XmlChanged { get; set; }

        public bool FunctionsStale { get; set; }

        public bool BuiltinsStale { get; set; }

        public bool ScanOk { get; set; } = true;

        public ViewTableSet Set { get; } = new();

        public bool Temporal { get; set; } = true;

        public IViewNode Copy { get; set; } = new Node(1, []);

        public List<string> Calls { get; } = [];

        protected override void BuildCompileObject(TableBinding view, out uint cachingWord, out uint optionWord) => (cachingWord, optionWord) = (0, 0);

        protected override IBoundViewBody? BindDefinition(ViewCompileOptions options) => Definition;

        protected override IReadOnlyList<StoredColumnShape> StoredColumns(TableBinding view) => Stored;

        protected override bool IsViewIndexable(IBoundViewBody body, TableBinding view, bool strict, int errorId, IEngineErrorSink errors)
        {
            (Strict, ErrorId) = (strict, errorId);
            return Indexable;
        }

        protected override bool IsViewSnapshotIndexable(IBoundViewBody body, TableBinding view, bool strict, int errorId, IEngineErrorSink errors)
        {
            Snapshot = true;
            return Indexable;
        }

        protected override void FailCompile() => Calls.Add("fail");

        protected override void BuildParameterMap(IBoundViewBody body) => Calls.Add("parameters");

        protected override bool HasUdtParameters() => Udt;

        protected override bool UdtSchemaUnchanged() => UdtOk;

        protected override void RegisterUdtParameters() => Calls.Add("register");

        protected override IViewNode CopyBody(IBoundViewBody body) => Copy;

        protected override IEnumerable<int> ViewColumnIds(TableBinding view) => [3];

        protected override bool IsPartialRemap => Partial;

        protected override ViewOutput? Remap(int columnId) => Mapped is { } id ? new ViewOutput(id) : null;

        protected override void MarkRemapMiss() => Calls.Add("miss");

        protected override void SetSource(TableBinding view, int columnId, ViewOutput? source) => Calls.Add($"source{columnId}:{source?.ColumnId}");

        protected override bool IsAccessed(TableBinding view, int columnId) => true;

        protected override void PropagateAccessed(ViewOutput? source) => Calls.Add("accessed");

        protected override void PropagateFlags(QueryBindState query, IBoundViewBody body) => Calls.Add("flags");

        protected override void MarkRemappedTable(TableBinding table) => table.CopiedFromView = true;

        protected override bool XmlSchemaChanged(IBoundViewBody body) => XmlChanged;

        protected override void MergeXmlContext(QueryBindState query, IBoundViewBody body, TableBinding view) => Calls.Add("xml");

        protected override TableBinding CopySecurable(TableBinding securable) => securable;

        protected override bool MergeUserFunctionChecks(IBoundViewBody body) => FunctionsStale;

        protected override bool MergeBuiltinChecks(IBoundViewBody body) => BuiltinsStale;

        protected override void RemoveCachedPlan(uint databaseId, uint objectId, int reason, int mode) => Calls.Add($"remove{reason},{mode}");

        protected override void AddHints(QueryBindState query, uint hintWord) => Calls.Add($"hints{hintWord}");

        protected override ViewTableSet? CreateTableSet(int tableCount, uint optionWord, TableBinding view, QueryBindState query) => Set;

        protected override bool ScanBody(IViewNode body, TableBinding view, ViewTableSet tables, IEngineErrorSink errors) => ScanOk;

        protected override void CountScanFailure() => Calls.Add("count");

        protected override bool IsSystemTemporal(TableBinding table) => Temporal;

        protected override void AddSecurityCheck(QueryBindState query, TableBinding securable) => Calls.Add("security");
    }

    private static TableBinding View() => new() { TypeCode = TableObjectKinds.View, DatabaseId = 5, ObjectId = 9, SchemaId = 1 };

    private static (bool Succeeded, IReadOnlyList<EngineError> Errors) Run(Binder binder, TableBinding? view = null, ViewBindSession? session = null, QueryBindState? query = null, object? temporal = null)
    {
        var errors = new BindErrors();
        var result = binder.Resolve(new ViewAnchorState { Table = view ?? View(), TemporalClause = temporal }, query ?? new QueryBindState(), new FakeAccess(), session ?? new ViewBindSession(), errors);
        return (result.Succeeded, errors.Raised);
    }

    [Fact]
    public void SelfReferenceIsFoundOnTheChain()
    {
        var view = View();
        view.Enclosing = new TableBinding { DatabaseId = 5, ObjectId = 8, Enclosing = new TableBinding { DatabaseId = 0x10005, ObjectId = 9 } };
        var result = Run(new Binder(new Scan()), view);
        Assert.Equal([new EngineError(4429, 16, 1), new EngineError(200, 25, 1)], result.Errors);
        view.Enclosing = new TableBinding { DatabaseId = 6, ObjectId = 9 };
        Assert.True(Run(new Binder(new Scan()), view).Succeeded);
    }

    [Fact]
    public void DefinitionThatDoesNotBindRaises()
    {
        var result = Run(new Binder(new Scan()) { Definition = null });
        Assert.False(result.Succeeded);
        Assert.Equal(new EngineError(4413, 16, 2), Assert.Single(result.Errors));
    }

    [Theory]
    [InlineData(0ul, 0ul, false)]
    [InlineData(4ul, 4ul, true)]
    [InlineData(4ul, 5ul, false)]
    public void ColumnCheckSkippedWhenVersionMatches(ulong plan, ulong stored, bool succeeds)
    {
        var view = View();
        view.ViewVersion = stored;
        view.ColumnCount = 1;
        var binder = new Binder(new Scan());
        Assert.Equal(succeeds, Run(binder, view, new ViewBindSession { PlanVersion = plan }).Succeeded);
        Assert.Equal(!succeeds, binder.Calls.Contains("remove1,5"));
    }

    [Theory]
    [InlineData(0x40u, 0u, false, 0x32e4, true)]
    [InlineData(0x100u, 0u, false, 0x32e4, false)]
    [InlineData(0x80u, 0u, false, 0x3318, true)]
    [InlineData(0x40u, 0x1000u, true, 0, false)]
    [InlineData(0x40u, 0x2000u, true, 0, false)]
    [InlineData(0u, 0u, false, 0, false)]
    public void IndexabilityCheckSelection(uint flags, uint flags50, bool snapshot, int errorId, bool strict)
    {
        var binder = new Binder(new Scan());
        Run(binder, session: new ViewBindSession { CompileFlags = flags, CompileFlags50 = flags50 });
        Assert.Equal((snapshot, errorId, strict), (binder.Snapshot, binder.ErrorId, binder.Strict));
    }

    [Theory]
    [InlineData(0xf7, 4, false)]
    [InlineData(0xf7, 0, true)]
    [InlineData(0xf8, 4, true)]
    public void NotIndexableRaisesUnlessExempt(int classNo, byte switches, bool raised)
    {
        var binder = new Binder(new Scan()) { Indexable = false };
        var result = Run(binder, session: new ViewBindSession { CompileFlags = 0x40 }, query: new QueryBindState { ClassNo = classNo, SwitchFlags = switches });
        Assert.Equal(raised, result.Errors.Contains(new EngineError(200, 25, 1)));
        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void InlineFunctionParameters(bool udt, bool unchanged, bool succeeds)
    {
        var view = View();
        view.TypeCode = TableObjectKinds.InlineFunction;
        var binder = new Binder(new Scan()) { Udt = udt, UdtOk = unchanged };
        Assert.Equal(succeeds, Run(binder, view).Succeeded);
        Assert.Contains("parameters", binder.Calls);
        Assert.Equal(udt && unchanged, binder.Calls.Contains("register"));
    }

    [Theory]
    [InlineData(false, 5, "source3:5", false)]
    [InlineData(false, null, "source3:", false)]
    [InlineData(true, 5, "source3:5", false)]
    [InlineData(true, null, "source3:1", true)]
    public void ColumnSourcesAreRemapped(bool partial, int? mapped, string call, bool miss)
    {
        var binder = new Binder(new Scan()) { Partial = partial, Mapped = mapped };
        Run(binder);
        Assert.Contains(call, binder.Calls);
        Assert.Equal(miss, binder.Calls.Contains("miss"));
    }

    [Fact]
    public void MissingOutputGivesNoSource()
    {
        var binder = new Binder(new Scan());
        binder.Definition!.Outputs[0] = null;
        var sources = new List<ViewOutput?>();
        binder.Resolve(new ViewAnchorState { Table = View(), Sources = sources }, new QueryBindState(), new FakeAccess(), new ViewBindSession(), new BindErrors());
        Assert.Contains("source3:", binder.Calls);
        Assert.Null(Assert.Single(sources));
    }

    [Theory]
    [InlineData(0x08, 0x09)]
    [InlineData(0x80, 0x0c)]
    [InlineData(0x20, 0x08)]
    public void SwitchBitsAreCopiedToAnchor(byte body, byte anchorFlags)
    {
        var binder = new Binder(new Scan());
        binder.Definition!.SwitchFlags = body;
        var anchor = new ViewAnchorState { Table = View() };
        binder.Resolve(anchor, new QueryBindState(), new FakeAccess(), new ViewBindSession(), new BindErrors());
        Assert.Equal(anchorFlags, anchor.Flags);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void StaleDefinitionIsDiscarded(bool xml, bool functions, bool builtins)
    {
        var binder = new Binder(new Scan()) { XmlChanged = xml, FunctionsStale = functions, BuiltinsStale = builtins };
        binder.Definition!.XmlContext = new object();
        Assert.False(Run(binder).Succeeded);
        Assert.Contains("remove1,5", binder.Calls);
        Assert.Equal(!xml, binder.Calls.Contains("xml"));
    }

    [Fact]
    public void ScanFailuresRemoveThePlan()
    {
        var binder = new Binder(new Scan()) { ScanOk = false };
        Assert.False(Run(binder).Succeeded);
        Assert.Contains("remove4,2", binder.Calls);
        Assert.Contains("count", binder.Calls);
        var scan = new Scan();
        scan.Children.Add(new Dependent(false));
        binder = new Binder(scan);
        binder.Definition!.Securables = [new TableBinding()];
        Assert.False(Run(binder).Succeeded);
        Assert.Contains("remove4,3", binder.Calls);
        binder = new Binder(new Scan());
        binder.Definition!.Securables = [new TableBinding()];
        Assert.True(Run(binder).Succeeded);
        Assert.Contains("security", binder.Calls);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void TemporalTablesAreFlagged(bool clause, bool temporal, bool flagged)
    {
        var binder = new Binder(new Scan()) { Temporal = temporal };
        binder.Set.Tables.Add(new TableBinding());
        var view = View();
        Run(binder, view, temporal: clause ? new object() : null);
        Assert.Equal(flagged, view.TemporalInView);
    }

    [Theory]
    [InlineData(1ul, 1u, new[] { 364, 4430 })]
    [InlineData(1ul, 0u, new[] { 4430 })]
    [InlineData(0ul, 1u, new int[0])]
    public void IndexHintsOnView(ulong word, uint count, int[] numbers)
    {
        var view = View();
        view.Hints = new TableHintState { IndexHintWord = word, IndexHintCount = count };
        var result = Run(new Binder(new Scan()), view);
        Assert.Equal(numbers, result.Errors.Select(e => e.Number));
        Assert.True(result.Succeeded);
    }

    [Fact]
    public void UnionFlagsFlowBetweenAnchorAndSet()
    {
        var union = new Node(0xda, [new Node(0xce, [new Node(0xcc, [])])]);
        var binder = new Binder(new Scan()) { Copy = union };
        binder.Set.Flags = 2;
        binder.Definition!.HintWord = 6;
        var anchor = new ViewAnchorState { Table = View() };
        binder.Resolve(anchor, new QueryBindState(), new FakeAccess(), new ViewBindSession(), new BindErrors());
        Assert.Equal((0x0e, 3), ((int)anchor.Flags, (int)binder.Set.Flags));
        Assert.Contains("hints6", binder.Calls);
    }

    [Fact]
    public void UpdatableUnionShape()
    {
        var project = new Node(0xcc, []);
        Assert.False(ViewReferenceBinder.IsUpdatableUnion(new Node(0xcc, [])));
        Assert.True(ViewReferenceBinder.IsUpdatableUnion(new Node(0xda, [])));
        Assert.False(ViewReferenceBinder.IsUpdatableUnion(new Node(0xda, [project])));
        Assert.True(ViewReferenceBinder.IsUpdatableUnion(new Node(0xda, [new Node(0xce, [new Node(0xe2, [project], 1)])])));
        Assert.False(ViewReferenceBinder.IsUpdatableUnion(new Node(0xda, [new Node(0xce, [new Node(0xe2, [project])])])));
        Assert.False(ViewReferenceBinder.IsUpdatableUnion(new Node(0xda, [new Node(0xce, [new Node(0x1, [])])])));
    }

    [Theory]
    [InlineData(false, false, TableObjectKinds.View, 1u, false, 0x40u)]
    [InlineData(false, false, TableObjectKinds.InlineFunction, 2u, false, 0x40u)]
    [InlineData(false, false, TableObjectKinds.UserTable, 1u, false, 0u)]
    [InlineData(false, false, TableObjectKinds.View, 3u, false, 0u)]
    [InlineData(false, false, TableObjectKinds.View, 4u, false, 0u)]
    [InlineData(false, true, TableObjectKinds.View, 1u, false, 0u)]
    [InlineData(true, true, TableObjectKinds.View, 3u, false, 0x40u)]
    public void CachingWord(bool offByCompile, bool warehouse, ushort type, uint schema, bool temporal, uint expected)
    {
        var view = View();
        view.TypeCode = type;
        view.SchemaId = schema;
        var session = new ViewBindSession { ViewCachingOffByCompile = offByCompile, IsWarehouseSession = warehouse, ViewCachingDisabled = true, FunctionCachingDisabled = true };
        var options = new Binder(new Scan()).CompileOptions(new ViewAnchorState { Table = view, TemporalClause = temporal ? new object() : null }, new QueryBindState(), session);
        Assert.Equal(expected, options.CachingWord);
    }

    [Theory]
    [InlineData(true, 0, 0u, 0u)]
    [InlineData(false, 0xfb, 0u, 0x40u)]
    [InlineData(false, 0xfb, 2u, 0u)]
    [InlineData(false, 0xf8, 0u, 0x20u)]
    [InlineData(false, 0xfa, 0u, 0x20u)]
    [InlineData(false, 0xf7, 0u, 0u)]
    [InlineData(true, 0xfa, 0u, 0u)]
    public void OptionWordByQueryClass(bool outer, int classNo, uint flags50, uint expected)
    {
        var options = new Binder(new Scan()).CompileOptions(
            new ViewAnchorState { Table = View() },
            new QueryBindState { ClassNo = classNo },
            new ViewBindSession { HasOuterEnvironment = outer, CompileFlags50 = flags50 });
        Assert.Equal(expected, options.OptionWord);
    }

    [Fact]
    public void OptionWordBySessionAndView()
    {
        var view = View();
        view.LedgerCurrentTableId = 1;
        view.ReplicatedSystemObject = true;
        view.Found = new FakeObject { Header = FakeObject.HeaderOf(TableObjectKinds.View), SchemaId = 4 };
        var session = new ViewBindSession { ReplicatedMasterEnabled = true, InModuleEncryptionDeduction = true, ExecutionOptions = 2, EnvironmentFlags = 8, HasOuterEnvironment = true };
        var options = new Binder(new Scan()).CompileOptions(new ViewAnchorState { Table = view, TemporalClause = new object() }, new QueryBindState(), session);
        Assert.Equal((0x1020092u, 0x40u), (options.OptionWord, options.CachingWord));
        view.ReplicatedSystemObject = false;
        options = new Binder(new Scan()).CompileOptions(new ViewAnchorState { Table = view }, new QueryBindState(), session);
        Assert.Equal(0x1000092u, options.OptionWord);
    }

    [Theory]
    [InlineData(1, true, true, 1, 1, true)]
    [InlineData(2, true, true, 1, 1, false)]
    [InlineData(1, false, true, 1, 1, false)]
    [InlineData(1, true, false, 1, 1, false)]
    [InlineData(1, true, true, 0, 1, false)]
    [InlineData(1, true, true, 1, 0, false)]
    [InlineData(0, false, false, 0, 0, true)]
    public void StoredColumnsAreComparedByPosition(int count, bool bit, bool second, int storedBit, int storedSecond, bool match)
    {
        var type = TypeInfoConstruction.Init(0x38);
        var result = ViewReferenceBinder.ColumnsMatch(count, [new BoundColumnShape(type, bit, second)], [new StoredColumnShape(type, storedBit, storedSecond)]);
        Assert.Equal(match, result);
    }

    [Fact]
    public void DifferentTypesDoNotMatch() =>
        Assert.False(ViewReferenceBinder.ColumnsMatch(
            1,
            [new BoundColumnShape(TypeInfoConstruction.Init(0x38), false, false)],
            [new StoredColumnShape(TypeInfoConstruction.Init(0x7f), 0, 0)]));

    [Fact]
    public void RefreshFollowsRemoteAndChain()
    {
        var scan = new Scan();
        var access = new FakeAccess();
        Assert.True(scan.RefreshBinding(new TableBinding(), access));
        Assert.True(scan.RefreshBinding(new TableBinding { Remote = new FakeRemote() }, access));
        var stale = new TableBinding { Found = new FakeObject(), Version = new ObjectVersionReference(1, 1, 1, 1), Access = access };
        Assert.False(scan.RefreshBinding(new TableBinding { ProviderKind = 1, Remote = new FakeRemote { SourceKind = 5, Inner = stale } }, access));
        Assert.Null(stale.Found);
        Assert.Null(stale.Access);
        var current = new FakeObject();
        access.Main.Child = current;
        var next = new TableBinding { Found = current, Kind = 9, ScanChained = true };
        var table = new TableBinding { Found = current, Version = new ObjectVersionReference(7, 5, 100, 3), Enclosing = next };
        Assert.True(scan.RefreshBinding(table, access));
        Assert.Equal(100u, next.ObjectId);
        next = new TableBinding { Found = current, Kind = 9 };
        table = new TableBinding { Found = current, Kind = 9, Enclosing = next };
        Assert.True(scan.RefreshBinding(table, access));
        Assert.Equal(0u, next.ObjectId);
    }

    [Theory]
    [InlineData(31, false, 0)]
    [InlineData(32, false, 2)]
    [InlineData(32, true, 0)]
    public void NestingLimit(int parentLevel, bool chained, int errorCount)
    {
        var errors = new BindErrors();
        var parent = new TableBinding { NestLevel = parentLevel, ScanChained = chained };
        var scan = new Scan { Marks = true };
        var table = new TableBinding();
        Assert.True(scan.ScanInView(table, parent, new QueryBindState(), new FakeAccess(), new ViewTableSet(), errors));
        Assert.Equal(errorCount, errors.Raised.Count);
        Assert.True(table.QueryMarked);
        Assert.Same(parent, table.Enclosing);
    }

    [Fact]
    public void SynonymTargetsAreScannedWithoutReparenting()
    {
        var synonym = new TableBinding { TypeCode = TableObjectKinds.Synonym };
        var table = new TableBinding { Enclosing = synonym };
        var parent = new TableBinding();
        Assert.True(new Scan().ScanInView(table, parent, new QueryBindState(), new FakeAccess(), new ViewTableSet(), new BindErrors()));
        Assert.Same(synonym, table.Enclosing);
        Assert.Same(parent, synonym.Enclosing);
        var scan = new Scan();
        scan.Children.Add(null);
        scan.Children.Add(new Dependent(false));
        Assert.False(scan.ScanInView(table, null, new QueryBindState(), new FakeAccess(), new ViewTableSet(), new BindErrors()));
    }

    [Fact]
    public void ParentIsChosenCopiedAndPropagated()
    {
        var scan = new Scan();
        var head = new TableBinding { Enclosing = new TableBinding { ScanChained = true } };
        var table = new TableBinding { Enclosing = head };
        scan.SetParent(table, new TableBinding());
        Assert.Same(head, table.Enclosing);
        var inner = new TableBinding();
        table = new TableBinding { MemoryScope = new object(), Remote = new FakeRemote { SourceKind = 5, Inner = inner } };
        scan.SetParent(table, new TableBinding());
        Assert.Equal("copy", table.Enclosing!.DisplayName);
        Assert.NotNull(inner.Enclosing);
        table = new TableBinding { Remote = new FakeRemote { SourceKind = 4, Inner = inner = new TableBinding() } };
        scan.SetParent(table, null);
        Assert.Null(inner.Enclosing);
    }
}
