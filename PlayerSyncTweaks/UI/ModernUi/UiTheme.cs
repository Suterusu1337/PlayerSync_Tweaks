using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Numerics;

namespace PlayerSyncTweaks.UI.ModernUi;

public sealed class UiTheme()
{
    public IFontHandle? FontBody { get; set; }
    public IFontHandle? FontHeading { get; set; }
    public IFontHandle? FontSmall { get; set; }

    public Vector4 WindowBg { get; init; } = new(0.08f, 0.08f, 0.09f, 0.95f);
    public Vector4 PanelBg { get; init; } = new(0.12f, 0.12f, 0.13f, 0.80f);
    public Vector4 CardBg { get; init; } = new(0.14f, 0.14f, 0.16f, 0.85f);

    public Vector4 Border { get; init; } = new(0.25f, 0.25f, 0.27f, 0.90f);
    public Vector4 Separator { get; init; } = new(0.30f, 0.30f, 0.33f, 0.60f);

    public Vector4 Text { get; init; } = ImGuiColors.DalamudWhite;
    public Vector4 TextMuted { get; init; } = new(0.70f, 0.70f, 0.72f, 0.80f);

    public Vector4 Primary { get; init; } = ImGuiColors.TankBlue;
    public Vector4 Success { get; init; } = ImGuiColors.HealerGreen;
    public Vector4 Warning { get; init; } = ImGuiColors.DalamudYellow;
    public Vector4 Danger { get; init; } = ImGuiColors.DalamudRed;
    public Vector4 Info { get; init; } = new(0.35f, 0.75f, 0.95f, 1.0f);

    public Vector4 HoverOverlay { get; init; } = new(1f, 1f, 1f, 0.06f);
    public Vector4 ActiveOverlay { get; init; } = new(1f, 1f, 1f, 0.10f);

    public Vector4 ProfileTextColor { get; set; } = new(0.9569f, 0.9804f, 1.0000f, 1.0f);
    public Vector4 ProfilePrimaryColor { get; set; } = new(0.2588f, 0.6000f, 0.7373f, 1.0f);
    public Vector4 ProfileSecondaryColor { get; set; } = new(0.0745f, 0.2353f, 0.3373f, 1.0f);
    public Vector4 ProfileAccentColor { get; set; } = new(0.6510f, 0.8549f, 0.9216f, 1.0f);

    public float RadiusSm { get; init; } = 6f;
    public float RadiusMd { get; init; } = 10f;
    public float RadiusLg { get; init; } = 14f;

    public float CardPadding { get; init; } = 10f;
    public float PanelPadding { get; init; } = 10f;
    public float Gutter { get; init; } = 8f;

    public float PanelPad { get; init; } = 20f;
    public float PanelGap { get; init; } = 12f;

    public static UiTheme Default { get; } = new();

    public IDisposable PushWindowStyle()
    {
        var radius = UiScale.ScaledFloat(RadiusSm);
        var styles = ImRaii.PushStyle(ImGuiStyleVar.PopupRounding, radius);
        styles.Push(ImGuiStyleVar.ScrollbarRounding, radius);
        styles.Push(ImGuiStyleVar.GrabRounding, radius);
        styles.Push(ImGuiStyleVar.ItemSpacing, UiScale.ScaledVector(8, 4.5f));
        styles.Push(ImGuiStyleVar.FramePadding, UiScale.ScaledVector(10, 6));
        var colors = ImRaii.PushColor(ImGuiCol.WindowBg, WindowBg).Push(ImGuiCol.Border, Border).Push(ImGuiCol.Text, Text);

        return new WindowStyle(styles, colors);
    }

    private sealed class WindowStyle(IDisposable styles, IDisposable colors) : IDisposable
    {
        public void Dispose()
        {
            colors.Dispose();
            styles.Dispose();
        }
    }
}