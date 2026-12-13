using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Live.Sweep;

public static class MetamorphicSweepRunner
{
    public static async Task<IReadOnlyList<MetamorphicResult>> RunAsync(
        IReadOnlyList<RuleExampleCase> cases,
        SqlServerOptions options,
        SqlServerOptions? latestEngineOptions = null,
        int maxParallelism = 6,
        CancellationToken cancellationToken = default)
    {
        var baseCases = cases
            .Where(c => c.Variant == RuleExampleVariant.Noncompliant && c.IsSelfContained)
            .Where(c => !ServerScopedStatementGuard.ContainsServerScopedDdl(c.DeployableSql))
            .ToList();

        var results = await SweepDatabaseHarness.RunParallelAsync(
            baseCases,
            maxParallelism,
            baseCase => RunOneAsync(baseCase, baseCase.RequiresLatestEngine && latestEngineOptions is not null ? latestEngineOptions : options, cancellationToken),
            cancellationToken);
        return [.. results.SelectMany(r => r)];
    }

    private static async Task<List<MetamorphicResult>> RunOneAsync(RuleExampleCase baseCase, SqlServerOptions options, CancellationToken cancellationToken)
    {
        var results = new List<MetamorphicResult>();

        var (baselineDeployed, baselineFiredRuleIds) = await DeployAndScanAsync(baseCase.DeployableSql, baseCase, options, cancellationToken);
        if (!baselineDeployed)
        {
            return results;
        }

        foreach (var mutation in MetamorphicMutator.Mutate(baseCase.DeployableSql))
        {
            if (ServerScopedStatementGuard.ContainsServerScopedDdl(mutation.MutatedSql))
            {
                continue;
            }

            var (mutatedDeployed, mutatedFiredRuleIds) = await DeployAndScanAsync(mutation.MutatedSql, baseCase, options, cancellationToken);
            if (!mutatedDeployed)
            {
                continue;
            }

            var comparableBaseline = StripCollateralRuleIds(baselineFiredRuleIds, mutation.Name);
            var comparableMutated = StripCollateralRuleIds(mutatedFiredRuleIds, mutation.Name);
            var outcome = comparableBaseline.SetEquals(comparableMutated) ? MetamorphicOutcome.Matched : MetamorphicOutcome.Mismatched;
            results.Add(new MetamorphicResult(baseCase, mutation.Name, outcome, baselineFiredRuleIds, mutatedFiredRuleIds));
        }

        return results;
    }

    private static readonly Dictionary<string, string[]> CollateralRuleIdPrefixesByMutation = new()
    {
        ["schema-qualification-remove"] = ["silentscan/query/unqualified-table-reference"],
        ["schema-qualification-add"] = ["silentscan/query/unqualified-table-reference"],
    };

    private static IReadOnlySet<string> StripCollateralRuleIds(IReadOnlySet<string> ruleIds, string mutationName)
    {
        if (!CollateralRuleIdPrefixesByMutation.TryGetValue(mutationName, out var prefixes))
        {
            return ruleIds;
        }

        return ruleIds.Where(id => !prefixes.Any(p => id == p || id.StartsWith(p + "/", StringComparison.Ordinal))).ToHashSet();
    }

    private static async Task<(bool Deployed, IReadOnlySet<string> FiredRuleIds)> DeployAndScanAsync(
        string sql, RuleExampleCase baseCase, SqlServerOptions options, CancellationToken cancellationToken)
    {
        var provisioner = new DatabaseProvisioner(options);
        var databaseName = await SweepDatabaseHarness.CreateConfiguredDatabaseAsync(
            "SilentScanMetamorphic", sql, baseCase.RuleId, baseCase.RequiresLatestEngine, provisioner, cancellationToken);
        try
        {
            var wrapped = BareStatementHarness.WrapBareStatementsInProcedures(sql);
            try
            {
                await new ScriptDeployer(options).DeployAsync(wrapped, databaseName, cancellationToken);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                return (false, new HashSet<string>());
            }

            var scanResult = await LiveScanRunner.RunAsync(
                options.BuildConnectionString(databaseName),
                cancellationToken: cancellationToken);
            return (true, ScanReportRuleIds.Extract(scanResult.Report));
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            return (false, new HashSet<string>());
        }
        finally
        {
            await provisioner.DropIfExistsAsync(databaseName, cancellationToken);
        }
    }
}
