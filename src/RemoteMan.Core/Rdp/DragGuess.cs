namespace RemoteMan.Core.Rdp;

/// <summary>
/// Tells a text selection apart from moving something on a remote desktop, from what was on screen under the
/// pointer. When a window (or a scrollbar thumb or window edge) is dragged, the spot that was grabbed travels with
/// the pointer: where the button is released, the screen looks like it did where it was pressed. A text selection
/// stays put and gets highlighted, so the release point looks different.
/// </summary>
public static class DragGuess
{
    /// <summary>Average difference per color channel (0-255) still counted as "the same picture". Leaves room for
    /// smart sizing, which resamples a moved window slightly differently; a selection highlight differs by far more.</summary>
    public const int Tolerance = 10;

    /// <summary>True when the patch under the pointer at release (<paramref name="atRelease"/>, taken after the
    /// remote redrew) matches the patch under it at press (<paramref name="atPress"/>, taken before the press reached
    /// the remote): something was carried along, not selected. Both are 32-bit BGRA pixels of the same size.</summary>
    public static bool GrabbedSpotFollowed(ReadOnlySpan<byte> atPress, ReadOnlySpan<byte> atRelease)
    {
        if (atPress.Length == 0 || atPress.Length != atRelease.Length || atPress.Length % 4 != 0) return false;
        long diff = 0;
        for (var i = 0; i < atPress.Length; i += 4)
            for (var c = 0; c < 3; c++) // B, G, R; alpha says nothing for screen pixels
                diff += Math.Abs(atPress[i + c] - atRelease[i + c]);
        var channels = atPress.Length / 4 * 3;
        return diff <= (long)channels * Tolerance;
    }
}
