using System;

namespace ConnQualityKit;

#nullable enable
/// <summary>
/// Supplies probe traffic for the monitor to derive ping/jitter/loss from.
/// Deliberately an interface rather than a reference to a clock module: the
/// spec's coupling rule is flat and zero-dependency, so the host wires whatever
/// it already has (NetClockKit's NetworkClock, its own clock, or a test fake).
/// Without a source attached, ConnectionQualityMonitor stays inert rather than
/// throwing — LocalQuality stays ConnectionQuality.Host and no samples accrue.
/// </summary>
public interface IProbeSource
{
    /// <summary>Raised when a probe is sent. (sequence, sentUsec)</summary>
    event Action<int, long>? ProbeSent;

    /// <summary>Raised when a reply arrives. (sequence, rttMs)</summary>
    event Action<int, double>? SampleReceived;
}
#nullable restore
