"""Regression tests for source anchors. No repository or network required."""

import hashlib
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

if __package__:
    from .anchors import inspect_refs
else:
    from anchors import inspect_refs


def sha(text):
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


class AnchorTests(unittest.TestCase):
    key = "retry/step/03"

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name) / "app"
        self.path = self.root / "src" / "Example.cs"
        self.path.parent.mkdir(parents=True)
        self.path.write_bytes(b"before\nfirst\nsecond\nafter\n")
        self.refs = {self.key: "src/Example.cs:2-3"}
        self.saved = {self.key: sha("first\nsecond")}

    def test_inclusive_lines_utf8_crlf_and_no_trailing_newline(self):
        self.path.write_bytes("one\r\nраз\r\n two \r\n".encode())
        expected = {self.key: sha("раз\n two ")}
        self.assertEqual(inspect_refs(self.root, self.refs, {}), (expected, {}, []))
        self.path.write_bytes("one\nраз\n two ".encode())
        self.assertEqual(inspect_refs(self.root, self.refs, expected), (expected, {}, []))

    def test_unique_shift_and_second_pass(self):
        self.path.write_bytes(b"extra\n" + self.path.read_bytes())
        moved = {self.key: "src/Example.cs:3-4"}
        self.assertEqual(inspect_refs(self.root, self.refs, self.saved), (self.saved, moved, []))
        self.assertEqual(inspect_refs(self.root, moved, self.saved), (self.saved, {}, []))

    def test_shift_before_previous_range_now_past_eof(self):
        self.path.write_bytes(b"first\nsecond\n")
        moved = {self.key: "src/Example.cs:1-2"}
        self.assertEqual(inspect_refs(self.root, self.refs, self.saved), (self.saved, moved, []))

    def test_edit_within_range_never_moves(self):
        self.path.write_bytes(b"before\nfirst\nnew\nsecond\n")
        current = {self.key: sha("first\nnew")}
        self.assertEqual(inspect_refs(self.root, self.refs, self.saved), (current, {}, []))

    def test_two_matches_are_ambiguous(self):
        self.path.write_bytes(b"first\nsecond\nfirst\nsecond\n")
        current = {self.key: sha("second\nfirst")}
        self.assertEqual(inspect_refs(self.root, self.refs, self.saved), (current, {}, []))

    def test_single_line_test_and_allowed_subtrees(self):
        refs = {}
        for folder in ("tests", "tools", "config"):
            path = self.root / folder
            path.mkdir()
            (path / "file").write_bytes(b"other\nvalue\n")
            refs[folder + "/test/01"] = folder + "/file:1"
        saved = dict.fromkeys(refs, sha("value"))
        moves = {key: value[:-1] + "2" for key, value in refs.items()}
        self.assertEqual(inspect_refs(self.root, refs, saved), (saved, moves, []))

    def test_deleted_shortened_empty_and_unreadable_source(self):
        self.path.unlink()
        for content in (None, b"", b"only one\n", b"\xff"):
            with self.subTest(content=content):
                if content is not None:
                    self.path.write_bytes(content)
                self.assert_rejected(self.refs[self.key])

    def test_malformed_range_or_path(self):
        for ref in (
            "src/Example.cs",
            "src/Example.cs:0",
            "src/Example.cs:3-1",
            "src/Example.cs:1-2:3",
            "src/Example.cs:1-",
            "src/../src/Example.cs:1",
            "src//Example.cs:1",
            "/src/Example.cs:1",
            r"src\Example.cs:1",
            "C:/src/Example.cs:1",
            ".git/config:1",
            "docs/flows/file.md:1",
            "@../server.mjs:1",
            "@/server.mjs:1",
            "@C:/file:1",
            "@./file:1",
            "@file:stream:1",
            "@src/.. /secret:1",
            "@.git/config:1",
            "@data/.git/config:1",
            "@NUL.txt:1",
        ):
            with self.subTest(ref=ref):
                self.assert_rejected(ref)

    def test_link_outside_repository(self):
        outside = self.root.parent / "other"
        outside.mkdir()
        (outside / "file").write_bytes(b"private")
        link = self.path.with_name("link")
        try:
            link.symlink_to(outside, target_is_directory=True)
        except OSError as exc:
            if getattr(exc, "winerror", None) != 1314:
                raise
            # Windows can create directory junctions without symlink privileges.
            from _winapi import CreateJunction

            CreateJunction(str(outside), str(link))
        self.assertTrue((link / "file").is_file())
        self.assert_rejected("src/link/file:1")

    def test_missing_connector_requires_saved_hash(self):
        refs = {self.key: "@server.mjs:2-3"}
        self.assertEqual(inspect_refs(self.root, refs, self.saved), (self.saved, {}, []))
        self.assert_rejected(refs[self.key], {})

    def test_connector_uses_its_own_root_and_preserves_prefix(self):
        (self.root.parent / "server.mjs").write_bytes(b"first\nsecond\n")
        refs = {self.key: "@server.mjs:2-3"}
        moved = {self.key: "@server.mjs:1-2"}
        result = inspect_refs(self.root, refs, self.saved, self.root.parent)
        self.assertEqual(result, (self.saved, moved, []))

    def test_bad_anchor_does_not_hide_other_results(self):
        refs = {**self.refs, "retry/test/01": "tests/missing.cs:1"}
        current, moves, errors = inspect_refs(self.root, refs, {})
        self.assertEqual((current, moves), (self.saved, {}))
        self.assertEqual(len(errors), 1)
        self.assertIn("retry/test/01", errors[0])

    def assert_rejected(self, ref, saved=None):
        result = inspect_refs(self.root, {self.key: ref}, self.saved if saved is None else saved)
        current, moves, errors = result
        self.assertEqual((current, moves), ({}, {}))
        self.assertEqual(len(errors), 1)
        self.assertIn(self.key, errors[0])
