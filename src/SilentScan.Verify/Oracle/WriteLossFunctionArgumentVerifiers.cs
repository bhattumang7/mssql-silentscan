using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using Microsoft.Data.SqlClient;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossLikeRangeVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossLikeRangeRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var predicate = VerifierRegex.Create(
            @"(?<![\w@])(\[?" + Regex.Escape(finding.ColumnName) + @"\]?\s+(?:NOT\s+)?LIKE\s+N?'(?:[^']|'')*')", RegexOptions.IgnoreCase);
        var position = VerifierRegex.Create(
            @"(\bPATINDEX\s*\(\s*N?'(?:[^']|'')*'\s*,\s*(?:\[?\w+\]?\.)*\[?" + Regex.Escape(finding.ColumnName) + @"\]?)\s*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(
            finding.SourcePath,
            definition => position.Replace(predicate.Replace(definition, "$1 COLLATE Latin1_General_BIN2"), "$1 COLLATE Latin1_General_BIN2)"));
    }
}

public sealed class WriteLossStrOutputVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossStrOutputRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"\bSTR\s*\(\s*((?:\[?\w+\]?\.)*\[?" + Regex.Escape(finding.ColumnName) + @"\]?)\s*(?:,\s*\d+\s*)*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(finding.SourcePath, definition => call.Replace(definition, "CONVERT(VARCHAR(50), $1)"));
    }
}

public sealed class WriteLossFormatMinutesVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossFormatMinutesRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"(\bFORMAT\s*\(\s*(?:\[?\w+\]?\.)*\[?" + Regex.Escape(finding.ColumnName) + @"\]?\s*,\s*N?')([^']*)(?=')", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(
            finding.SourcePath,
            definition => call.Replace(
                definition, match => match.Groups[1].Value + match.Groups[2].Value.Replace("mm", "MM", StringComparison.Ordinal)));
    }
}

public sealed class WriteLossPercentileContRoundingVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossPercentileContRoundingRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"(?:(?<=\bAPPROX_)|\b)PERCENTILE_CONT(?=\s*\([^)]*\)\s*WITHIN\s+GROUP\s*\(\s*ORDER\s+BY\s+(?:\[?\w+\]?\.)*\[?" + Regex.Escape(finding.ColumnName) + @"\]?[\s)])", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(finding.SourcePath, definition => call.Replace(definition, "PERCENTILE_DISC"));
    }
}

public sealed class WriteLossProductScaleVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossProductScaleRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"(\bPRODUCT\s*\(\s*)((?:\[?\w+\]?\.)*\[?" + Regex.Escape(finding.ColumnName) + @"\]?)\s*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(finding.SourcePath, definition => call.Replace(definition, "CAST($1CAST($2 AS FLOAT)) AS DECIMAL(38,6))"));
    }
}

public sealed class WriteLossBinaryChecksumIgnoredVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossBinaryChecksumIgnoredRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var argument = VerifierRegex.Create(
            @"(\bBINARY_CHECKSUM\s*\((?:[^()]*,)?\s*)((?:\[?\w+\]?\.)*\[?" + Regex.Escape(finding.ColumnName) + @"\]?)(?=\s*[,)])", RegexOptions.IgnoreCase);
        string? original = null;
        return new Perturbation(
            [],
            Difference.ResultChanged,
            async (connection, transaction, cancellationToken) =>
            {
                var target = await IsImageAsync(connection, transaction, finding.ColumnName, cancellationToken) ? "VARBINARY(MAX)" : "NVARCHAR(MAX)";
                return await ModuleRecompiler.RecompileAsync(
                    connection,
                    transaction,
                    finding.SourcePath,
                    string.Empty,
                    definition =>
                    {
                        original = definition;
                        return argument.Replace(definition, $"$1CONVERT({target}, $2)");
                    },
                    cancellationToken);
            },
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty, definition => original ?? definition, cancellationToken),
            static _ => false);
    }

    private static async Task<bool> IsImageAsync(
        SqlConnection connection, SqlTransaction transaction, string column, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "SELECT COUNT(*) FROM sys.columns WHERE name = @column AND system_type_id = TYPE_ID(N'image');", connection, transaction);
        command.Parameters.AddWithValue("@column", column);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))! > 0;
    }
}
