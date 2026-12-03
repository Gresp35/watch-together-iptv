"""
macOS .app paketini doğrudan zip olarak üretir (Windows'ta çalışır).
- Unix izinleri (çalıştırılabilir bitler) zip içinde korunur.
- Uygulama başlatıcısı (apphost) ad-hoc imzalanır (Apple Silicon şartı).

Kullanım: python make_app.py <publish klasörü> <çıktı.zip> <sürüm> <OKU_BENI dosyası>
"""
import os
import shutil
import sys
import tempfile
import time
import zipfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from adhoc_sign import sign  # noqa: E402

APP = 'Watch Together.app'
EXE = 'SteamWatchTogether'
BUNDLE_ID = 'com.watchtogether.iptv'

PLIST = """<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>Watch Together</string>
  <key>CFBundleDisplayName</key><string>Watch Together</string>
  <key>CFBundleIdentifier</key><string>{bid}</string>
  <key>CFBundleExecutable</key><string>{exe}</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleShortVersionString</key><string>{ver}</string>
  <key>CFBundleVersion</key><string>{ver}</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.entertainment</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSPrincipalClass</key><string>NSApplication</string>
  <key>NSMicrophoneUsageDescription</key><string>Sesli sohbet için mikrofon kullanılır.</string>
  <key>NSCameraUsageDescription</key><string>Görüntülü sohbet için kamera kullanılır.</string>
  <key>NSAppTransportSecurity</key><dict><key>NSAllowsArbitraryLoads</key><true/></dict>
</dict>
</plist>
"""


def add(z, arcname, data=None, src=None, mode=0o644):
    info = zipfile.ZipInfo(arcname, date_time=time.localtime()[:6])
    info.create_system = 3  # Unix: izinler external_attr'dan okunur
    info.external_attr = (0o100000 | mode) << 16
    info.compress_type = zipfile.ZIP_DEFLATED
    if src is not None:
        with open(src, 'rb') as f:
            data = f.read()
    z.writestr(info, data)


def add_dir(z, arcname):
    info = zipfile.ZipInfo(arcname.rstrip('/') + '/', date_time=time.localtime()[:6])
    info.create_system = 3
    info.external_attr = (0o040755 << 16) | 0x10
    z.writestr(info, b'')


def main(publish, out_zip, version, readme):
    here = os.path.dirname(os.path.abspath(__file__))
    tmp = tempfile.mkdtemp()
    try:
        exe_signed = os.path.join(tmp, EXE)
        shutil.copyfile(os.path.join(publish, EXE), exe_signed)
        sign(exe_signed, BUNDLE_ID)
        if os.path.exists(out_zip):
            os.remove(out_zip)
        with zipfile.ZipFile(out_zip, 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as z:
            base = APP + '/Contents'
            for d in (APP, base, base + '/MacOS', base + '/Resources'):
                add_dir(z, d)
            add(z, base + '/Info.plist', PLIST.format(bid=BUNDLE_ID, exe=EXE, ver=version).encode())
            add(z, base + '/PkgInfo', b'APPL????')
            add(z, base + '/Resources/AppIcon.icns', src=os.path.join(here, 'AppIcon.icns'))
            n = 0
            for root, dirs, files in os.walk(publish):
                rel_root = os.path.relpath(root, publish).replace(os.sep, '/')
                for dname in sorted(dirs):
                    add_dir(z, f'{base}/MacOS/' + (dname if rel_root == '.' else f'{rel_root}/{dname}'))
                for f in sorted(files):
                    rel = f if rel_root == '.' else f'{rel_root}/{f}'
                    if f.endswith('.pdb'):
                        continue
                    if rel == EXE:
                        add(z, f'{base}/MacOS/{EXE}', src=exe_signed, mode=0o755)
                    else:
                        mode = 0o755 if f.endswith('.dylib') or f.endswith('.so') else 0o644
                        add(z, f'{base}/MacOS/{rel}', src=os.path.join(root, f), mode=mode)
                    n += 1
            add(z, os.path.basename(readme), src=readme)
        print(f'{out_zip}: {n} dosya, {os.path.getsize(out_zip) / 1e6:.1f} MB')
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == '__main__':
    main(*sys.argv[1:5])
