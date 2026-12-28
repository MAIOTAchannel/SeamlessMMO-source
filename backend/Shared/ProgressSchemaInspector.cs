using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Seamless.Progress;

/// <summary>DBの定義を読み取って版と一致を検証する。DDLやデータ修復は実行しない。</summary>
internal static class ProgressSchemaInspector
{
    internal static async Task<ProgressSchemaDescriptor?> ReadRuntimeDescriptorAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        try
        {
            await using var state = new NpgsqlCommand("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;", connection, transaction);
            return await state.ExecuteScalarAsync(ct) switch { 6 => ProgressCanonicalSchema.V6, 7 => ProgressCanonicalSchema.V7, _ => null };
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidCastException) { return null; }
    }

    internal static Task<bool> ValidateAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct) =>
        ValidateAsync(connection, transaction, ProgressCanonicalSchema.V1, ct);

    internal static async Task<bool> ValidateAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, ProgressSchemaDescriptor descriptor, CancellationToken ct)
    {
        try
        {
            if (transaction is null)
            {
                await using NpgsqlTransaction read = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
                await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY;", connection, read))
                    await readOnly.ExecuteNonQueryAsync(ct);
                bool result = await ValidateAsync(connection, read, descriptor, ct);
                await read.RollbackAsync(ct);
                return result;
            }
            if (connection.PostgreSqlVersion.Major != 16) return false;
            await using (var searchPath = new NpgsqlCommand("SET LOCAL search_path = pg_catalog;", connection, transaction))
                await searchPath.ExecuteNonQueryAsync(ct);
            if (await HasUnexpectedObjectsAsync(connection, transaction, ct)) return false;
            await using (var state = new NpgsqlCommand("SELECT schema_version,schema_fingerprint,postgres_major FROM trade_proof.progress_schema_state WHERE id=1;", connection, transaction))
            {
                await using NpgsqlDataReader reader = await state.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct) || reader.GetInt32(0) != descriptor.Version ||
                    reader.GetString(1) != descriptor.ExpectedFingerprint || reader.GetInt32(2) != 16) return false;
            }
            return await ValidateDefinitionAsync(connection, transaction, descriptor, ct);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidCastException or FormatException) { return false; }
    }

    internal static Task<string> FingerprintAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct) =>
        FingerprintAsync(connection, transaction, ProgressCanonicalSchema.V1, ct);

    internal static async Task<string> FingerprintAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, ProgressSchemaDescriptor descriptor, CancellationToken ct)
    {
        if (transaction is null)
        {
            await using NpgsqlTransaction read = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY;", connection, read))
                await readOnly.ExecuteNonQueryAsync(ct);
            string result = await FingerprintAsync(connection, read, descriptor, ct);
            await read.RollbackAsync(ct);
            return result;
        }
        await using (var searchPath = new NpgsqlCommand("SET LOCAL search_path = pg_catalog;", connection, transaction))
            await searchPath.ExecuteNonQueryAsync(ct);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, "progress-postgresql16-schema-v" + descriptor.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await using var command = new NpgsqlCommand(CatalogSql, connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            for (int column = 0; column < 3; ++column) Append(hash, reader.GetString(column));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static async Task<bool> ValidateDefinitionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, ProgressSchemaDescriptor descriptor, CancellationToken ct)
    {
        try
        {
            if (transaction is null)
            {
                await using NpgsqlTransaction read = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
                await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY;", connection, read))
                    await readOnly.ExecuteNonQueryAsync(ct);
                bool result = await ValidateDefinitionAsync(connection, read, descriptor, ct);
                await read.RollbackAsync(ct);
                return result;
            }
            if (connection.PostgreSqlVersion.Major != 16 || await HasUnexpectedObjectsAsync(connection, transaction, ct)) return false;
            string[] expectedObjects = descriptor.ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!(await ObjectManifestAsync(connection, transaction, ct)).SequenceEqual(expectedObjects, StringComparer.Ordinal)) return false;
            return await FingerprintAsync(connection, transaction, descriptor, ct) == descriptor.ExpectedFingerprint;
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidCastException or FormatException) { return false; }
    }

    internal static async Task<string[]> ObjectManifestAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        if (transaction is null)
        {
            await using NpgsqlTransaction read = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL search_path = pg_catalog;", connection, read))
                await readOnly.ExecuteNonQueryAsync(ct);
            string[] result = await ObjectManifestAsync(connection, read, ct);
            await read.RollbackAsync(ct);
            return result;
        }
        await using (var searchPath = new NpgsqlCommand("SET LOCAL search_path = pg_catalog;", connection, transaction))
            await searchPath.ExecuteNonQueryAsync(ct);
        var names = new List<string>();
        await using var command = new NpgsqlCommand(InventorySql, connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) names.Add(reader.GetString(0));
        return names.ToArray();
    }

    private static void Append(IncrementalHash hash, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    internal static async Task<bool> HasUnexpectedObjectsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct, bool requireEmpty = false)
    {
        if (transaction is null)
        {
            await using NpgsqlTransaction read = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL search_path = pg_catalog;", connection, read))
                await readOnly.ExecuteNonQueryAsync(ct);
            bool result = await HasUnexpectedObjectsAsync(connection, read, ct, requireEmpty);
            await read.RollbackAsync(ct);
            return result;
        }
        await using (var searchPath = new NpgsqlCommand("SET LOCAL search_path = pg_catalog;", connection, transaction))
            await searchPath.ExecuteNonQueryAsync(ct);
        await using var command = new NpgsqlCommand(ExtensionObjectsSql + """
            , user_objects(classid,objid,namespace) AS (
              SELECT 'pg_class'::regclass,c.oid,n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
              UNION ALL SELECT 'pg_proc'::regclass,p.oid,n.nspname FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
              UNION ALL SELECT 'pg_type'::regclass,t.oid,n.nspname FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace
              UNION ALL SELECT 'pg_trigger'::regclass,t.oid,n.nspname FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace
              UNION ALL SELECT 'pg_constraint'::regclass,k.oid,n.nspname FROM pg_constraint k JOIN pg_namespace n ON n.oid=k.connamespace
              UNION ALL SELECT 'pg_rewrite'::regclass,r.oid,n.nspname FROM pg_rewrite r JOIN pg_class c ON c.oid=r.ev_class JOIN pg_namespace n ON n.oid=c.relnamespace
              UNION ALL SELECT 'pg_collation'::regclass,c.oid,n.nspname FROM pg_collation c JOIN pg_namespace n ON n.oid=c.collnamespace
              UNION ALL SELECT 'pg_conversion'::regclass,c.oid,n.nspname FROM pg_conversion c JOIN pg_namespace n ON n.oid=c.connamespace
              UNION ALL SELECT 'pg_operator'::regclass,o.oid,n.nspname FROM pg_operator o JOIN pg_namespace n ON n.oid=o.oprnamespace
              UNION ALL SELECT 'pg_opclass'::regclass,o.oid,n.nspname FROM pg_opclass o JOIN pg_namespace n ON n.oid=o.opcnamespace
              UNION ALL SELECT 'pg_opfamily'::regclass,o.oid,n.nspname FROM pg_opfamily o JOIN pg_namespace n ON n.oid=o.opfnamespace
              UNION ALL SELECT 'pg_statistic_ext'::regclass,s.oid,n.nspname FROM pg_statistic_ext s JOIN pg_namespace n ON n.oid=s.stxnamespace
              UNION ALL SELECT 'pg_ts_config'::regclass,c.oid,n.nspname FROM pg_ts_config c JOIN pg_namespace n ON n.oid=c.cfgnamespace
              UNION ALL SELECT 'pg_ts_dict'::regclass,d.oid,n.nspname FROM pg_ts_dict d JOIN pg_namespace n ON n.oid=d.dictnamespace
              UNION ALL SELECT 'pg_ts_parser'::regclass,p.oid,n.nspname FROM pg_ts_parser p JOIN pg_namespace n ON n.oid=p.prsnamespace
              UNION ALL SELECT 'pg_ts_template'::regclass,t.oid,n.nspname FROM pg_ts_template t JOIN pg_namespace n ON n.oid=t.tmplnamespace
              UNION ALL SELECT 'pg_policy'::regclass,p.oid,n.nspname FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace
              UNION ALL SELECT 'pg_namespace'::regclass,n.oid,n.nspname FROM pg_namespace n WHERE n.nspname NOT IN ('public','trade_proof')
            ) SELECT EXISTS (
              SELECT 1 FROM user_objects o
              WHERE o.namespace NOT IN ('pg_catalog','information_schema') AND left(o.namespace,3)<>'pg_'
                AND (@empty OR o.namespace<>'trade_proof')
                AND NOT EXISTS (SELECT 1 FROM extension_objects e WHERE e.classid=o.classid AND e.objid=o.objid));
            """, connection, transaction);
        command.Parameters.AddWithValue("empty", requireEmpty);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    // Internal FK trigger names contain object OIDs, so their stable key is the constraint/type/function instead.
    private const string ExtensionObjectsSql = """
        WITH RECURSIVE extension_objects(classid,objid) AS (
          SELECT classid,objid FROM pg_depend WHERE deptype='e'
          UNION
          SELECT d.classid,d.objid FROM pg_depend d JOIN extension_objects e ON e.classid=d.refclassid AND e.objid=d.refobjid
          WHERE d.deptype='i' AND (d.classid<>'pg_trigger'::regclass OR
            EXISTS(SELECT 1 FROM pg_trigger t WHERE t.oid=d.objid AND t.tgisinternal)))
        """;

    // Address components are stable across fresh PostgreSQL 16 databases; OIDs are deliberately never persisted.
    // Only direct extension members and their internal children are excluded. Auto/normal/extension-reference
    // dependencies stay visible, so ALTER EXTENSION ADD does not hide later user DDL.
    private const string InventorySql = ExtensionObjectsSql + """
        , inventory(classid,objid,namespace_name) AS (
          SELECT 'pg_class'::regclass,c.oid,n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_proc'::regclass,p.oid,n.nspname FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_type'::regclass,t.oid,n.nspname FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_constraint'::regclass,c.oid,n.nspname FROM pg_constraint c JOIN pg_namespace n ON n.oid=c.connamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_collation'::regclass,c.oid,n.nspname FROM pg_collation c JOIN pg_namespace n ON n.oid=c.collnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_conversion'::regclass,c.oid,n.nspname FROM pg_conversion c JOIN pg_namespace n ON n.oid=c.connamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_operator'::regclass,o.oid,n.nspname FROM pg_operator o JOIN pg_namespace n ON n.oid=o.oprnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_opclass'::regclass,o.oid,n.nspname FROM pg_opclass o JOIN pg_namespace n ON n.oid=o.opcnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_opfamily'::regclass,o.oid,n.nspname FROM pg_opfamily o JOIN pg_namespace n ON n.oid=o.opfnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_statistic_ext'::regclass,s.oid,n.nspname FROM pg_statistic_ext s JOIN pg_namespace n ON n.oid=s.stxnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_ts_config'::regclass,c.oid,n.nspname FROM pg_ts_config c JOIN pg_namespace n ON n.oid=c.cfgnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_ts_dict'::regclass,d.oid,n.nspname FROM pg_ts_dict d JOIN pg_namespace n ON n.oid=d.dictnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_ts_parser'::regclass,p.oid,n.nspname FROM pg_ts_parser p JOIN pg_namespace n ON n.oid=p.prsnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_ts_template'::regclass,t.oid,n.nspname FROM pg_ts_template t JOIN pg_namespace n ON n.oid=t.tmplnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_trigger'::regclass,t.oid,n.nspname FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='trade_proof' AND NOT t.tgisinternal
          UNION ALL SELECT 'pg_rewrite'::regclass,r.oid,n.nspname FROM pg_rewrite r JOIN pg_class c ON c.oid=r.ev_class JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='trade_proof'
          UNION ALL SELECT 'pg_policy'::regclass,p.oid,n.nspname FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='trade_proof'
        ), addressed AS (
          SELECT a.type || '|' || array_to_string(a.object_names,E'\\x1f') || '|' || coalesce(array_to_string(a.object_args,E'\\x1f'),'') AS address
          FROM inventory i CROSS JOIN LATERAL pg_identify_object_as_address(i.classid,i.objid,0) a
          WHERE NOT EXISTS(SELECT 1 FROM extension_objects e WHERE e.classid=i.classid AND e.objid=i.objid)
          UNION ALL SELECT 'inheritance|rejected|' || child.relname || '|' || parent.relname
          FROM pg_inherits h JOIN pg_class child ON child.oid=h.inhrelid JOIN pg_namespace n ON n.oid=child.relnamespace JOIN pg_class parent ON parent.oid=h.inhparent
          WHERE n.nspname='trade_proof'
        ) SELECT address FROM addressed ORDER BY address COLLATE "C";
        """;

    private const string CatalogSql = ExtensionObjectsSql + """
        , canonical_relations AS (
          SELECT c.* FROM pg_class c WHERE NOT EXISTS(SELECT 1 FROM extension_objects e WHERE e.classid='pg_class'::regclass AND e.objid=c.oid)
        ), canonical_functions AS (
          SELECT p.* FROM pg_proc p WHERE NOT EXISTS(SELECT 1 FROM extension_objects e WHERE e.classid='pg_proc'::regclass AND e.objid=p.oid)
        ), canonical_types AS (
          SELECT t.* FROM pg_type t WHERE NOT EXISTS(SELECT 1 FROM extension_objects e WHERE e.classid='pg_type'::regclass AND e.objid=t.oid)
        ), canonical_triggers AS (
          SELECT t.* FROM pg_trigger t WHERE NOT EXISTS(SELECT 1 FROM extension_objects e WHERE e.classid='pg_trigger'::regclass AND e.objid=t.oid)
        ), objects(kind,name,definition) AS (
          SELECT 'type',t.typname,jsonb_build_array(t.typtype,t.typcategory,t.typnotnull,t.typdefault,
            CASE WHEN t.typbasetype=0 THEN NULL ELSE format_type(t.typbasetype,t.typtypmod) END,
            en.nspname,element.typname)::text
          FROM canonical_types t JOIN pg_namespace n ON n.oid=t.typnamespace
          LEFT JOIN pg_type element ON element.oid=t.typelem LEFT JOIN pg_namespace en ON en.oid=element.typnamespace
          WHERE n.nspname='trade_proof'
          UNION ALL
          SELECT 'relation',c.relname,jsonb_build_array(c.relkind,c.relpersistence,c.relrowsecurity,c.relforcerowsecurity)::text
          FROM canonical_relations c JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname='trade_proof' AND c.relkind IN ('r','p','v','m','f','S')
          UNION ALL
          SELECT 'column',c.relname||':'||a.attnum::text,
            jsonb_build_array(a.attname,format_type(a.atttypid,a.atttypmod),a.attnotnull,a.attidentity,a.attgenerated,
              pg_get_expr(d.adbin,d.adrelid),cn.nspname,co.collname)::text
          FROM pg_attribute a JOIN canonical_relations c ON c.oid=a.attrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
          LEFT JOIN pg_collation co ON co.oid=a.attcollation LEFT JOIN pg_namespace cn ON cn.oid=co.collnamespace
          WHERE n.nspname='trade_proof' AND c.relkind IN ('r','p','v','m','f') AND a.attnum>0 AND NOT a.attisdropped
          UNION ALL
          SELECT 'constraint',c.relname||':'||k.conname,
            jsonb_build_array(pg_get_constraintdef(k.oid),k.convalidated,k.condeferrable,k.condeferred)::text
          FROM pg_constraint k JOIN pg_class c ON c.oid=k.conrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname='trade_proof' AND NOT EXISTS(SELECT 1 FROM extension_objects e WHERE e.classid='pg_constraint'::regclass AND e.objid=k.oid)
          UNION ALL
          SELECT 'rule',c.relname||':'||r.rulename,jsonb_build_array(pg_get_ruledef(r.oid),r.ev_enabled)::text
          FROM pg_rewrite r JOIN pg_class c ON c.oid=r.ev_class JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname='trade_proof' AND NOT EXISTS(SELECT 1 FROM extension_objects e WHERE e.classid='pg_rewrite'::regclass AND e.objid=r.oid)
          UNION ALL
          SELECT 'index',i.relname,jsonb_build_array(pg_get_indexdef(i.oid),x.indisvalid,x.indisready,x.indisunique,x.indnullsnotdistinct)::text
          FROM pg_index x JOIN canonical_relations i ON i.oid=x.indexrelid JOIN pg_namespace n ON n.oid=i.relnamespace
          WHERE n.nspname='trade_proof'
          UNION ALL
          SELECT 'trigger',c.relname||':'||t.tgname,jsonb_build_array(pg_get_triggerdef(t.oid),t.tgenabled)::text
          FROM canonical_triggers t JOIN pg_class c ON c.oid=t.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname='trade_proof' AND NOT t.tgisinternal
          UNION ALL
          SELECT 'internal-trigger',c.relname||':'||k.conname||':'||t.tgtype::text||':'||p.proname,
            jsonb_build_array(t.tgenabled,t.tgdeferrable,t.tginitdeferred)::text
          FROM canonical_triggers t JOIN pg_class c ON c.oid=t.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          JOIN pg_constraint k ON k.oid=t.tgconstraint JOIN pg_proc p ON p.oid=t.tgfoid
          WHERE n.nspname='trade_proof' AND t.tgisinternal
          UNION ALL
          SELECT 'function',p.proname||'('||pg_get_function_identity_arguments(p.oid)||')',pg_get_functiondef(p.oid)
          FROM canonical_functions p JOIN pg_namespace n ON n.oid=p.pronamespace
          WHERE n.nspname='trade_proof' AND p.prokind IN ('f','p')
          UNION ALL
          SELECT 'sequence',c.relname,jsonb_build_array(format_type(s.seqtypid,NULL),s.seqstart,s.seqincrement,s.seqmax,s.seqmin,s.seqcache,s.seqcycle)::text
          FROM pg_sequence s JOIN canonical_relations c ON c.oid=s.seqrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname='trade_proof'
          UNION ALL
          SELECT 'sequence-ownership',s.relname,jsonb_build_array(rn.nspname,r.relname,a.attname,d.deptype)::text
          FROM canonical_relations s JOIN pg_namespace n ON n.oid=s.relnamespace
          JOIN pg_depend d ON d.classid='pg_class'::regclass AND d.objid=s.oid AND d.deptype IN ('a','i') AND d.refclassid='pg_class'::regclass
          JOIN pg_class r ON r.oid=d.refobjid JOIN pg_namespace rn ON rn.oid=r.relnamespace
          LEFT JOIN pg_attribute a ON a.attrelid=r.oid AND a.attnum=d.refobjsubid
          WHERE n.nspname='trade_proof' AND s.relkind='S'
          UNION ALL
          SELECT 'view',c.relname,pg_get_viewdef(c.oid) FROM canonical_relations c JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname='trade_proof' AND c.relkind IN ('v','m')
          UNION ALL
          SELECT 'policy',c.relname||':'||p.polname,jsonb_build_array(p.polcmd,p.polpermissive,
            (SELECT jsonb_agg(COALESCE(r.rolname,'PUBLIC') ORDER BY COALESCE(r.rolname,'PUBLIC') COLLATE "C") FROM unnest(p.polroles) role_id LEFT JOIN pg_roles r ON r.oid=role_id),
            pg_get_expr(p.polqual,p.polrelid),pg_get_expr(p.polwithcheck,p.polrelid))::text
          FROM pg_policy p JOIN canonical_relations c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname='trade_proof'
        ) SELECT kind,name,definition FROM objects ORDER BY kind COLLATE "C",name COLLATE "C",definition COLLATE "C";
        """;
}
