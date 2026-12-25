#!/usr/bin/env python3
"""Битые и странные файлы для проверки в облаке (как BrokenFilesTests): пустые, обрезанные, мусор с музыкальным
расширением, WAV под видом MP3, огромный тег ID3, плюс нормальный трек — чтобы видно было, что он играет.
Запуск: python3 tools/broken_files.py <папка>"""
import os, random, sys, shutil
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
fx = os.path.join(root, "tests", "Donskikh.Core.Tests", "Fixtures")
out = sys.argv[1]
os.makedirs(out, exist_ok=True)
rnd = random.Random(7)
junk = lambda n: bytes(rnd.getrandbits(8) for _ in range(n))
mp3 = open(os.path.join(fx, "tone.mp3"), "rb").read()
flac = open(os.path.join(fx, "tone.flac"), "rb").read()
wav = open(os.path.join(fx, "tone.wav"), "rb").read()
size = 3_000_000
tag = b"ID3\x03\x00\x00" + bytes([(size >> 21) & 0x7F, (size >> 14) & 0x7F, (size >> 7) & 0x7F, size & 0x7F]) + bytes(size)
files = {
    "01 пустой.flac": b"",
    "02 мусор.mp3": junk(50_000),
    "03 обрезанный.mp3": mp3[:len(mp3) // 3],
    "04 обрезанный.flac": flac[:len(flac) // 2],
    "05 только заголовок.wav": wav[:44],
    "06 на самом деле wav.mp3": wav,
    "07 мусор.m4a": junk(4096),
    "08 мусор.ogg": b"OggS" + junk(3000),
    "09 огромный тег.mp3": tag + mp3,
}
for name, data in files.items():
    open(os.path.join(out, name), "wb").write(data)
shutil.copy(os.path.join(fx, "tone.flac"), os.path.join(out, "10 нормальный.flac"))
print(f"битых и странных файлов: {len(files)}, нормальный: 1 — {out}")
