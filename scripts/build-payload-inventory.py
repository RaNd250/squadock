#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-or-later
"""Deterministic managed-payload inventory generator for a verified CI directory.
Never signs a release. Does not follow symlinks, junctions or ordinary reparse points.
"""
import argparse
import hashlib
import os
import re
import stat
from pathlib import Path

NAME = "PACKAGE-FILES.SHA256"
HELPER_NAME = "HELPER-FILES.SHA256"
MAX_FILES = 4096
MAX_PATH = 240
SEGMENT = re.compile(r"[A-Za-z0-9._+\-]+\Z")
DEVICE = re.compile(r"(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\Z", re.I)


def safe_relative(path):
    return 0 < len(path) <= MAX_PATH and all(
        SEGMENT.fullmatch(part) and part not in (".", "..") and not part.endswith(".")
        and not DEVICE.fullmatch(part.split('.')[0]) for part in path.split('/'))


def ordinary(path, directory=False):
    info = path.lstat()
    if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
        raise ValueError(f"Reparse/symlink not permitted: {path.name}")
    if not (stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode)):
        raise ValueError(f"Unexpected file type: {path.name}")
    if not directory and info.st_nlink != 1:
        raise ValueError(f"Multiple hard links not permitted: {path.name}")
    return info


def generate(root, kind="app"):
    names = {"app": NAME, "helper": HELPER_NAME}
    if kind not in names:
        raise ValueError("Invalid managed inventory kind.")
    inventory_name = names[kind]
    root = Path(root).absolute()
    for directory in [root, *root.parents]:
        ordinary(directory, True)
    output = root / inventory_name
    if output.exists() or output.is_symlink():
        raise ValueError("Refusing to overwrite an existing inventory.")
    entries = {}
    def walk_error(exc):
        raise exc
    for directory, subdirs, files in os.walk(root, followlinks=False, onerror=walk_error):
        folder = Path(directory)
        for name in subdirs:
            ordinary(folder / name, True)
        for name in files:
            path = folder / name
            before = ordinary(path)
            relative = path.relative_to(root).as_posix()
            if not safe_relative(relative) or relative.lower() in (NAME.lower(), HELPER_NAME.lower()) or relative.lower() in entries:
                raise ValueError(f"Unsafe or duplicate managed path: {relative}")
            if len(entries) >= MAX_FILES:
                raise ValueError("Too many managed files.")
            h = hashlib.sha256()
            with path.open('rb') as source:
                for block in iter(lambda: source.read(1024 * 1024), b''):
                    h.update(block)
            after = ordinary(path)
            if (before.st_size, before.st_mtime_ns, before.st_ino) != (after.st_size, after.st_mtime_ns, after.st_ino):
                raise ValueError(f"Managed file changed during inventory: {relative}")
            entries[relative.lower()] = (relative, h.hexdigest())
    if not entries:
        raise ValueError("Empty managed payload.")
    data = ''.join(f'{digest}  {path}\n' for path, digest in sorted(entries.values())).encode('ascii')
    if len(data) > 1024 * 1024:
        raise ValueError("Inventory exceeds bound.")
    with output.open('xb') as f:
        f.write(data)
        f.flush()
        os.fsync(f.fileno())
    return len(entries), hashlib.sha256(data).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory')
    parser.add_argument("--kind", choices=("app", "helper"), default="app")
    args = parser.parse_args()
    count, digest = generate(args.directory, args.kind)
    print(f"Verified CI managed payload inventory: files={count} sha256={digest}")


if __name__ == '__main__':
    main()
