using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility.Raii;

namespace PlayerSyncTweaks.UI.ModernUi;

public static class UiNav
{
    public sealed record NavItem<TId>(TId Id, string Label, Action NavAction, FontAwesomeIcon? Icon = null, bool Enabled = true) where TId : struct, Enum;

    public sealed record Tab(string Label, Action TabAction);

    public static NavItem<TId> DrawSidebar<TId>(UiTheme theme, string title, IReadOnlyList<(string GroupLabel, IReadOnlyList<NavItem<TId>> Items)> groups,
        NavItem<TId>? selectedNavItem, float widthPx = 210f, IFontHandle? iconFont = null) where TId : struct, Enum
    {
        var width = UiScale.ScaledFloat(widthPx);
        var padding = UiScale.ScaledFloat(10f);

        if (selectedNavItem == null)
        {
            selectedNavItem = groups[0].Items[0];
        }

        using var child = ImRaii.Child("##sidebar", new Vector2(width, 0), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);

        if (!child)
        {
            return selectedNavItem;
        }

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(padding, padding)))
        {
            var rowHeight = UiScale.ScaledFloat(34f);
            var iconPaddingLeft = UiScale.ScaledFloat(12f);
            var iconBoxWidth = UiScale.ScaledFloat(18f);
            var iconLabelGap = UiScale.ScaledFloat(10f);

            foreach (var (groupLabel, items) in groups)
            {
                if (!string.IsNullOrWhiteSpace(groupLabel))
                {
                    Ui.DrawSectionHeader(theme, groupLabel, addHr: false);
                }

                foreach (var item in items)
                {
                    var isSelected = Convert.ToInt32(item.Id) == Convert.ToInt32(selectedNavItem.Id);

                    using var disabled = ImRaii.Disabled(!item.Enabled);
                    using var id = ImRaii.PushId(Convert.ToInt32(item.Id));

                    var buttonColor = isSelected ? new Vector4(theme.Primary.X, theme.Primary.Y, theme.Primary.Z, 0.20f) : new Vector4(1, 1, 1, 0.00f);
                    var buttonHoverColor = isSelected ? new Vector4(theme.Primary.X, theme.Primary.Y, theme.Primary.Z, 0.28f) : theme.HoverOverlay;
                    var buttonActiveColor = isSelected ? new Vector4(theme.Primary.X, theme.Primary.Y, theme.Primary.Z, 0.34f) : theme.ActiveOverlay;

                    using var buttonColorScoped = ImRaii.PushColor(ImGuiCol.Button, buttonColor);
                    using var buttonHoverColorScoped = ImRaii.PushColor(ImGuiCol.ButtonHovered, buttonHoverColor);
                    using var buttonActiveColorScoped = ImRaii.PushColor(ImGuiCol.ButtonActive, buttonActiveColor);

                    using var rounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, UiScale.ScaledFloat(theme.RadiusSm));
                    using var framePadding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(UiScale.ScaledFloat(10), UiScale.ScaledFloat(8)));

                    if (ImGui.Button("##nav", new Vector2(-1, rowHeight)) && item.Enabled)
                    {
                        selectedNavItem = item;
                    }

                    var itemMin = ImGui.GetItemRectMin();
                    var itemMax = ImGui.GetItemRectMax();
                    var itemCenterY = (itemMin.Y + itemMax.Y) * 0.5f;
                    var drawList = ImGui.GetWindowDrawList();

                    if (isSelected)
                    {
                        var selectionBarWidth = UiScale.ScaledFloat(3f);
                        var selectionFillColor = theme.Primary;
                        selectionFillColor.W = 0.90f;
                        drawList.AddRectFilled(new Vector2(itemMin.X, itemMin.Y), new Vector2(itemMin.X + selectionBarWidth, itemMax.Y), ImGui.GetColorU32(selectionFillColor));
                    }

                    var textColor = ImGui.GetColorU32(theme.Text);
                    var cursorX = itemMin.X + iconPaddingLeft;

                    if (item.Icon.HasValue)
                    {
                        var iconText = item.Icon.Value.ToIconString();
                        Vector2 iconTextSize;

                        if (iconFont != null)
                        {
                            using (iconFont.Push())
                            {
                                iconTextSize = ImGui.CalcTextSize(iconText);
                            }

                            var iconPosition = new Vector2(cursorX, itemCenterY - (iconTextSize.Y * 0.5f));
                            using (iconFont.Push())
                            {
                                drawList.AddText(iconPosition, textColor, iconText);
                            }
                        }
                        else
                        {
                            iconTextSize = ImGui.CalcTextSize(iconText);
                            var iconPosition = new Vector2(cursorX, itemCenterY - (iconTextSize.Y * 0.5f));
                            drawList.AddText(iconPosition, textColor, iconText);
                        }
                        cursorX += iconBoxWidth + iconLabelGap;
                    }
                    var labelTextSize = ImGui.CalcTextSize(item.Label);
                    var labelPosition = new Vector2(cursorX, itemCenterY - (labelTextSize.Y * 0.5f));
                    drawList.AddText(labelPosition, textColor, item.Label);
                }
                Ui.AddVerticalSpace(8);
            }
        }

        return selectedNavItem;
    }

    public static Tab DrawTabsUnderline(UiTheme theme, IReadOnlyList<Tab> tabs, Tab? selectedTab)
    {
        selectedTab ??= tabs[0];
        using var itemSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, UiScale.ScaledVector(10, 1));
        using var framePadding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, UiScale.ScaledVector(6, 6));
        using var buttonColor = ImRaii.PushColor(ImGuiCol.Button, Vector4.Zero);
        using var buttonHoverColor = ImRaii.PushColor(ImGuiCol.ButtonHovered, theme.HoverOverlay);
        using var buttonActiveColor = ImRaii.PushColor(ImGuiCol.ButtonActive, theme.ActiveOverlay);

        var underlineStart = Vector2.Zero;
        var underlineEnd = Vector2.Zero;
        var thickness = UiScale.ScaledFloat(2);
        for (var i = 0; i < tabs.Count; i++)
        {
            if (i > 0)
            {
                ImGui.SameLine();
            }

            var tab = tabs[i];
            if (ImGui.Button(tab.Label))
            {
                selectedTab = tab;
            }

            if (tab == selectedTab)
            {
                underlineEnd = ImGui.GetItemRectMax() + new Vector2(0, thickness);
                underlineStart = new Vector2(ImGui.GetItemRectMin().X, underlineEnd.Y);
            }
        }

        ImGui.GetWindowDrawList().AddLine(underlineStart, underlineEnd, ImGui.GetColorU32(theme.Primary), thickness);
        ImGui.NewLine();

        return selectedTab;
    }
}