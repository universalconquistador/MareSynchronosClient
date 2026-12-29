namespace MareSynchronos.UI.Components;

public sealed record PairRowOverride(int SortPriority, bool RgbName, PairRowItem? SoundActivity, PairRowItem? VfxActivity, PairRowItem[] Additional, Action<int, string> OnClick);
