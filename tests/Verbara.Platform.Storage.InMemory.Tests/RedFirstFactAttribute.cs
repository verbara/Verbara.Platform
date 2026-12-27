using Xunit;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// rescue-callback-follow-ups task 1.2: a red-first regression test, written against the unfixed code and committed
/// before the fix. It is reported as skipped, with this reason, in the ordinary run, so the suite stays green while the
/// fix is built; it runs when <c>VERBARA_RED_FIRST=rescue-follow-ups</c> is set:
/// <code>VERBARA_RED_FIRST=rescue-follow-ups dotnet test tests/Verbara.Platform.Api.Tests --filter "RedFirst=rescue-follow-ups"</code>
/// Pair it with <c>[Trait("RedFirst", RedFirstFactAttribute.Change)]</c>, which that filter reads. The task that makes a
/// test green replaces this attribute with <c>[Fact]</c> (and drops the trait); the change's integration gate (task 3.1)
/// deletes this attribute, so the build fails while any test still carries it and none of the set ships skipped.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests and Verbara.Platform.Api.Tests.</remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RedFirstFactAttribute : FactAttribute
{
    /// <summary>The environment variable that runs the red-first set.</summary>
    public const string Variable = "VERBARA_RED_FIRST";

    /// <summary>The value of <see cref="Variable"/>, and of the <c>RedFirst</c> trait, for this change.</summary>
    public const string Change = "rescue-follow-ups";

    public RedFirstFactAttribute(string fixedBy)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(Variable), Change, StringComparison.Ordinal))
            Skip = $"red-first regression test of rescue-callback-follow-ups (task 1.2), red on the unfixed code until "
                + $"{fixedBy}; run it with {Variable}={Change}";
    }
}
