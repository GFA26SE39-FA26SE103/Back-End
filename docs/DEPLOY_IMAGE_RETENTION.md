# Backend image retention

After a successful Main or Dev deployment, `deploy/cleanup-images.py` retains the active image and the two previous successful images **for each environment**. Rollback records include the release Compose path. Main snapshots the previous Compose file before updating its active configuration. Rerunning the same image does not consume another rollback slot.

Both deployment scripts hold their environment lock and `/opt/capstone/.backend-images.lock` from before the image pull until rollout and cleanup finish. This serializes Main/Dev updates to their shared Docker image store. A standalone cleanup takes both environment locks before the shared lock and exits if a deployment is in progress.

Cleanup removes only explicit, unused references in `ghcr.io/gfa26se39-fa26se103/back-end` or the legacy local `capstone-backend-main` repository. It preserves all container image IDs, including stopped containers, and gives recent images a 24-hour grace period. It never removes containers, volumes, networks, database files, secrets or other repositories. No force removal or broad Docker prune command is used. Registry images remain in GHCR.

## Initialize retention state on a new/adopted VM

Before enabling cleanup, identify each healthy active image from Main `.env` or Dev `.active-release`. Verify up to two prior successful deployments against their workflow results, locally available immutable images and release Compose files. Write `/opt/capstone/backend-main/.image-retention.json` and the equivalent Dev file, mode `600`, as JSON arrays with current first:

```json
[
  {
    "image": "ghcr.io/gfa26se39-fa26se103/back-end@sha256:<64-character-digest>",
    "compose": "releases/<run-id>-<attempt>/compose.yml"
  }
]
```

Add up to two rollback entries in the same format. A first deployment may have one entry. Do not choose rollback images merely by creation time: failed builds/deployments can be newer than successful ones. The shared VM was initialized with verified successful Main/Dev releases during maintenance on 2026-12-09.

Missing or invalid history, an unavailable retained image/Compose file, or a backend that is unhealthy or differs from its active state aborts cleanup before deletion. An error is reported as a deployment warning; a healthy new API is not rolled back because cleanup failed. Investigate warnings promptly so images do not accumulate again.

## Inspect or run manually

Use the helper from a current numbered release. Default mode only prints candidates:

```bash
python3 /opt/capstone/backend-main/releases/<run-id>-<attempt>/cleanup-images.py
```

After reviewing the candidates, add `--apply` to remove them. Do not pass `--deployment-lock-held` manually; it is reserved for the deployment scripts that already hold the locks. Run `df -h /` and `docker system df` afterward, and check both API readiness endpoints.

The retention file protects rollback images; it does not roll back database, secrets or application data. Follow the Main/Dev deployment runbooks for restoring an image and its matching Compose configuration.

## Verification

```bash
python3 -m unittest discover -s tests -p 'test_cleanup_images.py'
bash tests/deploy-main.test.sh
bash tests/deploy-dev.test.sh
```

The tests use fake Docker and private temporary fixtures, without a daemon or database. They cover repository scoping, retained and container-referenced images, recent pulls, missing state, history rotation, cleanup after readiness only, and cleanup failures that leave a healthy deployment running.
