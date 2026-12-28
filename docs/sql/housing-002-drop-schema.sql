-- Manual drop script for the obsolete seamless_housing schema.
-- IMPORTANT: Do NOT run against production without taking a verified backup,
-- confirming the restore procedure, and obtaining explicit user approval.

DROP SCHEMA IF EXISTS seamless_housing CASCADE;
