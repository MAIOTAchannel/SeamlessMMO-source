R"sql(WITH RECURSIVE extension_objects(classid,objid) AS (
  SELECT classid,objid FROM pg_depend WHERE deptype='e'
  UNION
  SELECT d.classid,d.objid FROM pg_depend d JOIN extension_objects e ON e.classid=d.refclassid AND e.objid=d.refobjid
  WHERE d.deptype='i' AND (d.classid<>'pg_trigger'::regclass OR
    EXISTS(SELECT 1 FROM pg_trigger t WHERE t.oid=d.objid AND t.tgisinternal))), inventory(classid,objid,namespace_name) AS (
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
) SELECT address FROM addressed ORDER BY address COLLATE "C";)sql"
