using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RynthCore.Plugin.RynthOracle;
using RynthCore.Plugin.RynthOracle.Data;
using RynthCore.Plugin.RynthOracle.Ui;
using RynthCore.Plugin.RynthOracle.Views;

namespace RynthOracle.Tests
{
    /// <summary>
    /// The Cantrips tab (2026-12-11, R-20261211-011643-6f8b): every attribute, vital and skill with the
    /// cantrip that raises it, the levels from the spell table, the search, and the page logged out.
    /// </summary>
    internal static partial class Program
    {
        private static void CantripsTab()
        {
            List<CantripRow> all = CantripList.All;
            Check(all.Count == CantripList.MappedCount, $"cantrips: every mapped stat has cantrips in the spell table ({all.Count} of {CantripList.MappedCount})");
            Check(all.Count(r => r.Group == CantripList.GroupAttributes) == 6, "six attributes");
            Check(all.Count(r => r.Group == CantripList.GroupVitals) == 3, "three vitals");
            Check(all.Count(r => r.Group == CantripList.GroupSkills) >= 38, "the skills");
            foreach (CantripRow r in all)
            {
                Check(r.Levels.Any(l => l.Level == "Legendary") && r.Levels.Any(l => l.Level == "Minor"), $"{r.Stat}: Minor to Legendary ({r.LevelList})");
                foreach (var l in r.Levels)
                    Check(SpellTable.Name(l.Id) == l.Name, $"{l.Name} is spell {l.Id} in the table");
            }

            CantripRow str = all.First(r => r.Stat == "Strength");
            Check(str.LevelList == "Minor, Moderate, Major, Epic, Legendary", "Strength comes in all five levels: " + str.LevelList);
            Check(all.First(r => r.Stat == "Self").Cantrip == "Willpower", "Self is raised by Willpower");
            Check(all.First(r => r.Stat == "Melee Defense").Levels.Last().Name == "Legendary Invulnerability", "Melee Defense: Legendary Invulnerability");
            Check(all.First(r => r.Stat == "Missile Defense").Cantrip == "Impregnability", "Missile Defense: Impregnability");
            CantripRow ce = all.First(r => r.Stat == "Creature Enchantment");
            Check(ce.Levels.Any(l => l.Name == "Moderate Creature Magic Aptitude") && ce.Levels.Any(l => l.Name == "Legendary Creature Enchantment Aptitude"),
                "Creature Enchantment: its Moderate level goes by another name");

            // A made-up table: only the names it has are listed, in level order.
            var fake = new Dictionary<uint, SpellInfo>
            {
                [9] = new SpellInfo("Legendary Strength", -1, false),
                [5] = new SpellInfo("Minor Strength", -1, false),
                [7] = new SpellInfo("Epic Sprint", -1, false),
            };
            List<CantripRow> built = CantripList.Build(fake);
            Check(built.Count == 2 && built[0].Stat == "Strength" && built[0].LevelList == "Minor, Legendary" && built[1].Stat == "Run",
                "a table's own names only, weakest level first");

            // Search: every word must match (stat, group or cantrip name).
            Check(OracleView.FilterCantrips(all, "defense").Select(r => r.Stat).SequenceEqual(new[] { "Magic Defense", "Melee Defense", "Missile Defense" }), "search 'defense'");
            Check(OracleView.FilterCantrips(all, "impregnability").Single().Stat == "Missile Defense", "search by the cantrip's name");
            Check(OracleView.FilterCantrips(all, "vitals mana").Single().Stat == "Mana regeneration", "two words");
            Check(OracleView.FilterCantrips(all, "zzz").Count == 0, "no match");

            // The page draws logged out too (a reference list), (nothing to log in for).
            var c = new OracleContext { InWorld = false };
            c.Settings.TabName = OracleView.TabCantrips;
            var view = new OracleView(c);
            Check(view.VisibleTabs().Contains(OracleView.TabCantrips), "the Cantrips tab is shown");
            var host = new UiHost();
            UiWindow main = host.Add(new UiWindow("RynthOracle/Oracle", "Oracle") { Visible = true });
            main.Begin(); view.Draw(main); main.End();
            string body = Encoding.UTF8.GetString(main.Body);
            Check(body.Contains("Legendary") && body.Contains("Invulnerability") && !body.Contains("Log in to a character"), "logged out: the list is drawn");
            ParseAll(host, "cantrips", out int ops);
            Check(ops > 50 && ops < 1400, $"cantrips page: {ops} ops");
        }
    }
}
