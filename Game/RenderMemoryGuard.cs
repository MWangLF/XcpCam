using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using XcpCam.Core;

namespace XcpCam;

/// <summary>Sample commit headroom before starting and throughout long renders. No forced GC in the host.</summary>
internal sealed class RenderMemoryGuard : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private long _baseline, _lastCheck;

    public void Check()
    {
        long now = Environment.TickCount64;
        if(_baseline != 0 && now - _lastCheck < 500) return;
        _lastCheck = now;
        _process.Refresh();
        long current = _process.PrivateMemorySize64;
        if(_baseline == 0) _baseline = current;
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        const long mb = 1024 * 1024;
        if(!GlobalMemoryStatusEx(ref memory) || memory.AvailablePhysical < 1536 * mb ||
            memory.AvailableCommit < 3072 * mb || current - _baseline > 1536 * mb)
            throw new InvalidOperationException(I18n.T("render.memory", memory.AvailablePhysical / mb,
                memory.AvailableCommit / mb, (current - _baseline) / mb));
    }

    public void Dispose() => _process.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit;
        public ulong TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
