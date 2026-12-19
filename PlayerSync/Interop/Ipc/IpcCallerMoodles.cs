using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop.Ipc;

public sealed class IpcCallerMoodles : IIpcCaller
{
    private const int SupportedApiVersion = 4;

    private readonly ICallGateSubscriber<int> _moodlesApiVersion;
    private readonly ICallGateSubscriber<nint, object> _moodlesOnChange;
    private readonly ICallGateSubscriber<nint, string> _moodlesGetStatus;
    private readonly ICallGateSubscriber<nint, string, object> _moodlesSetStatus;
    private readonly ICallGateSubscriber<nint, object> _moodlesRevertStatus;
    private readonly ICallGateSubscriber<nint, string, object> _moodlesOnRequestApplyMoodles;
    private readonly ICallGateSubscriber<string, object> _applyMoodlesByString;
    private readonly ILogger<IpcCallerMoodles> _logger;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly MareMediator _mareMediator;

    private bool _subscribed;

    public IpcCallerMoodles(
        ILogger<IpcCallerMoodles> logger,
        IDalamudPluginInterface pi,
        DalamudUtilService dalamudUtil,
        MareMediator mareMediator)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _mareMediator = mareMediator;

        _moodlesApiVersion = pi.GetIpcSubscriber<int>("Moodles.Version"); // ok
        _moodlesOnChange = pi.GetIpcSubscriber<nint, object>("Moodles.StatusManagerModified"); // ok
        _moodlesGetStatus = pi.GetIpcSubscriber<nint, string>("Moodles.GetStatusManagerByPtrV2"); // ok
        _moodlesSetStatus = pi.GetIpcSubscriber<nint, string, object>("Moodles.SetStatusManagerByPtrV2"); // ok
        _moodlesRevertStatus = pi.GetIpcSubscriber<nint, object>("Moodles.ClearStatusManagerByPtrV2"); // ok
        _moodlesOnRequestApplyMoodles = pi.GetIpcSubscriber<nint, string, object>("Moodles.RequestApplyMoodles");
        _applyMoodlesByString = pi.GetIpcSubscriber<string, object>("Moodles.ApplyMoodlesByString");

        CheckAPI();
    }

    public string Description => "Design and apply your own status effects with custom formatting, durations, and other accoutrements.";
    public string RepoUrl => "https://raw.githubusercontent.com/Ottermandias/SeaOfStars/main/repo.json";

    private void OnMoodlesChange(nint characterPtr)
    {
        if (characterPtr == nint.Zero)
        {
            return;
        }

        _mareMediator.Publish(new MoodlesMessage(_dalamudUtil.GetOwnedObjectKindOnFramework(characterPtr)));
    }

    private void OnMoodlesRequestApplyMoodle(nint characterPtr, string data)
    {
        if (characterPtr == nint.Zero)
            return;

        _mareMediator.Publish(new MoodlesRemoteMessage(characterPtr, data));
    }

    public bool SetStatusOnFramework(nint address, string status)
    {
        if (!APIAvailable || address == nint.Zero)
        {
            return false;
        }

        try
        {
            _moodlesSetStatus.InvokeAction(address, status);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not Set Moodles Status");

            return false;
        }
    }

    public bool APIAvailable { get; private set; }

    public void CheckAPI()
    {
        bool available;
        try
        {
            available = _moodlesApiVersion.InvokeFunc() == SupportedApiVersion;
        }
        catch
        {
            available = false;
        }

        if (available && !_subscribed)
        {
            _moodlesOnChange.Subscribe(OnMoodlesChange);
            _moodlesOnRequestApplyMoodles.Subscribe(OnMoodlesRequestApplyMoodle);
            _subscribed = true;
        }
        else if (!available && _subscribed)
        {
            _moodlesOnChange.Unsubscribe(OnMoodlesChange);
            _moodlesOnRequestApplyMoodles.Unsubscribe(OnMoodlesRequestApplyMoodle);
            _subscribed = false;
        }

        APIAvailable = available;
    }

    public void Dispose()
    {
        if (_subscribed)
        {
            _moodlesOnChange.Unsubscribe(OnMoodlesChange);
            _moodlesOnRequestApplyMoodles.Unsubscribe(OnMoodlesRequestApplyMoodle);
            _subscribed = false;
        }
    }

    public string GetStatusOnFramework(nint address)
    {
        if (!APIAvailable)
        {
            return string.Empty;
        }

        try
        {
            return _moodlesGetStatus.InvokeFunc(address);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not Get Moodles Status");

            return string.Empty;
        }
    }

    public bool RevertStatusOnFramework(nint address)
    {
        if (!APIAvailable || address == nint.Zero)
        {
            return false;
        }

        try
        {
            _moodlesRevertStatus.InvokeAction(address);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not Revert Moodles Status");

            return false;
        }
    }

    public async Task ApplyMoodlesByString(string data)
    {
        if (!APIAvailable) return;

        try
        {
            await _dalamudUtil.RunOnFrameworkThread(() => _applyMoodlesByString.InvokeAction(data)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not apply remote moodles data");
        }
    }
}
