using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SteamWatchTogether.Playback;

namespace SteamWatchTogether.UI;

/// <summary>
/// VLC karelerini (VideoFrameSink) bir WriteableBitmap'e kopyalayıp gösterir. Platformdan bağımsızdır ve
/// üzerine kontroller bindirilebilir. Aynı bitmap birden fazla Image tarafından (ör. mini oynatıcı) paylaşılabilir.
/// </summary>
internal sealed class VideoSurface
{
    private readonly VideoFrameSink _sink;
    private WriteableBitmap? _bmp;
    private int _pending;
    private readonly List<Image> _views = new();
    public long FramesShown { get; private set; }
    public bool HasFrame => _bmp != null;

    public VideoSurface(VideoFrameSink sink)
    {
        _sink = sink;
        _sink.FrameReady += OnFrame;
    }

    public Image CreateView(Stretch stretch = Stretch.Uniform)
    {
        var img = new Image { Stretch = stretch, Source = _bmp };
        RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.MediumQuality);
        _views.Add(img);
        return img;
    }

    public void Clear()
    {
        _bmp = null;
        foreach (var v in _views) v.Source = null;
    }

    private void OnFrame()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1) return; // önceki kare henüz çizilmedi: birleştir
        Dispatcher.UIThread.Post(Present, DispatcherPriority.Render);
    }

    private void Present()
    {
        Interlocked.Exchange(ref _pending, 0);
        int w = _sink.Width, h = _sink.Height;
        if (w <= 0 || h <= 0) return;
        bool recreated = false;
        if (_bmp == null || _bmp.PixelSize.Width != w || _bmp.PixelSize.Height != h)
        {
            _bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            recreated = true;
        }
        using (var fb = _bmp.Lock())
        {
            if (!_sink.CopyTo(fb.Address, fb.RowBytes, w, h)) return;
        }
        FramesShown++;
        foreach (var v in _views)
        {
            if (recreated || !ReferenceEquals(v.Source, _bmp)) v.Source = _bmp;
            v.InvalidateVisual();
        }
    }
}
