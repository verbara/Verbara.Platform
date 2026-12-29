using System.Text.Json.Serialization;
using Verbara.Platform.Surveys;
using Verbara.Platform.Typification;

namespace Verbara.Platform.Api.Endpoints;

// The before/after snapshots of the audit events whose route returns no DTO of its own (openspec
// tenants-read-their-own-audit, design D12 rule 2). Each record carries the members its sites recorded before, each
// nullable so a site writes only its own: ApiJsonContext omits nulls. Ids are their string value; enums their name.
// Every record is registered in ApiJsonContext, which AuditChanges.Of serializes through.

/// <summary>A tenant, as its management, Partner customer and lifecycle routes record it.</summary>
internal sealed record TenantAudit(
    string? TenantId = null,
    string? Name = null,
    string? Type = null,
    string? Status = null,
    string? Plan = null,
    string? Reason = null);

/// <summary>A management API key.</summary>
internal sealed record ApiKeyAudit(
    string? KeyId = null,
    string? Name = null,
    DateTimeOffset? ExpiresAt = null,
    bool? IsRevoked = null);

/// <summary>A billing rate card.</summary>
internal sealed record RateCardAudit(string Name, string Currency, bool IsDefault, int? RateCount = null);

/// <summary>An invoice: its generation, its status alone, or its status and payment status when a tenant delete voids it.</summary>
internal sealed record InvoiceAudit(
    DateTimeOffset? PeriodStart = null,
    DateTimeOffset? PeriodEnd = null,
    string? Currency = null,
    decimal? Total = null,
    string? Status = null,
    string? PaymentStatus = null);

/// <summary>A tenant's quota.</summary>
internal sealed record TenantQuotaAudit(
    int? MaxConcurrentChannels,
    int? MaxActiveCampaigns,
    long? MaxMonthlyVoiceMinutes,
    long? MaxMonthlyMessages,
    long? MaxStorageBytes,
    int? MaxActiveAgents,
    string QuotaAction);

/// <summary>A dunning record's pause.</summary>
internal sealed record DunningAudit(bool IsPaused);

/// <summary>A dunning record a tenant delete closes: whether it is open, and the stage it keeps.</summary>
internal sealed record DunningCloseAudit(bool IsActive, string CurrentStage);

/// <summary>The statuses a recorded payment restores, under the member names the event has always carried.</summary>
internal sealed record PaymentRecoveryAudit(
    [property: JsonPropertyName("payment_status")] string PaymentStatus,
    [property: JsonPropertyName("invoice_status")] string InvoiceStatus,
    [property: JsonPropertyName("tenant_status")] string TenantStatus);

/// <summary>The installation's system settings.</summary>
internal sealed record SystemSettingsAudit(string? PlatformName, string? DefaultTimezone, string? DefaultLanguage);

/// <summary>A survey.</summary>
internal sealed record SurveyAudit(string SurveyId, string? Name = null, SurveyType? Type = null, bool? IsActive = null);

/// <summary>The agent assist feature toggle (never its credentials).</summary>
internal sealed record AgentAssistFeatureAudit(bool Enabled, string? Provider);

/// <summary>A CSAT template.</summary>
internal sealed record CsatTemplateAudit(string Channel, string Locale, bool IsDefault);

/// <summary>A flow.</summary>
internal sealed record FlowAudit(string FlowId, string? Name = null, int? Version = null);

/// <summary>A tenant role.</summary>
internal sealed record RoleAudit(string RoleId, string? Name = null, string? Description = null);

/// <summary>One role of one user.</summary>
internal sealed record UserRoleAudit(string UserId, string RoleId);

/// <summary>A bot.</summary>
internal sealed record BotAudit(string BotId, string? Name, bool IsActive);

/// <summary>The autonomous typification gate: who attested or who revoked it.</summary>
internal sealed record TypificationGateAudit(string? AttestedByUserId = null, string? RevokedByUserId = null);

/// <summary>A typification schema.</summary>
internal sealed record TypificationSchemaAudit(
    string SchemaId, string? Name = null, int? Version = null, bool? IsPublished = null);

/// <summary>A typification binding.</summary>
internal sealed record TypificationBindingAudit(string BindingId, BindingScope? Scope = null, string? SchemaId = null);

/// <summary>A deleted skill definition: its name.</summary>
internal sealed record SkillDeletedAudit(string Name);
