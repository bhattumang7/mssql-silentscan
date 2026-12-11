using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Live.Sweep;

internal static class SweepDatabaseHarness
{
    private const int LatestEngineCompatibilityLevel = 170;

    public static async Task<TResult[]> RunParallelAsync<TItem, TResult>(
        IReadOnlyList<TItem> items,
        int maxParallelism,
        Func<TItem, Task<TResult>> workItem,
        CancellationToken cancellationToken)
    {
        var results = new TResult[items.Count];
        using var throttle = new SemaphoreSlim(maxParallelism);

        var tasks = items.Select(async (item, index) =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                results[index] = await workItem(item);
            }
            finally
            {
                throttle.Release();
            }
        });

        await Task.WhenAll(tasks);
        return results;
    }

    public static async Task<string> CreateConfiguredDatabaseAsync(
        string databasePrefix,
        string sql,
        string? ruleId,
        bool requiresLatestEngine,
        DatabaseProvisioner provisioner,
        CancellationToken cancellationToken)
    {
        var databaseName = $"{databasePrefix}_{Guid.NewGuid():N}";
        await provisioner.CreateFreshAsync(databaseName, cancellationToken: cancellationToken);
        try
        {
            if (sql.Contains("MEMORY_OPTIMIZED", StringComparison.OrdinalIgnoreCase))
            {
                await provisioner.AddMemoryOptimizedFilegroupAsync(databaseName, cancellationToken);
            }

            if (requiresLatestEngine)
            {
                await provisioner.SetCompatibilityLevelAsync(databaseName, LatestEngineCompatibilityLevel, cancellationToken);
            }

            if (ruleId is not null && ruleId.StartsWith("silentscan/forced-parameterization/", StringComparison.Ordinal))
            {
                await provisioner.SetParameterizationForcedAsync(databaseName, cancellationToken);
            }

            return databaseName;
        }
        catch
        {
            await provisioner.DropIfExistsAsync(databaseName, cancellationToken);
            throw;
        }
    }

    public static (bool OwnRuleFired, List<string> ForeignRuleIds) PartitionRuleIds(
        IReadOnlySet<string> firedRuleIds,
        string caseRuleId)
    {
        var ownRuleFired = firedRuleIds.Any(id => IsSameRule(id, caseRuleId));
        var foreignRuleIds = firedRuleIds.Where(id => !IsSameRule(id, caseRuleId)).ToList();
        return (ownRuleFired, foreignRuleIds);
    }

    public static bool IsSameRule(string firedRuleId, string caseRuleId) =>
        firedRuleId == caseRuleId
        || firedRuleId == $"{caseRuleId}/medium-confidence"
        || firedRuleId == $"{caseRuleId}/low-confidence";
}
