"""Canonical release identity and explicit legacy bridge boundaries."""
from pathlib import Path
import importlib.util,json,tempfile,unittest,xml.etree.ElementTree as ET

ROOT=Path(__file__).resolve().parents[1]
def module(name,path):
    spec=importlib.util.spec_from_file_location(name,ROOT/path);value=importlib.util.module_from_spec(spec);spec.loader.exec_module(value);return value
windows=module('hyperion_windows','packaging/windows/windows_release.py')
unified=module('hyperion_unified','scripts/verify-unified-release.py')
public=module('hyperion_public','scripts/verify-published-release.py')

class HyperionReleaseTests(unittest.TestCase):
    def test_modern_only_windows_and_historical_triplet_inventory_remains_mandatory(self):
        self.assertEqual(1,len(unified.release_artifacts('hyperion-v0.3.0')))
        self.assertEqual(3,len(unified.release_artifacts('neptune-v0.2.3')))
        self.assertEqual(1,len(unified.release_artifacts('neptune-v0.2.5')))
        for bad in ['hyperion-v0.2.5','other-v0.3.0','neptune-vinvalid']:
            with self.subTest(bad=bad),self.assertRaises(ValueError):unified.release_artifacts(bad)
    def test_exact_eleven_canonical_assets_and_no_new_linux_package(self):
        names=public.asset_names('hyperion-v0.3.0')
        self.assertEqual(11,len(names));self.assertEqual(11,len(set(names)))
        self.assertTrue(all(name.startswith('hyperion') for name in names))
        self.assertIn('hyperion-windows-0.3.0-win-x64.msi',names)
        self.assertFalse(any('linux' in name or name=='bootstrap.sh' for name in names))
    def test_missing_or_changed_bridge_contract_is_rejected_before_payload_admission(self):
        with tempfile.TemporaryDirectory(prefix='hyperion-contract-') as tmp:
            root=Path(tmp)
            for key in [None,*windows.TRANSITION]:
                transition=dict(windows.TRANSITION)
                if key:transition[key]='unqualified'
                else:transition={}
                (root/windows.BUNDLE_MANIFEST).write_text(json.dumps({'transition':transition}),encoding='utf-8')
                with self.subTest(key=key),self.assertRaisesRegex(ValueError,'transition'):
                    windows.verify_bundle(root,'0.3.0','psewdon1m-exocortex/hyperion')
    def test_installer_reads_both_registrations_but_writes_only_canonical_user_keys(self):
        with tempfile.TemporaryDirectory(prefix='hyperion-msi-contract-') as tmp:
            root=Path(tmp);payload=root/'payload';(payload/'release-trust').mkdir(parents=True)
            (payload/'Hyperion.Windows.exe').write_bytes(b'authoring fixture; never executed')
            (payload/'release-trust/hyperion.pem').write_bytes(b'public key fixture')
            inventory=windows.make_inventory(payload,'0.3.0','a'*40,1)
            windows.author_msi(payload,inventory,root/'package.wxs')
            tree=ET.parse(root/'package.wxs');ns='{'+windows.WIX+'}'
            searches=[x.attrib for x in tree.iter(ns+'RegistrySearch')]
            self.assertTrue(any(x['Key']==r'Software\Exocortex\Neptune\Installer' for x in searches))
            self.assertTrue(any(x['Key']==r'Software\Exocortex\Hyperion\Installer' for x in searches))
            self.assertFalse(any('Neptune' in x.attrib['Key'] for x in tree.iter(ns+'RegistryValue')))
            customs=[x.attrib for x in tree.iter(ns+'Custom')]
            legacy=[x for x in customs if x['Action'].startswith('InitializeLegacy')]
            self.assertEqual(6,len(legacy))
            self.assertTrue(all('NOT HYPERION_PREVIOUS_INSTALLDIR' in x['Condition'] for x in legacy))
            actions={x.attrib['Id']:x.attrib for x in tree.iter(ns+'CustomAction')}
            self.assertEqual('[LEGACY_NEPTUNE_PREVIOUS_INSTALLDIR]',actions['InitializeLegacyINSTALLDIR']['Value'])
    def test_old_readiness_cannot_authorize_a_hyperion_release(self):
        with self.assertRaises(ValueError):windows.require_release_readiness(ROOT/'packaging/windows/hyperion-release-readiness.json')

if __name__=='__main__':unittest.main()
