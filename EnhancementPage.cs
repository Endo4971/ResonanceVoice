using ResonanceVoice.Core;

namespace ResonanceVoice;

public sealed partial class VoiceSystem
{
    private static readonly VoicePreset[] ProfileOrder = {
        VoicePreset.Original, VoicePreset.Natural, VoicePreset.PoorMic,
        VoicePreset.StudioAI, VoicePreset.Studio, VoicePreset.Custom, VoicePreset.Calibrated
    };

    private static NoiseMode NextNoise(NoiseMode noise) => noise switch {
        NoiseMode.Off => NoiseMode.Basic,
        NoiseMode.Basic => NoiseMode.Neural,
        NoiseMode.Neural => NoiseMode.Deep,
        _ => NoiseMode.Off
    };

    private static string NoiseLabel(NoiseMode noise) => noise switch {
        NoiseMode.Basic => Text("Basic"),
        NoiseMode.Neural => "RNNoise",
        NoiseMode.Deep => "DeepFilterNet 3",
        _ => Text("Off")
    };

    private string EnhancementHint()
    {
        if (prefs.Effects.Noise == NoiseMode.Deep && NativeSetup.DeepLoading)
            return Text("LoadingDeep");
        if (prefs.Effects.Noise == NoiseMode.Deep && DeepFilter.Failure != null)
            return Text("MissingDeep");
        if (prefs.Effects.Noise == NoiseMode.Neural && RnNoise.LibraryPath == null)
            return Text("MissingRnNoise");
        var fx = prefs.Effects;
        if (fx.Studio == StudioMode.Maximum) {
            if (NativeSetup.NovaLoading)
                return Text("LoadingNova");
            if (NovaRestorer.Failure != null)
                return Text("MissingNova");
            return Text("NovaWarning");
        }
        if (prefs.Profile == VoicePreset.Calibrated)
            return Text("CalibratedHint");
        if (fx.Studio == StudioMode.Light)
            return Text("LightHint");
        if (fx.Studio == StudioMode.Balanced && fx.Noise == NoiseMode.Deep)
            return Text("BalancedHint");
        if (prefs.Effects.Noise == NoiseMode.Deep)
            return Text("DeepHint");
        if (testing)
            return Text("LocalTest");
        return prefs.Profile switch {
            VoicePreset.Original => Text("OriginalHint"),
            VoicePreset.Natural => Text("NaturalHint"),
            VoicePreset.PoorMic => Text("PoorHint"),
            VoicePreset.Studio => Text("WarmHint"),
            _ => Text("CustomHint")
        };
    }

    private void EnhancementPage()
    {
        bool back = Button(16, 94, 42, 30, "<");
        bool next = Button(446, 94, 42, 30, ">");
        int direction = back ? -1 : next ? 1 : 0;
        if (direction != 0) {
            int index = System.Array.IndexOf(ProfileOrder, prefs.Profile);
            int length = ProfileOrder.Length - (prefs.Calibrated.HasValue ? 0 : 1);
            prefs.Profile = ProfileOrder[(index + direction + length) % length];
            Changed();
        }

        string name = prefs.Profile switch {
            VoicePreset.Calibrated => Text("Personal") + " • " + StudioName(prefs.Effects.Studio),
            VoicePreset.Original => Text("Original"),
            VoicePreset.Natural => Text("Natural"),
            VoicePreset.PoorMic => Text("PoorMic"),
            VoicePreset.StudioAI => Text("StudioVoice"),
            VoicePreset.Studio => Text("Warm"),
            _ => Text("Custom")
        };
        Label(Text("Profile") + "   " + name, x + W / 2, y + 109, Mint, 0.95f, 370, 0.5f);

        bool studio = prefs.Profile == VoicePreset.StudioAI;
        if (studio) {
            var selected = StudioModeButtons(prefs.StudioLevel);
            if (selected != prefs.StudioLevel) {
                prefs.StudioLevel = selected;
                Changed();
            }
        }

        int top = studio ? 162 : 131;
        int height = studio ? 26 : 34;
        var fx = prefs.Effects;
        bool Toggle(int slot, string label, bool on) =>
            Button(16 + slot % 3 * 159, top + slot / 3 * (height + 4), 154, height, label + (on ? "  " + Text("On") : "  " + Text("Off")), on);
        string noiseName = NoiseLabel(fx.Noise);
        if (fx.Noise != NoiseMode.Deep) noiseName = Text("Denoiser") + "  " + noiseName;
        if (Button(16, top, 154, height, noiseName + "  >", fx.Noise != NoiseMode.Off))
            fx = fx with { Noise = NextNoise(fx.Noise) };
        if (Toggle(1, Text("Equalizer"), fx.Equalizer))
            fx = fx with { Equalizer = !fx.Equalizer };
        if (Toggle(2, Text("Compressor"), fx.Compressor))
            fx = fx with { Compressor = !fx.Compressor };

        if (Toggle(3, Text("Room"), fx.RoomCorrection))
            fx = fx with { RoomCorrection = !fx.RoomCorrection };

        if (Toggle(4, Text("Declipper"), fx.Declip))
            fx = fx with { Declip = !fx.Declip };
        if (Toggle(5, Text("Dereverb"), fx.Dereverb))
            fx = fx with { Dereverb = !fx.Dereverb };

        int sliders = studio ? 217 : 201;
        int spacing = studio ? 28 : 32;
        string db = " " + Text("Db");
        int bass = Slider(sliders, "eqLow", Text("Bass"), fx.Bass, -9, 9, db);
        int mid = Slider(sliders + spacing, "eqMid", Text("Mid"), fx.Mid, -9, 9, db);
        int high = Slider(sliders + 2 * spacing, "eqHigh", Text("Treble"), fx.Treble, -9, 9, db);
        int threshold = Slider(sliders + 3 * spacing, "compThreshold", Text("Threshold"), fx.Threshold, -36, -6, db);
        int ratio = Slider(sliders + 4 * spacing, "compRatio", Text("Ratio"), fx.Ratio, 2, 8, " : 1");
        fx = fx with {
            Equalizer = fx.Equalizer || bass != fx.Bass || mid != fx.Mid || high != fx.Treble,
            Compressor = fx.Compressor || threshold != fx.Threshold || ratio != fx.Ratio,
            Bass = bass, Mid = mid, Treble = high, Threshold = threshold, Ratio = ratio
        };
        if (fx != prefs.Effects) {
            prefs.Customize(fx);
            Changed();
        }
        TestMicrophone(362);
    }

    private static string StudioName(StudioMode mode) => mode switch {
        StudioMode.Maximum => Text("Maximum"),
        StudioMode.Balanced => Text("Balanced"),
        _ => Text("Light")
    };

    private StudioMode StudioModeButtons(StudioMode active)
    {
        Label(Text("Studio"), x + 18, y + 143, Mint, 0.82f, 91);
        void Mode(int left, int width, StudioMode mode)
        {
            if (Button(left, 129, width, 28, StudioName(mode), active == mode, 0.79f))
                active = mode;
        }
        Mode(114, 84, StudioMode.Light);
        Mode(203, 151, StudioMode.Balanced);
        Mode(359, 129, StudioMode.Maximum);
        return active;
    }
}
