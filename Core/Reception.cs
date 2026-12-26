using System;

namespace ResonanceVoice.Core;

internal readonly record struct ReceptionReport(int Slot, byte Severity, long Time);

// One window per remote decoder. Capture ticks advance even while the gate is
// closed, so we only compare intervals inside a continuous run of 20 ms frames.
internal sealed class ReceptionWindow
{
    private int arrived = -1, played = -1;
    private long start, lastArrival, lastPlayout;
    private int samples, late, starved, dropped, deep;

    internal void Reset()
    {
        arrived = played = -1;
        Restart(0);
    }

    private void Restart(long now)
    {
        start = now;
        samples = late = starved = dropped = deep = 0;
    }

    internal bool Continues(int tick) => arrived >= 0 && tick == ((arrived + 1) & 255);

    internal int Arrive(int tick, long now, int queued)
    {
        if (arrived < 0) Restart(now);
        else if (Continues(tick)) {
            samples++;
            // Allow for game tick batching and timer granularity.
            long gap = now - lastArrival;
            if (gap >= 55) late += gap >= 400 ? 5 : gap >= 100 ? 2 : 1;
            if (queued >= 5) deep++;
        }
        arrived = tick;
        lastArrival = now;
        if (now - start < 1000) return -1;

        int result = -1;
        if (samples >= 15) {
            // Avoid counting one stall as three independent problems.
            int pressure = Math.Max(late, Math.Max(starved, 2 * dropped));
            int percent = 100 * pressure / samples;
            result = pressure < 2 || percent < 4 ? 0 :
                percent >= 25 ? 4 : percent >= 15 ? 3 : percent >= 8 ? 2 : 1;
            // A nearly full but stable queue alone warrants only a mild limit.
            if (deep * 4 >= samples) result = Math.Max(1, result);
        }
        Restart(now);
        return result;
    }

    internal void Played(int tick, long due)
    {
        // Include the PCM still queued on the output device. Empty polls while
        // waiting for the next utterance are not playback underruns.
        if (played >= 0 && tick == ((played + 1) & 255) && due - lastPlayout > 40)
            starved++;
        played = tick;
        lastPlayout = due;
    }

    internal void Dropped() => dropped++;
}

// One table per active sender, one independent decision per actual listener.
internal sealed class ReceptionPlan
{
    private struct Entry
    {
        internal long Delivery, Report;
        internal int Frames, Stable;
        internal Quality Last, Tier;
    }

    private const int FreshMs = 2500;
    private readonly Entry[] entries;
    internal ReceptionPlan(int slots) => entries = new Entry[slots];
    internal void Forget(int slot) => entries[slot] = default;

    internal void Delivered(int slot, long now)
    {
        ref var e = ref entries[slot];
        if (now - e.Delivery > FreshMs) e = default;
        e.Delivery = now;
        e.Frames = Math.Min(10, e.Frames + 1);
    }

    internal void Report(int slot, byte level, long now)
    {
        ref var e = ref entries[slot];
        if (level > 4 || e.Frames < 10 || now - e.Delivery > FreshMs ||
            (e.Report != 0 && now - e.Report < 750)) return;
        if (e.Report == 0 || now - e.Report > FreshMs) {
            e.Last = e.Tier = Quality.Primary;
            e.Stable = 0;
        }

        // Larger enum values are lower rates. Confirm a downgrade in two
        // successive reports. Recover one step after eight better reports.
        Quality desired = level switch { 0 => Quality.Primary, <= 2 => Quality.Medium, _ => Quality.Low };
        if (desired > e.Tier && e.Last > e.Tier)
            e.Tier = desired < e.Last ? desired : e.Last;
        if (desired >= e.Tier) e.Stable = 0;
        else if (++e.Stable >= 8) {
            e.Tier = e.Tier == Quality.Low ? Quality.Medium : Quality.Primary;
            e.Stable = 0;
        }
        e.Last = desired;
        e.Report = now;
        e.Frames = 0;
    }

    internal Quality For(int slot, long now)
    {
        ref var e = ref entries[slot];
        return e.Report != 0 && now - e.Report <= FreshMs ? e.Tier : Quality.Primary;
    }

    // Only a bit mask is sent to the speaker. Never disclose listener identities.
    internal Quality Requested(long now)
    {
        Quality mask = 0;
        for (int i = 0; i < entries.Length; i++) {
            long last = entries[i].Delivery;
            if (last != 0 && now - last <= 1200) mask |= For(i, now);
        }
        return mask == 0 ? Quality.Primary : mask;
    }
}
