using RynthCore.Plugin.RynthVision;
using RynthCore.Plugin.RynthVision.Markers;

namespace RynthVision.Tests;

/// <summary>World markers (2026-12-21): the saved list, which ones are seen from where, and /rv mark's words.</summary>
internal static partial class Program
{
    private static readonly DateTime M0 = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    private static void MarkerStoreRules()
    {
        var s = new MarkerStore();
        WorldMarker a = s.Add("World", " Good\tspot ", Outdoor, 10, 20, 5, 0x00FF0000, M0)!;
        Check(a.Name == "Good spot" && a.Color == 0xFFFF0000, "a name is one field; a colour is solid");
        Eq(s.Add("World", "", Outdoor, 30, 20, 5, MarkerColors.Default, M0)!.Name, "Marker 1", "no name: numbered");
        Eq(s.Add("World", "  ", DungeonCell, 1, 1, 0, MarkerColors.Default, M0)!.Name, "Marker 2", "and the next");
        s.Add("Other", "Theirs", Outdoor, 0, 0, 0, MarkerColors.Default, M0);
        Check(s.For("world").Count == 3 && s.For("Other").Count == 1, "each server has its own");

        MarkerStore b = MarkerStore.Parse(s.Serialize());
        Check(b.Serialize() == s.Serialize() && b.Version == 0, "saved and read back the same");
        Check(s.Rename(a.Id, "Best spot", M0.AddMinutes(1)) && !s.Rename(a.Id, " ", M0) && a.Name == "Good spot", "renamed in a copy, never to nothing");
        Check(b.Recolor(a.Id, 0x00FF00, M0.AddMinutes(2)) && b.For("World")[0].Color == 0xFF00FF00, "recoloured");
        s.MergeFrom(MarkerStore.Parse(b.Serialize()));
        Check(s.For("World")[0] is { Name: "Good spot", Color: 0xFF00FF00 }, "two clients changed one: the newer change wins");
        Check(s.Remove(a.Id, M0.AddMinutes(3)) && !s.Remove(a.Id, M0) && s.For("World").Count == 2, "removed once");
        s.MergeFrom(MarkerStore.Parse(b.Serialize()));
        Check(s.For("World").Count == 2, "another client's older copy doesn't bring it back");
        b.MergeFrom(MarkerStore.Parse(s.Serialize()));
        Check(b.For("World").Count == 2, "and the other client loses it too");
        Check(MarkerStore.Parse("# x\nbad\n\ta\tb\tc\td\te\tf\tg\th\ti\n").For("a").Count == 0, "bad lines are skipped");

        for (int i = s.For("World").Count; i < MarkerStore.MaxPerServer; i++) s.Add("World", "m", Outdoor, 0, 0, 0, 0, M0);
        Check(s.Add("World", "one more", Outdoor, 0, 0, 0, 0, M0) == null, "a full server takes no more");
        Check(MarkerColors.TryParse("Red", out uint c) && c == 0xFFFF4040 && MarkerColors.TryParse("#10aa20", out c) && c == 0xFF10AA20
            && !MarkerColors.TryParse("reddish", out _) && !MarkerColors.TryParse("FFF", out _), "colours: names and RRGGBB");

        var v = new VisionSettings();
        Check(v.ShowMarkers && v.MarkerRange == 150, "shown by default");
        v.ApplyJson("{\"markers\":0,\"markerRange\":9000}");
        var back = new VisionSettings();
        back.ApplyJson(v.ToJson());
        Check(!back.ShowMarkers && back.MarkerRange == VisionSettings.MaxMarkerRange, "the settings are kept, in range");
    }

    private static void MarkerSight()
    {
        const uint east = 0xAAB40001, dungeonBeside = 0x01DA012A;   // the landblocks east of Outdoor's, and "beside" DungeonCell's
        var s = new MarkerStore();
        s.Add("W", "near", Outdoor, 100, 100, 0, 0, M0);
        s.Add("W", "next block", east, 5, 100, 0, 0, M0);
        s.Add("W", "indoors here", Room, 100, 110, 0, 0, M0);
        s.Add("W", "in the dungeon", DungeonCell, 100, 100, 0, 0, M0);
        s.Add("W", "other dungeon", dungeonBeside, 100, 10, 0, 0, M0);
        List<WorldMarker> all = s.For("W");
        var seen = new List<SeenMarker>();
        string Names(uint cell, float x, float y, bool open, float range, int max = 10)
        {
            MarkerStore.Visible(all, cell, x, y, 0, open, range, max, seen);
            return string.Join(",", seen.Select(m => m.Marker.Name));
        }
        Eq(Names(Outdoor, 190, 100, true, 100), "next block,near,indoors here", "over the landblock's edge, nearest first");
        Check(MathF.Abs(seen[0].X - 197) < 0.01f && MathF.Abs(seen[0].Distance - 7) < 0.01f, "in the player's landblock frame");
        Eq(Names(east, 0, 100, true, 100), "next block,near", "seen from the other side (a room only from its own landblock)");
        Eq(Names(Outdoor, 190, 100, true, 100, max: 1), "next block", "at most so many");
        Eq(Names(Outdoor, 190, 100, true, 6), "", "out of range");
        Eq(Names(DungeonCell, 100, 100, false, 500), "in the dungeon", "a dungeon shows its own only, not the one next in number");
        Eq(Names(Room, 100, 100, false, 500), "near,indoors here", "in a building: its landblock's");

        Eq(s.Pick("W", "NEAR", Outdoor, 0, 0, 0)?.Name, "near", "picked by its exact name");
        Eq(s.Pick("W", "block", Outdoor, 0, 0, 0)?.Name, "next block", "or part of it");
        s.Add("W", "near", Outdoor, 10, 10, 0, 0, M0);
        Check(s.Pick("W", "near", Outdoor, 0, 0, 0) is { X: 10 }, "of two, the nearest");
        Check(s.Pick("W", "nobody", Outdoor, 0, 0, 0) == null && s.Pick("W", " ", Outdoor, 0, 0, 0) == null, "none");
    }

    private static void MarkCommands()
    {
        (string Typed, MarkCommand Want)[] table =
        {
            ("", new(MarkVerb.Status)), ("help", new(MarkVerb.Help)), ("list", new(MarkVerb.List)), ("show", new(MarkVerb.Show)), ("ON", new(MarkVerb.On)), ("off", new(MarkVerb.Off)),
            ("Good hunting spot", new(MarkVerb.Here, "Good hunting spot")), ("here", new(MarkVerb.Here)), ("here list", new(MarkVerb.Here, "list")),
            ("list of Drudges", new(MarkVerb.Here, "list of Drudges")), ("target", new(MarkVerb.Target)), ("target Boss", new(MarkVerb.Target, "Boss")),
            ("remove Boss", new(MarkVerb.Remove, "Boss")), ("rename Boss = Big Boss", new(MarkVerb.Rename, "Boss", "Big Boss")),
            ("colour Boss = red", new(MarkVerb.Color, "Boss", "red")), ("range 90", new(MarkVerb.Range, Number: 90)), ("range 5", new(MarkVerb.Range, Number: 20)),
        };
        foreach (var (typed, want) in table) Eq(MarkCommand.Parse(typed), want, $"/rv mark {typed}");
        foreach (string bad in new[] { "remove", "rename Boss", "color Boss =", "range far" })
            Check(MarkCommand.Parse(bad) is { Verb: MarkVerb.Bad, Value.Length: > 0 }, $"/rv mark {bad}: says how");
    }
}
