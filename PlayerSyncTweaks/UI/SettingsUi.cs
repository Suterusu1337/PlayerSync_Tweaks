using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using PlayerSyncTweaks.Configuration;
using PlayerSyncTweaks.Interop.Audio;
using PlayerSyncTweaks.Interop.Ipc;
using PlayerSyncTweaks.Interop.Mitigations;
using PlayerSyncTweaks.UI;
using PlayerSyncTweaks.UI.ModernUi;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace PlayerSyncTweaks;

public sealed partial class Plugin
{
    private sealed partial class SettingsUi : Window, IDisposable
    {
        private enum Page { Experimental }
        private readonly IpcManager _ipc;
        private readonly AnimationQueueGuard _animationQueue;
        private readonly ShaderBufferGuard _shader;
        private readonly VfxPoolGuard _vfx;
        private readonly ExperimentalMusic _music;
        private readonly TweaksConfigService _config;
        private readonly UiSharedService _uiShared;
        private readonly UiTheme _theme = new();
        private readonly IReadOnlyList<(string GroupLabel, IReadOnlyList<UiNav.NavItem<Page>> Items)> NavItems;
        private readonly IReadOnlyList<UiNav.Tab> _performanceTabs;
        private UiNav.NavItem<Page>? _selectedNavItem;
        private UiNav.Tab? _selectedTabPerformance;

        public SettingsUi(IpcManager ipc, TweaksConfigService config, IDalamudPluginInterface pi, AnimationQueueGuard animationQueue,
            ShaderBufferGuard shader, VfxPoolGuard vfx, ExperimentalMusic music)
#if DEBUG
            : base($"PlayerSync Tweaks Dev Build ({typeof(Plugin).Assembly.GetName().Version})###PlayerSyncTweaks")
#else
            : base($"PlayerSync Tweaks {typeof(Plugin).Assembly.GetName().Version}###PlayerSyncTweaks")
#endif
        {
            _ipc = ipc;
            _animationQueue = animationQueue;
            _shader = shader;
            _vfx = vfx;
            _music = music;
            _config = config;
            _uiShared = new(pi);
            Size = new Vector2(1000, 840);
            SizeCondition = ImGuiCond.FirstUseEver;
            SizeConstraints = new WindowSizeConstraints { MinimumSize = new(1000, 840), MaximumSize = new(1000, 2000) };
            NavItems = [("SETTINGS", [new(Page.Experimental, "Experimental", DrawPerformanceSettings, FontAwesomeIcon.TachometerAlt)])];
            _performanceTabs = [new("Audio Handler", DrawAudioHandler), new("Display Priority", DrawDisplay), new("Mitigations", DrawMitigations)];
        }

        public override void OnOpen() => _ipc.Refresh();

        public override void Draw()
        {
            using var style = _theme.PushWindowStyle();
            _selectedNavItem = UiNav.DrawSidebar(_theme, "Settings", NavItems, _selectedNavItem, widthPx: 240f, iconFont: _uiShared.IconFont);
            ImGui.SameLine(0, UiScale.ScaledFloat(_theme.PanelGap));
            using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(UiScale.ScaledFloat(_theme.PanelPad)));
            using var pane = ImRaii.Child("##settings-pane", new Vector2(0, 0), false);
            Ui.AddVerticalSpace(2);
            _selectedNavItem.NavAction();
        }

        public override void PostDraw() => Collapsed = null;

        public void Dispose() => _uiShared.Dispose();

        private void DrawPerformanceSettings()
        {
            if (!_ipc.PlayerSyncActive)
            {
                UiSharedService.TextWrapped(IpcManager.Requirement);

                return;
            }

            _selectedTabPerformance = UiNav.DrawTabsUnderline(_theme, _performanceTabs, _selectedTabPerformance);
            using var child = ImRaii.Child("##panel", Vector2.Zero, false);
            _uiShared.BigText(_selectedTabPerformance.Label);
            Ui.AddVerticalSpace(2);
            _selectedTabPerformance.TabAction();
        }

        private void DrawDisplay()
        {
            if (!_ipc.Connected)
            {
                UiSharedService.TextWrapped(_ipc.Status);
                if (_uiShared.IconTextButton(FontAwesomeIcon.Sync, "Retry"))
                {
                    _ipc.Refresh();
                }

                return;
            }

            bool enabled = _config.Current.PreventGameCullingOfDirectPairs;
            using (ImRaii.Disabled(!_ipc.DisplayAvailable))
            {
                if (ImGui.Checkbox("Prevent game culling of direct pairs", ref enabled))
                {
                    _config.Current.PreventGameCullingOfDirectPairs = enabled;
                    _config.Save();
                }
            }

            _uiShared.DrawHelpText("Gives mutual direct pairs higher priority when the game limits how many characters it draws. Some characters may still be hidden.");
            if (!_ipc.DisplayAvailable)
            {
                UiSharedService.TextWrapped("Display priority is unavailable for this game build.");
            }
        }

        private void DrawMitigations()
        {
            UiSharedService.TextWrapped("These protections help prevent game crashes. Changes apply immediately. Leave them enabled unless you are troubleshooting.");

            Ui.AddVerticalSpace(5);
            if (DrawMitigationCheckbox("Animation queue guard", _animationQueue.IsEnabled, out var queueEnabled) && _animationQueue.TrySetEnabled(queueEnabled))
            {
                _config.Current.EnableAnimationQueueGuard = queueEnabled;
                _config.Save();
            }

            _uiShared.DrawHelpText("Prevents animations with a missing resource handle from entering the queue. Other animations continue loading normally.");

            Ui.AddVerticalSpace(5);
            if (DrawMitigationCheckbox("Shader buffer guard", _shader.IsEnabled, out var shaderEnabled) && _shader.TrySetEnabled(shaderEnabled))
            {
                _config.Current.EnableShaderBufferGuard = shaderEnabled;
                _config.Save();
            }

            _uiShared.DrawHelpText("Skips a draw when the pixel shader is missing a required constant buffer. Part of a character's appearance may be hidden until the buffer is available.");

            Ui.AddVerticalSpace(5);
            if (DrawMitigationCheckbox("VFX pool guard", _vfx.IsEnabled, out var vfxEnabled) && _vfx.TrySetEnabled(vfxEnabled))
            {
                _config.Current.EnableVfxPoolGuard = vfxEnabled;
                _config.Save();
            }

            _uiShared.DrawHelpText("Checks the VFX pool every 10 seconds. At 95% usage, warns about your own effects or asks PlayerSync to cycle pause for the responsible pair.");
            if (_vfx.PoolUsageText is { } usage)
            {
                ImGui.SameLine();
                ImGui.TextUnformatted(usage);
            }
        }

        private static bool DrawMitigationCheckbox(string label, bool? current, out bool enabled)
        {
            enabled = current == true;
            using var disabled = ImRaii.Disabled(!current.HasValue);

            return ImGui.Checkbox(current.HasValue ? label : label + " (unavailable)", ref enabled);
        }
    }
}