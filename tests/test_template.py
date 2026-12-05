import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location('validator', ROOT / 'scripts/validate-template.py')
validator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(validator)


class TemplateTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        for name in ('amp', 'docs', 'config'):
            shutil.copytree(ROOT / name, self.root / name)

    def tearDown(self):
        self.temp.cleanup()

    def test_template(self):
        self.assertEqual(validator.validate(self.root), (44, 21))

    def test_player_markers_match_join_leave_regex(self):
        import re
        kvp = dict(l.split('=', 1) for l in (self.root / 'amp/scrapmechanic.kvp').read_text().splitlines() if l and not l.startswith('#'))
        # AMP (.NET) names groups (?<name>); Python needs (?P<name>).
        join_re, leave_re = (kvp[k].replace('(?<', '(?P<') for k in ('Console.UserJoinRegex', 'Console.UserLeaveRegex'))
        join = re.fullmatch(join_re, 'SM_PLAYER_JOINED userid=76561198049791162 username=syznow')
        self.assertEqual((join['userid'], join['username']), ('76561198049791162', 'syznow'))
        left = re.fullmatch(leave_re, 'SM_PLAYER_LEFT userid=76561198049791162 username=76561198049791162')
        self.assertEqual(left['userid'], '76561198049791162')
        for line in ['SMLOG 14:26:03 [Network] \tState: Finding Route -> Connected', 'SM_PROCESS_RUNNING multiplayer_readiness=unverified']:
            self.assertIsNone(re.fullmatch(join_re, line))
            self.assertIsNone(re.fullmatch(leave_re, line))

    def test_invented_key_rejected(self):
        path = self.root / 'amp/scrapmechanic.kvp'
        path.write_text(path.read_text() + '\nApp.InventedSafetySwitch=True\n')
        with self.assertRaises(AssertionError):
            validator.validate(self.root)

    def test_force_kill_rejected(self):
        path = self.root / 'amp/scrapmechanic.kvp'
        path.write_text(path.read_text().replace('App.ExitMethod=String', 'App.ExitMethod=Kill'))
        with self.assertRaises(AssertionError):
            validator.validate(self.root)

    def test_setting_drift_rejected(self):
        path = self.root / 'config/host-settings.example.json'
        data = json.loads(path.read_text())
        data['Arguments'] = '-different'
        path.write_text(json.dumps(data))
        with self.assertRaises(AssertionError):
            validator.validate(self.root)


if __name__ == '__main__':
    unittest.main()
