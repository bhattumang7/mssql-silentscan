using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Live.Sweep;

public static class SweepRunner
{
    public static async Task<IReadOnlyList<SweepResult>> RunAsync(
        IReadOnlyList<RuleExampleCase> cases,
        SqlServerOptions options,
        SqlServerOptions? latestEngineOptions = null,
        int maxParallelism = 6,
        CancellationToken cancellationToken = default) =>
        await SweepDatabaseHarness.RunParallelAsync(
            cases,
            maxParallelism,
            async @case =>
            {
                try
                {
                    var target = @case.RequiresLatestEngine && latestEngineOptions is not null ? latestEngineOptions : options;
                    return await RunOneAsync(@case, target, cancellationToken);
                }
                catch (Exception ex) when (ex is SqlException or InvalidOperationException)
                {
                    return new SweepResult(@case, SweepOutcome.HarnessError, ex.Message, []);
                }
            },
            cancellationToken);

    private static async Task<SweepResult> RunOneAsync(RuleExampleCase @case, SqlServerOptions options, CancellationToken cancellationToken)
    {
        if (@case is { Variant: RuleExampleVariant.Compliant, RequiresObjectDefinition: true, IsSelfContained: false })
        {
            return new SweepResult(@case, SweepOutcome.NotSelfContained, "the noncompliant example needs a deployed object for this rule to evaluate, but the compliant example (and its extracted prelude) deploys none - a silent scan here proves nothing", []);
        }

        if (ServerScopedStatementGuard.ContainsServerScopedDdl(@case.DeployableSql))
        {
            return new SweepResult(@case, SweepOutcome.ServerScopedSkipped, "example deploys server-scoped DDL (e.g. ON ALL SERVER trigger, login, audit) that would outlive the disposable sweep database; not deployed", []);
        }

        var provisioner = new DatabaseProvisioner(options);
        var databaseName = await SweepDatabaseHarness.CreateConfiguredDatabaseAsync(
            "SilentScanSweep", @case.DeployableSql, @case.RuleId, @case.RequiresLatestEngine, provisioner, cancellationToken);
        try
        {
            var wrapped = BareStatementHarness.WrapBareStatementsInProcedures(@case.DeployableSql);
            try
            {
                await new ScriptDeployer(options).DeployAsync(wrapped, databaseName, cancellationToken);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                return new SweepResult(@case, SweepOutcome.DeployFailed, ex.Message, []);
            }

            var scanResult = await LiveScanRunner.RunAsync(
                options.BuildConnectionString(databaseName),
                cancellationToken: cancellationToken);
            var firedRuleIds = ScanReportRuleIds.Extract(scanResult.Report);
            var (ownRuleFired, foreignRuleIds) = SweepDatabaseHarness.PartitionRuleIds(firedRuleIds, @case.RuleId);

            var outcome = @case.Variant switch
            {
                RuleExampleVariant.Noncompliant => ownRuleFired ? SweepOutcome.Confirmed : SweepOutcome.OwnRuleSilent,
                RuleExampleVariant.Compliant => ownRuleFired ? SweepOutcome.OwnRuleFiredOnCompliant : SweepOutcome.Confirmed,
                _ => throw new ArgumentOutOfRangeException(nameof(@case)),
            };

            return new SweepResult(@case, outcome, null, foreignRuleIds);
        }
        finally
        {
            await provisioner.DropIfExistsAsync(databaseName, cancellationToken);
        }
    }
}
