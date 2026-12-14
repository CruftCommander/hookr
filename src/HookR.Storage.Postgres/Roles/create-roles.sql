-- HookR PostgreSQL roles (ADR 0004, card M3b-01).
--
-- Run once per database, before the first migration, as a role that may create roles and grant BYPASSRLS (a
-- superuser). It is safe to run again: an existing role keeps its grants and gets the password given now, which is
-- how a password is rotated.
--
--   hookr_migrator  Runs migrations and owns every HookR table. Holds BYPASSRLS. Never used by the running service.
--   hookr_app       The service's login. Owns nothing, has no BYPASSRLS, and gets only table grants from the
--                   migrations, so row-level security binds it.
--
-- Passwords are never written here. Set them as session settings before running the script, from configuration
-- (environment variables locally, a secret store in a deployment). For example, with psql:
--
--   PGOPTIONS="-c hookr.migrator_password=$HOOKR_MIGRATOR_PASSWORD -c hookr.app_password=$HOOKR_APP_PASSWORD" \
--     psql -v ON_ERROR_STOP=1 -d hookr -f create-roles.sql
--
-- PGOPTIONS splits on spaces, so use passwords without spaces (for example 32 random bytes as hex). Requires
-- PostgreSQL 15 or later, where PUBLIC has no CREATE on schema public, so hookr_app cannot create objects.

DO $$
DECLARE
    migrator_password text := current_setting('hookr.migrator_password', true);
    app_password text := current_setting('hookr.app_password', true);
BEGIN
    IF coalesce(migrator_password, '') = '' OR coalesce(app_password, '') = '' THEN
        RAISE EXCEPTION 'Set hookr.migrator_password and hookr.app_password before running create-roles.sql';
    END IF;

    IF EXISTS (SELECT FROM pg_roles WHERE rolname = 'hookr_migrator') THEN
        EXECUTE format('ALTER ROLE hookr_migrator LOGIN BYPASSRLS NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD %L', migrator_password);
    ELSE
        EXECUTE format('CREATE ROLE hookr_migrator LOGIN BYPASSRLS NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD %L', migrator_password);
    END IF;

    IF EXISTS (SELECT FROM pg_roles WHERE rolname = 'hookr_app') THEN
        EXECUTE format('ALTER ROLE hookr_app LOGIN NOBYPASSRLS NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT PASSWORD %L', app_password);
    ELSE
        EXECUTE format('CREATE ROLE hookr_app LOGIN NOBYPASSRLS NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT PASSWORD %L', app_password);
    END IF;

    EXECUTE format('GRANT CONNECT ON DATABASE %I TO hookr_migrator, hookr_app', current_database());
END
$$;

-- The migrator creates the tables, so it owns them. The app may only look up objects in the schema.
GRANT USAGE, CREATE ON SCHEMA public TO hookr_migrator;
GRANT USAGE ON SCHEMA public TO hookr_app;
