#!/usr/bin/env python3
"""Иконка Windows (app.ico) из иконки Mac-версии: размеры 16…256, каждый — PNG внутри ICO (Windows Vista+).
Уменьшение — системной sips. Запуск: python3 tools/make_icon.py"""
import os, struct, subprocess, tempfile, pathlib
root = pathlib.Path(__file__).resolve().parent.parent
src = root.parent / "SONORA/Resources/Assets.xcassets/AppIcon.appiconset/icon_512x512@2x.png"
out = root / "src/Donskikh.App/Assets/app.ico"
sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
images = []
with tempfile.TemporaryDirectory() as tmp:
    for s in sizes:
        p = os.path.join(tmp, f"{s}.png")
        subprocess.run(["sips", "-z", str(s), str(s), str(src), "--out", p], check=True, capture_output=True)
        images.append((s, open(p, "rb").read()))
    subprocess.run(["sips", "-z", "512", "512", str(src), "--out", str(root / "src/Donskikh.App/Assets/icon-512.png")], check=True, capture_output=True)
header = struct.pack("<HHH", 0, 1, len(images))
offset = 6 + 16 * len(images)
entries, data = b"", b""
for s, png in images:
    entries += struct.pack("<BBBBHHII", s % 256, s % 256, 0, 0, 1, 32, len(png), offset + len(data))
    data += png
out.write_bytes(header + entries + data)
print(out, out.stat().st_size, "байт")
