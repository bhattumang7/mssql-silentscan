using SilentScan.Core.Catalog;

namespace SilentScan.Core.Common;

internal static class InterleavedExecutionGate
{
    private const int DisableParameterSniffingTraceFlag = 4136;

    public static bool ParameterSniffingDisabledByStatement(StatementOptimizerModel model) =>
        model.PinTraceFlagActive(DisableParameterSniffingTraceFlag) == Knowledge.Yes
        || model.PinHintActive("DISABLE_PARAMETER_SNIFFING");

    public static bool ParameterSniffingDisabled(StatementOptimizerModel model, DatabaseCatalog catalog) =>
        catalog.IsScopedConfigurationDisabled("PARAMETER_SNIFFING")
        || ParameterSniffingDisabledByStatement(model);

    public static bool OptimizesForUnknown(StatementOptimizerModel model) =>
        !model.IgnoresStatementPins && StatementHints.OptimizesForUnknownGlobally(model.EffectiveHints);
}
