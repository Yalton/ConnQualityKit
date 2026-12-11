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

## Install

```bash
git submodule add git@repo.billbert.co:artifactory/ConnQualityKit.git addons/ConnQualityKit
```

Submodule only: do not copy or edit the kit's files. If you already committed the
folder inline, `git rm -r --cached addons/ConnQualityKit` first; `git submodule add`
refuses a path that is already in the index.

## Wiring

Register the autoload in `project.godot`:

```ini
[autoload]
ConnectionQualityMonitor="*res://addons/ConnQualityKit/ConnectionQualityMonitor.cs"
```

Then attach a probe source (your network clock's ping events) and listen for
quality changes:

```csharp
using System;
using Godot;
using ConnQualityKit;

public partial class Main : Node, IProbeSource
{
    public event Action<int, long>? ProbeSent;          // raise when you send a probe (sequence, sentUsec)
    public event Action<int, double>? SampleReceived;   // raise when its reply arrives (sequence, rttMs)

    public override void _Ready()
    {
        var monitor = ConnectionQualityMonitor.Instance;   // the autoload printed "[ConnQualityKit] live"
        monitor.AttachProbeSource(this);
        monitor.OnQualityChanged += (peerId, q) => GD.Print($"peer {peerId}: {q.ShortText}");
    }
}
```

Running the game prints `[ConnQualityKit] live` once, from the autoload's
`_Ready`.

## Setup

1. Install the submodule (see Install).
2. Register the autoload **script-first** (it's a single `CanvasLayer` with
   no scene) in `project.godot`:
   ```ini
   [autoload]
   ConnectionQualityMonitor="*res://addons/ConnQualityKit/ConnectionQualityMonitor.cs"
   ```
3. Attach a probe source: `ConnectionQualityMonitor.Instance.AttachProbeSource(yourSource)`.
   Calling it is never required to avoid a crash — nothing throws without
   one — but "stays inert" only holds offline/unnetworked or while this
   instance is the server. A **live-networked client** with no source
   attached (or one whose source hasn't delivered a sample yet) reports
   `Health = Timeout`, an honest "no quality data yet" reading, not `Host`.
   See Porting caveats for why, and for how the outbound RPC that would
   otherwise relay that reading to the server every 0.5s is suppressed.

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

// Call when a match/session ends to clear rolling state back to Host baseline:
ConnectionQualityMonitor.Instance.Reset();
```

### The quality signal

`QualityChanged` is a Godot `[Signal]`, so GDScript and the editor's connect
panel can reach it. Because a signal cannot marshal a C# `record struct`,
`ConnectionQuality` is carried flattened:

```
QualityChanged(long peerId, double pingMs, double jitterMs,
               double packetLossPercent, int health)
```

`health` is the `ConnectionHealth` enum's integer value — cast back with
`(ConnectionHealth)health`.

A typed C# event survives alongside it for consumers that want the struct,
under an `On` prefix (the unprefixed name now belongs to the signal's
generated event):

```csharp
ConnectionQualityMonitor.Instance.OnQualityChanged += (peerId, quality) => { /* ... */ };
```

Both are emitted from one place in the source, so they cannot drift apart.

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

**A live-networked client with no probe source attached is not inert — it
reports `Timeout`, honestly.** `LocalQuality` only defaults to (and stays)
`ConnectionQuality.Host` while offline/unnetworked or while this instance is
the server (`Recalculate()`'s `Multiplayer.IsServer()` branch). For anyone
else, `staleSeconds` is seeded from `_lastResponseUsec`, which only a
`SampleReceived` event ever sets; with no source attached — or one attached
but not yet delivering samples, e.g. wired before the connection finishes
handshaking — `staleSeconds` stays `double.MaxValue` forever, and
`ConnectionQualityPolicy.Calculate` classifies that as `Health = Timeout`.
That is arguably the *correct* reading (a client with no data genuinely has
no quality signal), but left alone it would also get relayed to the server
via the outbound `ReportQuality` RPC every 0.5s — a false-Timeout spam for
what is really just "not wired up yet," which is an entirely ordinary
integration order (attach the autoload before the probe source is ready).
The local reading itself is left honest; only the *outbound relay* is
suppressed, via a `_hasSample` flag set the first time `SampleReceived`
fires and checked alongside the existing `!Multiplayer.IsServer()` guard in
`_Process`. A probe source that goes on to break after delivering at least
one sample is **not** covered by this suppression — it will correctly go on
reporting (and relaying) `Timeout` once `staleSeconds` climbs past the
threshold, which is the desired failure mode (silently and permanently
freezing at a stale reading, the alternative considered and rejected, would
hide a broken source instead of surfacing it).

**`Reset()` is public because the original subscribed to a host session's
match-ended event** (`SessionManager.Instance.MatchEnded += Reset`). That
subscription is cut; call `ConnectionQualityMonitor.Instance.Reset()`
yourself when a match ends.

**The inlined rate limiter has no eviction path, and `Reset()` deliberately
does not clear it.** `_rateWindows` (the `(peerId, action) ->
(windowStart, count)` table `AllowReport` reads and writes) is a duplicated
slice of `RpcGuardKit.RpcRateLimiter` — see the provenance comment on
`ReportQuality` — but the duplicate omits `RpcRateLimiter.Forget(peerId)`.
This module owns no disconnect hook to call it from, so an entry is created
for every peer that ever reports quality and is never removed: entries
accumulate one per peer for the process lifetime. On a long-running dedicated
server this is a slow, unbounded memory leak proportional to total distinct
peers seen, not concurrent peers. `Reset()` clears six other fields back to a
fresh host-quality baseline but was left to skip `_rateWindows` on purpose:
`Reset()` fires on match end while peers typically stay connected across
matches on a persistent server, so clearing rate-limit windows there would
hand every still-connected peer a fresh spam budget at every match boundary —
weakening the exact protection this table exists for — without addressing
the actual leak, which is tied to peer connection lifetime, not match
lifetime. A host that cares about the leak should evict on its own disconnect
signal instead (e.g. by forking `AllowReport`/`_rateWindows` or layering an
equivalent check upstream) — this module doesn't provide that hook.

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
anyway, on the same defense-in-depth basis `RpcGuardKit` used.

**This fix has no dedicated covering assertion.** The demo calls `_Process`
directly while offline and checks `PeerQuality.Count == 0`
("`offline _Process leaves the peer table empty`" in `DemoHarness.cs`), but
that is general regression coverage, not proof the `HasRealPeer()` guard is
what's doing the work — verified by temporarily reverting `_Process` back to
`Multiplayer.HasMultiplayerPeer()` and re-running the smoke suite: the
assertion still passed, because `Recalculate()`'s own `IsServer()`
early-return keeps the peer table empty regardless of which check gates
`_Process`. A single-instance headless demo has no way to force
`HasRealPeer()` and `Multiplayer.IsServer()` to disagree (no second peer to
connect), so this particular guard — like `RpcGuardKit`'s `HasLineOfSight`
and parts of `RequireServer`/`RequireKnownSender` before it — is verified by
inspection and documented rather than exercised end-to-end by the bundled
demo.

`ConnectionQualityMonitor` is a `CanvasLayer`. It constructs fine headless —
`BuildOverlay()` (which adds a `Label` child) only runs when
`DisplayServer.GetName() != "headless"`, so no rendering-context guard was
needed beyond what the original file already had.

**The debug overlay lost two lines of clock-sync display, a user-visible
change.** The original `UpdateOverlay()` appended `"Clock synced/syncing
offset … ms"` and `"Server tick …"` lines sourced from
`NetworkClock.Instance.IsSynchronized` / `.ServerTimeUsec` / `.AuthoritativeTick`
— that read is exactly the coupling this module cuts, so those two lines are
gone rather than adapted. The overlay here only ever shows
`NETWORK [Health]` / `Ping … ms` / `Jitter … ms` / `Loss …%`. A host that
wants the clock lines back can append them itself after subscribing to
`QualityChanged`, or by extending `UpdateOverlay`'s output in a subclass/fork
using its own `NetworkClock` (or equivalent) reference — this module has no
way to do it without reintroducing the coupling.
