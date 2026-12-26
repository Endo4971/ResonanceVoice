using System;
using System.Threading;
using System.Threading.Channels;
using ResonanceVoice.Core;
using static ResonanceVoice.Core.VoiceRules;
using static SDL2.SDL;

namespace ResonanceVoice.Audio;

internal sealed record Controls(int Route, int Receiver, int Gain, int Gate, bool AutoGain,
    int Bitrate, string InputName, string OutputName, int Revision, long Updated,
    bool NoiseSuppression = true, bool EchoCancellation = true)
{
    internal Quality Requested { get; init; } = Quality.Primary;
    internal bool DetectSpeech { get; init; }
    internal bool MuteNoise { get; init; }
    internal bool AdaptiveBuffer { get; init; } = true;
    internal float Hallucination { get; init; }
    internal bool Consent { get; init; }
    public int FrameLimit { get; init; } = MaxBytes;
    public VoiceEffects Effects { get; init; }
    internal MicCalibration Calibration { get; init; }
}

internal sealed class VoiceEngine : IDisposable
{
    // Only plain values and owned frames cross this boundary. The worker never
    // touches Terraria state, graphics, networking or game objects.
    private readonly Thread worker;
    private volatile Controls controls;
    private volatile bool stopping;
    private readonly Channel<Frame> incoming = Queue(72), outgoing = Queue(6);
    private readonly Device input = new(true), output = new(false);
    private readonly Playback playback = new();
    private readonly EchoCanceller echo = new();
    private readonly VoiceEncoders encoders = new();
    private MicrophoneFilter filter;
    private SileroVad micVad;
    private long lastMicSpeech;
    private MicCalibration calibration;
    private long retryInput, retryOutput, lastOutput;
    private int route = Off;
    internal volatile string InputError, OutputError;
    internal volatile string[] Inputs = { "" }, Outputs = { "" };
    internal volatile float Peak;
    internal volatile bool Sending;
    internal volatile byte TestMouth;
    // Atomic timestamp and level. No microphone audio leaves the worker in solo play.
    private long localPulse;
    internal byte LocalSpeech(long now)
    {
        long pulse = Interlocked.Read(ref localPulse);
        return now - (pulse >> 2) < 60 ? (byte)(pulse & 3) : (byte)0;
    }
    private long lastLocal, lastRemote;
    internal long LastVoice(bool includeOwn = false)
    {
        long remote = Interlocked.Read(ref lastRemote);
        return includeOwn ? Math.Max(remote, Interlocked.Read(ref lastLocal)) : remote;
    }
    internal volatile bool Refresh = true;

    private static Channel<Frame> Queue(int count) =>
        Channel.CreateBounded<Frame>(new BoundedChannelOptions(count) {
            FullMode = BoundedChannelFullMode.DropOldest
        });

    public VoiceEngine()
    {
        worker = new Thread(Run) { IsBackground = true, Name = "Resonance Voice Pro" };
        worker.Start();
    }

    // Fail closed for every capture path, including local tests and calibration.
    public void Update(Controls value) => controls = value.Consent ? value :
        value with { Route = Off, Gain = 0, Calibration = null };
    public void Receive(Frame frame) => incoming.Writer.TryWrite(frame);
    internal bool TryReport(out ReceptionReport report) => playback.TryReport(out report);
    internal bool TryCue(out SpeechCue cue) => playback.TryCue(out cue);
    public bool TrySend(out Frame frame) => outgoing.Reader.TryRead(out frame);

    private void Run()
    {
        bool initialized = false;
        try {
            if (SDL_InitSubSystem(SDL_INIT_AUDIO) != 0)
                throw new InvalidOperationException(SDL_GetError());
            initialized = true;
            Controls previous = null;
            while (!stopping) {
                if (Refresh) {
                    Refresh = false;
                    Inputs = Device.Names(true);
                    Outputs = Device.Names(false);
                }
                Controls state = controls;
                if (state != null) {
                    long now = Environment.TickCount64;
                    if (previous == null || state.EchoCancellation != previous.EchoCancellation ||
                        state.OutputName != previous.OutputName || state.InputName != previous.InputName ||
                        previous.Route == Test && state.Route != Test)
                        echo.Reset();
                    if (calibration != state.Calibration) {
                        input.Dispose();
                        output.Clear();
                        playback.Clear();
                        echo.Reset();
                        filter?.Dispose();
                        filter = null;
                        route = Off;
                        Peak = 0;
                        TestMouth = 0;
                        Sending = false;
                        InputError = OutputError = null;
                        retryInput = retryOutput = 0;
                        calibration?.Release();
                        calibration = state.Calibration;
                    }
                    if (calibration != null)
                        Calibrate(state, now);
                    else {
                        Capture(state, previous, now);
                        Play(state, previous, now);
                    }
                    previous = state;
                }
                Thread.Sleep(input.IsOpen || output.IsOpen ? 3 : 10);
            }
        }
        catch (Exception ex) {
            InputError = OutputError = ex.Message;
        }
        finally {
            input.Dispose();
            output.Dispose();
            filter?.Dispose();
            encoders.Dispose();
            calibration?.Release();
            playback.Dispose();
            if (initialized)
                SDL_QuitSubSystem(SDL_INIT_AUDIO);
        }
    }

    // Exclusive local path. Neither the encoder nor the network queues see
    // calibration samples. Keep other voices out of the room measurement.
    private void Calibrate(Controls state, long now)
    {
        while (incoming.Reader.TryRead(out _)) { }
        var session = calibration;
        try {
            if (now - state.Updated > 300) {
                input.Dispose();
                output.Clear();
                if (session.Stage == CalibrationStage.Capture || session.Request != Audition.Stop)
                    session.Stage = CalibrationStage.DeviceError;
                session.Request = Audition.Stop;
                return;
            }
            if (session.Stage == CalibrationStage.Capture) {
                input.Open(state.InputName);
                while (session.Stage == CalibrationStage.Capture && input.Read())
                    session.Capture(input.Pcm);
                if (session.Stage == CalibrationStage.Capture) return;
            }
            input.Dispose();
            if (session.Stage == CalibrationStage.Analyze) {
                session.AnalyzeBatch();
                return;
            }
            if (session.SyncPreview()) output.Clear();
            while (output.NeedsOutput && session.Render(output.Pcm)) {
                output.Open(state.OutputName);
                output.Write();
                lastOutput = now;
            }
        }
        catch (Exception) {
            session.Request = Audition.Stop;
            session.Stage = session.ModelFailed ? CalibrationStage.ModelError : CalibrationStage.DeviceError;
            input.Dispose();
            output.Dispose();
        }
    }

    // Capture and playback share the worker, never their recurrent state.
    // Activity gates animations and monster hearing, not encoding or transmission.
    private bool ShowMicActivity(Controls state, long now)
    {
        if (!(state.DetectSpeech || state.MuteNoise) || SileroModel.Failure != null)
            return true;
        var model = SileroModel.Ready;
        if (model == null) return false;
        try {
            (micVad ??= new SileroVad()).Analyze(model, input.Pcm);
            if (micVad.Speech) lastMicSpeech = now;
            return lastMicSpeech != 0 && now - lastMicSpeech < 75;
        }
        catch (Exception error) {
            SileroModel.Failure = error.Message;
            return true;
        }
    }

    private byte captureTick;
    private void Capture(Controls state, Controls previous, long now)
    {
        // Stop if the game stalls, even if a talk key was held on its last tick.
        int next = now - state.Updated > 300 || state.Gain == 0 ? Off : state.Route;
        if (next != route || previous?.InputName != state.InputName ||
            previous?.DetectSpeech != state.DetectSpeech || previous?.MuteNoise != state.MuteNoise) {
            micVad = null;
            lastMicSpeech = 0;
        }
        if (next != route || previous?.InputName != state.InputName) {
            if (next == Off || state.InputName != previous?.InputName)
                input.Dispose();
            else
                input.Clear();
            // Never carry buffered mic input or encoder prediction between routes.
            if (filter != null && route >= Nearby && next >= Nearby &&
                previous?.InputName == state.InputName && state.Effects.Noise == NoiseMode.Deep) {
                filter = filter.RestartDeep();
                encoders.Reset();
            }
            else {
                filter?.Dispose();
                filter = null;
            }
            captureTick = unchecked((byte)(captureTick + 1));
            route = next;
            Interlocked.Exchange(ref localPulse, 0);
            retryInput = 0;
            TestMouth = 0;
            Peak = 0;
            Sending = false;
            InputError = null;
        }
        if (route == Off || now < retryInput)
            return;

        try {
            if (filter == null) {
                filter = new MicrophoneFilter();
                encoders.Reset();
            }

            input.Open(state.InputName);
            InputError = null;
            while (input.Read()) {
                captureTick = unchecked((byte)(captureTick + 1));
                bool active = filter.Process(input.Pcm, state.Gain, state.Gate, state.AutoGain,
                    state.NoiseSuppression, state.EchoCancellation ? echo : null, now, state.Effects);
                Peak = Math.Max(filter.Peak, Peak * 0.89f);
                bool visible = ShowMicActivity(state, now) && active;
                Sending = visible;
                // Single player needs only the speech decision, never playback or network audio.
                if (route == LocalActivity) {
                    byte level = SpeechMouth.Level(filter.Peak);
                    if (visible && level > 0)
                        Interlocked.Exchange(ref localPulse, (now << 2) | level);
                    continue;
                }
                if (route == Test)
                    TestMouth = visible ? SpeechMouth.Level(filter.Peak) : (byte)0;
                if (!active)
                    continue;
                if (filter.Peak > 0.006f)
                    Interlocked.Exchange(ref lastLocal, now);
                var variants = encoders.Encode(input.Pcm, state.Bitrate, state.FrameLimit,
                    route == Test ? Quality.Primary : state.Requested);
                if (variants.Best == null) continue;
                Frame frame = new(-1, route, variants.Best, 1f, 1f, now, SpeechMouth.Level(filter.Peak)) {
                    Variants = variants,
                    CaptureTick = route == Test ? -1 : captureTick, HideActivity = !visible
                };
                if (route == Test)
                    playback.Add(frame);
                else
                    outgoing.Writer.TryWrite(frame);
            }
        }
        catch (Exception ex) {
            Sending = false;
            TestMouth = 0;
            InputError = ex.Message;
            input.Dispose();
            filter?.Dispose();
            filter = null;
            retryInput = now + 3000;
        }
    }

    private void Play(Controls state, Controls previous, long now)
    {
        try {
            if (previous?.OutputName != state.OutputName) {
                output.Dispose();
                OutputError = null;
                retryOutput = 0;
            }
            if (previous != null && (state.Revision != previous.Revision ||
                state.Receiver != previous.Receiver || previous.Route == Test && state.Route != Test)) {
                playback.Clear();
                output.Clear();
                echo.Reset();
            }

            playback.AdaptiveBuffer = state.AdaptiveBuffer;
            while (incoming.Reader.TryRead(out Frame frame)) {
                if (frame.Route is Nearby or BoxAudio or MumbleAudio || RadioMatches(frame.Route, state.Receiver))
                    playback.Add(frame);
            }
            if (now < retryOutput)
                return;
            playback.Hallucination = state.Hallucination;
            playback.ConfigureVad(state.DetectSpeech || state.MuteNoise, state.MuteNoise);
            while (output.NeedsOutput) {
                playback.OutputLeadMs = (int)(output.Pending * 1000L / (4 * Rate));
                if (!playback.Mix(now, output.Pcm)) break;
                output.Open(state.OutputName);
                output.Write();
                if (state.EchoCancellation && playback.EchoReference is short[] reference) {
                    // Timestamp the end of the submitted block, including stereo
                    // PCM already queued. Multiple writes can occur in one tick.
                    long queuedMs = output.Pending * 1000L / (4 * Rate);
                    echo.Remember(reference, Environment.TickCount64 + queuedMs);
                }
                if (state.DetectSpeech ? playback.RemoteSpeech : playback.RemotePeak > 0.004f)
                    Interlocked.Exchange(ref lastRemote, now);
                OutputError = null;
                lastOutput = now;
            }
            if (output.IsOpen && now - lastOutput > 3000)
                output.Dispose();
        }
        catch (Exception ex) {
            OutputError = ex.Message;
            echo.Reset();
            output.Dispose();
            playback.Clear();
            retryOutput = now + 3000;
        }
    }

    public void Dispose()
    {
        stopping = true;
        worker.Join();
    }
}
