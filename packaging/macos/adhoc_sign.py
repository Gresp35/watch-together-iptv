"""
Mach-O (64-bit, tek mimari) çalıştırılabilir dosyaya ad-hoc kod imzası ekler — `codesign -s -` eşdeğeri.

Neden: .NET SDK, macOS uygulama başlatıcısını (apphost) Windows'ta derlerken içindeki imzayı siliyor; Apple Silicon
imzasız arm64 kodu çalıştırmayı reddediyor ("Killed: 9"). Ad-hoc imza (sertifikasız) yeterli.

Kullanım: python adhoc_sign.py <mach-o dosyası> <kimlik, ör. com.example.app>
"""
import hashlib
import struct
import sys

LC_SEGMENT_64 = 0x19
LC_CODE_SIGNATURE = 0x1D
CSMAGIC_EMBEDDED_SIGNATURE = 0xFADE0CC0
CSMAGIC_CODEDIRECTORY = 0xFADE0C02
CSMAGIC_REQUIREMENTS = 0xFADE0C01
CSMAGIC_BLOBWRAPPER = 0xFADE0B01
CS_ADHOC = 0x2
CS_EXECSEG_MAIN_BINARY = 0x1
PAGE = 4096


def align(v, a):
    return (v + a - 1) // a * a


def sign(path, ident):
    d = bytearray(open(path, 'rb').read())
    magic, cpu, sub, ftype, ncmds, sizeofcmds, flags, _ = struct.unpack_from('<IiiIIIII', d, 0)
    if magic != 0xFEEDFACF:
        raise SystemExit('Yalnızca 64-bit tek mimarili Mach-O desteklenir')

    # Yük komutlarını tara
    p = 32
    linkedit = None
    text_filesize = 0
    first_section = None
    for _ in range(ncmds):
        cmd, cs = struct.unpack_from('<II', d, p)
        if cmd == LC_CODE_SIGNATURE:
            raise SystemExit('Dosya zaten imzalı (önce imzayı kaldırın)')
        if cmd == LC_SEGMENT_64:
            seg = d[p + 8:p + 24].rstrip(b'\0').decode()
            nsects = struct.unpack_from('<I', d, p + 64)[0]
            if seg == '__LINKEDIT':
                linkedit = p
            if seg == '__TEXT':
                text_filesize = struct.unpack_from('<Q', d, p + 48)[0]
            for k in range(nsects):
                off = struct.unpack_from('<I', d, p + 72 + k * 80 + 48)[0]
                if off and (first_section is None or off < first_section):
                    first_section = off
        p += cs
    if linkedit is None:
        raise SystemExit('__LINKEDIT bulunamadı')
    end_cmds = p
    if first_section is not None and end_cmds + 16 > first_section:
        raise SystemExit('Başlıkta LC_CODE_SIGNATURE için yer yok')

    # İmza dosya sonuna (16 bayt hizalı) eklenecek
    data_off = align(len(d), 16)
    d += b'\0' * (data_off - len(d))

    n_pages = (data_off + PAGE - 1) // PAGE
    ident_b = ident.encode() + b'\0'
    n_special = 2  # -1: Info.plist (boş), -2: gereksinimler
    hash_size = 32
    cd_header = 88  # sürüm 0x20400 başlığı
    hash_off = cd_header + len(ident_b) + n_special * hash_size
    cd_len = hash_off + n_pages * hash_size
    requirements = struct.pack('>III', CSMAGIC_REQUIREMENTS, 12, 0)
    cms = struct.pack('>II', CSMAGIC_BLOBWRAPPER, 8)
    n_blobs = 3
    sb_header = 12 + n_blobs * 8
    sig_len = sb_header + cd_len + len(requirements) + len(cms)
    sig_alloc = align(sig_len, 16)

    # Başlığı güncelle: LC_CODE_SIGNATURE ekle, __LINKEDIT'i imzayı kapsayacak şekilde büyüt
    struct.pack_into('<IIII', d, end_cmds, LC_CODE_SIGNATURE, 16, data_off, sig_alloc)
    struct.pack_into('<II', d, 16, ncmds + 1, sizeofcmds + 16)
    le_fileoff = struct.unpack_from('<Q', d, linkedit + 40)[0]
    le_filesize = data_off + sig_alloc - le_fileoff
    struct.pack_into('<Q', d, linkedit + 48, le_filesize)                 # filesize
    struct.pack_into('<Q', d, linkedit + 32, align(le_filesize, 0x4000))  # vmsize

    # Sayfa özetleri (başlık değişikliğinden SONRA)
    code = bytes(d[:data_off])
    page_hashes = b''.join(hashlib.sha256(code[i * PAGE:min((i + 1) * PAGE, data_off)]).digest() for i in range(n_pages))
    special = hashlib.sha256(requirements).digest() + b'\0' * 32  # sırayla -2, -1

    cd = struct.pack('>IIIIIIIIIBBBBIIIIQQQQ',
                     CSMAGIC_CODEDIRECTORY, cd_len, 0x20400, CS_ADHOC, hash_off, cd_header,
                     n_special, n_pages, data_off, hash_size, 2, 0, 12, 0, 0, 0, 0, 0,
                     0, text_filesize, CS_EXECSEG_MAIN_BINARY)
    assert len(cd) == cd_header
    cd += ident_b + special + page_hashes
    assert len(cd) == cd_len

    blobs = [(0, cd), (2, requirements), (0x10000, cms)]
    out = struct.pack('>III', CSMAGIC_EMBEDDED_SIGNATURE, sig_len, n_blobs)
    off = sb_header
    index = b''
    for t, b in blobs:
        index += struct.pack('>II', t, off)
        off += len(b)
    out += index + b''.join(b for _, b in blobs)
    out += b'\0' * (sig_alloc - len(out))
    d += out
    open(path, 'wb').write(d)
    print(f'imzalandı: {path} ({n_pages} sayfa, kimlik {ident})')


if __name__ == '__main__':
    sign(sys.argv[1], sys.argv[2])
