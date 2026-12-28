R"sql(WITH RECURSIVE extension_objects(classid,objid) AS (
  SELECT classid,objid FROM pg_depend WHERE deptype='e'
  UNION
  SELECT d.classid,d.objid FROM pg_depend d JOIN extension_objects e ON e.classid=d.refclassid AND e.objid=d.refobjid
  WHERE d.deptype='i' AND (d.classid<>'pg_trigger'::regclass OR
    EXISTS(SELECT 1 FROM pg_trigger t WHERE t.oid=d.objid AND t.tgisinternal))), canonical_relations AS (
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
) SELECT kind,name,definition FROM objects ORDER BY kind COLLATE "C",name COLLATE "C",definition COLLATE "C";)sql"
