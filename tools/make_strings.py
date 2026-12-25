#!/usr/bin/env python3
"""Переводы интерфейса для Windows-версии из каталога Mac-версии (Localizable.xcstrings).

Ключ — русская строка, как в коде Windows-версии. Подстановки Mac (%lld, %@, %.1f, %1$@) переводятся
в формат .NET ({0}, {0:0.0}). Формы множественного числа — форма «other». Свои строки Windows-версии,
которых нет на Mac, — в src/Donskikh.App/Localization/windows.json (тот же вид: ключ → язык → перевод).
Запуск: python3 tools/make_strings.py ../SONORA/Resources/Localizable.xcstrings
"""
import json, re, sys, pathlib

LANGS = ["en", "zh-Hans", "es", "fr", "de", "pt", "ja", "ko", "tr"]
SPEC = re.compile(r"%(?:(\d+)\$)?(\.\d+)?(lld|ld|d|@|f|u|llu)")

def convert(text):
    counter = [0]
    def repl(m):
        index = int(m.group(1)) - 1 if m.group(1) else counter[0]
        counter[0] += 1
        prec = m.group(2)
        if m.group(3) == "f" and prec:
            return "{%d:0.%s}" % (index, "0" * int(prec[1:]))
        return "{%d}" % index
    text = text.replace("{", "{{").replace("}", "}}")
    return SPEC.sub(repl, text).replace("%%", "%")

def value_of(loc):
    if "stringUnit" in loc:
        return loc["stringUnit"].get("value")
    var = loc.get("variations", {}).get("plural", {})
    other = var.get("other") or var.get("many") or next(iter(var.values()), None)
    return other and other.get("stringUnit", {}).get("value")

catalog = json.load(open(sys.argv[1], encoding="utf-8"))["strings"]
out = {lang: {} for lang in LANGS}
for key, entry in catalog.items():
    if entry.get("shouldTranslate") is False:
        continue
    k = convert(key)
    for lang in LANGS:
        loc = entry.get("localizations", {}).get(lang)
        if not loc:
            continue
        v = value_of(loc)
        if v:
            out[lang][k] = convert(v)
        one = loc.get("variations", {}).get("plural", {}).get("one", {}).get("stringUnit", {}).get("value")
        if one:
            out[lang][k + "\u0001one"] = convert(one)
target = pathlib.Path(__file__).resolve().parent.parent / "src/Donskikh.App/Localization/mac.json"
target.write_text(json.dumps(out, ensure_ascii=False, indent=1, sort_keys=True), encoding="utf-8")
print(f"{target.name}: {len(out['en'])} строк × {len(LANGS)} языков")
