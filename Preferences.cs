using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Terraria;
using ResonanceVoice.Core;

namespace ResonanceVoice;

internal enum BadgeStyle { Popup, Persistent, Off }

// Transmission always starts in proximity mode.
internal sealed class Preferences
{
    public bool VoiceConsent;
    public int Channel = 1;
    public bool Listening = true;
    public bool HoldRadio;
    internal const int MaxRadioReleaseTenths = 30;
    public int RadioReleaseTenths = 10;
    public bool Muted;
    public int Input = 125;
    public int LocalVolume = 200;
    public int RadioVolume = 190;
    public int Threshold = -48;
    public bool Leveling = true;
    public bool NoiseSuppression = true; // Legacy preference for migration.
    public VoicePreset Profile = VoicePreset.Natural;
    public StudioMode StudioLevel = StudioMode.Balanced;
    public VoiceEffects? Calibrated;
    public VoiceEffects Custom = VoiceEffects.Preset(VoicePreset.Natural);
    [System.Text.Json.Serialization.JsonIgnore]
    public VoiceEffects Effects => Profile switch {
        VoicePreset.Calibrated when Calibrated.HasValue => Calibrated.Value,
        VoicePreset.Custom => Custom,
        VoicePreset.StudioAI => VoiceEffects.StudioPreset(StudioLevel),
        _ => VoiceEffects.Preset(Profile)
    };

    public void Customize(VoiceEffects effects)
    {
        Custom = effects.Validated();
        Profile = VoicePreset.Custom;
    }
    public bool EchoCancellation = true;
    public int Bitrate = VoiceRules.AutoBitrate;
    public string Mic = "", Speakers = "";
    public bool Hud = true;
    public BadgeStyle OwnBadges = BadgeStyle.Popup;
    public BadgeStyle OtherBadges = BadgeStyle.Persistent;

    // Deserialize 0.1.35 choices without writing the obsolete keys back.
    public bool AlwaysShowOwnBadges { set => OwnBadges = value ? BadgeStyle.Persistent : BadgeStyle.Popup; }
    public bool AlwaysShowOtherBadges { set => OtherBadges = value ? BadgeStyle.Persistent : BadgeStyle.Popup; }

    public bool ShowWaves = true;
    public bool ShowBoxWaves = true;
    public int BoxWaveTransparency = 70;
    public bool AnimateMouth = true;
    public int WaveTransparency = 50;
    public int OwnBadgeTransparency;
    public int OtherBadgeTransparency = 20;

    internal float BadgeOpacity(bool self) =>
        (100 - (self ? OwnBadgeTransparency : OtherBadgeTransparency)) / 100f;
    public bool DuckMusic = true;
    public bool DetectSpeech = true;
    public bool MuteNoise = false;
    public bool AdaptiveBuffer = true;
    public bool DuckOwnVoice = false;
    public int MusicDuringSpeech = 10;
    public int EffectsDuringSpeech = 10;
    public int AmbientDuringSpeech = 10;
    public Dictionary<string, int> Players = new();
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true, WriteIndented = true };
    private static string FilePath => Path.Combine(Main.SavePath, "ResonanceVoice", "settings.json");

    public int PlayerLevel(string name) => Math.Clamp(Players.GetValueOrDefault(name, 100), 0, 300);

    // Stage a reset on a copy so a failed save leaves the live controls intact.
    internal Preferences WithSectionDefaults(int page)
    {
        var result = (Preferences)MemberwiseClone();
        var defaults = new Preferences();
        switch (page) {
            case 0: // Radio
                result.Channel = defaults.Channel;
                result.Listening = defaults.Listening;
                result.HoldRadio = defaults.HoldRadio;
                result.RadioReleaseTenths = defaults.RadioReleaseTenths;
                result.Muted = defaults.Muted;
                result.Hud = defaults.Hud;
                result.OwnBadges = defaults.OwnBadges;
                result.OtherBadges = defaults.OtherBadges;
                result.Input = defaults.Input;
                result.LocalVolume = defaults.LocalVolume;
                result.RadioVolume = defaults.RadioVolume;
                result.ShowWaves = defaults.ShowWaves;
                result.ShowBoxWaves = defaults.ShowBoxWaves;
                result.BoxWaveTransparency = defaults.BoxWaveTransparency;
                result.AnimateMouth = defaults.AnimateMouth;
                result.WaveTransparency = defaults.WaveTransparency;
                result.OwnBadgeTransparency = defaults.OwnBadgeTransparency;
                result.OtherBadgeTransparency = defaults.OtherBadgeTransparency;
                break;
            case 1: // Audio. The denoiser is stored with the voice profile.
                result.Input = defaults.Input;
                result.Threshold = defaults.Threshold;
                result.Leveling = defaults.Leveling;
                result.Bitrate = defaults.Bitrate;
                result.EchoCancellation = defaults.EchoCancellation;
                result.Mic = defaults.Mic;
                result.Speakers = defaults.Speakers;
                break;
            case 2: // Players
                result.Players = defaults.Players;
                break;
            case 3: // Ducking
                result.DuckMusic = defaults.DuckMusic;
                result.DetectSpeech = defaults.DetectSpeech;
                result.MuteNoise = defaults.MuteNoise;
                result.AdaptiveBuffer = defaults.AdaptiveBuffer;
                result.DuckOwnVoice = defaults.DuckOwnVoice;
                result.MusicDuringSpeech = defaults.MusicDuringSpeech;
                result.EffectsDuringSpeech = defaults.EffectsDuringSpeech;
                result.AmbientDuringSpeech = defaults.AmbientDuringSpeech;
                break;
            case 4: // Voice enhancement
                result.Profile = defaults.Profile;
                result.StudioLevel = defaults.StudioLevel;
                result.Custom = defaults.Custom;
                result.Calibrated = defaults.Calibrated;
                result.NoiseSuppression = defaults.NoiseSuppression;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(page));
        }
        return result;
    }

    internal Preferences WithCalibration(MicCalibration session)
    {
        var result = (Preferences)MemberwiseClone();
        result.Calibrated = session.Effects.Validated();
        result.Profile = VoicePreset.Calibrated;
        result.Input = session.Input;
        result.Threshold = session.Gate;
        result.Leveling = false;
        return result;
    }

    internal static Preferences Read(ResonanceVoice mod)
    {
        try {
            if (!File.Exists(FilePath))
                return new();
            string json = File.ReadAllText(FilePath);
            var p = JsonSerializer.Deserialize<Preferences>(json, Options) ?? new();
            // Old profile 5 used DeepFilterNet. Preserve the selected denoiser
            // without overwriting the user's separately saved Custom effects.
            if ((int)p.Profile == 5) {
                p.Profile = VoicePreset.StudioAI;
                p.StudioLevel = StudioMode.Balanced;
            }
            if (!Enum.IsDefined(p.StudioLevel) || p.StudioLevel == StudioMode.Off)
                p.StudioLevel = StudioMode.Balanced;
            if (!Enum.IsDefined(p.Profile)) p.Profile = VoicePreset.Natural;
            p.Custom = p.Custom.Validated();
            p.Calibrated = p.Calibrated?.Validated();
            if (p.Profile == VoicePreset.Calibrated && !p.Calibrated.HasValue)
                p.Profile = VoicePreset.Natural;
            if (!p.NoiseSuppression && !json.Contains("\"Profile\""))
                p.Customize(p.Effects with { Noise = NoiseMode.Off });
            if (!Enum.IsDefined(p.OwnBadges)) p.OwnBadges = BadgeStyle.Popup;
            if (!Enum.IsDefined(p.OtherBadges)) p.OtherBadges = BadgeStyle.Persistent;
            p.Channel = Math.Clamp(p.Channel, 0, Core.VoiceRules.MaxChannel);
            p.RadioReleaseTenths = Math.Clamp(p.RadioReleaseTenths, 0, MaxRadioReleaseTenths);
            p.WaveTransparency = Math.Clamp(p.WaveTransparency, 0, 100);
            // Preserve the previous appearance once when loading pre-0.1.56 settings.
            if (!json.Contains("\"ShowBoxWaves\"")) p.ShowBoxWaves = p.ShowWaves;
            p.BoxWaveTransparency = json.Contains("\"BoxWaveTransparency\"")
                ? Math.Clamp(p.BoxWaveTransparency, 0, 100)
                : 100 - (int)MathF.Round((100 - p.WaveTransparency) * 0.6f);
            p.OwnBadgeTransparency = Math.Clamp(p.OwnBadgeTransparency, 0, 100);
            p.OtherBadgeTransparency = Math.Clamp(p.OtherBadgeTransparency, 0, 100);
            p.Input = Math.Clamp(p.Input, 0, 400);
            p.LocalVolume = Math.Clamp(p.LocalVolume, 0, 400);
            p.RadioVolume = Math.Clamp(p.RadioVolume, 0, 400);
            p.Threshold = Math.Clamp(p.Threshold, -70, -25);
            if (p.Bitrate != VoiceRules.AutoBitrate)
                p.Bitrate = VoiceRules.EffectiveBitrate(p.Bitrate, allowHigh: true);
            p.MusicDuringSpeech = p.DuckMusic ? Math.Clamp(p.MusicDuringSpeech, 0, 100) : 100;
            p.EffectsDuringSpeech = Math.Clamp(p.EffectsDuringSpeech, 0, 100);
            p.AmbientDuringSpeech = Math.Clamp(p.AmbientDuringSpeech, 0, 100);
            p.Players ??= new();
            p.Mic ??= "";
            p.Speakers ??= "";
            return p;
        }
        catch (Exception ex) {
            mod.Logger.Warn("Cannot load voice settings", ex);
            return new();
        }
    }

    internal bool Save(ResonanceVoice mod)
    {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this, Options));
            File.Move(FilePath + ".tmp", FilePath, true);
            return true;
        }
        catch (Exception ex) {
            mod.Logger.Warn("Cannot save voice settings", ex);
            return false;
        }
    }
}
