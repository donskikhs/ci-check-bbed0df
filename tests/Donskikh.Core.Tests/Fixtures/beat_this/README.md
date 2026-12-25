Эталон для BeatThisTrackerTests (14.12.2026):
- `sig.f32` — 12 с моно 22 050 Гц (float32): щелчки 124 BPM (каждый 4-й громче), скользящий тон и шум (numpy, seed 7);
- `spec_ref.f32` — `beat_this.preprocessing.LogMelSpect` авторов (601×128, torchaudio);
- `beat_mac.f32` / `down_mac.f32` — логиты, нарезка как в Mac (`BeatThisTracker.predict`: каждый кусок дополняется нулями
  до 1500 кадров — модель Core ML принимает только 1500). Модель Core ML Mac-версии (`SONORA/Resources/ML/BeatThisSmall.mlmodelc`)
  на той же спектрограмме даёт те же логиты с расхождением ≤ 8,3e-5.
У авторов (`Spect2Frames`) последний кусок короче и нулями не дополняется — на коротком треке логиты отличаются до ~11;
повторяем Mac, чтобы сетки на двух платформах совпадали.
