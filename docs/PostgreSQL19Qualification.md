# PostgreSQL 19 qualification and production verification

This sanitized record summarizes the PostgreSQL 19.0 qualification and the
owner-verified production cutover. It contains no database rows, credentials,
private backup locations or raw dump paths.

## Pre-cutover qualification

- PostgreSQL 19.0 was pinned to
  `postgres:19.0-alpine3.24@sha256:cac45fb483caee3668946088a1c0532db89d5285c28dbfeac889b4068296e06f`.
- The exact installed v1.2.24 application image (source
  `5ada27b099f05276fac6a8569814839295e8cfca`, configuration digest
  `sha256:530a4c82fcabe102ae28902ba38067578dd9c4302a5a99536338f72cba163082`)
  passed all seven isolated restore compatibility checks. Schema version 4,
  migration history, all 16 public table counts, preference fingerprints and
  retained item-enrichment fingerprints matched before and after the check.
- The PG19 `PostgreSql` integration filter passed 61 tests with no failures or
  skips. A separate PG19-native `pg_dump` to `pg_restore` roundtrip exited 0 on
  both sides; a sanitized comparison of the source and restored target matched.
  The raw dump was streamed and not persisted.
- During the final write hold, the owner restored the final verified dump to
  PG19 and matched source/target fingerprints for all 16 tables and SQL
  metadata. The exact installed app's one-shot read-only `database verify`
  passed before activation.

## Verified production state

- Portainer stack 20 is at revision 24 and runs the verified PostgreSQL 19.0
  image (the exact production image pin is managed in the Infrastructure stack
  definition).
- The active database uses
  `/volume1/Docker/PremiereCalendar/postgres-19`. The original PostgreSQL 18
  bind, `/volume1/Docker/PremiereCalendar/postgres`, remains retained.
- The exact v1.2.24 application image remains active with schema version 4
  healthy. Post-cutover Chromium checks confirmed Calendar and Settings each
  returned HTTP 200 and were visible.
- The post-cutover backup service produced a fresh PostgreSQL 19 dump. The
  owner verified its checksum and confirmed both `pg_dump` and the server were
  version 19.0.

Post-cutover recovery must keep PostgreSQL 19 authoritative. Do not point an
application that has accepted PostgreSQL 19 writes back at the retained
PostgreSQL 18 data directory.
