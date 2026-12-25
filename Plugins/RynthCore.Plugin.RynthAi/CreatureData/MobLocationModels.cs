// ============================================================================
//  Monster locations (2026-12-11): where each monster was first seen, per server, in
//  CreatureData\<server>\mob_locations.json (MobLocationStore). Only the sightings are written;
//  the hunt areas they make (MobLocationStore.Recompute) are worked out again on load, so the
//  file never carries numbers that can disagree with its own samples.
//
//  The engine's World Map and Atlas read the same file (RynthCore UI\Data\MobLocationData.cs):
//  keep the property names in step with that reader.
// ============================================================================

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RynthCore.Plugin.RynthAi.CreatureData;

/// <summary>One first sighting: where a monster stood when the client first classified it.</summary>
public sealed class MobLocationSample
{
    /// <summary>Map coordinates (the /loc numbers, north and east positive). In a dungeon they are the
    /// landblock's own numbers, only good for telling spots in that dungeon apart.</summary>
    [JsonPropertyName("ns")] public double Ns { get; set; }
    [JsonPropertyName("ew")] public double Ew { get; set; }
    [JsonPropertyName("z")] public double Z { get; set; }
    /// <summary>The full cell id; its landblock is the top 16 bits (<see cref="Landblock"/>).</summary>
    [JsonPropertyName("cell")] public uint Cell { get; set; }
    /// <summary>In a dungeon (not a building's rooms on the landscape).</summary>
    [JsonPropertyName("dng")] public bool InDungeon { get; set; }
    /// <summary>When it was seen, Unix seconds (UTC).</summary>
    [JsonPropertyName("t")] public long SeenUnix { get; set; }

    [JsonIgnore] public ushort Landblock => (ushort)(Cell >> 16);
}

/// <summary>Samples close together outdoors: one hunt area (a box, its middle and the points).</summary>
public sealed class MobOutdoorArea
{
    public double MinNs, MaxNs, MinEw, MaxEw, CNs, CEw;
    public int Count;
    /// <summary>Half the box's longer side, in map degrees.</summary>
    public double Radius => System.Math.Max(MaxNs - MinNs, MaxEw - MinEw) * 0.5;
}

/// <summary>The sightings in one dungeon (by landblock).</summary>
public sealed class MobDungeonArea
{
    public ushort Landblock;
    public int Count;
}

/// <summary>One monster (name and wcid) on one server: its sightings, with the areas they make.</summary>
public sealed class MobLocationEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("wcid")] public uint Wcid { get; set; }
    /// <summary>ACE CreatureType (PropertyInt 2) when known; 0 = not known.</summary>
    [JsonPropertyName("type")] public int CreatureType { get; set; }
    /// <summary>Level (PropertyInt 25) when the client knew it (an appraised monster); 0 = not known.</summary>
    [JsonPropertyName("level")] public int Level { get; set; }
    /// <summary>The last time any client saw it, Unix seconds (UTC): which monsters a full file drops first.</summary>
    [JsonPropertyName("last")] public long LastSeenUnix { get; set; }
    [JsonPropertyName("samples")] public List<MobLocationSample> Samples { get; set; } = new();

    /// <summary>Outdoor hunt areas, biggest first. Worked out from <see cref="Samples"/>, never saved.</summary>
    [JsonIgnore] public List<MobOutdoorArea> Outdoors { get; set; } = new();
    /// <summary>Dungeons it was seen in, most sightings first. Worked out, never saved.</summary>
    [JsonIgnore] public List<MobDungeonArea> Dungeons { get; set; } = new();
}

/// <summary>The root of mob_locations.json.</summary>
public sealed class MobLocationFile
{
    [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
    [JsonPropertyName("mobs")] public List<MobLocationEntry> Mobs { get; set; } = new();
}

/// <summary>Compact (no indenting, defaults left out): the file is rewritten whole every minute while learning.</summary>
[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(MobLocationFile))]
internal partial class MobLocationJsonContext : JsonSerializerContext { }
