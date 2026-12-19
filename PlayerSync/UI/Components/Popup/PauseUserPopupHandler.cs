using Dalamud.Interface;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.WebAPI;
using System.Numerics;

namespace MareSynchronos.UI.Components.Popup;

public class PauseUserPopupHandler : IPopupHandler
{
    private readonly ApiController _apiController;
    private readonly PairReasonPopup _popup;
    private PauseMessage _request = null!;

    public PauseUserPopupHandler(ApiController apiController, UiSharedService uiSharedService, UiTheme theme)
    {
        _apiController = apiController;
        _popup = new(uiSharedService, theme, FontAwesomeIcon.Pause, "Pause");
    }

    public Vector2 PopupSize => _popup.PopupSize;

    public bool ShowClose => false;

    public void DrawContent()
    {
        var request = _request;
        if (_popup.DrawContent(_apiController.IsConnected))
        {
            _ = _apiController.PauseAsync(request, _popup.Reason);
        }
    }

    public void Open(OpenPauseUserPopupMessage message)
    {
        _request = message.Request;
        _popup.Open($"Pause {message.Request.UserData.AliasOrUID}?");
    }
}