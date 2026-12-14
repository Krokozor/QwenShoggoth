"""Read catalog inputs from Git blobs without checking out or running the base revision."""

import ntpath
import subprocess
from collections.abc import Callable, Iterator
from contextlib import contextmanager
from io import BytesIO
from pathlib import Path, PureWindowsPath
from tempfile import TemporaryDirectory

GRAPH = "docs/flows/graph"


def _git(root: Path, *args: str, data: bytes = b"") -> bytes:
    return subprocess.check_output(["git", "-C", str(root), *args], input=data, stderr=subprocess.PIPE)


def _safe_path(path: str) -> str:
    # Validate raw Git components before pathlib can normalize separators or drive letters.
    for part in path.split("/"):
        device = (
            ntpath.isreserved(part)
            if hasattr(ntpath, "isreserved")
            else PureWindowsPath(part).is_reserved()
        )
        if (
            not part
            or part.casefold() == ".git"
            or part.endswith((".", " "))
            or "\\" in part
            or ":" in part
            or device
        ):
            raise ValueError(f"Недопустимый путь {path!r}")
    return path


def _tree(root: Path, ref: str, include: Callable[[str], bool]) -> dict[str, bytes]:
    try:
        commit = _git(root, "rev-parse", "--verify", "--quiet", "--end-of-options", ref + "^{commit}")
    except subprocess.CalledProcessError as error:
        raise ValueError(f"Недоступен базовый коммит {ref!r}") from error
    raw = _git(root, "ls-tree", "-rz", "--full-tree", commit.decode().strip(), "--", "src", GRAPH)
    files = {}
    for entry in raw.split(b"\0"):
        if not entry:
            continue
        header, name = entry.split(b"\t", 1)
        mode, _, oid = header.split()
        path = name.decode("utf8")
        if not include(path):
            continue
        if mode not in (b"100644", b"100755"):
            raise ValueError(f"Ожидается обычный файл в базовом коммите: {path}")
        files[_safe_path(path)] = oid
    return files


def _source(path: str) -> bool:
    return path.startswith("src/") and not {"bin", "obj"}.intersection(path.casefold().split("/")[1:-1])


def _input(path: str) -> bool:
    if _source(path):
        return path.lower().endswith((".cs", ".razor"))
    return path.rpartition("/")[0] == GRAPH and path.endswith(".json")


def _local(root: Path, path: str) -> Path:
    file = root / path
    if file.resolve() != file or not file.is_relative_to(root):
        raise ValueError(f"Недопустимый путь {path!r}")
    return file


def source_paths(root: Path, ref: str | None) -> set[str]:
    """All source assets, including untracked files unless ignored or removed locally."""
    if ref is not None:
        return set(_tree(root, ref, _source))
    root = root.resolve(strict=True)
    names = _git(root, "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "src")
    return {
        name
        for name in names.decode("utf8").split("\0")
        if _source(name) and _local(root, _safe_path(name)).is_file()
    }


@contextmanager
def snapshot(root: Path, ref: str) -> Iterator[Path]:
    """Yield a private, disposable src and the graph parts present in the same commit."""
    inputs = _tree(root, ref, _input)
    request = b"".join(oid + b"\n" for oid in inputs.values())
    response = BytesIO(_git(root, "cat-file", "--batch", data=request))
    with TemporaryDirectory() as folder:
        view = Path(folder).resolve()
        (view / "src").mkdir()
        for path, oid in inputs.items():
            actual, kind, size = response.readline().split()
            if actual != oid or kind != b"blob":
                raise ValueError(f"Нет содержимого {path} в {ref}")
            content = response.read(int(size))
            if response.read(1) != b"\n":
                raise ValueError(f"Не удалось прочитать {path} в {ref}")
            file = _local(view, path)
            file.parent.mkdir(parents=True, exist_ok=True)
            with file.open("xb") as target:
                target.write(content)
        yield view
