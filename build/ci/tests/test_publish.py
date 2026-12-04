"""Protect the artifacts that cross from the builder to the publishing job."""

import importlib.util
import pathlib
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
