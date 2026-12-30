import importlib.util
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location('agent_ops', Path(__file__).with_name('agent-ops.py'))
ops = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ops)


class AgentOpsTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.old = (ops.ROOT, ops.CONFIG, ops.RECEIPTS)
        ops.ROOT = self.root
        ops.CONFIG = self.root / '.github' / 'agent-areas.json'
        ops.RECEIPTS = self.root / '.github' / 'agent-inspections'
        self.addCleanup(self.restore)
        (self.root / '.github').mkdir()
        (self.root / 'src').mkdir()
        (self.root / 'src' / 'main.py').write_text('x = 1  # TODO investigate\n')
        ops.CONFIG.write_text(json.dumps({'schema': 1, 'repository': 'example/repo', 'areas': {'main-code': ['src']}}))
        for cmd in (('init', '-b', 'main'), ('add', '.'),
                    ('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid', 'commit', '-m', 'base')):
            subprocess.run(['git', '-C', str(self.root), *cmd], check=True, capture_output=True)
        subprocess.run(['git', '-C', str(self.root), 'remote', 'add', 'origin', str(self.root)], check=True)
        subprocess.run(['git', '-C', str(self.root), 'update-ref', 'refs/remotes/origin/main', ops.git('rev-parse', 'HEAD')], check=True)

    def restore(self):
        ops.ROOT, ops.CONFIG, ops.RECEIPTS = self.old

    def test_scan_unreviewed_and_no_remote_authority(self):
        result = ops.scan()
        self.assertFalse(result['remote_verified'])
        self.assertEqual(result['areas'][0]['status'], 'NEEDS_REINSPECTION')
        self.assertEqual(result['areas'][0]['hints'][0]['kind'], 'TODO')

    def test_receipt_becomes_stale_after_code_change(self):
        result = ops.receipt('main-code', 'Inspected src/main.py; unit checks run')
        self.assertEqual(result['receipt']['area'], 'main-code')
        self.assertEqual(ops.scan()['areas'][0]['status'], 'WORKTREE_REVIEW_REQUIRED')
        self.assertTrue(ops.scan()['areas'][0]['receipt_worktree_changed'])
        ops.git('add', '.github/agent-inspections')
        ops.git('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid', 'commit', '-m', 'receipt')
        self.assertEqual(ops.scan()['areas'][0]['status'], 'REVIEWED_UNCHANGED')
        (self.root / 'src' / 'main.py').write_text('x = 2\n')
        subprocess.run(['git', '-C', str(self.root), 'add', '.'], check=True)
        subprocess.run(['git', '-C', str(self.root), '-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid', 'commit', '-m', 'next'], check=True, capture_output=True)
        row = ops.scan()['areas'][0]
        self.assertEqual(row['status'], 'NEEDS_REINSPECTION')
        self.assertEqual(row['changes_since_review'], 1)

    def commit_review_receipt(self):
        ops.receipt('main-code', 'Inspected committed source')
        ops.git('add', '.github/agent-inspections')
        ops.git('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid',
                'commit', '-m', 'review evidence')

    def test_dirty_source_is_not_reviewed_unchanged(self):
        self.commit_review_receipt()
        # Same committed HEAD: unstaged, staged, and worktree cancellation
        # of an index change must all remain visible.
        source = self.root / 'src' / 'main.py'
        for stage in (False, True):
            source.write_text('x = 2\n')
            if stage:
                ops.git('add', 'src/main.py')
            row = ops.scan()['areas'][0]
            self.assertEqual(row['status'], 'WORKTREE_REVIEW_REQUIRED')
            self.assertEqual(row['changes_since_review'], 0)
            self.assertEqual(row['worktree_changes'], 1)
        source.write_text('x = 1  # TODO investigate\n')
        row = ops.scan()['areas'][0]
        self.assertEqual(row['status'], 'WORKTREE_REVIEW_REQUIRED')

    def test_untracked_source_and_rename_are_visible_without_global_block(self):
        self.commit_review_receipt()
        (self.root / 'unrelated.txt').write_text('outside area')
        self.assertEqual(ops.scan()['areas'][0]['status'], 'REVIEWED_UNCHANGED')
        new = self.root / 'src' / ' new name.py'
        new.write_text('x = 3\n')
        self.assertEqual(ops.scan()['areas'][0]['status'], 'WORKTREE_REVIEW_REQUIRED')
        new.unlink()
        ops.git('mv', 'src/main.py', 'outside.py')
        row = ops.scan()['areas'][0]
        self.assertEqual(row['status'], 'WORKTREE_REVIEW_REQUIRED')
        self.assertEqual(row['worktree_changes'], 1)

    def test_committed_unicode_and_newline_paths_trigger_review(self):
        names = ['src/한글.py', 'src/line\nbreak.py']
        for name in names:
            (self.root / name).write_text('x = 1\n')
        ops.git('add', 'src')
        ops.git('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid',
                'commit', '-m', 'new source names')
        self.commit_review_receipt()
        base = ops.git('rev-parse', 'HEAD')
        for name in names:
            (self.root / name).write_text('x = 2\n')
        ops.git('add', 'src')
        ops.git('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid',
                'commit', '-m', 'actual reviewed source changes')
        row = ops.scan()['areas'][0]
        self.assertEqual(row['worktree_changes'], 0)
        self.assertEqual(row['changes_since_review'], 2)
        self.assertEqual(row['status'], 'NEEDS_REINSPECTION')
        self.assertEqual(set(ops.changed(base)), set(names))

    def test_committed_move_preserves_both_review_paths(self):
        self.commit_review_receipt()
        base = ops.git('rev-parse', 'HEAD')
        (self.root / 'src' / 'keep.py').write_text('x = 4\n')
        ops.git('add', 'src/keep.py')
        ops.git('mv', 'src/main.py', 'moved.py')
        ops.git('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid',
                'commit', '-m', 'move source out of area')
        self.assertEqual(set(ops.changed(base)), {'src/main.py', 'moved.py', 'src/keep.py'})
        self.assertEqual(ops.scan()['areas'][0]['changes_since_review'], 2)

    def test_no_receipt_on_dirty_worktree(self):
        (self.root / 'src' / 'main.py').write_text('changed\n')
        with self.assertRaisesRegex(RuntimeError, 'dirty worktree'):
            ops.receipt('main-code', 'Unverified claim')

    def test_review_flags_missing_test_and_whitespace(self):
        (self.root / 'src' / 'main.py').write_text('x = 2  \n')
        subprocess.run(['git', '-C', str(self.root), 'add', '.'], check=True)
        subprocess.run(['git', '-C', str(self.root), '-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid', 'commit', '-m', 'bad whitespace'], check=True, capture_output=True)
        report = ops.independent_review('origin/main')
        self.assertFalse(report['diff_check_pass'])
        self.assertTrue(report['warnings'])

    def test_remote_scan_prioritizes_unoccupied_unreviewed_area(self):
        for directory, name in [('available', 'x.py'), ('reviewed', 'y.py')]:
            path = self.root / directory
            path.mkdir()
            (path / name).write_text('x = 1\n')
        ops.CONFIG.write_text(json.dumps({
            'schema': 1, 'repository': 'example/repo',
            'areas': {'main-code': ['src'], 'available-code': ['available'],
                      'reviewed-code': ['reviewed']},
        }))
        subprocess.run(['git', '-C', str(self.root), 'add', '.'], check=True)
        subprocess.run(['git', '-C', str(self.root), '-c', 'user.name=Tester',
                        '-c', 'user.email=t@example.invalid', 'commit', '-m', 'areas'],
                       check=True, capture_output=True)
        ops.receipt('reviewed-code', 'Reviewed unchanged source')
        ops.git('add', '.github/agent-inspections')
        ops.git('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid', 'commit', '-m', 'receipt')
        self.assertEqual(ops.scan()['areas'][0]['area'], 'main-code')
        with patch.object(ops, 'open_prs', return_value=[]), \
             patch.object(ops, 'pr_areas', return_value={
                 'main-code': [{'number': 12, 'branch': 'agent/other/task'}]}):
            rows = ops.scan(remote=True)['areas']
        self.assertEqual([row['area'] for row in rows],
                         ['available-code', 'main-code', 'reviewed-code'])
        self.assertEqual(rows[1]['status'], 'ACTIVE_PR_CHECK_BEFORE_WORK')
        self.assertGreater(rows[1]['score'], rows[0]['score'])
        self.assertEqual(rows[1]['active_prs'][0]['number'], 12)

    def test_remote_occupied_area_blocks_preflight(self):
        old = ops.git('rev-parse', 'origin/main')
        with patch.object(ops, 'api', return_value={'commit': {'sha': old}}), \
             patch.object(ops, 'open_prs', return_value=[{'number': 12, 'head': {'ref': 'agent/other/task'}}]), \
             patch.object(ops, 'pr_areas', return_value={'main-code': [{'number': 12, 'branch': 'agent/other/task'}]}):
            result = ops.preflight('main-code', 'agent/main-code/new-work', None)
        self.assertEqual(result['result'], 'CONFLICT_OR_REVIEW_REQUIRED')

    def advance_main(self):
        old = ops.git('rev-parse', 'HEAD')
        (self.root / 'src' / 'main.py').write_text('x = 2\n')
        ops.git('add', '.')
        ops.git('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid',
                'commit', '-m', 'new main')
        new = ops.git('rev-parse', 'HEAD')
        ops.git('update-ref', 'refs/remotes/origin/main', new)
        return old, new

    def preflight_without_prs(self, branch, remote):
        with patch.object(ops, 'api', return_value={'commit': {'sha': remote}}), \
             patch.object(ops, 'open_prs', return_value=[]):
            return ops.preflight('main-code', branch, None)

    def test_task_branch_accepts_literal_git_names_not_one_agent_prefix(self):
        for branch in ('claude/glb-models', 'june/map-native-regression-leads-20261229',
                       'feature/작업', 'topic', 'agent/' + 'a' * 130):
            with self.subTest(branch=branch):
                self.assertTrue(ops.task_branch_valid(branch))
        for branch in ('', 'HEAD', 'main', '-topic', '@{-1}', 'a..b', 'a//b',
                       'a b', 'a\0b', 'foo.lock', 'foo/', '.hidden'):
            with self.subTest(branch=branch):
                self.assertFalse(ops.task_branch_valid(branch))
        base = ops.git('rev-parse', 'HEAD')
        branch = 'june/own-task'
        ops.git('switch', '-c', branch)
        result = self.preflight_without_prs(branch, base)
        self.assertEqual(result['result'], 'NO_CONFLICT_OBSERVED_NOT_A_LOCK')
        self.assertEqual(result['target_head'], base)

    def test_preflight_detects_stale_checkout_after_fetch(self):
        old, new = self.advance_main()
        ops.git('switch', '--detach', old)
        result = self.preflight_without_prs('agent/main-code/new-work', new)
        self.assertEqual(result['result'], 'BASE_REVIEW_REQUIRED')
        self.assertEqual(result['worktree_head'], old)
        self.assertEqual(result['remote_main'], new)
        self.assertEqual(ops.git('rev-parse', 'HEAD'), old)

    def test_preflight_detects_stale_existing_target(self):
        old, new = self.advance_main()
        branch = 'agent/main-code/old-work'
        ops.git('branch', branch, old)
        result = self.preflight_without_prs(branch, new)
        self.assertEqual(result['result'], 'BASE_REVIEW_REQUIRED')
        self.assertEqual(result['target_head'], old)
        self.assertEqual(ops.git('rev-parse', 'HEAD'), new)

    def test_preflight_allows_ahead_checkout(self):
        _, new = self.advance_main()
        branch = 'agent/main-code/new-work'
        ops.git('switch', '-c', branch)
        (self.root / 'src' / 'main.py').write_text('x = 3\n')
        ops.git('add', '.')
        ops.git('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid',
                'commit', '-m', 'independent task')
        result = self.preflight_without_prs(branch, new)
        self.assertEqual(result['result'], 'NO_CONFLICT_OBSERVED_NOT_A_LOCK')

    def test_open_prs_paginates_beyond_old_cap(self):
        rows = [{'number': i} for i in range(1, 302)]
        with patch.object(ops, 'api', side_effect=[rows[:100], rows[100:200],
                                                  rows[200:300], rows[300:]]) as api:
            self.assertEqual(ops.open_prs('example/repo'), rows)
        self.assertEqual(api.call_count, 4)

    def test_pr_file_list_paginates_beyond_old_cap(self):
        pr = {'number': 42, 'head': {'ref': 'agent/other/task', 'sha': 'a' * 40},
              'base': {'sha': 'b' * 40}}
        rows = [{'filename': f'outside/{i}.py'} for i in range(300)]
        rows.append({'filename': 'src/main.py'})
        with patch.object(ops, 'api', side_effect=[rows[:100], rows[100:200],
                                                  rows[200:300], rows[300:],
                                                  dict(pr, changed_files=301)]):
            self.assertEqual(ops.pr_areas('example/repo', [pr], ops.config())['main-code'],
                             [{'number': 42, 'branch': 'agent/other/task'}])

    def test_multipage_files_reject_mixed_revision_with_equal_count(self):
        pr = {'number': 42, 'head': {'ref': 'agent/other/task', 'sha': 'a' * 40},
              'base': {'sha': 'b' * 40}}
        rows = [{'filename': f'outside/{i}.py'} for i in range(101)]
        detail = dict(pr, changed_files=101, head={'sha': 'c' * 40})
        with patch.object(ops, 'api', side_effect=[rows[:100], rows[100:], detail]):
            with self.assertRaisesRegex(RuntimeError, 'not proven complete'):
                ops.pr_areas('example/repo', [pr], ops.config())

    def test_pr_file_full_first_page_requires_count_and_revision_check(self):
        pr = {'number': 42, 'head': {'ref': 'agent/other/task', 'sha': 'a' * 40},
              'base': {'sha': 'b' * 40}}
        rows = [{'filename': f'outside/{i}.py'} for i in range(99)]
        rows.append({'filename': 'src/main.py'})
        with patch.object(ops, 'api', side_effect=[rows, [], dict(pr, changed_files=100)]) as api:
            self.assertEqual(ops.pr_areas('example/repo', [pr], ops.config())['main-code'],
                             [{'number': 42, 'branch': 'agent/other/task'}])
        self.assertEqual(api.call_count, 3)
        # If the omitted file belongs to main-code, a false empty area could
        # permit overlapping work. Reject the observed incomplete snapshot.
        outside = [{'filename': f'outside/{i}.py'} for i in range(100)]
        for detail in (dict(pr, changed_files=101),
                       dict(pr, changed_files=100, head={'sha': 'c' * 40})):
            with self.subTest(detail=detail), patch.object(ops, 'api', side_effect=[outside, [], detail]):
                with self.assertRaisesRegex(RuntimeError, 'not proven complete'):
                    ops.pr_areas('example/repo', [pr], ops.config())

    def test_exact_full_page_and_incomplete_or_repeated_pages(self):
        rows = [{'number': i} for i in range(1, 301)]
        pages = [rows[:100], rows[100:200], rows[200:]]
        with patch.object(ops, 'api', side_effect=pages + [[]]):
            self.assertEqual(ops.open_prs('example/repo'), rows)
        for tail in (pages[0], RuntimeError('GitHub live read failed'), {'message': 'error'}):
            with self.subTest(tail=type(tail)), patch.object(ops, 'api', side_effect=[pages[0], tail]):
                with self.assertRaises(RuntimeError):
                    ops.open_prs('example/repo')

    def test_pr_file_platform_limit_requires_exact_revision_and_count(self):
        pr = {'number': 42, 'head': {'ref': 'agent/other/task', 'sha': 'a' * 40},
              'base': {'sha': 'b' * 40}}
        rows = [{'filename': f'src/{i}.py'} for i in range(3000)]
        pages = [rows[i:i+100] for i in range(0, len(rows), 100)]
        good = dict(pr, changed_files=3000)
        with patch.object(ops, 'api', side_effect=pages + [good]) as api:
            self.assertTrue(ops.pr_areas('example/repo', [pr], ops.config())['main-code'])
        self.assertEqual(api.call_count, 31)
        for bad in (dict(good, changed_files=3001), dict(good, head={'sha': 'c' * 40}),
                    dict(good, base={'sha': 'c' * 40}), {'changed_files': 3000}):
            with self.subTest(bad=bad), patch.object(ops, 'api', side_effect=pages + [bad]):
                with self.assertRaisesRegex(RuntimeError, 'not proven complete'):
                    ops.pr_areas('example/repo', [pr], ops.config())

    def test_issue_claim_on_later_comment_page(self):
        old = ops.git('rev-parse', 'HEAD')
        first = [{'id': i, 'body': 'discussion'} for i in range(1, 101)]
        last = [{'id': 101, 'body': 'agent-claim'}]
        with patch.object(ops, 'api', side_effect=[
                {'commit': {'sha': old}}, [], {'state': 'open'}, first, last]):
            self.assertEqual(ops.preflight('main-code', 'agent/main-code/new-work', 7)['result'],
                             'CLAIM_HISTORY_CHECK_MANUALLY')

    def test_pr_areas_rejects_missing_or_empty_filenames(self):
        pr = {'number': 42, 'head': {'ref': 'agent/other/task'}}
        for payload in ([], [{'filename': ''}], [{'status': 'modified'}],
                        [{'filename': 42}], [42], [None]):
            with self.subTest(payload=payload), patch.object(ops, 'api', return_value=payload):
                with self.assertRaisesRegex(RuntimeError, r'PR #42 file'):
                    ops.pr_areas('example/repo', [pr], ops.config())

    def test_pr_areas_rejects_non_list_response_with_pr_number(self):
        pr = {'number': 42, 'head': {'ref': 'agent/other/task'}}
        with patch.object(ops, 'api', return_value={'message': 'error'}):
            with self.assertRaisesRegex(RuntimeError, r'PR #42 file response'):
                ops.pr_areas('example/repo', [pr], ops.config())

    def test_pr_areas_accepts_complete_file_list(self):
        pr = {'number': 42, 'head': {'ref': 'agent/other/task'}}
        with patch.object(ops, 'api', return_value=[{'filename': 'src/main.py'}]):
            occupied = ops.pr_areas('example/repo', [pr], ops.config())
        self.assertEqual(occupied['main-code'], [{'number': 42, 'branch': 'agent/other/task'}])

    def test_rename_occupies_both_source_and_destination_areas(self):
        pr = {'number': 42, 'head': {'ref': 'agent/other/task'}}
        cfg = {'areas': {'old-area': ['src'], 'new-area': ['dst']}}
        payload = [{'status': 'renamed', 'filename': 'dst/main.py',
                    'previous_filename': 'src/main.py'}]
        with patch.object(ops, 'api', return_value=payload):
            occupied = ops.pr_areas('example/repo', [pr], cfg)
        for area in cfg['areas']:
            self.assertEqual(occupied[area],
                             [{'number': 42, 'branch': 'agent/other/task'}])

    def test_incomplete_rename_fails_closed(self):
        pr = {'number': 42, 'head': {'ref': 'agent/other/task'}}
        for invalid in (None, '', 42):
            payload = [{'status': 'renamed', 'filename': 'dst/main.py',
                        'previous_filename': invalid}]
            with self.subTest(invalid=invalid), patch.object(ops, 'api', return_value=payload):
                with self.assertRaisesRegex(RuntimeError, r'PR #42 file'):
                    ops.pr_areas('example/repo', [pr], ops.config())

    def preflight_for_source(self, source, *, remote_sha="b" * 40, local_branch=False, checkout=True):
        branch = 'agent/main-code/my-task'
        old = ops.git('rev-parse', 'origin/main')
        if local_branch:
            ops.git('branch', branch, old)
            if checkout:
                ops.git('switch', branch)
        pr = {'number': 12, 'head': {'ref': branch, 'repo': source, 'sha': remote_sha}}
        files = [{'filename': 'docs/guide.md'},
                 {'filename': 'dst/moved.py', 'status': 'renamed', 'previous_filename': 'src/old.py'},
                 {'filename': 'src/main.py'}]
        with patch.object(ops, 'api', side_effect=[{'commit': {'sha': old}}, [pr], files]) as api:
            result = ops.preflight('main-code', branch, None)
        self.assertEqual(api.call_count, 3)
        return result

    def test_own_branch_is_not_foreign_lease(self):
        result = self.preflight_for_source({'full_name': 'Example/Repo'}, remote_sha=ops.git('rev-parse', 'HEAD'), local_branch=True)
        self.assertEqual(result['result'], 'NO_CONFLICT_OBSERVED_NOT_A_LOCK')
        self.assertIn('PRs only', result['warning'])
        self.assertIn('non-PR branches', result['warning'])

    def test_same_commit_other_branch_does_not_exclude_pr(self):
        result = self.preflight_for_source({'full_name': 'Example/Repo'},
            remote_sha=ops.git('rev-parse', 'HEAD'), local_branch=True, checkout=False)
        self.assertEqual(result['result'], 'CONFLICT_OR_REVIEW_REQUIRED')
        self.assertEqual(result['worktree_branch'], 'main')

    def test_same_repo_and_branch_without_local_ref_still_overlaps(self):
        result = self.preflight_for_source({'full_name': 'Example/Repo'})
        self.assertEqual(result['result'], 'CONFLICT_OR_REVIEW_REQUIRED')

    def test_same_repo_and_branch_at_different_head_still_overlaps(self):
        result = self.preflight_for_source({'full_name': 'Example/Repo'}, local_branch=True)
        self.assertEqual(result['result'], 'CONFLICT_OR_REVIEW_REQUIRED')

    def test_missing_remote_head_still_overlaps(self):
        result = self.preflight_for_source({'full_name': 'Example/Repo'}, remote_sha=None, local_branch=True)
        self.assertEqual(result['result'], 'CONFLICT_OR_REVIEW_REQUIRED')

    def test_same_branch_name_in_another_repo_or_unknown_source_still_overlaps(self):
        for source in ({'full_name': 'another/repo'}, None):
            with self.subTest(source=source):
                result = self.preflight_for_source(source)
                self.assertEqual(result['result'], 'CONFLICT_OR_REVIEW_REQUIRED')
                self.assertEqual(result['active_prs'], [{
                    'number': 12, 'branch': 'agent/main-code/my-task',
                    'head_repository': source['full_name'] if source else None,
                    'head_sha': 'b' * 40, 'paths': ['src/main.py', 'src/old.py'],
                }])

    def test_other_worktree_commit_cannot_exclude_existing_pr(self):
        base = ops.git('rev-parse', 'HEAD')
        branch = 'agent/main-code/other-worktree'
        ops.git('switch', '-c', branch)
        (self.root / 'src' / 'main.py').write_text('x = 3\n')
        ops.git('add', '.')
        ops.git('-c', 'user.name=Tester', '-c', 'user.email=t@example.invalid',
                'commit', '-m', 'task branch')
        target = ops.git('rev-parse', 'HEAD')
        ops.git('switch', 'main')
        pr = {'number': 12, 'head': {'ref': branch, 'repo': {'full_name': 'example/repo'}, 'sha': target}}
        with patch.object(ops, 'api', side_effect=[
                {'commit': {'sha': base}}, [pr], [{'filename': 'src/main.py'}]]):
            result = ops.preflight('main-code', branch, None)
        self.assertEqual(result['result'], 'CONFLICT_OR_REVIEW_REQUIRED')

    def test_test_file_names_are_recognized(self):
        self.assertIsNotNone(ops.TEST_NAME.search('scripts/test_agent_ops.py'))
        self.assertIsNotNone(ops.TEST_NAME.search('android/app/src/test/java/Test.kt'))
        self.assertIsNotNone(ops.TEST_NAME.search('launcher/LauncherTests.cs'))

    def test_unknown_area_or_traversal_is_rejected(self):
        with self.assertRaises(ValueError):
            ops.receipt('../bad', 'evidence')
        ops.CONFIG.write_text(json.dumps({'schema': 1, 'repository': 'example/repo', 'areas': {'main-code': ['../secrets']}}))
        with self.assertRaisesRegex(ValueError, 'Unsafe'):
            ops.scan()


if __name__ == '__main__':
    unittest.main()
