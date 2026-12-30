using Dalamud.Interface;
using Dalamud.Interface.ImGuiNotification;
using HQIPC;
using System.Numerics;

namespace MareSynchronos.Interop.Ipc;

// hqipc also generates this attribute in the public api assembly
#pragma warning disable CS0436
[IpcInterface("PlayerSync.Tweaks")]
#pragma warning restore CS0436
public interface ITweaksIpc
{
    // hqipc generates these delegates without nullable annotations
#nullable disable annotations
    bool SubscribeToChanges(Action<string> pairRemoved, Action<bool, bool> redrawChanged);
    Func<ulong, bool> RegisterResources(Func<string, Guid, IEnumerable<string>, IReadOnlyDictionary<string, string>, HashSet<string>, HashSet<string>,
        (HashSet<string> Swaps, Func<ushort, nint, ulong, bool, bool> Apply)> prepare, Action<Guid> release);
    bool SetPriorityPairs(string[] uids, string excludedExtension);
    Func<string> SetPairAction(FontAwesomeIcon icon, string label, string clear, string reset, string tooltip, string selectedUid, Action<string> onClick);
#nullable restore annotations
    string GetPairUid(int objectTableIndex, nint address = 0);
    bool SendNotification(string title, string message, NotificationType severity, string source, string uid = "");
    string CyclePause(string uid, string vfxFile = "");
    bool SetPairRowOverride(string id, int sortPriority, bool rgbName, (int Slot, FontAwesomeIcon Icon, Vector4 Color, string Tooltip, bool Clickable)[] items, Action<int, string> onClick);
    bool SetPairRowOverrideUsers(string id, string[] uids);
}
