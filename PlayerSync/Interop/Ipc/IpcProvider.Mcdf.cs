using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Ipc;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private ICallGateProvider[] _legacyIpcs = [];

    private void RegisterLegacyIpcs()
    {
        var loadMcdf = _pi.GetIpcProvider<string, IGameObject, bool>("MareSynchronos.LoadMcdf");
        loadMcdf.RegisterFunc(LoadMcdf);

        var loadMcdfAsync = _pi.GetIpcProvider<string, IGameObject, Task<bool>>("MareSynchronos.LoadMcdfAsync");
        loadMcdfAsync.RegisterFunc(LoadMcdfAsync);

        var handledAddresses = _pi.GetIpcProvider<List<nint>>("MareSynchronos.GetHandledAddresses");
        handledAddresses.RegisterFunc(GetHandledAddresses);

        _legacyIpcs = [loadMcdf, loadMcdfAsync, handledAddresses];
    }

    private string? GetMcdfTargetName(IGameObject chara)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (chara is not ICharacter character || !character.IsValid())
        {
            return null;
        }

        return _dalamudUtil.GetCharacterFromObjectTableByIndex(character.ObjectIndex)?.Name.ToString();
    }

    public Task<bool> LoadMcdfAsync(string path, IGameObject chara)
    {
        string? name = GetMcdfTargetName(chara);

        return name == null ? Task.FromResult(false) : Task.Run(() => ApplyFileAsync(path, name));
    }

    public bool LoadMcdf(string path, IGameObject chara)
    {
        string? name = GetMcdfTargetName(chara);
        if (name == null)
        {
            return false;
        }

        _ = Task.Run(() => ApplyFileAsync(path, name));

        return true;
    }

    private async Task<bool> ApplyFileAsync(string path, string name)
    {
        var header = await _charaDataManager.LoadMcdf(path).ConfigureAwait(false);
        _charaDataManager.McdfApplyToTarget(name, header);

        return true;
    }
}
