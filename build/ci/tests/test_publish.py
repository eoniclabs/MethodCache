"""Protect the artifacts that cross from the builder to the publishing job."""

import importlib.util
import os
import pathlib
import subprocess
import tempfile
import unittest
import zipfile

MODULE = pathlib.Path(__file__).resolve().parents[1] / "release_bundle.py"
SPEC = importlib.util.spec_from_file_location("release_bundle", MODULE)
bundle = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(bundle)
VERSION = "1.0.0-rc.24"
COMMIT = "a" * 40


class ReleaseBundleTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = pathlib.Path(directory.name)
        self.packages = self.root / "packages"
        self.packages.mkdir()
        self.names = bundle.package_names(VERSION)
        for name in self.names:
            (self.packages / name).write_bytes(name.encode())
        self.archive = self.root / "methodcache-nuget.zip"

    def create(self):
        bundle.create(self.archive, self.packages, VERSION, COMMIT, "42")

    def test_exact_package_pairs_round_trip(self):
        self.create()
        output = self.root / "downloaded"
        self.assertEqual("42", bundle.verify(self.archive, VERSION, COMMIT, output))
        self.assertEqual(self.names, sorted(path.name for path in output.iterdir()))
        for name in self.names:
            self.assertEqual((self.packages / name).read_bytes(), (output / name).read_bytes())

    def test_missing_symbol_fails_before_bundle_is_created(self):
        (self.packages / self.names[-1]).unlink()
        with self.assertRaisesRegex(ValueError, "ten symbol packages"):
            self.create()
        self.assertFalse(self.archive.exists())

    def test_version_or_commit_mismatch_is_rejected(self):
        self.create()
        for version, commit in ((VERSION, "b" * 40), ("1.0.0", COMMIT)):
            with self.subTest(version=version, commit=commit), self.assertRaises(ValueError):
                bundle.verify(self.archive, version, commit)

    def test_unexpected_member_is_never_extracted(self):
        self.create()
        with zipfile.ZipFile(self.archive, "a") as archive:
            archive.writestr("../escaped", b"untrusted")
        output = self.root / "downloaded"
        with self.assertRaises(ValueError):
            bundle.verify(self.archive, VERSION, COMMIT, output)
        self.assertFalse(output.exists())

    def test_changed_package_is_rejected_before_extraction(self):
        self.create()
        changed = self.root / "changed.zip"
        with zipfile.ZipFile(self.archive) as source, zipfile.ZipFile(changed, "w") as target:
            for name in source.namelist():
                target.writestr(name, b"tampered" if name == self.names[0] else source.read(name))
        output = self.root / "downloaded"
        with self.assertRaisesRegex(ValueError, "Invalid package digest"):
            bundle.verify(changed, VERSION, COMMIT, output)
        self.assertFalse(output.exists())

    def test_publisher_stages_the_asset_before_making_the_release_public(self):
        self.create()
        release_dir = self.root / "releases" / COMMIT
        release_dir.mkdir(parents=True)
        self.archive.rename(release_dir / "42.zip")
        gh = self.root / "gh"
        gh.write_text("""#!/usr/bin/env python3
import json
import os
import pathlib
import shutil
import sys

root = pathlib.Path(os.environ["METHODCACHE_CI_STATE"])
asset = root / "methodcache-nuget.zip"
published = root / "published"
group, action, *options = sys.argv[1:]
if group == "api":
    if any("/statuses/" in arg for arg in sys.argv):
        print(json.dumps([[{"context": "ci/woodpecker-pilot/push/methodcache-main",
                            "state": "success",
                            "target_url": "https://ci.eoniclabs.com/repos/12/pipeline/42/1"}]]))
    else:
        print("a" * 40)
elif (group, action) == ("release", "view"):
    print(json.dumps({"isDraft": not published.exists(),
                      "assets": [{"name": asset.name}] if asset.exists() else []}))
elif (group, action) == ("release", "upload"):
    assert not published.exists() and not asset.exists()
    shutil.copyfile(options[1], asset)
elif (group, action) == ("release", "download"):
    shutil.copyfile(asset, pathlib.Path(options[options.index("--dir") + 1]) / asset.name)
elif (group, action) == ("release", "edit"):
    assert "--draft=false" in options and asset.is_file() and not published.exists()
    published.touch()
elif (group, action) == ("workflow", "run"):
    assert published.is_file(), "draft release assets are invisible to GitHub Actions"
else:
    raise SystemExit(f"Unexpected command: {sys.argv[1:]}")
""")
        gh.chmod(0o755)
        env = dict(os.environ, PATH=str(self.root) + os.pathsep + os.environ["PATH"],
                   METHODCACHE_CI_STATE=str(self.root))
        command = ["bash", str(MODULE.with_name("publish.sh")), f"v{VERSION}", "42"]
        for attempt in ("initial publish", "retry"):
            with self.subTest(attempt=attempt):
                result = subprocess.run(command, env=env, text=True, capture_output=True, timeout=15)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
