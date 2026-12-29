using System.Text.Json.Nodes;
using Verbara.Sdk.Ami.Responses;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups task 0.8 (design D6, premise P11): Asterisk's own answers to <c>GetVar CHANNEL(state)</c> about
/// a dialed leg, one per thing the carrier had sent, plus the refusal a login without the permission got (task 0.9), from the
/// lab runs the fixtures name. No test writes a state by hand.
/// </summary>
internal sealed record LegStateCapture(string Arm, string Moment, string ActionId, string Frame)
{
    private static readonly IReadOnlyList<LegStateCapture> s_all = Load();

    /// <summary>The arms read while nobody had answered the leg.</summary>
    public static IEnumerable<string> UnansweredArms => s_all.Where(c => c.Moment == "unanswered").Select(c => c.Arm);

    public static LegStateCapture Of(string arm, string moment) => s_all.Single(c => c.Arm == arm && c.Moment == moment);

    /// <summary>Asterisk's answer to a login that may not read the channel.</summary>
    public static LegStateCapture Refused => Of("nocall", "refused");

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

    private static List<LegStateCapture> Load() =>
        [.. LoadFile("leg-state-getvar-unanswered.v1.json"), .. LoadFile("leg-state-getvar-refused.v1.json")];

    private static List<LegStateCapture> LoadFile(string name)
    {
        var file = Path.Join(AppContext.BaseDirectory, "Voice", "RescueDialOutcome", "Fixtures", name);
        return [.. JsonNode.Parse(File.ReadAllText(file))!["frames"]!.AsArray().Select(f => new LegStateCapture(
            f!["arm"]!.GetValue<string>(), f["moment"]!.GetValue<string>(), f["actionId"]!.GetValue<string>(), f["frame"]!.GetValue<string>()))];
    }
}
