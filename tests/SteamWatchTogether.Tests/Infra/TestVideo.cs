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

    /// <summary>
    /// İki ses parçalı (440 Hz / 880 Hz PCM) MJPEG AVI. <see cref="GetMultiTrackMkv"/> bunu altyazıyla MKV'ye çevirir.
    /// </summary>
    public static string GetDualAudioAvi(int seconds, int fps = 10, int width = 320, int height = 180)
    {
        var dir = Path.Combine(Path.GetTempPath(), "swt-tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"dual_{seconds}s_{fps}fps_{width}x{height}.avi");
        lock (Gate)
        {
            if (!File.Exists(path)) Write(path, seconds, fps, width, height, audioTracks: 2);
        }
        return path;
    }

    public const int AudioRate = 8000;

    /// <summary>
    /// İki ses parçası + iki gömülü altyazı (Türkçe/English) içeren MKV. LibVLC'nin kendi muxer'ı ile üretilir.
    /// </summary>
    public static string GetMultiTrackMkv(int seconds = 40)
    {
        var avi = GetDualAudioAvi(seconds);
        var dir = Path.GetDirectoryName(avi)!;
        var path = Path.Combine(dir, $"multi_{seconds}s.mkv");
        lock (Gate)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 10_000) return path;
            string Srt(string lang)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < seconds / 2; i++)
                {
                    var a = TimeSpan.FromSeconds(i * 2); var b = a + TimeSpan.FromMilliseconds(1800);
                    sb.Append($"{i + 1}\n{a:hh\\:mm\\:ss},000 --> {b:hh\\:mm\\:ss},800\n{lang} altyazı {i + 1}\n\n");
                }
                return sb.ToString();
            }
            var tr = Path.Combine(dir, "multi_tr.srt"); File.WriteAllText(tr, Srt("Türkçe"), new UTF8Encoding(false));
            var en = Path.Combine(dir, "multi_en.srt"); File.WriteAllText(en, Srt("English"), new UTF8Encoding(false));
            var tmp = Path.Combine(dir, $"multi_{seconds}s.tmp.mkv");
            if (File.Exists(tmp)) File.Delete(tmp);
            SteamWatchTogether.Playback.VlcPlayerController.EnsureCore();
            using var lib = new LibVLCSharp.Shared.LibVLC(false, "--vout=dummy", "--aout=dummy", "--no-video-title-show", "--sout-keep");
            using var m = new LibVLCSharp.Shared.Media(lib, new Uri(avi));
            m.AddOption(":sout=#std{access=file,mux=mkv,dst='" + tmp.Replace("\\", "/") + "'}");
            m.AddOption(":sout-all");
            m.AddOption(":no-sout-display");
            m.AddOption(":input-slave=");
            m.AddOption(":sub-file=" + tr);
            using var mp = new LibVLCSharp.Shared.MediaPlayer(m);
            var done = new ManualResetEventSlim();
            mp.EndReached += (_, _) => done.Set();
            mp.EncounteredError += (_, _) => done.Set();
            mp.Play();
            if (!done.Wait(TimeSpan.FromSeconds(seconds * 2 + 30))) throw new TimeoutException("MKV üretilemedi");
            ThreadPool.QueueUserWorkItem(_ => mp.Stop());
            Thread.Sleep(500);
            File.Move(tmp, path, true);
        }
        return path;
    }

    private static void Write(string path, int seconds, int fps, int w, int h, int audioTracks = 0)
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
            long totalFramesPos = fs.Position; bw.Write(frames); bw.Write(0); bw.Write(1 + audioTracks); bw.Write(64 * 1024);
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
            int spf = AudioRate / fps; // kare başına ses örneği
            for (int a = 0; a < audioTracks; a++)
            {
                Fcc("LIST"); long aPos = fs.Position; bw.Write(0); Fcc("strl");
                Fcc("strh"); bw.Write(56);
                Fcc("auds"); bw.Write(0); bw.Write(0); bw.Write((short)0); bw.Write((short)0); bw.Write(0);
                bw.Write(1); bw.Write(AudioRate); bw.Write(0); bw.Write(frames * spf); bw.Write(spf * 2); bw.Write(-1); bw.Write(2);
                bw.Write((short)0); bw.Write((short)0); bw.Write((short)0); bw.Write((short)0);
                Fcc("strf"); bw.Write(18);
                bw.Write((short)1); bw.Write((short)1); bw.Write(AudioRate); bw.Write(AudioRate * 2); bw.Write((short)2); bw.Write((short)16); bw.Write((short)0);
                var name = Encoding.ASCII.GetBytes((a == 0 ? "Turkce" : "English") + "\0");
                Fcc("strn"); bw.Write(name.Length); bw.Write(name); if ((name.Length & 1) == 1) bw.Write((byte)0);
                Patch(fs, bw, aPos);
            }
            Patch(fs, bw, hdrlSizePos);

            // movi
            Fcc("LIST"); long moviSizePos = fs.Position; bw.Write(0); long moviStart = fs.Position; Fcc("movi");
            var index = new List<(string id, int off, int size)>(frames * (1 + audioTracks));
            var pcm = new byte[spf * 2];
            for (int i = 0; i < frames; i++)
            {
                var data = EncodeFrame(i, fps, w, h, codec, ep);
                index.Add(("00dc", (int)(fs.Position - moviStart), data.Length));
                Fcc("00dc"); bw.Write(data.Length); bw.Write(data);
                if ((data.Length & 1) == 1) bw.Write((byte)0);
                for (int a = 0; a < audioTracks; a++)
                {
                    double freq = 440 * (a + 1);
                    for (int s = 0; s < spf; s++)
                    {
                        short v = (short)(Math.Sin(2 * Math.PI * freq * (i * spf + s) / AudioRate) * 6000);
                        pcm[s * 2] = (byte)v; pcm[s * 2 + 1] = (byte)(v >> 8);
                    }
                    var id = $"{a + 1:00}wb";
                    index.Add((id, (int)(fs.Position - moviStart), pcm.Length));
                    Fcc(id); bw.Write(pcm.Length); bw.Write(pcm);
                }
            }
            Patch(fs, bw, moviSizePos);

            Fcc("idx1"); bw.Write(index.Count * 16);
            foreach (var (id, off, size) in index) { Fcc(id); bw.Write(id == "00dc" ? 0x10 : 0); bw.Write(off); bw.Write(size); }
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
