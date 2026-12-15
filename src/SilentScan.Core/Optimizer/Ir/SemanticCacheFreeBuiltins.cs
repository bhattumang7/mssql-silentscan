namespace SilentScan.Core.Optimizer.Ir;

internal static class SemanticCacheFreeBuiltins
{
    private const string Raw =
        "abs;acos;app_name;approx_count_distinct_compress;approx_count_distinct_convert;" +
        "approx_count_distinct_merge_sketches;approx_heavy_hitter_merge_sketches;approx_percentile_convert_cont;" +
        "approx_percentile_convert_disc;approx_percentile_merge_sketches;ascii;asin;assemblyproperty;asymkey_id;" +
        "asymkeyproperty;at_time_zone;atan;atn2;audit_action_property;base64_decode;base64_encode;batchbitmapprobe;" +
        "bcpcollationname;binary_checksum;bit_count;bit_length;bitmapprobe;bmktopage;build_basic_histogram;" +
        "build_histogram;build_histogram_for_new_ahh;buildresparsevector;cache_streaming_stats_sketches_and_sample;" +
        "cardinality_estimate;cast;ceiling;cert_id;certencoded;certpfx;certprivatekey;certproperty;" +
        "change_tracking_cleanup_version;change_tracking_hardened_cleanup_version;change_tracking_is_column_in_mask;" +
        "change_tracking_max_cleanup_version;change_tracking_min_valid_version;char;charindex;check_object_id;checksum;" +
        "choose;col_length;col_name;collate;collationname;collationproperty;collationpropertyfromid;columnproperty;" +
        "columnpropertyex;columnpropertyparallel;columns_updated;colv_80_to_90;colv_90_to_80;compress;compressnumeric;" +
        "concat;concat_ws;connectionproperty;containedag_visible_db_id;containerid;contains;containstablerank;" +
        "context_info;contextfromdiagnosticlog;convert;convert_cm_sketch_and_sample_to_blob;convertfulltextkeyr4;" +
        "convertfulltextkeyr8;convertsesvtoresv;convertsvtoxml;cos;cot;crc;current_request_id;current_timezone;" +
        "current_timezone_id;current_transaction_id;cursor_status;cursorqueryswitch;database_principal_id;" +
        "databaseproperty;databasepropertyex;datalength;datamask;date_bucket;dateadd;datediff;datediff_big;" +
        "datefromparts;datename;datepart;datetime2fromparts;datetimefromparts;datetimeoffsetfromparts;datetrunc;day;" +
        "dayname;dayofmonth;dayofweek;dayofyear;db_id;db_name;dbccbinaryequal;dbccbinaryequallegacylob;dbprop;" +
        "decompress;decryptbyasymkey;decryptbycert;decryptbykey;decryptbykeyautoasymkey;decryptbykeyautocert;" +
        "decryptbypassphrase;default_domain;degrees;difference;diskannprune;distributedbitmapprobe;edge_id_from_parts;" +
        "edit_distance;edit_distance_similarity;encode_pq_vector;encryptbyasymkey;encryptbycert;encryptbykey;" +
        "encryptbypassphrase;encryptedtypelength;engineedition;entity_id;entity_name;entitypropertyex;eomonth;" +
        "error_line;error_message;error_number;error_procedure;error_severity;error_state;eventdata;exp;extract;" +
        "federation_filtering_value;federation_key_value;feedback_data_json;fetch_range;fetch_status;file_id;file_idex;" +
        "file_name;filegroup_id;filegroup_name;filegroupproperty;fileproperty;filepropertybyid;filepropertyex;" +
        "filepropertyexbyid;filestreamrename;filetable_check_valid_attributes;filetable_filename_matches;" +
        "filetable_lock_all_descendants;filetable_parents_are_directories;filetablerootpath;floor;format;formatmessage;" +
        "freetexttablerank;fulltext_display_term;fulltextcatalogproperty;fulltextserviceproperty;gendbnamefrompath;" +
        "geographydeserializevalidate;geographylat;geographylong;geographymakevalid;geographynulloninvalid;" +
        "geographypoint;geographystasbinary;geographystasbinaryzm;geographystbuffer;geographystcontains;" +
        "geographystdistance;geographystequals;geographystgeomcollfromwkb;geographystgeomfromwkb;geographystintersects;" +
        "geographystisvalid;geographystlinefromwkb;geographystmlinefromwkb;geographystmpointfromwkb;" +
        "geographystmpolyfromwkb;geographystpointfromwkb;geographystpointn;geographystpolyfromwkb;geographystwithin;" +
        "geometrydeserializevalidate;geometrymakevalid;geometrynulloninvalid;geometrypoint;geometrysimplebuffer;" +
        "geometrysinglesidereduce;geometrystasbinary;geometrystboundary;geometrystbuffer;geometrystcentroid;" +
        "geometrystcontains;geometrystdistance;geometrystenvelope;geometrystequals;geometrystgeomcollfromwkb;" +
        "geometrystgeomfromwkb;geometrystintersects;geometrystisvalid;geometrystlinefromwkb;geometrystmlinefromwkb;" +
        "geometrystmpointfromwkb;geometrystmpolyfromwkb;geometrystpointfromwkb;geometrystpointn;geometrystpolyfromwkb;" +
        "geometrystrelate;geometrystwithin;geometrystx;geometrysty;get_bit;get_publickey_token_from_file;get_sid;" +
        "getancestor;getancestorforspatialbinary;getansinull;getattributeid;getattributelimit;getchecksum;" +
        "getcommandname;getdbxdesidforledger;getdbxdesidforledgernocache;getdefault;getdescendantlimit;" +
        "getdescendantlimitforspatialbinary;getfileextension;getfilenamespacepath;getgifromnid;gethkoldesttxtemporalts;" +
        "getimage;getmaxversion;getntext;getnumericlsn;getobjectledgerhash;getparent;getpathlocator;" +
        "getremotedataarchivebatchid;getreplpeerversion;getsecurablename;getsparsecolumnvalue;getsubsecurablename;" +
        "getsystemassemblybytes;gettext;geturifromnid;graph_id_from_edge_id;graph_id_from_internal_graph_data;" +
        "graph_id_from_node_id;greatest;has_access;has_dbaccess;has_external_policy_actions_by_name;has_perms_by_id;" +
        "has_perms_by_name;hashbytes;hashwithmod;host_id;host_name;hour;hsnamedreplica_visible_db_id;ident_current;" +
        "ident_incr;ident_seed;identityproperty;iif;index_col;indexkey_property;indexproperty;integertoordpath;" +
        "internal_graph_data_from_edge_id;internal_graph_data_from_node_id;internal_graph_data_from_parts;" +
        "intersectbitmaps;is_member;is_objectsigned;is_rolemember;is_srvrolemember;isancestorof;isautofetch;isdate;" +
        "isfilenamevalid;isfipsalgorithmmodeenabled;isjson;isnull;isnumeric;ispaluser;jaro_winkler_distance;" +
        "jaro_winkler_similarity;json_array;json_arrayagg;json_contains;json_inplace_modify;json_merge_patch;" +
        "json_modify;json_object;json_objectagg;json_path_exists;json_query;json_value;key_guid;key_id;least;" +
        "ledgerhash;left;left_shift;len;like;likerangeend;likerangeinfo;likerangestart;lineage_80_to_90;" +
        "lineage_90_to_80;linkedserverproperty;log;log10;loginproperty;lookup;lower;ltrim;manufactureconstructordpath;" +
        "manufacturesubnodeordpath;mergesparsevector;merkle_tree_finalize;min_active_rowversion;minute;" +
        "mock_statistics_generator;mod;month;monthname;nchar;newfilestreamvalue;node_id_from_parts;nt_client;" +
        "nvarchartoutf8;object_definition;object_id;object_id_from_edge_id;object_id_from_internal_graph_data;" +
        "object_id_from_node_id;object_name;object_schema_name;objectproperty;objectpropertyex;objidupdate;" +
        "octet_length;odbcprec;odbcscale;original_db_name;original_login;parse;parse_bigint;parse_date;parse_datetime;" +
        "parse_datetime2;parse_datetimeoffset;parse_float;parse_int;parse_money;parse_numeric;parse_real;" +
        "parse_smalldate;parse_smallint;parse_smallmoney;parse_time;parse_tinyint;parsename;partialdiffupdate;" +
        "partialupdate;partition_id;pathname;patindex;permission_name;permissions;physicalpathname;pi;platform;power;" +
        "pq_vector_distance;precompute_pivot_distances;predicate_range;probe;program_name;publishingservername;" +
        "pwdcompare;pwdencrypt;qngetcookie;qngetssbinstance;qngetssbservice;qngettimeout;quarter;quotename;radians;" +
        "raiseifnullinsert;raiseifnullupdate;rangepartition;rangepartitionnew;regexp_count;regexp_instr;regexp_like;" +
        "regexp_like_range_end;regexp_like_range_info;regexp_like_range_start;regexp_replace;regexp_substr;" +
        "remap_system_file_lname;remapbits;repl_sys_db_visible;replace;replicate;replnick_90_to_80;" +
        "replnickarray_80_to_90;replnickarray_90_to_80;retrievedbreplicastate;reverse;right;right_shift;round;" +
        "rowcount_big;rtrim;safe_cleanup_version;schema_id;schema_name;scope_identity;second;serverproperty;" +
        "session_context;session_id;sessionproperty;set_bit;setgraphidentity;shift;showplanxmldecompress;" +
        "showplanxmlfindattribute;sid_binary;sign;signbyasymkey;signbycert;sin;smalldatetimefromparts;soundex;space;" +
        "sql_variant_property;sqrt;square;sridmatch;statmaninit;statmanmergeinit;statmanmergestep;statmanstep;" +
        "stats_date;stats_ver_current;str;streamingstatmaninit;streamingstatmanstep;string_escape;stringtocurs;" +
        "stringtovarbinary;stuff;substring;suser_id;suser_name;suser_oid;suser_sid;suser_sname;switchoffset;" +
        "symkeyproperty;sys_db_visible_polaris;sysconv;sysmaxdatetime;tan;tertiary_weights;textptr;textvalid;" +
        "timefromparts;timestampadd;timestampdiff;todatetimeoffset;translate;trigger_nestlevel;trim;trim_path;try_cast;" +
        "try_parse;tsequal;type_id;type_name;typeproperty;typepropertyex;uncompress;unicode;unistr;update;" +
        "update_concurrency;updatecolvbm;updatelineage;upper;user_id;user_name;user_oid;user_sid;utf8len;utf8lencs;" +
        "utf8substring;utf8substringcs;utf8tonvarchar;validateudtbytes;validateudtsqlgeography;validateudtsqlgeometry;" +
        "vector_distance;vector_norm;vector_normalize;vectorcombineavgs;vectorconvertavg;vectorproperty;" +
        "verifysignedbyasymkey;verifysignedbycert;version;visible_db_id;week;x_iopbuildswitch;xact_state;" +
        "xml_schema_namespace;xsd_cast;xsd_cast_to_maybe_large;xsd_cast_to_maybe_large_bin;xsd_compare_as_strings;" +
        "xsd_node_instance_of;xsd_treat_as;xsdqnameconstruct;xsdqnamesplit;xtypetotds;year;";

    private static readonly HashSet<string> Names = new(
        Raw.Split(';', StringSplitOptions.RemoveEmptyEntries),
        StringComparer.OrdinalIgnoreCase);

    internal static bool Contains(string functionName) => Names.Contains(functionName);
}
