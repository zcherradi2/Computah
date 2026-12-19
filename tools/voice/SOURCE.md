# Silero VAD (call mode's speech detector)

`silero_vad.onnx` is Silero VAD v5, by the Silero Team, under the MIT License (`SILERO_LICENSE` in this folder).

- Source: https://github.com/snakers4/silero-vad, `src/silero_vad/data/silero_vad.onnx` (taken 2026-12-09, master at
  commit 446da2ad95).
- SHA-256: `f6f4407b41e05e277e7f5cfd9b9ae957b1dfe763c6076a934734c0b448e09b31`.

Computah runs it with ONNX Runtime on the CPU (`Vad.cs`): 512-sample frames at 16 kHz with 64 samples of context and
the model's recurrent state carried between frames.

# Smart Turn v3.2 (call mode's end-of-turn model)

`smart-turn-v3.2-cpu.onnx` is Smart Turn v3.2 (int8, CPU), by Daily (pipecat-ai), under the BSD 2-Clause License
(`SMART_TURN_LICENSE`).

- Source: https://huggingface.co/pipecat-ai/smart-turn-v3 (file `smart-turn-v3.2-cpu.onnx`, taken 2026-12-09); code and
  training: https://github.com/pipecat-ai/smart-turn.
- SHA-256: `2bb026316b14a660486a75b1733cd3fbab8c2fd0314dc9af7be49f8cca967e4f`.

`SmartTurn.cs` computes its Whisper log-mel input as transformers' WhisperFeatureExtractor does (checked against it:
`tests/Computah.Tests/fixtures/call-sentence-whisper-features.npy`, largest difference under 0.002).

# Kokoro voices (`kokoro/`)

Seven voice files of Kokoro-82M (hexgrad, Apache-2.0: https://huggingface.co/hexgrad/Kokoro-82M), as packaged by
KokoroSharp 0.8.5 (Lyrcaxis, MIT: `kokoro/KOKOROSHARP_LICENSE`). The model itself (`kokoro-fp16.onnx`, 164 MB, from
https://github.com/Lyrcaxis/KokoroSharpBinaries/releases/tag/v2.0.0) is downloaded on first use and checked against
SHA-256 `027a25b14aef7d3ae57fd09301ebefbec868e79d55213d07e4f3af442f5ba352`.
