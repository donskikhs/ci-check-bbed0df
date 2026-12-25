#!/usr/bin/env python3
"""Строки интерфейса Windows-версии, которых нет ни в каталоге Mac (mac.json), ни в windows.json.
Печатает JSON-список ключей. Запуск: python3 tools/missing_strings.py"""
import re, glob, json, pathlib
root = pathlib.Path(__file__).resolve().parent.parent
app = root / "src/Donskikh.App"
mac = json.load(open(app / "Localization/mac.json", encoding="utf-8"))["en"]
win = json.load(open(app / "Localization/windows.json", encoding="utf-8"))
keys = set()
def unescape(s): return s.encode().decode('unicode_escape').encode('latin1').decode('utf-8') if '\\' in s else s
for f in list(app.glob("*.cs")) + list((root / "src").glob("Donskikh.Core/**/*.cs")) + list((root / "src").glob("Donskikh.Audio/**/*.cs")):
    t = f.read_text(encoding="utf-8")
    for m in re.finditer(r'(?:\bL|Localizer)\.[TF]\("((?:[^"\\]|\\.)*)"', t): keys.add(unescape(m.group(1)))
    for m in re.finditer(r'Plural\([^;]*?"([^"]+)", "([^"]+)", "([^"]+)"\)', t):
        keys.add("{0} " + m.group(1)); keys.add("{0} " + m.group(3))
for f in app.glob("*.axaml"):
    for m in re.finditer(r"\{local:T '([^']*)'\}", f.read_text(encoding="utf-8")): keys.add(m.group(1))
# Строки ядра, которые окно показывает через L.T(...): названия режимов, форматов, периодов, клавиш, схем.
for rel in ["src/Donskikh.Core/Mixing/Automix.cs", "src/Donskikh.Core/Hotkeys.cs", "src/Donskikh.Core/Statistics.cs",
            "src/Donskikh.App/Theme.cs", "src/Donskikh.Audio/Conversion/AudioConverter.cs", "src/Donskikh.Audio/Equalizer.cs",
            "src/Donskikh.App/HelpWindow.cs", "src/Donskikh.Core/DJ/UserMidiMapping.cs", "src/Donskikh.Core/Library/TrackSearch.cs"]:
    for line in (root / rel).read_text(encoding="utf-8").splitlines():
        if line.strip().startswith("//") or "Exception(" in line: continue
        for m in re.finditer(r'"([^"\\\n]*[А-Яа-яЁё][^"\\\n]*)"', line): keys.add(m.group(1))
missing = sorted(k for k in keys if re.search('[А-Яа-яЁё]', k) and k not in mac and k not in win)
print(json.dumps(missing, ensure_ascii=False, indent=0))
import sys; print(f"всего строк {len(keys)}, нет перевода {len(missing)}", file=sys.stderr)
