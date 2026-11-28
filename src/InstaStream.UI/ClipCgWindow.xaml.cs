using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using InstaStream.Core.Domain;
using InstaStream.Engine.Graphics;
using InstaStream.UI.ViewModels;
using Microsoft.Win32;

namespace InstaStream.UI;

public partial class ClipCgWindow : Window
{
    private readonly PlaylistItemViewModel _itemVm;
    private readonly IReadOnlyList<CGTemplate> _existingPresets;

    public ClipCgConfigResult? Result { get; private set; }

    public ClipCgWindow(
        PlaylistItemViewModel itemVm,
        SkiaCGOverlayEngine? liveCgEngine,
        IReadOnlyList<CGTemplate> existingPresets,
        int targetClipCount = 1)
    {
        InitializeComponent();
        _itemVm = itemVm;
        _existingPresets = existingPresets;

        ClipHeaderText.Text = targetClipCount > 1
            ? $"CLIP CG OVERLAY ({targetClipCount} SELECTED CLIPS)"
            : $"CLIP CG OVERLAY: {itemVm.MediaItem.Name}";
        CurrentPresetBadge.Text = string.IsNullOrWhiteSpace(itemVm.CgTemplateName)
            ? "Active CG: None"
            : $"Active CG: {itemVm.CgTemplateName}";

        ExistingPresetCombo.ItemsSource = existingPresets;
        var matchedPreset = itemVm.CgTemplateId.HasValue
            ? existingPresets.FirstOrDefault(p => p.Id == itemVm.CgTemplateId.Value)
            : null;
        var parsedState = matchedPreset != null ? SkiaCGOverlayEngine.TryDeserializePresetJson(matchedPreset.JsonData) : null;

        if (parsedState != null && !string.IsNullOrWhiteSpace(parsedState.MediaOverlayPath))
        {
            CgFilePathBox.Text = parsedState.MediaOverlayPath;
            LoopOverlayCheck.IsChecked = parsedState.MediaOverlayLoop;
            OpacitySlider.Value = Math.Clamp(parsedState.MediaOverlayOpacity, 0.1, 1.0);
            UseFileRadio.IsChecked = true;
            ExistingPresetCombo.SelectedItem = existingPresets.FirstOrDefault();
        }
        else if (matchedPreset != null)
        {
            ExistingPresetCombo.SelectedItem = matchedPreset;
            UseExistingRadio.IsChecked = true;
        }
        else
        {
            ExistingPresetCombo.SelectedItem = existingPresets.FirstOrDefault();
            UseFileRadio.IsChecked = true;
        }

        UpdateOpacityLabel();
        UpdateModeEnablement();
    }

    private void ModeRadio_Changed(object sender, RoutedEventArgs e) => UpdateModeEnablement();

    private void UpdateModeEnablement()
    {
        if (FileOptionsPanel == null || ExistingPresetCombo == null) return;
        bool useFile = UseFileRadio.IsChecked == true;
        FileOptionsPanel.IsEnabled = useFile;
        FileOptionsPanel.Opacity = useFile ? 1.0 : 0.48;
        ExistingPresetCombo.IsEnabled = !useFile && _existingPresets.Count > 0;
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateOpacityLabel();

    private void UpdateOpacityLabel()
    {
        if (OpacityValueText != null && OpacitySlider != null)
        {
            OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value * 100)}%";
        }
    }

    private void BrowseCgFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select CG Graphic or Video Overlay (.mov, .mp4, .webm, .gif, .png, All Formats)",
            Filter = MainWindowViewModel.CgMediaFileDialogFilter
        };
        if (dlg.ShowDialog() == true)
        {
            CgFilePathBox.Text = dlg.FileName;
            UseFileRadio.IsChecked = true;
        }
    }

    private void ClearCg_Click(object sender, RoutedEventArgs e)
    {
        Result = new ClipCgConfigResult(null, null, null, ClearPreset: true);
        DialogResult = true;
        Close();
    }

    private void SaveAttach_Click(object sender, RoutedEventArgs e)
    {
        if (UseExistingRadio.IsChecked == true && ExistingPresetCombo.SelectedItem is CGTemplate selectedPreset)
        {
            Result = new ClipCgConfigResult(selectedPreset.Id, selectedPreset.Name, null, ClearPreset: false);
            DialogResult = true;
            Close();
            return;
        }

        string filePath = CgFilePathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            MessageBox.Show(this, "Select a valid CG file (.mov, .mp4, .png, .gif, etc.) using BROWSE CG.", "CG File Required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var tpl = MainWindowViewModel.CreateMediaOverlayTemplate(
            filePath,
            LoopOverlayCheck.IsChecked == true,
            OpacitySlider.Value);

        Result = new ClipCgConfigResult(tpl.Id, tpl.Name, tpl, ClearPreset: false);
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
