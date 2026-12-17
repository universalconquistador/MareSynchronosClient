using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Microsoft.Extensions.Logging;
using System.Text;

namespace MareSynchronos.Interop;

public sealed unsafe partial class ExperimentalMusic
{
    private bool _visualsUnavailable;

    private void UpdateVisualSuppression()
    {
        bool enabled = Enabled && _configService.Current.DisableDjVisualEffects;
        if (_visualsUnavailable || _prepareEffect == null || _drawEffect == null || _actorListener == 0 || _sceneListener == 0 || enabled == _drawEffect.IsEnabled)
        {
            return;
        }

        try
        {
            if (enabled)
            {
                _drawEffect.Enable();
                _prepareEffect.Enable();
            }
            else
            {
                _prepareEffect.Disable();
                _drawEffect.Disable();
            }

            _logger.LogTrace("[MUSIC] DJ visual suppression enabled: {enabled}", enabled);
        }
        catch (Exception ex)
        {
            _visualsUnavailable = true;
            _prepareEffect.Disable();
            _drawEffect.Disable();
            _logger.LogTrace(ex, "[MUSIC] DJ visual suppression unavailable");
        }
    }

    private void OnPrepareEffect(nint instance, byte pass)
    {
        // The first pass returns immediately for zero alpha
        if (GetDjAlpha(instance) == null)
        {
            _prepareEffect!.OriginalDisposeSafe(instance, pass);
        }
    }

    private void OnDrawEffect(nint instance)
    {
        // The second pass still performs cleanup at zero alpha
        var alpha = GetDjAlpha(instance);
        if (alpha == null)
        {
            _drawEffect!.OriginalDisposeSafe(instance);

            return;
        }

        float original = *alpha;
        *alpha = 0;
        try
        {
            _drawEffect!.OriginalDisposeSafe(instance);
        }
        finally
        {
            *alpha = original;
        }
    }

    private float* GetDjAlpha(nint instance)
    {
        if (instance == 0 || !Enabled || !_configService.Current.DisableDjVisualEffects || (*(ushort*)(instance + 0x4A8) & 0x1000) != 0)
        {
            return null;
        }

        var color = *(nint*)(instance + 0x228);
        var listener = *(nint*)(instance + 0x270);
        var type = listener == 0 ? 0 : *(nint*)listener;
        if (color == 0 || type == 0 || (type != _actorListener && type != _sceneListener))
        {
            return null;
        }

        // Use the live caster only as a lookup key, as in OnPlayCue
        var caster = (*(delegate* unmanaged<nint, nint>**)listener)[1](listener);
        if (caster == 0 || !_pairsByActor.TryGetValue(caster, out var pair) || pair.Effects is not { } effects || !pair.Owner.IsVisible || !_pairManager.Value.IsDj(pair.Owner))
        {
            return null;
        }

        // VfxData starts with its listener, while VfxObject embeds it at 0x90
        var resource = type == _actorListener ? *(nint*)(listener + 0x1B8) : (nint)((VfxObject*)(listener - 0x90))->VfxResourceInstance;
        // Follow the resource instance to the Apricot handle only while this draw is live
        var data = resource == 0 ? 0 : *(nint*)(resource + 8);
        var handle = data == 0 ? null : *(ApricotResourceHandle**)(data + 0x18);
        if (handle == null)
        {
            return null;
        }

        // Strip Penumbra's collection prefix and match only the DJ's synced AVFX files
        var path = handle->FileName.AsSpan();
        path = path[(path.LastIndexOf((byte)'|') + 1)..];
        Span<char> buffer = stackalloc char[260];
        if (!Encoding.UTF8.TryGetChars(path, buffer, out int length))
        {
            return null;
        }

        var file = buffer[..length];
        file.Replace('\\', '/');

        return effects.GetAlternateLookup<ReadOnlySpan<char>>().Contains(file) ? (float*)(color + 0x3C) : null;
    }
}