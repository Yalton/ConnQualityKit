using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ConnQualityKit;

public enum ConnectionHealth { Excellent, Good, Degraded, Timeout }

public readonly record struct ConnectionQuality(
    double PingMs, double JitterMs, double PacketLossPercent, ConnectionHealth Health)
{
    public static ConnectionQuality Host => new(0, 0, 0, ConnectionHealth.Excellent);
    public string ShortText => Health == ConnectionHealth.Timeout
        ? "TIMEOUT"
        : $"{PingMs:0} ms · {PacketLossPercent:0}%";
}

public static class ConnectionQualityPolicy
{
    public static ConnectionQuality Calculate(
        IReadOnlyCollection<double> rtts, IReadOnlyCollection<bool> outcomes, double staleSeconds)
    {
        var ping = rtts.Count == 0 ? 0 : rtts.Average();
        var jitter = 0.0;
        var samples = rtts.ToArray();
        for (var i = 1; i < samples.Length; i++) jitter += Math.Abs(samples[i] - samples[i - 1]);
        if (samples.Length > 1) jitter /= samples.Length - 1;
        var loss = outcomes.Count == 0 ? 0 : outcomes.Count(ok => !ok) * 100.0 / outcomes.Count;
        var health = staleSeconds > 5 ? ConnectionHealth.Timeout
            : staleSeconds > 2 || loss >= 15 || ping >= 250 || jitter >= 80 ? ConnectionHealth.Degraded
            : loss >= 5 || ping >= 120 || jitter >= 35 ? ConnectionHealth.Good
            : ConnectionHealth.Excellent;
        return new ConnectionQuality(ping, jitter, loss, health);
    }

    public static ConnectionQuality Sanitize(double ping, double jitter, double loss, int health) =>
        new(Math.Clamp(ping, 0, 5000), Math.Clamp(jitter, 0, 5000), Math.Clamp(loss, 0, 100),
            (ConnectionHealth)Math.Clamp(health, 0, (int)ConnectionHealth.Timeout));
}

/// <summary>
/// Rolling connection metrics derived from probe traffic supplied by an
/// <see cref="IProbeSource"/> the host attaches via <see cref="AttachProbeSource"/>.
/// Deliberately does not reference any clock module (see IProbeSource.cs) — the
/// library's flat, zero-dependency coupling rule applies even to modules the
/// library itself already ships.
/// Inert (LocalQuality stays ConnectionQuality.Host) only while offline/unnetworked
/// or while this instance is the server — see AttachProbeSource for the live-client,
/// no-source-yet case, which is not inert.
/// </summary>
public partial class ConnectionQualityMonitor : CanvasLayer
{
    public static ConnectionQualityMonitor Instance { get; private set; } = null!;

#nullable enable
    // Godot signals cannot marshal a C# record struct, so the signal carries
    // ConnectionQuality flattened (Health as its int enum value — cast back with
    // (ConnectionHealth)health). The typed C# event survives alongside it under
    // an `On` prefix, since the unprefixed name now belongs to the generated
    // signal event. Both are emitted from one place — see EmitQuality.
    [Signal] public delegate void QualityChangedEventHandler(
        long peerId, double pingMs, double jitterMs, double packetLossPercent, int health);

    /// <summary>Typed C# counterpart of the <see cref="SignalName.QualityChanged"/> signal.</summary>
    public event Action<long, ConnectionQuality>? OnQualityChanged;
    private IProbeSource? _probeSource;
#nullable restore

    public ConnectionQuality LocalQuality { get; private set; } = ConnectionQuality.Host;
    public IReadOnlyDictionary<long, ConnectionQuality> PeerQuality => _peerQuality;

    private readonly System.Collections.Generic.Dictionary<int, Probe> _probes = new();
    private readonly Queue<bool> _outcomes = new();
    private readonly Queue<double> _rtts = new();
    private readonly System.Collections.Generic.Dictionary<long, ConnectionQuality> _peerQuality = new();
    private readonly Dictionary<(long Peer, string Action), (long StartedMs, int Count)> _rateWindows = new();
    private Label _overlay = null!;
    private double _updateAccumulator;
    private long _lastResponseUsec;
    private bool _hasSample;

    private sealed record Probe(long SentUsec, bool Answered);

    public override void _Ready()
    {
        Instance = this;
        GD.Print("[ConnQualityKit] live");
        Layer = 90;
        if (DisplayServer.GetName() != "headless") BuildOverlay();
        // No NetworkClock/SessionManager subscriptions here — see AttachProbeSource
        // and the public Reset() below.
    }

    public override void _ExitTree()
    {
        if (Instance == this) Instance = null!;
    }

    /// <summary>
    /// Wires this monitor to a probe source. Calling this again with a new
    /// source detaches the old one first.
    ///
    /// Only inert (LocalQuality stays ConnectionQuality.Host) while offline,
    /// unnetworked, or this instance is the server. A live-networked client
    /// with no source attached — or one whose source hasn't delivered its
    /// first sample yet — is NOT inert: staleSeconds never advances past
    /// zero, so Calculate() reports Health = Timeout, which is an honest "no
    /// quality data yet" reading rather than a bug. To avoid spamming the
    /// server with that reading before real data exists, the outbound
    /// ReportQuality RPC is itself suppressed until at least one sample has
    /// arrived (see the _hasSample guard in _Process).
    /// </summary>
    public void AttachProbeSource(IProbeSource source)
    {
        if (_probeSource != null)
        {
            _probeSource.ProbeSent -= OnProbeSent;
            _probeSource.SampleReceived -= OnSampleReceived;
        }
        _probeSource = source;
        _probeSource.ProbeSent += OnProbeSent;
        _probeSource.SampleReceived += OnSampleReceived;
    }

    // Godot 4.6 auto-attaches an OfflineMultiplayerPeer to every SceneTree, so
    // Multiplayer.HasMultiplayerPeer() reports true even with no real peer
    // connected. Left unguarded, a solo/no-network run would take the "peer 1
    // is a live, healthy host" shortcut in ForPeer() and skip the "offline"
    // overlay message in _Process() — reporting on a session that doesn't
    // exist. Require a genuine, non-offline peer as well (same pattern
    // NetClockKit and RpcGuardKit use for their own offline-peer traps).
    private bool HasRealPeer() =>
        Multiplayer.MultiplayerPeer is not null and not OfflineMultiplayerPeer;

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event.IsActionPressed("network_debug"))
        {
            if (_overlay == null) return;
            _overlay.Visible = !_overlay.Visible;
            GetViewport().SetInputAsHandled();
        }
    }

    public override void _Process(double delta)
    {
        if (!HasRealPeer())
        {
            if (_overlay != null) _overlay.Text = "Network: offline";
            return;
        }
        _updateAccumulator += delta;
        if (_updateAccumulator < 0.5) return;
        _updateAccumulator = 0;
        ExpireProbes();
        Recalculate();
        UpdateOverlay();
        // Suppressed until _hasSample: without it, a live client whose probe
        // source hasn't delivered anything yet (attached late, or never
        // attached) would otherwise relay an honest-but-noisy Timeout reading
        // to the server every 0.5s. See AttachProbeSource's doc comment.
        if (!Multiplayer.IsServer() && _hasSample) RpcId(1, nameof(ReportQuality),
            LocalQuality.PingMs, LocalQuality.JitterMs,
            LocalQuality.PacketLossPercent, (int)LocalQuality.Health);
    }

    public ConnectionQuality ForPeer(long peerId)
    {
        if (HasRealPeer() && peerId == 1) return ConnectionQuality.Host;
        return _peerQuality.GetValueOrDefault(peerId,
            peerId == Multiplayer.GetUniqueId() ? LocalQuality :
            new ConnectionQuality(0, 0, 0, ConnectionHealth.Degraded));
    }

    private void OnProbeSent(int sequence, long sentUsec)
    {
        _probes[sequence] = new Probe(sentUsec, false);
        if (_lastResponseUsec == 0) _lastResponseUsec = sentUsec;
    }

    private void OnSampleReceived(int sequence, double rttMs)
    {
        _hasSample = true;
        _lastResponseUsec = (long)Time.GetTicksUsec();
        if (_probes.Remove(sequence)) AddOutcome(true);
        _rtts.Enqueue(rttMs);
        while (_rtts.Count > 30) _rtts.Dequeue();
    }

    private void ExpireProbes()
    {
        var cutoff = (long)Time.GetTicksUsec() - 2_000_000;
        foreach (var (sequence, probe) in _probes.ToArray())
        {
            if (probe.SentUsec >= cutoff) continue;
            _probes.Remove(sequence);
            AddOutcome(false);
        }
    }

    private void AddOutcome(bool received)
    {
        _outcomes.Enqueue(received);
        while (_outcomes.Count > 30) _outcomes.Dequeue();
    }

    private void Recalculate()
    {
        if (Multiplayer.IsServer())
        {
            LocalQuality = ConnectionQuality.Host;
            return;
        }
        var staleSeconds = _lastResponseUsec == 0
            ? double.MaxValue
            : (Time.GetTicksUsec() - (ulong)_lastResponseUsec) / 1_000_000.0;
        LocalQuality = ConnectionQualityPolicy.Calculate(_rtts, _outcomes, staleSeconds);
        ApplyPeerQuality(Multiplayer.GetUniqueId(), LocalQuality);
    }

    // The original handler gated on RpcSecurity.RequireServer/RequireKnownSender
    // and an RpcRateLimiter instance — all three now live in this library's own
    // RpcGuardKit module. Depending on it here would be the exact
    // library-references-library mistake the coupling rule forbids, so the
    // (small, self-contained) guard logic this handler actually needs is
    // duplicated inline instead. RequireKnownSender's original version also
    // checked SessionManager.Instance.Players.ContainsKey(sender) — a second,
    // host-specific coupling — which is dropped for the same reason RpcGuardKit
    // dropped it: a peer id resolving at all (sender > 0) is what's left.
    //
    // Minimal slice of RpcGuardKit.RpcRateLimiter, duplicated rather than
    // referenced (the spec forbids inter-module dependencies). Deliberate
    // omission: Forget(peerId) — this module has no disconnect hook, so
    // _rateWindows entries accumulate one per peer for the process lifetime,
    // and Reset() deliberately does not clear it either. See README porting caveats.
    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = false,
        TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void ReportQuality(double ping, double jitter, double loss, int health)
    {
        if (!HasRealPeer())
        {
            Log.Warn($"Rejected {nameof(ReportQuality)}: no real multiplayer peer connected");
            return;
        }
        if (!Multiplayer.IsServer())
        {
            Log.Warn($"Rejected {nameof(ReportQuality)}: handler is not running on the server");
            return;
        }
        var peerId = Multiplayer.GetRemoteSenderId();
        if (peerId <= 0)
        {
            Log.Warn($"Rejected {nameof(ReportQuality)}: unable to resolve a remote sender");
            return;
        }
        if (!AllowReport(peerId, nameof(ReportQuality), 8, 3000))
        {
            Log.Warn($"Rejected {nameof(ReportQuality)} from peer {peerId}: rate limit exceeded");
            return;
        }
        var quality = ConnectionQualityPolicy.Sanitize(ping, jitter, loss, health);
        ApplyPeerQuality(peerId, quality);
        Rpc(nameof(ReceiveQuality), peerId, quality.PingMs, quality.JitterMs,
            quality.PacketLossPercent, (int)quality.Health);
    }

    /// <summary>Fixed-window per-(peer, action) rate check — the minimal slice of RpcGuardKit's RpcRateLimiter this handler needs, duplicated rather than referenced.</summary>
    private bool AllowReport(long peerId, string action, int maximum, long windowMs)
    {
        if (maximum <= 0 || windowMs <= 0) return false;
        var now = (long)Time.GetTicksMsec();
        var key = (peerId, action);
        if (!_rateWindows.TryGetValue(key, out var window) || now - window.StartedMs >= windowMs)
        {
            _rateWindows[key] = (now, 1);
            return true;
        }
        if (window.Count >= maximum) return false;
        _rateWindows[key] = (window.StartedMs, window.Count + 1);
        return true;
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = false,
        TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void ReceiveQuality(long peerId, double ping, double jitter, double loss, int health) =>
        ApplyPeerQuality(peerId, ConnectionQualityPolicy.Sanitize(ping, jitter, loss, health));

    private void ApplyPeerQuality(long peerId, ConnectionQuality quality)
    {
        _peerQuality[peerId] = quality;
        // One place, both surfaces — keep these two lines together so the signal
        // and the typed event cannot drift apart.
        EmitSignal(SignalName.QualityChanged, peerId, quality.PingMs, quality.JitterMs,
                   quality.PacketLossPercent, (int)quality.Health);
        OnQualityChanged?.Invoke(peerId, quality);
    }

    private void BuildOverlay()
    {
        _overlay = new Label
        {
            Visible = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Position = new Vector2(-330, 16),
            Size = new Vector2(310, 150)
        };
        _overlay.SetAnchorsPreset(Control.LayoutPreset.TopRight);
        AddChild(_overlay);
    }

    private void UpdateOverlay()
    {
        if (_overlay == null) return;
        _overlay.Text = $"NETWORK  [{LocalQuality.Health}]\n" +
            $"Ping  {LocalQuality.PingMs:0.0} ms\nJitter  {LocalQuality.JitterMs:0.0} ms\n" +
            $"Loss  {LocalQuality.PacketLossPercent:0.0}%";
    }

    /// <summary>Clears all rolling state back to a fresh host-quality baseline. The host calls this when a match ends (originally wired to SessionManager.Instance.MatchEnded).</summary>
    public void Reset()
    {
        _probes.Clear();
        _outcomes.Clear();
        _rtts.Clear();
        _peerQuality.Clear();
        _lastResponseUsec = 0;
        _hasSample = false;
        LocalQuality = ConnectionQuality.Host;
    }
}
