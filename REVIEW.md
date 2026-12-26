# Resonance Voice Pro 0.1.103 · Workshop review

Build from ModSources/ResonanceVoice in tModLoader. See NativeSetup.cs for client-side extraction, Audio/VoiceEngine.cs for microphone consent and playback, and ResonanceVoice.cs for server forwarding. The host receives Opus audio and routes it to eligible listeners. Nearby placed microphones can forward speech to radio channels. Channel 0000 can broadcast across channels when allowed. Audio processing runs locally.

## Dependencies

- [RNNoise](https://github.com/xiph/rnnoise) via [YellowDogMan.RRNoise.NET 0.1.9](https://www.nuget.org/packages/YellowDogMan.RRNoise.NET/0.1.9)
- [ONNX Runtime 1.22.1](https://github.com/microsoft/onnxruntime/tree/v1.22.1) native CPU runtime and managed bindings
- [Concentus](https://github.com/lostromb/concentus) 2.2.3 for Opus
- Model data for [DeepFilterNet3](https://github.com/wuxuedaifu/deepfilter-stream/releases/tag/model-dfn3-512-v1), [Silero VAD](https://github.com/snakers4/silero-vad) and [NovaSR](https://huggingface.co/OpenVoiceOS-Model-Exports/novasr). States.bin contains DeepFilterNet model state.
- SDL2 is supplied by tModLoader. See accompanying third-party licenses.

MD5 identifies each bundled file for moderation. Authenticode status was checked locally for Windows and managed DLLs.

| File | Component | Platform | Authenticode | MD5 |
|---|---|---|---|---|
| Native/DeepFilterNet3.bin | DeepFilterNet3.bin | Cross-platform | N/A | 704130BBA4FA6296BFBFDA6A01934627 |
| Native/linux-arm64.bin | RNNoise via YellowDogMan.RRNoise.NET 0.1.9 | Linux ARM64 | N/A | A36C2A5D3F82F695EE3DF5F77C3EE9D9 |
| Native/linux-x64.bin | RNNoise via YellowDogMan.RRNoise.NET 0.1.9 | Linux x64 | N/A | A792BA0CE462160001C06BE90C7FAA83 |
| Native/NovaSR.bin | NovaSR.bin | Cross-platform | N/A | 0863220E084D9F390F9ACFF6AC7BD635 |
| Native/ort-linux-arm64.bin | ONNX Runtime 1.22.1 | Linux ARM64 | N/A | C13B791C93AA794D8C25AE68BAAE02DA |
| Native/ort-linux-x64.bin | ONNX Runtime 1.22.1 | Linux x64 | N/A | F46B18C3CDD3B80AFD121B576F9D2BF0 |
| Native/ort-win-x64.bin | ONNX Runtime 1.22.1 | Windows x64 | Valid CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US | 177DAB5D817BE495893FDC4A4CB014F4 |
| Native/SileroVAD.bin | SileroVAD.bin | Cross-platform | N/A | 302CB198A7BB0400C62B73DB2942737F |
| Native/States.bin | States.bin | Cross-platform | N/A | 426FD3CCEBBFD3CF016C66AF226A8A32 |
| Native/win-x64.bin | RNNoise via YellowDogMan.RRNoise.NET 0.1.9 | Windows x64 | NotSigned  | 60C280D55F0428F85015B050EE9307DD |
| lib/Concentus.dll | Concentus.dll | Cross-platform | NotSigned  | 6142F2B6174BFCF43E69C2FD6E6445B5 |
| lib/Microsoft.ML.OnnxRuntime.dll | Microsoft.ML.OnnxRuntime.dll | Cross-platform | Valid CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US | 3D9A50C10A1EFE827EB74694BAEE33A7 |

