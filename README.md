# Live Arabic Captions

Live English-to-Arabic captions for a phone on speaker. The Windows app listens through your laptop microphone and shows Arabic above the original English. It runs offline after setup.

## Download and run

1. [Download ArabicLiveTranslator.exe](https://github.com/Oussama-Achaoui/LiveArabicCaptions/raw/refs/heads/main/ArabicLiveTranslator.exe) for Windows 10 or 11 x64. Save it in a writable folder with at least 1 GB free, such as `D:\LiveArabicCaptions`.
2. Open the file. Stay online while it sets up portable Python, whisper.cpp, Argos Translate and the models. The first run downloads about 254 MB and uses about 712 MB including the download cache. Allow several minutes.
3. Select **Try silent demo** or choose your microphone and select **Start listening**.

The executable includes the app scripts and synthetic demo. You can also choose **Code → Download ZIP**, extract the folder and open the same executable. Keep the executable in its folder for offline use. Moving it alone starts a fresh setup.

The launcher checks SHA-256 hashes before unpacking downloads. If setup is interrupted, reopen it in the same folder to reuse verified downloads. The runtime lives under `.runtime\v1` and the download cache under `downloads\setup`. Setup runs as your Windows user. The executables are unsigned, so Windows may show a publisher warning.

## Conversation view

Open `ArabicLiveTranslator.exe` for the bilingual conversation view inspired by [AI Live Translator](https://github.com/Ahshika/AI-Live-Translator). Select **العربية** or **English** to switch the controls. Use **Try silent demo** to run the local sample through the speech and translation models without microphone input. Choose your laptop microphone and **Start listening** for a call.

The newest caption appears in green. Each partial update revises that same caption. Pause to read or scroll through the conversation. Resume returns to the latest text. The app keeps the latest 12 pairs in memory, plus the frozen view while paused. Clear removes both. Starting a new session clears the previous conversation.

## Two-caption view

Open [LiveArabicCaptions.exe](https://github.com/Oussama-Achaoui/LiveArabicCaptions/raw/refs/heads/main/LiveArabicCaptions.exe) in the same folder to share the runtime. Choose your laptop microphone, put the separate phone on speaker, and select **Start**. Wait for **Listening**. The large upper panel shows Arabic in right-to-left order, with Whisper's English transcription below. During listening, the display holds each update for at least 2.2 seconds and keeps the previous Arabic and English pair visible below the current pair.

**Pause captions** freezes both displayed pairs while the microphone and caption engine keep running. **Resume captions** shows the latest pairs. **Stop** stops microphone capture and leaves the captions visible. **Clear** removes both pairs and discards buffered audio. **Refresh** lists the available inputs. If a connected device still does not appear, reopen the app so Windows audio devices are enumerated again.

The microphone picks up audible speech near the laptop, including anyone else talking nearby. A local speech detector filters non-speech audio before Whisper decodes it. The app uses overlapping snapshots and retains up to eight seconds of microphone samples in RAM. Audio and captions pass through memory only. The app produces no spoken output and needs no internet connection during use.

## Building from source

Run `.\build.ps1` in PowerShell on 64-bit Windows with the .NET Framework 4.8 compiler. Both executables embed the Python code, the demo and the pinned wheel list. Rebuild after editing those files. Existing development installations with the original models, dependencies and Codex Python runtime can reuse them.

## Setup sources

- [Python 3.12.10 Windows embeddable distribution](https://www.python.org/downloads/release/python-31210/) and [pinned PyPI packages](wheels.lock)
- [Official whisper.cpp Windows x64 CPU build b5907](https://github.com/ggml-org/whisper.cpp/releases/tag/b5907)
- [Whisper base.en Q5_1 model](https://huggingface.co/ggerganov/whisper.cpp/blob/main/ggml-base.en-q5_1.bin)
- [Checksum-verified Silero v5.1.2 speech detector](https://huggingface.co/ggml-org/whisper-vad/commit/e5614ed76a5dd4b03fad5068c89efcd2617a9d1e)
- [Argos Translate 1.11.1 source revision](https://github.com/argosopentech/argos-translate/tree/5d65831325b9a7971431e532d2e8c98e0c577090)
- [Argos language package index](https://github.com/argosopentech/argospm-index/blob/main/index.json) and [checksum-verified mirror of its English-to-Arabic model](https://huggingface.co/TiberiuCristianLeon/Argostranslate/blob/da0645fca7c79794f632f394627a6784528006c9/translate-en_ar-1_0.argosmodel)

The test fixtures in `downloads` are [the public JFK sample shipped with whisper.cpp](https://github.com/ggml-org/whisper.cpp/blob/v1.8.3/samples/jfk.wav) and a continuous passage generated from synthetic English with the existing Windows speech synthesizer. The synthesizer was used only to create the fixture.
