using Dalamud.Plugin.Services;
using MareSynchronos.Interop;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationManager
{
    private readonly IFramework _framework;
    private DateTime _bindingFrame;
    private long _bindingDeadline;
    private int _bindingStepsRemaining;
    private bool _capturedBindingTree;

    public enum AppearanceBindings { Checking, Current, WrongMapping, StaleResource, Unavailable }

    public AppearanceBindings CheckAppearanceBindings(ushort index, HashSet<string> changedPaths, bool checkAll, Dictionary<string, string> registered,
        Guid app, bool mappingRepaired, ref IEnumerator<AppearanceBindings>? scan)
    {
        // All pairs share the budget, including when several verifications become ready on the same tick
        if (_bindingFrame != _framework.LastUpdateUTC)
        {
            _bindingFrame = _framework.LastUpdateUTC;
            _bindingDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 1000;
            _capturedBindingTree = false;
            _bindingStepsRemaining = 128;
        }

        try
        {
            if (scan == null)
            {
                if (_capturedBindingTree || _bindingStepsRemaining == 0 || Stopwatch.GetTimestamp() >= _bindingDeadline)
                {
                    return AppearanceBindings.Checking;
                }

                _capturedBindingTree = true;
                if (_ipcManager.Penumbra.GetCharacterDataOnFramework(index) is not { } bindings)
                {
                    Logger.LogTrace("[REDRAW] app: {app} actor resource tree unavailable for index: {index}", app, index);

                    return AppearanceBindings.Unavailable;
                }

                scan = CompareBindings(index, bindings, changedPaths, checkAll, registered, app, mappingRepaired).GetEnumerator();
            }

            while (_bindingStepsRemaining > 0 && Stopwatch.GetTimestamp() < _bindingDeadline)
            {
                --_bindingStepsRemaining;
                if (!scan.MoveNext())
                {
                    scan.Dispose();
                    scan = null;

                    return AppearanceBindings.Unavailable;
                }

                if (scan.Current != AppearanceBindings.Checking)
                {
                    var result = scan.Current;
                    scan.Dispose();
                    scan = null;

                    return result;
                }
            }

            return AppearanceBindings.Checking;
        }
        catch (Exception ex)
        {
            scan?.Dispose();
            scan = null;
            Logger.LogTrace("[REDRAW] app: {app} resource binding check unavailable: {reason}", app, ex.Message);

            return AppearanceBindings.Unavailable;
        }
    }

    private IEnumerable<AppearanceBindings> CompareBindings(ushort index, Dictionary<string, HashSet<string>> bindings, HashSet<string> changedPaths,
        bool checkAll, Dictionary<string, string> registered, Guid app, bool mappingRepaired)
    {
        bool staleResource = false;
        int observed = 0;
        foreach (var (file, gamePaths) in bindings)
        {
            // Penumbra can list several possible game paths for one loaded file. A shared binding is only stale if none of its possible paths still resolves to it
            yield return AppearanceBindings.Checking;
            if (file.Length == 0)
            {
                continue;
            }

            bool changed = false, appearance = false;
            foreach (var path in gamePaths)
            {
                yield return AppearanceBindings.Checking;
                changed |= changedPaths.Contains(path);
                appearance |= checkAll && PairMetadataRedraw.IsAppearanceResource(path);
                if (changed || (appearance && changedPaths.Count == 0))
                {
                    break;
                }
            }

            if (!changed && !appearance)
            {
                continue;
            }

            if (changed)
            {
                ++observed;
            }

            var loaded = file.Replace('\\', '/');
            bool current = false, wrongTarget = false;
            foreach (var path in gamePaths)
            {
                yield return AppearanceBindings.Checking;
                var resolved = _ipcManager.Penumbra.ResolveGameObjectPath(path, index).Replace('\\', '/');
                // Absolute targets include the receiver's selected compression alternative game path swaps and inherited mappings must be resolved by Penumbra
                if (registered.TryGetValue(path, out var target) && Path.IsPathFullyQualified(target) && !string.Equals(target.Replace('\\', '/'), resolved, StringComparison.OrdinalIgnoreCase))
                {
                    wrongTarget = true;
                    continue;
                }

                if (string.Equals(loaded, resolved, StringComparison.OrdinalIgnoreCase))
                {
                    current = true;
                    break;
                }
            }

            if (current)
            {
                continue;
            }

            if (Logger.IsEnabled(LogLevel.Trace)) // Avoid joining the stale binding's game paths
            {
                Logger.LogTrace("[REDRAW] app: {app} stale binding index: {index} loaded: {loaded} mappingMismatch: {mappingMismatch} alreadyRepaired: {repaired} paths: {paths}",
                    app, index, loaded, wrongTarget, mappingRepaired, string.Join(", ", gamePaths));
            }

            if (wrongTarget && !mappingRepaired)
            {
                yield return AppearanceBindings.WrongMapping;
                yield break;
            }

            // A higher priority mapping can survive reregistration. Redraw only for resources the collection can resolve
            staleResource |= !wrongTarget;
        }

        if (changedPaths.Count > 0)
        {
            Logger.LogTrace("[REDRAW] app: {app} index: {index} changed game paths: {paths} loaded files referencing those paths: {observed}", app, index, changedPaths.Count, observed);
        }

        yield return staleResource ? AppearanceBindings.StaleResource : AppearanceBindings.Current;
    }
}