"""Uygulama simgesini üretir: Assets/icon.png, Assets/icon.ico (Windows), packaging/macos/AppIcon.icns (macOS)."""
import os, sys
from PIL import Image, ImageDraw, ImageFilter

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
S = 1024
img = Image.new('RGBA', (S, S), (0, 0, 0, 0))
# macOS tarzı yuvarlatılmış kare, koyu zemin + kırmızı degrade
bg = Image.new('RGBA', (S, S))
g = ImageDraw.Draw(bg)
for y in range(S):
    t = y / S
    r = int(229 * (1 - t) + 120 * t); gg = int(9 * (1 - t) + 4 * t); b = int(20 * (1 - t) + 10 * t)
    g.line([(0, y), (S, y)], fill=(r, gg, b, 255))
mask = Image.new('L', (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([60, 60, S - 60, S - 60], radius=220, fill=255)
img.paste(bg, (0, 0), mask)
d = ImageDraw.Draw(img)
# İki üst üste "oynat" üçgeni: birlikte izleme
def tri(cx, cy, h, fill):
    w = h * 0.9
    d.polygon([(cx - w / 2, cy - h / 2), (cx - w / 2, cy + h / 2), (cx + w / 2, cy)], fill=fill)
shadow = Image.new('RGBA', (S, S), (0, 0, 0, 0))
sd = ImageDraw.Draw(shadow)
sd.polygon([(330, 300), (330, 760), (740, 530)], fill=(0, 0, 0, 120))
img = Image.alpha_composite(img, shadow.filter(ImageFilter.GaussianBlur(24)))
d = ImageDraw.Draw(img)
tri(470, 520, 440, (255, 255, 255, 110))
tri(560, 520, 440, (255, 255, 255, 255))

assets = os.path.join(root, 'src', 'SteamWatchTogether', 'Assets')
os.makedirs(assets, exist_ok=True)
img.resize((256, 256), Image.LANCZOS).save(os.path.join(assets, 'icon.png'))
img.save(os.path.join(assets, 'icon.ico'), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
mac = os.path.join(root, 'packaging', 'macos')
os.makedirs(mac, exist_ok=True)
img.save(os.path.join(mac, 'AppIcon.icns'))
print('simgeler hazır')
