using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Sarif;
using SilentScan.Live;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Predicates;

public sealed record ScannedServer(SqlServerOptions Options, string Database, ScanReport Report)
{
    public string Label => $"{Options.Host}:{Options.Port}";

    public SqlConnection Connect() => new(Options.BuildConnectionString(Database));
}

public abstract class ScannedDatabaseFixture : IAsyncLifetime
{
    protected abstract string Script { get; }

    protected virtual string? Collation => null;

    public IReadOnlyList<ScannedServer> Servers { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var servers = new List<ScannedServer>();
        foreach (var options in new[] { SqlServerOptions.LocalDocker, SqlServerOptions.LocalDockerLatest })
        {
            var database = await BlankDatabasePool.Shared.RentAsync(options, Collation, null);
            await new ScriptDeployer(options).DeployAsync(Script, database);
            var scan = await LiveScanRunner.RunAsync(options.BuildConnectionString(database));
            servers.Add(new ScannedServer(options, database, scan.Report));
        }

        Servers = servers;
    }

    public async Task DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        foreach (var server in Servers)
        {
            await BlankDatabasePool.Shared.ReturnAsync(server.Database);
        }
    }

    public static bool NamesProcedure(string text, string procedure) =>
        Regex.IsMatch(text, Regex.Escape(procedure) + "(?![A-Za-z0-9_])", RegexOptions.IgnoreCase);

    public static IReadOnlyList<string> PublishedLocations(ScanReport report, Func<string, bool> ruleSelected)
    {
        using var document = JsonDocument.Parse(SarifReportWriter.Write(report));
        return [.. document.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
            .Where(result => ruleSelected(SarifRuleCatalog.BaseRuleId(result.GetProperty("ruleId").GetString()!)))
            .Select(result => result.GetProperty("locations").GetRawText())];
    }
}
