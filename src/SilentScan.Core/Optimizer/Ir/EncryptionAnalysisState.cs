namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct CompiledParameter(string Name, int Position, TypeInfo Type);

public interface IStoredModuleSignature
{
    bool TryGetParameterType(int ordinal, out TypeInfo type);

    bool HasReturnType { get; }

    bool TryGetReturnType(out TypeInfo type);
}

public abstract class EncryptionAnalysisState<TKeys>
    where TKeys : class
{
    public const int SinglePass = 0;

    public const int MapPass = 1;

    public const int RecompilePass = 2;

    public const int Finished = 3;

    public const int ModuleParameterMismatch = 33515;

    public int State { get; set; }

    public IReadOnlyDictionary<string, ParameterEncryption>? Map { get; set; }

    public TKeys? Keys { get; set; }

    public IReadOnlyDictionary<string, ParameterEncryption>? PlanMap { get; private set; }

    public TKeys? PlanKeys { get; private set; }

    protected abstract bool TrustedHostConfigured { get; }

    protected abstract bool PlanUsesSharedMemory { get; }

    protected abstract bool PlanHasStatements { get; }

    protected abstract bool ExecutesStoredProcedure { get; }

    protected abstract bool InModuleDeduction { get; }

    protected abstract IReadOnlyList<CompiledParameter> Parameters { get; }

    protected abstract TypeInfo? ReturnType { get; }

    protected abstract void MarkVariablesKnown();

    protected abstract Dictionary<string, ParameterEncryption> DeduceMap();

    protected abstract TKeys DeduceKeys();

    protected abstract TKeys CopyKeys(TKeys? keys);

    protected abstract IStoredModuleSignature? StoredSignature();

    protected abstract void Raise(int errorNumber);

    public bool Advance()
    {
        if (TrustedHostConfigured && State == Finished)
        {
            if (!PlanUsesSharedMemory && PlanHasStatements)
            {
                PlanKeys = DeduceKeys();
            }

            return false;
        }

        switch (State)
        {
            case SinglePass:
                MarkVariablesKnown();
                PlanMap = DeduceMap();
                PlanKeys = DeduceKeys();
                if (ExecutesStoredProcedure && !InModuleDeduction)
                {
                    CompareWithStoredSignature();
                }

                State = Finished;
                return false;
            case RecompilePass:
                PlanMap = Map is null ? new Dictionary<string, ParameterEncryption>() : new Dictionary<string, ParameterEncryption>(Map);
                PlanKeys = CopyKeys(Keys);
                State = Finished;
                return false;
            case MapPass:
                Map = DeduceMap();
                Keys = DeduceKeys();
                return true;
            default:
                return false;
        }
    }

    private static bool SameEncryption(TypeInfo compiled, TypeInfo stored)
    {
        var encrypted = EncryptionTypeChange.IsEncrypted(compiled);
        if (encrypted != EncryptionTypeChange.IsEncrypted(stored))
        {
            return false;
        }

        return !encrypted || TypeInfoEquality.IsEqualEncryptionInfo(compiled, stored);
    }

    private void CompareWithStoredSignature()
    {
        if (StoredSignature() is not { } signature)
        {
            return;
        }

        foreach (var parameter in Parameters)
        {
            if (!signature.TryGetParameterType(parameter.Position + 1, out var stored) || !SameEncryption(parameter.Type, stored))
            {
                Raise(ModuleParameterMismatch);
            }
        }

        if (ReturnType is { } compiled && signature.HasReturnType && (!signature.TryGetReturnType(out var returned) || !SameEncryption(compiled, returned)))
        {
            Raise(ModuleParameterMismatch);
        }
    }
}
