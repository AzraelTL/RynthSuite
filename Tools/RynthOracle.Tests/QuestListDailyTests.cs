using System;
using RynthCore.Plugin.RynthOracle.Data;

namespace RynthOracle.Tests
{
    // "Check once a day for a newer quest list" ran once per login: a client that stayed logged in for
    // days never checked again. It is due a day after the last check started, however long the session.
    internal static partial class Program
    {
        private static void QuestListDaily()
        {
            DateTime last = new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
            Check(QuestCatalogUpdater.Due(last.AddDays(1), last), "quest list: due a day after the last check");
            Check(!QuestCatalogUpdater.Due(last.AddHours(23), last), "quest list: not due within the day");
            Check(QuestCatalogUpdater.Due(last.AddDays(3), last), "quest list: still due days later in the same session");
            Check(QuestCatalogUpdater.Due(last, DateTime.MinValue), "quest list: never checked: due");
            Check(!new QuestCatalogUpdater().Running, "quest list: a new updater isn't running");
        }
    }
}
