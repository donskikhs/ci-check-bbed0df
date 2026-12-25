# Beat This! → ONNX (Windows 0.19)

Модель долей и первых долей такта: Beat This! (Foscarin, Schlüter, Widmer, ISMIR 2024; CPJKU, JKU Linz;
https://github.com/CPJKU/beat_this). Код и веса — MIT (`Licenses/LICENSE-BeatThis.txt`). Та же малая модель `small0`,
что в Mac-версии (`SONORA/scripts/beat_this`, Core ML), — здесь в ONNX для ONNX Runtime.

Перевод (один раз, временное окружение; в репозиторий попадает только `models/BeatThisSmall.onnx`):

    uv venv --python 3.11 venv
    uv pip install --python venv/bin/python torch numpy beat-this onnx onnxruntime onnxscript
    venv/bin/python scripts/beat_this/export_onnx.py      # веса small0 скачиваются сами (cloud.cp.jku.at)

14.12.2026: torch 2.15.0, onnx 1.23.2, opset 17; ONNX против PyTorch — не больше 5,3e-6 на трёх случайных входах.
`models/BeatThisSmall.onnx` — 9 012 328 байт, SHA-256 `2de00047f98aaee9fcde2ee2d3b107a7c4daef885d70d3b1f6d566672ecc4fef`.
Вход `spect` [1, 1500, 128] (лог-мел, 50 кадров/с), выходы `beat`, `downbeat` [1, 1500] — логиты.
