# PostgreSQL 19 production migration

The production cutover to PostgreSQL 19.0 is complete. See the [sanitized
PostgreSQL 19 qualification and production verification](PostgreSQL19Qualification.md)
for the pre-cutover restore, installed-image and roundtrip evidence, plus the
verified live status. The standard app-only release remains separate and must
not switch the database image or data path.

For a repeat migration, there is no calendar maintenance-window requirement.
Proceed when the data, application, backup and rollback checks below are ready
and the coordinating owner has confirmed the stack is clear. The cutover holds
writes during the final backup, restore and validation. Starting the app on
PostgreSQL 19 is the write-enable point; after that, PostgreSQL 19 remains
authoritative.

## Persistent data paths

Keep the existing PostgreSQL 18 bind at
`/volume1/Docker/PremiereCalendar/postgres`. Put PostgreSQL 19 in a separately
provisioned bind at `/volume1/Docker/PremiereCalendar/postgres-19`. Never mount
the 18 directory in a 19 container. The new path must already exist before
stack deployment and retain the current database service's verified numeric
owner `999:999`. The migration preflight must confirm the pinned PG19 image
starts with the production service's existing `user: 999:999`, read-only root
filesystem and permissions role; do not switch the live owner to the image's
default `postgres` UID as part of this upgrade.

The effective database service delta is:

```yaml
image: postgres:19.0-alpine3.24@sha256:cac45fb483caee3668946088a1c0532db89d5285c28dbfeac889b4068296e06f
environment:
  PGDATA: /var/lib/postgresql/19/docker
volumes:
  - type: bind
    source: /volume1/Docker/PremiereCalendar/postgres-19
    target: /var/lib/postgresql
    bind:
      create_host_path: false
```

Retain the live stack's database name, user and secret-file wiring, healthcheck,
restart policy, logging, internal backend network, and application hardening.
Build the actual stack update from the exact Portainer snapshot; do not replace
it with this excerpt. Update the database, backup and permissions services to
the verified PG19 image pin where they share the PostgreSQL image setting, so
the backup client can dump a PG19 server. Keep their existing roles, paths,
credentials, ownership and hardening. Keep the application image at the already
accepted v1.2.24 digest.

## Qualification and cutover sequence for a repeat migration

1. Keep the live application and PostgreSQL 18 running during rehearsal. Take a
   fresh, checksum-verified backup through the existing backup service. Restore
   that same dump into isolated, internal, temporary PostgreSQL 18.7 and 19.0
   instances. Confirm both restores used identical bytes and compare sanitized
   schema, row-count, migration-history and fingerprint state.
2. Start the exact installed v1.2.24 image against each isolated restore with
   background work disabled. Require `/health/ready`, `/health/version`,
   `database verify`, unchanged schema history, table counts and fingerprints.
   Preserve the receipts with their bundle identities and backup SHA-256.
3. Before cutover, provision and inspect the new 19 data directory and obtain a
   timestamped restricted backup of the current Portainer stack definition.
   Verify free space, ownership, image digest, services and private/direct
   health endpoints. Do not copy secrets into release artifacts.
4. Stop the application and any other database writers. Run the existing
   backup job again and verify its checksum. This final dump includes all writes
   accepted on PostgreSQL 18 before the hold.
5. Restore the final dump into the new PostgreSQL 19 data directory and wait
   for its healthcheck. Before starting the application, compare its sanitized
   state with the final dump's qualified state and run `database verify` using
   the exact installed image. Keep the public application route offline during
   this check.
6. Apply the reviewed Portainer stack update from the timestamped snapshot:
   pin the exact PostgreSQL 19.0 digest for the database, backup and
   permissions roles that share the image setting, mount only the new 19 data
   path, retain the original PostgreSQL 18 data path, and keep the exact app
   image. Keep the app process and public route offline. Verify PostgreSQL 19,
   compare its sanitized state with the final dump and run read-only `database
   verify` with the exact app image. If Portainer redeployment would start the
   stopped app, use the reviewed temporary app-off configuration and do not
   enable it until those checks pass. Only after this preactivation proof,
   start the application and verify `/health/ready` and `/health/version`
   directly at
   `http://192.168.68.20:18084/health/version` and through
   `https://premiere.home.belgiancoder.be/health/version`.
7. Record the first application start on PostgreSQL 19 as write enable. Verify
   the public application and the live database identity. Keep PostgreSQL 18
   data and its pre-cutover backup unchanged until post-cutover acceptance is
   complete.

Before write enable, rollback is to restore the prior Portainer definition and
start the original v1.2.24 app against the untouched PostgreSQL 18 path. Once
the application has accepted writes on PostgreSQL 19, do not point it back at
PostgreSQL 18: the two clusters will diverge. Keep PostgreSQL 19 authoritative
and recover by restarting a compatible app image against it, or by restoring a
verified PostgreSQL 19 backup through the isolated recovery workflow.

The standard release `Deploy-Release.ps1` remains app-only and reads the regular
production Compose stack. It must not be used to switch PostgreSQL major
versions. This migration is an explicit, reviewed Portainer stack operation.
