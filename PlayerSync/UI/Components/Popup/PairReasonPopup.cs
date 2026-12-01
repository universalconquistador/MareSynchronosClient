using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MareSynchronos.UI.ModernUi;
using System.Numerics;

namespace MareSynchronos.UI.Components.Popup;

internal sealed class PairReasonPopup(UiSharedService uiSharedService, UiTheme theme, FontAwesomeIcon confirmIcon, string confirmLabel)
{
    private const int MaxReasonLength = 100;
    private const string ReasonHint = "Reason (optional, up to 100 characters)";
    private string _prompt = string.Empty;
    private string _reason = string.Empty;

    public string Reason => _reason;

    public Vector2 PopupSize // dynamic sizing
    {
        get
        {
            using var _ = theme.PushWindowStyle();

            var style = ImGui.GetStyle();
            var buttonsWidth = uiSharedService.GetIconTextButtonSize(confirmIcon, confirmLabel) + style.ItemSpacing.X + uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Times, "Cancel");
            var inputWidth = ImGui.CalcTextSize(ReasonHint).X + style.FramePadding.X * 2f;
            var width = MathF.Max(ImGui.CalcTextSize(_prompt).X, MathF.Max(inputWidth, buttonsWidth)) + style.WindowPadding.X * 2f;

            return new Vector2(MathF.Ceiling(width) / ImGuiHelpers.GlobalScale, 0f);
        }
    }

    public void Open(string prompt)
    {
        _prompt = prompt;
        _reason = string.Empty;
    }

    public bool DrawContent(bool canConfirm)
    {
        using var _ = theme.PushWindowStyle();

        ImGui.TextUnformatted(_prompt);
        ImGuiHelpers.ScaledDummy(5f);
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##reason", ReasonHint, ref _reason, MaxReasonLength * 4 + 1);
        if (_reason.Length > MaxReasonLength)
        {
            _reason = _reason[..MaxReasonLength];
        }

        ImGuiHelpers.ScaledDummy(5f);
        bool confirmed;
        using (ImRaii.Disabled(!canConfirm))
        {
            confirmed = uiSharedService.IconTextButton(confirmIcon, confirmLabel);
        }

        ImGui.SameLine();
        var canceled = uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel");
        if (confirmed || canceled)
        {
            ImGui.CloseCurrentPopup();
        }

        return confirmed;
    }
}