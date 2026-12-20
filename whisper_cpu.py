"""Bindings for the official whisper.cpp b5907 Windows x64 CPU DLL."""

import ctypes as c
import os
from dataclasses import dataclass
from functools import lru_cache

LOG_CALLBACK = c.CFUNCTYPE(None, c.c_int, c.c_char_p, c.c_void_p)
quiet_log = LOG_CALLBACK(lambda *_: None)


@lru_cache(maxsize=1)
def load_library(folder):
    with os.add_dll_directory(str(folder)):
        library = c.CDLL(str(folder / "whisper.dll"))
        library.whisper_log_set.argtypes = (LOG_CALLBACK, c.c_void_p)
        library.whisper_log_set.restype = None
        library.whisper_log_set(quiet_log, None)
        backend = c.CDLL(str(folder / "ggml.dll"))
        backend.ggml_backend_load_all_from_path.argtypes = (c.c_char_p,)
        backend.ggml_backend_load_all_from_path.restype = None
        backend.ggml_backend_load_all_from_path(os.fsencode(folder))
        return library


def fields(kind, names):
    return [(name, kind) for name in names.split()]


class ContextParams(c.Structure):
    _fields_ = (
        fields(c.c_bool, "use_gpu flash_attn")
        + fields(c.c_int, "gpu_device")
        + fields(c.c_bool, "dtw_token_timestamps")
        + fields(c.c_int, "dtw_aheads_preset dtw_n_top")
        + fields(c.c_size_t, "dtw_n_heads")
        + fields(c.c_void_p, "dtw_heads")
        + fields(c.c_size_t, "dtw_mem_size")
    )


class VadParams(c.Structure):
    _fields_ = [
        ("threshold", c.c_float), ("min_speech_duration_ms", c.c_int),
        ("min_silence_duration_ms", c.c_int), ("max_speech_duration_s", c.c_float),
        ("speech_pad_ms", c.c_int), ("samples_overlap", c.c_float),
    ]


class FullParams(c.Structure):
    _fields_ = (
        fields(c.c_int, "strategy n_threads n_max_text_ctx offset_ms duration_ms")
        + fields(c.c_bool, """translate no_context no_timestamps single_segment
            print_special print_progress print_realtime print_timestamps token_timestamps""")
        + fields(c.c_float, "thold_pt thold_ptsum")
        + fields(c.c_int, "max_len")
        + fields(c.c_bool, "split_on_word")
        + fields(c.c_int, "max_tokens")
        + fields(c.c_bool, "debug_mode")
        + fields(c.c_int, "audio_ctx")
        + fields(c.c_bool, "tdrz_enable")
        + fields(c.c_char_p, "suppress_regex initial_prompt")
        + fields(c.c_bool, "carry_initial_prompt")
        + fields(c.c_void_p, "prompt_tokens")
        + fields(c.c_int, "prompt_n_tokens")
        + fields(c.c_char_p, "language")
        + fields(c.c_bool, "detect_language suppress_blank suppress_nst")
        + fields(c.c_float, """temperature max_initial_ts length_penalty temperature_inc
            entropy_thold logprob_thold no_speech_thold""")
        + fields(c.c_int, "greedy_best_of beam_size")
        + fields(c.c_float, "beam_patience")
        + fields(c.c_void_p, """new_segment_callback new_segment_callback_user_data
            progress_callback progress_callback_user_data encoder_begin_callback
            encoder_begin_callback_user_data abort_callback abort_callback_user_data
            logits_filter_callback logits_filter_callback_user_data grammar_rules""")
        + fields(c.c_size_t, "n_grammar_rules i_start_rule")
        + fields(c.c_float, "grammar_penalty")
        + fields(c.c_bool, "vad")
        + fields(c.c_char_p, "vad_model_path")
        + [("vad_params", VadParams)]
    )


class TokenData(c.Structure):
    _fields_ = (
        fields(c.c_int, "id tid")
        + fields(c.c_float, "p plog pt ptsum")
        + fields(c.c_int64, "t0 t1 t_dtw")
        + fields(c.c_float, "vlen")
    )


@dataclass
class Word:
    text: str
    start: float
    end: float
    confidence: float = 1.0


class Whisper:
    def __init__(self, root):
        library = load_library(root / "whisper-nightly" / "Release")

        def bind(name, result, *args):
            function = getattr(library, "whisper_" + name)
            function.restype = result
            function.argtypes = args
            return function

        ptr = c.c_void_p
        integer = c.c_int
        self.free = bind("free", None, ptr)
        self.infer = bind("full", integer, ptr, FullParams, c.POINTER(c.c_float), integer)
        self.segments = bind("full_n_segments", integer, ptr)
        self.tokens = bind("full_n_tokens", integer, ptr, integer)
        self.token_text = bind("full_get_token_text", c.c_char_p, ptr, integer, integer)
        self.token_data = bind("full_get_token_data", TokenData, ptr, integer, integer)
        self.token_start = bind("full_get_token_t0", c.c_int64, ptr, integer, integer)
        self.token_end = bind("full_get_token_t1", c.c_int64, ptr, integer, integer)
        self.eot = bind("token_eot", integer, ptr)
        context = bind("context_default_params", ContextParams)()
        context.use_gpu = False
        model = root / "models" / "ggml-base.en-q5_1.bin"
        speech_model = root / "models" / "ggml-silero-v5.1.2.bin"
        if not speech_model.is_file():
            raise RuntimeError("The local speech-detection model is missing.")
        self.ctx = bind("init_from_file_with_params", ptr, c.c_char_p, ContextParams)(
            os.fsencode(model), context
        )
        if not self.ctx:
            raise RuntimeError("Whisper could not load the English model.")
        self.params = bind("full_default_params", FullParams, integer)(0)
        self.params.language = b"en"
        self.params.n_threads = min(6, max(1, (os.cpu_count() or 2) - 1))
        self.params.no_context = True
        self.params.token_timestamps = True
        self.params.suppress_nst = True
        self.params.print_progress = False
        self.params.print_realtime = False
        self.params.print_timestamps = False
        self.params.temperature_inc = 0
        self.params.greedy_best_of = 1
        self.params.vad = True
        self.params.vad_model_path = os.fsencode(speech_model)
        self.params.vad_params.min_speech_duration_ms = 180
        self.params.vad_params.speech_pad_ms = 160

    def transcribe(self, samples, begin):
        # Whisper encoder positions represent 20 ms. Leave room for trailing silence.
        self.params.audio_ctx = min(1500, len(samples) // 320 + 64)
        data = samples.ctypes.data_as(c.POINTER(c.c_float))
        if self.infer(self.ctx, self.params, data, len(samples)) != 0:
            raise RuntimeError("Whisper inference failed.")
        words = []
        eot = self.eot(self.ctx)
        duration = len(samples) / 16000
        for segment in range(self.segments(self.ctx)):
            text = bytearray()
            start = end = 0.0
            probability = 0.0
            pieces = 0
            for index in range(self.tokens(self.ctx, segment)):
                token = self.token_data(self.ctx, segment, index)
                if token.id >= eot:
                    continue
                piece = self.token_text(self.ctx, segment, index)
                if not piece:
                    continue
                if text and piece[:1].isspace():
                    words.append(Word(text.decode("utf-8", "replace"), begin + start, begin + end,
                                      probability / pieces))
                    text.clear()
                    probability = 0.0
                    pieces = 0
                if not text:
                    start = min(duration, max(0, self.token_start(self.ctx, segment, index) / 100))
                end = min(duration, max(start, self.token_end(self.ctx, segment, index) / 100))
                text.extend(piece.strip() if not text else piece)
                probability += token.p
                pieces += 1
            if text:
                words.append(Word(text.decode("utf-8", "replace"), begin + start, begin + end,
                                  probability / pieces))
        return words

    def close(self):
        if self.ctx:
            self.free(self.ctx)
            self.ctx = None
