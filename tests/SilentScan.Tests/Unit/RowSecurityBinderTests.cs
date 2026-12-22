using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public class RowSecurityBinderTests
{
    private sealed record Node(int ClassNo, TableBinding Table, IReadOnlyList<ISecurityNode> Children) : ISecurityNode;

    private static Node Leaf(int classNo = 0) => new(classNo, new TableBinding(), []);

    private sealed record Policy(byte Flags) : ISecurityPolicy
    {
        public uint PredicateClass => 2;

        public uint OwnerObjectId => 55;

        public bool HasPredicate { get; init; } = true;

        public object? FindPredicate(uint objectId) => HasPredicate ? new object() : null;
    }

    private sealed class Binder : RowSecurityBinder
    {
        public List<Policy> Policies { get; } = [new Policy(1)];

        public ExternalPolicyInfo External { get; set; }

        public bool DefinitionBinds { get; set; } = true;

        public bool Errors { get; set; }

        public Node Child { get; set; } = Leaf(0xef);

        public List<string> Calls { get; } = [];

        protected override ExternalPolicyInfo FindExternalPolicyInfo(uint databaseId, uint objectId) => External;

        protected override int PolicyCount(TableBinding table) => Policies.Count;

        protected override ISecurityPolicy Policy(TableBinding table, int ordinal) => Policies[ordinal - 1];

        protected override ISecurityNode? BindPredicateDefinition(object predicate, TableBinding table, uint setOptionBits) => DefinitionBinds ? Leaf() : null;

        protected override ISecurityNode? CopyTree(ISecurityNode? tree) => tree;

        protected override ISecurityNode GenerateApply(ISecurityNode input, ISecurityNode predicate, int joinKind, int applyMode)
        {
            Calls.Add($"apply{applyMode}");
            Calls.Add($"join{joinKind}");
            return new Node(0, new TableBinding(), [input, Child]);
        }

        protected override ISecurityNode? BindTree(ISecurityNode apply, PredicateBindContext context)
        {
            Calls.Add("tree");
            return apply;
        }

        protected override ISecurityNode? RelationalBind(ISecurityNode apply, PredicateBindContext context)
        {
            Calls.Add("relational");
            return apply;
        }

        protected override bool QueryHasErrors() => Errors;

        protected override void TagIgnoredForEstimates(ISecurityNode node) => Calls.Add("tag");
    }

    private static TableBinding Table(ushort type = TableObjectKinds.UserTable) => new() { TypeCode = type, Found = new FakeObject() };

    private static (ISecurityNode Result, IReadOnlyList<EngineError> Errors) Run(Binder binder, TableBinding? table = null, SecuritySession? session = null, bool relational = false, QueryBindState? query = null)
    {
        var errors = new BindErrors();
        var result = binder.Apply(Leaf(), table ?? Table(), query ?? new QueryBindState(), session ?? new SecuritySession(), relational, errors);
        return (result, errors.Raised);
    }

    [Theory]
    [InlineData(TableObjectKinds.UserTable, true)]
    [InlineData(TableObjectKinds.View, true)]
    [InlineData(TableObjectKinds.InlineFunction, false)]
    [InlineData(TableObjectKinds.InternalTable, false)]
    public void OnlyTablesAndViewsGetPolicies(ushort type, bool applied)
    {
        var binder = new Binder();
        Run(binder, Table(type));
        Assert.Equal(applied, binder.Calls.Count > 0);
    }

    [Theory]
    [InlineData(true, true, true, false, false, false, true)]
    [InlineData(true, false, true, false, false, false, false)]
    [InlineData(false, true, true, false, false, false, false)]
    [InlineData(true, true, false, true, false, false, true)]
    [InlineData(true, true, false, false, false, false, false)]
    [InlineData(false, false, false, false, true, false, true)]
    [InlineData(false, false, false, false, true, true, false)]
    public void ExternalTableGates(bool polybaseSwitch, bool polybase, bool first, bool second, bool warehouse, bool hidden, bool applied)
    {
        var binder = new Binder { External = new ExternalPolicyInfo(first, second) };
        var session = new SecuritySession { PolybaseRlsSwitch = polybaseSwitch, PolybaseEnabled = polybase, WarehouseCounter = warehouse, WarehouseFeaturesHidden = hidden };
        Run(binder, Table(TableObjectKinds.ExternalTable), session);
        Assert.Equal(applied, binder.Calls.Count > 0);
    }

    [Fact]
    public void WarehouseTraceFlagHidesFeatures() =>
        Assert.False(RowSecurityBinder.WarehouseFeaturesExposed(new SecuritySession { WarehouseCounter = true, SessionTraceFlag10004 = true }));

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void ApplyModeFollowsBlockFlag(byte flags)
    {
        var binder = new Binder();
        binder.Policies[0] = new Policy(flags);
        var result = Run(binder);
        Assert.Contains(flags == 1 ? "apply1" : "apply2", binder.Calls);
        Assert.Contains("join8", binder.Calls);
        Assert.Equal(flags == 5, result.Result.Children[1].Table.BlockPredicateTarget);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public void PolicyMustBeEnabled(byte flags, bool applied)
    {
        var binder = new Binder();
        binder.Policies[0] = new Policy(flags);
        Run(binder);
        Assert.Equal(applied, binder.Calls.Count > 0);
    }

    [Theory]
    [InlineData(3, true, false)]
    [InlineData(1, true, true)]
    [InlineData(3, false, true)]
    public void ReplicationExemption(byte flags, bool replication, bool applied)
    {
        var binder = new Binder();
        binder.Policies[0] = new Policy(flags);
        Run(binder, session: new SecuritySession { LoginBits = replication ? 0x3000u : 0x1000u });
        Assert.Equal(applied, binder.Calls.Count > 0);
    }

    [Fact]
    public void ReplicationLoginSources()
    {
        Assert.True(RowSecurityBinder.IsReplicationLogin(new SecuritySession { LoginChain = [new(1, 2)] }));
        Assert.False(RowSecurityBinder.IsReplicationLogin(new SecuritySession { LoginChain = [new(0, 2), new(1, 1)] }));
        Assert.True(RowSecurityBinder.IsReplicationLogin(new SecuritySession { SessionTraceFlag9642 = true }));
        Assert.False(RowSecurityBinder.IsReplicationLogin(new SecuritySession { LoginBits = 0x7000 }));
    }

    public static TheoryData<SecuritySession> Exemptions => new()
    {
        new SecuritySession { CompileFlags50 = 2 },
        new SecuritySession { CompileFlags50 = 4 },
        new SecuritySession { HasViewDependencies = true },
        new SecuritySession { CompileFlags = 0x2000 },
        new SecuritySession { InUpgrade = true },
        new SecuritySession { InCreateTemporalOrAlterTable = true },
        new SecuritySession { CompileFlags = 0x40 },
        new SecuritySession { StatementByte = 0x40 },
        new SecuritySession { CompileFlags = 0x80 },
        new SecuritySession { StatementWord = 0x8000 },
        new SecuritySession { ExecutionFlags = 0x800 },
        new SecuritySession { QueryFlags = 8 },
        new SecuritySession { SwitchingPartition = true },
        new SecuritySession { InsideDbcc = true },
        new SecuritySession { IsWarehouseBackendInstance = true },
        new SecuritySession { SessionByte107 = 0x20 },
    };

    [Theory]
    [MemberData(nameof(Exemptions))]
    public void ExemptionsSkipPolicies(SecuritySession session) => Assert.False(RowSecurityBinder.PoliciesApply(new QueryBindState(), session));

    [Theory]
    [InlineData(0xf7, 4, false)]
    [InlineData(0xf7, 0, true)]
    [InlineData(0xf8, 4, true)]
    public void SelectIntoExemption(int classNo, byte switches, bool applies) =>
        Assert.Equal(applies, RowSecurityBinder.PoliciesApply(new QueryBindState { ClassNo = classNo, SwitchFlags = switches }, new SecuritySession()));

    [Fact]
    public void LastPolicyWinsAndRecordsOwner()
    {
        var binder = new Binder();
        binder.Policies.Add(new Policy(5));
        binder.Policies.Add(new Policy(1) { HasPredicate = false });
        var table = Table();
        Run(binder, table);
        Assert.Contains("apply2", binder.Calls);
        Assert.Equal(55u, table.PredicateObjectId);
    }

    [Fact]
    public void UnboundDefinitionRaisesAndReturnsUnchanged()
    {
        var binder = new Binder { DefinitionBinds = false };
        var result = Run(binder);
        Assert.Equal([new EngineError(33272, 16, 0), new EngineError(33272, 25, 0)], result.Errors);
        Assert.Empty(binder.Calls);
    }

    [Theory]
    [InlineData(1, true, 1)]
    [InlineData(5, true, 0)]
    [InlineData(1, false, 0)]
    public void FilterPredicateErrors(byte flags, bool errors, int count)
    {
        var binder = new Binder { Errors = errors };
        binder.Policies[0] = new Policy(flags);
        var query = new QueryBindState();
        var result = Run(binder, query: query);
        Assert.Equal(count, result.Errors.Count(e => e == new EngineError(33512, 16, 2)));
        Assert.Equal(4, query.SecurityFlags);
    }

    [Fact]
    public void FilterPredicateShapeAndBindMode()
    {
        var binder = new Binder { Child = Leaf(0xee) };
        Assert.Equal(new EngineError(33513, 16, 2), Assert.Single(Run(binder, relational: true).Errors));
        Assert.Contains("relational", binder.Calls);
        binder = new Binder();
        Assert.Empty(Run(binder).Errors);
        Assert.Contains("tree", binder.Calls);
    }

    [Theory]
    [InlineData(true, false, 0, 0, true)]
    [InlineData(false, true, 0, 0, true)]
    [InlineData(false, false, 0, 0, false)]
    [InlineData(false, false, 4, 0, true)]
    [InlineData(false, false, 8, 0, false)]
    [InlineData(false, false, 8, 8, true)]
    [InlineData(false, false, 4, 8, false)]
    public void Tagging(bool server, bool trace, byte byte41, byte byte48, bool tagged)
    {
        var session = new SecuritySession { ServerTagSwitch = server, SessionTraceFlag110 = trace, SetOptionsByte41 = byte41, SetOptionsByte48 = byte48 };
        var binder = new Binder();
        Run(binder, session: session);
        Assert.Equal(tagged, binder.Calls.Contains("tag"));
    }
}
