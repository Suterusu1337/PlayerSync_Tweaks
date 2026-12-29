using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using PlayerSyncTweaks.UI;
using System;
using System.Numerics;

namespace PlayerSyncTweaks;

public sealed partial class Plugin
{
    private sealed partial class SettingsUi
    {
        private string _djSoundToAdd = string.Empty;
        private string? _selectedDjSound;

        private void DrawAudioHandler()
        {
            var config = _config.Current;
            if (!_music.Connected)
            {
                UiSharedService.TextWrapped("Load a compatible version of PlayerSync to use the experimental audio handler.");
            }
            else if (!_music.RedrawEnabled)
            {
                UiSharedService.TextWrapped("Enable the experimental redraw handler in PlayerSync under Sync Settings > Pair Loading.");
            }
            else if (!_music.HooksEnabled && !config.DebugDisableExperimentalAudioHooks)
            {
                UiSharedService.TextWrapped("Audio handling is unavailable for this game build. PlayerSync will use normal redraws.");
            }

            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed))
            {
                UiSharedService.TextWrapped("These settings are experimental and may change.");
            }

            ImGui.Dummy(new Vector2(10));
            using (ImRaii.Disabled(!_music.Connected || !_music.RedrawEnabled || !_music.HooksEnabled))
            {
                bool audio = config.UseExperimentalAudio;
                if (ImGui.Checkbox("Use experimental audio handler for sync DJs", ref audio))
                {
                    config.UseExperimentalAudio = audio;
                    _music.SaveSettings();
                }

                UiSharedService.TextWrapped("Switch songs without redrawing a sync DJ when only the playing sound file changes. Dance and VFX changes still require a redraw.");
                Ui.AddVerticalSpace(5);
                using (ImRaii.Disabled(!audio || !_music.AutoReloadGearEnabled))
                {
                    bool autoPlay = config.AutoPlaySongOnTrackSelection;
                    if (ImGui.Checkbox("DJ Live Playback Mode (Sync DJ only)", ref autoPlay))
                    {
                        config.AutoPlaySongOnTrackSelection = autoPlay;
                        _config.Save();
                    }

                    UiSharedService.AttachToolTip(audio ? "DJ Live Playback Mode requires Auto-Reload Gear in Glamourer." : "Enable the experimental audio system for sync DJs to use DJ Live Playback Mode.");
                    _uiShared.DrawHelpText("Auto play song on track selection in Penumbra without needing to redraw self.");
                    UiSharedService.TextWrapped("While your emote is active, selecting a track in Penumbra starts it for you and your pairs without a manual redraw.");

                    bool temporary = config.IncludeTemporaryPenumbraSettings;
                    if (ImGui.Checkbox("Trigger updates when temporary mod settings change", ref temporary))
                    {
                        config.IncludeTemporaryPenumbraSettings = temporary;
                        _config.Save();
                    }

                    _uiShared.DrawHelpText("Enabling this will trigger mod updates to sync to other players when using temporary mod settings.");
                }

                Ui.AddVerticalSpace(5);
                using (ImRaii.Disabled(!audio))
                {
                    bool hidden = config.DisableDjVisualEffects;
                    if (ImGui.Checkbox("Hide DJ Visual Effects (Viewer only)", ref hidden))
                    {
                        _music.SetVisuals(hidden);
                    }

                    _uiShared.DrawHelpText("Hide visual effects from all sync DJs on your screen.");
                    bool muted = config.MuteSyncDjAudio;
                    if (ImGui.Checkbox("Mute Sync DJ Audio", ref muted))
                    {
                        _music.SetMute(muted);
                    }

                    _uiShared.DrawHelpText("Filter modded sounds from all sync DJs.");
                    Ui.AddVerticalSpace(5);
                    using (ImRaii.Disabled(_music.Manual.Length == 0))
                    {
                        if (_uiShared.IconTextButton(FontAwesomeIcon.Music, _music.ClearLabel))
                        {
                            _music.ToggleDj(string.Empty);
                        }
                    }

                    DrawDjSoundFiles();
                }
            }

            Ui.AddVerticalSpace(5);
            bool disabled = config.DebugDisableExperimentalAudioHooks;
            if (ImGui.Checkbox("Disable hooks for Experimental Audio", ref disabled))
            {
                config.DebugDisableExperimentalAudioHooks = disabled;
                _music.SaveSettings();
            }

            _uiShared.DrawHelpText("Stops DJ detection, live playback, audio muting and visual suppression.");
        }

        private void DrawDjSoundFiles()
        {
            Ui.AddVerticalSpace(5);
            _uiShared.BigText("Additional DJ Sound Files");
            Ui.AddVerticalSpace(2);
            UiSharedService.TextWrapped("Files starting with bpm and ending in .scd are detected automatically. Add other exact filenames to detect them the next time a song starts.");
            Ui.AddVerticalSpace(5);

            var config = _config.Current;
            var files = config.AdditionalDjSoundFiles ?? [];
            const string add = "Add";
            const string remove = "Remove";
            const string hint = "Filename.scd";
            var style = ImGui.GetStyle();
            float width = ImGui.GetContentRegionAvail().X * 0.5f;
            var addSize = _uiShared.GetIconTextButtonSize(FontAwesomeIcon.Plus, add);
            var removeSize = _uiShared.GetIconTextButtonSize(FontAwesomeIcon.Trash, remove);
            float actionsWidth = addSize.Width + style.ItemSpacing.X + removeSize.Width;
            float inputWidth = width - actionsWidth - style.ItemSpacing.X;
            bool inline = inputWidth >= ImGui.CalcTextSize(hint).X + 2 * style.FramePadding.X;

            ImGui.SetNextItemWidth(inline ? inputWidth : width);
            ImGui.InputTextWithHint("##djSound", hint, ref _djSoundToAdd, 256);
            if (inline)
            {
                ImGui.SameLine();
            }

            var name = _djSoundToAdd.Trim();
            using (ImRaii.Disabled(name.Length <= 4 || !name.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) || name.AsSpan().ContainsAny("\\/:*?\"<>|") || config.IsDjSound(name)))
            {
                if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, add, addSize))
                {
                    config.AdditionalDjSoundFiles = [.. files, name];
                    _djSoundToAdd = string.Empty;
                    _config.Save();
                }
            }

            if (actionsWidth <= width)
            {
                ImGui.SameLine();
            }

            using (ImRaii.Disabled(_selectedDjSound == null))
            {
                if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, remove, removeSize))
                {
                    config.AdditionalDjSoundFiles = Array.FindAll(files, file => !string.Equals(file, _selectedDjSound, StringComparison.OrdinalIgnoreCase));
                    _selectedDjSound = null;
                    _config.Save();
                }
            }

            float height = 5 * ImGui.GetTextLineHeightWithSpacing() - style.ItemSpacing.Y + 2 * style.FramePadding.Y;
            using var list = ImRaii.ListBox("##djSounds", new Vector2(width, height));
            if (list)
            {
                float rowWidth = ImGui.GetContentRegionAvail().X;
                files = config.AdditionalDjSoundFiles ?? [];
                if (files.Length == 0)
                {
                    ImGui.TextDisabled("No entries yet");
                }

                bool hasSelection = false;
                foreach (var file in files)
                {
                    bool selected = string.Equals(file, _selectedDjSound, StringComparison.OrdinalIgnoreCase);
                    var display = string.IsNullOrWhiteSpace(file) ? "(blank entry)" : file;
                    if (ImGui.Selectable(display, selected))
                    {
                        _selectedDjSound = file;
                        selected = true;
                    }

                    if (ImGui.IsItemHovered() && ImGui.CalcTextSize(display).X > rowWidth)
                    {
                        UiSharedService.AttachToolTip(display);
                    }

                    hasSelection |= selected;
                }

                if (!hasSelection)
                {
                    _selectedDjSound = null;
                }
            }
        }
    }
}
