using System.Runtime.InteropServices;

namespace MailServer.Api;

// PDH English counter names are independent of the Windows display language.
internal sealed class WindowsMonitorCounters : IDisposable
{
    private nint query;
    private readonly nint cpu;
    private readonly nint read;
    private readonly nint write;
    private bool primed;

    public WindowsMonitorCounters()
    {
        if (PdhOpenQueryW(null, 0, out query) != 0) return;
        PdhAddEnglishCounterW(query, @"\Processor(_Total)\% Processor Time", 0, out cpu);
        PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Read Bytes/sec", 0, out read);
        PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Write Bytes/sec", 0, out write);
    }

    public (double? Cpu, double? Memory, double? Read, double? Write) Collect()
    {
        var available = query != 0 && PdhCollectQueryData(query) == 0;
        double? Value(nint counter)
        {
            if (!available || !primed || counter == 0 ||
                PdhGetFormattedCounterValue(counter, 0x200, out _, out var result) != 0 || result.Status > 1)
                return null;
            return result.Value;
        }
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        var result = (Value(cpu), GlobalMemoryStatusEx(ref memory) ? (double?)memory.Load : null,
            Value(read) / 1024, Value(write) / 1024);
        primed = available;
        return result;
    }

    public void Dispose() { if (query != 0) PdhCloseQuery(query); }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue { public uint Status; public double Value; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
            TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(string? source, nuint userData, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nuint userData, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, out uint type, out CounterValue value);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
