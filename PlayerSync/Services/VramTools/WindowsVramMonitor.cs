using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using SharpGen.Runtime;
using System.Runtime.InteropServices;
using Vortice.DXGI;

namespace MareSynchronos.Services.VramTools;

// https://github.com/aers/FFXIVClientStructs/tree/main/FFXIVClientStructs/FFXIV/Client/Graphics/Kernel
// https://github.com/aers/FFXIVClientStructs/blob/main/FFXIVClientStructs/FFXIV/Client/Graphics/Kernel/Device.cs

// This uses Windows performance counters for GPU statistics and kernel32 for memory
// Vortice.DXGI is convenient as we don't have to manage as much unsafe code
internal sealed partial class WindowsVramMonitor(DalamudUtilService dalamudUtil) : IVramSystemMonitor
{
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFormatBytes = 0x00000400 | 0x00001000 | 0x00008000;

    public async Task<VramSystemData?> GetSystemDataAsync(CancellationToken cancellationToken)
    {
        // we'll try this with wine at some point
        //if (!OperatingSystem.IsWindows())
        //{
        //    return null;
        //}

        var adapter = await dalamudUtil.RunOnFrameworkThread(GetGameAdapter).WaitAsync(cancellationToken).ConfigureAwait(false);

        return adapter == null ? null : await Task.Run(() => ReadCounters(adapter.Value), cancellationToken).ConfigureAwait(false);
    }

    private static unsafe (string Name, string InstancePrefix, long DedicatedBytes, long SharedBytes)? GetGameAdapter()
    {
        // https://learn.microsoft.com/windows/win32/api/dxgi/nf-dxgi-idxgidevicesubobject-getdevice
        var graphicsDevice = Device.Instance();
        if (graphicsDevice == null || graphicsDevice->SwapChain == null || graphicsDevice->SwapChain->DXGISwapChain == null)
        {

            return null;
        }

        nint swapChainPointer = (nint)graphicsDevice->SwapChain->DXGISwapChain;
        // the wrapper disposes its own ref
        _ = Marshal.AddRef(swapChainPointer);
        using var swapChain = new IDXGISwapChain(swapChainPointer);

        try
        {
            using var device = swapChain.GetDevice<IDXGIDevice>();
            using var adapter = device.GetAdapter();
            var description = adapter.Description;
            string instancePrefix = $"luid_0x{description.Luid.HighPart:x8}_0x{description.Luid.LowPart:x8}_phys_";
            long dedicatedBytes = (long)(description.DedicatedVideoMemory + description.DedicatedSystemMemory).Value.ToUInt64();
            long sharedBytes = (long)description.SharedSystemMemory.Value.ToUInt64();

            return (description.Description, instancePrefix, dedicatedBytes, sharedBytes);
        }
        catch (SharpGenException)
        {

            return null;
        }
    }

    private static unsafe VramSystemData? ReadCounters((string Name, string InstancePrefix, long DedicatedBytes, long SharedBytes) adapter)
    {
        if (PdhOpenQuery(0, 0, out nint query) != 0)
        {

            return null;
        }

        try
        {
            // https://learn.microsoft.com/windows/win32/api/pdh/nf-pdh-pdhgetformattedcounterarrayw
            if (PdhAddEnglishCounter(query, @"\GPU Adapter Memory(*)\Dedicated Usage", 0, out nint dedicatedCounter) != 0 || PdhAddEnglishCounter(query, @"\GPU Adapter Memory(*)\Shared Usage", 0, out nint sharedCounter) != 0)
            {
                return null;
            }

            bool hasGameCounter = PdhAddEnglishCounter(query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out nint gameCounter) == 0;
            if (PdhCollectQueryData(query) != 0)
            {
                return null;
            }

            long? dedicatedUsed = ReadMemoryCounter(dedicatedCounter, adapter.InstancePrefix);
            long? sharedUsed = ReadMemoryCounter(sharedCounter, adapter.InstancePrefix);
            MemoryStatus memory = new() { Length = (uint)sizeof(MemoryStatus) };
            if (!dedicatedUsed.HasValue || !sharedUsed.HasValue || GlobalMemoryStatusEx(ref memory) == 0)
            {
                return null;
            }

            long? gameDedicatedUsed = hasGameCounter ? ReadMemoryCounter(gameCounter, $"pid_{Environment.ProcessId}_{adapter.InstancePrefix}") : null;

            return new VramSystemData(adapter.Name, adapter.DedicatedBytes, dedicatedUsed.Value, adapter.SharedBytes, sharedUsed.Value, (long)memory.TotalPhysical, (long)memory.AvailablePhysical, gameDedicatedUsed);
        }
        finally
        {
            _ = PdhCloseQuery(query);
        }
    }

    private static unsafe long? ReadMemoryCounter(nint counter, string instancePrefix)
    {
        uint bytes = 0;
        if (PdhGetFormattedCounterArray(counter, PdhFormatBytes, ref bytes, out _, null) != PdhMoreData || bytes == 0)
        {
            return null;
        }

        var buffer = (CounterItem*)NativeMemory.Alloc(bytes);
        try
        {
            if (PdhGetFormattedCounterArray(counter, PdhFormatBytes, ref bytes, out uint count, buffer) != 0)
            {
                return null;
            }

            long? total = null;
            for (int i = 0; i < count; i++)
            {
                var item = buffer[i];
                if (item.Name == null || !MemoryMarshal.CreateReadOnlySpanFromNullTerminated(item.Name).StartsWith(instancePrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (item.Status > 1 || item.Bytes < 0)
                {
                    return null;
                }

                total = (total ?? 0) + item.Bytes;
            }

            return total;
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CounterItem
    {
        public char* Name;
        public uint Status;
        public long Bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    // pdh is the windows performance data helper
    // https://learn.microsoft.com/en-us/windows/win32/api/_perf/
    // https://learn.microsoft.com/en-us/windows/win32/perfctrs/performance-counters-functions
    // https://stackoverflow.com/questions/77643749/getting-gpu-usage-statistics-with-pdh

    [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW")]
    private static partial uint PdhOpenQuery(nint dataSource, nuint userData, out nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounter(nint query, string path, nuint userData, out nint counter);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static unsafe partial uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint bufferSize, out uint itemCount, CounterItem* buffer);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(nint query);

    // https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/nf-sysinfoapi-globalmemorystatusex
    // https://www.pinvoke.net/default.aspx/kernel32/GlobalMemoryStatusEx.html

    [LibraryImport("kernel32.dll")]
    private static partial int GlobalMemoryStatusEx(ref MemoryStatus status);
}
