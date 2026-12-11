using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Verbara.Platform.Core;

namespace Verbara.Platform.Audit;

/// <summary>
/// An immutable record of an action taken within a tenant.
/// </summary>
public sealed class AuditEntry : ITenantScoped
{
    /// <summary>Unique identifier for this audit entry.</summary>
    public required EntityId EntryId { get; init; }

    /// <inheritdoc />
    public required TenantId TenantId { get; init; }

    /// <summary>
    /// Action that occurred, e.g. "conversation.created", "login.success", "role.assigned".
    /// </summary>
    public required string Action { get; init; }

    /// <summary>
    /// Audit category. Must be one of the values allowed by the
    /// audit_entries_category_check constraint (001_Baseline, widened by 029 and 033):
    /// "auth", "billing", "config", "tenant", "security", "impersonation",
    /// "retention", "data", "rbac", "data_access", "admin", "conversations",
    /// "queues", "reports", "operational", "license", "contact", "csat". A value outside
    /// this set is rejected by Postgres (23514) — add a category in a new migration
    /// before writing it. AuditCategoryGuardTests (Governance.Tests) fails when the
    /// code, this list and the constraint disagree.
    /// </summary>
    public string Category { get; init; } = "config";

    /// <summary>
    /// Severity: "info", "warning", or "critical".
    /// </summary>
    public string Severity { get; init; } = "info";

    /// <summary>
    /// Who performed the action — user ID, API key ID, or "system".
    /// </summary>
    public string ActorId { get; init; } = "system";

    /// <summary>
    /// Type of actor: "user", "api_key", "system", or "ai".
    /// The "ai" value is used for entries describing automated decisions made by the AI
    /// typification classifier (GDPR Art. 22 traceability — migration 006).
    /// </summary>
    public string ActorType { get; init; } = "system";

    /// <summary>
    /// Identifier of the entity the action was performed on (optional).
    /// </summary>
    public string? TargetId { get; init; }

    /// <summary>
    /// Type of the entity the action was performed on, e.g. "Conversation", "Role" (optional).
    /// </summary>
    public string? TargetType { get; init; }

    /// <summary>
    /// Groups related audit actions across a single request or workflow.
    /// </summary>
    public Guid? CorrelationId { get; init; }

    /// <summary>
    /// Before/after snapshot for mutation events.
    /// </summary>
    public AuditChanges? Changes { get; init; }

    /// <summary>
    /// SHA-256 (hex) tamper-evidence hash computed by <see cref="DefaultAuditService"/> over the
    /// entry's canonical identifying fields. Non-null for all entries created from v1.4 onwards.
    /// This is a plain SHA-256 over the entry's canonical fields providing tamper-evidence against
    /// accidental modification or corruption; it is NOT an HMAC and does not defend against a
    /// database-level actor who can recompute the hash (that would require a managed secret, which
    /// is outside the current scope).
    /// </summary>
    public string? IntegrityHash { get; init; }

    /// <summary>
    /// When set, indicates the action was performed during an impersonation session.
    /// Contains the user ID of the admin who initiated the impersonation.
    /// </summary>
    public string? ImpersonatorId { get; init; }

    /// <summary>Optional key/value metadata providing additional context for the action.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>When the action occurred.</summary>
    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>
    /// Per-record retention floor (ADR-0034 Decision 4). When set, the blanket time-based purge in
    /// <c>AuditRetentionService</c> MUST NOT delete this record before this UTC instant, so a record
    /// still inside its window (e.g. an autonomous-disposition decision within the correction window)
    /// survives an older cutoff. Null (the default) means the record is subject to the normal blanket
    /// purge with no floor. Purge-logic enforcement lands in a later phase.
    /// </summary>
    public DateTimeOffset? RetainUntil { get; init; }

    // ─── Backward-compatible aliases ──────────────────────────────────────────

    /// <summary>
    /// Alias for <see cref="TargetType"/>. Setting this initialises <see cref="TargetType"/>;
    /// getting it returns <see cref="TargetType"/> ?? "".
    /// </summary>
    [Obsolete("Use TargetType. This alias is kept for backward compatibility.")]
    public string EntityType
    {
        get => TargetType ?? string.Empty;
        init => TargetType = value;
    }

    /// <summary>
    /// Alias for <see cref="TargetId"/>. Setting this initialises <see cref="TargetId"/>;
    /// getting it returns <see cref="TargetId"/> ?? "".
    /// </summary>
    [Obsolete("Use TargetId. This alias is kept for backward compatibility.")]
    public string EntityId
    {
        get => TargetId ?? string.Empty;
        init => TargetId = value;
    }

    /// <summary>
    /// Alias for <see cref="ActorId"/>. Setting this initialises <see cref="ActorId"/>;
    /// getting it returns <see cref="ActorId"/>.
    /// </summary>
    [Obsolete("Use ActorId. This alias is kept for backward compatibility.")]
    public string? PerformedBy
    {
        get => ActorId == "system" ? null : ActorId;
        init => ActorId = value ?? "system";
    }

    /// <summary>
    /// Alias for <see cref="Metadata"/>. Setting this initialises <see cref="Metadata"/>;
    /// getting it returns <see cref="Metadata"/>.
    /// </summary>
    [Obsolete("Use Metadata. This alias is kept for backward compatibility.")]
    public IReadOnlyDictionary<string, string>? Details
    {
        get => Metadata;
        init => Metadata = value;
    }
}

/// <summary>
/// Captures before/after state for mutation audit events, each side a JSON value (an object or an array for an event
/// recorded by this version; a string for a snapshot an earlier version stored as text) or null.
/// </summary>
/// <remarks>
/// A writer builds it with <see cref="Of{T}(T, T, JsonTypeInfo{T})"/> or
/// <see cref="Of{TBefore, TAfter}(TBefore, TAfter, JsonTypeInfo{TBefore}, JsonTypeInfo{TAfter})"/> and the
/// source-generated metadata of a named snapshot type, so the snapshot is serialized the same way in every build of the
/// Api, the Native AOT image included, and no overload takes <see cref="object"/>. The stores write and read the JSON
/// as it is. A side that holds no JSON value (<c>default(JsonElement)</c>) is refused with
/// <see cref="ArgumentException"/> when the record is built, so it never reaches the store's insert.
/// </remarks>
public sealed record AuditChanges(JsonElement? Before, JsonElement? After)
{
    private readonly JsonElement? _before = Defined(Before, nameof(Before));
    private readonly JsonElement? _after = Defined(After, nameof(After));

    /// <summary>The state before the change, or null.</summary>
    public JsonElement? Before
    {
        get => _before;
        init => _before = Defined(value, nameof(Before));
    }

    /// <summary>The state after the change, or null.</summary>
    public JsonElement? After
    {
        get => _after;
        init => _after = Defined(value, nameof(After));
    }

    private static JsonElement? Defined(JsonElement? side, string name) =>
        side is { ValueKind: JsonValueKind.Undefined }
            ? throw new ArgumentException("An audit snapshot side must be null or hold a JSON value.", name)
            : side;

    /// <summary>The snapshots <paramref name="before"/> and <paramref name="after"/> of one type; a null side stays null.</summary>
    public static AuditChanges Of<T>(T? before, T? after, JsonTypeInfo<T> typeInfo) =>
        Of(before, after, typeInfo, typeInfo);

    /// <summary>The snapshots <paramref name="before"/> and <paramref name="after"/> of two types; a null side stays null.</summary>
    public static AuditChanges Of<TBefore, TAfter>(
        TBefore? before, TAfter? after, JsonTypeInfo<TBefore> beforeTypeInfo, JsonTypeInfo<TAfter> afterTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(beforeTypeInfo);
        ArgumentNullException.ThrowIfNull(afterTypeInfo);
        return new AuditChanges(
            before is null ? null : JsonSerializer.SerializeToElement(before, beforeTypeInfo),
            after is null ? null : JsonSerializer.SerializeToElement(after, afterTypeInfo));
    }
}
