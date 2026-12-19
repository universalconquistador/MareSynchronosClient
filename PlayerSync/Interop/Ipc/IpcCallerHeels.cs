using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop.Ipc;

public sealed class IpcCallerHeels : IIpcCaller
{
    private readonly ILogger<IpcCallerHeels> _logger;
    private readonly MareMediator _mareMediator;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ICallGateSubscriber<(int, int)> _heelsGetApiVersion;
    private readonly ICallGateSubscriber<string> _heelsGetOffset;
    private readonly ICallGateSubscriber<string, object?> _heelsOffsetUpdate;
    private readonly ICallGateSubscriber<int, string, object?> _heelsRegisterPlayer;
    private readonly ICallGateSubscriber<int, object?> _heelsUnregisterPlayer;

    public IpcCallerHeels(ILogger<IpcCallerHeels> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil, MareMediator mareMediator)
    {
        _logger = logger;
        _mareMediator = mareMediator;
        _dalamudUtil = dalamudUtil;
        _heelsGetApiVersion = pi.GetIpcSubscriber<(int, int)>("SimpleHeels.ApiVersion");
        _heelsGetOffset = pi.GetIpcSubscriber<string>("SimpleHeels.GetLocalPlayer");
        _heelsRegisterPlayer = pi.GetIpcSubscriber<int, string, object?>("SimpleHeels.RegisterPlayer");
        _heelsUnregisterPlayer = pi.GetIpcSubscriber<int, object?>("SimpleHeels.UnregisterPlayer");
        _heelsOffsetUpdate = pi.GetIpcSubscriber<string, object?>("SimpleHeels.LocalChanged");

        _heelsOffsetUpdate.Subscribe(HeelsOffsetChange);

        CheckAPI();
    }

    public bool APIAvailable { get; private set; } = false;
    public string Description => "Adjust the position of your character model";
    public string RepoUrl => "https://raw.githubusercontent.com/Ottermandias/SeaOfStars/main/repo.json";

    private void HeelsOffsetChange(string offset)
    {
        _mareMediator.Publish(new HeelsOffsetMessage());
    }

    public string GetOffsetOnFramework()
    {
        if (!APIAvailable)
        {
            return string.Empty;
        }
        try
        {
            return _heelsGetOffset.InvokeFunc();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Heels IPC failed!");

            return string.Empty;
        }
    }

    public bool SetOffsetForPlayerOnFramework(ushort index, string data)
    {
        if (!APIAvailable) return false;

        _heelsRegisterPlayer.InvokeAction(index, data);

        return true;
    }

    public unsafe bool RestoreOffsetForPlayerFromFramework(nint address)
    {
        if (!APIAvailable)
        {
            return false;
        }

        _heelsUnregisterPlayer.InvokeAction(((BattleChara*)address)->ObjectIndex);

        return true;
    }

    public void CheckAPI()
    {
        try
        {
            APIAvailable = _heelsGetApiVersion.InvokeFunc() is { Item1: 2, Item2: >= 1 };
        }
        catch
        {
            APIAvailable = false;
        }
    }

    public void Dispose()
    {
        _heelsOffsetUpdate.Unsubscribe(HeelsOffsetChange);
    }
}
