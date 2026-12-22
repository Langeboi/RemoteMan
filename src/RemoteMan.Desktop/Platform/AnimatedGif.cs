using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SkiaSharp;

namespace RemoteMan.Desktop.Platform;

/// <summary>
/// An animated GIF decoded into frames (Skia's codec, the one Avalonia draws with). Chat pictures and the GIPHY
/// picker show these through <see cref="GifImage"/>; a still GIF stays a plain bitmap.
/// </summary>
public sealed class AnimatedGif
{
    private AnimatedGif(IReadOnlyList<(Bitmap Frame, int Ms)> frames) => Frames = frames;

    public IReadOnlyList<(Bitmap Frame, int Ms)> Frames { get; }
    public Bitmap First => Frames[0].Frame;

    public static bool IsGif(byte[] data) => data.Length > 6 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8';

    /// <summary>The frames, or null when it isn't an animation (or can't be read): show it as a still picture then.</summary>
    public static AnimatedGif? TryDecode(byte[] data, int maxFrames = 400)
    {
        try
        {
            using var codec = SKCodec.Create(new SKMemoryStream(data));
            if (codec is null || codec.FrameCount < 2) return null;
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var infos = codec.FrameInfo;
            var count = Math.Min(infos.Length, maxFrames);
            var skFrames = new SKBitmap?[count];
            var frames = new List<(Bitmap, int)>(count);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var bmp = new SKBitmap(info);
                    var required = infos[i].RequiredFrame;
                    if (required >= 0 && required < i && skFrames[required] is { } prior) prior.CopyTo(bmp);
                    else bmp.Erase(SKColors.Transparent);
                    codec.GetPixels(info, bmp.GetPixels(), new SKCodecOptions(i, required));
                    skFrames[i] = bmp;
                    var frame = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, bmp.GetPixels(), new PixelSize(info.Width, info.Height),
                        new Vector(96, 96), bmp.RowBytes);
                    frames.Add((frame, infos[i].Duration <= 10 ? 100 : infos[i].Duration));
                }
            }
            finally
            {
                foreach (var b in skFrames) b?.Dispose();
            }
            return frames.Count > 1 ? new AnimatedGif(frames) : null;
        }
        catch (Exception) { return null; }
    }
}

/// <summary>An image that plays an <see cref="AnimatedGif"/> while it's on screen, or shows a plain bitmap.</summary>
public sealed class GifImage : Image
{
    public static readonly StyledProperty<object?> PictureProperty = AvaloniaProperty.Register<GifImage, object?>(nameof(Picture));

    private DispatcherTimer? _timer;
    private int _frame;

    public object? Picture
    {
        get => GetValue(PictureProperty);
        set => SetValue(PictureProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PictureProperty) Restart();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Restart();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer?.Stop();
    }

    private void Restart()
    {
        _timer?.Stop();
        _frame = 0;
        switch (Picture)
        {
            case AnimatedGif gif:
                Source = gif.First;
                if (VisualRoot is null) return;
                _timer ??= new DispatcherTimer(DispatcherPriority.Render);
                _timer.Tick -= OnTick;
                _timer.Tick += OnTick;
                _timer.Interval = TimeSpan.FromMilliseconds(gif.Frames[0].Ms);
                _timer.Start();
                break;
            case Bitmap b:
                Source = b;
                break;
            default:
                Source = null;
                break;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (Picture is not AnimatedGif gif || !IsEffectivelyVisible) return;
        _frame = (_frame + 1) % gif.Frames.Count;
        Source = gif.Frames[_frame].Frame;
        _timer!.Interval = TimeSpan.FromMilliseconds(gif.Frames[_frame].Ms);
    }
}
