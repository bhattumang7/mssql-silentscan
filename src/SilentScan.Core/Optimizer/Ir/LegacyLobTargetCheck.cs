namespace SilentScan.Core.Optimizer.Ir;

public enum LegacyLobRefusalReport
{
    None,
    Raised,
    Printed,
}

public readonly record struct LegacyLobTargetResult(bool Eligible, LegacyLobRefusalReport Report, int CollationWord, byte State);

public static class LegacyLobTargetCheck
{
    public const int Error = 4189;

    public const byte Severity = 16;

    private const byte RaisedState = 0;

    private const byte PrintedState = 1;

    public static LegacyLobTargetResult Check(TypeInfo target, bool raise, bool print)
    {
        var collationWord = target.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? 0 : target.CollationWord;
        if (!CollationWordFlags.IsSurrogateAware(collationWord) && !CollationWordFlags.IsUtf8(collationWord))
        {
            return new LegacyLobTargetResult(true, LegacyLobRefusalReport.None, collationWord, 0);
        }

        if (raise)
        {
            return new LegacyLobTargetResult(false, LegacyLobRefusalReport.Raised, collationWord, RaisedState);
        }

        return print
            ? new LegacyLobTargetResult(false, LegacyLobRefusalReport.Printed, collationWord, PrintedState)
            : new LegacyLobTargetResult(false, LegacyLobRefusalReport.None, collationWord, 0);
    }
}
