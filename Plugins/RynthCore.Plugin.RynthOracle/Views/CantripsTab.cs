using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthOracle.Data;
using RynthCore.Plugin.RynthOracle.Ui;

namespace RynthCore.Plugin.RynthOracle.Views;

/// <summary>
/// Cantrips (2026-12-11, R-20261211-011643-6f8b): which cantrip raises each attribute, vital and
/// skill, and the levels it comes in (Minor to Legendary), from the spell table. Searchable; a click
/// prints the row's full cantrip names in chat.
/// </summary>
internal sealed partial class OracleView
{
    private string _cantripSearch = "";
    private readonly List<CantripRow> _cantripRows = new();
    private string _cantripKey = "\0";

    private void DrawCantrips(UiWindow w)
    {
        w.TextWrapped("The cantrip that raises each attribute, vital and skill, and the levels it comes in. "
                      + "Click a row to print its cantrips in chat.");
        w.InputText("Search", "c.search", _cantripSearch, 64, s => _cantripSearch = s);

        List<CantripRow> rows = CantripRows();
        if (CantripList.All.Count == 0)
        {
            w.TextDisabled("The spell table didn't load, so there is nothing to list.");
            return;
        }

        w.BeginChild("c.list", 0f, 0f, border: true);
        string group = "";
        foreach (CantripRow r in rows)
        {
            if (r.Group != group)
            {
                group = r.Group;
                w.SeparatorText(group);
            }
            CantripRow row = r;
            w.Selectable(r.Stat, "c.r." + r.Stat, false, () => PrintCantrips(row), 170f);
            w.SameLine(180f);
            w.Text(r.Cantrip);
            w.SameLine(420f);
            w.TextDisabled(r.LevelList);
        }
        if (rows.Count == 0) w.TextDisabled("No cantrips match.");
        w.EndChild();
    }

    private void PrintCantrips(CantripRow r) =>
        _c.Print($"{r.Stat}: {string.Join(", ", r.Levels.ConvertAll(l => l.Name))}");

    private List<CantripRow> CantripRows()
    {
        if (_cantripSearch == _cantripKey) return _cantripRows;
        _cantripKey = _cantripSearch;
        _cantripRows.Clear();
        _cantripRows.AddRange(FilterCantrips(CantripList.All, _cantripSearch));
        return _cantripRows;
    }

    /// <summary>The rows whose stat, group or cantrip name holds every search word.</summary>
    internal static List<CantripRow> FilterCantrips(List<CantripRow> all, string search)
    {
        string[] terms = search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var rows = new List<CantripRow>();
        foreach (CantripRow r in all)
        {
            string hay = r.Group + " " + r.Stat + " " + r.Cantrip + " " + r.LevelList;
            bool ok = true;
            foreach (string t in terms)
                if (hay.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0) { ok = false; break; }
            if (ok) rows.Add(r);
        }
        return rows;
    }
}
