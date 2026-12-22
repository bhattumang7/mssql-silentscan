namespace SilentScan.Core.Optimizer.Ir;

[Flags]
public enum DeclarationTraits
{
    None = 0,
    CursorForm = 0x2,
    NotifiesExecution = 0x10,
    ReturnValue = 0x20,
    ImplicitVariable = 0x200,
    ImplicitParameter = 0x400,
    Parameter = 0x1000,
    ReadOnly = 0x4000,
}

[Flags]
public enum DeclaredTypeMarks
{
    None = 0,
    DisallowsTableParameter = 0x1,
    TypeNameNoted = 0x10,
    SchemaTracked = 0x20,
}

public enum DeclarationScope
{
    Unassigned = 0,
    Variable = 1,
    ReturnValue = 2,
    Parameter = 4,
}

public enum VariableUseKind
{
    TableReference = 0,
    Value = 1,
    CursorReference = 2,
    ScalarTarget = 3,
    NonCursor = 4,
}

public readonly record struct VariableUse(VariableUseKind Kind, DeclaredVariable Variable);

public sealed class DeclaredVariable
{
    public required string Name { get; init; }

    public DeclarationTraits Traits { get; init; }

    public bool DeclaredNotNull { get; init; }

    public bool DeclaresTable { get; init; }

    public bool HasDefault { get; init; }

    public TypeInfo Type { get; set; }

    public DeclaredTypeMarks Marks { get; set; }

    public DeclarationScope Scope { get; set; }

    public int Position { get; set; }

    public int Ordinal { get; set; }
}

public readonly record struct ParameterEncryption(string Name, int Ordinal, EncryptionMetadata Descriptor, bool IsParameter, bool Defaulted);

public readonly record struct BoundDefault(int ClassNo, TypeInfo Type);

public abstract class VariableDeclarationBinder
{
    public const int TypeNotFound = 2715;

    public const int InvalidDataType = 2724;

    public const int NotNullOutsideNativeModule = 11555;

    public const int TableParameterNeedsReadOnly = 352;

    public const int TableParameterDisallowed = 347;

    public const int ReadOnlyNeedsTableType = 346;

    public const int MemoryOptimizedTypeRejected = 41324;

    public const int AliasTypeRejected = 2792;

    public const int ReturnTypeRejected = 2733;

    public const int LargeObjectVariable = 2739;

    public const int TooManyVariables = 484;

    public const int NativeDefaultNotConstant = 41314;

    public const int CompilationStopped = 200;

    public const int ScalarVariableNotDeclared = 137;

    public const int TableVariableNotDeclared = 1087;

    public const int NotACursorVariable = 16948;

    public const int CursorVariableMisused = 16949;

    public const int NativeCursorFeature = 0x13;

    public const int NativeCodePageFeature = 0x91;

    public const int NativeDefaultFeature = 0x12;

    private const int VariableLimit = 0x2710;

    private const int Utf8CodePage = 0xfde9;

    private const int ConstantClassNo = 0x62;

    private const int TempDatabaseId = 2;

    private const uint SystemNameTypeId = 0x100;

    private const byte MemoryOptimizedTableFlag = 0x8;

    private const int TableDeclarationFlag = 0x10;

    private const int MemoryOptimizedModuleFlag = 0x8;

    private const int FloatReturnFlag = 0x40;

    private const byte CursorTypeCode = 0xfa;

    private const byte TableDeclarationCode = 1;

    private static readonly TypeInfo TableDeclarationType = new(TableDeclarationCode, 0, 0, 0, 0, 0) { Dword4 = TableDeclarationCode, Qword8 = ulong.MaxValue };

    public int ModuleFlags { get; set; }

    public int ReturnFlags { get; set; }

    protected abstract bool IsNativeModule { get; }

    protected abstract bool IsInlineFunction { get; }

    protected abstract bool IsStoredModule { get; }

    protected abstract bool IsBeingCreated { get; }

    protected abstract bool HadError { get; }

    protected abstract bool ForbidsAliasTypes { get; }

    protected abstract int ModuleDatabaseId { get; }

    protected abstract int ContextDatabaseId { get; }

    protected abstract bool ModuleNameIsTemporary { get; }

    protected abstract int CurrentDatabaseId { get; }

    protected abstract bool TracksTypeSchema { get; }

    protected abstract bool HasTrackedParameters { get; }

    protected abstract bool TryUseDatabase(int databaseId);

    protected abstract void RecordTrackingDatabase(int databaseId);

    protected abstract bool TryGetNamedType(DeclaredVariable variable, int databaseId, out TypeInfo type, out bool noteTypeName);

    protected abstract bool TryResolveType(DeclaredVariable variable, int databaseId, int index, ref TypeInfo type, ref bool noteTypeName);

    protected abstract TypeInfo FilterForEdition(TypeInfo type);

    protected abstract void CheckNativeType(TypeInfo type);

    protected abstract bool HasXmlSchemaCollection(TypeInfo type);

    protected abstract int CodePageOfCollation(int collationWord);

    protected abstract int DefaultClassNo(DeclaredVariable variable);

    protected abstract BoundDefault BindDefault(DeclaredVariable variable);

    protected abstract bool NeedsSchemaTracking(DeclaredVariable variable);

    protected abstract void TrackSchema(DeclaredVariable variable);

    protected abstract void CheckTrackedParameters();

    protected abstract void NotifyExecution(DeclaredVariable variable);

    protected abstract bool TryCreateTableVariable(DeclaredVariable variable);

    protected abstract IReadOnlyList<VariableUse> VariableUses { get; }

    protected abstract void Raise(int errorNumber);

    protected abstract void RaiseUnsupportedNative(int feature);

    public void ProcessVariables(
        IReadOnlyList<DeclaredVariable> parameters,
        IReadOnlyList<DeclaredVariable> variables,
        IReadOnlyDictionary<string, ParameterEncryption>? encryptionMap,
        bool markTrackedSchema)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(variables);
        var accepted = true;
        var index = 0;
        var position = 0;
        var variableCount = 0;
        if (!IsStoredModule && ContextDatabaseId != 0 && !TryUseDatabase(ContextDatabaseId))
        {
            Raise(CompilationStopped);
        }

        if (ModuleNameIsTemporary && !TryUseDatabase(TempDatabaseId))
        {
            Raise(CompilationStopped);
        }

        var databaseId = CurrentDatabaseId;
        if (TracksTypeSchema)
        {
            RecordTrackingDatabase(databaseId);
        }

        foreach (var parameter in parameters)
        {
            index++;
            parameter.Scope = DeclarationScope.Parameter;
            parameter.Position = position++;
            if ((parameter.Traits & DeclarationTraits.ImplicitParameter) != 0)
            {
                continue;
            }

            accepted &= Declare(parameter, databaseId, index, encryptionMap);
            AdjustForEncryption(parameter, encryptionMap);
            if (parameter.HasDefault && !AcceptDefault(parameter))
            {
                continue;
            }

            if (TracksTypeSchema && accepted && NeedsSchemaTracking(parameter))
            {
                TrackSchema(parameter);
                if (markTrackedSchema)
                {
                    parameter.Marks |= DeclaredTypeMarks.SchemaTracked;
                }
            }
        }

        foreach (var variable in variables)
        {
            if ((variable.Traits & DeclarationTraits.ImplicitVariable) != 0)
            {
                continue;
            }

            index++;
            if (++variableCount > VariableLimit)
            {
                Raise(TooManyVariables);
            }

            accepted &= Declare(variable, databaseId, index, encryptionMap);
            if ((variable.Traits & DeclarationTraits.NotifiesExecution) != 0)
            {
                NotifyExecution(variable);
            }

            if (variable.Type.Xvt == TdsTypeCode.Table && !TryCreateTableVariable(variable))
            {
                accepted = false;
            }

            if (IsLegacyLargeObject(variable.Type.Xvt))
            {
                Raise(LargeObjectVariable);
            }

            variable.Scope = DeclarationScope.Variable;
            if (TracksTypeSchema && accepted && NeedsSchemaTracking(variable))
            {
                TrackSchema(variable);
            }

            AdjustForEncryption(variable, encryptionMap);
        }

        if (markTrackedSchema && !IsBeingCreated && TracksTypeSchema && HasTrackedParameters)
        {
            CheckTrackedParameters();
        }

        if (CheckVariableUses())
        {
            accepted = false;
        }

        if (HadError || !accepted)
        {
            Raise(CompilationStopped);
        }
    }

    public bool CheckVariableUses()
    {
        var failed = false;
        foreach (var use in VariableUses)
        {
            var error = UseError(use.Kind, use.Variable.Type.Xvt);
            if (error != 0)
            {
                Raise(error);
                failed = true;
            }
        }

        return failed;
    }

    public void BindReturnType(DeclaredVariable? returnValue, IReadOnlyDictionary<string, ParameterEncryption>? encryptionMap)
    {
        if (returnValue is null || (returnValue.Traits & DeclarationTraits.ReturnValue) == 0)
        {
            return;
        }

        if (Declare(returnValue, CurrentDatabaseId, 0, encryptionMap))
        {
            if (returnValue.Type.Xvt is TdsTypeCode.Real or TdsTypeCode.SqlFloat)
            {
                ReturnFlags |= FloatReturnFlag;
            }
        }
        else
        {
            Raise(CompilationStopped);
        }

        AdjustForEncryption(returnValue, encryptionMap);
        returnValue.Scope = DeclarationScope.ReturnValue;
    }

    public static void AdjustForEncryption(DeclaredVariable variable, IReadOnlyDictionary<string, ParameterEncryption>? encryptionMap)
    {
        ArgumentNullException.ThrowIfNull(variable);
        if (encryptionMap is null || !encryptionMap.TryGetValue(variable.Name, out var entry))
        {
            return;
        }

        var descriptor = entry.Descriptor;
        if (!descriptor.IsEncrypted || !EncryptionSupport.IsSupported(variable.Type))
        {
            return;
        }

        variable.Type = EncryptedTypeShapes.Encrypted(
            variable.Type,
            descriptor.KeyWord,
            descriptor.Identity,
            (descriptor.Flags & EncryptionMetadata.RichBit) != 0,
            descriptor.Kind,
            descriptor.Algorithm,
            descriptor.KeyId);
    }

    public bool Declare(DeclaredVariable variable, int databaseId, int index, IReadOnlyDictionary<string, ParameterEncryption>? encryptionMap)
    {
        ArgumentNullException.ThrowIfNull(variable);
        if ((variable.Traits & DeclarationTraits.CursorForm) != 0)
        {
            if (IsNativeModule)
            {
                RaiseUnsupportedNative(NativeCursorFeature);
            }

            variable.Type = TypeInfoConstruction.Create(CursorTypeCode, true);
            return true;
        }

        if (variable.DeclaresTable)
        {
            variable.Type = TableDeclarationType;
            return true;
        }

        if (!TryGetNamedType(variable, databaseId, out var type, out var noteTypeName))
        {
            Raise(TypeNotFound);
            Raise(InvalidDataType);
            return false;
        }

        variable.Type = type;
        if (IsNativeModule && type.Xvt is TdsTypeCode.Text or TdsTypeCode.VarChar or TdsTypeCode.SqlChar && CodePageOfCollation(type.CollationWord) == Utf8CodePage)
        {
            RaiseUnsupportedNative(NativeCodePageFeature);
        }

        if (variable.DeclaredNotNull && (!IsNativeModule || IsInlineFunction))
        {
            Raise(NotNullOutsideNativeModule);
        }

        if (!TryResolveType(variable, databaseId, index, ref type, ref noteTypeName))
        {
            return false;
        }

        variable.Type = type;
        CheckTableParameter(variable, type);
        if (IsNativeModule)
        {
            CheckNativeType(type);
        }
        else if (type.Xvt == TdsTypeCode.Table && (type.Flags & MemoryOptimizedTableFlag) != 0 && (ModuleFlags & MemoryOptimizedModuleFlag) != 0)
        {
            Raise(MemoryOptimizedTypeRejected);
        }

        type = FilterForEdition(type);
        variable.Type = type;
        if (IsStoredModule
            && (type.Dword4 > SystemNameTypeId || (type.Xvt == TdsTypeCode.Xml && HasXmlSchemaCollection(type)))
            && ModuleDatabaseId != databaseId
            && ModuleDatabaseId != TempDatabaseId)
        {
            Raise(TypeNotFound);
            Raise(InvalidDataType);
            return false;
        }

        if (IsAliasUserType(type) && ForbidsAliasTypes)
        {
            Raise(AliasTypeRejected);
        }

        if (index == 0 && (IsLegacyLargeObject(type.Xvt) || type.Xvt == TdsTypeCode.Timestamp))
        {
            Raise(ReturnTypeRejected);
            return false;
        }

        if (noteTypeName)
        {
            variable.Marks |= DeclaredTypeMarks.TypeNameNoted;
        }

        variable.Type = EncryptionSupport.ForDeclaredVariable(type, encryptionMap is not null, false);
        return true;
    }

    public static bool IsAliasUserType(TypeInfo type) =>
        type.Xvt is not (TdsTypeCode.Table or TdsTypeCode.UserDefined) && type.Dword4 > SystemNameTypeId;

    private static int UseError(VariableUseKind kind, byte xvt)
    {
        var table = xvt is TableDeclarationCode or TdsTypeCode.Table;
        var cursor = xvt == CursorTypeCode;
        return kind switch
        {
            VariableUseKind.TableReference => cursor ? CursorVariableMisused : table ? 0 : TableVariableNotDeclared,
            VariableUseKind.Value => table ? ScalarVariableNotDeclared : cursor ? CursorVariableMisused : 0,
            VariableUseKind.CursorReference => cursor ? 0 : NotACursorVariable,
            VariableUseKind.ScalarTarget => table ? ScalarVariableNotDeclared : 0,
            VariableUseKind.NonCursor => cursor ? CursorVariableMisused : 0,
            _ => 0,
        };
    }

    private static bool IsLegacyLargeObject(byte xvt) => xvt is TdsTypeCode.Image or TdsTypeCode.Text or TdsTypeCode.NText;

    private void CheckTableParameter(DeclaredVariable variable, TypeInfo type)
    {
        if ((variable.Traits & DeclarationTraits.Parameter) == 0)
        {
            return;
        }

        var readOnly = (variable.Traits & DeclarationTraits.ReadOnly) != 0;
        if (type.Xvt == TdsTypeCode.Table)
        {
            ModuleFlags |= TableDeclarationFlag;
            if (!readOnly)
            {
                Raise(TableParameterNeedsReadOnly);
            }

            if ((variable.Marks & DeclaredTypeMarks.DisallowsTableParameter) != 0)
            {
                Raise(TableParameterDisallowed);
            }
        }

        if (readOnly && type.Xvt != TdsTypeCode.Table)
        {
            Raise(ReadOnlyNeedsTableType);
        }
    }

    private bool AcceptDefault(DeclaredVariable parameter)
    {
        if (IsNativeModule && DefaultClassNo(parameter) != ConstantClassNo)
        {
            RaiseUnsupportedNative(NativeDefaultFeature);
            return false;
        }

        var bound = BindDefault(parameter);
        if (IsNativeModule && !IsInlineFunction && bound.ClassNo != ConstantClassNo && !HeldStringLength.IsUnlimitedStringOrBinary(bound.Type))
        {
            Raise(NativeDefaultNotConstant);
            return false;
        }

        return true;
    }
}
