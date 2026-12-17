namespace SilentScan.Core.Catalog;

internal static class SystemProcedureShadowing
{
    internal static readonly HashSet<string> EngineSuppliedProcedureNames = new(StringComparer.OrdinalIgnoreCase)
    {
            "sp_xml_preparedocument", "sp_xml_removedocument", "sp_rename", "sp_getapplock", "sp_releaseapplock",
            "sp_addumpdevice", "sp_dropdevice", "sp_delete_database_backuphistory", "sp_configure", "sp_recompile",
            "sp_refreshview", "sp_refreshsqlmodule", "sp_updatestats", "sp_who", "sp_who2", "sp_help", "sp_helptext",
            "sp_helpindex", "sp_spaceused", "sp_lock", "sp_depends", "sp_tables", "sp_columns", "sp_stored_procedures",
            "sp_addextendedproperty", "sp_updateextendedproperty", "sp_dropextendedproperty", "sp_bindrule",
            "sp_cursoropen", "sp_cursorfetch", "sp_cursorclose", "sp_prepare", "sp_execute", "sp_unprepare",
            "sp_prepexec", "sp_OACreate", "sp_OAMethod", "sp_OAGetProperty", "sp_OASetProperty", "sp_OADestroy",
            "xp_cmdshell", "xp_regread", "xp_regwrite", "xp_sprintf", "xp_fileexist", "xp_dirtree", "xp_msver",
            "xp_instance_regread", "xp_sscanf", "xp_loginconfig",
        };

    public static bool Shadows(string qualifiedName)
    {
        var parts = qualifiedName.Split('.');
        var name = parts[^1];
        if (!name.StartsWith("sp_", StringComparison.OrdinalIgnoreCase) || !EngineSuppliedProcedureNames.Contains(name))
        {
            return false;
        }

        return parts.Length < 2 || parts[^2].Length == 0 || parts[^2].Equals("dbo", StringComparison.OrdinalIgnoreCase);
    }
}
