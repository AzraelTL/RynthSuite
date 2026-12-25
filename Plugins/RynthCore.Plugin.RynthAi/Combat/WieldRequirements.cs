using System;
using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// An item's wield requirements against the character (ACE: PropertyInt WieldRequirements 158 /
/// WieldSkillType 159 / WieldDifficulty 160, and the 2nd-4th sets 270-278; WieldRequirement 1 Skill,
/// 2 RawSkill, 3 Attrib, 4 RawAttrib, 7 Level, 8 Training, 12 HeritageType). The client refuses a wield it can't meet without asking the
/// server, so a refused wield never got an answer and was retried: Drakkon's Tetsubo (Two Handed
/// Combat, untrained) took the off-hand weapon off for every fight (2026-10-18), his Electric Baton
/// and Acid Staff (War Magic) held up buffing. Read from the item's appraisal; unknown = not known
/// (the caller decides), never "met". A Skill requirement is checked against the buffed skill (vitae
/// lowers it, as on the server); a RawSkill one against the base skill (vitae doesn't).
/// </summary>
internal static class WieldRequirements
{
    private static readonly (uint Req, uint Skill, uint Diff)[] Sets =
    {
        (158, 159, 160), (270, 271, 272), (273, 274, 275), (276, 277, 278),
    };
    private const uint PropLevel = 25;
    private const uint PropHeritageGroup = 188;

    /// <summary>The first requirement of <paramref name="itemId"/> the character doesn't meet, or null (met, none, or not known).</summary>
    public static string? Unmet(RynthCoreHost host, CharacterSkills? skills, uint itemId)
    {
        if (!host.HasGetObjectIntProperty) return null;
        foreach (var (pReq, pSkill, pDiff) in Sets)
        {
            if (!host.TryGetObjectIntProperty(itemId, pReq, out int req) || req == 0) continue;
            host.TryGetObjectIntProperty(itemId, pDiff, out int diff);
            switch (req)
            {
                case 1: case 2: case 8:   // Skill (buffed), RawSkill (base), Training
                {
                    if (skills == null || !host.TryGetObjectIntProperty(itemId, pSkill, out int stype)) continue;
                    AcSkillType? skill = SkillOf((uint)stype);
                    if (skill == null) continue;
                    var s = skills[skill.Value];
                    string name = Name(skill.Value);
                    if (s.Training < 2) return $"needs {name}, untrained";
                    if (req == 8 || diff <= 0) continue;
                    if (req == 2)
                    {
                        // RawSkill: the base skill, without buffs and without vitae (ACE CreatureSkill.Base;
                        // the client's own raw read, which is what the client checks before it sends the
                        // wield). The buffed read carries the vitae penalty: at 40% vitae a Shashqa
                        // (base Two Handed Combat 420) read as 371 and was left out of the weapon choice,
                        // though it wields fine (2026-10-23). Base not readable: not known.
                        uint pid = host.GetPlayerId();
                        if (pid != 0 && host.HasGetObjectSkillBuffed
                            && host.TryGetObjectSkillLevel(pid, (uint)stype, raw: 1, out int baseLevel) && baseLevel > 0
                            && baseLevel < diff)
                            return $"needs base {name} {diff}, you have {baseLevel}";
                        continue;
                    }
                    // Skill: the buffed skill, vitae included (ACE CreatureSkill.Current), as read.
                    if (s.Buffed > 0 && s.Buffed < diff) return $"needs {name} {diff}, you have {s.Buffed}";
                    continue;
                }
                case 3: case 4:   // Attrib (buffed), RawAttrib (base, as RawSkill: no buffs)
                {
                    if (!host.HasGetObjectAttribute || !host.TryGetObjectIntProperty(itemId, pSkill, out int attr)) continue;
                    string? attrName = AttributeName(attr);
                    uint pid = host.GetPlayerId();
                    if (attrName == null || pid == 0 || diff <= 0) continue;
                    if (host.TryGetObjectAttribute(pid, (uint)attr, req == 4 ? 1 : 0, out uint have) && have > 0 && have < diff)
                        return req == 4 ? $"needs base {attrName} {diff}, you have {have}" : $"needs {attrName} {diff}, you have {have}";
                    continue;
                }
                case 12:   // HeritageType: WieldDifficulty is the heritage
                {
                    uint pid = host.GetPlayerId();
                    if (pid != 0 && diff > 0 && host.TryGetObjectIntProperty(pid, PropHeritageGroup, out int heritage)
                        && heritage > 0 && heritage != diff)
                        return $"needs the {HeritageName(diff)} heritage";
                    continue;
                }
                case 7:   // Level
                {
                    uint pid = host.GetPlayerId();
                    if (pid != 0 && host.TryGetObjectIntProperty(pid, PropLevel, out int level) && level > 0 && diff > 0 && level < diff)
                        return $"needs level {diff}, you are {level}";
                    continue;
                }
            }
        }
        return null;
    }

    /// <summary>ACE PropertyInt WeaponSkill: the skill a weapon is fought with.</summary>
    private const uint PropWeaponSkill = 48;
    // ACE PropertyInt UseRequiresSkill / UseRequiresSkillSpec / UseRequiresLevel.
    private const uint PropUseRequiresSkill = 366, PropUseRequiresSkillSpec = 368, PropUseRequiresLevel = 369;

    /// <summary>
    /// Why the character has no use for an item of <paramref name="kind"/>, or null, for "Add From
    /// Pack": an unmet wield requirement (<see cref="Unmet"/>), a melee or missile weapon's own skill
    /// untrained, a lockpick with Lockpick untrained, or a use requirement (a skill that must be
    /// trained or specialized, a character level). A skill level an item's use or activation asks
    /// for is not held against it: buffs raise it. Not known (not appraised) reads as usable.
    /// </summary>
    public static string? Unusable(RynthCoreHost host, CharacterSkills? skills, uint itemId, AcObjectClass kind)
    {
        string? unmet = Unmet(host, skills, itemId);
        if (unmet != null) return unmet;
        if (kind == AcObjectClass.Lockpick)
            return skills != null && skills[AcSkillType.Lockpick].Training < 2 ? "needs Lockpick, untrained" : null;
        if (!host.HasGetObjectIntProperty) return null;
        // A caster is left alone: a buff wand is wielded whatever skill it names.
        if (kind is AcObjectClass.MeleeWeapon or AcObjectClass.MissileWeapon
            && Untrained(host, skills, itemId, PropWeaponSkill, 2) is { } weapon)
            return $"needs {Name(weapon)}, untrained";
        if (Untrained(host, skills, itemId, PropUseRequiresSkill, 2) is { } use)
            return $"needs {Name(use)}, untrained";
        if (Untrained(host, skills, itemId, PropUseRequiresSkillSpec, 3) is { } spec)
            return $"needs {Name(spec)} specialized";
        if (host.TryGetObjectIntProperty(itemId, PropUseRequiresLevel, out int need) && need > 0)
        {
            uint pid = host.GetPlayerId();
            if (pid != 0 && host.TryGetObjectIntProperty(pid, PropLevel, out int level) && level > 0 && level < need)
                return $"needs level {need} to use, you are {level}";
        }
        return null;
    }

    /// <summary>The skill the item's property <paramref name="prop"/> names, when the character's training in it is below <paramref name="training"/>.</summary>
    private static AcSkillType? Untrained(RynthCoreHost host, CharacterSkills? skills, uint itemId, uint prop, int training)
    {
        if (skills == null || !host.TryGetObjectIntProperty(itemId, prop, out int stype) || stype <= 0) return null;
        AcSkillType? skill = SkillOf((uint)stype);
        return skill != null && skills[skill.Value].Training < training ? skill : null;
    }

    /// <summary>The item has a wield requirement (any set) per its appraisal.</summary>
    public static bool Has(RynthCoreHost host, uint itemId)
    {
        if (!host.HasGetObjectIntProperty) return false;
        foreach (var (pReq, _, _) in Sets)
            if (host.TryGetObjectIntProperty(itemId, pReq, out int req) && req != 0) return true;
        return false;
    }

    private static string? AttributeName(int attr) => attr switch
    {
        1 => "Strength", 2 => "Endurance", 3 => "Quickness", 4 => "Coordination", 5 => "Focus", 6 => "Self",
        _ => null,
    };

    private static string HeritageName(int heritage) => heritage switch
    {
        1 => "Aluvian", 2 => "Gharu'ndim", 3 => "Sho", 4 => "Viamontian", 5 => "Umbraen", 6 => "Gear Knight",
        7 => "Tumerok", 8 => "Lugian", 9 => "Empyrean", 10 => "Penumbraen", 11 => "Undead", 12 => "Olthoi",
        13 => "Olthoi (acid)", _ => $"#{heritage}",
    };

    private static AcSkillType? SkillOf(uint stype)
    {
        if (stype == 0) return null;
        foreach (AcSkillType k in Enum.GetValues<AcSkillType>())
            if (CharacterSkills.AcSkillTypeToSTypeSkill(k) == stype) return k;
        return null;
    }

    private static string Name(AcSkillType k)
    {
        string s = k.ToString();
        var sb = new System.Text.StringBuilder(s.Length + 4);
        for (int i = 0; i < s.Length; i++)
        {
            if (i > 0 && char.IsUpper(s[i])) sb.Append(' ');
            sb.Append(s[i]);
        }
        return sb.ToString();
    }
}
