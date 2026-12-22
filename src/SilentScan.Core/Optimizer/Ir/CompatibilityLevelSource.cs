namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct CompatibilityContext(
    byte HasFixedLevel,
    int FixedLevel,
    uint ContextFlags,
    int? DatabaseObjectLevel,
    int SessionDatabaseLevel);

public static class CompatibilityLevelSource
{
    private const uint ForcedLatestFlag = 0x4000;

    private const int ForcedLevel = 170;

    public static int Current(CompatibilityContext context)
    {
        if (context.HasFixedLevel != 0)
        {
            return context.FixedLevel;
        }

        if ((context.ContextFlags & ForcedLatestFlag) != 0)
        {
            return ForcedLevel;
        }

        return context.DatabaseObjectLevel is { } level && level != 0 ? level : context.SessionDatabaseLevel;
    }
}
