using System.Collections.Concurrent;
using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Core;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Data.Npgsql;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// A recorded webchat CSAT solicitation (csat-reaches-the-customer, design D-webchat): the survey Platform offered for
/// <paramref name="ConversationId"/>, to the visitor session whose address the conversation recorded.
/// </summary>
/// <param name="TenantId">The tenant of the conversation.</param>
/// <param name="ConversationId">The conversation surveyed; the token's <c>cid</c>.</param>
/// <param name="SessionAddress">The conversation's recorded session address (<c>webchat-</c> and 32 hex digits).</param>
/// <param name="SurveyId">The active CSAT survey; the token's <c>svi</c>.</param>
/// <param name="QueueName">The conversation's CSAT queue; the token's <c>q</c>.</param>
/// <param name="ResponseToken">The minted <c>responseToken</c>. It never travels in a hint or a stored message.</param>
/// <param name="IssuedAt">The token's <c>iat</c>: the solicitation is pending until the token's TTL after it.</param>
internal sealed record CsatWebChatSolicitation(
    string TenantId,
    string ConversationId,
    string SessionAddress,
    string SurveyId,
    string QueueName,
    string ResponseToken,
    DateTimeOffset IssuedAt);

/// <summary>
/// Where webchat CSAT solicitations are recorded and read back by the visitor's session (design D-webchat "Pending
/// solicitation keyed by the session"). Shared by every replica in the PostgreSQL profile.
/// </summary>
internal interface ICsatWebChatSolicitationStore
{
    /// <summary>
    /// Records <paramref name="solicitation"/>. A second solicitation of the same conversation and survey records
    /// nothing: one rating per conversation and survey (D-one-rating).
    /// </summary>
    Task SaveAsync(CsatWebChatSolicitation solicitation, CancellationToken ct);

    /// <summary>
    /// The newest solicitation recorded for <paramref name="sessionAddress"/> in <paramref name="tenantId"/> that is still
    /// pending at <paramref name="now"/>: its token is unexpired and no webchat rating is stored for its (tenant,
    /// conversation, survey) key. <see langword="null"/> when none is.
    /// </summary>
    Task<CsatWebChatSolicitation?> FindPendingAsync(
        TenantId tenantId, string sessionAddress, DateTimeOffset now, CancellationToken ct);
}

/// <summary>
/// The PostgreSQL store: a <c>csat_pending_dispatches</c> row with channel <c>webchat</c>, the token as its
/// correlator and the session address in <c>session_address</c> (migration 036). Data access through the
/// <see cref="Verbara.Sdk.Data.Npgsql"/> facade (no Dapper, ADR-0022).
/// </summary>
internal sealed class PostgresCsatWebChatSolicitationStore : ICsatWebChatSolicitationStore
{
    private const string FindPendingSql =
        "SELECT d.conversation_id, d.session_address, d.survey_id, d.queue_name, d.correlator, d.expires_at " +
        "FROM csat_pending_dispatches d " +
        "WHERE d.tenant_id = @TenantId AND d.channel = 'webchat' AND d.session_address = @SessionAddress " +
        "AND d.expires_at > @Now " +
        "AND NOT EXISTS (SELECT 1 FROM survey_responses r WHERE r.tenant_id = d.tenant_id " +
        "AND r.conversation_id = d.conversation_id AND r.survey_id = d.survey_id AND r.channel = 'webchat') " +
        "ORDER BY d.sent_at DESC, d.dispatch_id DESC LIMIT 1";

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;

    public PostgresCsatWebChatSolicitationStore(NpgsqlDataSource dataSource, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _dataSource = dataSource;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task SaveAsync(CsatWebChatSolicitation solicitation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(solicitation);
        return _dataSource.ExecuteAsync(
            "INSERT INTO csat_pending_dispatches " +
            "(dispatch_id, tenant_id, channel, correlator, survey_id, queue_name, conversation_id, sent_at, expires_at, consumed_at, session_address) " +
            "VALUES (@DispatchId, @TenantId, 'webchat', @Correlator, @SurveyId, @QueueName, @ConversationId, @SentAt, @ExpiresAt, NULL, @SessionAddress) " +
            "ON CONFLICT (tenant_id, dispatch_id) DO NOTHING",
            p =>
            {
                p.Add(new NpgsqlParameter("DispatchId", NpgsqlDbType.Text) { Value = DispatchIdOf(solicitation) });
                p.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = solicitation.TenantId });
                p.Add(new NpgsqlParameter("Correlator", NpgsqlDbType.Text) { Value = solicitation.ResponseToken });
                p.Add(new NpgsqlParameter("SurveyId", NpgsqlDbType.Text) { Value = solicitation.SurveyId });
                p.Add(new NpgsqlParameter("QueueName", NpgsqlDbType.Text) { Value = solicitation.QueueName });
                p.Add(new NpgsqlParameter("ConversationId", NpgsqlDbType.Text) { Value = solicitation.ConversationId });
                p.Add(new NpgsqlParameter("SentAt", NpgsqlDbType.TimestampTz) { Value = _timeProvider.GetUtcNow() });
                p.Add(new NpgsqlParameter("ExpiresAt", NpgsqlDbType.TimestampTz)
                {
                    Value = solicitation.IssuedAt + HmacCsatWebChatTokenVerifier.Ttl,
                });
                p.Add(new NpgsqlParameter("SessionAddress", NpgsqlDbType.Text) { Value = solicitation.SessionAddress });
            },
            ct);
    }

    public Task<CsatWebChatSolicitation?> FindPendingAsync(
        TenantId tenantId, string sessionAddress, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionAddress);
        var tenant = tenantId.Value;
        return _dataSource.QueryFirstOrDefaultAsync(
            FindPendingSql,
            p =>
            {
                p.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = tenant });
                p.Add(new NpgsqlParameter("SessionAddress", NpgsqlDbType.Text) { Value = sessionAddress });
                p.Add(new NpgsqlParameter("Now", NpgsqlDbType.TimestampTz) { Value = now });
            },
            reader => new CsatWebChatSolicitation(
                tenant,
                reader.GetString("conversation_id"),
                reader.GetString("session_address"),
                reader.GetString("survey_id"),
                reader.GetString("queue_name"),
                reader.GetString("correlator"),
                reader.GetDateTimeOffset("expires_at") - HmacCsatWebChatTokenVerifier.Ttl),
            ct);
    }

    /// <summary>One row per conversation and survey: the key one rating is kept for.</summary>
    internal static string DispatchIdOf(CsatWebChatSolicitation solicitation) =>
        $"webchat:{solicitation.ConversationId}:{solicitation.SurveyId}";
}

/// <summary>
/// The in-process store of the in-memory storage profile (one replica only): the same rules as the PostgreSQL store,
/// with the stored ratings read from <see cref="ISurveyResponseStore"/>.
/// </summary>
internal sealed class InMemoryCsatWebChatSolicitationStore : ICsatWebChatSolicitationStore
{
    private readonly ConcurrentDictionary<(string Tenant, string DispatchId), Recorded> _rows = new();
    private readonly ISurveyResponseStore _responses;
    private long _sequence;

    public InMemoryCsatWebChatSolicitationStore(ISurveyResponseStore responses)
    {
        ArgumentNullException.ThrowIfNull(responses);
        _responses = responses;
    }

    public Task SaveAsync(CsatWebChatSolicitation solicitation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(solicitation);
        _rows.TryAdd(
            (solicitation.TenantId, PostgresCsatWebChatSolicitationStore.DispatchIdOf(solicitation)),
            new Recorded(solicitation, Interlocked.Increment(ref _sequence)));
        return Task.CompletedTask;
    }

    public async Task<CsatWebChatSolicitation?> FindPendingAsync(
        TenantId tenantId, string sessionAddress, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionAddress);
        var candidates = _rows.Values
            .Where(r => r.Solicitation.TenantId == tenantId.Value
                && string.Equals(r.Solicitation.SessionAddress, sessionAddress, StringComparison.Ordinal)
                && r.Solicitation.IssuedAt + HmacCsatWebChatTokenVerifier.Ttl > now)
            .OrderByDescending(r => r.Sequence)
            .Select(r => r.Solicitation);

        foreach (var candidate in candidates)
        {
            if (!EntityId.IsValid(candidate.ConversationId))
                continue;
            var rated = (await _responses
                    .GetByConversationAsync(tenantId, EntityId.From(candidate.ConversationId), ct)
                    .ConfigureAwait(false))
                .Any(r => r.SurveyId.Value == candidate.SurveyId && string.Equals(r.Channel, "webchat", StringComparison.Ordinal));
            if (!rated)
                return candidate;
        }

        return null;
    }

    private sealed record Recorded(CsatWebChatSolicitation Solicitation, long Sequence);
}
