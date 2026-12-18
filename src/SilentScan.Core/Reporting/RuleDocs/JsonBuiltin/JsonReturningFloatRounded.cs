using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.JsonBuiltin;

internal static class JsonReturningFloatRounded
{
    public static string RuleId => SarifRuleCatalog.JsonReturningFloatRoundedRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The json type keeps numbers in a fixed format. When JSON_OBJECT, JSON_ARRAY,
            JSON_OBJECTAGG or JSON_ARRAYAGG is asked to RETURNING json, when JSON_MODIFY updates a
            json-typed target, or when a vector is cast or converted to json, a float, real, or
            vector element is converted to numeric(38,10) on the way in. Fractional digits past the
            tenth are rounded away: 1.123456789012345 is stored as 1.1234567890, and
            0.0000000000123 is stored as 0.0000000000. A magnitude of 1e28 or more does not fit
            and raises an overflow error. Building text without RETURNING json or targeting a text
            type writes the float as text, with every digit it holds.

            Nothing in the call or in the later reads reports the change, so measurements, rates and
            scientific values that were exact in the float column come back rounded from the json
            document.

            Whether a stored value loses digits depends on the data in the column: a float that
            holds whole numbers or short fractions is stored unchanged, one that holds results of
            division or very small values is not. A development database cannot show which one
            production holds, so the finding is reported at medium confidence.
            """,
        HowToFixIt: """
            Pass the value as a decimal with the scale the data needs, or as a string, or build the
            text without RETURNING json and convert it once the loss no longer matters.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A float measurement written into a json value",
                NoncompliantSql: """
                    CREATE TABLE dbo.Reading (Id INT NOT NULL PRIMARY KEY, Level FLOAT NOT NULL);

                    SELECT JSON_OBJECT('level': Level RETURNING json) AS Doc FROM dbo.Reading;
                    """,
                NoncompliantExplanation: "A Level of 0.000000000012345 is stored as 0.0000000000 in the json value, and a Level of 1e30 fails with an overflow error.",
                CompliantSql: """
                    CREATE TABLE dbo.Reading (Id INT NOT NULL PRIMARY KEY, Level FLOAT NOT NULL);

                    SELECT JSON_OBJECT('level': CAST(Level AS DECIMAL(38,18)) RETURNING json) AS Doc FROM dbo.Reading;
                    """,
                CompliantExplanation: "The decimal keeps the scale the column needs, so the json value holds the digits that were written."),
        ]);
}
