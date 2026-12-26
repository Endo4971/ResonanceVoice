using System;

namespace ResonanceVoice.Core;

// One local clock per remote slot. A capture tick is available with Auto bitrate
// only. Manual rates can confirm a long network gap by the burst that follows.
internal sealed class PlayoutDelay
{
    internal const int BlockMs = VoiceRules.Samples * 1000 / VoiceRules.Rate;
    internal const int FixedMs = 80;
    private static readonly int[] Steps = { 20, 40, 60, 100, 160, 200 };
    private int level, windowPeak, steady, lastTick = -1;
    private long last, nominal, possibleGap;
    private bool tracking;
    internal int TargetMs => Steps[level];
    // A burst can confirm the first late packet only after it is queued.
    // Credit the time already spent in transit when priming that batch.
    internal long StartAt(long first, int count, int target) =>
        Math.Min(first, nominal - (count - 1) * BlockMs) + target;

    internal void BreakStream()
    {
        tracking = false;
        possibleGap = 0;
    }

    // Return the estimated arrival without jitter. Re-anchor on pauses.
    internal long Arrive(int tick, long now, bool starved)
    {
        long gap = now - last;
        if (gap > 30000 || gap < 0)
            level = windowPeak = steady = 0;
        bool tagged = tick >= 0 && lastTick >= 0;
        bool continuous = tracking && gap is >= 0 and < 400 &&
            (tagged ? tick == ((lastTick + 1) & 255) : gap <= 60);
        if (continuous) {
            int burstLate = 0;
            if (!tagged && possibleGap != 0 && gap <= 8) {
                burstLate = (int)(last - possibleGap);
                nominal = possibleGap;
            }
            nominal = Math.Min(now, nominal + BlockMs);
            int late = Math.Max(burstLate, (int)(now - nominal));
            // Ignore normal batching at 60 fps. Leave nearly one block of
            // margin above actual spikes for the next audio callback.
            int needed = starved ? 1 : 0;
            if (late >= 18)
                while (needed < Steps.Length - 1 && Steps[needed] < late + 16) needed++;
            Observe(needed);
            if (late > 220) nominal = now;
            possibleGap = 0;
        }
        else {
            possibleGap = tracking && !tagged && gap is > 60 and < 260 ? nominal + BlockMs : 0;
            nominal = now;
        }
        last = now;
        lastTick = tick;
        tracking = true;
        return nominal;
    }

    private void Observe(int needed)
    {
        windowPeak = Math.Max(windowPeak, needed);
        if (needed > level) {
            level = needed;
            steady = windowPeak = 0;
        }
        else if (++steady >= 100) {
            // A two-second window can release at most one step. No decay on
            // idle polls, and no downgrades below the recent peak.
            if (level > windowPeak) level--;
            steady = windowPeak = 0;
        }
    }
}
