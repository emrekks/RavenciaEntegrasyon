-- The roles a database dump refers to. Roles live in the cluster, not in the dump: pg_restore --exit-on-error stops at the
-- first GRANT or ALTER DEFAULT PRIVILEGES whose role does not exist, so every restore into a NEW cluster (the monthly drill,
-- the deploy's migration rehearsal, the disaster runbook) creates them first. NOLOGIN and without a password: the restored
-- copy never lets them in (the drill gives them their login in its own cluster: install-app-db-roles.sh --apply-isolated); after a real restore the install scripts give them back their login and password
-- (install-app-db-roles.sh --apply, install-readonly-db-role.sh). A role that already exists is left as it is.
-- Run as the database's superuser:  psql -X -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub -f - < restore-roles.sql
-- A role added to a GRANT in a later migration or install script belongs in this list (BackupChainEndToEndTests restores into a
-- cluster that lacks them and fails otherwise).
DO $$
DECLARE
  item text;
BEGIN
  FOREACH item IN ARRAY ARRAY['marketplacehub_owner', 'marketplacehub_app', 'ravencia_ro'] LOOP
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = item) THEN
      EXECUTE format('CREATE ROLE %I NOLOGIN', item);
    END IF;
  END LOOP;
END
$$;
