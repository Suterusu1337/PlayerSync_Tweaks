using Dalamud.Interface;
using System;
using System.Numerics;

namespace PlayerSyncTweaks.UI;

public enum PairRowSlot
{
    Additional,
    SoundActivity,
    VfxActivity
}

public sealed record PairRowItem(PairRowSlot Slot, FontAwesomeIcon Icon, Vector4 Color, string Tooltip, Action<string>? OnClick = null);
