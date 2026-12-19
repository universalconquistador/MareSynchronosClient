using Dalamud.Plugin;
using System.Diagnostics;

namespace MareSynchronos.Interop.Ipc;

public interface IIpcCaller : IDisposable
{
    bool APIAvailable { get; }
    void CheckAPI();
    string Description { get; }
    string RepoUrl { get; }

    static bool IsPluginChange(IDalamudPluginInterface pi, IActivePluginsChangedEventArgs args, string pluginName)
    {
        // A dependency may have loaded while PlayerSync itself was still loading
        return args.AffectedInternalNames.Any(name => string.Equals(name, pluginName, StringComparison.OrdinalIgnoreCase) || string.Equals(name, pi.InternalName, StringComparison.OrdinalIgnoreCase));
    }

    static bool IsPluginLoaded(IDalamudPluginInterface pi, string pluginName, Version? minimumVersion = null)
    {
        return pi.InstalledPlugins.Any(p => p.IsLoaded && string.Equals(p.InternalName, pluginName, StringComparison.OrdinalIgnoreCase) && (minimumVersion == null || p.Version >= minimumVersion));
    }

    static void GetIPCTimeToCompletion(Action act, out double elapsedTimeMilliseconds)
    {
        var startTime = Stopwatch.GetTimestamp();
        try
        {
            act();
        }
        finally
        {
            elapsedTimeMilliseconds = Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
        }
    }

    static T GetIPCTimeToCompletion<T>(Func<T> func, out double elapsedTimeMilliseconds)
    {
        var startTime = Stopwatch.GetTimestamp();
        try
        {
            return func();
        }
        finally
        {
            elapsedTimeMilliseconds = Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
        }
    }
}
