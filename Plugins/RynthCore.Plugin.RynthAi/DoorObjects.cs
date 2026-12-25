// ============================================================================
//  DoorObjects.cs - what a door is and whether it stands open, for the door
//  opener (DoorInteractionController), dungeon explore and combat targeting.
//
//  A door is a static world object (id below 0x80000000) whose weenie bitfield
//  says BF_DOOR (0x1000); an engine that can't read bitfields falls back to the
//  name. Open = the physics state's ETHEREAL_PS bit (0x4: the server makes an
//  open door passable); an engine without the state read falls back to the
//  door's MotionOn.
//
//  Combat (R-20261208-184141-bf95, R-20261208-184431-5b12): the line-of-sight
//  raycast knows only the dungeon's dat walls, where a doorway is a hole. A door
//  is a server object the dats don't hold, so a monster behind a closed gate read
//  as in sight and was cast at; the bolts hit the gate. Combat asks this helper
//  for the closed doors near the line instead (CombatManager.Doors.cs).
// ============================================================================

using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi;

internal static class DoorObjects
{
    /// <summary>PublicWeenieDesc bitfield: BF_DOOR.</summary>
    internal const uint BfDoor = 0x1000;
    /// <summary>CPhysicsObj state: ETHEREAL_PS, set while a door stands open.</summary>
    internal const uint EtherealPs = 0x4;

    /// <summary>A door: a static object with BF_DOOR, or (no bitfield read on this engine) a door-like name.</summary>
    internal static bool IsDoor(RynthCoreHost host, uint id, string? name)
    {
        if (id >= 0x80000000u) return false;
        if (host.HasGetObjectBitfield)
            return host.TryGetObjectBitfield(id, out uint bf) && (bf & BfDoor) != 0;
        string n = (name ?? string.Empty).ToLowerInvariant();
        return n.Contains("door") || n.Contains("gate") || n.Contains("hatch") || n.Contains("portcullis");
    }

    /// <summary>
    /// The door's open state when the engine can read one: true and <paramref name="open"/> set, else
    /// false (unknown). Combat treats unknown as not in the way; the door opener as closed.
    /// </summary>
    internal static bool TryIsOpen(RynthCoreHost host, uint id, out bool open)
    {
        open = false;
        if (host.HasGetObjectState && host.TryGetObjectState(id, out uint physState))
        {
            open = (physState & EtherealPs) != 0;
            return true;
        }
        if (host.HasGetObjectMotionOn && host.TryGetObjectMotionOn(id, out bool isOn))
        {
            open = isOn;
            return true;
        }
        return false;
    }

    /// <summary>Open, as the door opener reads it: an unknown state counts as closed.</summary>
    internal static bool IsOpen(RynthCoreHost host, uint id) => TryIsOpen(host, id, out bool open) && open;
}
