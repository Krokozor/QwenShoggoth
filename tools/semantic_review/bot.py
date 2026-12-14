"""Resolve workflow_run to one live PR, then maintain a revision-scoped report."""

import json
import re
from dataclasses import dataclass, field, replace
from http.client import HTTPException, HTTPSConnection
from urllib.parse import urlencode

TAG = "<!-- flow-semantic-v1 "
SHA = re.compile("[0-9a-f]{40}")


class BotError(Exception):
    """Only safe diagnostics for the Actions log."""


@dataclass(frozen=True)
class Target:
    number: int
    base: str
    head: str
    repo_id: int
    branch: str
    has_comment: bool = field(default=False, compare=False)

    def matches(self, link):
        return (
            link.get("number") == self.number
            and (link.get("head") or {}).get("sha", self.head) == self.head
            and (link.get("base") or {}).get("sha", self.base) == self.base
        )

    def marker(self, complete):
        state = "complete" if complete else "partial"
        return f"{TAG}{self.base}:{self.head} {state} -->"


def _event_source(event, repo):
    context = event.get("repository") or {}
    run = event.get("workflow_run") or {}
    source = run.get("head_repository") or {}
    owner = (source.get("owner") or {}).get("login")
    if (
        event.get("action") == "completed"
        and context.get("private") is False
        and context.get("full_name") == repo
        and run.get("event") == "pull_request"
        and run.get("path") == ".github/workflows/flows.yml"
        and run.get("conclusion") == "success"
        and SHA.fullmatch(run.get("head_sha") or "")
        and run.get("head_branch")
        and owner
        and type(source.get("id")) is int
    ):
        return owner, source["id"], run["head_branch"], run["head_sha"]
    return None


class Bot:
    def __init__(self, repo: str, token: str):
        if not re.fullmatch(r"[A-Za-z0-9-]+/[A-Za-z0-9_.-]+", repo) or not token:
            raise BotError("Укажите репозиторий и токен GitHub.")
        self.repo = repo
        self._headers = {
            "Authorization": f"Bearer {token}",
            "User-Agent": "flow-semantic-review",
            "Content-Type": "application/json",
            "Accept": "application/vnd.github+json",
        }

    def _api(self, path, method="GET", body=None):
        conn = HTTPSConnection("api.github.com", timeout=15)
        try:
            conn.request(method, f"/repos/{self.repo}/{path}", body=body, headers=self._headers)
            response = conn.getresponse()
            if response.status not in (200, 201):
                raise BotError(f"GitHub API HTTP {response.status}")
            data = response.read(10_000_001)
            if len(data) > 10_000_000:
                raise BotError("Слишком большой ответ GitHub.")
            result = json.loads(data)
            if not isinstance(result, dict | list):
                raise BotError("Неожиданный формат GitHub.")
            return result
        except (OSError, HTTPException, ValueError, RecursionError):
            raise BotError("Ошибка запроса GitHub.") from None
        finally:
            conn.close()

    def _list(self, path):
        items = self._api(path)
        if not isinstance(items, list) or not all(isinstance(item, dict) for item in items):
            raise BotError("Ожидался список GitHub.")
        return items

    def _comment(self, number):
        for page in range(1, 21):
            comments = self._list(f"issues/{number}/comments?per_page=100&page={page}")
            for item in comments:
                if (
                    (item.get("user") or {}).get("login") == "github-actions[bot]"
                    and (item.get("body") or "").startswith(TAG)
                    and type(item.get("id")) is int
                ):
                    return item
            if len(comments) < 100:
                return {}
        raise BotError("Слишком много комментариев для проверки маркера.")

    def _match(self, pr, repo_id, branch, sha):
        if not isinstance(pr, dict):
            raise BotError("Ожидался pull request.")
        head, base = pr.get("head") or {}, pr.get("base") or {}
        if (
            pr.get("state") == "open"
            and pr.get("draft") is False
            and type(pr.get("number")) is int
            and (head.get("repo") or {}).get("id") == repo_id
            and head.get("ref") == branch
            and head.get("sha") == sha
            and (base.get("repo") or {}).get("full_name") == self.repo
            and base.get("ref") == "main"
            and SHA.fullmatch(base.get("sha") or "")
        ):
            return Target(pr["number"], base["sha"], sha, repo_id, branch)
        return None

    def target(self, event: dict) -> Target | None:
        source = _event_source(event, self.repo)
        if not source:
            return None
        owner, repo_id, branch, sha = source
        # The pull_requests array of a fork's workflow_run can be empty.
        query = urlencode({"head": f"{owner}:{branch}", "base": "main", "state": "open"})
        prs = self._list(f"pulls?{query}")
        if len(prs) != 1:
            return None
        target = self._match(prs[0], repo_id, branch, sha)
        links = event["workflow_run"].get("pull_requests")
        if not target or (links and not any(target.matches(link) for link in links)):
            return None
        comment = self._comment(target.number)
        if comment.get("body", "").startswith(target.marker(True)):
            return None
        return replace(target, has_comment=bool(comment))

    def publish(self, target: Target, text: str, *, complete: bool) -> bool:
        comment = self._comment(target.number)
        if comment.get("body", "").startswith(target.marker(True)):
            return False
        current = self._api(f"pulls/{target.number}")
        if self._match(current, target.repo_id, target.branch, target.head) != target:
            return False
        body = json.dumps({"body": f"{target.marker(complete)}\n{text}"}).encode()
        if comment:
            self._api(f"issues/comments/{comment['id']}", "PATCH", body)
        else:
            self._api(f"issues/{target.number}/comments", "POST", body)
        return True
