using Dalamud.Interface;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.WebAPI;
using System.Numerics;

namespace MareSynchronos.UI.Components.Popup;

public class BlockUserPopupHandler : IPopupHandler
{
    private readonly ApiController _apiController;
    private readonly PairReasonPopup _popup;
    private OpenBlockUserPopupMessage _request = null!;

    public BlockUserPopupHandler(ApiController apiController, UiSharedService uiSharedService, UiTheme theme)
    {
        _apiController = apiController;
        _popup = new(uiSharedService, theme, FontAwesomeIcon.Ban, "Block");
    }

    public Vector2 PopupSize => _popup.PopupSize;

    public bool ShowClose => false;

    public void DrawContent()
    {
        var request = _request;
        if (_popup.DrawContent(_apiController.IsConnected))
        {
            var reason = string.IsNullOrWhiteSpace(_popup.Reason) ? null : _popup.Reason;
            var task = _apiController.UserBlockPair(new(request.User, IsBlocked: true, Reason: reason));
            request.OnBlockStarted?.Invoke(task);
        }
    }

    public void Open(OpenBlockUserPopupMessage message)
    {
        _request = message;
        _popup.Open($"Add {message.User.AliasOrUID} to your blocklist? This will remove any direct pairing.");
    }
}