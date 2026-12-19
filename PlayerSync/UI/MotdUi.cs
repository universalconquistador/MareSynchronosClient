using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.Services;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace MareSynchronos.UI;

internal sealed class MotdUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly ServerConfigurationManager _serverManager;
    private readonly UiTheme _theme;
    private Task<ApiController.MotdFeed?>? _request;
    private int _nextMessage;
    private ApiController.MotdMessage? _message;
    private bool _opening;

    public MotdUi(ILogger<MotdUi> logger, MareMediator mediator, PerformanceCollectorService performanceCollectorService,
        ApiController apiController, ServerConfigurationManager serverManager, UiTheme theme)
        : base(logger, mediator, "PlayerSync Message of the Day###PlayerSyncMotd", performanceCollectorService)
    {
        _apiController = apiController;
        _serverManager = serverManager;
        _theme = theme;
        Flags = ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoResize;
        ShowCloseButton = true;
    }

    public override void PreOpenCheck()
    {
        if (IsOpen)
        {
            return;
        }

        var request = _apiController.MotdRequest;
        if (_request != request)
        {
            _request = request;
            _nextMessage = 0;
        }

        if (request?.IsCompletedSuccessfully != true || request.Result is not { } feed || _nextMessage >= feed.Messages.Count || feed.ConnectionToken.IsCancellationRequested || !_apiController.IsConnected)
        {
            return;
        }

        var server = _serverManager.CurrentServer;
        if (!string.Equals(feed.ServiceUrl, server.ServerUri, StringComparison.Ordinal))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        while (_nextMessage < feed.Messages.Count)
        {
            var message = feed.Messages[_nextMessage++];
            if (message.Sequence > server.LatestMotd && message.IsValidAt(now))
            {
                _message = message;
                _opening = true;
                IsOpen = true;

                return;
            }
        }
    }

    public override void PreDraw()
    {
        base.PreDraw();
        if (_opening)
        {
            var viewport = ImGui.GetMainViewport();
            ImGui.SetNextWindowSize(Vector2.Min(UiScale.ScaledVector(560f, 250f), viewport.WorkSize * 0.9f), ImGuiCond.Always);
            ImGui.SetNextWindowPos(viewport.WorkPos + viewport.WorkSize * 0.5f, ImGuiCond.Always, new Vector2(0.5f));
            ImGui.SetNextWindowCollapsed(false, ImGuiCond.Always);
        }
    }

    protected override void DrawInternal()
    {
        if (_message is not { } message)
        {
            IsOpen = false;

            return;
        }

        if (_opening)
        {
            var feed = _request?.Result;
            var server = _serverManager.CurrentServer;
            if (feed == null || feed.ConnectionToken.IsCancellationRequested || !_apiController.IsConnected || !message.IsValidAt(DateTimeOffset.UtcNow) || message.Sequence <= server.LatestMotd 
                || !string.Equals(feed.ServiceUrl, server.ServerUri, StringComparison.Ordinal))
            {
                IsOpen = false;

                return;
            }

            server.LatestMotd = message.Sequence;
            _serverManager.Save();
            _opening = false;
        }

        using var theme = _theme.PushWindowStyle();
        using (var content = ImRaii.Child("##MotdContent", new Vector2(0, -ImGui.GetFrameHeightWithSpacing()), false))
        {
            if (content)
            {
                using (_theme.FontHeading?.Push())
                {
                    UiSharedService.TextWrapped(message.Title);
                }
                ImGui.Spacing();
                UiSharedService.TextWrapped(message.Text);
            }
        }

        float buttonWidth = ImGui.CalcTextSize("Close").X + ImGui.GetStyle().FramePadding.X * 2f;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, ImGui.GetContentRegionAvail().X - buttonWidth));
        if (ImGui.Button("Close"))
        {
            IsOpen = false;
        }
    }
}
