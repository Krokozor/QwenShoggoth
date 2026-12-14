"""Verify inclusive line references without modifying source files or the baseline."""

import re
from hashlib import sha256
from pathlib import Path

_REF = re.compile(r"(@?)([^:]+):([1-9][0-9]*)(?:-([1-9][0-9]*))?")
_ROOTS = {"src", "tests", "tools", "config"}
_DEVICE = re.compile(r"(?:con|prn|aux|nul|com[1-9¹²³]|lpt[1-9¹²³])", re.IGNORECASE)


def parse_ref(ref: str) -> tuple[bool, str, int, int]:
    match = _REF.fullmatch(ref) if isinstance(ref, str) else None
    if not match:
        raise ValueError("ожидается путь:строка или путь:начало-конец")
    external, path, first, last = match.groups()
    parts = path.split("/")
    if not external and (len(parts) < 2 or parts[0] not in _ROOTS):
        raise ValueError("разрешены только src, tests, tools и config")
    for part in parts:
        if (
            not re.fullmatch(r"[\w .+-]+", part)
            or part.endswith((".", " "))
            or part.casefold() == ".git"
            or _DEVICE.fullmatch(part.split(".")[0].rstrip())
        ):
            raise ValueError("недопустимый путь")
    start, stop = int(first) - 1, int(last or first)
    if stop <= start:
        raise ValueError("конец диапазона раньше начала")
    return bool(external), path, start, stop


def _read(base: Path, path: str) -> list[str]:
    base = base.resolve(strict=True)
    file = base / path
    if file.resolve(strict=True) != file or not file.is_file():
        raise ValueError("ожидается файл внутри репозитория")
    text = file.read_text(encoding="utf-8")
    if not text.strip():
        raise ValueError("пустой файл")
    return text.removesuffix("\n").split("\n")


def _digest(lines: list[str], start: int, stop: int) -> str:
    return sha256("\n".join(lines[start:stop]).encode("utf-8")).hexdigest()


def _unique_start(lines: list[str], width: int, expected: str) -> int | None:
    found = None
    for pos in range(len(lines) - width + 1):
        if _digest(lines, pos, pos + width) == expected:
            if found is not None:
                return None
            found = pos
    return found


def inspect_refs(
    root: Path,
    refs: dict[str, str],
    saved: dict[str, str],
    connector: Path | None = None,
) -> tuple[dict[str, str], dict[str, str], list[str]]:
    """Return hashes at effective locations, unambiguous moves and structural errors."""
    current, moves, errors = {}, {}, []
    files = {}
    for key, ref in refs.items():
        try:
            external, path, start, stop = parse_ref(ref)
            base = connector if external else root
            expected = saved.get(key)
            if base is None:
                if not expected:
                    raise ValueError("нет Shoggoth-Connector и сохранённого хеша, укажите --connector")
                current[key] = expected
                continue
            if (base, path) not in files:
                files[base, path] = _read(base, path)
            lines = files[base, path]
            digest = _digest(lines, start, stop) if stop <= len(lines) else None
            if expected and digest != expected:
                width = stop - start
                pos = _unique_start(lines, width, expected)
                if pos is not None:
                    span = f"{pos + 1}-{pos + width}" if width > 1 else str(pos + 1)
                    moves[key] = f"{ref.rsplit(':', 1)[0]}:{span}"
                    digest = expected
            if digest is None:
                raise ValueError(f"диапазон за пределами файла ({len(lines)} строк)")
            current[key] = digest
        except (ValueError, OSError, RuntimeError) as exc:
            errors.append(f"{key} ({ref}): {exc}")
    return current, moves, errors
