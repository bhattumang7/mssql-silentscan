namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct StatementSequenceHead(uint? Direct, uint? Fallback, uint FallbackKind)
{
    public uint? First => Direct ?? (Fallback is not null && FallbackKind == 2 ? Fallback : null);
}

public readonly record struct ExecutionLevelFacts(
    byte OptionFlags2A4,
    byte ContextFlags20,
    uint ContextFlags90,
    bool HasStatementSource,
    bool HasParser,
    StatementSequenceHead ParserHead,
    uint? DirectFirstStatementFlags,
    byte DeferFlags224,
    int DeferredStatementId22C);

public static class CompileErrorDeferral
{
    private const byte NoDeferralOption = 4;

    private const byte SchemaBoundContext = 8;

    private const uint SchemaBoundContextFlag = 0x4000000;

    private const uint SchemaBoundStatementFlag = 0x100;

    private const byte SequenceTracked = 4;

    private const byte SequenceResult = 1;

    public static bool IsSchemaBound(ExecutionLevelFacts facts)
    {
        if ((facts.ContextFlags20 & SchemaBoundContext) != 0 && (facts.ContextFlags90 & SchemaBoundContextFlag) != 0)
        {
            return true;
        }

        if (!facts.HasStatementSource)
        {
            return false;
        }

        var first = facts.HasParser ? facts.ParserHead.First : facts.DirectFirstStatementFlags;
        return first is { } flags && (flags & SchemaBoundStatementFlag) != 0;
    }

    public static bool Defers(ExecutionLevelFacts facts, int statementId)
    {
        if ((facts.OptionFlags2A4 & NoDeferralOption) != 0 || IsSchemaBound(facts))
        {
            return false;
        }

        return DefersForStatement(facts, statementId);
    }

    public static bool DefersForStatement(ExecutionLevelFacts facts, int statementId) =>
        (facts.DeferFlags224 & SequenceTracked) != 0
            ? (facts.DeferFlags224 & SequenceResult) != 0
            : statementId != facts.DeferredStatementId22C;
}
