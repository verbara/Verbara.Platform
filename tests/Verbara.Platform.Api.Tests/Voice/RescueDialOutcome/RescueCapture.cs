using System.Globalization;
using System.Text.Json.Nodes;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.5 (M-wire): AMI frames captured by verbara-lab
/// <c>platform/voice-second-connection</c> (each fixture's header names the run, the file, its sha256, the lines and the
/// image digests), replayed as <see cref="ManagerEvent"/>s with <see cref="ManagerEvent.RawFields"/>. Only two values
/// are substituted, as each fixture header states: the captured ActionID becomes the ActionId the Originate under test
/// carried, and the captured ChannelId (when the capture set one) becomes the Originate's ChannelId.
/// </summary>
internal sealed class RescueCapture
{
    private static int s_uniqueSeq;

    /// <summary>A fresh Asterisk-shaped uniqueid, for an Originate that set no ChannelId.</summary>
    private static string NextUniqueId() =>
        string.Create(CultureInfo.InvariantCulture, $"1797900000.{Interlocked.Increment(ref s_uniqueSeq)}");

    private RescueCapture(string file, string? actionToken, string? channelToken, IReadOnlyList<CapturedFrame> frames)
    {
        File = file;
        ActionToken = actionToken;
        ChannelToken = channelToken;
        Frames = frames;
    }

    public string File { get; }

    /// <summary>The ActionID the captured Originate carried.</summary>
    public string? ActionToken { get; }

    /// <summary>The ChannelId the captured Originate carried (null: the capture set none, the leg kept its own id).</summary>
    public string? ChannelToken { get; }

    public IReadOnlyList<CapturedFrame> Frames { get; }

    public static RescueCapture Load(string file)
    {
        var path = Path.Join(AppContext.BaseDirectory, "Voice", "RescueDialOutcome", "Fixtures", file);
        var root = JsonNode.Parse(System.IO.File.ReadAllText(path))!.AsObject();
        var frames = new List<CapturedFrame>();
        foreach (var node in root["frames"]!.AsArray())
        {
            var line = node!["line"]!.GetValue<int>();
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in node["frame"]!.AsObject())
            {
                if (key is "at" or "_t")
                    continue;                         // the lab's own receive stamps, not AMI fields
                fields[key] = value!.GetValueKind() == System.Text.Json.JsonValueKind.String
                    ? value.GetValue<string>()
                    : value.ToJsonString();
            }
            frames.Add(new CapturedFrame(line, fields));
        }
        return new RescueCapture(
            file, root["actionToken"]?.GetValue<string>(), root["channelToken"]?.GetValue<string>(), frames);
    }

    /// <summary>
    /// The frames as the Originate under test would have received them: <see cref="ActionToken"/> → its ActionId,
    /// <see cref="ChannelToken"/> → its ChannelId, or a fresh Asterisk-shaped uniqueid when it set none.
    /// </summary>
    public IReadOnlyList<ManagerEvent> For(OriginateAction sent)
    {
        ArgumentNullException.ThrowIfNull(sent);
        var actionId = sent.ActionId ?? throw new InvalidOperationException("the replay connection assigns every ActionId");
        var channelId = sent.ChannelId ?? NextUniqueId();

        var events = new List<ManagerEvent>(Frames.Count);
        foreach (var frame in Frames)
        {
            var raw = new Dictionary<string, string>(frame.Fields.Count, StringComparer.Ordinal);
            foreach (var (key, value) in frame.Fields)
            {
                raw[key] = ActionToken is not null && string.Equals(value, ActionToken, StringComparison.Ordinal) && key == "ActionID"
                    ? actionId
                    : ChannelToken is not null && string.Equals(value, ChannelToken, StringComparison.Ordinal)
                        ? channelId
                        : value;
            }
            raw.TryGetValue("Event", out var name);
            raw.TryGetValue("Uniqueid", out var uniqueId);
            raw.TryGetValue("Privilege", out var privilege);
            events.Add(new ManagerEvent
            {
                EventType = name,
                UniqueId = uniqueId,
                Privilege = privilege,
                Timestamp = raw.TryGetValue("Timestamp", out var ts)
                    && double.TryParse(ts, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : null,
                RawFields = raw,
            });
        }
        return events;
    }

    /// <summary>The captured frame with this event name (exactly one expected).</summary>
    public CapturedFrame Single(string eventName) =>
        Frames.Single(f => f.Fields.TryGetValue("Event", out var e) && e == eventName);

    internal sealed record CapturedFrame(int Line, IReadOnlyDictionary<string, string> Fields);
}
