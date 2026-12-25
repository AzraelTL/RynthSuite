// RynthAiPlugin.Places.cs - where a place is, from RynthNav's Atlas (its "RynthNav.Routes" interface, op "atlas").
//
// Follow asks for the towns the portals around it are named for, to tell which one the leader took by where they came out
// (NavigationEngine.Follow.cs). The Atlas answers on RynthNav's next tick, so the first ask returns null and a later one the
// place. Without RynthNav nothing is known and follow goes by the leader's way alone. Tick thread.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private readonly Dictionary<string, (double Ns, double Ew)?> _places = new(StringComparer.OrdinalIgnoreCase);   // null: no such town
    private readonly Dictionary<string, int> _placeJobs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The town's coordinates; null when it isn't one, or RynthNav hasn't answered yet.</summary>
    internal unsafe (double Ns, double Ew)? PlaceOf(string name)
    {
        if (name.Length == 0) return null;
        if (_places.TryGetValue(name, out var known)) return known;
        if (!Host.HasGetPluginInterface) return null;
        // resolved on every call: RynthNav may be missing, or reloaded since last time
        var api = (RynthNavRoutesApiV1*)Host.GetPluginInterface(RynthNavRoutesApiV1.PluginName, RynthNavRoutesApiV1.InterfaceName, RynthNavRoutesApiV1.InterfaceVersion);
        if (api == null || api->StructSize < (uint)sizeof(RynthNavRoutesApiV1)) return null;

        byte* reply = null;
        if (_placeJobs.TryGetValue(name, out int job))
        {
            int there = api->Poll(job, &reply);
            string json = Marshal.PtrToStringUTF8((IntPtr)reply) ?? string.Empty;
            if (there == 0) { _placeJobs.Remove(name); return null; }   // forgotten (a reload): asked again next time
            if (!TryReadPlace(json, name, out var at)) return null;     // still working
            _placeJobs.Remove(name);
            _places[name] = at;
            return at;
        }
        byte[] ask = Encoding.UTF8.GetBytes("{\"op\":\"atlas\",\"max\":20,\"search\":\"" + JsonEncodedText.Encode(name) + "\"}\0");
        int id;
        fixed (byte* p = ask) id = api->Request(p, &reply);
        if (id > 0) _placeJobs[name] = id;   // refused (32 jobs waiting): asked again next time
        return null;
    }

    /// <summary>An "atlas" job's JSON: true once it is done, with the town of exactly that name (null: there is none).</summary>
    internal static bool TryReadPlace(string json, string name, out (double Ns, double Ew)? at)
    {
        at = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            string state = doc.RootElement.GetProperty("state").GetString() ?? string.Empty;
            if (state == "failed") return true;
            if (state != "done") return false;
            foreach (var p in doc.RootElement.GetProperty("result").GetProperty("places").EnumerateArray())
                if (p.GetProperty("kind").GetString() == "Town" && string.Equals(p.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase)
                    && p.GetProperty("ns").ValueKind == JsonValueKind.Number)
                {
                    at = (p.GetProperty("ns").GetDouble(), p.GetProperty("ew").GetDouble());
                    break;
                }
            return true;
        }
        catch (Exception) { return true; }   // not what the interface says: nothing known, not asked again
    }
}
