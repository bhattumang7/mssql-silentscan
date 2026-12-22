namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct LevelStatement(int Kind, uint Flags);

public sealed record LevelParser(LevelStatement? Direct, LevelStatement? Fallback, uint FallbackKind)
{
    private const uint TrackedFallback = 2;

    public LevelStatement? First => Direct ?? (FallbackKind == TrackedFallback ? Fallback : null);
}

public sealed record LevelContext(LevelStatement? First);

public abstract class LevelObject
{
    public uint Flags20 { get; init; }

    public abstract uint ObjectTypeCode();

    public ushort Word8C { get; init; }

    public uint Flags90 { get; init; }

    public LevelContext? Context { get; init; }

    public bool HasQword1F8 { get; init; }

    public LevelObject? Nested { get; init; }

    public ExecutionLevel Embedded { get; init; } = new();
}

public sealed class ExecutionLevel
{
    private const uint ModuleBit = 2;

    private const uint SubtypeBit = 8;

    private const uint NativeOptionBit = 1;

    private const uint NestedOptionBit = 0x10;

    private const byte NativeLevelBit = 8;

    private const uint ProcedureType = 0x2050;

    private const uint TriggerType = 0x5254;

    private const ushort ScalarFunctionType = 0x4e46;

    private const ushort TableFunctionType = 0x4654;

    private const ushort InlineFunctionType = 0x4649;

    private const int ProcedureStatement = 0xde;

    private const int TriggerStatement = 0xdd;

    private const int FunctionStatement = 0xb2;

    private const uint NativeStatementFlag = 0x400;

    private const int Unknown = 0;

    private const int Yes = 1;

    private const int No = 2;

    public LevelObject? Owner { get; set; }

    public LevelParser? Parser { get; init; }

    public byte Flags35 { get; init; }

    public int CachedAnswer { get; set; }

    private LevelObject Required => Owner ?? throw new InvalidOperationException("The execution level has no object.");

    public LevelStatement? FirstStatement() => Parser is { } parser ? parser.First : Required.Context?.First;

    public bool IsTrigger()
    {
        var host = Required;
        if ((host.Flags20 & ModuleBit) == 0)
        {
            return false;
        }

        if (host.ObjectTypeCode() == TriggerType)
        {
            return true;
        }

        if (host.Context is not null && FirstStatement()?.Kind == TriggerStatement)
        {
            return true;
        }

        return host.HasQword1F8;
    }

    public bool IsFunction()
    {
        var host = Required;
        if ((host.Flags20 & ModuleBit) == 0)
        {
            return false;
        }

        if ((host.Flags20 & SubtypeBit) != 0 && host.Word8C is ScalarFunctionType or TableFunctionType or InlineFunctionType)
        {
            return true;
        }

        return FirstStatement()?.Kind == FunctionStatement;
    }

    public bool IsNativelyCompilable()
    {
        var host = Required;
        if ((host.Flags20 & ModuleBit) != 0
            && (host.ObjectTypeCode() == ProcedureType || FirstStatement()?.Kind == ProcedureStatement))
        {
            return true;
        }

        return IsTrigger() || IsFunction();
    }

    public bool IsNativelyCompiledModule()
    {
        if (CachedAnswer != Unknown)
        {
            return CachedAnswer == Yes;
        }

        CachedAnswer = ComputeNativelyCompiled() ? Yes : No;
        return CachedAnswer == Yes;
    }

    private bool ComputeNativelyCompiled()
    {
        var host = Required;
        var procedure = (host.Flags20 & ModuleBit) != 0
            && (host.ObjectTypeCode() == ProcedureType || FirstStatement()?.Kind == ProcedureStatement);
        if (!procedure && !IsTrigger() && !IsFunction() && (Flags35 & NativeLevelBit) == 0)
        {
            return false;
        }

        if ((host.Flags20 & SubtypeBit) == 0)
        {
            return IsNativelyCompilable() && FirstStatement() is { } statement && (statement.Flags & NativeStatementFlag) != 0;
        }

        if ((host.Flags90 & NativeOptionBit) != 0)
        {
            return true;
        }

        if ((host.Flags90 & NestedOptionBit) == 0 && (Flags35 & NativeLevelBit) == 0)
        {
            return false;
        }

        if (host.Nested is not { } nested || (nested.Flags20 & ModuleBit) == 0)
        {
            return false;
        }

        var embedded = nested.Embedded;
        embedded.Owner ??= nested;
        embedded.CachedAnswer = Unknown;
        return embedded.IsNativelyCompiledModule();
    }
}
