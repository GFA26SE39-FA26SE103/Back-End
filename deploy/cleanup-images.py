#!/usr/bin/env python3
"""Retain successful backend releases; never prune containers, volumes or other repos."""
import argparse
import contextlib
import datetime as dt
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

REPOSITORY = 'ghcr.io/gfa26se39-fa26se103/back-end'
IMAGE = re.compile(re.escape(REPOSITORY) + r'@sha256:[a-f0-9]{64}$|capstone-backend-main:[a-f0-9]{40}(?:-r[0-9]+)?$')
COMPOSE = re.compile(r'releases/[0-9]+-[0-9]+/(?:rollback-)?compose\.yml$')
ROOT = Path('/opt/capstone')


def docker(*args):
    return subprocess.check_output(['docker', *args], text=True).strip()


def image_id(ref):
    if not IMAGE.fullmatch(ref):
        raise ValueError('Unrecognized backend image reference; cleanup stopped.')
    return docker('image', 'inspect', '--format', '{{.Id}}', ref)


def load_history(root):
    records = json.loads((root / '.image-retention.json').read_text())
    if not isinstance(records, list) or not 1 <= len(records) <= 3:
        raise ValueError('Expected current image and up to two successful rollback records.')
    for row in records:
        if (not IMAGE.fullmatch(row['image']) or not COMPOSE.fullmatch(row['compose'])
                or not (root / row['compose']).is_file()):
            raise ValueError('Invalid rollback record or missing Compose file; cleanup stopped.')
    return records


def advance_history(history, current, previous):
    """Keep deployment order, not image creation order; reruns do not evict rollbacks."""
    records = []
    for row in [current, *([previous] if previous else []), *history]:
        if row['image'] not in {r['image'] for r in records}:
            records.append(row)
    return records[:3]


def save_history(root, records):
    handle, name = tempfile.mkstemp(prefix='.image-retention.', dir=root)
    try:
        with os.fdopen(handle, 'w') as out:
            json.dump(records, out, indent=2)
            out.write('\n')
            out.flush()
            os.fsync(out.fileno())
        os.replace(name, root / '.image-retention.json')
    finally:
        if os.path.exists(name):
            os.unlink(name)


def active_image(root, env):
    if env == 'main':
        values = [line.removeprefix('API_IMAGE=') for line in (root / '.env').read_text().splitlines()
                  if line.startswith('API_IMAGE=')]
        if len(values) != 1:
            raise ValueError('Expected exactly one Main API_IMAGE; cleanup stopped.')
        ref = values[0]
    else:
        values = (root / '.active-release').read_text().splitlines()
        if len(values) != 2 or not COMPOSE.fullmatch(values[0] + '/compose.yml'):
            raise ValueError('Invalid Dev active release; cleanup stopped.')
        ref = values[1]
    current_id = image_id(ref)
    actual = docker('container', 'inspect', '--format',
                    '{{.Image}} {{.State.Status}} {{.State.Health.Status}}', 'capstone-backend-' + env)
    if actual != current_id + ' running healthy':
        raise ValueError('Active backend differs from recorded healthy release; cleanup stopped.')
    return ref


def inventory():
    images = []
    for iid in sorted(set(docker('image', 'ls', '-aq', '--no-trunc').split())):
        images.append(json.loads(docker('image', 'inspect', '--format',
            '{"id":{{json .Id}},"digests":{{json .RepoDigests}},"tags":{{json .RepoTags}},"created":{{json .Created}}}', iid)))
    return images


def container_images():
    # Protect stopped containers as well as running ones.
    return {docker('container', 'inspect', '--format', '{{.Image}}', cid)
            for cid in docker('ps', '-aq').split()}


def live_refs(iid):
    # Removing a tag can also remove its digest alias (especially with containerd).
    if iid not in set(docker('image', 'ls', '-aq', '--no-trunc').split()):
        return set()
    return set(json.loads(docker('image', 'inspect', '--format', '{{json .RepoDigests}}', iid)) or []) | set(
        json.loads(docker('image', 'inspect', '--format', '{{json .RepoTags}}', iid)) or [])


def owned(ref):
    return (ref.startswith(REPOSITORY + '@sha256:') or ref.startswith(REPOSITORY + ':')
            or re.fullmatch(r'capstone-backend-main@sha256:[a-f0-9]{64}', ref) is not None
            or re.fullmatch(r'capstone-backend-main:[a-f0-9]{40}(?:-r[0-9]+)?', ref) is not None)


def candidates(images, protected, now):
    selected = []
    for image in images:
        refs = sorted(set((image['digests'] or []) + (image['tags'] or [])))
        if image['id'] in protected or not refs or not all(owned(ref) for ref in refs):
            continue
        created = dt.datetime.fromisoformat(image['created'].replace('Z', '+00:00'))
        # A recent pull may belong to an in-flight/manual release. Give it 24 hours.
        if created > now - dt.timedelta(hours=24):
            continue
        selected.append((image['id'], refs))
    return selected


def clean(root, apply=False, record=None, release=None, previous=None, previous_compose=None):
    histories = {env: load_history(root / ('backend-' + env)) for env in ('main', 'dev')}
    active = {env: active_image(root / ('backend-' + env), env) for env in histories}
    if record:
        current = {'image': active[record], 'compose': release + '/compose.yml'}
        prior = {'image': previous, 'compose': previous_compose} if previous else None
        for row in [current, *([prior] if prior else [])]:
            if not COMPOSE.fullmatch(row['compose']) or not (root / ('backend-' + record) / row['compose']).is_file():
                raise ValueError('Missing release Compose file; cleanup stopped.')
        histories[record] = advance_history(histories[record], current, prior)
    protected = container_images()
    for env, rows in histories.items():
        protected.add(image_id(active[env]))
        for row in rows:
            protected.add(image_id(row['image']))
    # All state and image lookups must succeed before the first deletion.
    selected = candidates(inventory(), protected, dt.datetime.now(dt.timezone.utc))
    if apply and record:
        save_history(root / ('backend-' + record), histories[record])
    print(f'Backend image cleanup: {len(selected)} old images; current and two rollback releases per environment protected.', flush=True)
    for iid, refs in selected:
        if not apply:
            print('Would remove ' + iid)
            continue
        if iid in container_images():
            raise ValueError('A candidate became referenced by a container; cleanup stopped.')
        for ref in refs:
            if ref not in live_refs(iid):
                continue
            # No --force, no system/image/volume prune, no container operations.
            subprocess.run(['docker', 'image', 'rm', ref], check=True, stdout=subprocess.DEVNULL)
        print('Removed ' + iid, flush=True)


@contextlib.contextmanager
def locks(root):
    import fcntl
    with contextlib.ExitStack() as stack:
        for path in [root / 'backend-main/.deploy.lock', root / 'backend-dev/.deploy.lock', root / '.backend-images.lock']:
            handle = stack.enter_context(path.open('a'))
            fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--apply', action='store_true', help='Default is a read-only dry run.')
    parser.add_argument('--record', choices=('main', 'dev'))
    parser.add_argument('--release')
    parser.add_argument('--previous-image')
    parser.add_argument('--previous-compose')
    parser.add_argument('--deployment-lock-held', action='store_true')
    args = parser.parse_args()
    if args.record and (not args.apply or not args.release or not args.deployment_lock_held):
        parser.error('Recording requires --apply, --release and deployment locks.')
    with contextlib.nullcontext() if args.deployment_lock_held else locks(ROOT):
        clean(ROOT, args.apply, args.record, args.release, args.previous_image, args.previous_compose)


if __name__ == '__main__':
    main()
