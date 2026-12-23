using System.Globalization;
using System.Runtime.InteropServices;

namespace RustToolkit;

internal sealed record GraphicsAdapter(string Key, string Name, uint VendorId, double DedicatedMiB, double SharedMiB);

internal sealed class GraphicsTelemetry : IDisposable
{
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFormatDouble = 0x00000200;
    private const uint PdhNoCap100 = 0x00008000;
    private const double MiB = 1048576;
    private readonly GraphicsAdapter[] adapters;
    private IntPtr query;
    private IntPtr engine, dedicated, shared;
    private IntPtr buffer;
    private uint capacity;

    internal GraphicsTelemetry()
    {
        adapters = ReadAdapters();
        if (adapters.Length == 0 || PdhOpenQuery(null, UIntPtr.Zero, out query) != 0) return;
        engine = Add(@"\GPU Engine(*)\Utilization Percentage");
        dedicated = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
        shared = Add(@"\GPU Adapter Memory(*)\Shared Usage");
        PdhCollectQueryData(query);
    }

    private IntPtr Add(string path) =>
        PdhAddEnglishCounter(query, path, UIntPtr.Zero, out IntPtr counter) == 0 ? counter : IntPtr.Zero;

    internal IReadOnlyList<GpuSample> Sample()
    {
        var engines = new Dictionary<(string Adapter, int Physical, int Engine), double>();
        var dedicatedUsage = new Dictionary<string, double>();
        var sharedUsage = new Dictionary<string, double>();
        if (query != IntPtr.Zero && PdhCollectQueryData(query) == 0)
        {
            Read(engine, PdhFormatDouble | PdhNoCap100, (name, value) =>
            {
                GraphicsAdapter? adapter = MatchAdapter(name);
                if (adapter is null || !ReadIndex(name, "_phys_", out int physical)
                    || !ReadIndex(name, "_eng_", out int engineIndex)) return;
                var key = (adapter.Key, physical, engineIndex);
                engines[key] = engines.GetValueOrDefault(key) + value;
            });
            Read(dedicated, PdhFormatDouble, (name, value) => AddMemory(dedicatedUsage, name, value));
            Read(shared, PdhFormatDouble, (name, value) => AddMemory(sharedUsage, name, value));
        }

        var samples = new List<GpuSample>(adapters.Length);
        foreach (var adapter in adapters)
        {
            double? utilization = null;
            foreach (var item in engines)
                if (item.Key.Adapter == adapter.Key)
                    utilization = Math.Max(utilization ?? 0, Math.Clamp(item.Value, 0, 100));
            samples.Add(new GpuSample(adapter.Key, adapter.Name, adapter.VendorId, utilization,
                dedicatedUsage.TryGetValue(adapter.Key, out double used) ? used / MiB : null,
                adapter.DedicatedMiB, sharedUsage.TryGetValue(adapter.Key, out double sharedUsed) ? sharedUsed / MiB : null,
                adapter.SharedMiB, null, null));
        }
        return samples;
    }

    private GraphicsAdapter? MatchAdapter(string instance)
    {
        int start = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        foreach (var adapter in adapters)
            if (instance.AsSpan(start).StartsWith(adapter.Key, StringComparison.OrdinalIgnoreCase))
                return adapter;
        return null;
    }

    private static bool ReadIndex(string name, string marker, out int index)
    {
        index = 0;
        int start = name.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return false;
        ReadOnlySpan<char> value = name.AsSpan(start + marker.Length);
        int end = value.IndexOf('_');
        if (end >= 0) value = value[..end];
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }

    private void AddMemory(Dictionary<string, double> memory, string name, double value)
    {
        GraphicsAdapter? adapter = MatchAdapter(name);
        if (adapter is not null) memory[adapter.Key] = memory.GetValueOrDefault(adapter.Key) + value;
    }

    private void Read(IntPtr counter, uint format, Action<string, double> receive)
    {
        if (counter == IntPtr.Zero) return;
        uint bytes = capacity;
        uint result = PdhGetFormattedCounterArray(counter, format, ref bytes, out uint count, buffer);
        if (result == PdhMoreData && bytes > 0 && bytes <= 16 * 1024 * 1024)
        {
            // One reusable buffer for all counters avoids a native allocation on every sample.
            if (bytes > capacity)
            {
                IntPtr replacement = Marshal.AllocHGlobal((int)bytes);
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                buffer = replacement;
                capacity = bytes;
            }
            bytes = capacity;
            result = PdhGetFormattedCounterArray(counter, format, ref bytes, out count, buffer);
        }
        if (result != 0 || buffer == IntPtr.Zero) return;
        int itemSize = Marshal.SizeOf<CounterItem>();
        if (count > capacity / itemSize) return;
        for (int i = 0; i < (int)count; i++)
        {
            CounterItem item = Marshal.PtrToStructure<CounterItem>(IntPtr.Add(buffer, i * itemSize));
            if (item.Status > 1 || !double.IsFinite(item.Value) || item.Value < 0) continue;
            string? name = Marshal.PtrToStringUni(item.Name);
            if (name is not null) receive(name, item.Value);
        }
    }

    private static GraphicsAdapter[] ReadAdapters()
    {
        Guid factoryId = new("770AAE78-F26F-4DBA-A829-253C83D1B387");
        if (CreateDXGIFactory1(ref factoryId, out IntPtr factory) < 0 || factory == IntPtr.Zero) return [];
        var adapters = new List<GraphicsAdapter>();
        try
        {
            // IDXGIFactory1::EnumAdapters1 and IDXGIAdapter1::GetDesc1 are read-only.
            var enumerate = Method<EnumerateAdapter>(factory, 12);
            for (uint index = 0; ; index++)
            {
                if (enumerate(factory, index, out IntPtr adapter) < 0 || adapter == IntPtr.Zero) break;
                try
                {
                    var getDescription = Method<GetAdapterDescription>(adapter, 10);
                    if (getDescription(adapter, out AdapterDescription description) < 0 || (description.Flags & 2) != 0)
                        continue;
                    string key = $"luid_0x{unchecked((uint)description.LuidHigh):x8}_0x{description.LuidLow:x8}";
                    adapters.Add(new GraphicsAdapter(key, description.Description.Trim(), description.VendorId,
                        description.DedicatedVideoMemory.ToUInt64() / MiB, description.SharedSystemMemory.ToUInt64() / MiB));
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return adapters.OrderByDescending(adapter => adapter.DedicatedMiB).ToArray();
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    public void Dispose()
    {
        if (query != IntPtr.Zero)
        {
            PdhCloseQuery(query);
            query = IntPtr.Zero;
        }
        if (buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(buffer);
            buffer = IntPtr.Zero;
            capacity = 0;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumerateAdapter(IntPtr factory, uint index, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDescription(IntPtr adapter, out AdapterDescription description);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubsystemId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public IntPtr Name;
        public uint Status;
        public double Value;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid factoryId, out IntPtr factory);
    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, UIntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, UIntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bytes, out uint count, IntPtr buffer);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
