using System;
using System.IO;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria.DataStructures;
using Microsoft.Xna.Framework.Input;
using ResonanceVoice.Core;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice;

public sealed class ResonanceVoice : Mod
{
    internal ModKeybind Panel, Transmitter, Headset, Microphone;
    private readonly Listener[] listeners = new Listener[Main.maxPlayers];

    public override void Load()
    {
        Panel = KeybindLoader.RegisterKeybind(this, "Panel", Keys.V);
        Transmitter = KeybindLoader.RegisterKeybind(this, "Transmitter", Keys.LeftAlt);
        Headset = KeybindLoader.RegisterKeybind(this, "Headset", Keys.RightAlt);
        Microphone = KeybindLoader.RegisterKeybind(this, "Microphone", Keys.OemComma);
    }

    internal void StopTransmission(int slot)
    {
        if ((uint)slot >= listeners.Length || listeners[slot] is not Listener sender) return;
        sender.RadioHeldUntil = 0;
        sender.Plan = null;
        sender.NextStatus = 0;
    }

    internal void Forget(int slot)
    {
        if ((uint)slot >= listeners.Length) return;
        listeners[slot] = null;
        foreach (var source in listeners) source?.Plan?.Forget(slot);
    }
    internal void ResetListeners()
    {
        Array.Clear(listeners);
        pulseTimes.Clear();
        boxes.Clear();
        microphones.Clear();
        transmissions.Clear();
        audienceChannel = 0;
        nextAudience = 0;
    }

    private readonly byte[] channelSizes = new byte[MaxChannel + 1];
    private long nextAudience;
    private readonly int[] poweredBoxes = new int[Broadcast + 1];
    private int audienceChannel, audienceSize, audienceBoxes;

    internal int BoxesFor(int channel) => channel == audienceChannel ? audienceBoxes : -1;

    internal int AudienceFor(int channel) => channel == audienceChannel ? audienceSize : -1;

    // One server snapshot for all channels, independent of the voice frame rate.
    internal void UpdateAudience(long now)
    {
        var rules = VoiceServerConfig.Instance;
        if (!rules.AllowRadio || now < nextAudience) return;
        nextAudience = now + 300;
        Array.Clear(channelSizes);
        Array.Clear(poweredBoxes);
        foreach (var box in boxes) {
            int tuned = RadioRoute(box.Channel);
            if (!box.HasOutput || !rules.AllowsRoute(tuned) ||
                ReceiverEntity.At(box.Position.X, box.Position.Y) != box ||
                !box.IsTileValidForEntity(box.Position.X, box.Position.Y)) continue;
            poweredBoxes[Broadcast]++;
            if (tuned != Broadcast) poweredBoxes[tuned]++;
        }
        int total = 0;
        foreach (var p in Main.ActivePlayers) {
            int id = p.whoAmI;
            int rx = listeners[id]?.Receiver ?? 0;
            if (Netplay.Clients[id].State != 10 || rx == 0 || !rules.AllowsRoute(rx)) continue;
            if (rx != Broadcast) channelSizes[rx]++;
            total++;
        }
        foreach (var p in Main.ActivePlayers) {
            int id = p.whoAmI;
            var client = listeners[id];
            int channel = client?.Selected ?? 0;
            if (channel == 0 || Netplay.Clients[id].State != 10 || !rules.AllowsRoute(channel)) continue;
            int audience = channel == Broadcast ? total : channelSizes[channel];
            int devices = poweredBoxes[channel];
            if (audience == client.LastAudience && devices == client.LastBoxes) continue;
            using var packet = GetPacket();
            packet.Write((byte)Message.Audience);
            packet.Write((ushort)channel);
            packet.Write((byte)audience);
            packet.Write(devices);
            packet.Send(id);
            client.LastAudience = audience;
            client.LastBoxes = devices;
        }
    }

    // Config changes reach the server and every client, including clients
    // that already have a channel or a cached player status.
    internal void ClearRadioState()
    {
        audienceChannel = 0;
        foreach (var client in listeners) {
            if (client == null) continue;
            client.RadioHeldUntil = 0;
            client.Selected = client.Receiver = 0;
            client.LastAudience = -1;
            client.Status &= VoiceStatus.Muted;
            client.NextStatus = 0;
        }
    }

    private static VoiceStatus AllowedStatus(byte value) =>
        VoiceServerConfig.Instance.AllowRadio ? (VoiceStatus)value : (VoiceStatus)value & VoiceStatus.Muted;

    private static bool AllowedBadge(byte code) => code <= (byte)Badge.MutedRadio &&
        (VoiceServerConfig.Instance.AllowRadio || (Badge)code is Badge.Voice or Badge.MutedVoice);

    internal VoiceStatus? StatusFor(int slot) => listeners[slot]?.Status;

    internal void SendProbe(int token)
    {
        using var packet = GetPacket();
        packet.Write((byte)Message.Probe);
        packet.Write(token);
        packet.Send();
    }

    internal void SendStatus(VoiceStatus status, int source = -1, int target = -1)
    {
        using var packet = GetPacket();
        packet.Write((byte)Message.Status);
        if (source >= 0)
            packet.Write((byte)source);
        packet.Write((byte)status);
        if (source < 0 || target >= 0)
            packet.Send(target);
        else
            foreach (var p in Main.ActivePlayers)
                if (p.whoAmI != source && Netplay.Clients[p.whoAmI].State == 10)
                    packet.Send(p.whoAmI);
    }

    private void UpdateStatus(int slot, byte value, Listener client)
    {
        long now = Environment.TickCount64;
        VoiceStatus status = AllowedStatus(value);
        if (value > 7 || !Main.player[slot].active || now < client.NextStatus || client.Status == status)
            return;
        if (client.Status == null) {
            foreach (var p in Main.ActivePlayers)
                if (p.whoAmI != slot && StatusFor(p.whoAmI) is VoiceStatus other)
                    SendStatus(other, p.whoAmI, slot);
        }
        client.NextStatus = now + 50;
        client.Status = status;
        SendStatus(status, slot);
    }

    // Bit 15 marks a selected frequency with the receiver switched off.
    internal void Tune(int receiver, int selected)
    {
        using var packet = GetPacket();
        packet.Write((byte)Message.Tune);
        if (audienceChannel != selected) audienceChannel = 0;
        packet.Write((ushort)(receiver == 0 ? selected | 0x8000 : receiver));
        packet.Send();
    }

    internal void SendBadge(Badge badge, int source = -1)
    {
        using var packet = GetPacket();
        packet.Write((byte)Message.Badge);
        if (source >= 0)
            packet.Write((byte)source);
        packet.Write((byte)badge);
        if (source < 0)
            packet.Send();
        else
            foreach (var player in Main.ActivePlayers) {
                int id = player.whoAmI;
                if (id != source && Netplay.Clients[id].State == 10)
                    packet.Send(id);
            }
    }

    internal void ClearRadioHolds()
    {
        foreach (var client in listeners)
            if (client != null) client.RadioHeldUntil = 0;
    }

    internal void SendRadioHold(bool held)
    {
        using var packet = GetPacket();
        packet.Write((byte)Message.RadioHold);
        packet.Write(held);
        packet.Send();
    }

    internal void SendReception(ReceptionReport report)
    {
        using var packet = GetPacket();
        packet.Write((byte)Message.Reception);
        packet.Write((byte)report.Slot);
        packet.Write(report.Severity);
        packet.Send();
    }

    internal void SendVoice(int route, VoiceVariants variants, byte mouth, int captureTick)
    {
        using var packet = GetPacket(variants.Bytes + 16);
        var speaker = Main.LocalPlayer;
        byte airDeficit = VoiceServerConfig.Instance.BubbleLevel > 0 && speaker.wet
            ? speaker.GetModPlayer<VoicePlayer>().UnderwaterAir : (byte)0;
        variants.Write(packet, route, mouth, captureTick, airDeficit);
        packet.Send();
    }

    public override void HandlePacket(BinaryReader reader, int whoAmI)
    {
        try {
            var type = Wire.ReadHeader(reader, out byte airDeficit);
            int captureTick = -1;
            if (type is Message.AutoVoice or Message.AutoBoxVoice) {
                captureTick = reader.ReadByte();
                type = type == Message.AutoVoice ? Message.Voice : Message.BoxVoice;
            }
            if (Main.netMode == NetmodeID.Server) {
                if ((uint)whoAmI >= Main.maxPlayers)
                    return;
                Listener client = listeners[whoAmI] ??= new Listener();
                if (type == Message.Fan) {
                    // Clients can change only their own aim. Wind still requires accepted speech.
                    byte angle = reader.ReadByte();
                    if (Main.player[whoAmI].active && Netplay.Clients[whoAmI].State == 10)
                        Main.player[whoAmI].GetModPlayer<FanPlayer>().SetAim(angle);
                    return;
                }
                if (type == Message.RadioHold) {
                    var policy = VoiceServerConfig.Instance;
                    bool held = reader.ReadByte() == 1;
                    client.RadioHeldUntil = held && policy.AllowRadio && policy.RequireRadioHold &&
                        !Main.player[whoAmI].DeadOrGhost &&
                        Main.player[whoAmI].active && Netplay.Clients[whoAmI].State == 10
                        ? Environment.TickCount64 + 1500 : 0;
                    return;
                }
                if (type == Message.Reception) {
                    int source = reader.ReadByte();
                    byte level = reader.ReadByte();
                    if (source < listeners.Length && source != whoAmI &&
                        Main.player[whoAmI].active && Netplay.Clients[whoAmI].State == 10 &&
                        Main.player[source].active && Netplay.Clients[source].State == 10)
                        listeners[source]?.Plan?.Report(whoAmI, level, Environment.TickCount64);
                    return;
                }
                if (type == Message.Probe) {
                    int token = reader.ReadInt32();
                    long now = Environment.TickCount64;
                    if (token <= 0 || now < client.NextProbe || !Main.player[whoAmI].active ||
                        Netplay.Clients[whoAmI].State != 10) return;
                    client.NextProbe = now + 500;
                    using var reply = GetPacket();
                    reply.Write((byte)Message.ProbeReply);
                    reply.Write(token);
                    reply.Write((ushort)client.FeedbackRoute);
                    reply.Write((byte)(client.Plan?.Requested(now) ?? Quality.Primary));
                    reply.Send(whoAmI);
                    return;
                }
                if (type == Message.Status) {
                    UpdateStatus(whoAmI, reader.ReadByte(), client);
                    return;
                }
                if (type == Message.Badge) {
                    byte code = reader.ReadByte();
                    long now = Environment.TickCount64;
                    if (AllowedBadge(code) && Main.player[whoAmI].active && now >= client.NextBadge) {
                        client.NextBadge = now + 60;
                        SendBadge((Badge)code, whoAmI);
                    }
                    return;
                }
                if (type == Message.TuneBox) {
                    int x = reader.ReadInt16(), y = reader.ReadInt16(), channel = reader.ReadUInt16();
                    int volume = reader.ReadByte(), radius = reader.ReadByte();
                    bool powered = reader.ReadBoolean();
                    long time = Environment.TickCount64;
                    if (time >= client.NextBoxTune && Netplay.Clients[whoAmI].State == 10) {
                        client.NextBoxTune = time + 150;
                        ReceiverEntity.At(x, y)?.Tune(Main.player[whoAmI], channel, volume, radius, powered);
                    }
                    return;
                }
                if (type == Message.Tune) {
                    int value = reader.ReadUInt16();
                    int channel = value & 0x7fff;
                    if (!VoiceServerConfig.Instance.AllowsRoute(channel)) channel = 0;
                    if (channel != client.Selected) client.LastAudience = -1;
                    client.Selected = channel;
                    client.Receiver = value == channel ? channel : 0;
                    return;
                }
                var rules = VoiceServerConfig.Instance;
                VoiceVariants variants;
                int route;
                byte mouth;
                if (type == Message.Variants) {
                    captureTick = reader.ReadByte();
                    variants = VoiceVariants.Read(reader, rules.FrameLimit, out route, out mouth);
                }
                else if (type == Message.Voice)
                    variants = new VoiceVariants(Wire.ReadAudio(reader, out route, out mouth));
                else return;
                if (!SpeakerLocation.CanTransmit(Main.player[whoAmI], route)) {
                    client.RadioHeldUntil = 0;
                    return;
                }
                if (rules.RequireRadioHold && route > Nearby && client.RadioHeldUntil <= Environment.TickCount64)
                    return;
                if (variants.Best == null || !Main.player[whoAmI].active || variants.Best.Length > rules.FrameLimit ||
                    !rules.AllowsRoute(route) || !client.TryConsume(Environment.TickCount64, rules.AllowHighBitrate))
                    return;
                if (mouth != 0 && Netplay.Clients[whoAmI].State == 10) {
                    Main.player[whoAmI].GetModPlayer<FanPlayer>().Speak();
                    MonsterHearing.Report(Main.player[whoAmI], mouth);
                }
                Relay(whoAmI, route, variants, mouth, captureTick, airDeficit);
            }
            else if (Main.netMode == NetmodeID.MultiplayerClient && type == Message.Mumble) {
                int slot = reader.ReadByte();
                byte loudness = reader.ReadByte();
                if (slot < Main.maxPlayers && loudness is >= 1 and <= 3)
                    ModContent.GetInstance<VoiceSystem>().ReceiveMumble(slot, loudness);
            }
            else if (Main.netMode == NetmodeID.MultiplayerClient && type == Message.Fan) {
                int slot = reader.ReadByte();
                byte angle = reader.ReadByte();
                bool pulse = reader.ReadBoolean();
                if (slot < Main.maxPlayers && slot != Main.myPlayer && Main.player[slot].active) {
                    var fan = Main.player[slot].GetModPlayer<FanPlayer>();
                    fan.SetAim(angle);
                    if (pulse) fan.Speak();
                }
            }
            else if (Main.netMode == NetmodeID.MultiplayerClient && type == Message.ProbeReply) {
                int token = reader.ReadInt32();
                int route = reader.ReadUInt16();
                Quality mask = (Quality)reader.ReadByte();
                var voice = ModContent.GetInstance<VoiceSystem>();
                long received = Environment.TickCount64;
                Main.QueueMainThreadAction(() => voice.Link.ReplyWithPlan(token, received, route, mask));
            }
            else if (Main.netMode == NetmodeID.MultiplayerClient && type == Message.BoxPulse) {
                int route = reader.ReadUInt16();
                // Anonymous visual-only packets have no audio for Silero to verify.
                var voice = ModContent.GetInstance<VoiceSystem>();
                if (!voice.FilterActivity && route > Nearby && VoiceServerConfig.Instance.AllowsRoute(route))
                    voice.PulseBoxes(route, Environment.TickCount64);
            }
            else if (Main.netMode == NetmodeID.MultiplayerClient && type == Message.Audience) {
                int channel = reader.ReadUInt16();
                int count = reader.ReadByte();
                int devices = reader.ReadInt32();
                if (devices >= 0 && channel > 0 && VoiceServerConfig.Instance.AllowsRoute(channel) && count <= Main.maxPlayers) {
                    audienceChannel = channel;
                    audienceSize = count;
                    audienceBoxes = devices;
                }
            }
            else if (Main.netMode == NetmodeID.MultiplayerClient && type == Message.Status) {
                int slot = reader.ReadByte();
                byte value = reader.ReadByte();
                if (slot < Main.maxPlayers && slot != Main.myPlayer && value <= 7)
                    (listeners[slot] ??= new Listener()).Status = AllowedStatus(value);
            }
            else if (Main.netMode == NetmodeID.MultiplayerClient && type == Message.Badge) {
                int slot = reader.ReadByte();
                byte code = reader.ReadByte();
                if (slot < Main.maxPlayers && slot != Main.myPlayer && Main.player[slot].active && AllowedBadge(code))
                    ModContent.GetInstance<VoiceSystem>().ReceiveBadge(slot, (Badge)code);
            }
            else if (Main.netMode == NetmodeID.MultiplayerClient && type is Message.Voice or Message.BoxVoice) {
                int slot = reader.ReadByte();
                var data = Wire.ReadDelivery(reader, out int route, out byte mouth, out var scene, out bool storm);
                if (data == null || slot >= Main.maxPlayers || slot == Main.myPlayer || !Main.player[slot].active)
                    return;
                var voice = ModContent.GetInstance<VoiceSystem>();
                if (type == Message.BoxVoice) {
                    var box = ReceiverEntity.At(reader.ReadInt16(), reader.ReadInt16());
                    if (route > Nearby && box != null && box.Matches(route))
                        voice.Receive(slot, route, data, mouth, box, scene, storm, captureTick, airDeficit);
                }
                else voice.Receive(slot, route, data, mouth, null, scene, storm, captureTick, airDeficit);
            }
        }
        catch (EndOfStreamException) {
            // Incomplete packets never reach the mixer.
        }
    }

    // Snapshot only these tile entities outside the per-frame voice path.
    private readonly List<ReceiverEntity> boxes = new();
    private readonly List<RadioMicrophoneEntity> microphones = new();
    private readonly HashSet<int> transmissions = new();
    internal void RefreshBoxes()
    {
        boxes.Clear();
        microphones.Clear();
        if (!VoiceServerConfig.Instance.AllowRadio) return;
        foreach (var entity in TileEntity.ByID.Values) {
            if (entity is RadioMicrophoneEntity mic) microphones.Add(mic);
            else if (entity is ReceiverEntity box) boxes.Add(box);
        }
    }

    // Build the union once per original voice frame. Neither a speaker's
    // playback nor a relay output can ever be fed into a microphone.
    private void CollectTransmissions(Player player, int route)
    {
        transmissions.Clear();
        if (route > Nearby) transmissions.Add(route);
        if (player.DeadOrGhost || Silencer.Active(player) || !VoiceServerConfig.Instance.AllowRadio)
            return;
        Vector2 position = player.Center;
        foreach (var mic in microphones)
            if (mic.PicksUp(position)) transmissions.Add(RadioRoute(mic.Channel));
    }

    private int RadioFor(int receiver)
    {
        if (receiver <= Nearby || receiver > Broadcast) return Off;
        if (transmissions.Contains(receiver)) return receiver;
        return transmissions.Contains(Broadcast) ? Broadcast : Off;
    }

    private ReceiverEntity StrongestBox(Vector2 listener, float directDistanceSquared, out int boxRoute)
    {
        boxRoute = Off;
        ReceiverEntity best = null;
        float strongest = Attenuation(MathF.Sqrt(directDistanceSquared));
        float closest = directDistanceSquared;
        foreach (var box in boxes) {
            int route = RadioFor(RadioRoute(box.Channel));
            if (route == Off) continue;
            float distance = Vector2.DistanceSquared(listener, box.Center);
            if (distance >= box.Range * box.Range || !box.Matches(route) ||
                ReceiverEntity.At(box.Position.X, box.Position.Y) != box ||
                !box.IsTileValidForEntity(box.Position.X, box.Position.Y)) continue;
            float gain = box.Volume / 100f * Attenuation(MathF.Sqrt(distance) * (Radius / box.Range));
            if (route == Broadcast) gain *= 0.5f;
            if (gain < strongest || (gain == strongest && distance >= closest)) continue;
            best = box;
            boxRoute = route;
            strongest = gain;
            closest = distance;
        }
        return best;
    }

    // The nearest audio source can be a headset or the player in person.
    // Send only a visual cue to nearby observers, including the transmitter.
    private readonly Dictionary<int, long> pulseTimes = new();
    private void PulseNearbyBoxes(int route, long now)
    {
        if (pulseTimes.TryGetValue(route, out long next) && now < next) return;
        pulseTimes[route] = now + 160;
        ModPacket cue = null;
        foreach (var target in Main.ActivePlayers) {
            if (Netplay.Clients[target.whoAmI].State != 10) continue;
            foreach (var box in boxes) {
                if (!box.Matches(route) || Vector2.DistanceSquared(target.Center, box.Center) > 1600f * 1600f ||
                    ReceiverEntity.At(box.Position.X, box.Position.Y) != box) continue;
                if (cue == null) {
                    cue = GetPacket();
                    cue.Write((byte)Message.BoxPulse);
                    cue.Write((ushort)route);
                }
                cue.Send(target.whoAmI);
                break;
            }
        }
        cue?.Dispose();
    }

    // Reuse a packet only for listeners with the same audio bytes AND effects.
    private struct OutgoingPackets
    {
        internal ModPacket Local, Radio, Disrupted;
        internal void Dispose()
        {
            Local?.Dispose();
            Radio?.Dispose();
            Disrupted?.Dispose();
        }
    }

    private void Relay(int source, int route, VoiceVariants variants, byte mouth, int captureTick, byte airDeficit)
    {
        var sender = listeners[source];
        if (captureTick < 0 || sender.FeedbackRoute != route) sender.Plan = null;
        sender.FeedbackRoute = route;
        if (captureTick >= 0) sender.Plan ??= new ReceptionPlan(listeners.Length);
        long now = Environment.TickCount64;
        CollectTransmissions(Main.player[source], route);
        if (mouth > 0 && transmissions.Count > 0 && boxes.Count != 0) {
            if (transmissions.Contains(Broadcast)) PulseNearbyBoxes(Broadcast, now);
            else foreach (var device in boxes) {
                int tuned = RadioRoute(device.Channel);
                if (device.HasOutput && transmissions.Contains(tuned)) PulseNearbyBoxes(tuned, now);
            }
        }
        // Never send a second copy of the same speaker to a listener.
        OutgoingPackets primary = default, medium = default, low = default;
        int sharedRadio = Off;
        var rules = VoiceServerConfig.Instance;
        bool silenced = Silencer.Active(Main.player[source]);
        ModPacket mumble = null;
        var position = Main.player[source].Center;
        var scene = SpeakerLocation.Detect(Main.player[source], rules);
        // The server alone decides whether the speaker's head is submerged.
        if (scene != VoiceScene.Water) airDeficit = 0;
        bool weather = transmissions.Count > 0 && rules.StormLevel > 0;
        bool sourceStorm = weather && SpeakerLocation.InStorm(Main.player[source]);
        foreach (var target in Main.ActivePlayers) {
            int id = target.whoAmI;
            if (id == source || Netplay.Clients[id].State != 10)
                continue;
            float distance = Vector2.DistanceSquared(position, target.Center);
            // Never send a ghost's voice beyond whisper range, even on a matching frequency.
            if (scene == VoiceScene.Whisper && !InWhisperRange(distance)) continue;
            int receiver = listeners[id]?.Receiver ?? Off;
            int delivery = RadioFor(receiver);
            if (delivery == Off) delivery = Delivery(route, receiver, distance);
            // Suppress direct speech before comparing it with a tuned world receiver.
            // A radio on the same channel must still play, even beside the speaker.
            if (silenced && delivery == Nearby) delivery = route > Nearby ? MumbleAudio : Off;
            byte[] data = variants.Select(sender.Plan?.For(id, now) ?? Quality.Primary);
            // Headphones take precedence. Otherwise choose the stronger spatial source.
            if (transmissions.Count > 0 && delivery <= Nearby && boxes.Count != 0 &&
                StrongestBox(target.Center, delivery == Nearby ? distance : float.MaxValue, out int boxRoute) is ReceiverEntity box) {
                using var speaker = GetPacket(data.Length + 12);
                Wire.Write(speaker, boxRoute, data, source, mouth, Message.BoxVoice, scene,
                    sourceStorm || (weather && SpeakerLocation.InStorm(target)), captureTick, airDeficit);
                speaker.Write(box.Position.X);
                speaker.Write(box.Position.Y);
                speaker.Send(id);
                sender.Plan?.Delivered(id, now);
                continue;
            }
            if (delivery == MumbleAudio) {
                // Send no voice bytes, channel, capture tick or link feedback to bystanders.
                if (mouth == 0) continue;
                if (mumble == null) {
                    mumble = GetPacket();
                    mumble.Write((byte)Message.Mumble);
                    mumble.Write((byte)source);
                    mumble.Write(mouth);
                }
                mumble.Send(id);
                continue;
            }
            if (delivery == Off)
                continue;
            // Proximity fallback is acoustic even if the sender is using a radio.
            bool storm = delivery > Nearby && (sourceStorm || (weather && SpeakerLocation.InStorm(target)));
            // Share packets for the first audible radio frequency (including a
            // placed microphone). Other frequencies need their own wire header.
            if (delivery > Nearby && sharedRadio == Off) sharedRadio = delivery;
            if (delivery > Nearby && delivery != sharedRadio) {
                using var relay = GetPacket(data.Length + 8);
                Wire.Write(relay, delivery, data, source, mouth, scene: scene, storm: storm,
                    captureTick: captureTick, airDeficit: airDeficit);
                relay.Send(id);
                sender.Plan?.Delivered(id, now);
                continue;
            }
            ref OutgoingPackets packets = ref (data == variants.Primary ? ref primary :
                ref (data == variants.Medium ? ref medium : ref low));
            ref ModPacket packet = ref (delivery == Nearby ? ref packets.Local :
                ref (storm ? ref packets.Disrupted : ref packets.Radio));
            if (packet == null) {
                packet = GetPacket(data.Length + 8);
                Wire.Write(packet, delivery, data, source, mouth, scene: scene, storm: storm, captureTick: captureTick, airDeficit: airDeficit);
            }
            packet.Send(id);
            sender.Plan?.Delivered(id, now);
        }
        mumble?.Dispose();
        primary.Dispose();
        medium.Dispose();
        low.Dispose();
    }
}
