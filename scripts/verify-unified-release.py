#!/usr/bin/env python3
"""Verify every release artifact and trust link before public publication."""
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import zipfile


def legacy_verifier():
    spec = importlib.util.spec_from_file_location("legacy_neptune_unified", Path(__file__).resolve().parents[1] / "legacy/neptune/scripts/verify-unified-release.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def release_artifacts(tag):
    if tag.startswith("neptune-v"):
        return legacy_verifier().release_artifacts(tag)
    if not re.fullmatch(r"hyperion-v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", tag):
        raise ValueError("Invalid Hyperion release tag")
    version = tag.removeprefix("hyperion-v")
    # Servitor owns Linux host backup from 0.2.4 onward. Older signed triplets
    # retain their original mandatory inventory; no missing legacy Linux input
    # can be relabelled as an optional artifact.
    if tuple(map(int, version.split('-')[0].split('.'))) < (0, 3, 0):
        raise ValueError("Hyperion releases start at0.3.0; older families require their original Neptune tag")
    legacy_linux = False
    return ([
        (f"hyperion-linux-{version}-linux-x64.tar.gz", "hyperion-linux", "linux-x64", "hyperion-linux-release-linux-x64.json"),
        (f"hyperion-linux-{version}-linux-arm64.tar.gz", "hyperion-linux", "linux-arm64", "hyperion-linux-release-linux-arm64.json"),
    ] if legacy_linux else []) + [
        (f"hyperion-windows-{version}-win-x64.zip", "hyperion-windows", "win-x64", "hyperion-windows-release.json"),
    ]


def verify(directory):
    if os.environ["GITHUB_REF_NAME"].startswith("neptune-v"):
        return legacy_verifier().verify(directory)
    tag = os.environ["GITHUB_REF_NAME"]
    repository = os.environ["GITHUB_REPOSITORY"]
    version = tag.removeprefix("hyperion-v")
    artifacts = release_artifacts(tag)
    key = (directory / "hyperion.pem").read_bytes()
    if not key:
        raise ValueError("Missing Hyperion trust key")
    with zipfile.ZipFile(directory / f"hyperion-windows-{version}-win-x64.zip") as archive:
        if archive.read("release-trust/hyperion.pem") != key:
            raise ValueError("Windows bundle trust key differs from release trust key")
    for name, product, runtime, manifest_name in artifacts:
        artifact = directory / name
        if not artifact.is_file() or artifact.stat().st_size == 0:
            raise ValueError(f"Missing release artifact: {name}")
        checksum_lines = (directory / f"{name}.sha256").read_text(encoding="utf-8").strip().splitlines()
        if len(checksum_lines) != 1:
            raise ValueError(f"Invalid checksum file: {name}")
        match = re.fullmatch(r"([a-fA-F0-9]{64})\s+([^\\/]+)", checksum_lines[0])
        if not match or match[2] != name:
            raise ValueError(f"Checksum identity mismatch: {name}")
        actual = hashlib.sha256(artifact.read_bytes()).hexdigest()
        if actual != match[1].lower():
            raise ValueError(f"Checksum mismatch: {name}")
        manifest_path = directory / manifest_name
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        if (
            manifest.get("schema") != "exocortex.hyperion.release.v1"
            or manifest.get("product") != product
            or manifest.get("runtime") != runtime
            or manifest.get("version") != version
            or manifest.get("artifact") != name
            or manifest.get("sha256") != actual
            or manifest.get("size") != artifact.stat().st_size
            or manifest.get("url") != f"https://github.com/{repository}/releases/download/{tag}/{name}"
        ):
            raise ValueError(f"Manifest contract mismatch: {manifest_name}")
        subprocess.run(
            [sys.executable, "scripts/verify-release-manifest.py", str(manifest_path), str(directory / f"{manifest_name}.sig.json"), str(directory / "hyperion.pem")],
            check=True,
        )
    windows_spec = importlib.util.spec_from_file_location("windows_release", Path(__file__).resolve().parents[1] / "packaging/windows/windows_release.py")
    windows = importlib.util.module_from_spec(windows_spec)
    windows_spec.loader.exec_module(windows)
    windows.verify_bundle(directory, version, repository, os.environ.get("GITHUB_SHA"))
    subprocess.run(
        [sys.executable, "scripts/verify-release-manifest.py", str(directory / "hyperion-windows-bundle.json"), str(directory / "hyperion-windows-bundle.json.sig.json"), str(directory / "hyperion.pem")],
        check=True,
    )
    print("PASS unified Hyperion release artifacts, checksums, signed Windows variants and shared payload identity")


if __name__ == "__main__":
    try:
        if len(sys.argv) == 3 and sys.argv[1] == "--targets":
            legacy = any(product == "hyperion-linux" for _, product, _, _ in release_artifacts(sys.argv[2]))
            print("legacy_linux=" + str(legacy).lower())
        else:
            verify(Path(sys.argv[1] if len(sys.argv) > 1 else "release"))
    except (OSError, ValueError, KeyError, zipfile.BadZipFile, subprocess.CalledProcessError) as error:
        print(f"Hyperion release verification: {error}", file=sys.stderr)
        sys.exit(1)
