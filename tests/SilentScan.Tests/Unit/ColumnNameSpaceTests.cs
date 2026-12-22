using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ColumnNameSpaceTests
{
    private static ColumnQualifier None => default;

    private static ColumnLookupStatus Look(ColumnNameSpace space, ColumnQualifier qualifier, int attribute = 0, LookupResult? result = null, string name = "a") =>
        space.LookupLocal(attribute, qualifier, name, result ?? new LookupResult());

    [Theory]
    [InlineData(ColumnAttributes.Identity, true)]
    [InlineData(ColumnAttributes.RowGuid, true)]
    [InlineData(ColumnAttributes.RowVersion, true)]
    [InlineData(ColumnAttributes.FullTextKey, true)]
    [InlineData(ColumnAttributes.FirstExtended, true)]
    [InlineData(ColumnAttributes.SecondExtended, true)]
    [InlineData(ColumnAttributes.ThirdExtended, true)]
    [InlineData(ColumnAttributes.FourthExtended, true)]
    [InlineData(ColumnAttributes.Special1000, false)]
    [InlineData(ColumnAttributes.SystemColumn, false)]
    [InlineData(0, false)]
    public void Attribute_codes(int attribute, bool expected) => Assert.Equal(expected, ColumnAttributes.IsAttributeColumn(attribute));

    [Fact]
    public void Query_and_union_name_spaces()
    {
        var session = FakeSession.Create();
        var column = new FakeColumn("a");
        var query = new QuerySpecificationNameSpace(session, Names.Hash(column), [column]);
        var union = new UnionNameSpace(session, Names.Hash(column), [column]);
        var single = new SingleColumnNameSpace(session, column);

        Assert.Equal(ColumnLookupStatus.Found, Look(query, None));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(query, Names.Qualified("t")));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(query, Names.Kind(2)));
        Assert.Equal(ColumnLookupStatus.Missing, Look(query, None, ColumnAttributes.Identity));
        Assert.Equal(ColumnLookupStatus.Missing, Look(query, None, name: "b"));
        Assert.Equal(ColumnLookupStatus.Found, Look(union, Names.Qualified("t")));
        Assert.Equal(ColumnLookupStatus.Missing, Look(union, None, ColumnAttributes.Identity));
        Assert.Equal(ColumnLookupStatus.Found, Look(single, Names.Qualified("t"), name: "zz"));
        Assert.Equal(ColumnLookupStatus.Missing, Look(single, None, ColumnAttributes.Identity));
        Assert.Equal((1, null), (single.ColumnCount(), single.NextColumn()));
        Assert.Equal(ColumnLookupStatus.Missing, Look(new EmptyNameSpace(session), None));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(new EmptyNameSpace(session), Names.Kind(1)));
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(1, 0x38, 4)]
    [InlineData(2, 0x38, 3)]
    public void Attribute_search_counts_matches(int matches, int type, int expected)
    {
        var session = FakeSession.Create();
        var columns = Enumerable.Range(0, 3)
            .Select(i => (ValueReference)new FakeColumn($"c{i}") { Identity = i < matches, Type = (byte)type })
            .ToArray();
        var space = new RecursiveNameSpace(session, Names.Hash(), columns);

        Assert.Equal((ColumnLookupStatus)expected, Look(space, Names.Qualified("t"), ColumnAttributes.Identity));
        Assert.Equal(ColumnLookupStatus.MissingFullTextKey, Look(space, None, ColumnAttributes.FullTextKey));
        Assert.Equal(ColumnLookupStatus.Missing, Look(space, None, ColumnAttributes.Special1000));
    }

    [Theory]
    [InlineData(0xf0, 2)]
    [InlineData(0xf1, 2)]
    [InlineData(0x38, 0)]
    public void Ambiguous_attribute_records_user_typed_matches(int type, int flags)
    {
        var session = FakeSession.Create();
        var space = new RecursiveNameSpace(
            session,
            Names.Hash(),
            [new FakeColumn("x") { Identity = true, Type = (byte)type }, new FakeColumn("y") { Identity = true }]);
        var result = new LookupResult { Flags = 3 };

        Look(space, None, ColumnAttributes.Identity, result);

        Assert.Equal(1 | flags, result.Flags);
    }

    [Theory]
    [InlineData(ColumnAttributes.FirstExtended, 2, 0, 5)]
    [InlineData(ColumnAttributes.SecondExtended, 4, 0, 6)]
    [InlineData(ColumnAttributes.ThirdExtended, 4, 0, 7)]
    [InlineData(ColumnAttributes.FourthExtended, 0, 1, 8)]
    public void Extended_attribute_search_is_gated_by_the_table(int attribute, int flags70, int flags220, int state)
    {
        var session = FakeSession.Create();
        var table = new TableBinding { Found = new FakeObject { DatabaseId = 9, Relation = null }, AttributeByte28 = (byte)flags70, ExtendedMetadataFlags = (byte)flags220 };
        var closed = new TableBinding { CatalogDatabaseId = 5 };
        FakeColumn Column(TableBinding t) => new("x") { Base = new FakeColumn("x") { OwnTable = t }, First = true, Third = true, Fourth = true };

        Assert.Equal(ColumnLookupStatus.Found, Look(new RecursiveNameSpace(session, Names.Hash(), [Column(table)]), None, attribute));
        Assert.Equal([(13923, state)], session.Sink.Errors.Select(e => (e.Number, e.State)).ToArray());
        Assert.Equal(ColumnLookupStatus.Missing, Look(new RecursiveNameSpace(session, Names.Hash(), [Column(closed)]), None, attribute));
        Assert.Equal(ColumnLookupStatus.Missing, Look(new RecursiveNameSpace(session, Names.Hash(), [new FakeColumn("x")]), None, attribute));
    }

    [Fact]
    public void A_view_reports_a_missing_listed_column()
    {
        var session = FakeSession.Create();
        var table = new TableBinding ();
        var view = new TestView(session, Names.Hash()) { Table = table, SourceTable = table };
        view.LoadedColumnCount = 1;

        Assert.Throws<InvalidOperationException>(() => Look(view, None, ColumnAttributes.Identity));
        Assert.Equal([(5370, 16), (5370, 25)], session.Sink.Errors.Select(e => (e.Number, e.Severity)).ToArray());
    }

    [Theory]
    [InlineData(4, 4, 3)]
    [InlineData(4, 1, 4)]
    [InlineData(1, 4, 4)]
    [InlineData(3, 1, 3)]
    [InlineData(1, 3, 3)]
    [InlineData(1, 1, 1)]
    [InlineData(0, 1, 1)]
    [InlineData(0, 0, 0)]
    public void Join_combines_both_sides(int left, int right, int expected)
    {
        var session = FakeSession.Create();
        var join = new JoinNameSpace(
            session,
            new ScriptedNameSpace(session, (ColumnLookupStatus)left, new FakeColumn("l")),
            new ScriptedNameSpace(session, (ColumnLookupStatus)right, new FakeColumn("r")),
            1);

        Assert.Equal((ColumnLookupStatus)expected, Look(join, None));
    }

    [Theory]
    [InlineData(0xf0, 0x38, 4, 4, 0, 0, 2)]
    [InlineData(0x38, 0xf1, 4, 4, 0, 0, 2)]
    [InlineData(0x38, 0x38, 4, 4, 0, 0, 0)]
    [InlineData(0x38, 0x38, 4, 3, 0, 2, 2)]
    [InlineData(0x38, 0x38, 3, 1, 2, 0, 2)]
    [InlineData(0x38, 0x38, 1, 3, 0, 0, 0)]
    public void Join_records_user_typed_ambiguity(int leftType, int rightType, int left, int right, int leftFlags, int rightFlags, int expected)
    {
        var session = FakeSession.Create();
        var join = new JoinNameSpace(
            session,
            new ScriptedNameSpace(session, (ColumnLookupStatus)left, new FakeColumn("l") { Type = (byte)leftType }, (byte)leftFlags),
            new ScriptedNameSpace(session, (ColumnLookupStatus)right, new FakeColumn("r") { Type = (byte)rightType }, (byte)rightFlags),
            1);
        var result = new LookupResult();

        Look(join, None, result: result);

        Assert.Equal(expected, result.Flags & 2);
    }

    [Theory]
    [InlineData(6, false, true)]
    [InlineData(7, true, false)]
    [InlineData(8, true, true)]
    [InlineData(5, false, false)]
    public void Join_marks_the_extended_side(int type, bool marksLeft, bool marksRight)
    {
        var session = FakeSession.Create();
        var leftColumn = new FakeColumn("l");
        var rightColumn = new FakeColumn("r");
        var found = new ScriptedNameSpace(session, ColumnLookupStatus.Found, leftColumn);
        var missing = new ScriptedNameSpace(session, ColumnLookupStatus.Missing);
        var other = new ScriptedNameSpace(session, ColumnLookupStatus.Found, rightColumn);
        var fromLeft = new LookupResult();
        var fromRight = new LookupResult();

        Look(new JoinNameSpace(session, found, missing, type), None, result: fromLeft);
        Look(new JoinNameSpace(session, missing, other, type), None, result: fromRight);

        Assert.Equal((marksLeft ? 1 : 0, marksRight ? 1 : 0), (leftColumn.Marked, rightColumn.Marked));
        Assert.Equal((marksLeft ? 1 : 0, marksRight ? 1 : 0), (fromLeft.Flags & 1, fromRight.Flags & 1));
    }

    [Theory]
    [InlineData(6, 0, 1)]
    [InlineData(7, 1, 0)]
    [InlineData(8, 1, 1)]
    public void Join_lists_left_then_right(int type, int leftMarks, int rightMarks)
    {
        var session = FakeSession.Create();
        var l = new FakeColumn("l");
        var r = new FakeColumn("r");
        var left = new ScriptedNameSpace(session, ColumnLookupStatus.Missing);
        var right = new ScriptedNameSpace(session, ColumnLookupStatus.Missing);
        left.Listed.Add(l);
        right.Listed.Add(r);
        var join = new JoinNameSpace(session, left, right, type);

        Assert.Equal(2, join.ColumnCount());
        join.StartColumns();

        Assert.Same(l, join.NextColumn());
        Assert.Same(r, join.NextColumn());
        Assert.Equal((leftMarks, rightMarks), (l.Marked, r.Marked));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 1)]
    [InlineData(4, 4)]
    public void Remapping_translates_found_columns(int inner, int expected)
    {
        var session = FakeSession.Create();
        var source = new FakeColumn("s");
        var target = new FakeColumn("t");
        var space = new RemappingNameSpace(session, new ScriptedNameSpace(session, (ColumnLookupStatus)inner, source), new Dictionary<ValueReference, ValueReference> { [source] = target });
        var result = new LookupResult();

        Assert.Equal((ColumnLookupStatus)expected, Look(space, None, result: result));
        if (inner == 4)
        {
            Assert.Same(target, result.Column);
        }
    }

    [Fact]
    public void Restricting_hides_listed_columns()
    {
        var session = FakeSession.Create();
        var hidden = new FakeColumn("h");
        var shown = new FakeColumn("s");
        var set = new HashSet<ValueReference> { hidden };
        var scripted = new ScriptedNameSpace(session, ColumnLookupStatus.Found, hidden);
        scripted.Listed.AddRange([hidden, shown]);
        var space = new RestrictingNameSpace(session, scripted, set);

        Assert.Equal(ColumnLookupStatus.Missing, Look(space, None));
        Assert.Equal(1, space.ColumnCount());
        space.StartColumns();
        Assert.Same(shown, space.NextColumn());
        Assert.Null(space.NextColumn());
        Assert.Equal(ColumnLookupStatus.Found, Look(new RestrictingNameSpace(session, new ScriptedNameSpace(session, ColumnLookupStatus.Found, shown), set), None));
        Assert.Throws<InvalidOperationException>(() => Look(new RestrictingNameSpace(session, new ScriptedNameSpace(session, ColumnLookupStatus.Ambiguous, shown), set), None));
    }

    [Fact]
    public void Projection_searches_own_names_then_the_inner_space()
    {
        var session = FakeSession.Create();
        var column = new FakeColumn("a");
        var listed = new FakeColumn("b");
        var inner = new ScriptedNameSpace(session, ColumnLookupStatus.OtherQualifier);
        inner.Listed.Add(column);
        var open = new ProjectionNameSpace(session, Names.Hash(column), [listed], inner, 0);
        var closed = new ProjectionNameSpace(session, Names.Hash(column), [listed], inner, 1);

        Assert.Equal(ColumnLookupStatus.Found, Look(open, None));
        Assert.Empty(inner.Calls);
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(open, None, name: "z"));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(open, Names.Qualified("t")));
        Assert.Equal(ColumnLookupStatus.Missing, Look(closed, None, name: "z"));
        Assert.Equal(ColumnLookupStatus.Missing, Look(closed, Names.Qualified("t")));
        Assert.Equal((2, 1), (open.ColumnCount(), closed.ColumnCount()));
        open.StartColumns();
        Assert.Same(listed, open.NextColumn());
        Assert.Same(column, open.NextColumn());
    }

    [Fact]
    public void Output_clause_routes_references()
    {
        var session = FakeSession.Create();
        var source = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a"));
        var miss = new ScriptedNameSpace(session, ColumnLookupStatus.Missing);
        var other = new ScriptedNameSpace(session, ColumnLookupStatus.OtherQualifier);
        var space = new OutputClauseNameSpace(session, [miss, other], source);

        Assert.Equal(ColumnLookupStatus.Missing, Look(space, None));
        Assert.Equal(ColumnLookupStatus.Found, Look(space, None, ColumnAttributes.OutputSourceColumn));
        Assert.Equal(0, source.Calls[0].Attribute);
        Assert.Equal(ColumnLookupStatus.Missing, Look(new OutputClauseNameSpace(session, [], null), None, ColumnAttributes.OutputSourceColumn));
        Assert.Equal(ColumnLookupStatus.Missing, Look(space, Names.Qualified("t")));
        var stops = new OutputClauseNameSpace(session, [source, miss], null);
        var before = miss.Calls.Count;
        Assert.Equal(ColumnLookupStatus.Found, Look(stops, Names.Qualified("t")));
        Assert.Equal(before, miss.Calls.Count);
    }

    [Fact]
    public void Output_clause_lists_children_in_order()
    {
        var session = FakeSession.Create();
        var first = new ScriptedNameSpace(session, ColumnLookupStatus.Missing);
        var second = new ScriptedNameSpace(session, ColumnLookupStatus.Missing);
        first.Listed.Add(new FakeColumn("a"));
        second.Listed.Add(new FakeColumn("b"));
        var space = new OutputClauseNameSpace(session, [first, second], null);

        space.StartColumns();

        Assert.Equal(2, space.ColumnCount());
        Assert.Equal("a", space.NextColumn()!.Name);
        Assert.Equal("b", space.NextColumn()!.Name);
        Assert.Null(space.NextColumn());
    }

    private static TestPseudo Pseudo(FakeSession session, ColumnNameSpace? baseSpace, byte any = 0, byte mode = 0, params ValueReference[] cached) =>
        new(session, Names.Hash(cached)) { Keyword = "inserted", BaseNameSpace = baseSpace, AnyQualifier = any, ModeFlags = mode };

    [Fact]
    public void Pseudo_table_requires_its_keyword()
    {
        var session = FakeSession.Create();
        var space = Pseudo(session, null);

        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(space, Names.Kind(2)));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(space, Names.Qualified("t")));
        Assert.Equal(ColumnLookupStatus.Missing, Look(space, Names.Qualified("INSERTED")));
        Assert.Equal(ColumnLookupStatus.Missing, Look(Pseudo(session, null, any: 1), Names.Qualified("t")));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(2, 1)]
    public void Pseudo_table_pulls_from_its_base_once(int mode, int applied)
    {
        var session = FakeSession.Create();
        var baseSpace = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a")) { StateFlags = 6 };
        var space = Pseudo(session, baseSpace, mode: (byte)mode);

        Assert.Equal(ColumnLookupStatus.Found, Look(space, Names.Qualified("inserted")));
        Assert.Equal(ColumnLookupStatus.Found, Look(space, Names.Qualified("inserted")));

        Assert.Single(baseSpace.Calls);
        Assert.Equal(6, baseSpace.StateFlags);
        Assert.Equal([applied, applied], ((FakeColumn)space.Added.Single()).Modes);
    }

    [Theory]
    [InlineData(true, false, false, false, false, 1)]
    [InlineData(false, false, false, false, false, 0)]
    [InlineData(true, true, false, false, false, 0)]
    [InlineData(true, false, true, false, false, 0)]
    [InlineData(true, false, false, true, false, 0)]
    [InlineData(true, false, false, false, true, 0)]
    public void Pseudo_table_read_notice(bool notice, bool waived, bool internalRun, bool setting, bool trace, int errors)
    {
        var session = FakeSession.Create(internalRun: internalRun, bySetting: setting, byTrace: trace);
        var space = Pseudo(session, null, any: 1, cached: new FakeColumn("a") { Notice = notice, Waived = waived });

        Look(space, None);

        Assert.Equal(errors, session.Sink.Errors.Count);
        Assert.All(session.Sink.Errors, e => Assert.Equal((13908, 16, 2), (e.Number, e.Severity, e.State)));
    }

    [Fact]
    public void Pseudo_table_attribute_references()
    {
        var session = FakeSession.Create();
        var system = new FakeColumn("a") { Notice = true };
        var space = new TestPseudo(session, Names.Hash())
        {
            AnyQualifier = 1,
            SystemColumns = Names.Hash(system),
            DeclaredColumnCount = 1,
        };
        space.ReferencedColumns.Add(new FakeColumn("i") { Identity = true });

        Assert.Equal(ColumnLookupStatus.Found, Look(space, None, ColumnAttributes.SystemColumn));
        Assert.Equal([2], system.Modes);
        Assert.Empty(session.Sink.Errors);
        Assert.Equal(ColumnLookupStatus.Found, Look(space, None, ColumnAttributes.Identity));
        Assert.Equal(ColumnLookupStatus.Missing, Look(space, None, ColumnAttributes.RowGuid));
        Assert.Equal(ColumnLookupStatus.Missing, Look(space, None, ColumnAttributes.Special1000));
    }
}
