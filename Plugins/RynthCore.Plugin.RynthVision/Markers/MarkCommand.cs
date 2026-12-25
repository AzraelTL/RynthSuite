// ============================================================================
//  RynthVision - Markers/MarkCommand.cs
//  "/rv mark ...": the words after it (2026-12-21). Pure; RynthVision.Tests
//  checks each form. Anything that isn't one of the words below is the new
//  marker's name ("/rv mark Good hunting spot").
// ============================================================================

using System;
using System.Globalization;

namespace RynthCore.Plugin.RynthVision.Markers;

internal enum MarkVerb { Status, Help, Show, Here, Target, List, Remove, Rename, Color, On, Off, Range, Bad }

/// <summary><see cref="Name"/>: the marker's; <see cref="Value"/>: the new name or colour, or why it is Bad.</summary>
internal readonly record struct MarkCommand(MarkVerb Verb, string Name = "", string Value = "", int Number = 0)
{
    public const string Usage = "/rv mark <name> (where you stand) | target [name] (the selected object) | list | remove <name> | " +
        "rename <name> = <new name> | color <name> = <red, green, ... or RRGGBB> | range <20-500> | show | on | off";

    public static MarkCommand Parse(string? rest)
    {
        string text = (rest ?? "").Trim();
        int sp = text.IndexOf(' ');
        string word = (sp < 0 ? text : text.Substring(0, sp)).ToLowerInvariant();
        string arg = sp < 0 ? "" : text.Substring(sp + 1).Trim();
        switch (word)
        {
            case "": return new(MarkVerb.Status);
            case "help" when arg.Length == 0: return new(MarkVerb.Help);
            case "show" when arg.Length == 0: return new(MarkVerb.Show);
            case "list" when arg.Length == 0: return new(MarkVerb.List);
            case "on" when arg.Length == 0: return new(MarkVerb.On);
            case "off" when arg.Length == 0: return new(MarkVerb.Off);
            case "here": return new(MarkVerb.Here, arg);
            case "add": return new(MarkVerb.Here, arg);
            case "target": return new(MarkVerb.Target, arg);
            case "remove":
            case "delete":
                return arg.Length > 0 ? new(MarkVerb.Remove, arg) : new(MarkVerb.Bad, "", "/rv mark remove <name>");
            case "rename":
                return Pair(arg, out string from, out string to) ? new(MarkVerb.Rename, from, to) : new(MarkVerb.Bad, "", "/rv mark rename <name> = <new name>");
            case "color":
            case "colour":
                return Pair(arg, out string name, out string color) ? new(MarkVerb.Color, name, color) : new(MarkVerb.Bad, "", "/rv mark color <name> = <red, green, ... or RRGGBB>");
            case "range":
                return int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int yd)
                    ? new(MarkVerb.Range, Number: Math.Clamp(yd, VisionSettings.MinMarkerRange, VisionSettings.MaxMarkerRange))
                    : new(MarkVerb.Bad, "", $"/rv mark range <{VisionSettings.MinMarkerRange}-{VisionSettings.MaxMarkerRange}>");
            default: return new(MarkVerb.Here, text);
        }
    }

    private static bool Pair(string arg, out string left, out string right)
    {
        int eq = arg.LastIndexOf('=');
        left = eq < 0 ? "" : arg.Substring(0, eq).Trim();
        right = eq < 0 ? "" : arg.Substring(eq + 1).Trim();
        return left.Length > 0 && right.Length > 0;
    }
}
