using System;

namespace ResonanceVoice.Core;

// Three jaw heights with a fixed upper lip. Keep brief peaks
// visible, but always close on silence, even if no more packets arrive.
internal struct SpeechMouth
{
    private long smallUntil, mediumUntil, wideUntil;
    private long waveStart, waveUntil;
    private const int WaveHoldMs = 250;
    private const int StepMs = 110, CycleMs = StepMs * 3;
    public bool Radio { get; private set; }

    public void CloseJaw() => smallUntil = mediumUntil = wideUntil = 0;

    public void Hear(byte level, long now, bool radio = false)
    {
        if (level == 0) return;
        // Bridge brief gaps without restarting the pulse. Stop only after
        // the outer arc completes, independently of the jaw animation.
        if (now >= waveUntil)
            waveStart = now;
        long cycles = (now - waveStart + WaveHoldMs + CycleMs - 1) / CycleMs;
        waveUntil = waveStart + cycles * CycleMs;
        Radio = radio;
        smallUntil = now + 125;
        if (level >= 2) mediumUntil = now + 80;
        if (level >= 3) wideUntil = now + 45;
    }

    public readonly int Pose(long now) =>
        now < wideUntil ? 3 : now < mediumUntil ? 2 : now < smallUntil ? 1 : 0;

    public readonly int Wave(long now) =>
        now < waveStart || now >= waveUntil ? -1 : (int)((now - waveStart) / StepMs % 3);

    public static byte Level(float peak) =>
        peak < 0.009f ? (byte)0 : peak < 0.08f ? (byte)1 : peak < 0.24f ? (byte)2 : (byte)3;
}
