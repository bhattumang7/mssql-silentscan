using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class RelationNameSpaceTests
{
    private static ColumnQualifier None => default;

    private static ColumnLookupStatus Look(ColumnNameSpace space, ColumnQualifier qualifier, int attribute = 0, LookupResult? result = null, string name = "a") =>
        space.LookupLocal(attribute, qualifier, name, result ?? new LookupResult());

    private static ColumnLookupStatus Special(RelationNameSpace space, int attribute, TableBinding table) =>
        space.LookupSpecialColumn(attribute, "a", new LookupResult(), table);

    private static FakeRelation Columns(params string[] names) => FakeRelation.WithColumns(names);

    private static TableBinding Table(FakeRelation? columns = null, byte flags70 = 0) =>
        new() { Found = new FakeObject { DatabaseId = 5, Relation = columns }, DatabaseId = 5, ObjectId = 10, ParsedName = Names.Table("t"), AttributeByte28 = flags70 };

    private static TestStored Stored(FakeSession session, TableBinding table, ColumnHash? hash = null) =>
        new(session, hash ?? Names.Hash()) { Table = table, SourceTable = table };

    [Fact]
    public void Name_matching()
    {
        var session = FakeSession.Create();
        var space = new AliasNameSpace(session, new EmptyNameSpace(session)) { Alias = Names.Table("x"), CorrelationFlags = 1 };
        var unnamed = new AliasNameSpace(session, new EmptyNameSpace(session));
        var two = Names.Qualified("x") with { Name = new ObjectNameParts(null, null, "dbo", "x", 2) };

        Assert.True(space.MatchesName(None));
        Assert.True(space.MatchesName(Names.Qualified("X")));
        Assert.False(space.MatchesName(Names.Qualified("y")));
        Assert.False(space.MatchesName(two));
        Assert.True(space.MatchesName(Names.Kind(1)));
        Assert.False(space.MatchesName(Names.Kind(2)));
        Assert.False(unnamed.MatchesName(Names.Kind(1)));
        Assert.False(unnamed.MatchesName(Names.Qualified("x")));
    }

    [Theory]
    [InlineData(null, "s", null, "s", true)]
    [InlineData(null, "s", "d", "s", false)]
    [InlineData("d", "s", null, "s", false)]
    [InlineData("d", "s", "e", "s", false)]
    public void Multi_part_names_compare_part_by_part(string? database, string schema, string? otherDatabase, string otherSchema, bool equal) =>
        Assert.Equal(
            equal,
            ObjectNameParts.AreEqual(
                new ObjectNameParts(null, database, schema, "t", 3),
                new ObjectNameParts(null, otherDatabase, otherSchema, "t", 3),
                StringComparer.OrdinalIgnoreCase));

    [Theory]
    [InlineData(5, 10, 0, 0, 0, false, true)]
    [InlineData(6, 10, 0, 0, 0, false, false)]
    [InlineData(5, 11, 0, 0, 0, false, false)]
    [InlineData(5, 10, 2, 2, 0, false, true)]
    [InlineData(5, 10, 2, 3, 0, false, false)]
    [InlineData(5, 10, 0, 3, 0, false, true)]
    [InlineData(5, 10, 2, 0, 0, false, true)]
    [InlineData(5, 10, 0, 0, 5, false, false)]
    [InlineData(5, 10, 0, 0, 0, true, false)]
    public void Object_identity_match(int database, int obj, int number, int tableNumber, int kind10, bool transient, bool expected)
    {
        var table = new TableBinding { DatabaseId = 5, ObjectId = 10, ObjectNumber = (uint)tableNumber, Kind = (uint)kind10, IsTransient = transient };

        Assert.Equal(expected, table.IsSameObject((ushort)database, (uint)obj, (ushort)number));
    }

    [Fact]
    public void Synonym_and_trigger_flags()
    {
        var target = new TableBinding { TypeCode = TableObjectKinds.Synonym, DatabaseId = 5, ObjectId = 10, ParsedName = Names.Table("s") };
        var outer = new TableBinding { Enclosing = target, ParsedName = Names.Table("t") };
        var plain = new TableBinding { Enclosing = new TableBinding (), ParsedName = Names.Table("t") };

        Assert.True(outer.IsSameObject(5, 10, 0));
        Assert.Equal("s", outer.GetExposedName()!.ObjectName);
        Assert.Equal("t", plain.GetExposedName()!.ObjectName);
        Assert.True(new TableBinding { IsTriggerCopy = true }.IsTriggerTable);
        Assert.False(new TableBinding { IsTriggerDeleted = true }.IsTriggerTable);
    }

    [Fact]
    public void Stored_table_prefix_rules()
    {
        var session = FakeSession.Create();
        var transient = new TableBinding { IsTransient = true, ParsedName = Names.Table("t") };
        var exposed = new TableBinding { ExposedName = Names.Table("t"), DatabaseId = 5, ObjectId = 10 };
        var byId = new ColumnQualifier(2, 0, null, 5, 10, 0, 0);

        Assert.True(Stored(session, transient).MatchesPrefix(None));
        Assert.False(Stored(session, transient).MatchesPrefix(Names.Qualified("z")));
        Assert.True(Stored(session, Table()).MatchesPrefix(byId));
        Assert.False(Stored(session, exposed).MatchesPrefix(byId));
        Assert.False(Stored(session, Table()).MatchesPrefix(Names.Kind(1)));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(Stored(session, Table()), Names.Qualified("z")));
    }

    [Fact]
    public void Table_column_is_loaded_then_served_from_the_hash()
    {
        var session = FakeSession.Create();
        var stored = Stored(session, Table(Columns("b", "a")));
        var first = new LookupResult();
        var second = new LookupResult();

        Assert.Equal(ColumnLookupStatus.Found, Look(stored, None, result: first));
        Assert.Equal(1, stored.LoadedColumnCount);
        Assert.Equal("built1", first.Column!.Name);
        Assert.Equal(ColumnLookupStatus.Found, Look(stored, None, result: second, name: "built1"));
        Assert.Same(first.Column, second.Column);
        Assert.Equal(1, stored.LoadedColumnCount);
        Assert.Equal(ColumnLookupStatus.Missing, Look(stored, None, name: "zz"));
        Assert.Equal(ColumnLookupStatus.Missing, Look(Stored(session, Table()), None));
    }

    [Theory]
    [InlineData(ColumnAttributes.RowVersion)]
    [InlineData(ColumnAttributes.Identity)]
    [InlineData(ColumnAttributes.RowGuid)]
    [InlineData(ColumnAttributes.FullTextKey)]
    public void Table_column_is_loaded_by_attribute(int attribute)
    {
        var session = FakeSession.Create();
        var columns = Columns("a");
        var none = Stored(session, Table(columns));
        var expectedMiss = attribute == ColumnAttributes.FullTextKey ? ColumnLookupStatus.MissingFullTextKey : ColumnLookupStatus.Missing;
        Assert.Equal(expectedMiss, Look(none, None, attribute));

        columns.RowVersionColumnId = 0;
        columns.RowGuidColumnId = 0;
        columns.FullTextKeyColumnId = 0;
        columns.IdentityColumn = new FakeCatalogColumn(0);
        var loaded = Stored(session, Table(columns));

        Assert.Equal(ColumnLookupStatus.Found, Look(loaded, None, attribute));
        Assert.Equal(1, loaded.LoadedColumnCount);
    }

    [Theory]
    [InlineData(ColumnAttributes.Special4)]
    [InlineData(ColumnAttributes.Special400)]
    [InlineData(ColumnAttributes.Special1000)]
    [InlineData(ColumnAttributes.Special10000)]
    [InlineData(ColumnAttributes.Special20000)]
    [InlineData(ColumnAttributes.Special200000)]
    [InlineData(ColumnAttributes.Special400000)]
    public void Special_columns(int attribute)
    {
        var session = FakeSession.Create();
        var c = new FakeColumn("s");
        var table = new TableBinding
        {
            Special4Column = c,
            Special400Column = c,
            Special1000Column = c,
            Special10000Column = c,
            Special20000Column = c,
            Special200000Column = c,
            Special400000Column = c,
        };
        var result = new LookupResult();

        Assert.Equal(ColumnLookupStatus.Found, Look(Stored(session, table), None, attribute, result));
        Assert.Same(c, result.Column);
        Assert.Equal(ColumnLookupStatus.Missing, Look(Stored(session, Table()), None, attribute));
    }

    [Fact]
    public void Special_column_fallback_and_unknown_code()
    {
        var session = FakeSession.Create();
        var table = new TableBinding { Special1000FallbackColumn = new FakeColumn("s") };

        Assert.Equal(ColumnLookupStatus.Found, Look(Stored(session, table), None, ColumnAttributes.Special1000));
        Assert.Equal(ColumnLookupStatus.Missing, Look(Stored(session, table), None, ColumnAttributes.OutputSourceColumn));
    }

    [Theory]
    [InlineData(true, null, 3, 3, 4)]
    [InlineData(true, null, 3, 4, 1)]
    [InlineData(true, "i", 3, 7, 4)]
    [InlineData(false, null, 3, 3, 1)]
    public void Columnstore_index_column(bool hasColumn, string? hintName, int hintId, int columnstore, int expected)
    {
        var session = FakeSession.Create();
        var table = new TableBinding
        {
            ColumnstoreIndexColumn = hasColumn ? new FakeColumn("s") : null,
        };
        table.Data().Hint = new IndexHint(hintName, hintId);
        table.Data().HintId = 7;
        table.Data().Columnstore = columnstore;

        Assert.Equal((ColumnLookupStatus)expected, Look(Stored(session, table), None, ColumnAttributes.ColumnstoreIndexColumn));
    }

    [Theory]
    [InlineData(ColumnAttributes.FirstExtended, 2, 1)]
    [InlineData(ColumnAttributes.SecondExtended, 4, 2)]
    [InlineData(ColumnAttributes.ThirdExtended, 4, 3)]
    [InlineData(ColumnAttributes.FourthExtended, 4, 4)]
    public void Extended_special_columns(int attribute, int bit, int state)
    {
        var session = FakeSession.Create();
        var gated = new TableBinding { AttributeByte28 = (byte)bit, CatalogDatabaseId = 9 };
        var alternate = new TableBinding { ExtendedMetadataFlags = 1, CatalogDatabaseId = 5 };

        Assert.Equal(ColumnLookupStatus.Found, Special(Stored(session, gated), attribute, gated));
        Assert.Equal(ColumnLookupStatus.Found, Special(Stored(session, alternate), attribute, alternate));
        Assert.Equal([(13923, state)], session.Sink.Errors.Select(e => (e.Number, e.State)).ToArray());
        var otherBit = new TableBinding { AttributeByte28 = (byte)(bit == 2 ? 4 : 2), CatalogDatabaseId = 5 };
        Assert.Equal(ColumnLookupStatus.Missing, Special(Stored(session, otherBit), attribute, otherBit));
        Assert.Equal(ColumnLookupStatus.Missing, Special(Stored(session, gated), attribute, Table()));
    }

    [Fact]
    public void System_columns_on_stored_tables()
    {
        var session = FakeSession.Create();
        var table = Table();
        var stored = new TestStored(session, Names.Hash()) { Table = table, SourceTable = table, SystemColumns = Names.Hash(new FakeColumn("a")) };

        Assert.Equal(ColumnLookupStatus.Found, Look(stored, None, ColumnAttributes.SystemColumn));
        Assert.Equal(ColumnLookupStatus.Missing, Look(stored, None, ColumnAttributes.SystemColumn, name: "b"));
        Assert.Equal(ColumnLookupStatus.Missing, Look(Stored(session, table), None, ColumnAttributes.SystemColumn));
    }

    [Theory]
    [InlineData(0, true, 1)]
    [InlineData(4, true, 0)]
    [InlineData(0, false, 0)]
    public void Stored_table_read_notice(int flags, bool notice, int errors)
    {
        var session = FakeSession.Create();
        var table = Table();
        var stored = Stored(session, table, Names.Hash(new FakeColumn("a") { Notice = notice }));

        Look(stored, Names.Kind(0) with { Flags = (uint)flags });

        Assert.Equal(errors, session.Sink.Errors.Count);
        Assert.All(session.Sink.Errors, e => Assert.Equal((13908, 1), (e.Number, e.State)));
    }

    [Theory]
    [InlineData(true, true, 5, false, 2)]
    [InlineData(false, true, 5, false, 0)]
    [InlineData(true, false, 5, false, 0)]
    [InlineData(true, true, 6, false, 0)]
    [InlineData(true, true, 6, true, 1)]
    public void Collation_check_after_a_hit(bool tracks, bool pending, int database, bool alias, int checks)
    {
        var session = FakeSession.Create(tracks: tracks, pending: pending);
        var table = new TableBinding { DatabaseId = (uint)database, ParsedName = Names.Table("t") };
        var stored = new TestStored(session, Names.Hash(new FakeColumn("a"))) { Table = table, SourceTable = table, Alias = alias ? Names.Table("x") : null };

        Look(stored, None);

        Assert.Equal(checks, session.CollationChecks);
    }

    [Theory]
    [InlineData(0x2055, false, 0, 0, 5, 2)]
    [InlineData(0x2056, false, 3, 0, 5, 1)]
    [InlineData(0x4649, false, 4, 0, 5, 1)]
    [InlineData(0x2055, true, 3, 0, 5, 1)]
    [InlineData(0x2056, false, 5, 0, 5, 2)]
    [InlineData(0x2056, false, 2, 0, 5, 2)]
    [InlineData(0x2055, false, 0, 0, 6, 1)]
    [InlineData(0x2055, false, 0, 3, 6, 2)]
    public void Collation_check_after_a_load(int type, bool function, int kind40, int kind10, int database, int checks)
    {
        var session = FakeSession.Create(tracks: true, pending: true);
        var table = new TableBinding
        {
            Found = new FakeObject { DatabaseId = 5, Relation = Columns("a") },
            DatabaseId = (uint)database,
            TypeCode = function ? TableObjectKinds.MultiStatementFunction : (ushort)type,
            ViewSubKind = (uint)kind40,
            Kind = (uint)kind10,
        };
        var stored = new TestStored(session, Names.Hash()) { Table = table, SourceTable = table, Alias = Names.Table("x") };

        Look(stored, None);

        Assert.Equal(checks, session.CollationChecks);
    }

    [Theory]
    [InlineData(false, 0, 0, 0, false, 0, 0, 0, true)]
    [InlineData(true, 0, 0, 0, false, 0, 0, 0, true)]
    [InlineData(true, 0x10, 0, 0xfd, false, 0, 0, 0, false)]
    [InlineData(true, 0, 0x20, 0xfd, false, 0, 0, 0, true)]
    [InlineData(true, 0, 0, 0xfd, false, 0, 0, 0, false)]
    [InlineData(true, 0, 0, 0xfd, false, 0x40, 0, 0, false)]
    [InlineData(true, 0x10, 0, 0xfd, false, 0x40, 0, 0, true)]
    [InlineData(true, 0, 0, 0, false, 0, 4, 0, false)]
    [InlineData(true, 0, 0, 0, false, 0, 4, 2, true)]
    [InlineData(true, 0, 0, 0, false, 0, 4, 4, true)]
    [InlineData(true, 0x10, 0, 0, true, 0, 4, 0, true)]
    [InlineData(true, 0, 0, 0, true, 0, 4, 0, false)]
    public void Computed_column_load_gate(bool computed, int flags53, int flags55, int kind, bool persistedSetting, int flags21B, int kind10, int flags70, bool loaded)
    {
        var table = new TableBinding { LoadsContextComputedColumns = (flags21B & 0x40) != 0, Kind = (uint)kind10, AttributeByte28 = (byte)flags70 };
        var context = new ColumnLoadContext(kind, 0, persistedSetting);
        var descriptor = new FakeCatalogColumn(1, computed, (byte)flags53, (byte)flags55, 0xc1);

        Assert.Equal(loaded, table.LoadColumn(FakeSession.Create(context: context), descriptor) is not null);
    }

    [Fact]
    public void Temporary_context_bit_and_cache()
    {
        var table = new TableBinding { Kind = 4 };
        var descriptor = new FakeCatalogColumn(1, true);

        Assert.NotNull(table.LoadColumn(FakeSession.Create(context: new ColumnLoadContext(0xfd, 0x10, false)), descriptor));
        Assert.Null(table.LoadColumn(FakeSession.Create(context: new ColumnLoadContext(0xfc, 0x10, false)), descriptor));
        var cached = new FakeColumn("c");
        table.Data().Cached[1] = cached;
        Assert.Same(cached, table.LoadColumn(FakeSession.Create(context: new ColumnLoadContext(0, 0, false)), descriptor));
    }

    [Fact]
    public void Base_table_lists_ordinals_skipping_one_and_missing_columns()
    {
        var session = FakeSession.Create();
        var table = Table();
        table.Data().Bases[1] = new FakeColumn("one");
        table.Data().Bases[2] = new FakeColumn("two");
        var stored = new TestStored(session, Names.Hash()) { Table = table, SourceTable = table, SkipsOrdinal = true, SkippedOrdinal = 1 };
        stored.Ordinals.AddRange([0, 1, 2]);
        stored.LoadedColumnCount = 3;

        Assert.Equal(3, stored.ColumnCount());
        stored.StartColumns();

        Assert.Equal("two", stored.NextColumn()!.Name);
        Assert.Null(stored.NextColumn());
        Assert.Equal(1, stored.Loads);
    }

    [Theory]
    [InlineData(false, false, 0, "plain", 3)]
    [InlineData(true, false, 0, "element", 3)]
    [InlineData(false, true, 8, "element", 2)]
    public void Computed_table_substitutes_elements(bool one, bool two, int flags21E, string expected, int count)
    {
        var session = FakeSession.Create();
        var table = new TableBinding { ElementStateFlags = (byte)flags21E };
        table.Data().Referenced[0] = new FakeColumn("plain") { SubstituteOne = one, SubstituteTwo = two };
        var space = new TestComputed(session, Names.Hash(), new FakeColumn("element")) { Table = table, SourceTable = table };
        space.Ordinals.Add(0);
        space.LoadedColumnCount = 2;

        Assert.Equal(count, space.ColumnCount());
        space.StartColumns();

        Assert.Equal(expected, space.NextColumn()!.Name);
        Assert.Throws<InvalidOperationException>(() => space.NextColumn());
    }

    [Theory]
    [InlineData(true, 8, "own")]
    [InlineData(true, 0, "inner")]
    [InlineData(false, 8, "inner")]
    public void Trigger_table_listing_and_reload(bool own, int flags21E, string expected)
    {
        var session = FakeSession.Create();
        var inner = new ScriptedNameSpace(session, ColumnLookupStatus.Missing);
        inner.Listed.Add(new FakeColumn("inner"));
        var table = new TableBinding { ElementStateFlags = (byte)flags21E };
        table.Data().Referenced[0] = new FakeColumn("own") { DeltaOwn = own };
        var space = new TestDelta(session, Names.Hash(), inner) { Table = table, SourceTable = table, Total = 1 };
        space.Ordinals.Add(0);

        Assert.Equal(1, space.ColumnCount());
        Assert.Equal(1, space.ColumnCount());
        Assert.Equal(1, space.Reloads);
        space.StartColumns();

        Assert.Equal(1, inner.Starts);
        Assert.Equal(expected, space.NextColumn()!.Name);
    }

    [Fact]
    public void Trigger_and_expression_tables()
    {
        var session = FakeSession.Create();
        var table = Table(Columns("a"));
        var delta = new TestDelta(session, Names.Hash(), new EmptyNameSpace(session)) { Table = table, SourceTable = table };
        var expression = new TestExpressionTable(session, Names.Hash()) { Table = table, SourceTable = table };

        Assert.Equal(ColumnLookupStatus.Missing, Look(delta, None, ColumnAttributes.SystemColumn));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(delta, Names.Qualified("z")));
        Assert.Equal(ColumnLookupStatus.Found, Look(delta, None));
        Assert.Equal(1, delta.CachedCount);
        Assert.Equal(ColumnLookupStatus.Missing, Look(expression, None, ColumnAttributes.SystemColumn));
        Assert.Equal(ColumnLookupStatus.Missing, Look(expression, None, ColumnAttributes.Special4));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(expression, Names.Qualified("z")));
        Assert.Equal(ColumnLookupStatus.Found, Look(expression, None));
        Assert.Equal(1, expression.LoadedColumnCount);
    }

    [Theory]
    [InlineData(0, ColumnLookupStatus.Found)]
    [InlineData(1, ColumnLookupStatus.Missing)]
    public void Derived_table(int own, ColumnLookupStatus expected)
    {
        var session = FakeSession.Create();
        var child = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a"));
        var space = new TestDerived(session, child) { Alias = Names.Table("x"), OwnColumnsFlag = (byte)own, Columns = Names.Hash() };

        Assert.Equal(expected, Look(space, Names.Qualified("x")));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(space, Names.Qualified("y")));
        if (own == 0)
        {
            Assert.Null(child.Calls[0].Qualifier.Name);
        }
        else
        {
            Assert.Empty(child.Calls);
            Assert.Equal(ColumnLookupStatus.Missing, Look(space, None, ColumnAttributes.SystemColumn));
        }
    }

    [Theory]
    [InlineData("x", true, false, 3)]
    [InlineData("x", false, false, 4)]
    [InlineData("x", true, true, 4)]
    [InlineData("x", false, true, 1)]
    [InlineData("y", false, false, 4)]
    public void Table_function_with_inner_space(string prefix, bool ownHit, bool innerMiss, int expected)
    {
        var session = FakeSession.Create();
        var inner = new ScriptedNameSpace(session, innerMiss ? ColumnLookupStatus.Missing : ColumnLookupStatus.Found, new FakeColumn("a"));
        var hash = ownHit ? Names.Hash(new FakeColumn("a")) : Names.Hash();
        var space = new TableFunctionNameSpace(session, hash, [], inner) { Alias = Names.Table("x") };

        Assert.Equal((ColumnLookupStatus)expected, Look(space, Names.Qualified(prefix)));
    }

    [Fact]
    public void Table_function_without_inner_space()
    {
        var session = FakeSession.Create();
        var space = new TableFunctionNameSpace(session, Names.Hash(new FakeColumn("a")), [], null) { Alias = Names.Table("x") };

        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(space, Names.Qualified("y")));
        Assert.Equal(ColumnLookupStatus.Found, Look(space, None));
        Assert.Equal(ColumnLookupStatus.Missing, Look(space, None, ColumnAttributes.SystemColumn));
        Assert.Equal(ColumnLookupStatus.Missing, Look(space, None, ColumnAttributes.Identity));
    }

    [Fact]
    public void Pivot_alias_and_empty_tables()
    {
        var session = FakeSession.Create();
        var pivot = new PivotNameSpace(session, Names.Hash(new FakeColumn("a")), []) { Alias = Names.Table("x") };
        var target = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a"));
        var alias = new AliasNameSpace(session, target) { Alias = Names.Table("x") };
        var empty = new TestEmptyTable(session);

        Assert.Equal(ColumnLookupStatus.Found, Look(pivot, Names.Qualified("x")));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(pivot, Names.Qualified("y")));
        Assert.Equal(ColumnLookupStatus.Missing, Look(pivot, None, ColumnAttributes.SystemColumn));
        Assert.Equal(ColumnLookupStatus.Found, Look(alias, Names.Qualified("x")));
        Assert.Null(target.Calls[0].Qualifier.Name);
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(alias, Names.Qualified("y")));
        Assert.Equal(ColumnLookupStatus.Missing, Look(empty, None));
        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(empty, Names.Qualified("y")));
        Assert.Equal(-1, empty.ColumnCount());
    }

    [Fact]
    public void Copy_pulls_a_column_from_its_source_once()
    {
        var session = FakeSession.Create();
        var target = Table(Columns("a"));
        var source = new ScriptedNameSpace(session, ColumnLookupStatus.Found, new FakeColumn("a") { Id = 0 });
        var copy = new TestCopy(session, Names.Hash(), source, target) { Alias = Names.Table("x") };
        var result = new LookupResult();

        Assert.Equal(ColumnLookupStatus.OtherQualifier, Look(copy, Names.Qualified("y")));
        Assert.Equal(ColumnLookupStatus.Found, Look(copy, Names.Qualified("x"), result: result));
        Assert.Equal(1, copy.Count);
        copy.StartColumns();
        Assert.Same(result.Column, copy.NextColumn());
        Assert.Equal(ColumnLookupStatus.Found, Look(copy, None, name: "built0"));
        Assert.Single(source.Calls);
        var miss = new TestCopy(session, Names.Hash(), new ScriptedNameSpace(session, ColumnLookupStatus.Missing), target);
        Assert.Equal(ColumnLookupStatus.Missing, Look(miss, None));
    }

    [Theory]
    [InlineData(1, ColumnLookupStatus.Found)]
    [InlineData(0, ColumnLookupStatus.Missing)]
    public void Copy_attribute_references(int flags, ColumnLookupStatus system)
    {
        var session = FakeSession.Create();
        var table = Table();
        var special = new FakeColumn("p");
        var copy = new TestCopy(session, Names.Hash(), new EmptyNameSpace(session), table)
        {
            Table = table,
            CopyFlags = (byte)flags,
            SystemColumns = Names.Hash(new FakeColumn("a")),
            Special1000Column = special,
        };
        var result = new LookupResult();

        Assert.Equal(system, Look(copy, None, ColumnAttributes.SystemColumn));
        Assert.Equal(ColumnLookupStatus.Found, Look(copy, None, ColumnAttributes.Special1000, result));
        Assert.Same(special, result.Column);
        Assert.Equal(ColumnLookupStatus.Missing, Look(copy, None, ColumnAttributes.Special4));
        Assert.Equal(ColumnLookupStatus.Missing, Look(copy, None, ColumnAttributes.Identity));
        Assert.Equal(ColumnLookupStatus.Missing, Look(new TestCopy(session, Names.Hash(), new EmptyNameSpace(session), table), None, ColumnAttributes.Special1000));
    }

    [Fact]
    public void Hash_keeps_the_first_of_equal_names()
    {
        var first = new FakeColumn("a");
        var second = new FakeColumn("A");
        var hash = Names.Hash(first, first);

        Assert.Null(hash.Duplicate);
        hash.Add(second);
        hash.Add(new FakeColumn(""));

        Assert.Same(second, hash.Duplicate);
        Assert.Equal(1, hash.Count);
        Assert.Equal(ColumnLookupStatus.Missing, hash.LookupColumn("a", new LookupResult(), true));
        hash.Alternate = Names.Hash(second);
        Assert.Equal(ColumnLookupStatus.Found, hash.LookupColumn("a", new LookupResult(), true));
    }
}
