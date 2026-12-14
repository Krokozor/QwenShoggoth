"""Exercise the base and working-tree views on disposable Git repositories."""

import subprocess
import tempfile
import unittest
from pathlib import Path

import git_base

IDENTITY = ("-c", "user.name=Test", "-c", "user.email=test@example.org")


class GitBaseTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)
        self.git("init", "--quiet")
        self.git("config", "core.autocrlf", "false")

    def git(self, *args, data=b""):
        return subprocess.check_output(["git", "-C", str(self.root), *args], input=data).decode().strip()

    def write(self, name, content="текст"):
        file = self.root / name
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(content.encode())

    def commit(self):
        self.git(*IDENTITY, "commit", "--allow-empty", "--quiet", "--no-gpg-sign", "-m", "fixture")
        return self.git("rev-parse", "HEAD")

    def test_snapshot_reads_only_catalog_inputs_and_graph_parts_from_commit(self):
        expected = {
            "src/Мой проект/Файл.cs": "\ufeff// строка\r\n",
            "src/Index.razor": '@page "/"',
            "docs/flows/graph/one-1.json": '{"flow":"one"}',
        }
        for name, text in expected.items():
            self.write(name, text)
        for name in (
            "src/App.js",
            "src/bin/gen.cs",
            "src/Lib/OBJ/gen.cs",
            "tests/File.cs",
            "docs/flows/graph/sub/one.json",
            "docs/flows/graph.json",
            "tools/flows/catalog.ps1",
        ):
            self.write(name)
        self.git("add", "--force", ".")
        base = self.commit()
        self.write("src/Index.razor", "another commit")
        self.git("add", ".")
        self.commit()
        self.write("src/Local.cs")
        self.write("docs/flows/graph/one-1.json", "dirty")
        before = self.git("status", "--porcelain")
        with git_base.snapshot(self.root, base) as view:
            files = {
                f.relative_to(view).as_posix(): f.read_bytes().decode()
                for f in view.rglob("*")
                if f.is_file()
            }
            self.assertEqual(expected, files)
            self.assertEqual(before, self.git("status", "--porcelain"))
        self.assertFalse(view.exists())
        self.assertEqual(before, self.git("status", "--porcelain"))

    def test_sources_include_all_extensions_and_track_working_tree(self):
        self.write(".gitignore", "*.ignore\n")
        for name in (
            "src/Мой файл.js",
            "src/some/old.cs",
            "src/obsolete.txt",
            "src/Lib/Bin/F.dll",
            "src/obj/F.cs",
            "tests/Test.cs",
        ):
            self.write(name)
        self.git("add", "--force", ".")
        self.commit()
        self.git("rm", "--quiet", "src/obsolete.txt")
        (self.root / "src/some/old.cs").unlink()
        self.write("src/staged.txt")
        self.git("add", "src/staged.txt")
        self.write("src/new.css")
        self.write("src/skip.ignore")
        self.assertEqual(
            git_base.source_paths(self.root, "HEAD"),
            {"src/Мой файл.js", "src/some/old.cs", "src/obsolete.txt"},
        )
        self.assertEqual(
            git_base.source_paths(self.root, None), {"src/Мой файл.js", "src/staged.txt", "src/new.css"}
        )

    def test_empty_src_and_cleanup_on_reader_error(self):
        self.commit()
        with self.assertRaisesRegex(RuntimeError, "reader"), git_base.snapshot(self.root, "HEAD") as view:
            self.assertTrue((view / "src").is_dir())
            self.assertEqual(list(view.iterdir()), [view / "src"])
            raise RuntimeError("reader")
        self.assertFalse(view.exists())

    def test_invalid_ref_never_uses_an_empty_tree(self):
        self.commit()
        for ref in ("missing", "HEAD^{tree}", "--help", ""):
            with self.subTest(ref=ref), self.assertRaises(ValueError), git_base.snapshot(self.root, ref):
                self.fail("unexpected base")

    def test_rejects_symbolic_link_in_tree_without_checking_it_out(self):
        self.write("target", "../../outside")
        blob = self.git("hash-object", "-w", "target")
        self.git("update-index", "--add", "--cacheinfo", f"120000,{blob},src/Link.cs")
        self.commit()
        with self.assertRaisesRegex(ValueError, "Link.cs"), git_base.snapshot(self.root, "HEAD"):
            self.fail("symbolic link accepted")

    def test_unsafe_git_filenames_cannot_be_materialized(self):
        blob = self.git("hash-object", "-w", "--stdin", data=b"x")
        for name in (r"..\outside.cs", "NUL.cs"):
            tree = self.git("mktree", "-z", data=f"100644 blob {blob}\t{name}\0".encode())
            root = self.git("mktree", "-z", data=f"040000 tree {tree}\tsrc\0".encode())
            commit = self.git(*IDENTITY, "commit-tree", root, "-m", "fixture")
            with (
                self.subTest(name=name),
                self.assertRaises(ValueError),
                git_base.snapshot(self.root, commit),
            ):
                self.fail("unsafe filename accepted")
            with self.subTest(name=name), self.assertRaises(ValueError):
                git_base.source_paths(self.root, commit)

    def test_ignores_links_in_build_output(self):
        blob = self.git("hash-object", "-w", "--stdin", data=b"elsewhere")
        self.git("update-index", "--add", "--cacheinfo", f"120000,{blob},src/obj/Link.cs")
        self.commit()
        self.assertEqual(git_base.source_paths(self.root, "HEAD"), set())
        with git_base.snapshot(self.root, "HEAD") as view:
            self.assertEqual(list((view / "src").iterdir()), [])
