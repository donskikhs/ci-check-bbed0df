#!/usr/bin/env python3
"""Проверка звука по-настоящему (облако на Windows): плеер играет тестовую музыку, звук с устройства пишется
(--record), этот сценарий проверяет запись. Без numpy — только стандартная библиотека.

  python tools/sound_check.py make <папка>                  — тестовая музыка: gapless/ (3 куска одного синуса),
                                                             automix/ (2 трека 440 и 330 Гц по 8 с)
  python tools/sound_check.py beats <папка>                 — beats/: два трека с бочкой 124 и 128 BPM по 64 с
  python tools/sound_check.py dance <папка>                 — dance/: два «танцевальных» трека со строением (вступление,
                                                             «дроп» с басом на 16-м такте, концовка) 126 и 124 BPM
  python tools/sound_check.py beatcheck <запись.wav> [--name имя] [--after с]
     Бит-сведение: удары бочки не двоятся (нет «эха» несведённых долей), не пропадают; темп до и после перехода.
  python tools/sound_check.py check <запись.wav> <ожидаемая длительность, с> <допуск, с> [--name имя] [--sine Гц] [--lossy]
     --sine: склейка проверяется и по фазе синуса (до отсчёта); --lossy: скачки формы волны на стыках (MP3) не ошибка.
     Проверяет: звук есть; нет провалов (пауз) внутри; нет щелчков (скачков формы волны); длительность звучания.
"""
import math, struct, sys, os, array, wave

RATE = 44100

def write_wav(path, samples, rate=RATE):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with wave.open(path, "wb") as w:
        w.setnchannels(2); w.setsampwidth(2); w.setframerate(rate)
        data = array.array("h")
        for v in samples:
            s = int(round(max(-1.0, min(1.0, v)) * 32767))
            data.append(s); data.append(s)
        w.writeframes(data.tobytes())

def make(folder):
    # Один синус 440 Гц, разрезанный на 3 части не на нуле: склейка без паузы и щелчка — непрерывный синус.
    total = int(RATE * 7.5)
    sine = [0.5 * math.sin(2 * math.pi * 440 * n / RATE + 0.7) for n in range(total)]
    cuts = [0, int(RATE * 2.5) + 17, int(RATE * 5.0) + 33, total]
    for i in range(3):
        write_wav(os.path.join(folder, "gapless", f"0{i + 1}_part.wav"), sine[cuts[i]:cuts[i + 1]])
    # Для автосведения: два трека разной высоты (кроссфейд — их наложение).
    for i, f in enumerate((440, 330)):
        n = int(RATE * 8)
        fade = int(RATE * 0.005)  # 5 мс у краёв файла — сам файл без щелчка
        s = [0.5 * math.sin(2 * math.pi * f * k / RATE) * min(1.0, k / fade, (n - 1 - k) / fade) for k in range(n)]
        write_wav(os.path.join(folder, "automix", f"0{i + 1}_mix.wav"), s)
    print("тестовая музыка:", folder)

def beat_track(bpm, seconds=64, first=0.5, rate=RATE):
    """Бочка на каждую долю (короткая, с падением высоты) и хай-хэт между долями — анализ находит темп и сетку."""
    import random
    rnd = random.Random(bpm)
    n = int(rate * seconds)
    out = [0.0] * n
    period = 60.0 / bpm
    t = first
    while t < seconds - 0.2:
        start = int(t * rate)
        phase = 0.0
        for k in range(int(0.06 * rate)):
            if start + k >= n: break
            tt = k / rate
            freq = 50 + 70 * math.exp(-tt / 0.01)
            phase += 2 * math.pi * freq / rate
            out[start + k] += 0.9 * math.sin(phase) * math.exp(-tt / 0.008)
        hat = int((t + period / 2) * rate)
        for k in range(int(0.015 * rate)):
            if hat + k >= n: break
            out[hat + k] += 0.12 * (rnd.random() * 2 - 1) * math.exp(-k / rate / 0.003)
        t += period
    return out

def make_beats(folder):
    for i, bpm in enumerate((124, 128)):
        write_wav(os.path.join(folder, "beats", f"0{i + 1}_beat{bpm}.wav"), beat_track(bpm))
    print("треки с бочкой:", folder)

def dance_track(bpm, first=0.25, bars=56, seed=1, rate=RATE):
    """Как danceTrack в тестах Mac 1.1.5: 8 тактов тихого вступления, 8 — бочка без баса, «дроп» с басом на 16-м такте,
    32 громких такта, 8 тактов концовки без баса; малый на 2 и 4, аккорд меняется на сильной доле."""
    import random
    rnd = random.Random(seed)
    period = 60.0 / bpm; bar = 4 * period
    total = int((first + bars * bar + 1) * rate)
    s = [0.0] * total
    chords = [[220, 261.63, 329.63], [174.61, 220, 261.63], [196, 246.94, 293.66], [164.81, 207.65, 246.94]]
    for b in range(bars):
        start = first + b * bar
        intro, no_bass, outro = b < 8, b < 16 or b >= 48, b >= 48
        gain = 0.015 if intro else 0.025 if outro else 0.04
        w = [2 * math.pi * f / rate for f in chords[b % 4]]
        wb = 2 * math.pi * 55 / rate
        for i in range(int(start * rate), min(int((start + bar) * rate), total)):
            v = (math.sin(w[0] * i) + math.sin(w[1] * i) + math.sin(w[2] * i)) * gain
            if not no_bass: v += 0.7 * math.sin(wb * i)
            s[i] += v
        for beat in range(4):
            at = start + beat * period
            if not intro:
                k0 = int(at * rate)
                for k in range(int(0.12 * rate)):
                    if k0 + k >= total: break
                    t = k / rate
                    s[k0 + k] += math.sin(2 * math.pi * (55 + 90 * math.exp(-t * 40)) * t) * math.exp(-t * 25) * (0.5 if outro else 0.8)
                if beat in (1, 3):
                    for k in range(int(0.08 * rate)):
                        if k0 + k >= total: break
                        s[k0 + k] += (rnd.random() * 2 - 1) * math.exp(-k / rate * 35) * 0.35
            hat = int((at + period / 2) * rate)
            for k in range(int(0.03 * rate)):
                if hat + k >= total: break
                s[hat + k] += (rnd.random() * 2 - 1) * math.exp(-k / rate * 120) * 0.15
    peak = max(abs(v) for v in s) or 1
    return [v * 0.9 / peak for v in s]

def make_dance(folder):
    for i, bpm in enumerate((126, 124)):
        write_wav(os.path.join(folder, "dance", f"0{i + 1}_dance{bpm}.wav"), dance_track(bpm, seed=i + 1))
    print("танцевальные треки:", folder)

def make_long(folder):
    """Долгий прогон: 8 танцевальных треков 122–130 BPM (~1,8 мин каждый), по кругу с автосведением."""
    for i, bpm in enumerate((122, 124, 126, 128, 130, 125, 127, 123)):
        write_wav(os.path.join(folder, "long", f"{i + 1:02d}_dance{bpm}.wav"), dance_track(bpm, seed=i + 11))
        print("готов", i + 1, flush=True)
    print("треки для долгого прогона:", folder)

def longcheck(path, name, min_seconds):
    """Часовая запись — потоком (в память не помещается): провалы (тишина ≥ 30 мс внутри звучания) и длительность."""
    with open(path, "rb") as f:
        head = f.read(4096)
        assert head[:4] == b"RIFF" and head[8:12] == b"WAVE", "не WAV"
        pos, fmt, data_at, data_size = 12, None, None, None
        while pos + 8 <= len(head):
            cid, size = head[pos:pos + 4], struct.unpack("<I", head[pos + 4:pos + 8])[0]
            if cid == b"fmt ": fmt = head[pos + 8:pos + 8 + size]
            if cid == b"data": data_at, data_size = pos + 8, size; break
            pos += 8 + size + (size & 1)
        tag, channels, rate = struct.unpack("<HHI", fmt[:8]); bits = struct.unpack("<H", fmt[14:16])[0]
        if tag == 0xFFFE: tag = struct.unpack("<H", fmt[24:26])[0]
        assert tag == 3 and bits == 32, f"ожидался float32, а tag={tag} bits={bits}"
        f.seek(data_at)
        frame = 4 * channels
        block = rate // 100  # 10 мс
        envs = []
        while True:
            chunk = f.read(block * frame * 1000)
            if not chunk: break
            a = array.array("f"); a.frombytes(chunk[:len(chunk) // 4 * 4])
            left = a[0::channels]
            for i in range(0, len(left), block):
                envs.append(max((abs(v) for v in left[i:i + block]), default=0.0))
    active = [i for i, e in enumerate(envs) if e > 0.01]
    if not active:
        print(f"[{name}] ЗВУКА НЕТ"); return False
    first, last = active[0], active[-1]
    gaps, run = [], 0
    for i in range(first, last + 1):
        if envs[i] < 0.001: run += 1
        else:
            if run >= 3: gaps.append((i - run, run))
            run = 0
    seconds = (last - first + 1) / 100
    print(f"[{name}] звучание {seconds / 60:.1f} мин; провалов (тишина ≥ 30 мс): {len(gaps)}")
    for at, n in gaps[:20]: print(f"[{name}]   на {at / 6000:.2f} мин — {n * 10} мс")
    ok = not gaps and seconds >= min_seconds
    if seconds < min_seconds: print(f"[{name}] ОШИБКА: звучание короче {min_seconds / 60:.0f} мин")
    print(f"[{name}] {'в порядке' if ok else 'ОШИБКА'}")
    return ok

def onsets(x, rate):
    """Начала ударов: блок 1 мс громче 30 % самого громкого и вдвое громче трёх предыдущих блоков."""
    block = max(1, rate // 1000)
    env = [max((abs(v) for v in x[i:i + block]), default=0) for i in range(0, len(x), block)]
    top = max(env) if env else 0
    result, last = [], -1000
    for i in range(3, len(env)):
        if env[i] > 0.3 * top and env[i] > 2 * max(env[i - 3:i]) and i - last > 3:
            result.append(i * block / rate)
            last = i
    return result

def beatcheck(path, name, after=0.0):
    x, rate = read_wav(path)
    hits = [h for h in onsets(x, rate) if h >= after]  # до after — запуск и перемотка к концу трека
    if len(hits) < 20:
        print(f"[{name}] ударов найдено {len(hits)} — звука нет или он не похож на бочку")
        return False
    gaps = [b - a for a, b in zip(hits, hits[1:])]
    doubled = [(hits[i], g) for i, g in enumerate(gaps) if g < 0.3]
    missing = [(hits[i], g) for i, g in enumerate(gaps) if g > 0.7]
    third = len(gaps) // 3
    early = sorted(gaps[:third])[third // 2]
    late = sorted(gaps[-third:])[third // 2]
    print(f"[{name}] ударов {len(hits)} с {hits[0]:.2f} по {hits[-1]:.2f} с; темп в начале {60 / early:.1f} BPM, в конце {60 / late:.1f} BPM")
    ok = True
    if doubled:
        ok = False
        print(f"[{name}] ОШИБКА: удары двоятся {len(doubled)} раз, первый на {doubled[0][0]:.3f} с (расхождение {doubled[0][1] * 1000:.0f} мс)")
    if missing:
        ok = False
        print(f"[{name}] ОШИБКА: пропуски ударов {len(missing)}, первый на {missing[0][0]:.3f} с ({missing[0][1]:.2f} с)")
    if ok: print(f"[{name}] в порядке: удары не двоятся и не пропадают")
    return ok

def read_wav(path):
    """WAV PCM 16/24/32 или float32 (в том числе WAVE_FORMAT_EXTENSIBLE — так пишет запись WASAPI). Левый канал."""
    with open(path, "rb") as f:
        data = f.read()
    assert data[:4] == b"RIFF" and data[8:12] == b"WAVE", "не WAV"
    pos, fmt, body = 12, None, None
    while pos + 8 <= len(data):
        cid, size = data[pos:pos + 4], struct.unpack("<I", data[pos + 4:pos + 8])[0]
        chunk = data[pos + 8:pos + 8 + size]
        if cid == b"fmt ": fmt = chunk
        elif cid == b"data": body = chunk
        pos += 8 + size + (size & 1)
    tag, channels, rate = struct.unpack("<HHI", fmt[:8])
    bits = struct.unpack("<H", fmt[14:16])[0]
    if tag == 0xFFFE: tag = struct.unpack("<H", fmt[24:26])[0]
    if tag == 3 and bits == 32:
        a = array.array("f"); a.frombytes(body[:len(body) // 4 * 4])
    elif tag == 1 and bits == 16:
        a = array.array("h"); a.frombytes(body[:len(body) // 2 * 2]); a = [v / 32768 for v in a]
    elif tag == 1 and bits == 32:
        a = array.array("i"); a.frombytes(body[:len(body) // 4 * 4]); a = [v / 2147483648 for v in a]
    else:
        raise SystemExit(f"формат WAV не поддержан: tag={tag} bits={bits}")
    return list(a[0::channels]), rate

def check(path, expected, tolerance, name, sine=None, lossy=False):
    x, rate = read_wav(path)
    block = max(1, rate * 5 // 1000)  # 5 мс
    env = [max((abs(v) for v in x[i:i + block]), default=0) for i in range(0, len(x), block)]
    active = [i for i, e in enumerate(env) if e > 0.02]
    problems = []
    if not active:
        print(f"[{name}] записано {len(x) / rate:.2f} с — ЗВУКА НЕТ")
        return False
    first, last = active[0], active[-1]
    duration = (last - first + 1) * block / rate
    inner = env[first + 10:last - 10]
    median = sorted(inner)[len(inner) // 2] if inner else 0
    # Провалы: блоки внутри звучания тише четверти обычного уровня.
    gaps, run, worst = 0, 0, 0
    for i, e in enumerate(inner):
        if e < 0.25 * median:
            run += 1
            worst = max(worst, run)
        else:
            if run: gaps += 1
            run = 0
    if gaps or run: problems.append(f"провалов звука: {gaps + (1 if run else 0)}, самый длинный {worst * 5} мс")
    # Щелчки: вторая разность формы волны. У гладкого синуса 440 Гц она в сотни раз меньше скачка.
    s0, s1 = first * block + 10 * block, (last - 10) * block
    limit = max(0.01, median * (2 * math.pi * 1000 / rate) ** 2 * 4)
    clicks = [n for n in range(s0 + 1, min(s1, len(x) - 1)) if abs(x[n + 1] - 2 * x[n] + x[n - 1]) > limit]
    if clicks and lossy:
        print(f"[{name}] (сжатие с потерями) скачков формы волны на стыках: {len(clicks)}, наибольший "
              f"{max(abs(x[n + 1] - 2 * x[n] + x[n - 1]) for n in clicks):.3f} — свойство формата, проверка по фазе")
    elif clicks:
        problems.append(f"щелчков: {len(clicks)}, первый на {clicks[0] / rate:.3f} с (скачок "
                        f"{max(abs(x[n + 1] - 2 * x[n] + x[n - 1]) for n in clicks):.3f} при пороге {limit:.4f})")
    # Точность склейки по фазе синуса: если отсчёты потеряны или лишние, фаза после стыка сдвигается.
    if sine:
        n = rate // 20
        shifts = []
        for start in range(s0, s1 - n, rate // 4):
            sn = cs = 0.0
            for k in range(n):
                t = (start + k) / rate
                sn += x[start + k] * math.sin(2 * math.pi * sine * t); cs += x[start + k] * math.cos(2 * math.pi * sine * t)
            shifts.append(math.atan2(cs, sn) / (2 * math.pi * sine) * rate)
        period = rate / sine
        spread = max(abs(((v - shifts[0] + period / 2) % period) - period / 2) for v in shifts)
        print(f"[{name}] склейка по фазе: разброс {spread:.2f} отсчёта")
        if spread > 0.5: problems.append(f"фаза сдвинулась на {spread:.1f} отсчёта — на стыке потеряны или лишние отсчёты")
    if abs(duration - expected) > tolerance:
        problems.append(f"звучание {duration:.3f} с, ожидалось {expected} ± {tolerance} с")
    print(f"[{name}] запись {len(x) / rate:.2f} с при {rate} Гц; звучание {duration:.3f} с с {first * block / rate:.2f} с; "
          f"уровень {median:.3f}")
    for p in problems: print(f"[{name}] ОШИБКА: {p}")
    if not problems: print(f"[{name}] в порядке: без пауз и щелчков")
    return not problems

if __name__ == "__main__":
    if sys.argv[1] == "make":
        make(sys.argv[2])
    elif sys.argv[1] == "dance":
        make_dance(sys.argv[2])
    elif sys.argv[1] == "beats":
        make_beats(sys.argv[2])
    elif sys.argv[1] == "long":
        make_long(sys.argv[2])
    elif sys.argv[1] == "longcheck":
        sys.exit(0 if longcheck(sys.argv[2], "долгий прогон", float(sys.argv[3])) else 1)
    elif sys.argv[1] == "beatcheck":
        name = sys.argv[sys.argv.index("--name") + 1] if "--name" in sys.argv else os.path.basename(sys.argv[2])
        after = float(sys.argv[sys.argv.index("--after") + 1]) if "--after" in sys.argv else 0.0
        sys.exit(0 if beatcheck(sys.argv[2], name, after) else 1)
    else:
        name = sys.argv[sys.argv.index("--name") + 1] if "--name" in sys.argv else os.path.basename(sys.argv[2])
        sine = float(sys.argv[sys.argv.index("--sine") + 1]) if "--sine" in sys.argv else None
        ok = check(sys.argv[2], float(sys.argv[3]), float(sys.argv[4]), name, sine, "--lossy" in sys.argv)
        sys.exit(0 if ok else 1)
