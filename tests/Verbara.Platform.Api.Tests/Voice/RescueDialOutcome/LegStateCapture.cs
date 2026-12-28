using System.Text.Json.Nodes;
using Verbara.Sdk.Ami.Responses;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups task 0.8 (design D6, premise P11): Asterisk's own answers to <c>GetVar CHANNEL(state)</c> about
/// a dialed leg, one per thing the carrier had sent, from the lab run the fixture names. No test writes a state by hand.
/// </summary>
internal sealed record LegStateCapture(string Arm, string Moment, string ActionId, string Frame)
{
    private static readonly IReadOnlyList<LegStateCapture> s_all = Load();

    /// <summary>The arms read while nobody had answered the leg.</summary>
    public static IEnumerable<string> UnansweredArms => s_all.Where(c => c.Moment == "unanswered").Select(c => c.Arm);

    public static LegStateCapture Of(string arm, string moment) => s_all.Single(c => c.Arm == arm && c.Moment == moment);

    /// <summary>The captured answer that names <paramref name="state"/>; it throws for a state Asterisk never answered.</summary>
    public static LegStateCapture Naming(string state) => s_all.First(c => c.Field("Value") == state);

    /// <summary>The bytes, with the ActionID of the query under test, as Asterisk echoes it.</summary>
    public string FrameFor(string actionId) => Frame.Replace(ActionId, actionId, StringComparison.Ordinal);

    /// <summary>The same answer for a connection double that returns typed responses.</summary>
    public GetVarResponse Response() =>
        new() { Response = Field("Response"), Message = Field("Message"), Variable = Field("Variable"), Value = Field("Value") };

    private string? Field(string name)
    {
        var prefix = name + ": ";
        return Frame.Split("\r\n").FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
    }

    private static List<LegStateCapture> Load()
    {
        var file = Path.Join(AppContext.BaseDirectory, "Voice", "RescueDialOutcome", "Fixtures", "leg-state-getvar-unanswered.v1.json");
        return [.. JsonNode.Parse(File.ReadAllText(file))!["frames"]!.AsArray().Select(f => new LegStateCapture(
            f!["arm"]!.GetValue<string>(), f["moment"]!.GetValue<string>(), f["actionId"]!.GetValue<string>(), f["frame"]!.GetValue<string>()))];
    }
}
