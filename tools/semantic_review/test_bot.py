"""GitHub workflow event, lookup and single-comment contract. No network."""

import json
import unittest
from copy import deepcopy
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit

from bot import Bot, BotError

REPO = "Krokozor/QwenShoggoth"
HEAD, BASE = "a" * 40, "b" * 40
BRANCH = "fix/путь&base=else"


class BotTests(unittest.TestCase):
    def setUp(self):
        self.bot = Bot(REPO, "secret")
        self.connection = self.enterContext(patch("bot.HTTPSConnection"))
        self.http = self.connection.return_value
        self.response = self.http.getresponse.return_value
        self.response.status = 200
        self.event = {
            "action": "completed",
            "repository": {"full_name": REPO, "private": False},
            "workflow_run": {
                "path": ".github/workflows/flows.yml",
                "conclusion": "success",
                "event": "pull_request",
                "head_repository": {"owner": {"login": "contributor"}, "id": 17},
                "head_branch": BRANCH,
                "head_sha": HEAD,
                "pull_requests": [],
            },
        }
        self.pr = {
            "number": 42,
            "state": "open",
            "draft": False,
            "head": {"repo": {"id": 17}, "ref": BRANCH, "sha": HEAD},
            "base": {"repo": {"full_name": REPO}, "ref": "main", "sha": BASE},
        }

    def replies(self, *values):
        self.response.read.side_effect = [json.dumps(v).encode() for v in values]

    def target(self):
        self.replies([self.pr], [])
        return self.bot.target(self.event)

    def test_fork_without_linked_pull_request_and_url_encoding(self):
        t = self.target()
        self.assertEqual((t.number, t.base, t.head), (42, BASE, HEAD))
        self.connection.assert_called_with("api.github.com", timeout=15)
        method, path = self.http.request.call_args_list[0].args[:2]
        self.assertEqual((method, urlsplit(path).path), ("GET", f"/repos/{REPO}/pulls"))
        query = parse_qs(urlsplit(path).query)
        self.assertEqual(query["head"], ["contributor:" + BRANCH])
        self.assertEqual(query["base"], ["main"])

    def test_linked_workflow_must_match_known_pr_pair(self):
        association = {"number": 42, "head": {"sha": HEAD}, "base": {"sha": BASE}}
        self.event["workflow_run"]["pull_requests"] = [association]
        self.assertEqual(self.target().number, 42)
        for changes in ({"number": 99}, {"base": {"sha": HEAD}}, {"head": {"sha": BASE}}):
            self.event["workflow_run"]["pull_requests"] = [{**association, **changes}]
            self.assertIsNone(self.target())

    def test_other_events_never_access_api(self):
        for field, value in (
            ("path", ".github/workflows/ci.yml"),
            ("conclusion", "failure"),
            ("event", "push"),
            ("head_sha", "x" * 40),
            ("head_repository", None),
        ):
            event = deepcopy(self.event)
            event["workflow_run"][field] = value
            self.assertIsNone(self.bot.target(event))
        self.event["repository"]["private"] = True
        self.assertIsNone(self.bot.target(self.event))
        self.connection.assert_not_called()

    def test_reject_stale_wrong_repository_closed_draft_and_ambiguous(self):
        for path, value in (
            ("state", "closed"),
            ("draft", True),
            ("head.sha", BASE),
            ("head.repo.id", 43),
            ("head.ref", "new"),
            ("base.sha", "short"),
            ("base.ref", "dev"),
            ("base.repo.full_name", "else/where"),
        ):
            pr = deepcopy(self.pr)
            item = pr
            *fields, last = path.split(".")
            for field in fields:
                item = item[field]
            item[last] = value
            self.replies([pr])
            self.assertIsNone(self.bot.target(self.event), path)
        self.replies([self.pr, self.pr])
        self.assertIsNone(self.bot.target(self.event))

    def test_failed_attempt_replaced_once_and_completed_pair_skipped(self):
        t = self.target()
        self.replies([], self.pr, {})
        self.assertTrue(self.bot.publish(t, "partial", complete=False))
        self.assertEqual(
            self.http.request.call_args.args[:2], ("POST", f"/repos/{REPO}/issues/42/comments")
        )
        body = json.loads(self.http.request.call_args.kwargs["body"])["body"]
        self.assertIn("partial", body)
        comment = {"id": 123, "user": {"login": "github-actions[bot]"}, "body": body}
        foreign = {**comment, "id": 999, "user": {"login": "stranger"}}
        self.replies([self.pr], [foreign, comment], [foreign, comment], self.pr, {})
        same = self.bot.target(self.event)
        self.assertEqual(same, t)
        self.assertTrue(same.has_comment)
        self.assertTrue(self.bot.publish(t, "review", complete=True))
        self.assertEqual(
            self.http.request.call_args.args[:2], ("PATCH", f"/repos/{REPO}/issues/comments/123")
        )
        comment["body"] = json.loads(self.http.request.call_args.kwargs["body"])["body"]
        self.assertIn("review", comment["body"])
        self.replies([self.pr], [foreign] * 100, [comment])
        self.assertIsNone(self.bot.target(self.event))
        self.pr["base"]["sha"] = "c" * 40
        self.replies([self.pr], [comment])
        self.assertIsNotNone(self.bot.target(self.event))

    def test_never_publish_if_pr_changed_during_analysis(self):
        t = self.target()
        for side in ("base", "head"):
            pr = deepcopy(self.pr)
            pr[side]["sha"] = "c" * 40
            self.replies([], pr)
            self.assertFalse(self.bot.publish(t, "stale", complete=True))
        self.assertTrue(all(call.args[0] == "GET" for call in self.http.request.call_args_list))

    def test_completed_between_selection_and_publish(self):
        t = self.target()
        self.replies([], self.pr, {})
        self.bot.publish(t, "previous", complete=True)
        body = json.loads(self.http.request.call_args.kwargs["body"])["body"]
        comment = {"id": 123, "user": {"login": "github-actions[bot]"}, "body": body}
        self.http.request.reset_mock()
        self.replies([comment])
        self.assertFalse(self.bot.publish(t, "duplicate", complete=True))
        self.assertEqual(self.http.request.call_count, 1)
        self.assertEqual(self.http.request.call_args.args[0], "GET")

    def test_api_errors_dont_leak_or_follow_redirects(self):
        for status, response in (
            (302, b"secret"),
            (401, b"secret"),
            (200, b"not-json-secret"),
            (200, TimeoutError("secret")),
            (200, b"{}"),
        ):
            self.response.status = status
            self.response.read.side_effect = [response]
            with self.assertRaises(BotError) as err:
                self.bot.target(self.event)
            self.assertNotIn("secret", str(err.exception))
        self.assertEqual(self.http.request.call_count, 5)
