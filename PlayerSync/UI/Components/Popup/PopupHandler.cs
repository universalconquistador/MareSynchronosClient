using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI.ModernUi;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace MareSynchronos.UI.Components.Popup;

public class PopupHandler : WindowMediatorSubscriberBase
{
    protected bool _openPopup = false;
    private readonly HashSet<IPopupHandler> _handlers;
    private readonly UiSharedService _uiSharedService;
    private readonly IpcGenericPluginProvider _genericPluginProvider;
    private readonly UiTheme _theme;
    private (string InternalName, string DisplayName, Task Completion)? _onlineDirectPairAccessRequest;
    private IPopupHandler? _currentHandler = null;

    public PopupHandler(ILogger<PopupHandler> logger, MareMediator mediator, IEnumerable<IPopupHandler> popupHandlers,
        PerformanceCollectorService performanceCollectorService, UiSharedService uiSharedService, IpcGenericPluginProvider genericPluginProvider, UiTheme theme)
        : base(logger, mediator, "PlayerSyncPopupHandler", performanceCollectorService)
    {
        Flags = ImGuiWindowFlags.NoBringToFrontOnFocus
          | ImGuiWindowFlags.NoDecoration
          | ImGuiWindowFlags.NoInputs
          | ImGuiWindowFlags.NoSavedSettings
          | ImGuiWindowFlags.NoBackground
          | ImGuiWindowFlags.NoMove
          | ImGuiWindowFlags.NoNav
          | ImGuiWindowFlags.NoTitleBar
          | ImGuiWindowFlags.NoFocusOnAppearing;

        IsOpen = true;

        _handlers = popupHandlers.ToHashSet();

        Mediator.Subscribe<OpenBanUserPopupMessage>(this, (msg) =>
        {
            _openPopup = true;
            _currentHandler = _handlers.OfType<BanUserPopupHandler>().Single();
            ((BanUserPopupHandler)_currentHandler).Open(msg);
            IsOpen = true;
        });

        Mediator.Subscribe<OpenBlockUserPopupMessage>(this, msg =>
        {
            var handler = _handlers.OfType<BlockUserPopupHandler>().Single();
            handler.Open(msg);
            _currentHandler = handler;
            _openPopup = true;
            IsOpen = true;
        });

        Mediator.Subscribe<OpenPauseUserPopupMessage>(this, msg =>
        {
            var handler = _handlers.OfType<PauseUserPopupHandler>().Single();
            handler.Open(msg);
            _currentHandler = handler;
            _openPopup = true;
            IsOpen = true;
        });

        _uiSharedService = uiSharedService;
        _genericPluginProvider = genericPluginProvider;
        DisableWindowSounds = true;
        _theme = theme;
    }

    protected override void DrawInternal()
    {
        using var _ = _theme.PushWindowStyle();

        string accessPopupName = "Direct Pair Access";
        if (_onlineDirectPairAccessRequest == null && !_openPopup && !ImGui.IsPopupOpen(WindowName))
        {
            _onlineDirectPairAccessRequest = _genericPluginProvider.GetPendingOnlineDirectPairAccess();
            if (_onlineDirectPairAccessRequest != null)
            {
                ImGui.OpenPopup(accessPopupName);
            }
        }

        if (_onlineDirectPairAccessRequest != null)
        {
            var request = _onlineDirectPairAccessRequest.Value;
            ImGui.SetNextWindowSize(new Vector2(500, 0) * ImGuiHelpers.GlobalScale);
            ImGui.SetNextWindowPos(ImGui.GetWindowViewport().Size / 2, ImGuiCond.Always, new Vector2(0.5f));
            if (ImGui.BeginPopupModal(accessPopupName, UiSharedService.PopupWindowFlags | ImGuiWindowFlags.AlwaysAutoResize))
            {
                UiSharedService.TextWrapped($"Allow {request.DisplayName} ({request.InternalName}) to access your Direct Pair UIDs?");
                UiSharedService.TextWrapped("You can revoke access in Settings > Service > Privacy & Access > Plugin Access.");
                ImGui.Separator();

                var allow = _uiSharedService.IconTextButton(FontAwesomeIcon.Check, "Allow");
                ImGui.SameLine();
                var deny = _uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Deny");
                if (allow || deny)
                {
                    _genericPluginProvider.ResolveOnlineDirectPairAccess(request, allow);
                }

                if (request.Completion.IsCompleted)
                {
                    _onlineDirectPairAccessRequest = null;
                    ImGui.CloseCurrentPopup();
                }

                ImGui.EndPopup();
            }
            else if (!ImGui.IsPopupOpen(accessPopupName))
            {
                _genericPluginProvider.ResolveOnlineDirectPairAccess(request, false);
                _onlineDirectPairAccessRequest = null;
            }

            return;
        }

        if (_currentHandler == null) return;

        if (_openPopup)
        {
            ImGui.OpenPopup(WindowName);
            _openPopup = false;
        }

        if (!ImGui.IsPopupOpen(WindowName)) return;

        var viewportSize = ImGui.GetWindowViewport().Size;
        ImGui.SetNextWindowSize(_currentHandler!.PopupSize * ImGuiHelpers.GlobalScale);
        ImGui.SetNextWindowPos(viewportSize / 2, ImGuiCond.Always, new Vector2(0.5f));
        using var popup = ImRaii.Popup(WindowName, ImGuiWindowFlags.Modal);
        if (!popup) return;
        _currentHandler.DrawContent();
        if (_currentHandler.ShowClose)
        {
            ImGui.Separator();
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Close"))
            {
                ImGui.CloseCurrentPopup();
            }
        }
    }
}