"""NTLM (MD4) known-answer tests."""

import unittest

from winrescue.sam import md4, nt_hash


class TestMD4(unittest.TestCase):
    def test_known_vectors(self):
        cases = [
            ("", "31d6cfe0d16ae931b73c59d7e0c089c0"),
            ("password", "8846f7eaee8fb117ad06bdd830b7586c"),
            ("Password123!", "2b576acbe6bcfda7294d6bd18041b8fe"),
        ]
        for plain, expected in cases:
            with self.subTest(plain=plain):
                self.assertEqual(md4(plain.encode("utf-16-le")).hex(), expected)

    def test_nt_hash_is_utf16le_md4(self):
        self.assertEqual(nt_hash("password").hex(), "8846f7eaee8fb117ad06bdd830b7586c")

    def test_digest_length(self):
        self.assertEqual(len(md4(b"some data here")), 16)


if __name__ == "__main__":
    unittest.main()
