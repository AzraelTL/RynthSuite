using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi;

// The hunt and portals. Its walks are planned round portals (RynthNav's PathAvoidPortals), but the goal's own ground
// is always allowed: a monster standing on or beside a portal was walked to, into the portal. Such a monster is no
// longer one of the hunt's picks. (Combat is unchanged: one that comes into range is still fought.)
public sealed partial class RynthAiPlugin
{
    /// <summary>A monster this close to a portal (metres, flat) is left out of the hunt's picks.</summary>
    internal const double HuntPortalKeepAwayM = 8.0;

    private List<BuildingMap.PortalSpot> _huntPortals = new();   // the portals round you (RefreshHuntPortals)
    private int _huntPortalsDropped;

    /// <summary>
    /// Takes out of <paramref name="candidates"/> every monster within <paramref name="keepAwayM"/> of a portal, bar
    /// the one you chose to fight (priority int.MaxValue). Returns how many were taken out.
    /// </summary>
    internal static int DropNearPortals(List<OutdoorHunt.Candidate> candidates, IReadOnlyList<BuildingMap.PortalSpot> portals, double keepAwayM)
    {
        if (portals.Count == 0 || candidates.Count == 0) return 0;
        double r2 = keepAwayM * keepAwayM;
        return candidates.RemoveAll(c =>
        {
            if (c.Priority == int.MaxValue) return false;
            foreach (var p in portals)
            {
                double dx = c.Pos.X - p.X, dy = c.Pos.Y - p.Y;
                if (dx * dx + dy * dy <= r2) return true;
            }
            return false;
        });
    }

    /// <summary>Said in the log when how many are left out changes.</summary>
    private void NoteHuntPortalsDropped(int dropped)
    {
        if (dropped == _huntPortalsDropped) return;
        _huntPortalsDropped = dropped;
        if (dropped > 0) Host.Log($"[RynthAi] Hunt: {dropped} monster(s) within {HuntPortalKeepAwayM:0} m of a portal left out of the picks");
    }
}
