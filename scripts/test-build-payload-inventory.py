#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-or-later
import hashlib
import importlib.util
import os
import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path

spec = importlib.util.spec_from_file_location('payload_inventory', Path(__file__).with_name('build-payload-inventory.py'))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class InventoryTests(unittest.TestCase):
    def test_exact_canonical_hash_and_order(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            (root/'b.exe').write_bytes(b'B')
            (root/'Assets').mkdir(); (root/'Assets'/'a.png').write_bytes(b'A')
            count, digest = module.generate(root)
            expected = (f"{hashlib.sha256(b'A').hexdigest()}  Assets/a.png\n"
                        f"{hashlib.sha256(b'B').hexdigest()}  b.exe\n").encode('ascii')
            self.assertEqual(2, count)
            self.assertEqual(expected, (root/module.NAME).read_bytes())
            self.assertEqual(hashlib.sha256(expected).hexdigest(), digest)
            with self.assertRaises(ValueError): module.generate(root)

    def test_separate_helper_inventory(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d); (root/'Squadock.UpdateHelper.exe').write_bytes(b'helper')
            count, digest = module.generate(root, 'helper')
            self.assertEqual(1, count)
            self.assertEqual(hashlib.sha256((root/module.HELPER_NAME).read_bytes()).hexdigest(), digest)
            self.assertFalse((root/module.NAME).exists())

    def test_duplicate_case_and_reserved_path_refused(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d); (root/'A.exe').write_bytes(b'A'); (root/'a.exe').write_bytes(b'B')
            # Default NTFS directories are case-insensitive: the second
            # pathname refers to the same file and cannot create a collision.
            # Exercise the actual enumeration rejection with a simulated
            # duplicate enumeration on that filesystem, preserving the real
            # case-sensitive filesystem test elsewhere. No generator bypass.
            if len(list(root.iterdir())) == 1:
                with patch.object(module.os, 'walk', return_value=[(root, [], ['A.exe', 'a.exe'])]):
                    with self.assertRaises(ValueError): module.generate(root)
            else:
                with self.assertRaises(ValueError): module.generate(root)
        for path in ('../bad.exe', 'C:/bad.exe', 'A//bad.exe', 'NUL.dll', 'A/COM1', 'A/file.', 'A/file:stream'):
            self.assertFalse(module.safe_relative(path), path)

    def test_symlink_and_hardlink_refused(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d); (root/'file.exe').write_bytes(b'A'); (root/'copy.exe').symlink_to(root/'file.exe')
            with self.assertRaises(ValueError): module.generate(root)
            (root/'copy.exe').unlink(); os.link(root/'file.exe', root/'copy.exe')
            with self.assertRaises(ValueError): module.generate(root)


if __name__ == '__main__': unittest.main()
