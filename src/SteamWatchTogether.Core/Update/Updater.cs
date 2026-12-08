using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SteamWatchTogether.Update;

public sealed record UpdateInfo(Version Version, string Tag, string AssetName, string DownloadUrl, long Size, string Notes);

/// <summary>
/// GitHub'daki son sürümü denetler, platforma uygun zip'i indirir ve uygulama kapandıktan sonra
/// dosyaları yerine koyup uygulamayı yeniden açan küçük bir betik başlatır (Windows: PowerShell, Mac: bash).
/// </summary>
public static class Updater
{
    public const string Repo = "Gresp35/watch-together-iptv";
    public const string MacAppName = "Watch Together.app";
    public const string WinExe = "SteamWatchTogether.exe";
    public static string ReleasesPage => $"https://github.com/{Repo}/releases/latest";

    /// <summary>Test için SWT_UPDATE_API ile sahte bir sunucuya yönlendirilebilir.</summary>
    public static string ApiUrl => Environment.GetEnvironmentVariable("SWT_UPDATE_API") is { Length: > 0 } u
        ? u : $"https://api.github.com/repos/{Repo}/releases/latest";

    public static bool ApiOverridden => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SWT_UPDATE_API"));

    public static Version CurrentVersion => Normalize(Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0));

    public static string WorkDir => Path.Combine(Path.GetTempPath(), "WatchTogether-update");
    public static string LogFile => Path.Combine(Iptv.ProfileStore.DataDir, "update.log");

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    public static Version? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var s = tag.Trim().TrimStart('v', 'V');
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0) s = s[..cut];
        return Version.TryParse(s, out var v) ? Normalize(v) : null;
    }

    /// <summary>Bu makineye uygun zip adının sonu (build.ps1'in ürettiği adlarla aynı).</summary>
    public static string? AssetSuffix(bool windows, bool mac, Architecture arch)
        => windows ? "-Windows.zip" : mac ? (arch == Architecture.Arm64 ? "-Mac-AppleSilicon.zip" : "-Mac-Intel.zip") : null;

    public static string? CurrentAssetSuffix
        => AssetSuffix(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture);

    /// <summary>GitHub "releases/latest" yanıtını çözer; daha yeni sürüm + uygun dosya yoksa null.</summary>
    public static UpdateInfo? Parse(string json, Version current, string suffix)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
        string tag = r.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        var ver = ParseTag(tag);
        if (ver == null || ver <= Normalize(current)) return null;
        if (!r.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var a in assets.EnumerateArray())
        {
            string name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            string url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || url.Length == 0) continue;
            long size = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var l) ? l : 0;
            string notes = r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            return new UpdateInfo(ver, tag, name, url, size, notes);
        }
        return null;
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(15) })
        { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"WatchTogether-Updater/{CurrentVersion}");
        return http;
    }

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        var suffix = CurrentAssetSuffix;
        if (suffix == null) return null;
        using var http = CreateHttp();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var req = new HttpRequestMessage(HttpMethod.Get, ApiUrl);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        return Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false), CurrentVersion, suffix);
    }

    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct = default)
    {
        try { if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, true); } catch { }
        Directory.CreateDirectory(WorkDir);
        string zip = Path.Combine(WorkDir, info.AssetName);
        using var http = CreateHttp();
        using var resp = await http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? info.Size;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = File.Create(zip))
        {
            var buf = new byte[128 * 1024];
            long done = 0; int n; double last = -1;
            while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
                if (total > 0)
                {
                    double f = Math.Min(1, (double)done / total);
                    if (f - last >= 0.01 || f >= 1) { last = f; progress?.Report(f); }
                }
            }
        }
        long got = new FileInfo(zip).Length;
        if (info.Size > 0 && got != info.Size) throw new IOException($"İndirme eksik kaldı ({got} / {info.Size} bayt).");
        return zip;
    }

    // ═══════════════ Kurulum ═══════════════

    /// <summary>Güncellenecek yer: Windows'ta exe'nin klasörü, Mac'te .app paketi.</summary>
    public static string InstallTarget(string? baseDir = null)
    {
        string dir = Path.TrimEndingDirectorySeparator(baseDir ?? AppContext.BaseDirectory);
        if (OperatingSystem.IsMacOS())
        {
            // .../Watch Together.app/Contents/MacOS
            var contents = Path.GetDirectoryName(dir);
            var app = contents != null ? Path.GetDirectoryName(contents) : null;
            if (app != null && app.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return app;
        }
        return dir;
    }

    /// <summary>Kendi kendine güncellenemiyorsa nedeni (kullanıcıya gösterilir); null = kurulabilir.</summary>
    public static string? CannotInstallReason(string? baseDir = null)
    {
        string target = InstallTarget(baseDir);
        string norm = target.Replace('\\', '/');
        if (norm.Contains("/bin/Debug/", StringComparison.OrdinalIgnoreCase) || norm.Contains("/bin/Release/", StringComparison.OrdinalIgnoreCase))
            return "Geliştirici derlemesi; otomatik güncelleme kapalı.";
        if (OperatingSystem.IsMacOS())
        {
            if (norm.Contains("/AppTranslocation/", StringComparison.Ordinal))
                return "Uygulama geçici bir konumdan çalışıyor. Watch Together'ı Uygulamalar (Applications) klasörüne taşıyıp oradan aç, sonra tekrar dene.";
            if (!target.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                return "Uygulama paketi bulunamadı.";
        }
        else if (!OperatingSystem.IsWindows()) return "Bu sistemde otomatik güncelleme yok.";
        string probeDir = OperatingSystem.IsMacOS() ? Path.GetDirectoryName(target)! : target;
        try
        {
            string probe = Path.Combine(probeDir, $".wt-yazma-testi-{Environment.ProcessId}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }
        catch { return $"Uygulamanın klasörüne yazılamıyor ({probeDir}). Uygulamayı yazılabilir bir klasöre taşı ya da yeni sürümü elle indir."; }
        return null;
    }

    /// <summary>
    /// Zip'i açar ve kurulum betiğini başlatır. Betik bu süreç (pid) kapanınca dosyaları yerine koyar
    /// ve uygulamayı yeniden açar. Çağıran taraf ardından uygulamayı kapatmalıdır.
    /// </summary>
    public static void StartInstall(string zipPath, string? baseDir = null, int? pid = null)
    {
        string target = InstallTarget(baseDir);
        int waitPid = pid ?? Environment.ProcessId;
        string work = Path.GetDirectoryName(Path.GetFullPath(zipPath))!;
        string stage = Path.Combine(work, "yeni");
        if (Directory.Exists(stage)) Directory.Delete(stage, true);
        Directory.CreateDirectory(stage);
        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);

        if (OperatingSystem.IsMacOS())
        {
            // ditto, zip içindeki Unix izinlerini (çalıştırılabilir bitleri) korur.
            Run("/usr/bin/ditto", "-x", "-k", zipPath, stage);
            string newApp = Path.Combine(stage, MacAppName);
            if (!Directory.Exists(newApp))
                newApp = Directory.GetDirectories(stage, "*.app").FirstOrDefault() ?? throw new IOException("Zip içinde .app bulunamadı.");
            string script = Path.Combine(work, "guncelle.sh");
            File.WriteAllText(script, MacScript(waitPid, newApp, target, LogFile), new UTF8Encoding(false));
            Process.Start(new ProcessStartInfo("/bin/bash") { ArgumentList = { script }, UseShellExecute = false });
        }
        else
        {
            ZipFile.ExtractToDirectory(zipPath, stage);
            string newApp = FindWindowsAppDir(stage) ?? throw new IOException("Zip içinde " + WinExe + " bulunamadı.");
            // Baslat.bat / OKU_BENI.txt gibi üst klasör dosyaları: yalnızca kullanıcı zip düzenini koruduysa güncellenir.
            string? extrasDst = Path.GetDirectoryName(target) is { } parent && File.Exists(Path.Combine(parent, "Baslat.bat")) ? parent : null;
            string script = Path.Combine(work, "guncelle.ps1");
            File.WriteAllText(script, WindowsScript(waitPid, newApp, target, extrasDst, LogFile), new UTF8Encoding(true));
            Process.Start(new ProcessStartInfo("powershell.exe")
            {
                ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script },
                UseShellExecute = false, CreateNoWindow = true,
            });
        }
    }

    internal static string? FindWindowsAppDir(string stage)
    {
        var exe = Directory.GetFiles(stage, WinExe, SearchOption.AllDirectories).OrderBy(p => p.Length).FirstOrDefault();
        return exe == null ? null : Path.GetDirectoryName(exe);
    }

    private static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new IOException($"{Path.GetFileName(file)} başarısız ({p.ExitCode}): {err.Trim()}");
    }

    private static string Ps(string s) => "'" + s.Replace("'", "''") + "'";
    private static string Sh(string s) => "'" + s.Replace("'", "'\\''") + "'";

    internal static string WindowsScript(int pid, string newApp, string appDir, string? extrasDst, string log)
    {
        string exe = Path.Combine(appDir, WinExe);
        string extrasSrc = Path.GetDirectoryName(newApp)!;
        return $$"""
            $log = {{Ps(log)}}
            function L($m) { try { Add-Content -LiteralPath $log -Value ("[{0}] {1}" -f (Get-Date -Format s), $m) -Encoding UTF8 } catch {} }
            L 'Güncelleme: uygulamanın kapanması bekleniyor'
            try { Wait-Process -Id {{pid}} -Timeout 90 -ErrorAction Stop } catch {}
            Start-Sleep -Milliseconds 700
            $src = {{Ps(newApp)}}
            $dst = {{Ps(appDir)}}
            # robocopy kilitli dosyaları kendisi yeniden dener; 8 ve üstü hata demektir
            & robocopy.exe $src $dst /E /R:30 /W:1 /NP /NFL /NDL /NJH /NJS | Out-Null
            $code = $LASTEXITCODE
            if ($code -ge 8) { L "Kopyalama başarısız (robocopy $code)" } else { L 'Dosyalar güncellendi' }
            $extras = {{(extrasDst == null ? "$null" : Ps(extrasDst))}}
            if ($extras) {
                Get-ChildItem -LiteralPath {{Ps(extrasSrc)}} -File | ForEach-Object {
                    try { Copy-Item -LiteralPath $_.FullName -Destination $extras -Force -ErrorAction Stop } catch { L $_.Exception.Message }
                }
            }
            Start-Process -FilePath {{Ps(exe)}} -WorkingDirectory $dst
            L 'Uygulama yeniden başlatıldı'
            """;
    }

    internal static string MacScript(int pid, string newApp, string app, string log)
    {
        return $$"""
            #!/bin/bash
            LOG={{Sh(log)}}
            exec >>"$LOG" 2>&1
            echo "[$(date '+%Y-%m-%dT%H:%M:%S')] Güncelleme: uygulamanın kapanması bekleniyor"
            for i in $(seq 1 180); do kill -0 {{pid}} 2>/dev/null || break; sleep 0.5; done
            sleep 1
            APP={{Sh(app)}}
            NEW={{Sh(newApp)}}
            BAK="$APP.eski"
            rm -rf "$BAK"
            if mv "$APP" "$BAK"; then
              if /usr/bin/ditto "$NEW" "$APP"; then
                rm -rf "$BAK"
                echo "Dosyalar güncellendi"
              else
                echo "Kopyalama başarısız, eski sürüm geri yükleniyor"
                rm -rf "$APP"
                mv "$BAK" "$APP"
              fi
            else
              echo "Eski uygulama taşınamadı"
            fi
            /usr/bin/xattr -cr "$APP" 2>/dev/null
            /usr/bin/open "$APP"
            echo "Uygulama yeniden başlatıldı"
            """.Replace("\r\n", "\n");
    }
}
