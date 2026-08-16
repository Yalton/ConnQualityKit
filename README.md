# ConnQualityKit (Godot C# addon)

A rolling ping/jitter/packet-loss monitor for Godot 4 / C#: pure policy
math for computing and sanitizing connection-quality readings, plus an
autoload that turns probe traffic into per-peer quality reports over RPC.
Dependency-free — only `using Godot` / `System` / `System.Collections.Generic`
/ `System.Linq`, and every `.Instance` reference is to the module's own
singleton.

## Files

| File | Role |
|------|------|
| `ConnectionQualityMonitor.cs` | `ConnectionHealth`, `ConnectionQuality` (record struct), `ConnectionQualityPolicy` (pure statics: `Calculate`, `Sanitize`), and `ConnectionQualityMonitor : CanvasLayer` (the autoload). |
| `IProbeSource.cs` | `IProbeSource` — the seam a host attaches to supply probe traffic. New in this module; see Porting caveats. |
| `Log.cs` | Minimal `GD.PushWarning` shim, tagged `[ConnQualityKit]`. Used by the RPC guard checks the monitor's `ReportQuality` handler duplicates in-line (see below) — it ships because it's called. |

## Setup

1. Copy/clone this folder to `res://addons/ConnQualityKit/`.
2. Register the autoload **script-first** (it's a single `CanvasLayer` with
   no scene) in `project.godot`:
   ```ini
   [autoload]
   ConnectionQualityMonitor="*res://addons/ConnQualityKit/ConnectionQualityMonitor.cs"
   ```
3. Attach a probe source: `ConnectionQualityMonitor.Instance.AttachProbeSource(yourSource)`.
   Without one attached, the monitor stays inert — `LocalQuality` remains
   `ConnectionQuality.Host` and no RTT samples accumulate — rather than
   throwing.

## API

```csharp
using ConnQualityKit;

// Pure math — no Node, no engine, testable off-engine:
var measured = ConnectionQualityPolicy.Calculate(rtts, outcomes, staleSeconds);
var sanitized = ConnectionQualityPolicy.Sanitize(untrustedPing, untrustedJitter, untrustedLoss, untrustedHealthInt);

// The autoload half, once registered and given a probe source:
ConnectionQualityMonitor.Instance.AttachProbeSource(mySource);
ConnectionQuality mine = ConnectionQualityMonitor.Instance.LocalQuality;
ConnectionQuality theirs = ConnectionQualityMonitor.Instance.ForPeer(peerId);
ConnectionQualityMonitor.Instance.QualityChanged += (peerId, quality) => { /* ... */ };

// Call when a match/session ends to clear rolling state back to Host baseline:
ConnectionQualityMonitor.Instance.Reset();
```

## Porting caveats

Derives ping/jitter/loss from probe traffic supplied by an `IProbeSource`
the host attaches — it deliberately does not depend on any clock module,
per the library's flat zero-dependency rule (this applies even to modules
the library already ships, not just to host types). `ConnectionQualityPolicy`
is pure and unit-testable off the engine; most of the demo's assertions
exercise it directly.

**Adapting NetClockKit's `NetworkClock` to `IProbeSource` takes a few
lines.** `NetworkClock.ProbeSent` already matches `IProbeSource.ProbeSent`'s
signature exactly (`Action<int, long>`, `(sequence, sentUsec)`).
`NetworkClock.SampleReceived` carries a `ClockSample` struct instead of the
seam's `(int sequence, double rttMs)` primitives — that struct is
`NetClockKit`'s own type and is deliberately *not* referenced here, so the
adapter unpacks it:

```csharp
using ConnQualityKit;
using NetClockKit;

var monitor = ConnectionQualityMonitor.Instance;
var clock = NetworkClock.Instance;
monitor.AttachProbeSource(new NetworkClockProbeSource(clock));

// Elsewhere in the host project (not part of either module):
public sealed class NetworkClockProbeSource : IProbeSource
{
    public event Action<int, long>? ProbeSent;
    public event Action<int, double>? SampleReceived;

    public NetworkClockProbeSource(NetworkClock clock)
    {
        clock.ProbeSent += (sequence, sentUsec) => ProbeSent?.Invoke(sequence, sentUsec);
        clock.SampleReceived += sample => SampleReceived?.Invoke(sample.Sequence, sample.RttMs);
    }
}
```

A host without NetClockKit wires whatever it has instead (its own clock, or
a test fake) — the monitor never knows the difference.

**`Reset()` is public because the original subscribed to a host session's
match-ended event** (`SessionManager.Instance.MatchEnded += Reset`). That
subscription is cut; call `ConnectionQualityMonitor.Instance.Reset()`
yourself when a match ends.

**A second, catalog-missed coupling was found and cut the same way.** The
original `ReportQuality` RPC handler gated on `RpcSecurity.RequireServer`,
`RpcSecurity.RequireKnownSender`, and an `RpcRateLimiter` instance — all
three of which now live in this library's own `RpcGuardKit` module.
Depending on `RpcGuardKit` here would be the exact library-references-library
mistake the coupling rule forbids (the same shape as the `NetworkClock`
coupling above, just found by reading the file instead of by the catalog
grep). The small slice of guard logic this one handler actually needs —
"is this really the server," "does a sender id resolve," and a fixed-window
rate check — is duplicated inline in `ConnectionQualityMonitor.cs` instead of
referenced. `RequireKnownSender`'s original version also checked
`SessionManager.Instance.Players.ContainsKey(sender)`, a second host coupling;
that check is dropped, matching the choice `RpcGuardKit` itself already made
when it ported the same source file — a resolved sender id (`sender > 0`) is
what's left. A host wanting "is this peer actually registered" composes it
at the call site, same as `RpcGuardKit`'s own README recommends.

**The `OfflineMultiplayerPeer` trap applies here too.** Godot 4.6
auto-attaches an `OfflineMultiplayerPeer` to every `SceneTree`, so
`Multiplayer.HasMultiplayerPeer()` and `Multiplayer.IsServer()` both report
`true` even with no real peer connected. The original file's `_Process`
early-exit and `ForPeer`'s peer-1 shortcut both used `HasMultiplayerPeer()`,
which would treat a solo/no-network run as "the offline stub is a live
session" — the `_Process` guard would run RTT bookkeeping every 0.5s instead
of showing the "offline" overlay message, and `ForPeer(1)` would report a
healthy host quality for a session that does not exist. Both now use the
same `Multiplayer.MultiplayerPeer is not null and not OfflineMultiplayerPeer`
exclusion `NetClockKit` and `RpcGuardKit` use. In this file specifically, the
numeric outputs of `ForPeer` don't actually change under the fix — `Recalculate`
and the RPC-send guard are both keyed on `Multiplayer.IsServer()`, which is
equally (mis)true offline, so the two "wrong" checks were canceling each
other out for the values this demo can observe headless. The fix is applied
anyway, on the same defense-in-depth basis `RpcGuardKit` used, and is covered
by the demo calling `_Process` directly while offline and confirming no
phantom `PeerQuality` entries appear.

`ConnectionQualityMonitor` is a `CanvasLayer`. It constructs fine headless —
`BuildOverlay()` (which adds a `Label` child) only runs when
`DisplayServer.GetName() != "headless"`, so no rendering-context guard was
needed beyond what the original file already had.
