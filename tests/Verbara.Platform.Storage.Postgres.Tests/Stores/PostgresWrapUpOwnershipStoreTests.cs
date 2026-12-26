using Verbara.Platform.Conversations;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Xunit;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// <see cref="WrapUpOwnershipStoreContract"/> against <see cref="PostgresConversationStore"/> on a real Postgres (a fresh
/// database per test, every migration applied): rescue-callback-follows-the-dial-outcome task 1.7 (design D10).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresWrapUpOwnershipStoreTests : WrapUpOwnershipStoreContract, IClassFixture<ConversationClockFixture>
{
    private readonly ConversationClockFixture _fixture;

    public PostgresWrapUpOwnershipStoreTests(ConversationClockFixture fixture) => _fixture = fixture;

    protected override async Task<IConversationStore> NewStoreAsync() =>
        new PostgresConversationStore(await _fixture.CreateDatabaseAsync());
}
