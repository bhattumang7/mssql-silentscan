using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class VariableDeclarationBinderTests
{
    private sealed class Binder : VariableDeclarationBinder
    {
        public bool Native { get; init; }

        public bool Inline { get; init; }

        public bool Stored { get; init; }

        public bool Creating { get; init; }

        public bool Errored { get; init; }

        public bool NoAlias { get; init; }

        public int ModuleDb { get; init; } = 5;

        public int ContextDb { get; init; }

        public bool Temporary { get; init; }

        public bool Tracks { get; init; }

        public bool Tracked { get; init; }

        public bool CanUse { get; init; } = true;

        public bool NameFound { get; init; } = true;

        public bool Resolves { get; init; } = true;

        public bool NoteName { get; init; }

        public bool Collection { get; init; }

        public int CodePage { get; init; } = 1252;

        public int ClassOfDefault { get; init; } = 0x62;

        public BoundDefault Bound { get; init; } = new(0x62, new TypeInfo(TdsTypeCode.SqlInt, 0, 4, 0, 0, 0));

        public bool TableCreated { get; init; } = true;

        public List<VariableUse> Uses { get; } = [];

        public List<int> Errors { get; } = [];

        public List<int> Unsupported { get; } = [];

        public List<string> Events { get; } = [];

        protected override bool IsNativeModule => Native;

        protected override bool IsInlineFunction => Inline;

        protected override bool IsStoredModule => Stored;

        protected override bool IsBeingCreated => Creating;

        protected override bool HadError => Errored;

        protected override bool ForbidsAliasTypes => NoAlias;

        protected override int ModuleDatabaseId => ModuleDb;

        protected override int ContextDatabaseId => ContextDb;

        protected override bool ModuleNameIsTemporary => Temporary;

        protected override int CurrentDatabaseId => 5;

        protected override bool TracksTypeSchema => Tracks;

        protected override bool HasTrackedParameters => Tracked;

        protected override bool TryUseDatabase(int databaseId)
        {
            Events.Add($"use {databaseId}");
            return CanUse;
        }

        protected override void RecordTrackingDatabase(int databaseId) => Events.Add("record");

        protected override bool TryGetNamedType(DeclaredVariable variable, int databaseId, out TypeInfo type, out bool noteTypeName)
        {
            type = variable.Type;
            noteTypeName = NoteName;
            return NameFound;
        }

        protected override bool TryResolveType(DeclaredVariable variable, int databaseId, int index, ref TypeInfo type, ref bool noteTypeName) => Resolves;

        protected override TypeInfo FilterForEdition(TypeInfo type) => type;

        protected override void CheckNativeType(TypeInfo type) => Events.Add("native");

        protected override bool HasXmlSchemaCollection(TypeInfo type) => Collection;

        protected override int CodePageOfCollation(int collationWord) => CodePage;

        protected override int DefaultClassNo(DeclaredVariable variable) => ClassOfDefault;

        protected override BoundDefault BindDefault(DeclaredVariable variable)
        {
            Events.Add("default");
            return Bound;
        }

        protected override bool NeedsSchemaTracking(DeclaredVariable variable) => true;

        protected override void TrackSchema(DeclaredVariable variable) => Events.Add($"track {variable.Name}");

        protected override void CheckTrackedParameters() => Events.Add("check");

        protected override void NotifyExecution(DeclaredVariable variable) => Events.Add("notify");

        protected override bool TryCreateTableVariable(DeclaredVariable variable) => TableCreated;

        protected override IReadOnlyList<VariableUse> VariableUses => Uses;

        protected override void Raise(int errorNumber) => Errors.Add(errorNumber);

        protected override void RaiseUnsupportedNative(int feature) => Unsupported.Add(feature);
    }

    private static DeclaredVariable Variable(byte xvt = TdsTypeCode.SqlInt, DeclarationTraits traits = DeclarationTraits.None, uint typeId = 0, byte flags = 0, string name = "@a") =>
        new()
        {
            Name = name,
            Traits = traits,
            Type = new TypeInfo(xvt, flags, 4, 0, 0, 0) { Dword4 = typeId == 0 ? xvt : typeId },
        };

    private static readonly Dictionary<string, ParameterEncryption> NoEntries = [];

    [Theory]
    [InlineData(false, 0x40, 0x20)]
    [InlineData(true, 0, 0)]
    public void ADeclarationIsFlaggedOnlyWithoutAMap(bool mapped, int flags, int marker)
    {
        var variable = Variable();
        Assert.True(new Binder().Declare(variable, 5, 1, mapped ? NoEntries : null));
        Assert.Equal(flags, variable.Type.Flags);
        Assert.Equal(marker, variable.Type.EncryptionByte1A);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACursorVariableGetsTheCursorType(bool native)
    {
        var binder = new Binder { Native = native };
        var variable = Variable(traits: DeclarationTraits.CursorForm);
        Assert.True(binder.Declare(variable, 5, 1, null));
        Assert.Equal(0xfa, variable.Type.Xvt);
        Assert.Equal(native ? [0x13] : [], binder.Unsupported);
    }

    [Fact]
    public void ATableDeclarationGetsTheFixedType()
    {
        var variable = new DeclaredVariable { Name = "@t", DeclaresTable = true };
        Assert.True(new Binder().Declare(variable, 5, 1, null));
        Assert.Equal(1, variable.Type.Xvt);
        Assert.Equal(0, variable.Type.Flags);
    }

    [Fact]
    public void AnUnknownTypeNameFails()
    {
        var binder = new Binder { NameFound = false };
        Assert.False(binder.Declare(Variable(), 5, 1, null));
        Assert.Equal([2715, 2724], binder.Errors);
    }

    [Fact]
    public void AResolutionFailureFailsSilently()
    {
        var binder = new Binder { Resolves = false };
        Assert.False(binder.Declare(Variable(), 5, 1, null));
        Assert.Empty(binder.Errors);
    }

    [Theory]
    [InlineData(true, TdsTypeCode.VarChar, 0xfde9, true)]
    [InlineData(true, TdsTypeCode.SqlChar, 0xfde9, true)]
    [InlineData(true, TdsTypeCode.Text, 0xfde9, true)]
    [InlineData(true, TdsTypeCode.NVarChar, 0xfde9, false)]
    [InlineData(true, TdsTypeCode.VarChar, 1252, false)]
    [InlineData(false, TdsTypeCode.VarChar, 0xfde9, false)]
    public void NativeModulesRejectUtf8(bool native, byte xvt, int codePage, bool rejected)
    {
        var binder = new Binder { Native = native, CodePage = codePage };
        binder.Declare(Variable(xvt), 5, 1, null);
        Assert.Equal(rejected, binder.Unsupported.Contains(0x91));
        Assert.Equal(native, binder.Events.Contains("native"));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, false)]
    public void NotNullIsOnlyForNativeModules(bool notNull, bool native, bool inline, bool raised)
    {
        var binder = new Binder { Native = native, Inline = inline };
        binder.Declare(new DeclaredVariable { Name = "@a", DeclaredNotNull = notNull, Type = Variable().Type }, 5, 1, null);
        Assert.Equal(raised, binder.Errors.Contains(11555));
    }

    [Theory]
    [InlineData(DeclarationTraits.Parameter, TdsTypeCode.Table, DeclaredTypeMarks.None, new[] { 352 })]
    [InlineData(DeclarationTraits.Parameter | DeclarationTraits.ReadOnly, TdsTypeCode.Table, DeclaredTypeMarks.None, new int[0])]
    [InlineData(DeclarationTraits.Parameter, TdsTypeCode.Table, DeclaredTypeMarks.DisallowsTableParameter, new[] { 352, 347 })]
    [InlineData(DeclarationTraits.Parameter | DeclarationTraits.ReadOnly, TdsTypeCode.SqlInt, DeclaredTypeMarks.None, new[] { 346 })]
    [InlineData(DeclarationTraits.ReadOnly, TdsTypeCode.SqlInt, DeclaredTypeMarks.None, new int[0])]
    [InlineData(DeclarationTraits.Parameter, TdsTypeCode.SqlInt, DeclaredTypeMarks.DisallowsTableParameter, new int[0])]
    public void TableParametersMustBeReadOnly(DeclarationTraits traits, byte xvt, DeclaredTypeMarks marks, int[] expected)
    {
        var binder = new Binder();
        var variable = Variable(xvt, traits);
        variable.Marks = marks;
        binder.Declare(variable, 5, 1, null);
        Assert.Equal(expected, binder.Errors);
        Assert.Equal(traits.HasFlag(DeclarationTraits.Parameter) && xvt == TdsTypeCode.Table ? 0x10 : 0, binder.ModuleFlags);
    }

    [Theory]
    [InlineData(0x8, 0x8, false, true)]
    [InlineData(0, 0x8, false, false)]
    [InlineData(0x8, 0, false, false)]
    [InlineData(0x8, 0x8, true, false)]
    public void MemoryOptimizedTableTypesAreRejected(byte typeFlags, int moduleFlags, bool native, bool raised)
    {
        var binder = new Binder { Native = native, ModuleFlags = moduleFlags };
        binder.Declare(Variable(TdsTypeCode.Table, flags: typeFlags), 5, 1, null);
        Assert.Equal(raised, binder.Errors.Contains(41324));
    }

    [Theory]
    [InlineData(true, 0x101, TdsTypeCode.VarChar, false, 7, false)]
    [InlineData(true, 0x101, TdsTypeCode.VarChar, false, 5, true)]
    [InlineData(true, 0x101, TdsTypeCode.VarChar, false, 2, true)]
    [InlineData(true, 0x100, TdsTypeCode.VarChar, false, 7, true)]
    [InlineData(true, 0xf1, TdsTypeCode.Xml, true, 7, false)]
    [InlineData(true, 0xf1, TdsTypeCode.Xml, false, 7, true)]
    [InlineData(false, 0x101, TdsTypeCode.VarChar, false, 7, true)]
    public void ModulesCannotUseTypesOfAnotherDatabase(bool stored, uint typeId, byte xvt, bool collection, int moduleDb, bool accepted)
    {
        var binder = new Binder { Stored = stored, Collection = collection, ModuleDb = moduleDb };
        Assert.Equal(accepted, binder.Declare(Variable(xvt, typeId: typeId), 5, 1, null));
        Assert.Equal(accepted ? [] : [2715, 2724], binder.Errors);
    }

    [Theory]
    [InlineData(TdsTypeCode.VarChar, 0x101, true, true)]
    [InlineData(TdsTypeCode.VarChar, 0x100, true, false)]
    [InlineData(TdsTypeCode.VarChar, 0x101, false, false)]
    [InlineData(TdsTypeCode.Table, 0x101, true, false)]
    [InlineData(TdsTypeCode.UserDefined, 0x101, true, false)]
    public void AliasTypesCanBeForbidden(byte xvt, uint typeId, bool forbids, bool raised)
    {
        var binder = new Binder { NoAlias = forbids };
        binder.Declare(Variable(xvt, typeId: typeId), 5, 1, null);
        Assert.Equal(raised, binder.Errors.Contains(2792));
    }

    [Theory]
    [InlineData(TdsTypeCode.Text, 0, false)]
    [InlineData(TdsTypeCode.NText, 0, false)]
    [InlineData(TdsTypeCode.Image, 0, false)]
    [InlineData(TdsTypeCode.Timestamp, 0, false)]
    [InlineData(TdsTypeCode.Text, 1, true)]
    [InlineData(TdsTypeCode.SqlInt, 0, true)]
    public void LargeObjectsAndTimestampCannotBeReturned(byte xvt, int index, bool accepted)
    {
        var binder = new Binder();
        Assert.Equal(accepted, binder.Declare(Variable(xvt), 5, index, null));
        Assert.Equal(accepted ? [] : [2733], binder.Errors);
    }

    [Theory]
    [InlineData(true, DeclaredTypeMarks.TypeNameNoted)]
    [InlineData(false, DeclaredTypeMarks.None)]
    public void ANotedTypeNameIsMarked(bool note, DeclaredTypeMarks expected)
    {
        var variable = Variable();
        new Binder { NoteName = note }.Declare(variable, 5, 1, null);
        Assert.Equal(expected, variable.Marks);
    }

    private static ParameterEncryption Entry(EncryptionMetadata descriptor) => new("@a", 1, descriptor, true, false);

    [Fact]
    public void AnEncryptedMapEntryReplacesTheType()
    {
        var variable = Variable();
        var descriptor = new EncryptionMetadata(9, 3, 4, 1, 2, 1, EncryptionMetadata.RichBit, 1);
        VariableDeclarationBinder.AdjustForEncryption(variable, new Dictionary<string, ParameterEncryption> { ["@a"] = Entry(descriptor) });
        Assert.Equal(TdsTypeCode.VarBinary, variable.Type.Xvt);
        Assert.Equal(0x92, variable.Type.EncryptionByte1A);
        Assert.Equal((ushort)3, variable.Type.Word2);
        Assert.Equal((ushort)4, variable.Type.EncryptionWord18);
        Assert.Equal(9ul, variable.Type.Qword8);
    }

    [Fact]
    public void TheTypeStaysWithoutAMapAnEntryEncryptionOrSupport()
    {
        var encrypted = new EncryptionMetadata(9, 3, 4, 1, 2, 1, 0, 1);
        var variable = Variable();
        var before = variable.Type;
        VariableDeclarationBinder.AdjustForEncryption(variable, null);
        VariableDeclarationBinder.AdjustForEncryption(variable, NoEntries);
        VariableDeclarationBinder.AdjustForEncryption(variable, new Dictionary<string, ParameterEncryption> { ["@a"] = Entry(EncryptionMetadata.Randomized) });
        VariableDeclarationBinder.AdjustForEncryption(variable, new Dictionary<string, ParameterEncryption> { ["@a"] = Entry(EncryptionMetadata.Plaintext with { Flags = 0 }) });
        Assert.Equal(before, variable.Type);
        var xml = Variable(TdsTypeCode.Xml);
        VariableDeclarationBinder.AdjustForEncryption(xml, new Dictionary<string, ParameterEncryption> { ["@a"] = Entry(encrypted) });
        Assert.Equal(TdsTypeCode.Xml, xml.Type.Xvt);
    }

    [Fact]
    public void ParametersAndVariablesGetScopesAndSkipImplicitOnes()
    {
        var binder = new Binder();
        var implicitParameter = Variable(traits: DeclarationTraits.ImplicitParameter);
        var parameter = Variable();
        var implicitVariable = Variable(traits: DeclarationTraits.ImplicitVariable);
        var variable = Variable(traits: DeclarationTraits.NotifiesExecution);
        binder.ProcessVariables([implicitParameter, parameter], [implicitVariable, variable], null, false);
        Assert.Equal(DeclarationScope.Parameter, implicitParameter.Scope);
        Assert.Equal(0, implicitParameter.Type.Flags);
        Assert.Equal(1, parameter.Position);
        Assert.Equal(0x40, parameter.Type.Flags);
        Assert.Equal(DeclarationScope.Unassigned, implicitVariable.Scope);
        Assert.Equal(DeclarationScope.Variable, variable.Scope);
        Assert.Equal(["notify"], binder.Events);
        Assert.Empty(binder.Errors);
    }

    [Theory]
    [InlineData(false, 3, false, new[] { "use 3" })]
    [InlineData(true, 3, false, new string[0])]
    [InlineData(false, 0, false, new string[0])]
    [InlineData(true, 0, true, new[] { "use 2" })]
    public void TheDatabaseIsSwitchedFirst(bool stored, int context, bool temporary, string[] events)
    {
        var binder = new Binder { Stored = stored, ContextDb = context, Temporary = temporary };
        binder.ProcessVariables([], [], null, false);
        Assert.Equal(events, binder.Events);
        Assert.Empty(binder.Errors);
    }

    [Fact]
    public void AFailedDatabaseSwitchRaises()
    {
        var binder = new Binder { ContextDb = 3, Temporary = true, CanUse = false };
        binder.ProcessVariables([], [], null, false);
        Assert.Equal([200, 200], binder.Errors);
    }

    [Theory]
    [InlineData(false, false, new int[0])]
    [InlineData(true, false, new[] { 200 })]
    [InlineData(false, true, new[] { 137, 200 })]
    public void AnEarlierErrorOrFailingUsesStopCompilation(bool errored, bool badUse, int[] expected)
    {
        var binder = new Binder { Errored = errored };
        if (badUse)
        {
            binder.Uses.Add(new VariableUse(VariableUseKind.Value, Variable(1)));
        }

        binder.ProcessVariables([], [], null, false);
        Assert.Equal(expected, binder.Errors);
    }

    [Theory]
    [InlineData(VariableUseKind.TableReference, 1, 0)]
    [InlineData(VariableUseKind.TableReference, TdsTypeCode.Table, 0)]
    [InlineData(VariableUseKind.TableReference, 0xfa, 16949)]
    [InlineData(VariableUseKind.TableReference, TdsTypeCode.SqlInt, 1087)]
    [InlineData(VariableUseKind.Value, 1, 137)]
    [InlineData(VariableUseKind.Value, TdsTypeCode.Table, 137)]
    [InlineData(VariableUseKind.Value, 0xfa, 16949)]
    [InlineData(VariableUseKind.Value, TdsTypeCode.SqlInt, 0)]
    [InlineData(VariableUseKind.CursorReference, 0xfa, 0)]
    [InlineData(VariableUseKind.CursorReference, TdsTypeCode.SqlInt, 16948)]
    [InlineData(VariableUseKind.ScalarTarget, 1, 137)]
    [InlineData(VariableUseKind.ScalarTarget, TdsTypeCode.Table, 137)]
    [InlineData(VariableUseKind.ScalarTarget, 0xfa, 0)]
    [InlineData(VariableUseKind.NonCursor, 0xfa, 16949)]
    [InlineData(VariableUseKind.NonCursor, 1, 0)]
    [InlineData((VariableUseKind)5, 0xfa, 0)]
    public void EachUseOfAVariableIsChecked(VariableUseKind kind, byte xvt, int error)
    {
        var binder = new Binder();
        binder.Uses.Add(new VariableUse(kind, Variable(xvt)));
        Assert.Equal(error != 0, binder.CheckVariableUses());
        Assert.Equal(error == 0 ? [] : [error], binder.Errors);
    }

    [Fact]
    public void AFailedDeclarationStopsCompilation()
    {
        var binder = new Binder { Resolves = false };
        binder.ProcessVariables([], [Variable()], null, false);
        Assert.Equal([200], binder.Errors);
    }

    [Theory]
    [InlineData(10000, false)]
    [InlineData(10001, true)]
    public void TooManyVariablesRaise(int count, bool raised)
    {
        var binder = new Binder();
        binder.ProcessVariables([], Enumerable.Range(0, count).Select(_ => Variable()).ToList(), null, false);
        Assert.Equal(raised, binder.Errors.Contains(484));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TableTypeVariablesAreCreated(bool created, bool stopped)
    {
        var binder = new Binder { TableCreated = created };
        binder.ProcessVariables([], [Variable(TdsTypeCode.Table)], null, false);
        Assert.Equal(stopped, binder.Errors.Contains(200));
    }

    [Fact]
    public void LargeObjectVariablesRaise()
    {
        var binder = new Binder();
        binder.ProcessVariables([], [Variable(TdsTypeCode.Text)], null, false);
        Assert.Equal([2739], binder.Errors);
    }

    [Theory]
    [InlineData(true, false, true, true, new[] { "record", "track @a", "track @b", "check" })]
    [InlineData(true, true, true, true, new[] { "record", "track @a", "track @b" })]
    [InlineData(true, false, false, true, new[] { "record", "track @a", "track @b" })]
    [InlineData(true, false, true, false, new[] { "record", "track @a", "track @b" })]
    [InlineData(false, false, true, true, new string[0])]
    public void SchemaTracking(bool tracks, bool creating, bool mark, bool hasParameters, string[] events)
    {
        var binder = new Binder { Tracks = tracks, Creating = creating, Tracked = hasParameters };
        var parameter = Variable();
        binder.ProcessVariables([parameter], [Variable(name: "@b")], null, mark);
        Assert.Equal(events, binder.Events);
        Assert.Equal(tracks && mark ? DeclaredTypeMarks.SchemaTracked : DeclaredTypeMarks.None, parameter.Marks);
    }

    [Theory]
    [InlineData(false, false, 0x62, TdsTypeCode.SqlInt, 4, 0x62, new int[0], new int[0], true)]
    [InlineData(true, false, 0x61, TdsTypeCode.SqlInt, 4, 0x62, new[] { 0x12 }, new int[0], false)]
    [InlineData(true, false, 0x62, TdsTypeCode.SqlInt, 4, 0x61, new int[0], new[] { 41314 }, false)]
    [InlineData(true, true, 0x62, TdsTypeCode.SqlInt, 4, 0x61, new int[0], new int[0], true)]
    [InlineData(true, false, 0x62, TdsTypeCode.VarChar, 0xffff, 0x61, new int[0], new int[0], true)]
    public void DefaultsInNativeModulesMustBeConstants(bool native, bool inline, int before, byte xvt, int length, int after, int[] unsupported, int[] errors, bool tracked)
    {
        var binder = new Binder
        {
            Native = native,
            Inline = inline,
            Tracks = true,
            ClassOfDefault = before,
            Bound = new BoundDefault(after, new TypeInfo(xvt, 0, (ushort)length, 0, 0, 0)),
        };
        var parameter = new DeclaredVariable { Name = "@a", HasDefault = true, Type = Variable().Type };
        binder.ProcessVariables([parameter], [], null, false);
        Assert.Equal(unsupported, binder.Unsupported);
        Assert.Equal(errors, binder.Errors);
        Assert.Equal(tracked, binder.Events.Contains("track @a"));
    }

    [Theory]
    [InlineData(TdsTypeCode.Real, 0x40)]
    [InlineData(TdsTypeCode.SqlFloat, 0x40)]
    [InlineData(TdsTypeCode.SqlInt, 0)]
    public void AFloatReturnValueIsNoted(byte xvt, int flags)
    {
        var binder = new Binder();
        var value = Variable(xvt, DeclarationTraits.ReturnValue);
        binder.BindReturnType(value, null);
        Assert.Equal(flags, binder.ReturnFlags);
        Assert.Equal(DeclarationScope.ReturnValue, value.Scope);
    }

    [Fact]
    public void ReturnBindingNeedsTheReturnTraitAndRaisesOnFailure()
    {
        var binder = new Binder { Resolves = false };
        binder.BindReturnType(null, null);
        binder.BindReturnType(Variable(), null);
        Assert.Empty(binder.Errors);
        binder.BindReturnType(Variable(traits: DeclarationTraits.ReturnValue), null);
        Assert.Equal([200], binder.Errors);
    }
}
