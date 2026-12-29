using Dalamud.Interface;
using System.Numerics;

namespace MareSynchronos.UI.Components;

public sealed record PairRowItem(FontAwesomeIcon Icon, Vector4 Color, string Tooltip, int? ClickIndex);
