"""One bounded OpenRouter request. The caller validates the model's actual review."""

import json
from contextlib import closing
from http.client import HTTPException, HTTPSConnection

MODEL = "~deepseek/deepseek-flash-latest"
_MAX_RESPONSE = 128 * 1024


class ProviderError(Exception):
    """Safe to show in a summary. Never propagate the raw transport or model error."""


def _post(body: bytes, key: str) -> bytes:
    headers = {"Authorization": f"Bearer {key}", "Content-Type": "application/json"}
    # http.client does not follow redirects. An uncertain outcome must not trigger a retry.
    try:
        with closing(HTTPSConnection("openrouter.ai", timeout=60)) as client:
            client.request("POST", "/api/v1/chat/completions", body=body, headers=headers)
            response = client.getresponse()
            if response.status != 200:
                raise ProviderError(f"OpenRouter HTTP {response.status}")
            data = response.read(_MAX_RESPONSE + 1)
    except (HTTPException, OSError, ValueError):
        raise ProviderError("Не удалось получить ответ OpenRouter") from None
    if len(data) > _MAX_RESPONSE:
        raise ProviderError("Ответ OpenRouter превышает 128 КиБ")
    return data


def _content(data: bytes) -> str:
    try:
        envelope = json.loads(data.decode("utf-8"))
        choice = envelope["choices"][0]
        if "error" in envelope or "error" in choice or choice["finish_reason"] != "stop":
            raise ProviderError("Генерация DeepSeek не завершилась штатно")
        content = choice["message"]["content"]
    except (ValueError, KeyError, TypeError, IndexError, RecursionError):
        raise ProviderError("Некорректный формат ответа OpenRouter") from None
    if not isinstance(content, str) or not content.strip():
        raise ProviderError("Нет текста ответа DeepSeek")
    return content


def complete(messages: list[dict[str, str]], *, key: str) -> str:
    if not key or not key.isascii() or not key.isprintable() or " " in key:
        raise ProviderError("Проверьте OPENROUTER_API_KEY")
    body = json.dumps(
        {
            "model": MODEL,
            "messages": messages,
            "max_tokens": 2200,
            "temperature": 0,
            "response_format": {"type": "json_object"},
            "reasoning": {"enabled": False},
            "provider": {"allow_fallbacks": False},
        }
    ).encode("utf-8")
    content = _content(_post(body, key))
    if key in content:
        raise ProviderError("Ответ OpenRouter отклонён")
    return content
