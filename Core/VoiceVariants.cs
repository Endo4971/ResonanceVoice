using System;
using System.IO;
using Concentus;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

[Flags]
internal enum Quality : byte { Primary = 1, Medium = 2, Low = 4, All = Primary | Medium | Low }

// One upstream message per 20 ms of speech, regardless of audience size.
// Only the chosen Opus frame is forwarded to a listener.
internal readonly record struct VoiceVariants(byte[] Primary, byte[] Medium = null, byte[] Low = null)
{
    internal const int MediumBytes = 160, LowBytes = 80;
    internal byte[] Best => Primary ?? Medium ?? Low;
    internal int Bytes => (Primary?.Length ?? 0) + (Medium?.Length ?? 0) + (Low?.Length ?? 0);
    internal Quality Mask => (Primary == null ? 0 : Quality.Primary) |
        (Medium == null ? 0 : Quality.Medium) | (Low == null ? 0 : Quality.Low);

    // Until the next probe delivers an updated request, use an available variant.
    internal byte[] Select(Quality tier) => tier switch {
        Quality.Low => Low ?? Medium ?? Primary,
        Quality.Medium => Medium ?? Primary ?? Low,
        _ => Best
    };

    internal void Write(BinaryWriter writer, int route, byte mouth, int tick, byte airDeficit = 0)
    {
        if (tick < 0 || Mask == Quality.Primary) {
            Wire.Write(writer, route, Best, mouth: mouth, captureTick: tick, airDeficit: airDeficit);
            return;
        }
        writer.Write(Wire.VoiceHeader(Message.Variants, airDeficit));
        writer.Write((byte)tick);
        writer.Write((ushort)(route | ((mouth & 3) << 14)));
        writer.Write((byte)Mask);
        WritePart(writer, Primary);
        WritePart(writer, Medium);
        WritePart(writer, Low);
    }

    private static void WritePart(BinaryWriter writer, byte[] data)
    {
        if (data == null) return;
        writer.Write((ushort)data.Length);
        writer.Write(data);
    }

    internal static VoiceVariants Read(BinaryReader reader, int limit, out int route, out byte mouth)
    {
        int header = reader.ReadUInt16();
        route = header & 0x3fff;
        mouth = (byte)(header >> 14);
        var mask = (Quality)reader.ReadByte();
        if (route > Broadcast || mask == 0 || (mask & ~Quality.All) != 0) return default;
        var result = new VoiceVariants(
            ReadPart(reader, (mask & Quality.Primary) != 0, limit),
            ReadPart(reader, (mask & Quality.Medium) != 0, MediumBytes),
            ReadPart(reader, (mask & Quality.Low) != 0, LowBytes));
        return result.Mask == mask ? result : default;
    }

    private static byte[] ReadPart(BinaryReader reader, bool present, int max)
    {
        if (!present) return null;
        int size = reader.ReadUInt16();
        if (size < 2 || size > max) return null;
        byte[] data = reader.ReadBytes(size);
        return data.Length == size ? data : null;
    }
}

// The microphone filter, VAD and effects run once before the split. Reuse each
// encoder while active, but discard prediction across routes or inactive gaps.
internal sealed class VoiceEncoders : IDisposable
{
    private readonly byte[] scratch = new byte[MaxBytes];
    private IOpusEncoder primary, medium, low;
    private Quality active;

    internal void Reset() => active = 0;

    // An upstream bottleneck may already put the primary below a tier.
    internal static Quality Resolve(int kbps, Quality request)
    {
        if (kbps <= 32 || request == 0) return Quality.Primary;
        if (kbps <= 64 && (request & Quality.Medium) != 0)
            return (request & ~Quality.Medium) | Quality.Primary;
        return request;
    }

    internal VoiceVariants Encode(short[] pcm, int kbps, int limit, Quality request)
    {
        request = Resolve(kbps, request);
        byte[] top = (request & Quality.Primary) != 0 ?
            EncodePart(ref primary, Quality.Primary, pcm, kbps, limit) : null;
        byte[] mid = (request & Quality.Medium) != 0 ?
            EncodePart(ref medium, Quality.Medium, pcm, 64, VoiceVariants.MediumBytes) : null;
        byte[] bottom = (request & Quality.Low) != 0 ?
            EncodePart(ref low, Quality.Low, pcm, 32, VoiceVariants.LowBytes) : null;
        active = request;
        return new VoiceVariants(top, mid, bottom);
    }

    private byte[] EncodePart(ref IOpusEncoder encoder, Quality tier, short[] pcm, int kbps, int limit)
    {
        if (encoder == null) encoder = Signal.Encoder(kbps);
        else if ((active & tier) == 0) encoder.ResetState();
        if (encoder.Bitrate != kbps * 1000) encoder.Bitrate = kbps * 1000;
        int size = encoder.Encode(pcm, Samples, scratch, limit);
        return size >= 2 ? scratch[..size] : null;
    }

    public void Dispose()
    {
        primary?.Dispose();
        medium?.Dispose();
        low?.Dispose();
    }
}