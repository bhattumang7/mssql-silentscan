namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class Batch4BuiltinsAndSemanticsDocs
{
    public static RuleDocContent UnpivotDropsNullRows { get; } = new(
        WhyItMatters: """
            UNPIVOT unconditionally wraps the unpivoted output in an IS NOT NULL filter, silently dropping every row
            where the unpivoted source columns are NULL.
            """,
        HowToFixIt: "Use CROSS APPLY (VALUES ...) when rows with NULL values must be preserved.",
        Examples:
        [
            new RuleDocExample(
                Title: "UNPIVOT drops NULL columns",
                NoncompliantSql: "SELECT Id, Metric, Val FROM dbo.Stats UNPIVOT (Val FOR Metric IN (A, B)) u;",
                NoncompliantExplanation: "Any row where A or B is NULL has that pair silently dropped.",
                CompliantSql: "SELECT s.Id, v.Metric, v.Val FROM dbo.Stats s CROSS APPLY (VALUES ('A', s.A), ('B', s.B)) v(Metric, Val);",
                CompliantExplanation: "CROSS APPLY VALUES preserves NULL rows."),
        ]);

    public static RuleDocContent ForXmlMissingType { get; } = new(
        WhyItMatters: """
            FOR XML without the TYPE directive returns NVARCHAR(MAX) rather than XML, causing silent XML entity-encoding
            (<, >, &) in string concatenation idioms and double-encoding when nested inside another FOR XML query.
            """,
        HowToFixIt: "Add , TYPE to FOR XML (and extract text with .value('.', 'NVARCHAR(MAX)') for string concatenation).",
        Examples:
        [
            new RuleDocExample(
                Title: "FOR XML PATH without TYPE entity-encodes text",
                NoncompliantSql: "SELECT STUFF((SELECT ',' + Name FROM dbo.T FOR XML PATH('')), 1, 1, '');",
                NoncompliantExplanation: "Characters such as '&' and '<' are silently returned as '&amp;' and '&lt;'.",
                CompliantSql: "SELECT STUFF((SELECT ',' + Name FROM dbo.T FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '');",
                CompliantExplanation: "Using TYPE and .value(...) decodes XML entities back to plain text."),
        ]);

    public static RuleDocContent ProductDecimalScaleNarrowed { get; } = new(
        WhyItMatters: """
            PRODUCT() on a DECIMAL(p, s) or NUMERIC(p, s) input with scale s > 6 converts every input row and the
            output to scale 6 before multiplying, silently rounding digits past the 6th decimal place.
            """,
        HowToFixIt: "Cast inputs to FLOAT when wide fractional dynamic range is needed, or rescale before calling PRODUCT().",
        Examples:
        [
            new RuleDocExample(
                Title: "PRODUCT rounds decimal scale > 6",
                NoncompliantSql: "SELECT PRODUCT(Rate) FROM dbo.Factors;",
                NoncompliantExplanation: "When Rate is DECIMAL(18, 10), every value is rounded to scale 6 before multiplying.",
                CompliantSql: "SELECT PRODUCT(CAST(Rate AS FLOAT)) FROM dbo.Factors;",
                CompliantExplanation: "FLOAT preserves fractional precision beyond 6 decimal places."),
        ]);

    public static RuleDocContent VectorPropertyUnknownName { get; } = new(
        WhyItMatters: """
            VECTORPROPERTY(vec, prop) accepts only 'BaseType' and 'Dimensions' (after trimming trailing spaces). Any other
            string, leading space, or empty value silently returns NULL without raising an error.
            """,
        HowToFixIt: "Pass 'BaseType' or 'Dimensions' as the second argument to VECTORPROPERTY.",
        Examples:
        [
            new RuleDocExample(
                Title: "Unknown VECTORPROPERTY key returns NULL",
                NoncompliantSql: "SELECT VECTORPROPERTY(V, 'Dimension') FROM dbo.Embeddings;",
                NoncompliantExplanation: "'Dimension' (singular) silently returns NULL instead of raising an error.",
                CompliantSql: "SELECT VECTORPROPERTY(V, 'Dimensions') FROM dbo.Embeddings;",
                CompliantExplanation: "'Dimensions' returns the vector's dimension count."),
        ]);

    public static RuleDocContent GenerateSeriesEmptyRange { get; } = new(
        WhyItMatters: """
            GENERATE_SERIES returns 0 rows silently when any argument is NULL, when the step sign opposes start..stop, or
            when step is omitted on a descending TINYINT range (because unsigned TINYINT defaults step to +1 instead of -1).
            """,
        HowToFixIt: "Provide an explicit step matching the direction, or cast TINYINT bounds to INT for descending series.",
        Examples:
        [
            new RuleDocExample(
                Title: "Descending TINYINT series without step yields 0 rows",
                NoncompliantSql: "SELECT value FROM GENERATE_SERIES(CAST(10 AS TINYINT), CAST(1 AS TINYINT));",
                NoncompliantExplanation: "Default step is +1 for unsigned TINYINT, so 0 rows are returned.",
                CompliantSql: "SELECT value FROM GENERATE_SERIES(10, 1, -1);",
                CompliantExplanation: "Signed INT bounds with step -1 return 10 down to 1."),
        ]);

    public static RuleDocContent GenerateSeriesFixedEstimateBelow170 { get; } = new(
        WhyItMatters: """
            Below database compatibility level 170, GENERATE_SERIES with parameter arguments skips parameter sniffing and
            uses a fixed 50-row cardinality estimate, which can skew join and memory-grant choices.
            """,
        HowToFixIt: "Use compatibility level 170+ where parameters are sniffed, or add OPTION (RECOMPILE).",
        Examples:
        [
            new RuleDocExample(
                Title: "Parameterized GENERATE_SERIES below compat 170",
                NoncompliantSql: "CREATE PROCEDURE dbo.P @n INT AS SELECT value FROM GENERATE_SERIES(1, @n);",
                NoncompliantExplanation: "At compat 160 the optimizer estimates 50 rows regardless of @n.",
                CompliantSql: "CREATE PROCEDURE dbo.P @n INT AS SELECT value FROM GENERATE_SERIES(1, @n) OPTION (RECOMPILE);",
                CompliantExplanation: "OPTION (RECOMPILE) allows folding the actual runtime bound."),
        ]);

    public static RuleDocContent DateBucketUtcOrNullOrigin { get; } = new(
        WhyItMatters: """
            DATE_BUCKET on DATETIMEOFFSET computes bucket boundaries in UTC instants (default origin 1900-01-01 +00:00)
            and restores the input's offset, and a NULL 4th origin argument silently falls back to the default origin
            instead of returning NULL.
            """,
        HowToFixIt: "Cast DATETIMEOFFSET to DATETIME2 for local-clock bucketing, and pass a non-NULL explicit origin.",
        Examples:
        [
            new RuleDocExample(
                Title: "DATE_BUCKET with NULL origin falls back to default",
                NoncompliantSql: "SELECT DATE_BUCKET(day, 1, SYSDATETIMEOFFSET(), NULL);",
                NoncompliantExplanation: "A NULL origin is silently replaced by 1900-01-01 +00:00 and buckets in UTC.",
                CompliantSql: "SELECT DATE_BUCKET(day, 1, CAST(SYSDATETIMEOFFSET() AS DATETIME2));",
                CompliantExplanation: "Casting to DATETIME2 buckets on local midnight without a NULL origin."),
        ]);

    public static RuleDocContent JsonObjectAggDuplicateKey { get; } = new(
        WhyItMatters: """
            JSON_OBJECTAGG does not deduplicate duplicate key expressions: with RETURNING JSON only the first value
            survives in plan-dependent order, and as NVARCHAR(MAX) duplicate keys are emitted into the JSON text.
            """,
        HowToFixIt: "Aggregate or deduplicate keys before calling JSON_OBJECTAGG, or use a unique key column.",
        Examples:
        [
            new RuleDocExample(
                Title: "JSON_OBJECTAGG with non-unique keys",
                NoncompliantSql: "SELECT JSON_OBJECTAGG(Category : Name) FROM dbo.Items;",
                NoncompliantExplanation: "Duplicate Category values produce duplicate keys in plan-dependent order.",
                CompliantSql: "SELECT JSON_OBJECTAGG(Id : Name) FROM dbo.Items;",
                CompliantExplanation: "Keying by a unique column avoids duplicate JSON keys."),
        ]);

    public static RuleDocContent DifferenceUsesLegacySoundex { get; } = new(
        WhyItMatters: """
            Even at compatibility level 110 and above where SOUNDEX() uses the updated algorithm, DIFFERENCE() still calls
            the legacy pre-110 SOUNDEX function internally, so DIFFERENCE(a, b) can silently disagree with SOUNDEX(a) = SOUNDEX(b).
            """,
        HowToFixIt: "Compare SOUNDEX(a) and SOUNDEX(b) directly when modern SOUNDEX semantics are expected.",
        Examples:
        [
            new RuleDocExample(
                Title: "DIFFERENCE ignores modern SOUNDEX rules",
                NoncompliantSql: "SELECT DIFFERENCE('Ashcraft', 'Ashcroft');",
                NoncompliantExplanation: "DIFFERENCE uses pre-110 SOUNDEX even at compat 110+.",
                CompliantSql: "SELECT CASE WHEN SOUNDEX('Ashcraft') = SOUNDEX('Ashcroft') THEN 4 ELSE 0 END;",
                CompliantExplanation: "Calling SOUNDEX directly uses the compatibility-level-appropriate algorithm."),
        ]);

    public static RuleDocContent DateTimeFromPartsMsRounding { get; } = new(
        WhyItMatters: """
            DATETIMEFROMPARTS rounds milliseconds to 1/300-second DATETIME ticks (0, 3, or 7 ms), and 23:59:59.999
            silently rolls over to 00:00:00.000 of the next day.
            """,
        HowToFixIt: "Use DATETIME2FROMPARTS when exact millisecond precision or no midnight rollover is required.",
        Examples:
        [
            new RuleDocExample(
                Title: "DATETIMEFROMPARTS rounds milliseconds",
                NoncompliantSql: "SELECT DATETIMEFROMPARTS(2024, 1, 1, 23, 59, 59, 999);",
                NoncompliantExplanation: "Silently rounds up to 2024-01-02 00:00:00.000.",
                CompliantSql: "SELECT DATETIME2FROMPARTS(2024, 1, 1, 23, 59, 59, 999, 3);",
                CompliantExplanation: "DATETIME2FROMPARTS preserves exact millisecond values."),
        ]);

    public static RuleDocContent DateNameLanguageDependent { get; } = new(
        WhyItMatters: """
            DATENAME(month, d) and DATENAME(weekday, d) return localized names based on the session's SET LANGUAGE,
            which can silently break string comparisons or formatting under non-English sessions.
            """,
        HowToFixIt: "Use FORMAT(d, 'MMMM', 'en-US') with an explicit culture or DATEPART() numeric codes.",
        Examples:
        [
            new RuleDocExample(
                Title: "DATENAME(weekday) depends on session language",
                NoncompliantSql: "SELECT Id FROM dbo.Events WHERE DATENAME(weekday, CreatedAt) = 'Monday';",
                NoncompliantExplanation: "Fails silently for sessions whose default language is not English.",
                CompliantSql: "SELECT Id FROM dbo.Events WHERE FORMAT(CreatedAt, 'dddd', 'en-US') = 'Monday';",
                CompliantExplanation: "Explicit culture in FORMAT is independent of session language."),
        ]);

    public static RuleDocContent ReverseSplitsSurrogates { get; } = new(
        WhyItMatters: """
            REVERSE() on NVARCHAR/NCHAR without a supplementary-character (_SC) collation reverses 16-bit code units
            individually, splitting UTF-16 surrogate pairs (supplementary characters) into invalid unpaired surrogates.
            """,
        HowToFixIt: "Collate the NVARCHAR value with an _SC collation (or use UTF-8 VARCHAR) before calling REVERSE.",
        Examples:
        [
            new RuleDocExample(
                Title: "REVERSE splits surrogate pairs without _SC",
                NoncompliantSql: "SELECT REVERSE(N'😀a');",
                NoncompliantExplanation: "Without an _SC collation, the surrogate pair is reversed into invalid code units.",
                CompliantSql: "SELECT REVERSE(N'😀a' COLLATE Latin1_General_100_CI_AS_SC);",
                CompliantExplanation: "An _SC collation keeps each surrogate pair intact."),
        ]);

    public static RuleDocContent FuzzyMatchCollationBlind { get; } = new(
        WhyItMatters: """
            EDIT_DISTANCE, EDIT_DISTANCE_SIMILARITY, JARO_WINKLER_DISTANCE, and JARO_WINKLER_SIMILARITY compare raw
            code units without collation rules, treating case and accent differences as mismatches even on _CI_ / _AI_ columns.
            """,
        HowToFixIt: "Normalize case with LOWER()/UPPER() before calling EDIT_DISTANCE* or JARO_WINKLER*.",
        Examples:
        [
            new RuleDocExample(
                Title: "EDIT_DISTANCE is case-sensitive on CI columns",
                NoncompliantSql: "SELECT EDIT_DISTANCE(Name, 'Alice') FROM dbo.Users;",
                NoncompliantExplanation: "'alice' and 'Alice' have distance 1 even on a CI collation.",
                CompliantSql: "SELECT EDIT_DISTANCE(LOWER(Name), LOWER('Alice')) FROM dbo.Users;",
                CompliantExplanation: "Explicit LOWER() normalizes case before scoring."),
        ]);

    public static RuleDocContent FloatLiteralUnderflow { get; } = new(
        WhyItMatters: """
            Floating-point literals smaller in magnitude than IEEE-754 DBL_MIN (~2.225e-308) emit a severity-10 warning
            and are silently flushed to 0.0.
            """,
        HowToFixIt: "Avoid subnormal scientific-notation literals or scale values before computation.",
        Examples:
        [
            new RuleDocExample(
                Title: "Subnormal float literal flushed to 0",
                NoncompliantSql: "SELECT 1e-315;",
                NoncompliantExplanation: "Silently evaluates to 0.0.",
                CompliantSql: "SELECT 1e-300;",
                CompliantExplanation: "Normalized doubles remain non-zero."),
        ]);

    public static RuleDocContent TryParseAndFormatPitfalls { get; } = new(
        WhyItMatters: """
            TRY_PARSE to FLOAT/REAL uses NumberStyles.Float (disallowing thousands separators and returning NULL on '1,234.56'),
            TRY_PARSE to DECIMAL counts trailing zeros toward the 38-digit limit (returning NULL), PARSE/TRY_PARSE converts
            explicit offsets to the host OS timezone, FORMAT truncates at 4000 characters and treats precision >= 100 as custom
            formats, and COMPRESS('') returns 0x.
            """,
        HowToFixIt: "Use TRY_CAST/TRY_CONVERT for standard numeric/ISO strings, keep FORMAT outputs <= 4000 chars and precision < 100, and guard empty inputs to COMPRESS.",
        Examples:
        [
            new RuleDocExample(
                Title: "TRY_PARSE rejects grouped numbers for FLOAT",
                NoncompliantSql: "SELECT TRY_PARSE('1,234.56' AS FLOAT USING 'en-US');",
                NoncompliantExplanation: "Silently returns NULL because NumberStyles.Float omits AllowThousands.",
                CompliantSql: "SELECT TRY_PARSE('1,234.56' AS DECIMAL(18, 2) USING 'en-US');",
                CompliantExplanation: "DECIMAL parsing uses NumberStyles.Number and succeeds."),
        ]);

    public static RuleDocContent SpatialPrecisionAndNoOp { get; } = new(
        WhyItMatters: """
            geography.STBuffer/BufferWithTolerance/BufferWithCurves silently becomes a no-op when |distance| <= semiMinorAxis * 1e-9
            (~6.36 mm on WGS84), BufferWithTolerance clamps tolerance to 0.001 * |distance|, and geometry.STEnvelope() pads
            degenerate and curved bounds by 1e-8 / 1e-6.
            """,
        HowToFixIt: "Use buffer distances larger than 1e-9 * semiMinorAxis and tolerances >= 0.001 * |distance|, and avoid exact point equality on STEnvelope().",
        Examples:
        [
            new RuleDocExample(
                Title: "Sub-centimeter geography buffer is a silent no-op",
                NoncompliantSql: "SELECT geography::Point(0, 0, 4326).STBuffer(0.005);",
                NoncompliantExplanation: "Returns POINT (0 0) instead of a Polygon because 0.005 <= 0.00635675 m.",
                CompliantSql: "SELECT geography::Point(0, 0, 4326).STBuffer(0.01);",
                CompliantExplanation: "Distances above ~6.36 mm produce the expected buffered Polygon."),
        ]);
}
