import datetime as dt
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location('cleanup_images', REPO / 'deploy/cleanup-images.py')
cleanup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cleanup)
NOW = dt.datetime(2026, 12, 9, tzinfo=dt.timezone.utc)


def ref(char):
    return cleanup.REPOSITORY + '@sha256:' + char * 64


def image(char, **kwargs):
    return dict(id='sha256:' + char * 64, digests=[ref(char)], tags=[], created='2026-12-01T00:00:00Z', **kwargs)


class RetentionTests(unittest.TestCase):
    def test_protects_current_and_rollback_image_ids_even_with_multiple_aliases(self):
        rows = [image('a'), image('b'), image('c'), image('d')]
        rows[0]['tags'] = [cleanup.REPOSITORY + ':another-alias']
        self.assertEqual([i[0] for i in cleanup.candidates(rows, {r['id'] for r in rows[:3]}, NOW)], [rows[3]['id']])

    def test_never_removes_sql_redis_mediamtx_or_unowned_aliases(self):
        rows = [image('a'), image('b'), image('c'), image('d')]
        for row, repository in zip(rows, ['mcr.microsoft.com/mssql/server', 'redis', 'bluenviron/mediamtx', 'other/backend']):
            row['tags'] = [repository + ':latest']
        self.assertEqual(cleanup.candidates(rows, set(), NOW), [])

    def test_recent_pull_and_unidentified_dangling_images_are_preserved(self):
        recent, dangling = image('a'), image('b')
        recent['created'] = '2026-12-08T23:59:59Z'
        dangling.update(digests=[], tags=[])
        self.assertEqual(cleanup.candidates([recent, dangling], set(), NOW), [])

    def test_legacy_backend_digest_and_tag_can_be_removed_without_force(self):
        row = image('a')
        row.update(digests=['capstone-backend-main@sha256:' + 'a' * 64], tags=['capstone-backend-main:' + 'b' * 40])
        self.assertEqual(len(cleanup.candidates([row], set(), NOW)), 1)

    def test_history_retains_two_previous_successes_and_rerun_does_not_evict(self):
        rows = [{'image': ref(c), 'compose': f'releases/{n}-1/compose.yml'} for n, c in enumerate('abcd', 1)]
        history = cleanup.advance_history(rows[1:], rows[0], rows[1])
        self.assertEqual(history, rows[:3])
        self.assertEqual(cleanup.advance_history(history, rows[0], rows[0]), rows[:3])

    def setUp(self):
        scratch = REPO / '.local/deploy-tests'
        scratch.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=scratch)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.histories = {}
        for env, char in [('main', 'a'), ('dev', 'b')]:
            root = self.root / ('backend-' + env)
            (root / 'releases/1-1').mkdir(parents=True)
            (root / 'releases/1-1/compose.yml').write_text('services: {}')
            self.histories[env] = [{'image': ref(char), 'compose': 'releases/1-1/compose.yml'}]
            cleanup.save_history(root, self.histories[env])

    def test_missing_history_fails_before_any_docker_mutation(self):
        (self.root / 'backend-dev/.image-retention.json').unlink()
        with patch.object(cleanup, 'docker') as docker, patch.object(cleanup.subprocess, 'run') as run:
            with self.assertRaises(FileNotFoundError):
                cleanup.clean(self.root, apply=True)
            docker.assert_not_called()
            run.assert_not_called()

    def test_missing_rollback_compose_fails_closed(self):
        (self.root / 'backend-main/releases/1-1/compose.yml').unlink()
        with patch.object(cleanup.subprocess, 'run') as run:
            with self.assertRaises(ValueError):
                cleanup.clean(self.root, apply=True)
            run.assert_not_called()

    def test_dry_run_never_deletes(self):
        with patch.object(cleanup, 'active_image', side_effect=lambda root, env: ref('a' if env == 'main' else 'b')), \
                patch.object(cleanup, 'image_id', side_effect=lambda r: r.split('@')[1]), \
                patch.object(cleanup, 'container_images', return_value=set()), \
                patch.object(cleanup, 'inventory', return_value=[image('c')]), \
                patch.object(cleanup.subprocess, 'run') as run:
            cleanup.clean(self.root)
            run.assert_not_called()

    def test_only_explicit_image_rm_is_issued(self):
        with patch.object(cleanup, 'active_image', side_effect=lambda root, env: ref('a' if env == 'main' else 'b')), \
                patch.object(cleanup, 'image_id', side_effect=lambda r: r.split('@')[1]), \
                patch.object(cleanup, 'container_images', return_value={'sha256:' + 'd' * 64}), \
                patch.object(cleanup, 'live_refs', return_value={ref('c')}), \
                patch.object(cleanup, 'inventory', return_value=[image('a'), image('b'), image('c'), image('d')]), \
                patch.object(cleanup.subprocess, 'run') as run:
            cleanup.clean(self.root, apply=True)
            run.assert_called_once_with(['docker', 'image', 'rm', ref('c')], check=True, stdout=cleanup.subprocess.DEVNULL)

    def test_tag_removal_that_also_removes_digest_does_not_fail_cleanup(self):
        row = image('c')
        row['tags'] = [cleanup.REPOSITORY + ':old']
        refs = set(row['tags'] + row['digests'])
        with patch.object(cleanup, 'active_image', side_effect=lambda root, env: ref('a' if env == 'main' else 'b')), \
                patch.object(cleanup, 'image_id', side_effect=lambda r: r.split('@')[1]), \
                patch.object(cleanup, 'container_images', return_value=set()), \
                patch.object(cleanup, 'inventory', return_value=[row]), \
                patch.object(cleanup, 'live_refs', side_effect=[refs, set()]), \
                patch.object(cleanup.subprocess, 'run') as run:
            cleanup.clean(self.root, apply=True)
            self.assertEqual(run.call_count, 1)

    def test_candidate_that_becomes_referenced_is_not_removed(self):
        with patch.object(cleanup, 'active_image', side_effect=lambda root, env: ref('a' if env == 'main' else 'b')), \
                patch.object(cleanup, 'image_id', side_effect=lambda r: r.split('@')[1]), \
                patch.object(cleanup, 'container_images', side_effect=[set(), {'sha256:' + 'c' * 64}]), \
                patch.object(cleanup, 'inventory', return_value=[image('c')]), \
                patch.object(cleanup.subprocess, 'run') as run:
            with self.assertRaises(ValueError):
                cleanup.clean(self.root, apply=True)
            run.assert_not_called()

    def test_missing_retained_image_aborts_entire_cleanup(self):
        with patch.object(cleanup, 'active_image', return_value=ref('a')), \
                patch.object(cleanup, 'container_images', return_value=set()), \
                patch.object(cleanup, 'image_id', side_effect=ValueError('missing image')), \
                patch.object(cleanup.subprocess, 'run') as run:
            with self.assertRaises(ValueError):
                cleanup.clean(self.root, apply=True)
            run.assert_not_called()

    def test_unhealthy_or_drifted_backend_aborts(self):
        root = self.root / 'backend-main'
        (root / '.env').write_text('API_IMAGE=' + ref('a') + '\n')
        with patch.object(cleanup, 'image_id', return_value='sha256:' + 'a' * 64), \
                patch.object(cleanup, 'docker', return_value='sha256:unexpected running healthy'):
            with self.assertRaises(ValueError):
                cleanup.active_image(root, 'main')


if __name__ == '__main__':
    unittest.main()
