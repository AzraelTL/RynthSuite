// Buff bot settings (LegacyUiSettings.BuffBot). Asked for in a 2026-12-11 Discord report ("is there a
// way to buffbot with this?"): a player tells this character a keyword and gets buffed.
//
// Pure (System only).
using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi.BuffBot;

public sealed class BuffBotSettings
{
    public const string DefaultKeyword = "buffs";
    public const float DefaultRangeMeters = 20f, MinRangeMeters = 2f, MaxRangeMeters = 60f;
    public const int DefaultMaxQueue = 10, MaxQueueLimit = 50;

    /// <summary>Off by default: nobody is buffed until the player turns it on.</summary>
    public bool Enabled;

    /// <summary>The whole tell that asks for buffs (any case, an optional leading '!').</summary>
    public string Keyword = DefaultKeyword;

    /// <summary>How close the asker must be, in meters, when asking and before every cast.</summary>
    public float RangeMeters = DefaultRangeMeters;

    /// <summary>True (the default): anyone in range may ask. False: only the allow-list, and fellows / allegiance when ticked.</summary>
    public bool AnyoneMayAsk = true;

    /// <summary>With <see cref="AnyoneMayAsk"/> off: names that may ask (any case).</summary>
    public List<string> AllowList { get; set; } = new();

    /// <summary>With <see cref="AnyoneMayAsk"/> off: members of your fellowship may ask.</summary>
    public bool AllowFellowship = true;

    /// <summary>With <see cref="AnyoneMayAsk"/> off: members of your allegiance (same monarch) may ask.</summary>
    public bool AllowAllegiance;

    /// <summary>
    /// What is cast, as buff names (e.g. "Strength Self", the names Buffing uses) or exact spell
    /// names; each is cast in its other-cast version. Empty (the default): the buffs RynthAi casts on
    /// you.
    /// </summary>
    public List<string> Buffs { get; set; } = new();

    /// <summary>Most people waiting at once (more are told the line is full).</summary>
    public int MaxQueue = DefaultMaxQueue;

    public float Range => float.IsFinite(RangeMeters) ? Math.Clamp(RangeMeters, MinRangeMeters, MaxRangeMeters) : DefaultRangeMeters;
    public int QueueLimit => Math.Clamp(MaxQueue, 1, MaxQueueLimit);
    public string KeywordOrDefault => string.IsNullOrWhiteSpace(Keyword) ? DefaultKeyword : Keyword.Trim();
}
