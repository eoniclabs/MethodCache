#!/usr/bin/env python3
"""Create and check the package bundle passed from Woodpecker to NuGet publishing."""

import argparse
import hashlib
import json
from pathlib import Path
import re
import sys
import zipfile

PACKAGE_IDS = (
    "MethodCache", "MethodCache.AspNetCore", "MethodCache.EntityFrameworkCore",
    "MethodCache.HttpCaching", "MethodCache.OpenTelemetry", "MethodCache.PostgreSql",
    "MethodCache.Redis", "MethodCache.Serialization.MessagePack", "MethodCache.SqlServer",
    "MethodCache.Testing",
)
VERSION = re.compile(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9]+(?:[.-][A-Za-z0-9]+)*)?")
SHA = re.compile(r"[0-9a-f]{40}")
DIGEST = re.compile(r"[0-9a-f]{64}")
PIPELINE = re.compile(r"[1-9][0-9]*")
MAX_PACKAGE_SIZE = 25 * 1024 * 1024
MANIFEST = "manifest.json"


def package_names(version):
    if not VERSION.fullmatch(version):
        raise ValueError(f"Invalid release version: {version}")
    return sorted(f"{package}.{version}.{extension}"
                  for package in PACKAGE_IDS for extension in ("nupkg", "snupkg"))


def create(archive_path, packages, version, commit, pipeline):
    names = package_names(version)
    if not SHA.fullmatch(commit) or not PIPELINE.fullmatch(pipeline):
        raise ValueError("A full commit SHA and Woodpecker pipeline number are required")
    if set(names) != {item.name for item in packages.iterdir()}:
        raise ValueError("Expected exactly ten packages and their ten symbol packages")
    manifest = {"version": version, "commit": commit, "pipeline": pipeline, "files": {}}
    with zipfile.ZipFile(archive_path, "x") as archive:
        for name in names:
            package = packages / name
            if not package.is_file() or package.is_symlink() or not 0 < package.stat().st_size <= MAX_PACKAGE_SIZE:
                raise ValueError(f"Invalid package file: {name}")
            data = package.read_bytes()
            manifest["files"][name] = hashlib.sha256(data).hexdigest()
            archive.writestr(name, data)
        archive.writestr(MANIFEST, json.dumps(manifest, sort_keys=True) + "\n")


def verify(archive_path, version, commit, output=None):
    names = package_names(version)
    with zipfile.ZipFile(archive_path) as archive:
        if sorted(archive.namelist()) != sorted([*names, MANIFEST]):
            raise ValueError("The archive must contain exactly the expected package pairs and manifest")
        if archive.getinfo(MANIFEST).file_size > 8192:
            raise ValueError("Oversized release manifest")
        manifest = json.loads(archive.read(MANIFEST))
        if (manifest["version"] != version or manifest["commit"] != commit
                or not SHA.fullmatch(commit) or not PIPELINE.fullmatch(manifest["pipeline"])
                or sorted(manifest["files"]) != names):
            raise ValueError("Release manifest does not match the requested tag and package list")
        for name in names:
            digest = manifest["files"][name]
            if not DIGEST.fullmatch(digest) or not 0 < archive.getinfo(name).file_size <= MAX_PACKAGE_SIZE:
                raise ValueError(f"Invalid package record: {name}")
            if hashlib.sha256(archive.read(name)).hexdigest() != digest:
                raise ValueError(f"Invalid package digest: {name}")
        if output is not None:
            output.mkdir()
            for name in names:
                (output / name).write_bytes(archive.read(name))
    return manifest["pipeline"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    pack = commands.add_parser("create")
    check = commands.add_parser("verify")
    for command in (pack, check):
        command.add_argument("archive", type=Path)
        command.add_argument("version")
        command.add_argument("commit")
    pack.add_argument("pipeline")
    pack.add_argument("packages", type=Path)
    check.add_argument("--output", type=Path)
    args = parser.parse_args()
    try:
        if args.command == "create":
            create(args.archive, args.packages, args.version, args.commit, args.pipeline)
        else:
            print(verify(args.archive, args.version, args.commit, args.output))
    except (OSError, ValueError, TypeError, KeyError, zipfile.BadZipFile) as error:
        print(f"Invalid MethodCache release bundle: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
