using System.IO.Pipelines;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Transport;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups task 2.4 (M-wire): the far end of a real <see cref="AmiConnection"/>, in memory. It answers the
/// login handshake and then every <c>GetVar</c> with the bytes a test gives it, so the Sdk's own reader and response
/// deserializer parse what Asterisk sent, not what a double built.
/// </summary>
internal sealed class ScriptedAmiPeer : ISocketConnectionFactory, ISocketConnection
{
    private readonly Pipe _toClient = new();
    private readonly Pipe _fromClient = new();
    private readonly List<IReadOnlyDictionary<string, string>> _getVars = [];
    private Task _serving = Task.CompletedTask;

    /// <summary>
    /// The frame that answers one <c>GetVar</c> of the given ActionID, without the closing blank line, or
    /// <see langword="null"/> to stay silent.
    /// </summary>
    public Func<string, string?> AnswerGetVar { get; set; } =
        static actionId => $"Response: Error\r\nActionID: {actionId}\r\nMessage: No such channel";

    /// <summary>The fields of every <c>GetVar</c> received, in order.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> GetVars
    {
        get
        {
            lock (_getVars)
                return [.. _getVars];
        }
    }

    public bool IsConnected { get; private set; }

    public PipeReader Input => _toClient.Reader;

    public PipeWriter Output => _fromClient.Writer;

    /// <summary>
    /// A real connection logged in to <paramref name="peer"/>. Its own response bound is out of a test's reach, so a query
    /// that ends was ended by the code under test.
    /// </summary>
    public static async Task<AmiConnection> ConnectAsync(ScriptedAmiPeer peer)
    {
        var connection = new AmiConnection(
            Options.Create(new AmiConnectionOptions
            {
                Username = "platform", Password = "secret", AutoReconnect = false, EnableHeartbeat = false,
                ConnectionTimeout = TimeSpan.FromSeconds(30), DefaultResponseTimeout = TimeSpan.FromMinutes(30),
            }),
            peer, NullLogger<AmiConnection>.Instance);
        await connection.ConnectAsync();
        return connection;
    }

    public ISocketConnection Create() => this;

    public ISocketConnection FromStream(Stream stream) => throw new NotSupportedException();

    public ValueTask ConnectAsync(string hostname, int port, bool useSsl = false, CancellationToken cancellationToken = default)
    {
        IsConnected = true;
        _serving = Task.Run(ServeAsync, CancellationToken.None);
        return ValueTask.CompletedTask;
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        IsConnected = false;
        await _fromClient.Writer.CompleteAsync();
        await _serving;
    }

    public ValueTask DisposeAsync() => CloseAsync();

    private async Task ServeAsync()
    {
        await WriteAsync("Asterisk Call Manager/11.0.0\r\n");
        using var reader = new StreamReader(_fromClient.Reader.AsStream(), Encoding.UTF8);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.Length > 0)
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                fields[line[..colon]] = line[(colon + 1)..].Trim();
                continue;
            }

            if (Answer(fields) is { } frame)
                await WriteAsync(frame + "\r\n\r\n");
            fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        await _toClient.Writer.CompleteAsync();
    }

    private string? Answer(Dictionary<string, string> action)
    {
        var actionId = action["ActionID"];
        switch (action["Action"])
        {
            case "Challenge":
                return $"Response: Success\r\nActionID: {actionId}\r\nChallenge: 840415273";
            case "CoreSettings":
                return $"Response: Success\r\nActionID: {actionId}\r\nAsteriskVersion: 22.9.0";
            case "GetVar":
                lock (_getVars)
                    _getVars.Add(action);
                return AnswerGetVar(actionId);
            default:
                return $"Response: Success\r\nActionID: {actionId}";
        }
    }

    private async Task WriteAsync(string text) => await _toClient.Writer.WriteAsync(Encoding.UTF8.GetBytes(text));
}
