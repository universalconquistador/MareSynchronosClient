namespace MareSynchronos.Services.VramTools;

public interface IVramSystemMonitor
{
    Task<VramSystemData?> GetSystemDataAsync(CancellationToken cancellationToken);
}
