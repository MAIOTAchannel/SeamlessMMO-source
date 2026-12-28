R"sql(WITH RECURSIVE extension_objects(classid,objid) AS (
          SELECT classid,objid FROM pg_depend WHERE deptype='e'
          UNION
          SELECT d.classid,d.objid FROM pg_depend d JOIN extension_objects e ON e.classid=d.refclassid AND e.objid=d.refobjid
          WHERE d.deptype='i' AND (d.classid<>'pg_trigger'::regclass OR
            EXISTS(SELECT 1 FROM pg_trigger t WHERE t.oid=d.objid AND t.tgisinternal))), user_objects(classid,objid,namespace) AS (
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
                AND (false OR o.namespace<>'trade_proof')
                AND NOT EXISTS (SELECT 1 FROM extension_objects e WHERE e.classid=o.classid AND e.objid=o.objid));)sql"
