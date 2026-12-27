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
`S3_BUCKET` every upload fails.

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

### Files uploaded before S3 was on

The Api reads media from one place. After `S3_BUCKET` is set, files uploaded to local disk answer 404 until they are
copied into the bucket under the prefix `media/`, and the reverse holds if you turn S3 off again. With the store
running, on the reference SMB stack (for production use the volume `docker_media` and the store's container name):

```sh
docker run --rm -e PW='<MINIO_ROOT_PASSWORD>' -v docker_verbara_media:/src/media:ro \
  --network container:verbara-minio --entrypoint sh <the image line of the compose file> -c '
    mcli alias set s http://127.0.0.1:9000 minioadmin "$PW" >/dev/null &&
    mcli cp -r /src/media/ s/<bucket>/media/'
```

## Upgrade an installation that already uses the `s3` profile

The service name, the volume, the `MINIO_*` variables and the S3 API stay as they are, and Silo reads the MinIO data
in place. What changes, and stops an unprepared upgrade:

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

Steps, with the store's downtime from 4 to 6:

1. **Keep the old image.** It cannot be pulled again: `docker save minio/minio -o minio-image.tar`.
2. **Stop whatever writes to the store besides the Api**: `mc mirror` jobs, in both directions, and backup jobs.
   Restart them after step 7, and read a dry run (`mcli mirror --dry-run`) before one that uses `--remove`.
3. **Review the lifecycle rules** of every bucket (`mc ilm rule ls <alias>/<bucket>`). Silo lists objects that older
   servers hid (`a/b` stored next to an object named `a`), and a rule already due then expires them. The Api's own
   keys (`<tenant>/<id>_<file name>`) do not normally take that shape, and these stacks create no rule. If yours has
   one, suspend it until you have compared the listings.
4. **Stop the store and back up its volume while it is stopped.** The volume is `docker_miniodata` (full,
   production) or `docker_verbara_minio_data` (reference SMB), with your project name if it is not `docker`:

   ```sh
   docker compose -f docker/<compose file> --profile s3 stop minio
   docker run --rm -v docker_verbara_minio_data:/src:ro -v "$PWD":/backup alpine \
     tar czf /backup/object-store.tar.gz -C /src .
   ```

5. **Update the repository and the env file.** With a password of your own, keep `MINIO_ROOT_USER` and
   `MINIO_ROOT_PASSWORD` as they are. With the default, set a new one: the stored objects and the access keys made in
   the console keep working under a new root password. Compare your env file with the new example.
6. **Start the stack** with `--profile s3 up -d`, and wait for `minio` to be healthy.
7. **Read back** a file uploaded before the upgrade, and upload and download a new one.

**Rollback.** Stop the store, `docker load -i minio-image.tar`, go back to the previous compose files and start again
with the credentials you now use. MinIO reads the volume, new objects included. If anything is missing, restore the
backup into an empty volume. Going back also brings back the flaws named above: keep port 9000 closed to other hosts.

**What was measured.** On single-drive, unversioned, unencrypted buckets: objects written by MinIO 2025-07-23 read
back unchanged, a changed root password with an existing access key, a kept lifecycle rule, the copy of local files,
and the rollback. Not measured: versioned or encrypted buckets, TLS, arm64, and data written by other MinIO releases.
Read Silo's [compatibility page](https://silo.pgsty.com/compatibility/) if your store uses any of them.

## Keeping it current

Nothing bumps this image: Dependabot does not read these files, and Silo publishes its fixes in its own
[ledger](https://silo.pgsty.com/about/security-advisories/), not as GitHub advisories. Read the ledger and the
[release notes](https://github.com/pgsty/silo/releases) before each Platform release, then change the tag and the
digest together in the three compose files. The pinned release, 2026-12-26, warns sites that replicate between
stores and purge delete markers to wait ([#217](https://github.com/pgsty/silo/issues/217)). These stacks run one
store with no replication, and the release before it has the same fault.

`scripts/check-compose-object-store.py` fails CI when a stack's store and its Api disagree on the bucket, the address
or the credentials, when the image is not pinned, when a port is open to other hosts, or when a password ships.
