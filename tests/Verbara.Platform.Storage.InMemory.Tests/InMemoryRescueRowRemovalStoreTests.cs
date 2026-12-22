using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Stores;
using Verbara.Platform.Storage.TestSupport;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary><see cref="RescueRowRemovalStoreContract"/> against <see cref="InMemoryConversationStore"/> and its message store.</summary>
public sealed class InMemoryRescueRowRemovalStoreTests : RescueRowRemovalStoreContract
{
    protected override Task<(IConversationStore Conversations, IMessageStore Messages)> NewStoresAsync()
    {
        var messages = new InMemoryMessageStore();
        return Task.FromResult<(IConversationStore, IMessageStore)>((new InMemoryConversationStore(messages), messages));
    }
}
