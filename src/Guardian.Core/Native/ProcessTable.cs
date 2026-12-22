using System.Runtime.InteropServices;

namespace Guardian.Core.Native;

public readonly record struct RawProcess(uint Pid, uint ParentPid, long CreateTime, long CpuTicks, ulong WorkingSet, ulong PrivateBytes, ulong ReadBytes, ulong WriteBytes, string Name);

/// <summary>以單次 NtQuerySystemInformation 取得所有程序，不需逐一開啟 handle。</summary>
public sealed unsafe class ProcessTable
{
    private byte[] _buffer = new byte[512 * 1024];
    private readonly Dictionary<(uint, long), string> _names = [];

    public bool Read(List<RawProcess> into)
    {
        into.Clear();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            fixed (byte* p = _buffer)
            {
                var status = Kernel32.NtQuerySystemInformation(5, p, (uint)_buffer.Length, out var needed);
                if (status == unchecked((int)0xC0000004)) { _buffer = new byte[needed + 64 * 1024]; continue; }
                if (status < 0) return false;
                var entry = p;
                while (true)
                {
                    var pid = (uint)*(ulong*)(entry + 80);
                    var created = *(long*)(entry + 32);
                    if (pid != 0)
                    {
                        if (!_names.TryGetValue((pid, created), out var name))
                        {
                            var length = *(ushort*)(entry + 56) / 2;
                            var chars = *(char**)(entry + 64);
                            _names[(pid, created)] = name = chars is null || length == 0 ? "System" : new string(chars, 0, length);
                        }
                        into.Add(new RawProcess(pid, (uint)*(ulong*)(entry + 88), created, *(long*)(entry + 40) + *(long*)(entry + 48),
                            *(ulong*)(entry + 144), *(ulong*)(entry + 200), *(ulong*)(entry + 232), *(ulong*)(entry + 240), name));
                    }
                    var next = *(uint*)entry;
                    if (next == 0) break;
                    entry += next;
                }
                if (_names.Count > into.Count * 2 + 64)
                {
                    var live = new HashSet<(uint, long)>(into.Count);
                    foreach (var x in into) live.Add((x.Pid, x.CreateTime));
                    foreach (var key in _names.Keys.Where(k => !live.Contains(k)).ToList()) _names.Remove(key);
                }
                return true;
            }
        }
        return false;
    }

    public static string? TryGetPath(uint pid)
    {
        var handle = Kernel32.OpenProcess(Kernel32.ProcessQueryLimitedInformation, false, pid);
        if (handle == 0) return null;
        try
        {
            char* buffer = stackalloc char[1024];
            uint size = 1024;
            return Kernel32.QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally { Kernel32.CloseHandle(handle); }
    }
}
