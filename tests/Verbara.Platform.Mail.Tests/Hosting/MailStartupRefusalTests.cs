namespace Verbara.Platform.Mail.Tests.Hosting;

/// <summary>
/// Program.cs turns a refused start into exit 1 and one line only when it is the process's entry point
/// (<c>HostStartupExit.IsProcessEntry</c>, hosts-refused-start-exit-cleanly). Under a test host it is not, so the
/// refusal must still escape the entry point to the factory that starts it: without the filter the entry point would
/// swallow it, return 1, and the factory would start a host that refused.
/// </summary>
public sealed class MailStartupRefusalTests
{
    [Fact]
    public void Start_ShouldThrowTheRefusalToTheTestHost_WhenTheMailboxIsOnWithoutItsForwardAddress()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Imap:Enabled"] = "true",
            ["Services:ServiceKey"] = "mail-startup-refusal-tests-service-key",
            ["Imap:Mailboxes:0:TenantId"] = "tenant-1",
            ["Imap:Mailboxes:0:Host"] = "127.0.0.1",
            ["Imap:Mailboxes:0:Port"] = "1",
            ["Imap:Mailboxes:0:UseTls"] = "false",
            ["Imap:Mailboxes:0:Username"] = "csat@example.test",
            ["Imap:Mailboxes:0:Password"] = "mailbox-password",
            ["Imap:TokenSigningSecret"] = "mail-startup-refusal-tests-reply-token-secret",
            // CsatCapture:ApiBaseAddress left out: the reply-mailbox validator refuses the start.
        };
        using var factory = new LogCapturingMailFactory(new LogRecordCapture(), settings);

        var start = () => factory.Server;

        var thrown = start.Should().Throw<Exception>(because: "a test host must still see why the host refused to start").Which;
        Messages(thrown).Should().Contain(m => m.Contains("CsatCapture__ApiBaseAddress", StringComparison.Ordinal));
    }

    private static IEnumerable<string> Messages(Exception thrown)
    {
        for (Exception? e = thrown; e is not null; e = e.InnerException)
        {
            yield return e.Message;
            if (e is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions)
                    yield return inner.Message;
        }
    }
}
