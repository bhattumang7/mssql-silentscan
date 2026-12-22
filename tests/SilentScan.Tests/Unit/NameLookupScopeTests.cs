using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class NameLookupScopeTests
{
    private static ColumnQualifier None => default;

    private static ColumnLookupStatus Run(NameLookupScope scope, ColumnQualifier qualifier, LookupResult? result = null, string name = "a") =>
        scope.LookupColumn(0, qualifier, name, result ?? new LookupResult());

    [Fact]
    public void Empty_reference_is_missing_and_a_name_or_qualifier_is_searched()
    {
        var session = FakeSession.Create();
        var space = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a"));
        var scope = new NameLookupScope { Session = session, NameSpace = space };

        Assert.Equal(ColumnLookupStatus.Missing, Run(scope, None, name: ""));
        Assert.Empty(space.Calls);
        Assert.Equal(ColumnLookupStatus.Found, Run(scope, Names.Qualified("t"), name: ""));
        Assert.Equal(ColumnLookupStatus.Found, Run(scope, Names.Kind(1), name: ""));
        Assert.Equal(ColumnLookupStatus.Found, Run(scope, None));
    }

    [Theory]
    [InlineData(0xe, 0)]
    [InlineData(0, 1)]
    public void Hidden_name_space_answers_by_qualifier_alone(int kind, int flags57)
    {
        var session = FakeSession.Create();
        var space = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a"));
        var scope = new NameLookupScope { Session = session, NameSpace = space, Kind = kind, Flags57 = (byte)flags57 };

        Assert.Equal(ColumnLookupStatus.Missing, Run(scope, None));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Run(scope, Names.Qualified("t")));
        Assert.Empty(space.Calls);
    }

    [Fact]
    public void Absent_and_emptied_name_spaces_answer_by_qualifier_alone()
    {
        var session = FakeSession.Create();
        Assert.Equal(ColumnLookupStatus.Missing, Run(new NameLookupScope { Session = session }, None));
        var space = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a")) { StateFlags = 4 };
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Run(new NameLookupScope { Session = session, NameSpace = space }, Names.Kind(2)));
        Assert.Empty(space.Calls);
    }

    [Theory]
    [InlineData(0x10, true, true, 1)]
    [InlineData(0x10, false, true, 2)]
    [InlineData(0x10, false, false, 0)]
    [InlineData(0, true, true, 0)]
    public void Alternate_name_spaces_apply_in_order(int flags56, bool first, bool second, int expected)
    {
        var session = FakeSession.Create();
        var table = new TableBinding ();
        var rebound = new FakeColumn("a");
        table.Data().Referenced[3] = rebound;
        var holder = new TableBinding { LoadSource = table };
        var columns = new[]
        {
            new FakeColumn("a"),
            new FakeColumn("a"),
            new FakeColumn("a") { From = new FakeColumn("a") { OwnTable = holder, Id = 3 } },
        };
        var spaces = columns.Select(c => new ScriptedNameSpace(session, ColumnLookupStatus.Found, c)).ToArray();
        var scope = new NameLookupScope
        {
            Session = session,
            NameSpace = spaces[0],
            FirstAlternate = first ? spaces[1] : null,
            SecondAlternate = second ? spaces[2] : null,
            Flags56 = (byte)flags56,
        };
        var result = new LookupResult();

        Run(scope, None, result);

        Assert.Single(spaces[expected].Calls);
        if (expected == 2)
        {
            Assert.Same(rebound, result.Column);
            Assert.Null(rebound.Owner);
        }
        else
        {
            Assert.Same(scope, result.Column!.Owner);
        }
    }

    [Fact]
    public void Second_alternate_keeps_its_column_when_the_high_bit_is_set_and_owner_is_not_replaced()
    {
        var session = FakeSession.Create();
        var column = new FakeColumn("a");
        var space = new ScriptedNameSpace(session, ColumnLookupStatus.Ambiguous, column);
        var scope = new NameLookupScope { Session = session, SecondAlternate = space, Flags56 = 0x10, Flags54 = 0x80 };
        var result = new LookupResult();

        Assert.Equal(ColumnLookupStatus.Ambiguous, Run(scope, None, result));
        Assert.Same(column, result.Column);
        Assert.Same(scope, column.Owner);

        var other = new NameLookupScope { Session = session, NameSpace = space };
        Run(other, None);
        Assert.Same(scope, column.Owner);
    }

    [Theory]
    [InlineData(1, ColumnLookupStatus.Missing, 1)]
    [InlineData(1, ColumnLookupStatus.OtherQualifier, 4)]
    [InlineData(0, ColumnLookupStatus.Missing, 4)]
    public void Qualified_miss_stops_the_outward_search(int qualified, ColumnLookupStatus inner, int expected)
    {
        var session = FakeSession.Create();
        var parent = new NameLookupScope { Session = session, NameSpace = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a")) };
        var scope = new NameLookupScope { Session = session, NameSpace = new ScriptedNameSpace(session, inner), Parent = parent };

        Assert.Equal((ColumnLookupStatus)expected, Run(scope, qualified == 1 ? Names.Qualified("t") : None));
    }

    [Theory]
    [InlineData(0x40, ColumnLookupStatus.Missing)]
    [InlineData(0, ColumnLookupStatus.MissingFullTextKey)]
    public void Outward_search_takes_the_larger_status_unless_stopped(int flags54, ColumnLookupStatus expected)
    {
        var session = FakeSession.Create();
        var parent = new NameLookupScope { Session = session, NameSpace = new ScriptedNameSpace(session, ColumnLookupStatus.MissingFullTextKey) };
        var scope = new NameLookupScope { Session = session, NameSpace = new ScriptedNameSpace(session, ColumnLookupStatus.Missing), Parent = parent, Flags54 = (byte)flags54 };

        Assert.Equal(expected, Run(scope, None));
    }

    [Theory]
    [InlineData(0xe, 0, ColumnLookupStatus.Found, ColumnLookupStatus.Missing, 4115)]
    [InlineData(0, 1, ColumnLookupStatus.Ambiguous, ColumnLookupStatus.Missing, 4195)]
    [InlineData(0, 1, ColumnLookupStatus.Missing, ColumnLookupStatus.Missing, 0)]
    [InlineData(0, 1, ColumnLookupStatus.Found, ColumnLookupStatus.Found, 0)]
    [InlineData(0, 0, ColumnLookupStatus.Found, ColumnLookupStatus.Missing, 0)]
    public void Hidden_environment_reports_a_name_it_holds_itself(int kind, int flags57, ColumnLookupStatus own, ColumnLookupStatus outer, int number)
    {
        var session = FakeSession.Create();
        var parent = new NameLookupScope { Session = session, NameSpace = new ScriptedNameSpace(session, outer, new FakeColumn("a")) };
        var hidden = kind == 0xe || flags57 == 1;
        var scope = new NameLookupScope
        {
            Session = session,
            NameSpace = new ScriptedNameSpace(session, hidden ? own : ColumnLookupStatus.Missing, new FakeColumn("a")),
            Parent = parent,
            Kind = kind,
            Flags57 = (byte)flags57,
        };

        Run(scope, None);

        Assert.Equal(number == 0 ? [] : [number, 4115], session.Sink.Numbers.ToArray());
        if (number != 0)
        {
            Assert.Equal([15, 25], session.Sink.Errors.Select(e => e.Severity).ToArray());
        }
    }

    [Theory]
    [InlineData(160, ColumnLookupStatus.OtherQualifier, true)]
    [InlineData(160, ColumnLookupStatus.Missing, false)]
    [InlineData(100, ColumnLookupStatus.Missing, false)]
    [InlineData(90, ColumnLookupStatus.Missing, true)]
    [InlineData(90, ColumnLookupStatus.MissingFullTextKey, true)]
    public void Object_retry_depends_on_status_and_level(int level, ColumnLookupStatus first, bool retried)
    {
        var session = FakeSession.Create(level);
        session.Object = FakeObject.Of(TableObjectKinds.UserTable, 7, 8);
        session.Number = 2;
        var space = new ScriptedNameSpace(session, first);
        var scope = new NameLookupScope { Session = session, NameSpace = space };

        scope.LookupFixedId(0, Names.Qualified("t"), "a", new LookupResult());

        Assert.Equal(retried ? 2 : 1, space.Calls.Count);
        if (retried)
        {
            var second = space.Calls[1].Qualifier;
            Assert.Equal((2u, 7u, 8u, 2u), (second.Flags, second.Word8, second.WordC, second.Word10));
            Assert.Null(second.Name);
        }
    }

    [Fact]
    public void Object_retry_needs_a_plain_qualifier_a_miss_and_a_resolvable_object()
    {
        var session = FakeSession.Create(90);
        session.Object = FakeObject.Of(TableObjectKinds.UserTable, 7, 8);
        var space = new ScriptedNameSpace(session, ColumnLookupStatus.Missing);
        var scope = new NameLookupScope { Session = session, NameSpace = space };

        scope.LookupFixedId(0, None, "a", new LookupResult());
        scope.LookupFixedId(0, Names.Kind(1), "a", new LookupResult());
        scope.LookupFixedId(0, Names.Qualified("@v"), "a", new LookupResult());
        session.Object = null;
        scope.LookupFixedId(0, Names.Qualified("t"), "a", new LookupResult());
        Assert.Equal(4, space.Calls.Count);

        var found = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a"));
        session.Object = FakeObject.Of(TableObjectKinds.UserTable, 7, 8);
        new NameLookupScope { Session = session, NameSpace = found }.LookupFixedId(0, Names.Qualified("t"), "a", new LookupResult());
        Assert.Single(found.Calls);
    }

    [Theory]
    [InlineData(0x4e53, true)]
    [InlineData(0x4649, true)]
    [InlineData(0x2055, true)]
    [InlineData(0x2056, true)]
    [InlineData(0x2053, true)]
    [InlineData(0x5449, true)]
    [InlineData(0x2054, false)]
    [InlineData(0x5046, false)]
    public void Qualifier_object_types(int type, bool accepted)
    {
        var session = FakeSession.Create();
        session.Object = FakeObject.Of((uint)type, 7, 8);

        Assert.Equal(accepted, session.TryFindTableId(Names.Table("t"), out var database, out var obj, out var unresolved, out _));
        Assert.Equal(accepted ? (7u, 8u) : (0u, 0u), (database, obj));
        Assert.False(unresolved);
    }

    [Theory]
    [InlineData("other", "d", "s", true, 0)]
    [InlineData("SRV", "d", "s", false, 0)]
    [InlineData("srv", null, "s", false, 1)]
    [InlineData("srv", "d", null, false, 1)]
    public void Server_qualified_names(string server, string? database, string? schema, bool unresolved, int errors)
    {
        var session = FakeSession.Create();
        session.Object = FakeObject.Of(TableObjectKinds.View, 7, 8);
        var name = new ObjectNameParts(server, database, schema, "t", 4);

        Assert.True(session.TryFindTableId(name, out _, out _, out var flag, out _));
        Assert.Equal(unresolved, flag);
        Assert.Equal(errors, session.Sink.Errors.Count);
        Assert.All(session.Sink.Errors, e => Assert.Equal((7313, 16, 1, "Local Server"), (e.Number, e.Severity!.Value, e.State!.Value, (string?)e.Arguments[0])));
        Assert.All(session.Looked, n => Assert.Null(n.Server));
    }

    [Theory]
    [InlineData("@t", 1, true)]
    [InlineData("t", 1, false)]
    [InlineData("@t", 2, false)]
    public void Table_variable_names(string name, int parts, bool expected) =>
        Assert.Equal(expected, new ObjectNameParts(null, null, null, name, parts).IsTableVariable);
}
