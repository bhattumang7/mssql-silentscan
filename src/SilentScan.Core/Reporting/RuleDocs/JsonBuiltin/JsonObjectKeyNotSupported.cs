using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.JsonBuiltin;

internal static class JsonObjectKeyNotSupported
{
    public static string RuleId => SarifRuleCatalog.JsonObjectKeyNotSupportedRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            JSON_OBJECT with RETURNING json builds a json value directly, and only some key types
            are accepted for the key of a pair. A key of type char, nchar, binary, varbinary, money,
            smallmoney, uniqueidentifier or xml is not one of them. The call does not fail: it
            writes the literal text KeyNotSupported where the key should be. A key taken from a
            char(3) column that holds 'abc' produces {"KeyNotSupported":1}, and every row produces the
            same key, so the document silently loses the key and a later pair with a second
            unsupported key repeats the same name.

            The same call without RETURNING json writes the key as text, and a varchar or nvarchar
            key works with RETURNING json, so the value only changes once the call is moved to the
            json type.
            """,
        HowToFixIt: """
            Convert the key to varchar or nvarchar before using it as a key (RTRIM a char or nchar
            value first so the padding is not part of the key), or build the text without RETURNING
            json and convert it once the key no longer matters.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A fixed-length code used as a json key",
                NoncompliantSql: """
                    CREATE TABLE dbo.Setting (Code CHAR(3) NOT NULL PRIMARY KEY, Val INT NOT NULL);

                    SELECT JSON_OBJECT(Code: Val RETURNING json) AS Doc FROM dbo.Setting;
                    """,
                NoncompliantExplanation: "Every row produces {\"KeyNotSupported\":<value>} - the code is never written as the key.",
                CompliantSql: """
                    CREATE TABLE dbo.Setting (Code CHAR(3) NOT NULL PRIMARY KEY, Val INT NOT NULL);

                    SELECT JSON_OBJECT(CAST(RTRIM(Code) AS VARCHAR(3)): Val RETURNING json) AS Doc FROM dbo.Setting;
                    """,
                CompliantExplanation: "A varchar key is supported, so the code becomes the key of the pair."),
        ]);
}
