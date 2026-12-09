using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Api.Services;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Pro.CsatRunner.Engine;
using Verbara.Sdk.Pro.CsatRunner.Tokens;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// Spec csat "CSAT email reply token secret" (task 2.2): the real composition of <c>Program.cs</c>, with no CSAT stub,
/// builds Pro's orchestrator (what <c>Host.StartAsync</c> does) whether <c>Csat:Email:TokenSigningSecret</c> is unset,
/// empty, or unset with only <c>Csat:WebChatTokenSecret</c> set, and its reply-token signer is Platform's deferred one,
/// which signs nothing in any of those cases.
/// </summary>
public sealed class CsatEmailReplySecretCompositionTests : IClassFixture<UnifiedPlatformApiFactory>
{
    private const string EmailSecretSetting = "Csat:Email:TokenSigningSecret";
    private const string WebChatSecretSetting = "Csat:WebChatTokenSecret";
    private const string WebChatSecret = "csat-webchat-secret-0123456789abcdef";

    private readonly UnifiedPlatformApiFactory _factory;

    public CsatEmailReplySecretCompositionTests(UnifiedPlatformApiFactory factory) => _factory = factory;

    public static TheoryData<string> Cases => ["unset", "empty", "webchat-only"];

    [Theory]
    [MemberData(nameof(Cases))]
    public void Composition_ShouldBuildTheOrchestratorAndSignNothing_WhenTheEmailSecretIsNotUsable(string arm)
    {
        using var factory = _factory.WithWebHostBuilder(b =>
        {
            if (arm == "empty")
                b.UseSetting(EmailSecretSetting, string.Empty);
            if (arm == "webchat-only")
                b.UseSetting(WebChatSecretSetting, WebChatSecret);
        });
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;

        // Host.StartAsync builds the orchestrator, every channel adapter and, through the email adapter, the signer.
        sp.GetRequiredService<CsatRunnerOrchestrator>().Should().NotBeNull();
        sp.GetServices<ICsatChannelAdapter>().Should().Contain(a => a.Channel == "email");

        var signer = sp.GetRequiredService<ICsatReplyTokenSigner>();
        signer.Should().BeOfType<DeferredCsatEmailReplyTokenSigner>();

        var sign = () => signer.Sign("ten-1", "conv-1", "resp-1", DateTimeOffset.UtcNow);
        sign.Should().Throw<InvalidOperationException>().WithMessage($"*{EmailSecretSetting}*");
    }

    [Fact]
    public void Composition_ShouldSignWithTheEmailSecret_WhenItIsUsable()
    {
        const string emailSecret = "csat-email-secret-0123456789abcdef-44bytes!!";
        using var factory = _factory.WithWebHostBuilder(b => b
            .UseSetting(EmailSecretSetting, emailSecret)
            .UseSetting(WebChatSecretSetting, WebChatSecret));
        using var client = factory.CreateClient();

        var now = DateTimeOffset.UtcNow;
        var token = factory.Services.GetRequiredService<ICsatReplyTokenSigner>().Sign("ten-1", "conv-1", "resp-1", now);

        new HmacCsatReplyTokenSigner(emailSecret, TimeSpan.FromDays(7)).Verify(token, now).Should().NotBeNull();
        new HmacCsatReplyTokenSigner(WebChatSecret, TimeSpan.FromDays(7)).Verify(token, now).Should().BeNull();
    }
}
