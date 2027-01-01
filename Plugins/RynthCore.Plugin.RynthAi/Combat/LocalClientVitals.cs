// ============================================================================
//  RynthSuite - Combat/LocalClientVitals.cs
//  "Also heal my other clients" (2027-01-01, the fork owner): Heal Others only knows
//  fellowship members, because the fellowship is where the server sends other players'
//  vitals. Characters played on the SAME computer can tell each other directly.
//
//  Every RynthAi client writes its own character's id, name and vitals into a small
//  block of shared memory (no file, nothing on disk) twice a second. A healer with the
//  setting on reads the other clients' entries and Heal Others treats them as it treats
//  fellowship members (BuffManager.HealOthers.cs: the same lines, range and sight).
//
//  An entry older than MaxAgeMs is ignored: a client that closed or logged off stops
//  being a target a few seconds later.
// ============================================================================
using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;

namespace RynthCore.Plugin.RynthAi;

internal readonly record struct LocalVital(uint Id, string Name, uint MaxHealth, uint Health, uint MaxStamina, uint Stamina, uint MaxMana, uint Mana);

/// <summary>Where the clients on this computer leave their vitals for each other.</summary>
internal interface ILocalVitalsStore
{
    /// <summary>This client's character, now.</summary>
    void Publish(int pid, LocalVital v, long nowMs);
    /// <summary>The other clients' characters, entries no older than <paramref name="maxAgeMs"/>.</summary>
    List<LocalVital> ReadOthers(int pid, long nowMs, long maxAgeMs);
    /// <summary>This client has no character in the world any more.</summary>
    void Withdraw(int pid);
}

internal static class LocalClientVitals
{
    public const long PublishEveryMs = 500;
    public const long MaxAgeMs = 3000;
    /// <summary>A member cast at whose numbers did not move (a fizzle, a resist) is looked at again after this.</summary>
    public const double HeldAfterCastMs = 4000;

    public static long WallMs() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

    private static ILocalVitalsStore? _store;
    /// <summary>The store in use: shared memory in the game, a stand-in in tests.</summary>
    public static ILocalVitalsStore Store
    {
        get => _store ??= new SharedMemoryVitalsStore();
        set => _store = value;
    }
}

/// <summary>Shared memory, one fixed record per client. Windows only (a named mapping).</summary>
internal sealed class SharedMemoryVitalsStore : ILocalVitalsStore
{
    private const string MapName = "Local\\RynthAi.LocalVitals.v1";
    private const string LockName = "Local\\RynthAi.LocalVitals.v1.lock";
    internal const int Slots = 32, RecordBytes = 96, NameBytes = 48;
    // record: pid int @0, id uint @4, stamp long @8, maxH @16, H @20, maxS @24, S @28, maxM @32, M @36, nameLen int @40, name @44..92

    private MemoryMappedFile? _map;
    private MemoryMappedViewAccessor? _view;
    private Mutex? _lock;
    private bool _failed;

    private bool Open()
    {
        if (_view != null) return true;
        if (_failed) return false;
        try
        {
            _map = MemoryMappedFile.CreateOrOpen(MapName, Slots * RecordBytes);
            _view = _map.CreateViewAccessor(0, Slots * RecordBytes);
            _lock = new Mutex(false, LockName);
            return true;
        }
        catch { _failed = true; return false; }
    }

    private bool Enter()
    {
        try { return _lock!.WaitOne(50); }
        catch (AbandonedMutexException) { return true; }   // a client died holding it: it is ours now
        catch { return false; }
    }

    public void Publish(int pid, LocalVital v, long nowMs)
    {
        if (!Open() || !Enter()) return;
        try
        {
            var a = _view!;
            int mine = -1, free = -1;
            for (int i = 0; i < Slots; i++)
            {
                int o = i * RecordBytes;
                int p = a.ReadInt32(o);
                if (p == pid) { mine = i; break; }
                if (free < 0 && (p == 0 || nowMs - a.ReadInt64(o + 8) > 60000)) free = i;   // empty, or a client gone a minute
            }
            int slot = mine >= 0 ? mine : free;
            if (slot < 0) return;
            int at = slot * RecordBytes;
            byte[] name = Encoding.UTF8.GetBytes(v.Name ?? "");
            int n = Math.Min(name.Length, NameBytes);
            a.Write(at, pid); a.Write(at + 4, v.Id); a.Write(at + 8, nowMs);
            a.Write(at + 16, v.MaxHealth); a.Write(at + 20, v.Health);
            a.Write(at + 24, v.MaxStamina); a.Write(at + 28, v.Stamina);
            a.Write(at + 32, v.MaxMana); a.Write(at + 36, v.Mana);
            a.Write(at + 40, n);
            a.WriteArray(at + 44, name, 0, n);
        }
        catch { }
        finally { try { _lock!.ReleaseMutex(); } catch { } }
    }

    public List<LocalVital> ReadOthers(int pid, long nowMs, long maxAgeMs)
    {
        var list = new List<LocalVital>();
        if (!Open() || !Enter()) return list;
        try
        {
            var a = _view!;
            var name = new byte[NameBytes];
            for (int i = 0; i < Slots; i++)
            {
                int o = i * RecordBytes;
                int p = a.ReadInt32(o);
                if (p == 0 || p == pid) continue;
                long age = nowMs - a.ReadInt64(o + 8);
                if (age < -5000 || age > maxAgeMs) continue;
                uint id = a.ReadUInt32(o + 4);
                if (id == 0) continue;
                int n = Math.Max(0, Math.Min(NameBytes, a.ReadInt32(o + 40)));
                a.ReadArray(o + 44, name, 0, n);
                list.Add(new LocalVital(id, Encoding.UTF8.GetString(name, 0, n),
                    a.ReadUInt32(o + 16), a.ReadUInt32(o + 20), a.ReadUInt32(o + 24), a.ReadUInt32(o + 28), a.ReadUInt32(o + 32), a.ReadUInt32(o + 36)));
            }
        }
        catch { }
        finally { try { _lock!.ReleaseMutex(); } catch { } }
        return list;
    }

    public void Withdraw(int pid)
    {
        if (_view == null || !Enter()) return;
        try
        {
            var a = _view!;
            for (int i = 0; i < Slots; i++)
                if (a.ReadInt32(i * RecordBytes) == pid) { a.Write(i * RecordBytes, 0); a.Write(i * RecordBytes + 4, 0u); }
        }
        catch { }
        finally { try { _lock!.ReleaseMutex(); } catch { } }
    }
}

/// <summary>Tests: several "clients" in one process.</summary>
internal sealed class MemoryVitalsStore : ILocalVitalsStore
{
    private readonly Dictionary<int, (LocalVital V, long At)> _by = new();
    public void Publish(int pid, LocalVital v, long nowMs) => _by[pid] = (v, nowMs);
    public List<LocalVital> ReadOthers(int pid, long nowMs, long maxAgeMs)
    {
        var list = new List<LocalVital>();
        foreach (var kv in _by) if (kv.Key != pid && nowMs - kv.Value.At <= maxAgeMs && kv.Value.V.Id != 0) list.Add(kv.Value.V);
        return list;
    }
    public void Withdraw(int pid) => _by.Remove(pid);
}
