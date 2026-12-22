using Verbara.Platform.Conversations;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Xunit;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// <see cref="RescueCancelLookupStoreContract"/> against <see cref="PostgresConversationStore"/> on a real Postgres (a fresh
/// database per test, every migration applied): rescue-callback-follows-the-dial-outcome task 2.5 (design D7).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresRescueCancelLookupStoreTests : RescueCancelLookupStoreContract, IClassFixture<ConversationClockFixture>
{
    private readonly ConversationClockFixture _fixture;

    public PostgresRescueCancelLookupStoreTests(ConversationClockFixture fixture) => _fixture = fixture;

    protected override async Task<IConversationStore> NewStoreAsync() =>
        new PostgresConversationStore(await _fixture.CreateDatabaseAsync());
}
