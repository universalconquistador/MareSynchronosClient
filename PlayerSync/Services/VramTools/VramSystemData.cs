namespace MareSynchronos.Services.VramTools;

public sealed record VramSystemData(string AdapterName, long DedicatedTotalBytes, long DedicatedUsedBytes, long SharedTotalBytes, long SharedUsedBytes,
    long TotalPhysicalBytes, long AvailablePhysicalBytes, long? GameDedicatedUsedBytes = null);
