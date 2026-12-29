using System.Globalization;
using System.Runtime.CompilerServices;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Responses;
using Verbara.Sdk.Enums;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.5: the primary AMI connection of the replay rig. It answers an
/// Originate the way Asterisk answers an async one (<c>Response: Success</c>, <c>Message: Originate successfully
/// queued</c>: the action response, not the dial outcome; the AMI tap of the lab runs sees only events, so this
/// response is the one value the rig writes itself), assigns an ActionId to an action that carries none as the Sdk does
/// on send, answers every <c>GetVar</c> with an error (an empty read, as when the leg is already gone), and delivers
/// replayed capture frames to every subscriber, through both <see cref="OnEvent"/> and <see cref="Subscribe(IObserver{ManagerEvent})"/>.
/// </summary>
internal sealed class ReplayAmiConnection : IAmiConnection
{
    private readonly Lock _gate = new();
    private readonly List<IObserver<ManagerEvent>> _observers = [];
    private readonly List<OriginateAction> _originates = [];
    private readonly List<GetVarAction> _getVars = [];
    private int _actionSeq;

    /// <summary>The connection's state; a test sets it to take the primary voice connection down (task 2.8).</summary>
    public AmiConnectionState State { get; set; } = AmiConnectionState.Connected;

    public string? AsteriskVersion => "22.9.0";

    /// <summary>Every Originate sent on this connection, in order.</summary>
    public IReadOnlyList<OriginateAction> Originates
    {
        get
        {
            lock (_gate)
                return [.. _originates];
        }
    }

    public event Func<ManagerEvent, ValueTask>? OnEvent;

    /// <summary>How many handlers are attached to <see cref="OnEvent"/> (task 2.1: the observer subscribes once, on first use).</summary>
    public int EventHandlerCount => OnEvent?.GetInvocationList().Length ?? 0;

    /// <summary>
    /// Called with each Originate as it is sent, before its action response is returned (task 2.1: a test starts the
    /// dial's events from here, so they race the response as on the wire).
    /// </summary>
    public Action<OriginateAction>? AfterOriginate { get; set; }

    /// <summary>
    /// The value a <c>GetVar</c> reads for a variable (task 2.4: the bridge's call-start link reads
    /// <c>VERBARA_OUTBOUND_ID</c> and <c>TENANT_ID</c>), or <see langword="null"/> for the default empty read.
    /// </summary>
    public Func<string, string?>? GetVarValue { get; set; }

    /// <summary>
    /// The answer to one <c>GetVar</c> (rescue-callback-follow-ups task 1.2: what Asterisk says about a dialed leg at the
    /// deadline), or <see langword="null"/> to fall through to <see cref="GetVarValue"/> and the default error.
    /// </summary>
    public Func<GetVarAction, GetVarResponse?>? OnGetVar { get; set; }

    /// <summary>Every <c>GetVar</c> sent on this connection, in order.</summary>
    public IReadOnlyList<GetVarAction> GetVars
    {
        get
        {
            lock (_gate)
                return [.. _getVars];
        }
    }

    public event Action? Reconnected
    {
        add { }
        remove { }
    }

    public ValueTask ConnectAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask<ManagerResponse> SendActionAsync(ManagerAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            action.ActionId ??= string.Create(CultureInfo.InvariantCulture, $"replay_{++_actionSeq}");
            if (action is OriginateAction originate)
                _originates.Add(originate);
            if (action is GetVarAction getVar)
                _getVars.Add(getVar);
        }

        if (action is OriginateAction sent)
            AfterOriginate?.Invoke(sent);

        var response = action is GetVarAction
            ? new ManagerResponse { ActionId = action.ActionId, Response = "Error", Message = "No such channel" }
            : new ManagerResponse
            {
                ActionId = action.ActionId,
                Response = "Success",
                Message = action is OriginateAction ? "Originate successfully queued" : null,
            };
        return ValueTask.FromResult(response);
    }

    public async ValueTask<TResponse> SendActionAsync<TResponse>(ManagerAction action, CancellationToken cancellationToken = default)
        where TResponse : ManagerResponse
    {
        var plain = await SendActionAsync(action, cancellationToken).ConfigureAwait(false);
        if (typeof(TResponse) == typeof(GetVarResponse) && action is GetVarAction asked && OnGetVar?.Invoke(asked) is { } answer)
        {
            answer.ActionId = plain.ActionId;
            return AsResponse<TResponse>(answer);
        }

        if (typeof(TResponse) == typeof(GetVarResponse)
            && action is GetVarAction { Variable: { } variable } && GetVarValue?.Invoke(variable) is { } value)
            return AsResponse<TResponse>(new GetVarResponse { ActionId = plain.ActionId, Response = "Success", Value = value });
        if (typeof(TResponse) == typeof(GetVarResponse))
            return AsResponse<TResponse>(new GetVarResponse { ActionId = plain.ActionId, Response = plain.Response, Message = plain.Message });
        return plain as TResponse
            ?? throw new NotSupportedException($"the replay connection does not answer {typeof(TResponse).Name}");
    }

    private static TResponse AsResponse<TResponse>(ManagerResponse response)
        where TResponse : ManagerResponse =>
        response as TResponse
            ?? throw new NotSupportedException($"the replay connection does not answer {typeof(TResponse).Name}");

    public async IAsyncEnumerable<ManagerEvent> SendEventGeneratingActionAsync(
        ManagerAction action, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await SendActionAsync(action, cancellationToken).ConfigureAwait(false);
        yield break;
    }

    public IDisposable Subscribe(IObserver<ManagerEvent> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_gate)
            _observers.Add(observer);
        return new Unsubscriber(this, observer);
    }

    /// <summary>Delivers each frame, in order, to every subscriber, as the Sdk's event loop does.</summary>
    public async Task ReplayAsync(IEnumerable<ManagerEvent> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        foreach (var frame in frames)
        {
            var handlers = OnEvent;
            if (handlers is not null)
            {
                foreach (var handler in handlers.GetInvocationList().Cast<Func<ManagerEvent, ValueTask>>())
                    await handler(frame).ConfigureAwait(false);
            }

            IObserver<ManagerEvent>[] observers;
            lock (_gate)
                observers = [.. _observers];
            foreach (var observer in observers)
                observer.OnNext(frame);
        }
    }

    public ValueTask DisconnectAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class Unsubscriber(ReplayAmiConnection owner, IObserver<ManagerEvent> observer) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
                owner._observers.Remove(observer);
        }
    }
}
