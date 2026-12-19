using MareSynchronos.API.Dto;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;


namespace PlayerSync.Services
{
    public class MoodlesHandler : DisposableMediatorSubscriberBase
    {
        private readonly IpcManager _ipcManager;
        private readonly PairManager _pairManager;

        public MoodlesHandler(ILogger logger, MareMediator mediator, IpcManager ipcManager, PairManager pairManager) : base(logger, mediator)
        {
            _ipcManager = ipcManager;
            _pairManager = pairManager;
        }

        public void MoodlesRemoteApplyHandler(JsonDataTypeDto dto)
        {
            if (!_ipcManager.Moodles.APIAvailable)
                return;

            var data = dto.JsonData;
            //if (string.IsNullOrWhiteSpace(data))
            //    return;

            var pair = _pairManager.GetPairByUID(dto.UserData.UID);
            if (pair == null)
                return;

            Logger.LogDebug("Player {player} requests to apply remote moodles data {data}", pair.PlayerName, data);
            _ = _ipcManager.Moodles.ApplyMoodlesByString(data).ConfigureAwait(false);
        }
    }
}
