using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using PlayerSyncTweaks.UI.ModernUi;
using System;
using System.Numerics;

namespace PlayerSyncTweaks.UI;

public static class Ui
{
    public static void AddVerticalSpace(float height) => ImGuiHelpers.ScaledDummy(height);

    public static void DrawSectionHeader(UiTheme theme, string text, bool addHr)
    {
        using var col = ImRaii.PushColor(ImGuiCol.Text, theme.TextMuted);
        ImGui.TextUnformatted(text);
        if (addHr)
        {
            ImGui.Separator();
        }
    }
}

public sealed class UiSharedService : IDisposable
{
    public IFontHandle IconFont { get; }
    private IFontHandle UidFont { get; }

    public UiSharedService(IDalamudPluginInterface pi)
    {
        UidFont = pi.UiBuilder.FontAtlas.NewDelegateFontHandle(e =>
        {
            e.OnPreBuild(tk => tk.AddDalamudAssetFont(Dalamud.DalamudAsset.NotoSansCjkMedium, new()
            {
                SizePx = 35
            }));
        });
        IconFont = pi.UiBuilder.IconFontFixedWidthHandle;
    }

    public void Dispose()
    {
        UidFont.Dispose();
    }

    public (float Width, float TextOffset) GetIconTextButtonSize(FontAwesomeIcon icon, string text)
    {
        float offset;
        using (IconFont.Push())
        {
            offset = ImGui.CalcTextSize(icon.ToIconString()).X + UiScale.ScaledFloat(3);
        }

        return (offset + ImGui.CalcTextSize(text).X + 2 * ImGui.GetStyle().FramePadding.X, offset);
    }

    public bool IconTextButton(FontAwesomeIcon icon, string text, (float Width, float TextOffset)? size = null)
    {
        var (width, offset) = size ?? GetIconTextButtonSize(icon, text);
        using var id = ImRaii.PushId(text);
        var position = ImGui.GetCursorScreenPos() + ImGui.GetStyle().FramePadding;
        bool clicked = ImGui.Button(string.Empty, new Vector2(width, ImGui.GetFrameHeight()));
        var drawList = ImGui.GetWindowDrawList();
        var color = ImGui.GetColorU32(ImGuiCol.Text);
        using (IconFont.Push())
        {
            drawList.AddText(position, color, icon.ToIconString());
        }

        position.X += offset;
        drawList.AddText(position, color, text);

        return clicked;
    }

    public static void AttachToolTip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, UiScale.ScaledVector(5, 5));
            using var rounding = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, UiScale.ScaledFloat(6));
            ImGui.BeginTooltip();
            TextWrapped(text, ImGui.GetCursorPosX() + ImGui.GetFontSize() * 35f);
            ImGui.EndTooltip();
        }
    }

    public void DrawHelpText(string text)
    {
        ImGui.SameLine();
        FontText(FontAwesomeIcon.QuestionCircle.ToIconString(), IconFont, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        AttachToolTip(text);
    }

    public static void TextWrapped(string text, float wrapPos = 0)
    {
        ImGui.PushTextWrapPos(wrapPos);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    public void BigText(string text, Vector4? color = null)
    {
        FontText(text, UidFont, color);
    }

    private static void FontText(string text, IFontHandle font, Vector4? color = null)
    {
        FontText(text, font, color == null ? ImGui.GetColorU32(ImGuiCol.Text) : ImGui.GetColorU32(color.Value));
    }

    private static void FontText(string text, IFontHandle font, uint color)
    {
        using var pushedFont = font.Push();
        using var pushedColor = ImRaii.PushColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
    }
}