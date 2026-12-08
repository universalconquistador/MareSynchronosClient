using System;
using System.Collections.Generic;
using System.Text;
using Dalamud.Plugin;
using Microsoft.Extensions.Logging;
using Stagehand.Api;

namespace MareSynchronos.Interop.Ipc;

public sealed class IpcCallerStagehand : IIpcCaller
{
    private readonly ILogger _logger;
    private readonly IStagehandApiConsumer _stagehandApi;

    public bool APIAvailable => AvailableApiRevision.HasValue;
    public ApiRevision? AvailableApiRevision { get; private set; } = null;
    public IStagehandApi StagehandApi => _stagehandApi;
    public event Action<bool>? ApiAvailableChanged;
    public string Description => "Design layouts with extra scene objects in the game world. Perfect for decorating venues, immersive RP, or gposing backdrops! \nUse /stagehand to get started.";
    public string RepoUrl => "https://github.com/universalconquistador/Stagehand/releases/latest/download/repo.json";

    public IpcCallerStagehand(ILogger<IpcCallerStagehand> logger, IDalamudPluginInterface dalamudPluginInterface)
    {
        _logger = logger;

        _stagehandApi = Stagehand.Api.StagehandApi.CreateIpcClient(dalamudPluginInterface);

        CheckAPI();
    }

    public void CheckAPI()
    {
        bool wasAvailable = APIAvailable;
        var isAvailable = _stagehandApi.CheckApiAvailability() == StagehandApiAvailability.Available;

        if (isAvailable)
        {
            AvailableApiRevision = _stagehandApi.GetPluginApiRevision();
            if (!wasAvailable)
            {
                _logger.LogInformation("Stagehand API rev {major}.{minor} connected.", AvailableApiRevision.Value.Major, AvailableApiRevision.Value.Minor);
                ApiAvailableChanged?.Invoke(isAvailable);
            }
        }
        else if (!isAvailable)
        {
            AvailableApiRevision = null;
            if (wasAvailable)
            {
                _logger.LogInformation("Stagehand API disconnected.");
                ApiAvailableChanged?.Invoke(isAvailable);
            }
        }
    }

    public void Dispose()
    {
        _stagehandApi.Dispose();
    }
}
