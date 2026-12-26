using System;
using System.IO;

namespace ResonanceVoice.Core;

// The network uses route 0 for nearby speech and 1..9999 for radio.
// Negative routes are local only and never go on the wire.
internal static class VoiceRules
{
    public const int Off = -1, Test = -2, BoxAudio = -3, LocalActivity = -4, MumbleAudio = -5, Nearby = 0, MaxChannel = 9999, Broadcast = 10000;

    // Display channel 0000 cannot use wire value zero (proximity / headset off).
    public static int RadioRoute(int channel) => channel == 0 ? Broadcast : channel;
    public static bool RadioMatches(int route, int receiver) =>
        receiver is > 0 and <= Broadcast && (route == Broadcast || route == receiver);
    public const int Rate = 48000, Samples = 960, MaxBytes = 640;
    public const int AutoBitrate = 0, StandardBitrate = 128, HighBitrate = 192;
    public const int StandardFrameBytes = StandardBitrate * 1000 * Samples / (8 * Rate);

    public static int EffectiveBitrate(int preferred, bool allowHigh) =>
        preferred switch {
            32 or 48 or 64 or 96 or StandardBitrate => preferred,
            HighBitrate when allowHigh => HighBitrate,
            _ => StandardBitrate
        };

    public static int NextBitrate(int current, bool allowHigh) => current switch {
        32 => 48, 48 => 64, 64 => 96, 96 => StandardBitrate,
        StandardBitrate when allowHigh => HighBitrate,
        StandardBitrate or HighBitrate => AutoBitrate,
        _ => 32
    };
    public const float Radius = 90 * 16f;
    public const float WhisperRadius = 12 * 16f;
    public const float WhisperGain = 0.35f;
    public static bool InWhisperRange(float distanceSquared) => distanceSquared < WhisperRadius * WhisperRadius;

    public static bool CanHear(int route, int receiver, float distanceSquared) =>
        route == Nearby ? distanceSquared < Radius * Radius :
        RadioMatches(route, receiver);

    // Return exactly one delivery path. A disabled or differently tuned radio hears the
    // unamplified speaker in the world, never the radio packet or its channel.
    public static int Delivery(int route, int receiver, float distanceSquared)
    {
        if (CanHear(route, receiver, distanceSquared))
            return route;
        if (route is > Nearby and <= Broadcast && receiver is >= 0 and <= Broadcast &&
            distanceSquared < Radius * Radius)
            return Nearby;
        return Off;
    }

    internal static float Attenuation(float distance)
    {
        float t = Math.Clamp((distance - 15 * 16f) / (Radius - 15 * 16f), 0, 1);
        return 1 - t * t * (3 - 2 * t);
    }

    public static (float left, float right) Stereo(int route, float dx, float distance, float volume)
    {
        if (route == Broadcast)
            return (volume * 0.5f, volume * 0.5f);
        if (route > 0)
            return (volume, volume);

        // Full level up close, then a smooth fade to silence at the server cut-off.
        float gain = volume * Attenuation(distance);
        float pan = Math.Clamp(dx / 640f, -0.85f, 0.85f);
        return (gain * MathF.Sqrt(1 - pan), gain * MathF.Sqrt(1 + pan));
    }

    public static int SelectRoute(bool test, bool canTalk, bool talkRadio, int channel, bool muted = false) =>
        muted ? Off : test ? Test : !canTalk ? Off : talkRadio ? RadioRoute(channel) : Nearby;

    public static int ParseChannel(string digits) =>
        digits is { Length: >= 1 and <= 4 } && int.TryParse(digits, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int n) && n is >= 0 and <= MaxChannel ? n : -1;
}

internal enum Message : byte { Tune, Voice, Badge, Status, Audience, TuneBox, BoxVoice, BoxPulse, Probe, ProbeReply, RadioHold, AutoVoice, AutoBoxVoice, Reception, Variants, Fan, Mumble = 0xF0 }
[Flags]
internal enum VoiceStatus : byte { Nearby = 0, Radio = 1, Muted = 2, Listening = 4 }
internal enum Badge : byte { Voice, Radio, Listening, Deafened, MutedVoice, MutedRadio }

// tML delivers ordered, reliable packets. A separate per-player budget
// allows a short burst after a game hitch without relaying unbounded audio.
internal sealed class Listener
{
    public int Receiver, Selected, LastAudience = -1, LastBoxes = -1;
    public long NextBadge, NextBoxTune, NextProbe, RadioHeldUntil;
    public VoiceStatus? Status;
    internal ReceptionPlan Plan;
    internal int FeedbackRoute;
    public long NextStatus;
    private double credit = 10;
    private long last;

    public bool TryConsume(long now, bool allowHigh = true)
    {
        double framesPerMs = allowHigh ? 0.055 : VoiceRules.Rate / (1000.0 * VoiceRules.Samples);
        credit = Math.Min(10, credit + Math.Max(0, now - last) * framesPerMs);
        last = now;
        if (credit < 1)
            return false;
        credit--;
        return true;
    }
}

internal static class Wire
{
    private const int StormFlag = 1 << 13;

    // Low four bits identify the message. Voice packets use bits 5–7 for
    // air deficit (0 = full, 7 = empty) or bit 4 alone for underwater breathing.
    internal const byte NoBubbles = 8;
    private const byte BreathingFlag = 0x10;
    internal const int MaxAirDeficit = 7;
    internal static byte AirDeficit(int breath, int maximum) =>
        maximum <= 0 ? (byte)0 : (byte)MathF.Round(MaxAirDeficit *
            (1f - Math.Clamp(breath / (float)maximum, 0f, 1f)));

    internal static byte VoiceHeader(Message type, byte airDeficit) =>
        (byte)((byte)type | (airDeficit == NoBubbles ? BreathingFlag : airDeficit << 5));

    internal static Message ReadHeader(BinaryReader reader, out byte airDeficit)
    {
        byte header = reader.ReadByte();
        // 0xF0 cannot be a voice header (breathing and air deficit are exclusive).
        if (header == (byte)Message.Mumble) {
            airDeficit = 0;
            return Message.Mumble;
        }
        airDeficit = (byte)(header >> 5);
        if ((header & BreathingFlag) != 0) {
            if (airDeficit != 0) return (Message)byte.MaxValue;
            airDeficit = NoBubbles;
        }
        var type = (Message)(header & 15);
        if (airDeficit != 0 && type is not (Message.Voice or Message.AutoVoice or
            Message.BoxVoice or Message.AutoBoxVoice or Message.Variants))
            return (Message)byte.MaxValue;
        return type;
    }

    public static void Write(BinaryWriter writer, int route, byte[] data, int speaker = -1, byte mouth = 0, Message type = Message.Voice, VoiceScene scene = VoiceScene.Normal, bool storm = false, int captureTick = -1, byte airDeficit = 0)
    {
        if (captureTick >= 0) {
            writer.Write(VoiceHeader(type == Message.BoxVoice ? Message.AutoBoxVoice : Message.AutoVoice, airDeficit));
            writer.Write((byte)captureTick);
        }
        else writer.Write(VoiceHeader(type, airDeficit));
        if (speaker >= 0)
            writer.Write((byte)speaker);
        // Routes are 0..10000. Pack the mouth pose into the unused high bits.
        writer.Write((ushort)(route | ((mouth & 3) << 14)));
        // Downstream only: two acoustic bits and a separate radio interference flag.
        writer.Write((ushort)(data.Length | ((int)scene << 14) | (storm ? StormFlag : 0)));
        writer.Write(data);
    }

    public static byte[] ReadAudio(BinaryReader reader, out int route) =>
        ReadAudio(reader, out route, out _);

    // Only the server adds the source slot. Clients cannot supply one.
    public static byte[] ReadAudio(BinaryReader reader, out int route, out byte mouth) =>
        ReadFrame(reader, false, out route, out mouth, out _, out _);

    public static byte[] ReadDelivery(BinaryReader reader, out int route, out byte mouth, out VoiceScene scene, out bool storm) =>
        ReadFrame(reader, true, out route, out mouth, out scene, out storm);

    private static byte[] ReadFrame(BinaryReader reader, bool fromServer, out int route, out byte mouth, out VoiceScene scene, out bool storm)
    {
        storm = false;
        scene = VoiceScene.Normal;
        mouth = 0;
        route = VoiceRules.Off;
        var stream = reader.BaseStream;
        if (stream.CanSeek && stream.Length - stream.Position < 4)
            return null;
        ushort header = reader.ReadUInt16();
        mouth = (byte)(header >> 14);
        route = header & 0x3fff;
        int len = reader.ReadUInt16();
        if (fromServer) {
            scene = (VoiceScene)(len >> 14);
            if (scene == VoiceScene.Whisper && route != VoiceRules.Nearby) return null;
            storm = (len & StormFlag) != 0;
            if (storm && route == VoiceRules.Nearby) return null;
            len &= StormFlag - 1;
        }
        if (len is < 2 or > VoiceRules.MaxBytes || route > VoiceRules.Broadcast)
            return null;
        byte[] data = reader.ReadBytes(len);
        return data.Length == len ? data : null;
    }
}
