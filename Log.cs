using Godot;

namespace ConnQualityKit;

/// <summary>
/// Minimal standalone logging shim — routes through Godot's push API so the
/// addon has no external logger dependency.
/// </summary>
internal static class Log
{
    public static void Warn(string message) => GD.PushWarning($"[ConnQualityKit] {message}");
}
