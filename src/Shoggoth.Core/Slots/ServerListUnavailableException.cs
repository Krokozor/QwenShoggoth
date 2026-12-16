namespace Shoggoth.Core.Slots;

/// <summary>
/// В явном списке приоритетов серверов (SERVER_PREFERENCE) нет ни одного
/// доступного endpoint'а. Отличается от «нет доступных вообще» (авто-режим):
/// список — ограничение, агент ЖДЁТ восстановления сервера, а не падает на
/// авто-выбор (решение владельца: юзер знает, какая модель нужна задаче).
/// Ретраи хода (политика issue #48) трактуют его как «сервер недоступен».
/// </summary>
public sealed class ServerListUnavailableException : Exception
{
    public ServerListUnavailableException(string message) : base(message) { }
}