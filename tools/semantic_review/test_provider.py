"""No network or real credentials. Check the boundary used by the review command."""

import json
import unittest
from http.client import IncompleteRead
from unittest.mock import patch

from provider import MODEL, ProviderError, complete

KEY = "test-secret"
MESSAGES = [{"role": "user", "content": "пример входа"}]
LIMIT = 128 * 1024


def envelope(content, reason="stop"):
    return json.dumps(
        {"choices": [{"message": {"content": content}, "finish_reason": reason}]},
        ensure_ascii=False,
    ).encode()


class ProviderTests(unittest.TestCase):
    def setUp(self):
        mocked = patch("provider.HTTPSConnection")
        self.connect = mocked.start()
        self.addCleanup(mocked.stop)
        self.client = self.connect.return_value
        self.response = self.client.getresponse.return_value
        self.response.status = 200
        self.response.read.return_value = envelope("проверено")

    def fail_safely(self):
        with self.assertRaises(ProviderError) as error:
            complete(MESSAGES, key=KEY)
        for marker in (KEY, "пример входа", "remote-data"):
            self.assertNotIn(marker, str(error.exception))

    def test_single_fixed_post_and_bounded_content(self):
        self.assertEqual(complete(MESSAGES, key=KEY), "проверено")
        self.connect.assert_called_once_with("openrouter.ai", timeout=60)
        self.client.request.assert_called_once()
        call = self.client.request.call_args
        self.assertEqual(call.args, ("POST", "/api/v1/chat/completions"))
        self.assertEqual(call.kwargs["headers"]["Authorization"], f"Bearer {KEY}")
        self.assertEqual(call.kwargs["headers"]["Content-Type"], "application/json")
        body = call.kwargs["body"]
        self.assertNotIn(KEY.encode(), body)
        self.assertEqual(MODEL, "~deepseek/deepseek-flash-latest")
        self.assertEqual(
            json.loads(body),
            {
                "model": MODEL,
                "messages": MESSAGES,
                "max_tokens": 2200,
                "temperature": 0,
                "response_format": {"type": "json_object"},
                "reasoning": {"enabled": False},
                "provider": {"allow_fallbacks": False},
            },
        )
        self.response.read.assert_called_once_with(LIMIT + 1)
        self.client.close.assert_called_once()

    def test_invalid_key_never_sent(self):
        for key in ("", " ", "line\r\ninjection", "key value", "не-ASCII"):
            with self.subTest(key=key), self.assertRaises(ProviderError):
                complete(MESSAGES, key=key)
        self.connect.assert_not_called()

    def test_redirect_rate_limit_and_http_failure_never_follow_or_retry(self):
        for status in (301, 307, 401, 402, 429, 503):
            with self.subTest(status=status):
                self.connect.reset_mock()
                self.response.status = status
                self.response.reason = KEY
                self.fail_safely()
                self.client.request.assert_called_once()
                self.response.read.assert_not_called()
                self.client.close.assert_called_once()

    def test_transport_failure_never_retries(self):
        for exc in (TimeoutError(KEY), OSError(KEY), IncompleteRead(b"remote-data")):
            with self.subTest(error=type(exc)):
                self.connect.reset_mock()
                self.response.read.side_effect = exc
                self.fail_safely()
                self.client.request.assert_called_once()
                self.client.close.assert_called_once()

    def test_malformed_empty_incomplete_and_oversize_responses(self):
        for body in (
            b"\xff",
            b"remote-data",
            b"{}",
            b'{"error":"remote-data"}',
            b'{"choices":[]}',
            envelope(None),
            envelope(f"remote-data {KEY}"),
            envelope("remote-data").replace(b'"choices"', b'"error": {"code": 500}, "choices"'),
            envelope([]),
            envelope("  "),
            envelope("remote-data", "length"),
            envelope("remote-data", "error"),
            envelope("remote-data", "content_filter"),
            envelope("remote-data").ljust(LIMIT + 1),
        ):
            with self.subTest(size=len(body)):
                self.response.read.return_value = body
                self.fail_safely()
