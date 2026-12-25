using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi;

/// <summary>Whether two characters are in the same allegiance: the same monarch (the buff bot, the radar).</summary>
internal static class Allegiance
{
    private const uint MonarchKey = 26;   // PropertyInstanceId Monarch

    public static bool Same(RynthCoreHost host, uint me, uint other)
    {
        if (other == 0 || me == 0 || !host.HasGetObjectInstanceIdProperty) return false;
        host.TryGetObjectInstanceIdProperty(me, MonarchKey, out uint myMonarch);
        host.TryGetObjectInstanceIdProperty(other, MonarchKey, out uint theirMonarch);
        if (myMonarch == 0 && theirMonarch == 0) return false;
        uint mine = myMonarch != 0 ? myMonarch : me;       // a monarch has no monarch of their own
        uint theirs = theirMonarch != 0 ? theirMonarch : other;
        return mine == theirs;
    }
}
