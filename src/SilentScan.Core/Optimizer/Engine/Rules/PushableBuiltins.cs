namespace SilentScan.Core.Optimizer.Engine.Rules;

internal static class PushableBuiltins
{
    private const string Raw =
        "checksum;hashwithmod;LikeRangeEnd;RegExp_Like_Range_End;remapbits;LikeRangeStart;" +
        "RegExp_Like_Range_Start;isnull;LikeRangeInfo;RegExp_Like_Range_Info;sysconv;convert;Lookup;cast;" +
        "try_cast;binary_checksum;crc;APPROX_PERCENTILE_CONVERT_CONT;APPROX_PERCENTILE_CONVERT_DISC;" +
        "APPROX_PERCENTILE_MERGE_SKETCHES;APPROX_COUNT_DISTINCT_CONVERT;APPROX_COUNT_DISTINCT_COMPRESS;" +
        "isnumeric;@@total_read;todatetimeoffset;error_severity;asin;stuff;rtrim;@@microsoftversion;" +
        "@@total_write;atn2;ltrim;radians;atan;dateadd;datetrunc;change_tracking_current_version;" +
        "bcpcollationname;log;@@lock_timeout;datediff;at_time_zone;datediff_big;@@fetch_status;quotename;" +
        "@@max_precision;@@remserver;@@servername;@@rowcount;ceiling;upper;@@timeticks;@@nestlevel;" +
        "tertiary_weights;@@options;getdescendantlimit;getparent;@@language;round;" +
        "getdescendantlimitforspatialbinary;@@identity;get_publickey_token_from_file;@@error;ascii;" +
        "xact_state;datepart;tan;integertoordpath;@@procid;uncompress;sign;stringtovarbinary;Shift;len;" +
        "manufacturesubnodeordpath;charindex;odbcscale;right;fulltext_display_term;space;rand;abs;" +
        "@@total_errors;square;@@connections;odbcprec;GetDbXdesId;collationname;" +
        "change_tracking_is_column_in_mask;reverse;degrees;getancestor;@@cursor_rows;@@trancount;" +
        "error_number;unicode;floor;@@servicename;char;log10;GetReplPeerVersion;@@version;error_message;" +
        "lower;@@max_connections;cot;@@spid;soundex;sin;scope_identity;switchoffset;BmkToPage;@@langid;" +
        "xtypetotds;replace;difference;isancestorof;replicate;@@textsize;containstablerank;nchar;left;" +
        "platform;cos;current_request_id;power;patindex;error_procedure;str;@@datefirst;exp;sqrt;" +
        "rowcount_big;substring;like;manufactureconstructordpath;RaiseError;getancestorforspatialbinary;acos;" +
        "getattributelimit;pi;freetexttablerank;error_state;error_line;change_tracking_max_cleanup_version;" +
        "partition_id;getfileextension;isfilenamevalid;filetable_parents_are_directories;" +
        "filetable_lock_all_descendants;filetable_check_valid_attributes;filetable_filename_matches;eomonth;" +
        "getattributeid;trim_path;DataMask;unistr;isjson;json_value;json_query;json_modify;json_contains;" +
        "string_escape;Compress;Decompress;EncryptedTypeLength;Trim;edit_distance;edit_distance_similarity;" +
        "jaro_winkler_distance;jaro_winkler_similarity;translate;object_id_from_internal_graph_data;" +
        "graph_id_from_internal_graph_data;internal_graph_data_from_parts;Utf8ToNvarchar;Utf8SubString;" +
        "Utf8SubStringCS;Utf8Len;Utf8LenCS;NvarcharToUtf8;remap_system_file_lname;current_timezone;" +
        "current_timezone_id;Date_Bucket;GetDbXdesIdForLedger;GetDbXdesIdForLedgerNoCache;greatest;least;" +
        "json_path_exists;json_array;json_arrayagg;vector_norm;vector_normalize;VectorConvertAvg;" +
        "VectorCombineAvgs;pq_vector_distance;json_object;json_objectagg;bit_count;left_shift;right_shift;" +
        "get_bit;set_bit;base64_encode;base64_decode;json_merge_patch;ai_generate_embeddings;regexp_count;" +
        "regexp_like;regexp_replace;regexp_substr;regexp_instr;";

    private static readonly HashSet<string> Names = new(
        Raw.Split(';', StringSplitOptions.RemoveEmptyEntries),
        StringComparer.OrdinalIgnoreCase);

    internal static bool Contains(string functionName) =>
        Names.Contains(string.Equals(functionName, "AT TIME ZONE", StringComparison.OrdinalIgnoreCase) ? "at_time_zone" : functionName);
}
