using System.Numerics;
using Dalamud.Interface.Utility;

namespace PlayerSyncTweaks.UI.ModernUi;

public static class UiScale
{
    public static float Global => ImGuiHelpers.GlobalScale;

    public static float ScaledFloat(float px) => px * Global;

    public static Vector2 ScaledVector(float x, float y) => new(ScaledFloat(x), ScaledFloat(y));

    public static Vector2 ScaledVector(Vector2 px) => px * Global;
}