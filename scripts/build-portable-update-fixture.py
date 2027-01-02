#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-or-later
"""Build a read-only hosted QA ZIP from the exact published app inventory.
Not a release, not an installer, and never starts the app.
"""
import hashlib
import pathlib
import sys
import zipfile

root = pathlib.Path(sys.argv[1]).resolve(strict=True)
dest = pathlib.Path(sys.argv[2]).absolute()
inventory = root / "PACKAGE-FILES.SHA256"
entries = {}
for row in inventory.read_text(encoding="ascii").splitlines():
    digest, sep, rel = row.partition("  ")
    if not sep or len(digest) != 64 or rel in entries:
        raise ValueError("Invalid reviewed app inventory")
    path = root / pathlib.PurePosixPath(rel)
    if not path.is_file() or path.is_symlink() or path.resolve().relative_to(root).as_posix() != rel:
        raise ValueError("Unsafe actual app member")
    if hashlib.sha256(path.read_bytes()).hexdigest() != digest:
        raise ValueError("Actual app member differs from inventory")
    entries[rel] = path
actual = {p.relative_to(root).as_posix() for p in root.rglob("*") if p.is_file()}
if actual != set(entries) | {inventory.name}:
    raise ValueError("Unexpected actual app member")
with zipfile.ZipFile(dest, mode="x", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as z:
    for rel, path in sorted(entries.items() | {(inventory.name, inventory)}):
        z.write(path, arcname=rel)
print(f"Hosted local app-only ZIP created: {dest.name}, {dest.stat().st_size} bytes")
