# The bundled object store (media files on S3)

Three Compose stacks ship an optional S3-compatible object store behind the `s3` profile, as the service `minio`:
`docker-compose.full.yml`, `docker-compose.production.yml` and `docker-compose.reference-smb.yml`, all under `docker/`.
It runs [Silo](https://github.com/pgsty/silo), the maintained fork of MinIO, pinned by tag and digest. The
`minio/minio` image these stacks used is no longer published: a pull is refused, and its last release has known
unauthenticated-write flaws (CVE-2026-41145, CVE-2026-40344).

**What it holds.** The media files the Api stores (uploads through `/api/v1/media`), once `S3_BUCKET` is set. Nothing
else: call recordings are files on the volume the Api reads at `Recordings:BasePath`, and no setting sends them to S3.
Without `S3_BUCKET`, media files stay on local disk: in the `media` volume (production), the `verbara_media` volume
(reference SMB), or inside the Api container, which loses them when it is recreated (full).

## Turn it on

Generate a password (`openssl rand -hex 32`), put the settings below in place, and start the stack with
`--profile s3`. Set both the profile and `S3_BUCKET`: with only the profile the store runs unused, with only
`S3_BUCKET` every upload fails. If files were already uploaded, read
[Files uploaded before S3 was on](#files-uploaded-before-s3-was-on) before that start: it can delete them.

| Stack | Store settings | Api settings |
|-------|----------------|--------------|
| full | `S3_BUCKET=media` and `MINIO_ROOT_PASSWORD` in `docker/.env` | the same two; Compose passes them on |
| reference SMB | the same two in `docker/.env.reference-smb` | the same two; Compose passes them on |
| production | `MINIO_ROOT_PASSWORD` in the shell or `docker/.env` | in `docker/.env.production`: the five S3 lines the example lists, with `AWS_SECRET_ACCESS_KEY` set to that password |

The store refuses to start without a password, or with the public `minioadmin`; `docker compose logs minio` says so.
It creates the bucket at start. In production, a bucket name other than `media` goes in both files. The root user is
`minioadmin` unless you set `MINIO_ROOT_USER` (in production, also as `AWS_ACCESS_KEY_ID`).

The S3 port and the console answer on `127.0.0.1` (9000 and 9001 by default). `MINIO_BIND_ADDRESS` binds both to
another address; they speak plain HTTP, so prefer an SSH tunnel or a TLS proxy.

`scripts/backup-pg.sh` and `scripts/backup-redis.sh` also read `S3_BUCKET`, as the bucket for the backups. Set it for
them in their cron line only: exported in the shell that runs Compose, it overrides the env file and names the media
bucket (in production, the bucket the store creates, which the Api then does not use).

### Files uploaded before S3 was on

The Api reads media from one place. After `S3_BUCKET` is set, files uploaded to local disk answer 404 until they are
copied into the bucket under the prefix `media/`. Where the files are decides how:

| Stack | Files on local disk are in | Before the first `up` |
|-------|----------------------------|-----------------------|
| reference SMB | the volume `docker_verbara_media` | nothing |
| production, started with a compose file that has the `media` volume | the volume `docker_media` | nothing |
| production, started with an older compose file (v2.45.0 and before) | the Api container | copy them out |
| full | the Api container | copy them out |

**Copy them out of the container before the first `up`** with the new settings or the new compose file, S3 or not: that
`up` recreates the container and deletes them. On the full stack (for production, use its compose file), in a folder
that has no `media-out` yet:

```sh
docker compose -f docker/docker-compose.full.yml stop platform-api
docker cp "$(docker compose -f docker/docker-compose.full.yml ps -aq platform-api)":/app/media ./media-out
```

The Api stays stopped until the `up`, so no upload is missed. If `docker cp` answers that it could not find
`/app/media`, nothing was uploaded.

**Copy them into the bucket** once the store runs. From `./media-out`, on the full stack (for production, use its
compose file):

```sh
docker run --rm -e PW='<MINIO_ROOT_PASSWORD>' -v "$PWD/media-out":/src/media:ro \
  --network "container:$(docker compose -f docker/docker-compose.full.yml --profile s3 ps -q minio)" \
  --entrypoint sh <the image line of the compose file> -c '
    mcli alias set s http://127.0.0.1:9000 minioadmin "$PW" >/dev/null &&
    mcli cp -r /src/media/ s/<bucket>/media/'
```

From the volume, on the reference SMB stack (for a production stack with the `media` volume, use the command above with
`-v docker_media:/src/media:ro`):

```sh
docker run --rm -e PW='<MINIO_ROOT_PASSWORD>' -v docker_verbara_media:/src/media:ro \
  --network container:verbara-minio --entrypoint sh <the image line of the compose file> -c '
    mcli alias set s http://127.0.0.1:9000 minioadmin "$PW" >/dev/null &&
    mcli cp -r /src/media/ s/<bucket>/media/'
```

**If media files stay on local disk** (no `S3_BUCKET`), put the ones you copied out back after the `up`. In production
they land in the `media` volume and stay there; on the full stack the next recreate deletes them again.

```sh
docker cp ./media-out/. "$(docker compose -f docker/docker-compose.full.yml ps -q platform-api)":/app/media
```

Delete `media-out` only after you have read a file back.

### Turning S3 off again

Going back to local disk is not supported for the files uploaded while S3 was on. The Api records a different path for
each kind of storage, so those files answer 404 with `S3_BUCKET` unset, and still do if you copy the bucket into the
media volume. They stay in the bucket and answer again once `S3_BUCKET` is set and the store runs. Files uploaded
before S3 was on answer again, if they are still on local disk.

## Upgrade an installation that already uses the `s3` profile

The service name, the volume, the `MINIO_*` variables and the S3 API stay as they are, and Silo reads the MinIO data
in place. What changes, and stops an unprepared upgrade:

- **The first `up` deletes media files kept inside the Api container**: on the full stack, and on a production stack
  started with a compose file of v2.45.0 or before. Step 5 copies them out.
- **A password is required.** An installation that never set `MINIO_ROOT_PASSWORD` runs with `minioadmin`; the store
  now refuses it.
- **Ports 9000 and 9001 answer on this host only.** A backup tool or a browser on another machine needs
  `MINIO_BIND_ADDRESS`.
- **`S3_BUCKET` now reaches the Api in the full and reference SMB stacks.** If your env file already sets it, the
  Api switches from local disk to the bucket at the next `up`: start with `--profile s3`, and copy the files uploaded
  before (above). To stay on local disk, comment it out.
- **Production: `S3_BUCKET=recordings` with no credentials never worked.** Older copies of `.env.production.example`
  set it; every upload failed. Comment out the `S3_*` lines, or add the two `AWS_*` lines and set
  `S3_BUCKET=recordings` in `docker/.env` too.
- **The command inside the container is `silo`, and the client is `mcli`.** Scripts that run `docker exec ... minio`
  or `mc` need the new names.

Steps, with the store's downtime from 4 to 7:

1. **Keep the old image.** It cannot be pulled again: `docker save minio/minio -o minio-image.tar`.
2. **Stop whatever writes to the store besides the Api**: `mc mirror` jobs, in both directions, and backup jobs.
   Restart them after step 9, and read a dry run (`mcli mirror --dry-run`) before one that uses `--remove`.
3. **Review the lifecycle rules** of every bucket (`mc ilm rule ls <alias>/<bucket>`). Silo lists objects that older
   servers hid (`a/b` stored next to an object named `a`), and a rule already due then expires them. The Api's own
   keys (`<tenant>/<id>_<file name>`) do not normally take that shape, and these stacks create no rule. If yours has
   one, suspend it until you have compared the listings.
4. **Stop the store and back up its volume while it is stopped.** On the reference SMB stack as below. For the full and
   production stacks use their compose file, drop `--env-file`, and name the volume `docker_miniodata`. The prefix
   `docker` is the project name, if you did not change it.

   ```sh
   docker compose -f docker/docker-compose.reference-smb.yml --env-file docker/.env.reference-smb \
     --profile s3 stop minio
   docker run --rm -v docker_verbara_minio_data:/src:ro -v "$PWD":/backup alpine \
     tar czf /backup/object-store.tar.gz -C /src .
   ```

5. **Full and production stacks: copy the media files out of the Api container**, with the two commands
   [above](#files-uploaded-before-s3-was-on). The Api is down from here to step 7. The reference SMB stack keeps them in
   a volume and skips this step.
6. **Update the repository and the env file.** With a password of your own, keep `MINIO_ROOT_USER` and
   `MINIO_ROOT_PASSWORD` as they are. With the default, set a new one: the stored objects and the access keys made in
   the console keep working under a new root password. In production a new password also goes in
   `docker/.env.production`, as `AWS_SECRET_ACCESS_KEY`; with the old one there every upload and download fails.
   Compare your env file with the new example.
7. **Start the stack** with the same options and `up -d`, and wait for `minio` to be healthy.
8. **Copy into the bucket** the media files that were on local disk, or back to local disk if `S3_BUCKET` stays unset
   ([above](#files-uploaded-before-s3-was-on)).
9. **Read back** a file uploaded before the upgrade, and upload and download a new one.

### Roll back the store

**This needs the old MinIO image, on this machine or in the `minio-image.tar` of step 1.** It cannot be pulled again;
without it there is no rollback.

Put back only the image of the `minio` service, and keep the new compose files, env file and volumes. The compose files
of the previous release do not serve: in the full and reference SMB stacks they do not give the Api the bucket, so
every file uploaded since the upgrade answers 404, and in production they have no `media` volume, so the Api no longer
sees the files it kept there.

1. If `docker image ls minio/minio` shows nothing, run `docker load -i minio-image.tar`.
2. Create `docker/minio-rollback.yml`. It gives the service the old image with its own entry point, and turns off the
   health check, which calls a command only Silo has. The start command, `server /data`, is the same in both.

   ```yaml
   services:
     minio:
       image: minio/minio:latest
       pull_policy: never
       entrypoint: !reset null
       healthcheck:
         disable: true
   ```

3. Recreate the store alone, on the reference SMB stack (for the other two, use their compose file and drop
   `--env-file`):

   ```sh
   docker compose -f docker/docker-compose.reference-smb.yml -f docker/minio-rollback.yml \
     --env-file docker/.env.reference-smb --profile s3 up -d --no-deps minio
   ```

4. Download a file uploaded before the upgrade and one uploaded after it.

Keep `-f docker/minio-rollback.yml` in every later Compose command of this stack: an `up` without it starts Silo again.
MinIO reads the volume with the credentials you now use, new objects included. If anything is missing, restore the
backup taken before the upgrade into an empty volume; that drops what was uploaded since. The old image has the flaws
named above, and nothing checks its password or creates its bucket any more: keep port 9000 closed to other hosts.

### What was measured

On single-drive, unversioned, unencrypted buckets: objects written by MinIO 2025-07-23 read back unchanged, a changed
root password with an existing access key, a kept lifecycle rule, the copy of local files, and the rollback above on the
three stacks, with a file uploaded before the upgrade and one uploaded after it. On the full stack and on a production
stack started with the v2.45.0 compose file, a file kept in the Api container was copied out, then into the bucket or
back to local disk, and read back unchanged. The official image being gone, the old side ran a third-party build of
that MinIO release (`bitnamilegacy/minio`). Not measured: versioned or encrypted buckets, TLS, arm64, and data written
by other MinIO releases. Read Silo's [compatibility page](https://silo.pgsty.com/compatibility/) if your store uses
any of them.

## Keeping it current

Nothing bumps this image: Dependabot does not read these files, and Silo publishes its fixes in its own
[ledger](https://silo.pgsty.com/about/security-advisories/), not as GitHub advisories. Read the ledger and the
[release notes](https://github.com/pgsty/silo/releases) before each Platform release, then change the tag and the
digest together in the three compose files. The pinned release, 2026-12-26, warns sites that replicate between
stores and purge delete markers to wait ([#217](https://github.com/pgsty/silo/issues/217)). These stacks run one
store with no replication, and the release before it has the same fault.

`scripts/check-compose-object-store.py` fails CI when a stack's store and its Api disagree on the bucket, the address
or the credentials, when the Api would not use path-style addresses, when the store does not start through
`docker/start-object-store.sh` or that script does not create the bucket, when the store's data has no named volume,
when the production or reference SMB Api keeps media files outside a named volume, when the image is not pinned, when a
port is open to other hosts, or when a password ships.
