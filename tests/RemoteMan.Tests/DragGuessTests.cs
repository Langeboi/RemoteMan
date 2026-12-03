using RemoteMan.Core.Rdp;
using Xunit;

namespace RemoteMan.Tests;

public class DragGuessTests
{
    private static byte[] Fill(byte b, byte g, byte r, int pixels = 256)
    {
        var p = new byte[pixels * 4];
        for (var i = 0; i < p.Length; i += 4) { p[i] = b; p[i + 1] = g; p[i + 2] = r; p[i + 3] = 255; }
        return p;
    }

    [Fact]
    public void MovedTitleBarLooksTheSameUnderThePointer()
    {
        var titleBar = Fill(32, 32, 32);
        Assert.True(DragGuess.GrabbedSpotFollowed(titleBar, Fill(34, 31, 33)));
    }

    [Fact]
    public void SelectionHighlightIsNotAMove()
    {
        // Black console background at the press, highlighted cells at the release.
        Assert.False(DragGuess.GrabbedSpotFollowed(Fill(12, 12, 12), Fill(200, 200, 200)));
        // A softer, see-through highlight (Windows Terminal) still counts as different.
        Assert.False(DragGuess.GrabbedSpotFollowed(Fill(12, 12, 12), Fill(70, 50, 30)));
    }

    [Fact]
    public void TextUnderThePointerThatChangedIsNotAMove()
    {
        var text = Fill(12, 12, 12);
        for (var i = 0; i < text.Length; i += 32) { text[i] = text[i + 1] = text[i + 2] = 220; }
        Assert.False(DragGuess.GrabbedSpotFollowed(text, Fill(12, 12, 12)));
        Assert.True(DragGuess.GrabbedSpotFollowed(text, (byte[])text.Clone()));
    }

    [Fact]
    public void MissingOrMismatchedPatchesAreNotAMove()
    {
        Assert.False(DragGuess.GrabbedSpotFollowed([], []));
        Assert.False(DragGuess.GrabbedSpotFollowed(Fill(0, 0, 0, 256), Fill(0, 0, 0, 64)));
    }

    [Fact]
    public void CompressionNoiseStillCountsAsTheSameSpot()
    {
        Assert.True(DragGuess.GrabbedSpotFollowed(Fill(40, 40, 40), Fill(52, 30, 48)));
    }

    [Fact]
    public void FlatPatchesHaveNoDetailButTextDoes()
    {
        Assert.False(DragGuess.HasDetail(Fill(12, 12, 12)));
        Assert.False(DragGuess.HasDetail([]));
        var text = Fill(12, 12, 12);
        text[40] = text[41] = text[42] = 220;
        Assert.True(DragGuess.HasDetail(text));
    }
}
