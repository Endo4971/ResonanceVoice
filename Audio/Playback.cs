using System;
using System.Collections.Generic;
using System.Threading.Channels;
using Concentus;
using ResonanceVoice.Core;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Audio;

internal readonly record struct Frame(int Slot, int Route, byte[] Data, float Left, float Right, long Time, byte Mouth = 0)
{
    internal VoiceVariants Variants { get; init; }
    internal long Nominal { get; init; }
    internal int CaptureTick { get; init; } = -1;
    internal VoiceScene Scene { get; init; }
    internal byte AirDeficit { get; init; }
    internal bool Storm { get; init; }
    // Snapshot the synced server settings on the game thread.
    internal float StormStrength { get; init; } = 1f;
    internal float SceneStrength { get; init; } = 1f;
    internal float BubbleVolume { get; init; }
    internal int RadioChannel { get; init; }
    internal bool ByRadio { get; init; }
    internal bool HideActivity { get; init; }
}

// Only metadata crosses back to the UI. No PCM or game objects are retained.
internal readonly record struct SpeechCue(int Slot, int Route, int RadioChannel, bool ByRadio, byte Mouth, long Time);

// The encoded queue holds network jitter. The detector only peeks one block
// ahead in that same queue. There is no extra silent pre-roll.
internal sealed class Playback : IDisposable
{
    private sealed class Block
    {
        internal readonly short[] Pcm = new short[Samples];
        internal Frame Frame;
        internal bool Speech, Quiet;
        internal float Gain;
    }

    private sealed class Speaker : IDisposable
    {
        internal readonly ReceptionWindow Stats = new();
        internal readonly Queue<Frame> Queue = new();
        internal readonly IOpusDecoder Decoder = Signal.Decoder();
        internal int Route;
        internal long LastTime;
        internal bool Started;
        internal WorldAcoustics Acoustics;
        internal MuffledHum Hum;
        internal StormRadio Interference;
        internal float Left, Right;
        internal SileroVad Vad;
        internal PlayoutDelay Delay;
        internal long LastDue, AdjustAfter;
        internal bool Quiet;
        internal Block Current = new(), Next = new();
        internal int Decoded;
        internal int Count => Queue.Count + Decoded;

        internal void Advance()
        {
            Current.Frame = default;
            (Current, Next) = (Next, Current);
            Decoded--;
        }

        internal void Drop()
        {
            Frame dropped;
            if (Decoded > 0) {
                dropped = Current.Frame;
                Advance();
            }
            else dropped = Queue.Dequeue();
            if (dropped.CaptureTick >= 0) Stats.Dropped();
        }
        internal float Gate;

        internal void Reset(bool keepStats = false)
        {
            if (!keepStats) Stats.Reset();
            Queue.Clear();
            Decoder.ResetState();
            Acoustics?.Reset();
            Hum = null;
            Interference = null;
            Vad = null;
            Gate = 0;
            Current.Frame = Next.Frame = default;
            Decoded = 0;
            Quiet = false;
            LastDue = AdjustAfter = 0;
            Delay?.BreakStream();
            Started = false;
            Left = Right = 0;
        }

        public void Dispose() => Decoder.Dispose();
    }

    private readonly Dictionary<int, Speaker> speakers = new();
    // Keep the learned level across normal speech pauses without retaining
    // the decoder or audio after a speaker expires.
    private readonly Dictionary<int, PlayoutDelay> delays = new();
    internal bool AdaptiveBuffer { get; set; } = true;
    internal int TargetMs(int slot) => !AdaptiveBuffer ? PlayoutDelay.FixedMs :
        delays.TryGetValue(slot, out var delay) ? delay.TargetMs : PlayoutDelay.BlockMs;
    private readonly PeakLimiter limiter = new();
    public float RemotePeak { get; private set; }
    private long lastMix;
    internal float Hallucination { get; set; }
    private WoundedHearing wounded;
    private long lastRemoteMix;
    private bool detect, muteNoise;
    internal bool RemoteSpeech { get; private set; }
    private readonly Channel<SpeechCue> cues = Channel.CreateBounded<SpeechCue>(new BoundedChannelOptions(128) {
        FullMode = BoundedChannelFullMode.DropOldest
    });
    internal int OutputLeadMs { get; set; }
    private readonly Channel<ReceptionReport> reports = Channel.CreateBounded<ReceptionReport>(new BoundedChannelOptions(32) {
        FullMode = BoundedChannelFullMode.DropOldest
    });
    internal bool TryReport(out ReceptionReport report) => reports.Reader.TryRead(out report);
    internal bool TryCue(out SpeechCue cue) => cues.Reader.TryRead(out cue);
    internal void ConfigureVad(bool enabled, bool mute)
    {
        if (enabled == detect && mute == muteNoise) return;
        detect = enabled;
        muteNoise = mute;
        foreach (var speaker in speakers.Values) {
            speaker.Vad = null;
            // A decoded packet still belongs to this speaker after a toggle.
            speaker.Current.Gain = speaker.Next.Gain = 1;
            speaker.Current.Speech = speaker.Next.Speech = false;
            speaker.Gate = 0;
        }
    }
    private readonly float[] processed = new float[Samples];
    private readonly float[] sum = new float[Samples * 2];
    private readonly float[] monitor = new float[Samples * 2];
    private readonly short[] remote = new short[Samples * 2];
    public short[] EchoReference { get; private set; }

    public void Add(Frame frame)
    {
        if (!speakers.TryGetValue(frame.Slot, out Speaker speaker)) {
            if (speakers.Count >= 16)
                return;
            if (!delays.TryGetValue(frame.Slot, out var delay))
                delays[frame.Slot] = delay = new PlayoutDelay();
            delay.BreakStream();
            speakers[frame.Slot] = speaker = new Speaker { Delay = delay };
        }

        if (speaker.Route != frame.Route || frame.Time - speaker.LastTime > 400)
            speaker.Reset(keepStats: speaker.Route == frame.Route && speaker.Stats.Continues(frame.CaptureTick));
        else if (frame.Time - speaker.LastTime >= 280) {
            // No packets arrived to advance the speech hold during this pause.
            speaker.Vad = null;
            speaker.Quiet = false;
            speaker.Gate = 0;
            speaker.Started = false;
        }
        speaker.Route = frame.Route;
        speaker.LastTime = frame.Time;
        bool remote = frame.Route >= Nearby || frame.Route == BoxAudio;
        if (remote) {
            bool starved = speaker.Started && speaker.Count == 0 &&
                frame.Time - speaker.LastDue >= PlayoutDelay.BlockMs;
            frame = frame with { Nominal = speaker.Delay.Arrive(frame.CaptureTick, frame.Time, starved) };
            if (starved) speaker.Started = false;
        }
        if (frame.CaptureTick >= 0 && frame.Slot >= 0) {
            // Do not count the intentional reserve as a queue overload.
            int excess = Math.Max(0, speaker.Count - TargetMs(frame.Slot) / PlayoutDelay.BlockMs);
            int severity = speaker.Stats.Arrive(frame.CaptureTick, frame.Time, excess);
            if (severity >= 0)
                reports.Writer.TryWrite(new ReceptionReport(frame.Slot, (byte)severity, frame.Time));
        }
        else speaker.Stats.Reset();
        // Ten blocks at maximum delay plus room for one game-tick burst.
        if (speaker.Count >= (remote ? 14 : 6)) speaker.Drop();
        speaker.Queue.Enqueue(frame);
    }

    private static bool Decode(Speaker speaker, Block block, ref SileroModel model)
    {
        block.Frame = speaker.Queue.Dequeue();
        try {
            if (speaker.Decoder.Decode(block.Frame.Data, block.Pcm, Samples, false) != Samples) {
                speaker.Reset();
                return false;
            }
        }
        catch (Exception) {
            speaker.Reset();
            return false;
        }
        block.Speech = false;
        block.Gain = 1;
        block.Quiet = true;
        foreach (short sample in block.Pcm) {
            if (sample is < -100 or > 100) {
                block.Quiet = false;
                break;
            }
        }
        if (speaker.Route != Test && model != null) {
            try {
                var vad = speaker.Vad ??= new SileroVad();
                vad.Analyze(model, block.Pcm);
                block.Speech = vad.Speech;
                block.Gain = vad.GateGain;
            }
            catch (Exception error) {
                SileroModel.Failure = error.Message;
                model = null;
            }
        }
        speaker.Decoded++;
        return true;
    }

    private static void ApplyGate(Speaker speaker, short[] pcm, float gain)
    {
        if (gain == speaker.Gate) {
            if (gain == 0) Array.Clear(pcm);
            else if (gain != 1)
                for (int i = 0; i < Samples; i++) pcm[i] = (short)(pcm[i] * gain);
            return;
        }
        // Short attack for consonants, slower release to avoid a click.
        float step = 1f / (gain > speaker.Gate ? 96 : 240);
        for (int i = 0; i < Samples; i++) {
            float t = Math.Min(1f, (i + 1) * step);
            pcm[i] = (short)(pcm[i] * (speaker.Gate + (gain - speaker.Gate) * t));
        }
        speaker.Gate = gain;
    }

    public bool Mix(long now, short[] stereo)
    {
        Array.Clear(sum);
        bool hasMonitor = false, hasRemote = false;
        EchoReference = null;
        RemotePeak = 0;
        RemoteSpeech = false;
        // SDL can request another block almost 30 ms early. If a remote stream
        // just ran dry, give it one more device callback before committing a
        // gap to the shared mix. Never wait when less than a block remains.
        if (OutputLeadMs >= 20) {
            foreach (var s in speakers.Values)
                if (s.Started && (s.Route >= Nearby || s.Route == BoxAudio) &&
                    s.Count == 0 && now - s.LastTime < 120)
                    return false;
        }
        var model = detect && SileroModel.Failure == null ? SileroModel.Ready : null;
        foreach (var (id, speaker) in speakers) {
            if (now - speaker.LastTime > 2000) {
                speaker.Dispose();
                speakers.Remove(id);
                continue;
            }

            var queue = speaker.Queue;
            bool local = speaker.Route == Test;
            int target = local || speaker.Route == MumbleAudio ? 0 : TargetMs(id);
            int staleMs = speaker.Started && now - speaker.LastDue < 100 ? 280 : Math.Max(200, target + 80);
            while (speaker.Count > 0 && now - (speaker.Decoded > 0
                ? speaker.Current.Frame.Time : queue.Peek().Time) > staleMs)
                speaker.Drop();
            bool draining = speaker.Count == 0;
            Frame frame = draining ? default : speaker.Decoded > 0 ? speaker.Current.Frame : queue.Peek();
            if (speaker.Route == MumbleAudio) {
                // This is a local sound effect. Never decode it as Opus or run
                // it through the listener's speech/noise classifier.
                if (draining && speaker.Hum?.Playing != true) continue;
                if (!draining) {
                    if (!speaker.Started && queue.Count < 2 && now - frame.Time < 32) continue;
                    queue.Dequeue();
                    speaker.Started = true;
                }
                var hum = speaker.Hum ??= new MuffledHum(id);
                hum.Mix(sum, frame.Mouth, frame.Left, frame.Right);
                hasRemote = true;
                continue;
            }
            if (draining) {
                // Re-prime between utterances, not on a short scheduling gap.
                if (speaker.Started && now - speaker.LastTime >= 120) {
                    speaker.Started = false;
                    speaker.Quiet = false;
                }
                if (speaker.Acoustics?.HasTail == true) {
                    speaker.Acoustics.Process(null, VoiceScene.Normal, processed);
                    hasRemote = true;
                    for (int i = 0; i < Samples; i++) {
                        sum[2 * i] += processed[i] * speaker.Left;
                        sum[2 * i + 1] += processed[i] * speaker.Right;
                    }
                }
                continue;
            }
            long due = now + OutputLeadMs;
            if (local) {
                if (!speaker.Started && queue.Count < 2 && now - frame.Time < 32) continue;
            }
            else {
                // Re-prime after a real underrun. The time spent waiting on the
                // network and the audio already in SDL both count towards the target.
                if (speaker.Started && due - speaker.LastDue > 35) speaker.Started = false;
                if (!speaker.Started) {
                    if (due < speaker.Delay.StartAt(frame.Nominal, speaker.Count, target)) continue;
                    // A second packet normally arrives at 20 ms. Allow one
                    // short game-tick slip before starting with a lone packet.
                    if (speaker.Count == 1 && due - frame.Time < 32) continue;
                }
            }

            if (speaker.Decoded == 0 && !Decode(speaker, speaker.Current, ref model)) continue;
            if (!local && model != null && muteNoise && speaker.Decoded == 1 && queue.Count > 0 &&
                !Decode(speaker, speaker.Next, ref model)) continue;

            // Resize inside pauses only. Never skip a voiced block, and don't
            // turn a missing packet into a permanent silence in the queue.
            if (!local && speaker.Started && speaker.Quiet && due >= speaker.AdjustAfter &&
                !speaker.Current.Speech && (speaker.Current.Quiet ||
                (model != null && muteNoise && speaker.Current.Gain == 0 &&
                 speaker.Decoded > 1 && speaker.Next.Gain == 0))) {
                long delta = due - frame.Nominal - target;
                if (delta <= -PlayoutDelay.BlockMs) {
                    speaker.Started = false;
                    continue;
                }
                if (delta >= PlayoutDelay.BlockMs && speaker.Count > 1) {
                    speaker.Advance();
                    if (speaker.Decoded == 0 && !Decode(speaker, speaker.Current, ref model)) continue;
                    frame = speaker.Current.Frame;
                    speaker.AdjustAfter = due + 200;
                }
            }
            speaker.Started = true;
            speaker.LastDue = due;
            var block = speaker.Current;
            speaker.Quiet = block.Quiet && !block.Speech;
            var mono = block.Pcm;
            if (!local && model != null) {
                if (muteNoise) {
                    float gain = speaker.Decoded > 1 ? Math.Max(block.Gain, speaker.Next.Gain) : block.Gain;
                    ApplyGate(speaker, mono, gain);
                    if (gain == 0) speaker.Quiet = true;
                }
                if (block.Speech && (frame.Left > 0 || frame.Right > 0)) {
                    RemoteSpeech = true;
                    cues.Writer.TryWrite(new SpeechCue(id, frame.Route, frame.RadioChannel,
                        frame.ByRadio, frame.Mouth, now));
                }
            }
            speaker.Advance();
            if (frame.CaptureTick >= 0)
                speaker.Stats.Played(frame.CaptureTick, now + OutputLeadMs);
            var scene = frame.SceneStrength > 0 || (frame.Scene == VoiceScene.Water && frame.BubbleVolume > 0)
                ? frame.Scene : VoiceScene.Normal;
            bool process = !local && (scene != VoiceScene.Normal || speaker.Acoustics?.Active == true);
            if (process) {
                var acoustics = speaker.Acoustics ??= new WorldAcoustics();
                if (scene != VoiceScene.Normal) acoustics.Strength = frame.SceneStrength;
                if (scene == VoiceScene.Water) {
                    acoustics.AirDeficit = frame.AirDeficit;
                    acoustics.BubbleVolume = frame.BubbleVolume;
                }
                acoustics.Process(mono, scene, processed);
            }
            bool storm = frame.Storm && frame.StormStrength > 0 && (frame.Route > Nearby || frame.Route == BoxAudio);
            if (storm || speaker.Interference?.Active == true) {
                if (!process)
                    for (int i = 0; i < Samples; i++) processed[i] = mono[i] / 32768f;
                var interference = speaker.Interference ??= new StormRadio();
                if (storm) interference.Strength = frame.StormStrength;
                interference.Process(processed, storm);
                process = true;
            }
            hasMonitor |= local;
            hasRemote |= !local;
            var mix = local ? monitor : sum;
            if (local)
                Array.Clear(monitor);
            float dl = (frame.Left - speaker.Left) / Samples;
            float dr = (frame.Right - speaker.Right) / Samples;
            for (int i = 0; i < Samples; i++) {
                float sample = process ? processed[i] : mono[i] / 32768f;
                mix[2 * i] += sample * (speaker.Left += dl);
                mix[2 * i + 1] += sample * (speaker.Right += dr);
            }
            speaker.Left = frame.Left;
            speaker.Right = frame.Right;
        }

        // Process the remote mix once for this listener, before adding the mic
        // monitor. Never replay fragments left over from a previous conversation.
        if (Hallucination <= 0f || now - lastRemoteMix > 80)
            wounded = null;
        if (hasRemote && Hallucination > 0f) {
            (wounded ??= new WoundedHearing()).Process(sum, Hallucination);
            lastRemoteMix = now;
        }

        // The monitor is a delayed copy of the microphone. Including it in
        // the echo reference cancels sustained vowels even with headphones.
        if (hasRemote)
            EchoReference = hasMonitor ? remote : stereo;
        if (hasMonitor) {
            for (int i = 0; i < sum.Length; i++) {
                if (hasRemote) {
                    RemotePeak = Math.Max(RemotePeak, Math.Abs(sum[i]));
                    remote[i] = (short)(Math.Clamp(sum[i], -1f, 1f) * 32767f);
                }
                sum[i] += monitor[i];
            }
        }
        bool mixed = hasMonitor || hasRemote;
        if (mixed) {
            if (now - lastMix > 400)
                limiter.Reset();
            float peak = limiter.Render(sum, stereo, 2);
            if (hasRemote && !hasMonitor)
                RemotePeak = peak;
            lastMix = now;
        }
        if (model == null) RemoteSpeech = RemotePeak > 0.004f;
        return mixed;
    }

    public void Clear()
    {
        foreach (var speaker in speakers.Values)
            speaker.Dispose();
        speakers.Clear();
        delays.Clear();
        wounded = null;
        while (reports.Reader.TryRead(out _)) { }
        limiter.Reset();
    }

    public void Dispose() => Clear();
}
