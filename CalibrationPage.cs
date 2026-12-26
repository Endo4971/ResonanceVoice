using System;
using Microsoft.Xna.Framework;
using ResonanceVoice.Core;

namespace ResonanceVoice;

public sealed partial class VoiceSystem
{
    private MicCalibration calibration;
    private long resumeVoiceAt;
    private bool calibrationSaveError;

    private MicCalibration NewCalibration()
    {
        calibrationSaveError = false;
        return new MicCalibration(calibration?.Mode ?? prefs.Effects.Studio);
    }

    private void StartCalibration(MicCalibration c)
    {
        if (c.Mode != StudioMode.Light)
            NativeSetup.PrepareDeep(Plugin);
        if (c.Mode == StudioMode.Maximum)
            NativeSetup.PrepareNova(Plugin);
        c.Stage = CalibrationStage.Loading;
    }

    private void CloseCalibration()
    {
        calibration = null;
        resumeVoiceAt = Environment.TickCount64 + 350;
    }

    private void CalibrationPage()
    {
        var c = calibration;
        int center = x + W / 2;
        void Line(string message, int top, Color color, float scale = 0.87f) =>
            Label(message, center, y + top, color, scale, W - 44, 0.5f);
        void Progress(int top, float fraction)
        {
            Tile(x + 28, y + top, W - 56, 8, Face);
            Box(x + 28, y + top + 1, (int)((W - 56) * Math.Clamp(fraction, 0, 1)), 6, Mint);
        }
        var stage = c.Stage;
        if (stage == CalibrationStage.Ready)
            Line(Text("Calibration"), 72, Mint, 1.05f);
        else
            Label(Text("Studio") + " • " + StudioName(c.Mode), center, y + 72, Mint, 1.02f, W - 44, 0.5f);
        Line(Text("Paused"), 99, Dim, 0.78f);
        if (stage == CalibrationStage.Ready) {
            c.Mode = StudioModeButtons(c.Mode);
            string models = c.Mode switch {
                StudioMode.Maximum => "DeepFilterNet 3 + NovaSR",
                StudioMode.Balanced => "DeepFilterNet 3",
                _ => RnNoise.LibraryPath != null ? "RNNoise" : Text("BasicNoise")
            };
            Label(models, center, y + 177, Dim, 0.81f, W - 44, 0.5f);
            Tile(x + 16, y + 196, W - 32, 52, new Color(59, 45, 34));
            Line(Text("CalibrationWarning"), 210, Amber);
            Line(Text("LightTip"), 232, Light, 0.78f);
            Line(Text("QuietTip"), 271, Light);
            Line(Text("ReadTip"), 297, Light);
            Line(Text("Resume"), 325, Dim, 0.8f);
            if (Button(256, 352, 232, 38, Text("Start"), true))
                StartCalibration(c);
        }
        else if (stage == CalibrationStage.Loading) {
            Line(Text("Loading"), 175, Mint, 1f);
            Line(Text("SilenceStart"), 221, Light);
            bool loading = (c.Mode != StudioMode.Light && NativeSetup.DeepLoading) ||
                (c.Mode == StudioMode.Maximum && NativeSetup.NovaLoading);
            if (!loading)
                c.Stage = c.ModelFailed ? CalibrationStage.ModelError : CalibrationStage.Capture;
        }
        else if (stage == CalibrationStage.Analyze) {
            Line(Text("Compare"), 165, Mint, 1f);
            Line(Text("Recorded"), 201, Light);
            Progress(250, c.Analyzed / (float)MicCalibration.TotalFrames);
            Line(Text("Adjusting"), 293, Dim);
        }
        else if (stage == CalibrationStage.Capture) {
            int frames = c.Count;
            bool quiet = frames < MicCalibration.QuietFrames;
            int remaining = ((quiet ? MicCalibration.QuietFrames : MicCalibration.TotalFrames) - frames + 49) / 50;
            if (quiet) {
                Line(Text("QuietTime", remaining), 180, Amber, 1.15f);
                Line(Text("Measuring"), 228, Light);
            }
            else {
                Line(Text("ReadTime", remaining), 142, Mint, 1f);
                Line(Text("PassageOne"), 181, Light);
                Line(Text("PassageTwo"), 207, Light);
                Line(Text("PassageThree"), 233, Light);
                Line(Text("PassageFour"), 259, Light);
                Line(Text("Repeat"), 291, Dim, 0.78f);
            }
            Progress(318, frames / (float)MicCalibration.TotalFrames);
        }
        else if (stage == CalibrationStage.Result) {
            var fx = c.Effects;
            string Flag(bool value) => value ? Text("Enabled") : Text("Disabled");
            Line(Text("NoiseResult", c.Background, c.CleanBackground, c.Speech, c.CleanSpeech), 131, Light);
            Line(Text("GainResult", c.Input, c.Gate, NoiseLabel(fx.Noise)), 157, Mint);
            Line(Text("EffectsResult", Flag(fx.Declip), Flag(fx.Dereverb)), 182, Light);
            Line(Text("EqualizerResult", fx.Bass, fx.Mid, fx.Treble), 207, Light, 0.79f);
            if (calibrationSaveError)
                Line(Text("RetrySave"), 234, Coral);
            else if (c.Overloaded)
                Line(Text("Clipping"), 234, Amber, 0.79f);
            else
                Line(Text("CompareTip"), 234, Dim, 0.8f);

            void Preview(int left, Audition mode, string name)
            {
                bool active = c.Request == mode;
                if (Button(left, 257, 232, 34, active ? Text("Stop") : name, active))
                    c.Request = active ? Audition.Stop : mode;
            }
            Preview(16, Audition.Before, Text("Before"));
            Preview(256, Audition.After, Text("After"));
            Progress(300, c.Played / (float)(MicCalibration.TotalFrames - MicCalibration.QuietFrames));
            if (c.Mode == StudioMode.Maximum)
                Line(Text("CpuWarning"), 327, Amber, 0.8f);
            if (Button(16, 352, 147, 38, Text("Cancel"))) CloseCalibration();
            if (Button(170, 352, 157, 38, Text("Retry"))) calibration = NewCalibration();
            if (Button(334, 352, 154, 38, Text("Apply"), true) && c.Stage == CalibrationStage.Result && !c.ModelFailed) {
                var updated = prefs.WithCalibration(c);
                if (updated.Save(Plugin)) {
                    prefs = updated;
                    saveAt = 0;
                    CloseCalibration();
                    page = 4;
                    Notify(Text("Saved"));
                }
                else calibrationSaveError = true;
            }
            Line(Text("ReplaceProfile"), 419, Dim, 0.76f);
            return;
        }
        else {
            if (stage == CalibrationStage.ModelError) {
                Line(Text("ModelError"), 170, Coral);
                Line(Text("ChooseLight"), 218, Light);
                Line(Text("NoChanges"), 250, Dim);
            }
            else if (stage == CalibrationStage.DeviceError) {
                Line(Text("Failed"), 170, Coral);
                Line(Text("CheckAudio"), 218, Light);
            }
            else {
                Line(Text("TooQuiet"), 170, Amber);
                Line(Text("MoveCloser"), 218, Light);
                Line(Text("StaySilent"), 250, Dim);
            }
            if (Button(256, 352, 232, 38, Text("Retry"), true)) calibration = NewCalibration();
        }
        if (Button(16, 352, 232, 38, Text("Cancel"))) CloseCalibration();
        Line(Text("Discard"), 419, Dim, 0.77f);
    }
}
