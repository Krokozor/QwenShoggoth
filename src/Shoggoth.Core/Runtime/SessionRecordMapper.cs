using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Маппер сессии агента в персистентный рекорд (state.json, DESIGN.md §8.2).
/// Вынесено из AgentSupervisor (аудит): <see cref="ToRecord"/> нужен и супервайзеру
/// (spawn/kill/assign/ход), и хирургии истории (SetReasoningEffort) — единая точка
/// маппинга, чтобы wire-формат рекорда не разъезжался.
/// </summary>
internal static class SessionRecordMapper
{
    public static AgentStateRecord ToRecord(AgentSession session) => new()
    {
        Id = session.Agent.Id.Value,
        Name = session.Agent.Name,
        ProfileId = session.Agent.ProfileId,
        Persistent = session.Agent.Persistent,
        ServerPreference = session.Agent.ServerPreference,
        SoftServerPreference = session.Agent.SoftServerPreference,
        SlotPriority = session.Agent.SlotPriority,
        ReasoningEffortOverride = session.ReasoningEffortOverride,
        SamplingOverride = session.SamplingOverride,
        FinalAnswerToUser = session.FinalAnswerToUser,
        ActiveShelves = [.. session.ActiveShelves],
        PendingShelves = [.. session.PendingShelves],
        SpawnedBy = session.Agent.SpawnedBy?.Value,
        SystemPromptOverride = session.Agent.SystemPromptOverride,
        Locked = session.Agent.Locked,
        State = session.Agent.State,
        SpawnOrder = session.SpawnOrder,
        NextMessageId = session.MessageIds.Next,
        LastReport = session.LastReport,
        WaitingForAgent = session.WaitingForAgentId?.Value,
        WaitExpiresAt = session.WaitExpiresAt,
        UpdatedAt = DateTimeOffset.UtcNow,
    };
}
