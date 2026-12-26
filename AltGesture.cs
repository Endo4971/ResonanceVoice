using Microsoft.Xna.Framework.Input;
using Terraria.ModLoader;

namespace ResonanceVoice;

// Alt is also used by the OS. Arm toggles only through the game's keybind,
// then commit on release. A hold gets a short chord detection window.
internal sealed class AltGesture
{
    private const int HoldDelayMs = 160;
    private bool blocked, pending, down;
    private long since;
    internal bool OwnsPress { get; private set; }
    internal bool Held { get; private set; }
    internal bool Cancelled { get; private set; }

    internal static bool AltDown(ModKeybind bind, KeyboardState keys) =>
        (keys.IsKeyDown(Keys.LeftAlt) && bind.GetAssignedKeys().Contains("LeftAlt")) ||
        (keys.IsKeyDown(Keys.RightAlt) && bind.GetAssignedKeys().Contains("RightAlt"));

    internal bool Press(ModKeybind bind)
    {
        KeyboardState keys = Keyboard.GetState();
        if (!AltDown(bind, keys)) return true;
        if (!blocked && keys.IsKeyUp(Keys.Tab)) pending = true;
        return false;
    }

    internal void Cancel()
    {
        blocked = true;
        pending = Held = false;
    }

    internal bool Poll(bool alt, bool tab, bool allowed, long now)
    {
        OwnsPress = alt || down;
        if (alt && !down) since = now;
        if (!allowed || tab) Cancel();
        Cancelled = blocked && OwnsPress;
        Held = alt && !blocked && now - since >= HoldDelayMs;
        down = alt;
        if (alt) return false;
        bool toggle = pending && !blocked;
        pending = blocked = false;
        return toggle;
    }
}