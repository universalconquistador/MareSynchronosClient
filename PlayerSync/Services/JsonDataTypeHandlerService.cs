using Dalamud.Plugin.Services;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Dto;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;


namespace PlayerSync.Services
{
    public class JsonDataTypeHandlerService : DisposableMediatorSubscriberBase, IHostedService
    {
        private readonly LifeStreamHandler _lifeStreamHandler;
        private readonly MoodlesHandler _moodlesHandler;
        private readonly CharacterSelectHandler _characterSelectHandler;
        private readonly IChatGui _chatGui;

        public JsonDataTypeHandlerService(ILogger<JsonDataTypeHandlerService> logger, MareMediator mediator, 
            MareConfigService mareConfigService, DalamudUtilService dalamudUtilService, PairManager pairManager,
            ApiController apiController, IpcManager ipcManager, IChatGui chatGui, ServerConfigurationManager serverConfigurationManager,
            IPlayerState playerState) : base(logger, mediator)
        {
            _lifeStreamHandler = new(logger, mediator, mareConfigService, dalamudUtilService, pairManager, apiController, ipcManager, chatGui);
            _moodlesHandler = new(logger, mediator, ipcManager, pairManager);
            _chatGui = chatGui;
            _characterSelectHandler = new(logger, mediator, mareConfigService, dalamudUtilService, pairManager, apiController, ipcManager, serverConfigurationManager, playerState);
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Logger.LogDebug("{name} started.", nameof(JsonDataTypeHandlerService));

            Mediator.Subscribe<JsonDataTypeMessage>(this, (msg) => ProcessJsonDataTypeDto(msg.Dto));
            _chatGui.ChatMessage += _characterSelectHandler.OnChatMessage;

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Logger.LogDebug("{name} stopped.", nameof(JsonDataTypeHandlerService));
            _chatGui.ChatMessage -= _characterSelectHandler.OnChatMessage;
            UnsubscribeAll();

            return Task.CompletedTask;
        }

        public void ProcessJsonDataTypeDto(JsonDataTypeDto dto)
        {

            switch (dto.JsonDataType)
            {
                case JsonDataType.LifestreamLocationInvite:
                    _lifeStreamHandler.LifestreamLocationInviteHandler(dto);
                    break;

                case JsonDataType.MoodlesRemote:
                    _moodlesHandler.MoodlesRemoteApplyHandler(dto);
                    break;

                case JsonDataType.CharacterSelect:
                    _characterSelectHandler.ProcessCharacterSelectMessage(dto);
                    break;

                default:
                    break;
            }
        }
    }
}
