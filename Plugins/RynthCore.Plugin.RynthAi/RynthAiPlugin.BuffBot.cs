// RynthAiPlugin.BuffBot.cs — the buff bot (BuffBot/BuffBotManager.cs) wired into RynthAi: made at
// login, fed incoming tells, ticked on the plugin tick (TickStep.BuffBot, where it holds nav and the
// chores while it buffs someone), paused while the macro fights. Its settings are the profile's
// BuffBot (Settings > Buffing > Buff bot). Asked for in a 2026-12-11 Discord report.
using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.BuffBot;
using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private BuffBotManager? _buffBot;

    /// <summary>The buff bot's settings (the profile's BuffBot), never null once settings exist.</summary>
    private BuffBotSettings? BuffBotCfg
    {
        get
        {
            var s = _dashboard?.Settings;
            if (s == null) return null;
            return s.BuffBot ??= new BuffBotSettings();
        }
    }

    /// <summary>Login: the buff bot for this character (it answers only when its setting is on).</summary>
    private void CreateBuffBot()
    {
        if (_objectCache == null || _dashboard == null) return;
        _buffBot = new BuffBotManager(new BuffBotHostGame(this), () => BuffBotCfg ?? new BuffBotSettings());
        _dashboard.SetBuffBotStatusProvider(() => _buffBot?.Status ?? "not logged in");
    }

    /// <summary>Why the buff bot must wait now, or "" (plugin tick and chat thread).</summary>
    internal string BuffBotFightReason()
    {
        var s = _dashboard?.Settings;
        if (s == null) return "not ready";
        if (s.IsMacroRunning)
        {
            if (_activity == BotActivity.Combat) return "the macro is fighting";
            if (s.EnableCombat && _combatManager?.HasEngageableTarget == true) return "the macro has a monster to fight";
            return string.Empty;
        }
        int mode = _combatManager?.CurrentCombatMode ?? CombatMode.NonCombat;
        if (mode == CombatMode.Melee || mode == CombatMode.Missile) return "in combat mode";
        return string.Empty;
    }

    /// <summary>The plugin tick: true while a buff job holds the bot.</summary>
    private bool TickBuffBot()
    {
        var bot = _buffBot;
        return bot != null && bot.Tick();
    }

    /// <summary>Chat thread: a line in the chat window (only incoming tells of the keyword matter).</summary>
    private void BuffBotChat(string text, int chatType)
    {
        try { _buffBot?.OnChat(text, chatType == RynthCore.Plugin.Shared.ChatSource.Tell); }
        catch (Exception ex) { Host.Log($"[RynthAi] Buff bot chat failed: {ex.Message}"); }
    }

    /// <summary>The buff bot's game side: RynthAi's object cache, fellowship, buffing and chat.</summary>
    private sealed class BuffBotHostGame : IBuffBotGame
    {
        private readonly RynthAiPlugin _p;
        private List<int>? _spells;
        private long _spellsAt = long.MinValue / 2;

        public BuffBotHostGame(RynthAiPlugin p) => _p = p;

        public long NowMs => Environment.TickCount64;

        public uint FindPlayer(string name)
        {
            var cache = _p._objectCache;
            if (cache == null || string.IsNullOrWhiteSpace(name)) return 0;
            int me = unchecked((int)_p._playerId);
            foreach (WorldObject wo in cache.GetLandscapeObjects())
            {
                if (wo == null || wo.Id == me || wo.ObjectClass != AcObjectClass.Player) continue;
                if (string.Equals(wo.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
                    return unchecked((uint)wo.Id);
            }
            return 0;
        }

        public double DistanceTo(uint id) => _p.ScriptDistanceTo(id);

        public bool IsFellow(string name)
        {
            var t = _p._fellowshipTracker;
            if (t == null || !t.IsInFellowship) return false;
            foreach (string n in t.GetMemberNames())
                if (string.Equals(n?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public bool IsAllegianceMember(uint id) => Allegiance.Same(_p.Host, _p._playerId, id);

        public string FightReason() => _p.BuffBotFightReason();

        public IReadOnlyList<int> SpellsToCast()
        {
            // Read once a job (and at most every 10 s): it walks the buff list and the spellbook.
            long now = NowMs;
            if (_spells != null && now - _spellsAt < 10_000) return _spells;
            var bm = _p._buffManager;
            var cfg = _p.BuffBotCfg;
            if (bm == null || cfg == null) return Array.Empty<int>();
            _spells = bm.BuffBotSpellIds(cfg.Buffs, out List<string> missing);
            _spellsAt = now;
            if (missing.Count > 0)
                _p.Host.Log("[RynthAi] Buff bot: no other-cast version for " + string.Join(", ", missing));
            return _spells;
        }

        public BuffBotCast Cast(uint targetId, int spellId, out string why)
        {
            var bm = _p._buffManager;
            if (bm == null) { why = "not ready"; return BuffBotCast.Failed; }
            return bm.CastForBuffBot(targetId, spellId, out why);
        }

        public string SpellName(int spellId) => SpellDatabase.GetSpellNameOrId(spellId);

        public void Tell(string to, string message)
        {
            if (!Trade.TradeShopTellParse.IsSafeName(to)) return;
            var host = _p.Host;
            if (host.HasInvokeChatParser) host.InvokeChatParser($"/tell {to}, {message}");
            else host.Log($"[RynthAi] Buff bot (no chat parser) -> {to}: {message}");
        }

        public void Log(string line) => _p.Host.Log(line);
    }
}
