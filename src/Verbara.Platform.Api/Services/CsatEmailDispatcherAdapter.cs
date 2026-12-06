using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Core.Email;
using Verbara.Platform.Queues;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Data.Npgsql;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Pro.CsatRunner.Tokens;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Platform's in-process implementation of the Pro-defined
/// <see cref="ICsatEmailDispatcher"/> seam (csat-runner Phase E2, task 5b.2; Platform/ADR-0020 +
/// verbara-meta/ADR-0005 open-core boundary). Pro's email channel adapter calls
/// <see cref="SendAsync"/> via DI — same process, NOT an API call — to send a locale-templated CSAT
/// request email whose <c>Reply-To</c> header is the tokenized <c>csat+{token}@{ReplyToDomain}</c>
/// address (HMAC-signed over <c>(tenantId, conversationId, surveyResponseId)</c> by Pro's adapter),
/// which Platform's inbound IMAP reply parser (Phase C) later verifies.
/// </summary>
/// <remarks>
/// <para>
/// Bridges to <see cref="IEmailService.SendAsync"/>. Platform's <see cref="EmailMessage"/> carries no
/// generic header bag, so the Reply-To address rides the additive
/// <see cref="EmailMessage.ReplyToAddress"/> property (Phase E2) and the concrete sender
/// (<c>SmtpSender</c> in the Mail microservice) stamps <c>mime.ReplyTo</c> at send time. The gates
/// (license / queue-enabled / sampling) all run upstream in the Pro orchestrator.
/// </para>
/// <para>
/// It also records the <c>csat_pending_dispatches</c> row the mail service resolves a reply through
/// (<c>PostgresCsatEmailDispatchResolver</c>: <c>channel='email'</c>, <c>correlator</c> = the reply token,
/// unconsumed), which carries the <c>survey_id</c> / <c>queue_name</c> / <c>conversation_id</c> the capture
/// endpoint needs and the token does not (#724). The token is verified here with the same signer Pro signed it
/// with, so the row's conversation is the one the token binds and its tenant MUST be the request's: a token of
/// another tenant is refused before anything is written or sent. The survey and queue are resolved the way
/// <see cref="CsatSmsDispatcherAdapter"/> does (the conversation's CSAT queue under <see cref="CsatQueueResolver"/>, the
/// tenant's active CSAT survey); without an active CSAT survey or a CSAT queue for the conversation the capture endpoint
/// could not record a reply, so the email is refused the same way.
/// </para>
/// <para>
/// The row is written before the email is sent, so every survey that went out has a row, also when the send is
/// reported failed after the mail service delivered it. A row whose email never left is never matched: the
/// mail service looks a row up by the exact HMAC-signed token, which only that email carried. The
/// <c>dispatch_id</c> is derived from the token's survey response and issue instant under
/// <c>ON CONFLICT DO NOTHING</c>, so a repeated call with the same token records one row, while each survey sent
/// (a new token) gets its own; the one-rating-per-dispatch key of <c>survey_responses</c> (#697) keeps the first
/// rating of a conversation's survey. Data access uses the <see cref="Verbara.Sdk.Data.Npgsql"/> facade (no
/// Dapper, ADR-0022). <see cref="NpgsqlDataSource"/> is optional (absent under the Testing / in-memory storage
/// profile, where the mail service cannot resolve a reply either), so the adapter constructs for DI and refuses
/// at dispatch time.
/// </para>
/// </remarks>
internal sealed partial class CsatEmailDispatcherAdapter : ICsatEmailDispatcher
{
    private readonly IEmailService _emailService;
    private readonly ICsatReplyTokenSigner _tokenSigner;
    private readonly IConversationStore _conversationStore;
    private readonly IQueueStore _queueStore;
    private readonly ISurveyStore _surveyStore;
    private readonly TimeSpan _tokenTtl;
    private readonly NpgsqlDataSource? _dataSource;
    private readonly TimeProvider _timeProvider;

    public CsatEmailDispatcherAdapter(
        IEmailService emailService,
        ICsatReplyTokenSigner tokenSigner,
        IConversationStore conversationStore,
        IQueueStore queueStore,
        ISurveyStore surveyStore,
        TimeSpan tokenTtl,
        NpgsqlDataSource? dataSource = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(emailService);
        ArgumentNullException.ThrowIfNull(tokenSigner);
        ArgumentNullException.ThrowIfNull(conversationStore);
        ArgumentNullException.ThrowIfNull(queueStore);
        ArgumentNullException.ThrowIfNull(surveyStore);
        _emailService = emailService;
        _tokenSigner = tokenSigner;
        _conversationStore = conversationStore;
        _queueStore = queueStore;
        _surveyStore = surveyStore;
        _tokenTtl = tokenTtl;
        _dataSource = dataSource;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    // csat+{token}@domain — the same local-part shape the mail service's reply handler reads the token from.
    [GeneratedRegex(@"^csat\+([^@]+)@", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ReplyToTokenRegex();

    public async ValueTask SendAsync(CsatEmailRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_dataSource is null)
            throw new InvalidOperationException(
                "CSAT email dispatch requires a Postgres NpgsqlDataSource to record csat_pending_dispatches — none is registered.");

        var now = _timeProvider.GetUtcNow();
        var match = ReplyToTokenRegex().Match(request.ReplyToAddress ?? string.Empty);
        var token = match.Success ? match.Groups[1].Value : null;
        var bound = token is null ? null : _tokenSigner.Verify(token, now);
        if (token is null || bound is null)
            throw new InvalidOperationException(
                $"CSAT email for tenant '{request.TenantId}' carries no reply address this host can verify.");
        if (!string.Equals(bound.TenantId, request.TenantId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"CSAT email for tenant '{request.TenantId}' carries a reply address of another tenant.");

        var tenant = new TenantId(request.TenantId);
        var (surveyId, queueName) = await ResolveSurveyAndQueueAsync(tenant, bound.ConversationId, cancellationToken)
            .ConfigureAwait(false);
        if (surveyId is null)
            throw new InvalidOperationException(
                $"CSAT email for tenant '{request.TenantId}' has no active CSAT survey to record a reply against.");
        if (string.IsNullOrWhiteSpace(queueName))
            throw new InvalidOperationException(
                $"CSAT email for tenant '{request.TenantId}' has no queue for its conversation to record a reply against.");

        var dispatchId = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"email:{bound.SurveyResponseId}:{bound.IssuedAt.ToUnixTimeSeconds()}");

        await _dataSource.ExecuteAsync(
            "INSERT INTO csat_pending_dispatches " +
            "(dispatch_id, tenant_id, channel, correlator, survey_id, queue_name, conversation_id, sent_at, expires_at, consumed_at) " +
            "VALUES (@DispatchId, @TenantId, 'email', @Correlator, @SurveyId, @QueueName, @ConversationId, @SentAt, @ExpiresAt, NULL) " +
            "ON CONFLICT (tenant_id, dispatch_id) DO NOTHING",
            p =>
            {
                p.Add(new NpgsqlParameter("DispatchId", dispatchId));
                p.Add(new NpgsqlParameter("TenantId", request.TenantId));
                p.Add(new NpgsqlParameter("Correlator", token));
                p.Add(new NpgsqlParameter("SurveyId", surveyId));
                p.Add(new NpgsqlParameter("QueueName", NpgsqlDbType.Text) { Value = queueName });
                p.Add(new NpgsqlParameter("ConversationId", NpgsqlDbType.Text) { Value = bound.ConversationId });
                p.Add(new NpgsqlParameter("SentAt", NpgsqlDbType.TimestampTz) { Value = now });
                p.Add(new NpgsqlParameter("ExpiresAt", NpgsqlDbType.TimestampTz) { Value = bound.IssuedAt + _tokenTtl });
            },
            cancellationToken).ConfigureAwait(false);

        var message = new EmailMessage
        {
            Recipients = [new EmailRecipient(request.RecipientAddress)],
            Subject = request.Subject,
            TextBody = request.Body,
            ReplyToAddress = request.ReplyToAddress,
        };

        await _emailService.SendAsync(message, cancellationToken).ConfigureAwait(false);
    }

    // survey_id is NOT NULL and the capture endpoint accepts only an entity id there, so with no active CSAT survey
    // the email is not sent (the conversation-end source only signals a tenant that has one). The endpoint also
    // refuses a blank queue name, so a conversation that resolves to no CSAT queue (no queue ever owned it) is not
    // surveyed either.
    private async Task<(string? SurveyId, string? QueueName)> ResolveSurveyAndQueueAsync(
        TenantId tenant, string conversationId, CancellationToken ct)
    {
        string? queueName = null;
        if (EntityId.IsValid(conversationId))
        {
            var conversation = await _conversationStore
                .GetByIdAsync(tenant, EntityId.From(conversationId), ct).ConfigureAwait(false);
            if (conversation is not null)
            {
                var queue = await CsatQueueResolver.ResolveAsync(_queueStore, tenant, conversation, ct).ConfigureAwait(false);
                queueName = queue?.Name;
            }
        }

        var surveys = await _surveyStore.GetActiveAsync(tenant, ct).ConfigureAwait(false);
        var csatSurvey = surveys.FirstOrDefault(s => s.Type == SurveyType.Csat);
        return (csatSurvey?.SurveyId.Value, queueName);
    }
}
