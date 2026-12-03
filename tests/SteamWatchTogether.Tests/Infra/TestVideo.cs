using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;

namespace SteamWatchTogether.Tests.Infra;

/// <summary>Testler için MJPEG AVI video üretir (her karede saniye sayacı yazılı). Harici araç gerektirmez.</summary>
public static class TestVideo
{
    private static readonly object Gate = new();

    public static string Get(int seconds, int fps = 10, int width = 320, int height = 180)
    {
        var dir = Path.Combine(Path.GetTempPath(), "swt-tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"clip_{seconds}s_{fps}fps_{width}x{height}.avi");
        lock (Gate)
        {
            if (!File.Exists(path)) Write(path, seconds, fps, width, height);
        }
        return path;
    }

    private static byte[] EncodeFrame(int index, int fps, int w, int h, ImageCodecInfo codec, EncoderParameters ep)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            int hue = (index * 3) % 360;
            g.Clear(FromHue(hue));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            double t = index / (double)fps;
            using var f = new Font("Segoe UI", 28, FontStyle.Bold);
            g.DrawString($"{t:0.0}s", f, Brushes.White, 12, 40);
            using var f2 = new Font("Segoe UI", 11);
            g.DrawString("Steam Watch Together test", f2, Brushes.White, 12, 10);
            g.FillRectangle(Brushes.White, (float)(index % (fps * 10)) / (fps * 10) * (w - 20), h - 20, 20, 12);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, codec, ep);
        return ms.ToArray();
    }

    private static Color FromHue(int hue)
    {
        double h = hue / 60.0; int i = (int)h; double f = h - i;
        int v = 150, p = 40, q = (int)(150 - 110 * f), t = (int)(40 + 110 * f);
        return i switch { 0 => Color.FromArgb(v, t, p), 1 => Color.FromArgb(q, v, p), 2 => Color.FromArgb(p, v, t), 3 => Color.FromArgb(p, q, v), 4 => Color.FromArgb(t, p, v), _ => Color.FromArgb(v, p, q) };
    }

    private static void Write(string path, int seconds, int fps, int w, int h)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        var ep = new EncoderParameters(1) { Param = { [0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 45L) } };
        int frames = seconds * fps;
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create))
        using (var bw = new BinaryWriter(fs, Encoding.ASCII))
        {
            void Fcc(string s) => bw.Write(Encoding.ASCII.GetBytes(s));
            Fcc("RIFF"); long riffSizePos = fs.Position; bw.Write(0); Fcc("AVI ");

            // hdrl
            Fcc("LIST"); long hdrlSizePos = fs.Position; bw.Write(0); Fcc("hdrl");
            Fcc("avih"); bw.Write(56);
            bw.Write(1_000_000 / fps); bw.Write(0); bw.Write(0); bw.Write(0x10 /*HASINDEX*/);
            long totalFramesPos = fs.Position; bw.Write(frames); bw.Write(0); bw.Write(1); bw.Write(64 * 1024);
            bw.Write(w); bw.Write(h); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
            Fcc("LIST"); long strlSizePos = fs.Position; bw.Write(0); Fcc("strl");
            Fcc("strh"); bw.Write(56);
            Fcc("vids"); Fcc("MJPG"); bw.Write(0); bw.Write((short)0); bw.Write((short)0); bw.Write(0);
            bw.Write(1); bw.Write(fps); bw.Write(0); bw.Write(frames); bw.Write(64 * 1024); bw.Write(-1); bw.Write(0);
            bw.Write((short)0); bw.Write((short)0); bw.Write((short)w); bw.Write((short)h);
            Fcc("strf"); bw.Write(40);
            bw.Write(40); bw.Write(w); bw.Write(h); bw.Write((short)1); bw.Write((short)24); Fcc("MJPG");
            bw.Write(w * h * 3); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
            Patch(fs, bw, strlSizePos);
            Patch(fs, bw, hdrlSizePos);

            // movi
            Fcc("LIST"); long moviSizePos = fs.Position; bw.Write(0); long moviStart = fs.Position; Fcc("movi");
            var index = new List<(int off, int size)>(frames);
            for (int i = 0; i < frames; i++)
            {
                var data = EncodeFrame(i, fps, w, h, codec, ep);
                index.Add(((int)(fs.Position - moviStart), data.Length));
                Fcc("00dc"); bw.Write(data.Length); bw.Write(data);
                if ((data.Length & 1) == 1) bw.Write((byte)0);
            }
            Patch(fs, bw, moviSizePos);

            Fcc("idx1"); bw.Write(index.Count * 16);
            foreach (var (off, size) in index) { Fcc("00dc"); bw.Write(0x10); bw.Write(off); bw.Write(size); }
            Patch(fs, bw, riffSizePos);
        }
        File.Move(tmp, path, true);
    }

    private static void Patch(FileStream fs, BinaryWriter bw, long sizePos)
    {
        long end = fs.Position;
        fs.Position = sizePos;
        bw.Write((int)(end - sizePos - 4));
        fs.Position = end;
    }
}
