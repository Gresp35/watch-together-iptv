# Watch Together — IPTV

Steam üzerinden (Spacewar · AppID 480) **aynı anda IPTV izleme**: canlı TV, film, dizi.
Biri durdurursa herkes durur, biri sararsa herkes sarar, yeni film ya da sonraki bölüm herkeste aynı anda açılır.
Yazılı, sesli ve **görüntülü (kamera)** sohbet; **YouTube bağlantıları** da birlikte izlenir. **Windows ve macOS** aynı odada birlikte çalışır.

## İndir

[**Son sürüm → Releases**](../../releases/latest)

| Bilgisayar | Dosya |
|---|---|
| Windows 10/11 (64-bit) | `WatchTogether-…-Windows.zip` |
| Mac — Apple çipli (M1/M2/M3/M4) | `WatchTogether-…-Mac-AppleSilicon.zip` |
| Mac — Intel işlemcili | `WatchTogether-…-Mac-Intel.zip` |

Mac'in hangisi olduğunu öğrenmek için:  → *Bu Mac Hakkında* → "Çip: Apple …" ise Apple Silicon, "İşlemci: Intel …" ise Intel.

Kurulum adımları zip içindeki `OKU_BENI` dosyasında. Mac'te ilk açılışta bir kerelik Terminal komutu gerekir
(uygulama App Store'dan gelmediği için).

## Nasıl kullanılır

1. Steam'i aç ve giriş yap, uygulamayı başlat.
2. Sağ üstten **IPTV profilini** ekle (Xtream Codes ya da M3U).
3. **Birlikte İzle → Oda Kur**: ekranda 6 haneli **oda kodu** çıkar (ör. `K7M 2QX`).
4. Karşı taraf **Birlikte İzle → ODA KODU** kutusuna kodu yazar → **Odaya Katıl**.
5. Bir kanal/film/bölüm aç — herkeste aynı anda oynar.

Herkes yayını kendi internetinden, aynı IPTV hesabıyla açar; hesabın bağlantı limitini kontrol edin.

## Özellikler

- Netflix tarzı arayüz: ana sayfa vitrini, afiş ızgaraları, kategoriler, dizi sezon/bölüm sayfası, arama
- Senkron: oynat / duraklat / sar / durdur / yeni yayın / sonraki-önceki bölüm, otomatik sonraki bölüm,
  geç katılanın doğru saniyeden başlaması, kayma düzeltme, oda sahibi ayrılınca yönetimin devri
- Oda kodu her zaman görünür (oda paneli, üst çubuk, oynatıcı)
- YouTube: bağlantıyı yapıştır → herkeste aynı anda, senkron (her taraf akışı kendisi çözer, 1080p'ye kadar)
- Sesli sohbet (Opus, Steam P2P üzerinden), kamera (sohbet panelinde görüntü karoları), mikrofon / hoparlör / kamera seçimi
- Yazılı sohbet, Steam arkadaş daveti
- Steam yoksa yedek: LAN / IP ile bağlantı

## Geliştirme

.NET 8 · Avalonia 11 · LibVLCSharp · Facepunch.Steamworks · Silk.NET OpenAL · Concentus (Opus) · FlashCap · YoutubeExplode

```powershell
dotnet test tests/SteamWatchTogether.Tests
powershell -ExecutionPolicy Bypass -File build.ps1
```

`build.ps1` Windows ve iki macOS paketini `dist/` altına üretir. macOS uygulama başlatıcısı Windows'ta derlendiğinde
imzasız kaldığı için `packaging/macos/adhoc_sign.py` ona ad-hoc imza ekler (Apple Silicon şartı).

Uçtan uca testler gerçek uygulamayı `--automation-port` ile başlatıp sürer; Steam testi Steam açıksa çalışır.
