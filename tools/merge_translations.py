"""Сливает tools/translations/part*.json (ключ → [en, zh-Hans, es, fr, de, pt, ja, ko, tr]) в Localization/windows.json."""
import json, glob, os
LANGS = ["en", "zh-Hans", "es", "fr", "de", "pt", "ja", "ko", "tr"]
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
out = os.path.join(root, "src/Donskikh.App/Localization/windows.json")
data = json.load(open(out, encoding="utf-8"))
for part in sorted(glob.glob(os.path.join(root, "tools/translations/part*.json"))):
    for key, values in json.load(open(part, encoding="utf-8")).items():
        assert len(values) == len(LANGS), key
        for lang, text in zip(LANGS, values):
            assert text.count("{") == key.count("{") or lang in ("zh-Hans", "ja", "ko") and sorted(__import__("re").findall(r"\{\d[^}]*\}", text)) == sorted(__import__("re").findall(r"\{\d[^}]*\}", key)), (key, lang, text)
        data[key] = dict(zip(LANGS, values))
json.dump(data, open(out, "w", encoding="utf-8"), ensure_ascii=False, indent=1, sort_keys=True)
print(len(data), "строк")
