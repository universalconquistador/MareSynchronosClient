using Dalamud.Game.ClientState.Objects.Types;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private void RegisterMcdfIpcs(string prefix)
    {
        var loadMcdf = _pi.GetIpcProvider<string, IGameObject, bool>($"{prefix}.LoadMcdf");
        loadMcdf.RegisterFunc(LoadMcdf);
        _unregisterIpcs.Add(loadMcdf.UnregisterFunc);

        var loadMcdfAsync = _pi.GetIpcProvider<string, IGameObject, Task<bool>>($"{prefix}.LoadMcdfAsync");
        loadMcdfAsync.RegisterFunc(LoadMcdfAsync);
        _unregisterIpcs.Add(loadMcdfAsync.UnregisterFunc);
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

    private Task<bool> LoadMcdfAsync(string path, IGameObject chara)
    {
        string? name = GetMcdfTargetName(chara);

        return name == null ? Task.FromResult(false) : Task.Run(() => ApplyFileAsync(path, name));
    }

    private bool LoadMcdf(string path, IGameObject chara)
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
