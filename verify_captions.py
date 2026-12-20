"""Run the real caption pipeline against non-client fixtures at playback speed."""

import argparse
import queue
import socket
import sys
import threading
import time
import wave
import winsound
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parent))
from captions import (ASSETS, AudioBuffer, CaptionSession, CaptionStream, ROOT, Whisper, after_boundary,
                      microphone_list, np, sd, translator)
from whisper_cpu import Word


def verify_overlap_and_buffer():
    previous = [Word("by", 5.1, 5.3), Word("the", 5.3, 5.5), Word("window.", 5.5, 5.9)]
    current = [Word("by", 5.0, 5.3), Word("the", 5.3, 5.45),
               Word("WINDOW", 5.45, 5.88), Word("because", 5.88, 6.17)]
    assert [word.text for word in after_boundary(current, previous, 5.9)] == ["because"]
    repeated = current[:3] + [Word("window", 5.9, 6.3)]
    assert [word.text for word in after_boundary(repeated, previous, 5.9)] == ["window"]
    buffer = AudioBuffer(16000)
    block = np.zeros(1600, np.float32)
    for _ in range(36000):  # Simulate a full hour without holding a full hour of samples.
        buffer.append(block.copy())
    first, end, _ = buffer.bounds()
    assert end == 3600 * 16000 and end - first <= 8 * 16000
    buffer.clear()
    assert buffer.bounds() == (end, end, end)
    print("Overlap matched across casing and punctuation. One-hour buffer and Clear passed.")


def verify_cutoff_revision():
    audio = AudioBuffer(16000)
    results = []
    decodes = iter([
        [Word("Meet", 0.3, 0.6), Word("tomor", 1.9, 2.16, 0.19)],
        [Word("Meet", 0.3, 0.6), Word("tomorrow", 1.9, 2.65, 0.92)],
    ])
    stream = CaptionStream(SimpleNamespace(transcribe=lambda *_: next(decodes)),
                           SimpleNamespace(translate=lambda english: english),
                           audio, lambda english, _, segment: results.append((english, segment)))
    audio.append(np.full(35200, 0.01, np.float32))
    stream.update()
    audio.append(np.full(19200, 0.01, np.float32))
    stream.update()
    assert [caption for caption, _ in results] == ["Meet", "Meet tomorrow"]
    assert results[0][1] == results[1][1]
    print("A low-confidence word at the cut was held until the next revision.")


def verify_non_speech(whisper):
    rng = np.random.default_rng(582)
    frames = np.arange(64000)
    white_noise = rng.normal(0, 0.028, len(frames))
    hum = 0.024 * np.sin(2 * np.pi * 60 * frames / 16000)
    clicks = np.zeros(len(frames))
    for start in range(1800, len(frames) - 160, 3750):
        clicks[start:start + 160] = rng.normal(0, 0.18, 160)
    cases = {"silence": np.zeros(len(frames)), "white noise": white_noise,
             "hum": hum + 0.24 * white_noise, "clicks": clicks}
    for label, samples in cases.items():
        assert not whisper.transcribe(samples.astype(np.float32), 0), (
            f"Whisper returned words for {label}."
        )
    print("Silence, white noise, hum, and clicks produced no words after speech.")


def verify_fixture(path, whisper, translate, play):
    with wave.open(str(path), "rb") as reader:
        rate = reader.getframerate()
        channels = reader.getnchannels()
        assert reader.getsampwidth() == 2
        pcm = np.frombuffer(reader.readframes(reader.getnframes()), "<i2")
        pcm = pcm.reshape(-1, channels).mean(axis=1).astype(np.float32) / 32768

    audio = AudioBuffer(rate)
    duration = len(pcm) / rate
    updates = []

    def caption(english, arabic, _segment):
        if any("\u0600" <= char <= "\u06ff" for char in arabic):
            updates.append((time.monotonic() - started, english, arabic))

    stream = CaptionStream(whisper, translate, audio, caption)

    def feed():
        step = rate // 10
        for start in range(0, len(pcm), step):
            frames = pcm[start:start + step]
            due = started + (start + len(frames)) / rate
            time.sleep(max(0, due - time.monotonic()))
            audio.append(frames.copy())

    if play:
        winsound.PlaySound(str(path), winsound.SND_FILENAME | winsound.SND_ASYNC | winsound.SND_NODEFAULT)
    started = time.monotonic()
    feeder = threading.Thread(target=feed)
    feeder.start()
    try:
        while feeder.is_alive():
            stream.update()
            time.sleep(0.055)
        feeder.join()
        stream.update(force=True)
    finally:
        if play:
            winsound.PlaySound(None, 0)

    in_time = [update for update in updates if update[0] < duration]
    assert len(in_time) >= 2 and len({update[2] for update in in_time}) >= 2, (
        f"{path.name}: only {len(in_time)} Arabic updates while audio was in progress"
    )
    english = " ".join(update[1].casefold() for update in updates)
    expected = (("library", "train", "market") if "continuous" in path.name
                else ("country", "ask"))
    assert all(word in english for word in expected), f"{path.name}: expected speech markers missing"
    mode = "speaker playback" if play else "real-time PCM playback simulation"
    print(f"{path.name}: {len(in_time)} Arabic updates during {duration:.1f}s of {mode}. "
          f"First update at {in_time[0][0]:.2f}s. English markers passed.")


def verify_acoustic_playback(fixture, selected_device):
    import captions

    devices, default = microphone_list()
    if not devices:
        print("Acoustic playback test unavailable: no microphone in this Windows session.")
        return 2
    device = selected_device if selected_device is not None else (
        default if default >= 0 else devices[0]["id"]
    )
    expected = ("library", "train", "market") if "continuous" in fixture else ("country", "ask")
    print(f"Acoustic test input {device}, fixture {fixture}.")
    events = queue.Queue()
    captions.emit = lambda event, **data: events.put((event, data))
    session = CaptionSession()
    worker = threading.Thread(target=session.run, args=(device,), daemon=True)
    session.worker = worker
    worker.start()
    try:
        status, detail = events.get(timeout=30)
        if status != "listening":
            raise RuntimeError(detail.get("message", status))
        path = ROOT / "downloads" / fixture
        with wave.open(str(path), "rb") as fixture:
            duration = fixture.getnframes() / fixture.getframerate()
        winsound.PlaySound(str(path), winsound.SND_FILENAME | winsound.SND_ASYNC | winsound.SND_NODEFAULT)
        end = time.monotonic() + duration
        seen = set()
        markers = set()
        while time.monotonic() < end:
            try:
                event, detail = events.get(timeout=max(0.01, end - time.monotonic()))
            except queue.Empty:
                break
            if event == "error":
                raise RuntimeError(detail["message"])
            if event == "caption" and time.monotonic() < end:
                seen.add(detail["arabic"])
                markers.update(word for word in expected
                               if word in detail["english"].casefold())
        if len(seen) < 2 or not markers:
            print(f"Acoustic playback could not verify the fixture through the microphone. "
                  f"It received {len(seen)} distinct Arabic updates and {len(markers)} speech markers.")
            return 2
        print(f"Acoustic playback through the selected microphone produced {len(seen)} Arabic updates.")
        return 0
    finally:
        session.stop_flag.set()
        winsound.PlaySound(None, 0)
        worker.join(timeout=10)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--play", action="store_true", help="Also play the test fixtures on the speaker.")
    parser.add_argument("--acoustic", action="store_true", help="Test speaker-to-microphone capture.")
    parser.add_argument("--fixture", choices=("jfk.wav", "continuous-test.wav"),
                        default="continuous-test.wav", help="Fixture for an acoustic test.")
    parser.add_argument("--device", type=int, help="PortAudio device index for an acoustic test.")
    args = parser.parse_args()
    if args.acoustic:
        return verify_acoustic_playback(args.fixture, args.device)
    verify_overlap_and_buffer()
    verify_cutoff_revision()
    try:
        socket.getaddrinfo("example.invalid", 443)
    except PermissionError:
        print("Network guard blocked a DNS attempt before making a request.")
    else:
        raise AssertionError("The offline guard did not block DNS.")

    devices, default = microphone_list()
    if devices:
        device = default if default >= 0 else devices[0]["id"]
        rate = round(sd.query_devices(device, "input")["default_samplerate"])
        received = threading.Event()
        try:
            with sd.InputStream(device=device, channels=1, samplerate=rate,
                                callback=lambda *_: received.set()):
                ready = received.wait(3)
            print("Default microphone opened and delivered input buffers." if ready else
                  "The microphone opened but did not deliver input buffers.")
        except sd.PortAudioError as error:
            print(f"Microphone test unavailable: {error}")
    else:
        print("Microphone test unavailable: this session exposes no input devices.")

    engine = Whisper(ASSETS)
    try:
        translate = translator()
        for filename in ("jfk.wav", "continuous-test.wav"):
            verify_fixture(ROOT / "downloads" / filename, engine, translate, args.play)
        verify_non_speech(engine)
    finally:
        engine.close()


if __name__ == "__main__":
    sys.exit(main())
