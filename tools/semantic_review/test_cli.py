"""Check both local mode and the privileged runner without credentials or network."""

import json
import os
import subprocess
import sys
from pathlib import Path
from unittest.mock import Mock, patch

import check
from bot import Target
from test_evidence import Repo

CLI = Path(__file__).with_name("check.py").resolve()


class CommandTests(Repo):
    def test_local_cli_no_network_without_explicit_send(self):
        self.doc["edges"][0]["description"] = "После выдачи первых данных клиент повторит запрос."
        rev = self.commit()
        env = {**os.environ, "OPENROUTER_API_KEY": "dont-send"}
        cmd = [sys.executable, "-B", str(CLI), "--base", self.base, "--head", rev, "--json"]
        result = subprocess.run(cmd, check=True, cwd=self.root, env=env, capture_output=True, timeout=30)
        body = json.loads(result.stdout)
        self.assertEqual(body["calls"], 0)
        self.assertEqual(body["results"][0]["id"], "retry/01")
        self.assertNotIn("dont-send", str(body))
        env.pop("OPENROUTER_API_KEY")
        result = subprocess.run(cmd + ["--send"], check=False, cwd=self.root, env=env, capture_output=True)
        self.assertEqual(result.returncode, 2)
        self.assertIn(b"OPENROUTER_API_KEY", result.stderr)

    def test_runner_verifies_merge_and_skips_superseded_work(self):
        self.doc["edges"][0]["description"] = "Вызов при ошибке повторяется."
        head = self.commit()
        merge = self.git("commit-tree", "HEAD^{tree}", "-p", self.base, "-p", head, "-m", "ok")
        bot = Mock(repo="owner/repo")
        bot.target.return_value = Target(7, self.base, head, 12, "branch")
        client = Mock(return_value='{"status":"ok"}')
        with patch.object(check, "fetch_merge", return_value=head):
            with self.assertRaises(ValueError):
                check.run_bot(self.root, bot, {}, "token", send=client)
            client.assert_not_called()
        with patch.object(check, "fetch_merge", return_value=merge):
            text = check.run_bot(self.root, bot, {}, "token", send=client)
            self.assertIn("1/1", text)
            self.assertIn(head[:8], text)
            self.assertIn(merge, text)
            self.assertNotIn("token", text)
            bot.publish.assert_called_once()
            bot.target.return_value = None
            check.run_bot(self.root, bot, {}, "token", send=client)
            client.assert_called_once()

    def test_reverted_change_replaces_stale_findings_without_spamming_unrelated_pr(self):
        self.write("README.md", "after revert")
        head = self.commit()
        merge = self.git("commit-tree", "HEAD^{tree}", "-p", self.base, "-p", head, "-m", "ok")
        bot = Mock(repo="owner/repo")
        client = Mock()
        with patch.object(check, "fetch_merge", return_value=merge):
            for existing in (False, True):
                bot.target.return_value = Target(7, self.base, head, 12, "branch", has_comment=existing)
                text = check.run_bot(self.root, bot, {}, "token", send=client)
                self.assertIn("Модель не вызывалась", text)
                self.assertEqual(bot.publish.called, existing)
        client.assert_not_called()

    def test_disabled_without_key(self):
        bot = Mock(repo="owner/repo")
        bot.target.return_value = None
        check.run_bot(self.root, bot, {}, "")
        bot.target.assert_not_called()
        bot.publish.assert_not_called()

    def test_ci_mode_exclusive(self):
        with self.assertRaises(SystemExit), patch("sys.stderr"):
            check.options(["--github", "--send", "--base", "HEAD"])
