# Staging operations

## Contents

- [Staging web hosts](#staging-web-hosts)
- [Staging reseed](#staging-reseed)
- [Staging database access](#staging-database-access)
- [Staging pinger](#staging-pinger)
- [Staging App Links Worker](#staging-app-links-worker)

## Staging web hosts

The staging web app uses `https://app-staging.useorbit.org`. The host `staging.useorbit.org` stays a custom domain on `orbit-web-staging`. The web proxy redirects that host permanently to the new host. The staging API CORS origins and the Google redirect URIs keep both hosts.

## Staging reseed

The workflow `.github/workflows/staging-reseed.yml` runs daily. It reads the creation time of the Render Postgres database. It writes the database ID, `createdAt` and `expiresAt` to the job log and the job summary, so an operator can read the expiry without the Render API key. It replaces the database when the database is at least 26 days old. A manual dispatch replaces the database at once. After a replacement, the workflow writes the replacement database ID, `createdAt` and `expiresAt` to the job log and the job summary. The plan must change only `render_postgres.staging` and its staging database environment group. The workflow rejects a plan that changes another resource.

Render allows only one active free Postgres database in a workspace. For this reason the workflow captures the old database before Terraform deletes it. The runner installs `postgresql-client-17` and puts `/usr/lib/postgresql/17/bin` first on the path.

The data helper exports a repeatable-read snapshot. It writes a custom-format `pg_dump` archive and records the row count of each user table from the same snapshot.  It checks the archive with `pg_restore --list`. A failed dump, count, or check stops the job before the old database is deleted.

After the replacement, the workflow restores the archive in one transaction without the old ownership and grants. It compares the table set and the row counts with the captured counts. A table that is absent, a table that is extra, or a different count fails the job before the migrations, the deploy, and the seed.

Terraform deletes the old database before it creates the new one, so a live API would call a host that no longer resolves. The step `Suspend the staging API before replacing its database` runs after the backup and before `terraform apply`. It calls `POST /v1/services/{id}/suspend` and waits until the service reports `suspended`. The step `Resume the staging API before its deploy` runs after the restore and the migrations, calls `POST /v1/services/{id}/resume`, and waits until the service reports `not_suspended`. The step after the deploy checks `not_suspended` again.

The suspend step first reads the service and stops when its name is not `orbit-api-staging`, the name in `infra/staging.tf`, so the script never suspends production. Each state call fails the job when Render does not answer HTTP 202 or when the state does not arrive within three minutes. A failed GET during the state wait counts as one attempt and the wait tries again. A daily run that finds a young database makes none of these calls. The group `api-release-staging` keeps a staging release from deploying into the suspended service. The staging pinger fails its `/health` call during the window, and its log line is the record.

If the suspend wait, the plan, or the plan guard fails, the old database is intact, and `Settle the staging API after a failed replacement` resumes the service. If the job fails at `terraform apply` or later before the resume finishes, the service stays suspended, because the old database may be deleted. That step writes one line to the job summary with the service ID and the resume command. Resume the service by hand only after the recovery.

Then the workflow runs the migrations that wait to run. It redeploys the live API image by its immutable digest and requires HTTP 201 for the same image. After a repository transfer, that image names `orbit-api` of the former owner until a release succeeds. It waits for the deploy to become live. Then it runs the idempotent owner seed, which reuses the copied accounts and sample records.

The copy holds only the data of the snapshot. Stop the staging evaluation writes and the demo writes during a reseed. The local dump is not a backup, and the workflow deletes it in an `always()` step. A failed restore needs operator recovery before the next replacement.

The workflow reads the connection string from the sensitive staging Terraform output and exports it as `STAGING_DATABASE_URL`. The data helper converts it to `PGHOST`, `PGPORT`, `PGUSER`, `PGPASSWORD`, and `PGDATABASE`. `PGSSLMODE` uses the `sslmode` of the URI, or `require` when the URI has none. A password never enters a command argument or a log line.

The AWS role `orbit-staging-reseed` comes from `infra/github_oidc.tf`. Its trust policy accepts only workflows on the `main` branch of this repository. The workflow needs these settings:

- The secret `RENDER_API_KEY` in the GitHub environment `render-operations`, which accepts only the branch `main`.
- The variables `SEED_OWNER_EMAIL`, `STAGING_ENVIRONMENT_ID`, and `STAGING_API_SERVICE_ID`.

## Staging database access

The staging database allow list lives in the Render API, outside Terraform. Terraform uses `staging_postgres_ip_allow_list` only when it creates the database. It ignores later changes to `ip_allow_list`. The default `[]` blocks external access.

The reseed workflow adds the public IPv4 `/32` of the runner to the allow list for the backup, the restore and migrations, and the seed. After each window, also when a command fails, the workflow removes only the entries tagged `github-actions-staging-reseed`. If the reseed job times out, `.github/workflows/staging-postgres-access-reconcile.yml` removes the tagged entry. It runs after each reseed run, and an operator can dispatch it. Both paths keep every other live entry.

To open local `psql` access, set `RENDER_API_KEY` and run this command from the repository root:

```sh
POSTGRES_ID="$(terraform -chdir=infra/staging-database output -raw staging_postgres_id)" \
  bash .github/scripts/postgres-access.sh operator-mac
```

[README.md](README.md#production-database-access) uses the same script for production. The script needs `curl`, `jq`, and `python3`. It reads the public IPv4 address with `curl -4 https://api.ipify.org`. It replaces each entry that has the description `operator mac` with the new `/32`. It keeps the other entries and reads the list back from Render. Run it again after the address changes. Do not run it while a staging workflow runs, because a Render allow list update replaces the whole list.

## Staging pinger

The Cloudflare Worker `orbit-staging-pinger` is the only staging keepalive. Its files are `infra/staging-pinger.tf` and `infra/workers/staging-pinger.mjs`. It calls only `https://api-staging.useorbit.org/health`. It has a scheduled handler and needs no route, no DNS change, and no Render dependency.

The two UTC schedules are `*/5 17-23 * * *` and `*/5 0-2 * * *`. They give 120 invocations a day, from 14:00 to 23:55 in America/Sao_Paulo. The Worker skips an event when its scheduled time or its run time is outside 17:00 to 02:59 UTC. A request bypasses the cache and never follows a redirect. 

The Worker sends `manual`, because Cloudflare accepts only `follow` and `manual`, and a 3xx response fails the invocation. The timeout is 90 seconds, so that the first call can wake a service that sleeps. A non-success response or a network error fails the invocation.

Use a targeted plan to deploy the Worker. The plan must change only `cloudflare_workers_script.staging_pinger` and `cloudflare_workers_cron_trigger.staging_pinger`. Stop if it includes another resource. The token in `CLOUDFLARE_API_TOKEN` needs the account permission Workers Scripts Write.

The Worker writes a persisted log line for each invocation, with a sampling rate of 100 percent. Open **Workers & Pages > orbit-staging-pinger > Observability** and search for `staging-health-ping`. Each line has `scheduledAt`, `startedAt`, `outcome`, `status`, and `durationMs`. The outcome is `healthy`, `failed`, or `skipped-outside-window`. A failed line has an `error` string. A new cron schedule can need up to 15 minutes to take effect.

All free services of the Render workspace share [750 hours a month](https://render.com/docs/free). At the end of the hours, Render suspends each free service until the first day of the next month, and `resume` does not start it. So the pinger must use less than half of the hours: the staging web also wakes for each request that comes from outside.

## Staging App Links Worker

The Cloudflare Worker `orbit-staging-assetlinks` answers `https://app-staging.useorbit.org/.well-known/assetlinks.json`. Its files are `infra/staging-assetlinks.tf` and `infra/workers/staging-assetlinks.mjs`. The route matches only that path. The live script has no compatibility date, so the resource sets none. A new date redeploys the Worker with other runtime behavior.

The reason is ticket #1367. The staging origin sleeps, so it can fail the Android App Link check. The Worker answers that path from the Cloudflare edge and passes any other request to `fetch(request)`. It sets the header `X-Orbit-Association-Source: static-edge`.

The Worker needs the proxy on the DNS record `app-staging`. Terraform sets `proxied = true` on that record only. Do not turn the proxy off, because the route then stops.

The Worker holds a copy of `apps/web/public/.well-known/assetlinks.json` of orbit-ui-mobile. When that file changes, change the Worker in the same week. The production host `app.useorbit.org` serves the file from Render and needs no Worker.
