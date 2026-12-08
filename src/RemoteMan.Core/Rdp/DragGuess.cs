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
    /// smart sizing and video compression, which redraw a moved window slightly differently; a selection highlight
    /// differs by far more.</summary>
    public const int Tolerance = 16;

    /// <summary>True when the patch under the pointer later on (<paramref name="later"/>: during the drag, or after
    /// release once the remote redrew) matches the patch under it at press (<paramref name="atPress"/>, taken before
    /// the press reached the remote): something was carried along, not selected. Both are 32-bit BGRA pixels of the
    /// same size.</summary>
    public static bool GrabbedSpotFollowed(ReadOnlySpan<byte> atPress, ReadOnlySpan<byte> later) =>
        Difference(atPress, later) <= Tolerance;

    /// <summary>Average difference per color channel between two BGRA patches; <see cref="double.MaxValue"/> when
    /// they can't be compared (empty, or not the same size).</summary>
    public static double Difference(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length == 0 || a.Length != b.Length || a.Length % 4 != 0) return double.MaxValue;
        long diff = 0;
        for (var i = 0; i < a.Length; i += 4)
            for (var c = 0; c < 3; c++) // B, G, R; alpha says nothing for screen pixels
                diff += Math.Abs(a[i + c] - b[i + c]);
        return (double)diff / (a.Length / 4 * 3);
    }

    /// <summary>True when the patch has visible detail (text, an icon, an edge) rather than one flat color. A flat
    /// patch matches any flat area of the same color, such as blank console background the pointer crosses before
    /// the remote draws the selection highlight, so it is only trusted after release.</summary>
    public static bool HasDetail(ReadOnlySpan<byte> patch)
    {
        if (patch.Length < 4) return false;
        int min = 255, max = 0;
        for (var i = 0; i + 2 < patch.Length; i += 4)
        {
            var y = (patch[i] * 29 + patch[i + 1] * 150 + patch[i + 2] * 77) >> 8; // B, G, R luminance
            min = Math.Min(min, y);
            max = Math.Max(max, y);
        }
        return max - min >= 48;
    }
}
