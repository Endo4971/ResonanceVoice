using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

// Probe the same ordered game connection used by Opus. Retransmissions and
// queueing show up as extra round-trip time, not a measured packet-loss rate.
internal sealed class AdaptiveBitrate
{
    private const int Interval = 1000, Timeout = 1500;
    private readonly int[] samples = new int[30];
    private int cursor, count, sequence, pending, stable;
    private int previous = HighBitrate, older = HighBitrate;
    private long sent, next;
    private bool running, allowHigh;
    private Quality requested = Quality.Primary;
    private int requestedRoute;
    private long expires;

    internal Quality Request(int route, long now) =>
        running && route >= Nearby && route == requestedRoute && now < expires ? requested : Quality.Primary;
    internal int RateKbps { get; private set; } = StandardBitrate;

    internal void Reset()
    {
        running = false;
        expires = 0;
        cursor = count = stable = pending = 0;
        previous = older = HighBitrate;
        RateKbps = StandardBitrate;
        next = 0;
        // Sequence survives resets so delayed replies cannot match a new probe.
    }

    internal int Poll(long now, bool enabled, bool high)
    {
        if (!enabled) {
            if (running) Reset();
            return 0;
        }
        running = true;
        if (allowHigh != high) stable = 0;
        allowHigh = high;
        if (!high && RateKbps > StandardBitrate) RateKbps = StandardBitrate;
        if (pending != 0) {
            if (now - sent < Timeout) return 0;
            Observe(Timeout);
            pending = 0;
        }
        if (now < next) return 0;
        sent = now;
        next = now + Interval;
        sequence = sequence == int.MaxValue ? 1 : sequence + 1;
        return pending = sequence;
    }

    internal void Reply(int token, long now) => ReplyWithPlan(token, now, Nearby, Quality.Primary);

    internal void ReplyWithPlan(int token, long now, int route, Quality mask)
    {
        if (pending == 0 || pending != token || now < sent) return;
        pending = 0;
        requestedRoute = route;
        requested = mask != 0 && (mask & ~Quality.All) == 0 ? mask : Quality.Primary;
        expires = now + 2500;
        Observe((int)Math.Min(Timeout, now - sent));
    }

    private void Observe(int rtt)
    {
        samples[cursor] = rtt;
        cursor = (cursor + 1) % samples.Length;
        count = Math.Min(samples.Length, count + 1);
        int baseline = rtt;
        for (int i = 0; i < count; i++) baseline = Math.Min(baseline, samples[i]);
        int extra = rtt - baseline;
        int target = rtt >= 850 || extra >= 450 ? 32 :
                     rtt >= 500 || extra >= 230 ? 48 :
                     rtt >= 320 || extra >= 120 ? 64 :
                     rtt >= 200 || extra >= 60 ? 96 :
                     !allowHigh || rtt >= 120 || extra >= 35 ? StandardBitrate : HighBitrate;

        // Two bad readings out of three confirm a drop. Recover only one
        // step at a time after eight consecutive readings with headroom.
        int confirmed = Math.Max(target, Math.Min(previous, older));
        if (confirmed < RateKbps) {
            RateKbps = confirmed;
            stable = 0;
        }
        else if (target <= RateKbps) stable = 0;
        else if (++stable >= 8) {
            RateKbps = NextBitrate(RateKbps, allowHigh);
            stable = 0;
        }
        older = previous;
        previous = target;
    }
}
