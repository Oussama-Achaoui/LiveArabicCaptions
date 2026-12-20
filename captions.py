"""Local caption engine and JSON-line interface for the Windows window."""

import json
import ctypes
import os
import re
import sys
import threading
import time
import wave
from collections import deque
from pathlib import Path

ROOT = Path(__file__).resolve().parent
PORTABLE = ROOT / ".runtime" / "v1"
ASSETS = PORTABLE if Path(sys.executable).parent == PORTABLE / "python" else ROOT
(ROOT / "temp").mkdir(exist_ok=True)
for name, relative in {
    "TEMP": "temp", "TMP": "temp", "TMPDIR": "temp",
    "XDG_DATA_HOME": "cache/data", "XDG_CONFIG_HOME": "cache/config",
    "XDG_CACHE_HOME": "cache", "ARGOS_PACKAGES_DIR": ASSETS / "models" / "argos",
    "TORCH_HOME": "cache/torch",
}.items():
    os.environ[name] = str(ROOT / relative)
os.environ.update(ARGOS_CHUNK_TYPE="NONE", ARGOS_MODEL_PROVIDER="OPENNMT", ARGOS_DEV_MODE="0",
                  ARGOS_DEVICE_TYPE="cpu", ARGOS_DEBUG="0",
                  ARGOS_INTER_THREADS="1", ARGOS_INTRA_THREADS="2")
sys.path[:0] = [str(ROOT), str(ASSETS / "dependencies")]


def deny_network(event, _args):
    if event in {"socket.connect", "socket.bind", "socket.sendto",
                 "socket.getaddrinfo", "socket.gethostbyname", "socket.gethostbyaddr"}:
        raise PermissionError("Network access is disabled in Live Arabic Captions.")


sys.addaudithook(deny_network)

import numpy as np
import sounddevice as sd
from whisper_cpu import Whisper

STEP = 1.15
WINDOW = 6.0
OVERLAP = 1.65
FIRST = 2.15
BUFFER = 8
output_lock = threading.Lock()


def microphone_list():
    apis = sd.query_hostapis()
    api_names = ("Windows WASAPI", "MME", "Windows DirectSound", "Windows WDM-KS")
    for api_name in api_names:
        for api in apis:
            if api["name"] != api_name:
                continue
            devices = [{"id": i, "name": sd.query_devices(i)["name"]}
                       for i in api["devices"] if sd.query_devices(i)["max_input_channels"] > 0]
            if devices:
                return devices, api["default_input_device"]
    return [], -1


class AudioBuffer:
    """Fixed-duration queue. A slow decoder can skip forward to current audio."""

    def __init__(self, rate):
        self.rate = rate
        self.lock = threading.Lock()
        self.blocks = deque()
        self.end = self.floor = 0

    def append(self, samples):
        with self.lock:
            self.blocks.append((self.end, samples))
            self.end += len(samples)
            oldest = self.end - self.rate * BUFFER
            while self.blocks and self.blocks[0][0] < oldest:
                self.blocks.popleft()

    def clear(self):
        with self.lock:
            self.blocks.clear()
            self.floor = self.end

    def bounds(self):
        with self.lock:
            first = self.blocks[0][0] if self.blocks else self.end
            return first, self.end, self.floor

    def read(self, first, last):
        with self.lock:
            selected = [samples[max(0, first - start):last - start]
                        for start, samples in self.blocks
                        if start < last and start + len(samples) > first]
            actual = max(first, self.blocks[0][0]) if self.blocks else last
        if not selected:
            return actual, np.empty(0, dtype=np.float32)
        samples = np.concatenate(selected)
        if self.rate != 16000:
            if self.rate % 16000 == 0:
                factor = self.rate // 16000
                samples = samples[:len(samples) // factor * factor].reshape(-1, factor).mean(axis=1)
            else:
                positions = np.arange(int(len(samples) * 16000 / self.rate)) * (self.rate / 16000)
                samples = np.interp(positions, np.arange(len(samples)), samples).astype(np.float32)
        return actual, samples


def normalized(word):
    return re.sub(r"[^\w]", "", word.text.casefold())


def after_boundary(words, previous, boundary):
    """Align the overlap by words and fall back to the word time at the seam."""
    if not previous:
        return words
    prior = [normalized(word) for word in previous[-9:]]
    current = [normalized(word) for word in words]
    for count in range(min(len(prior), len(current)), 0, -1):
        for offset in range(min(4, len(current) - count + 1)):
            end = offset + count
            if (prior[-count:] == current[offset:end] and prior[-1]
                    and abs(words[end - 1].end - previous[-1].end) < (0.6 if count == 1 else 1.4)):
                return words[end:]
    return [word for word in words if (word.start + word.end) / 2 >= boundary - 0.16]


class CaptionStream:
    def __init__(self, whisper, translator, audio, caption):
        self.whisper = whisper
        self.translator = translator
        self.audio = audio
        self.caption = caption
        self.reset(0)

    def reset(self, floor):
        self.floor = floor
        self.segment = 0
        self.next_read = floor / self.audio.rate
        self.advance(self.next_read, [])

    def advance(self, boundary, previous):
        self.segment += 1
        self.boundary = boundary
        self.previous = previous
        self.shown = ""
        self.revision = None

    def update(self, force=False):
        oldest, end, floor = self.audio.bounds()
        if self.floor != floor:
            self.reset(floor)
        rate = self.audio.rate
        now = end / rate
        if (not force and now < self.next_read) or now - self.boundary < (0.45 if force else FIRST):
            return
        if now - self.boundary > WINDOW + 1:
            self.advance(max(oldest / rate, now - WINDOW), [])
        self.next_read = now + STEP
        begin = self.boundary - OVERLAP if self.previous else self.boundary
        sample_start, samples = self.audio.read(max(oldest, round(begin * rate)), end)
        if len(samples) < 3200:
            return
        trimmed = samples[:len(samples) // 1600 * 1600]
        if np.max(np.mean(trimmed.reshape(-1, 1600) ** 2, axis=1)) < 0.0018 ** 2:
            self.advance(now, [])
            return

        words = self.whisper.transcribe(samples, sample_start / rate)
        words = after_boundary(words, self.previous, self.boundary)
        words = [word for word in words if word.text.strip()]
        if not force:
            # Give a low-confidence word at the cut more audio in the next snapshot.
            while words and words[-1].end >= now - 0.3 and words[-1].confidence < 0.45:
                words.pop()
        english = " ".join(word.text for word in words)
        if english and english != self.shown:
            arabic = self.translator.translate(english)
            if self.audio.bounds()[2] != floor:
                return
            self.caption(english, arabic, self.segment)
            self.shown = english
        if words:
            self.revision = words

        if now - self.boundary >= WINDOW:
            # The next inference includes audio from before the boundary so a word
            # clipped at the edge can still be recovered.
            previous = self.revision or []
            boundary = min(now, max(now - 0.8, previous[-1].end)) if previous else now
            self.advance(boundary, previous)


def translator():
    from argostranslate.package import Package
    from argostranslate.translate import Language, PackageTranslation

    model = ASSETS / "models" / "argos" / "en_ar"
    if not (model / "metadata.json").is_file():
        raise RuntimeError("The English-to-Arabic Argos model is missing.")
    package = Package(model)
    if (package.from_code, package.to_code) != ("en", "ar"):
        raise RuntimeError("The Argos model must translate English to Arabic.")
    engine = PackageTranslation(Language("en", "English"), Language("ar", "Arabic"), package)
    engine.translate("Ready.")
    return engine


class CaptionSession:
    def __init__(self):
        self.worker = None
        self.stop_flag = threading.Event()
        self.audio = None
        self.generation = 0
        self.lock = threading.Lock()

    def send_caption(self, english, arabic, segment, generation):
        with self.lock:
            if generation == self.generation and not self.stop_flag.is_set():
                emit("caption", english=english, arabic=arabic, segment=segment)

    def demo(self, whisper, translation):
        # Feed the local synthetic fixture at speech speed, without opening an audio device.
        with wave.open(str(ROOT / "downloads" / "continuous-test.wav"), "rb") as source:
            audio = self.audio = AudioBuffer(source.getframerate())
            stream = CaptionStream(whisper, translation, audio,
                                   lambda en, ar, segment: self.send_caption(en, ar, segment, generation))
            emit("listening")
            started = time.monotonic()
            while not self.stop_flag.wait(0.08):
                target = min(source.getnframes(), int((time.monotonic() - started) * audio.rate))
                block = source.readframes(target - source.tell())
                if block:
                    audio.append(np.frombuffer(block, "<i2").astype(np.float32) / 32768)
                generation = self.generation
                finished = source.tell() == source.getnframes()
                stream.update(force=finished)
                if finished:
                    break

    def run(self, device):
        whisper = None
        com_initialized = False
        try:
            # WASAPI needs a COM apartment on the thread that opens the device.
            ctypes.OleDLL("ole32").CoInitializeEx(None, 0)
            com_initialized = True
            whisper = Whisper(ASSETS)
            translation = translator()
            if self.stop_flag.is_set():
                return
            if device is None:
                self.demo(whisper, translation)
                return
            info = sd.query_devices(device, "input")
            rate = round(info["default_samplerate"])
            channels = 1
            try:
                sd.check_input_settings(device=device, channels=channels, samplerate=16000)
                rate = 16000
            except sd.PortAudioError:
                try:
                    sd.check_input_settings(device=device, channels=channels, samplerate=rate)
                except sd.PortAudioError:
                    channels = min(2, info["max_input_channels"])
            audio = AudioBuffer(rate)
            self.audio = audio

            def capture(indata, _frames, _time, _status):
                if not self.stop_flag.is_set():
                    samples = indata[:, 0].copy() if channels == 1 else indata.mean(axis=1)
                    audio.append(samples)

            generation = self.generation
            stream = CaptionStream(whisper, translation, audio,
                                   lambda en, ar, segment: self.send_caption(en, ar, segment, generation))
            with sd.InputStream(device=device, channels=channels, samplerate=rate, dtype="float32",
                                blocksize=round(rate / 10), callback=capture) as microphone:
                emit("listening")
                while not self.stop_flag.wait(0.065):
                    if not microphone.active:
                        raise RuntimeError("The microphone disconnected or stopped.")
                    generation = self.generation
                    stream.update()
        except Exception as error:
            if not self.stop_flag.is_set():
                emit("error", message=str(error))
        finally:
            self.audio = None
            if whisper is not None:
                whisper.close()
            if com_initialized:
                uninitialize = ctypes.windll.ole32.CoUninitialize
                uninitialize.restype = None
                uninitialize()
            self.worker = None
            emit("stopped")

    def clear(self):
        with self.lock:
            self.generation += 1
            if self.audio:
                self.audio.clear()


def emit(event, **data):
    with output_lock:
        print(json.dumps(dict(event=event, **data)), flush=True)


def main():
    session = CaptionSession()
    devices, default = microphone_list()
    emit("devices", devices=devices, default=default)
    for line in sys.stdin:
        command = json.loads(line)
        action = command.get("action")
        if action in ("start", "demo") and session.worker is None:
            session.stop_flag.clear()
            device = None if action == "demo" else int(command["device"])
            session.worker = threading.Thread(target=session.run, args=(device,),
                                              daemon=True)
            session.worker.start()
        elif action == "stop":
            session.stop_flag.set()
        elif action == "clear":
            session.clear()
            emit("cleared")
        elif action == "refresh" and session.worker is None:
            devices, default = microphone_list()
            emit("devices", devices=devices, default=default)
        elif action == "exit":
            break
    session.stop_flag.set()
    worker = session.worker
    if worker:
        worker.join(timeout=8)


if __name__ == "__main__":
    main()
