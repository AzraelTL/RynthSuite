using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261210-201829-8231: health read 92% of a max the server never healed to, so Top Off HP 95% cast
// Heal Self V again and again ("... and restore 0 points of your health"). A heal that restores nothing
// says health is full: health is read against that until the max reading changes or health reads above it.
internal static class ZeroHealTests
{
    private const uint Player = 0x50000E41;

    public static void Register(Runner r)
    {
        r.Add("zero heal: a heal that restores 0 points makes the health read full (PlayerVitalsCache)", VitalsCache);
        r.Add("zero heal: the chat line '... restore 0 points of your health' sets the server's full health", ChatLine);
    }

    private static void VitalsCache()
    {
        var v = new PlayerVitalsCache { MaxHealth = 500, CurrentHealth = 460 };
        Check.Eq(v.HealthPct, 92, "92% as read");
        Check.True(v.NoteHealthFull(), "a 0-point heal under the max reading: noted");
        Check.Eq(v.HealthPct, 100, "read as full");
        Check.Eq(v.EffectiveMaxHealth, 460u, "against the server's max");
        v.CurrentHealth = 230;
        Check.Eq(v.HealthPct, 50, "half of the server's max");
        v.MaxHealth = 500;
        Check.Eq(v.ServerFullHealth, 460u, "the same max reading again keeps it");
        v.CurrentHealth = 470;
        Check.Eq(v.ServerFullHealth, 0u, "health read above it: it wasn't the max, dropped");
        Check.Eq(v.HealthPct, 94, "against the max reading again");

        Check.True(v.NoteHealthFull(), "noted again");
        v.MaxHealth = 520;
        Check.Eq(v.ServerFullHealth, 0u, "a new max reading drops it");

        var full = new PlayerVitalsCache { MaxHealth = 500, CurrentHealth = 500 };
        Check.False(full.NoteHealthFull(), "already read full: nothing to note");
        var none = new PlayerVitalsCache();
        Check.False(none.NoteHealthFull(), "no vitals yet: nothing to note");
    }

    private static void ChatLine()
    {
        FakeHost.Reset();
        FakeHost.Names[Player] = "Tester";
        var host = FakeHost.Create(Player);
        var s = new LegacyUiSettings();
        var v = new PlayerVitalsCache { MaxHealth = 500, CurrentHealth = 460, MaxStamina = 100, CurrentStamina = 100, MaxMana = 100, CurrentMana = 100 };
        var bm = new BuffManager(host, s, new SpellManager(host, s), v);

        bm.OnChatWindowText("You cast Heal Self V and restore 12 points of your health.", 7);
        Check.Eq(v.ServerFullHealth, 0u, "a heal that restored something: nothing changes");
        bm.OnChatWindowText("Bob tells you, \"You cast Heal Self V and restore 0 points of your health.\"", 3);
        Check.Eq(v.ServerFullHealth, 0u, "speech is not a result");
        bm.OnChatWindowText("You cast Heal Self V and restore 0 points of your health.", 7);
        Check.Eq(v.ServerFullHealth, 460u, "the 0-point heal: 460 is full");
        Check.Eq(v.HealthPct, 100, "health reads 100%, so no line under 100% asks for a heal");
    }
}
