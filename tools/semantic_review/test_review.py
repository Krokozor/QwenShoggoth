"""Contract of the reviewer. No model or GitHub credentials required."""

import json
import unittest
from unittest.mock import Mock

from evidence import Change, Plan
from provider import ProviderError
from review import evaluate, markdown

KEY = "do-not-publish-this"
CONFLICT = {
    "status": "conflict",
    "claim": "После первых данных запрос повторяется",
    "line": 51,
    "quote": "!yieldedAny",
    "reason": "Условие исключает повтор после выдачи фрагмента.",
}


def plan(count=1):
    items = [
        Change(
            f"retry/{i + 1:02}",
            "docs/flows/graph/retry-1.json",
            {"description": CONFLICT["claim"] + "."},
            "src/Core/Retry.cs:50-51",
            {50: "catch (Exception error) when (", 51: "  !yieldedAny && retryable)"},
            [],
            None,
        )
        for i in range(count)
    ]
    return Plan("b" * 40, "a" * 40, items, [], [])


def answer(data):
    return Mock(return_value=json.dumps(data, ensure_ascii=False))


class VerdictTests(unittest.TestCase):
    def test_exact_claim_and_line_are_required(self):
        for patch in (
            {"line": True},
            {"line": 50},
            {"line": 999},
            {"line": "51"},
            {"quote": "yieldedNone"},
            {"quote": ""},
            {"claim": "фантазия"},
            {"status": "ok"},
            {"reason": ""},
        ):
            with self.subTest(patch=patch):
                results = evaluate(plan(), key=KEY, send=answer({**CONFLICT, **patch}))
                self.assertEqual(results["results"][0]["status"], "error")
                self.assertFalse(results["complete"])
                self.assertNotIn("фантазия", str(results))

    def test_verified_finding_with_fixed_links(self):
        send = answer(CONFLICT)
        result = evaluate(plan(), key=KEY, send=send)
        self.assertTrue(result["complete"])
        self.assertEqual(result["results"][0]["status"], "conflict")
        messages = send.call_args.args[0]
        self.assertEqual([x["role"] for x in messages], ["system", "user"])
        self.assertNotIn(KEY, str(messages))
        text = markdown(result, "owner/repo")
        for part in (
            "src/Core/Retry.cs#L51",
            "graph/retry-1.json",
            "retry/01",
            "исключает повтор",
            "!yieldedAny",
        ):
            self.assertIn(part, text)
        self.assertNotIn(KEY, text)

    def test_unavailable_preview_error_and_uncertainty_are_distinct(self):
        send = Mock(side_effect=ProviderError("OpenRouter HTTP 429"))
        for key, preview in (("", False), (KEY, True)):
            result = evaluate(plan(), key=key, preview=preview, send=send)
            self.assertFalse(result["complete"])
            self.assertNotIn("противоречий не найдено", markdown(result).lower())
        send.assert_not_called()
        result = evaluate(plan(3), key=KEY, send=send)
        self.assertEqual(send.call_count, 1)
        self.assertFalse(result["complete"])
        self.assertIn("429", markdown(result))
        result = evaluate(
            plan(), key=KEY, send=answer({"status": "uncertain", "reason": "Нет реализации."})
        )
        self.assertIn("Нет реализации", markdown(result))
        self.assertEqual(result["results"][0]["status"], "uncertain")
        self.assertFalse(result["complete"])

    def test_empty_and_large_changes_and_over_budget(self):
        send = answer({"status": "ok"})
        self.assertEqual(evaluate(plan(0), key=KEY, send=send)["calls"], 0)
        huge = plan()
        huge.items[0].claims["notes"] = ["я" * 32000]
        self.assertFalse(evaluate(huge, key=KEY, send=send)["complete"])
        send.assert_not_called()
        result = evaluate(plan(6), key=KEY, send=send)
        self.assertEqual(send.call_count, 3)
        self.assertEqual(result["calls"], 3)
        self.assertEqual(len(result["results"]), 6)
        self.assertIn("3/6", markdown(result))
        self.assertFalse(result["complete"])

    def test_malformed_and_adversarial_content(self):
        bad = Mock(return_value="<b>token</b>")
        result = evaluate(plan(), key=KEY, send=bad)
        self.assertFalse(result["complete"])
        self.assertNotIn("<b>", markdown(result))
        for value in ("```\n@everyone", "@user ![pic](https://example.org) <script>", KEY):
            result = evaluate(plan(), key=KEY, send=answer({**CONFLICT, "reason": value}))
            text = markdown(result)
            self.assertNotIn(value, text)
            self.assertNotIn("@user", text)

    def test_duplicate_status_cannot_turn_a_conflict_into_success(self):
        bad = Mock(return_value='{"status":"conflict","status":"ok"}')
        result = evaluate(plan(), key=KEY, send=bad)
        self.assertEqual(result["results"][0]["status"], "error")

    def test_no_secret_like_source_in_request(self):
        send = answer({"status": "ok"})
        sample = plan()
        sample.items[0].code[51] = "sk-or-v1-" + "0" * 64
        result = evaluate(sample, key=KEY, send=send)
        send.assert_not_called()
        self.assertNotIn("sk-or-v1", str(result))
        self.assertFalse(result["complete"])
