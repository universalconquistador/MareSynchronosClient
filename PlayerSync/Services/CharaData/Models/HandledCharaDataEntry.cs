namespace MareSynchronos.Services.CharaData.Models;

public sealed record HandledCharaDataEntry(string Name, bool IsSelf, Guid? CustomizePlus, CharaDataMetaInfoExtendedDto MetaInfo, bool IsGpose = false)
{
    public CharaDataMetaInfoExtendedDto MetaInfo { get; set; } = MetaInfo;
    public nint Address { get; init; }
    public ushort ObjectIndex { get; init; }
    public ulong GameObjectId { get; init; }
    public bool GlamourerApplied { get; set; }
}
