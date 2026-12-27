using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using InstaStream.Core.Domain;
using InstaStream.Engine.Services;
using InstaStream.UI.Services;
using InstaStream.UI.ViewModels;

namespace InstaStream.UI;

public partial class MainWindow : Window
{
    private readonly HotkeyService? _hotkeyService;
    private readonly AppUpdateService _updateService;
    private UpdatePromptWindow? _activeUpdateWindow;
    private string? _dismissedUpdateTag;
    private bool _isCheckingUpdates;
    private MainWindowViewModel? _wiredVm;
    private readonly Dictionary<string, double> _customColumnWidths = new(StringComparer.Ordinal);
    private bool _suppressColumnLayoutSave;
    private CancellationTokenSource? _columnSaveDebounceCts;
    private DependencyPropertyDescriptor? _columnWidthDescriptor;

    public Action<Dictionary<string, double>, Dictionary<string, int>>? ColumnLayoutChanged { get; set; }

    private static readonly (int Index, double BaseWidth)[] RundownCompactColumnWidths =
    {
        (0, 40),  // No.
        (1, 76),  // Start Time
        (2, 72),  // End Time
        (4, 74),  // Trim
        (5, 70),  // Duration
        (6, 56),  // Audio
        (7, 56),  // Trans
        (8, 78)   // CG
    };

    public MainWindow()
    {
        InitializeComponent();
        _updateService = new AppUpdateService();
        DataContextChanged += (_, ev) =>
        {
            RundownContextMenu.DataContext = ev.NewValue;
            WireViewModel(ev.NewValue as MainWindowViewModel);
        };
        InitializePlaylistTypography();
    }

    public MainWindow(
        MainWindowViewModel viewModel,
        HotkeyService? hotkeyService = null,
        AppUpdateService? updateService = null)
    {
        InitializeComponent();
        _hotkeyService = hotkeyService;
        _updateService = updateService ?? new AppUpdateService();
        DataContext = viewModel;
        RundownContextMenu.DataContext = viewModel;
        DataContextChanged += (_, ev) =>
        {
            RundownContextMenu.DataContext = ev.NewValue;
            WireViewModel(ev.NewValue as MainWindowViewModel);
        };
        WireViewModel(viewModel);
        InitializePlaylistTypography();
    }

    private void WireViewModel(MainWindowViewModel? vm)
    {
        if (ReferenceEquals(_wiredVm, vm)) return;
        if (_wiredVm != null)
        {
            _wiredVm.FollowOnAirRequested -= OnFollowOnAirRequested;
            _wiredVm.PlaylistSearchMatched -= OnPlaylistSearchMatched;
        }
        _wiredVm = vm;
        if (_wiredVm != null)
        {
            _wiredVm.FollowOnAirRequested += OnFollowOnAirRequested;
            _wiredVm.PlaylistSearchMatched += OnPlaylistSearchMatched;
            _wiredVm.SetMainWindowMinimized(WindowState == WindowState.Minimized);
        }
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        _wiredVm?.SetMainWindowMinimized(WindowState == WindowState.Minimized);
    }

    private void OnPlaylistSearchMatched(object? sender, PlaylistItemViewModel itemVm)
    {
        void SelectAndScroll()
        {
            if (RundownGrid != null && RundownGrid.Items.Contains(itemVm))
            {
                RestoreGridSelection(new[] { itemVm });
            }
        }

        if (Dispatcher.CheckAccess())
            SelectAndScroll();
        else
            Dispatcher.BeginInvoke((Action)SelectAndScroll);
    }

    private void OnFollowOnAirRequested(object? sender, PlaylistItemViewModel itemVm)
    {
        void ScrollIfPresent()
        {
            if (RundownGrid != null && RundownGrid.Items.Contains(itemVm))
            {
                RundownGrid.ScrollIntoView(itemVm);
            }
        }

        if (Dispatcher.CheckAccess())
            ScrollIfPresent();
        else
            Dispatcher.BeginInvoke((Action)ScrollIfPresent);
    }

    private void InitializePlaylistTypography()
    {
        ApplyPlaylistColumnWidths(AppThemeManager.CurrentPlaylistFontSize);
        RefreshHotkeyToolTips();
        AppThemeManager.PlaylistFontSizeChanged += OnPlaylistFontSizeChanged;

        _columnWidthDescriptor = DependencyPropertyDescriptor.FromProperty(DataGridColumn.WidthProperty, typeof(DataGridColumn));
        if (_columnWidthDescriptor != null && RundownGrid?.Columns != null)
        {
            foreach (var col in RundownGrid.Columns)
            {
                _columnWidthDescriptor.AddValueChanged(col, OnRundownColumnWidthChanged);
            }
        }

        Closed += (_, _) =>
        {
            AppThemeManager.PlaylistFontSizeChanged -= OnPlaylistFontSizeChanged;
            if (_wiredVm != null)
            {
                _wiredVm.FollowOnAirRequested -= OnFollowOnAirRequested;
                _wiredVm = null;
            }
            if (_columnWidthDescriptor != null && RundownGrid?.Columns != null)
            {
                foreach (var col in RundownGrid.Columns)
                {
                    _columnWidthDescriptor.RemoveValueChanged(col, OnRundownColumnWidthChanged);
                }
            }
            _columnSaveDebounceCts?.Cancel();
            _columnSaveDebounceCts?.Dispose();
            _columnSaveDebounceCts = null;
        };
    }

    private void OnPlaylistFontSizeChanged(double fontSize)
    {
        if (Dispatcher.CheckAccess())
        {
            ApplyPlaylistColumnWidths(fontSize);
        }
        else
        {
            Dispatcher.BeginInvoke(() => ApplyPlaylistColumnWidths(fontSize));
        }
    }

    private void ApplyPlaylistColumnWidths(double fontSize)
    {
        if (RundownGrid?.Columns == null || RundownGrid.Columns.Count == 0)
            return;

        _suppressColumnLayoutSave = true;
        try
        {
            double scale = Math.Max(1.0, fontSize / AppThemeManager.DefaultPlaylistFontSize);
            foreach (var (index, baseWidth) in RundownCompactColumnWidths)
            {
                if (index >= 0 && index < RundownGrid.Columns.Count)
                {
                    var col = RundownGrid.Columns[index];
                    double scaledWidth = Math.Ceiling(baseWidth * scale);
                    string header = col.Header?.ToString() ?? string.Empty;
                    double targetWidth = _customColumnWidths.TryGetValue(header, out double custom)
                        ? Math.Max(custom, scaledWidth)
                        : scaledWidth;
                    col.Width = new DataGridLength(targetWidth);
                }
            }
            RundownGrid.UpdateLayout();
        }
        finally
        {
            _suppressColumnLayoutSave = false;
        }
    }

    public void ApplySavedColumnLayout(AppPreferences prefs)
    {
        if (prefs == null || RundownGrid?.Columns == null || RundownGrid.Columns.Count == 0)
            return;

        _suppressColumnLayoutSave = true;
        try
        {
            _customColumnWidths.Clear();
            if (prefs.RundownColumnWidths != null)
            {
                foreach (var kv in prefs.RundownColumnWidths)
                {
                    if (double.IsFinite(kv.Value) && kv.Value >= 24 && kv.Value <= 2000)
                    {
                        _customColumnWidths[kv.Key] = kv.Value;
                    }
                }
            }

            foreach (var col in RundownGrid.Columns)
            {
                string header = col.Header?.ToString() ?? string.Empty;
                if (_customColumnWidths.TryGetValue(header, out double savedW))
                {
                    col.Width = new DataGridLength(savedW);
                }
            }

            ApplyPlaylistColumnWidths(AppThemeManager.CurrentPlaylistFontSize);

            if (prefs.RundownColumnDisplayIndices != null && prefs.RundownColumnDisplayIndices.Count > 0)
            {
                var ordered = RundownGrid.Columns
                    .Select((col, origIdx) => (
                        Col: col,
                        Target: prefs.RundownColumnDisplayIndices.TryGetValue(col.Header?.ToString() ?? string.Empty, out int savedIdx)
                            ? savedIdx
                            : origIdx,
                        Orig: origIdx))
                    .OrderBy(x => x.Target)
                    .ThenBy(x => x.Orig)
                    .ToList();

                for (int i = 0; i < ordered.Count; i++)
                {
                    ordered[i].Col.DisplayIndex = i;
                }
            }
        }
        finally
        {
            _suppressColumnLayoutSave = false;
        }
    }

    private void OnRundownColumnWidthChanged(object? sender, EventArgs e)
    {
        if (_suppressColumnLayoutSave) return;
        ScheduleColumnLayoutSave();
    }

    private void RundownGrid_ColumnReordered(object? sender, DataGridColumnEventArgs e)
    {
        if (_suppressColumnLayoutSave) return;
        ScheduleColumnLayoutSave();
    }

    private void ScheduleColumnLayoutSave()
    {
        var previous = _columnSaveDebounceCts;
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _columnSaveDebounceCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                await Dispatcher.InvokeAsync(CaptureAndNotifyColumnLayout);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                AppLog.Warn("MainWindow", "Failed saving rundown column layout.", ex);
            }
            finally
            {
                if (ReferenceEquals(_columnSaveDebounceCts, cts))
                {
                    _columnSaveDebounceCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private void CaptureAndNotifyColumnLayout()
    {
        if (RundownGrid?.Columns == null || RundownGrid.Columns.Count == 0) return;

        var widths = new Dictionary<string, double>(StringComparer.Ordinal);
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);

        _customColumnWidths.Clear();
        foreach (var col in RundownGrid.Columns)
        {
            string header = col.Header?.ToString() ?? string.Empty;
            if (string.IsNullOrEmpty(header)) continue;

            indices[header] = col.DisplayIndex;
            if (!col.Width.IsStar && col.ActualWidth >= 24)
            {
                double w = Math.Round(col.ActualWidth, 1);
                widths[header] = w;
                _customColumnWidths[header] = w;
            }
        }

        ColumnLayoutChanged?.Invoke(widths, indices);
    }

    private void ResetColumnsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (RundownGrid?.Columns == null) return;
        _suppressColumnLayoutSave = true;
        try
        {
            _customColumnWidths.Clear();
            for (int i = 0; i < RundownGrid.Columns.Count; i++)
            {
                RundownGrid.Columns[i].DisplayIndex = i;
            }
            if (RundownGrid.Columns.Count > 10)
            {
                RundownGrid.Columns[3].Width = new DataGridLength(1, DataGridLengthUnitType.Star);
                RundownGrid.Columns[9].Width = new DataGridLength(265);
                RundownGrid.Columns[10].Width = new DataGridLength(230);
            }
        }
        finally
        {
            _suppressColumnLayoutSave = false;
        }

        ApplyPlaylistColumnWidths(AppThemeManager.CurrentPlaylistFontSize);
        ColumnLayoutChanged?.Invoke(new Dictionary<string, double>(), new Dictionary<string, int>());
        if (DataContext is MainWindowViewModel vm)
        {
            vm.StatusText = "Reset rundown column widths and order to defaults.";
        }
    }

    public void RefreshHotkeyToolTips()
    {
        if (_hotkeyService == null) return;
        var map = _hotkeyService.GetRegisteredHotkeys()
            .ToDictionary(k => k.Action, k => HotkeyService.FormatGesture(k.Gesture), StringComparer.OrdinalIgnoreCase);

        string KeyOr(string action, string fallback)
            => map.TryGetValue(action, out var g) && !string.IsNullOrWhiteSpace(g) ? g : fallback;

        if (PlayTransportBtn != null)
            PlayTransportBtn.ToolTip = $"Play / Resume On-Air ({KeyOr("Play", "F5")} / {KeyOr("PlayPause", "Space")})";
        if (PauseTransportBtn != null)
            PauseTransportBtn.ToolTip = $"Pause / Resume On-Air ({KeyOr("PlayPause", "Space")})";
        if (CueTransportBtn != null)
            CueTransportBtn.ToolTip = $"Cue selected clip on PGM & hold Frame 0 ({KeyOr("Cue", "F6")})";
        if (StopTransportBtn != null)
            StopTransportBtn.ToolTip = $"Stop Output & Preserve Queue ({KeyOr("Stop", "F7")})";
        if (NextTransportBtn != null)
            NextTransportBtn.ToolTip = $"Advance to Next Clip ({KeyOr("Next", "F8")})";
        if (MarkInToolbarBtn != null)
            MarkInToolbarBtn.ToolTip = $"Mark In at active playhead ({KeyOr("MarkIn", "[")})";
        if (MarkOutToolbarBtn != null)
            MarkOutToolbarBtn.ToolTip = $"Mark Out at active playhead ({KeyOr("MarkOut", "]")})";
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F && DataContext is MainWindowViewModel findVm)
        {
            OpenAndFocusPlaylistSearch(findVm);
            e.Handled = true;
            return;
        }

        bool notEditingText =
            e.OriginalSource is not TextBoxBase &&
            e.OriginalSource is not PasswordBox &&
            e.OriginalSource is not ComboBox &&
            e.OriginalSource is not ComboBoxItem &&
            e.OriginalSource is not MenuItem;

        if (notEditingText && DataContext is MainWindowViewModel vm)
        {
            if (vm.IsPlaylistSearchVisible && e.Key == Key.Escape)
            {
                ClosePlaylistSearchAndFocusGrid(vm);
                e.Handled = true;
                return;
            }

            if (vm.IsPlaylistSearchVisible && e.Key == Key.F3)
            {
                if (Keyboard.Modifiers == ModifierKeys.Shift)
                    vm.FindPreviousPlaylistMatch();
                else if (Keyboard.Modifiers == ModifierKeys.None)
                    vm.FindNextPlaylistMatch();
                e.Handled = true;
                return;
            }

            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                switch (e.Key)
                {
                    case Key.C:
                        vm.CopySelectedMedia();
                        e.Handled = true;
                        return;
                    case Key.X:
                        _ = vm.CutSelectedMediaAsync();
                        e.Handled = true;
                        return;
                    case Key.V:
                        _ = PasteAndSelectAsync(vm);
                        e.Handled = true;
                        return;
                    case Key.D:
                        _ = DuplicateAndSelectAsync(vm);
                        e.Handled = true;
                        return;
                    case Key.O:
                        if (vm.AddMediaCommand.CanExecute(null)) vm.AddMediaCommand.Execute(null);
                        e.Handled = true;
                        return;
                    case Key.S:
                        if (vm.SavePlaylistCommand.CanExecute(null)) vm.SavePlaylistCommand.Execute(null);
                        e.Handled = true;
                        return;
                }
            }

            if (e.Key == Key.Delete &&
                RundownGrid.IsKeyboardFocusWithin &&
                (vm.SelectedItemsCount > 0 || vm.SelectedItem != null))
            {
                _ = vm.RemoveMediaAsync();
                e.Handled = true;
                return;
            }
        }

        if (_hotkeyService != null && notEditingText)
        {
            if (_hotkeyService.TryDispatchKey(e.Key, Keyboard.Modifiers))
            {
                e.Handled = true;
                return;
            }
        }
        base.OnPreviewKeyDown(e);
    }

    private async Task PasteAndSelectAsync(MainWindowViewModel vm)
    {
        await vm.PasteMediaAsync();
        if (vm.SelectedItems.Count > 0)
        {
            RestoreGridSelection(vm.SelectedItems);
        }
    }

    private async Task DuplicateAndSelectAsync(MainWindowViewModel vm)
    {
        await vm.DuplicateSelectedMediaAsync();
        if (vm.SelectedItems.Count > 0)
        {
            RestoreGridSelection(vm.SelectedItems);
        }
    }

    private void OpenAndFocusPlaylistSearch(MainWindowViewModel vm)
    {
        vm.OpenPlaylistSearch();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            PlaylistSearchBox?.Focus();
            PlaylistSearchBox?.SelectAll();
        });
    }

    private void ClosePlaylistSearchAndFocusGrid(MainWindowViewModel vm)
    {
        vm.ClosePlaylistSearch();
        RundownGrid?.Focus();
    }

    private void FindInPlaylistMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            OpenAndFocusPlaylistSearch(vm);
        }
    }

    private void ClosePlaylistSearchButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            ClosePlaylistSearchAndFocusGrid(vm);
        }
    }

    private void PlaylistSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        if (e.Key == Key.Escape)
        {
            ClosePlaylistSearchAndFocusGrid(vm);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter || e.Key == Key.F3)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                vm.FindPreviousPlaylistMatch();
            else
                vm.FindNextPlaylistMatch();
            e.Handled = true;
        }
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.IsUserSeeking = true;
        }
    }

    private async void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && sender is Slider slider)
        {
            vm.IsUserSeeking = false;
            try
            {
                await vm.SeekToSecondsAsync(slider.Value);
            }
            catch (Exception ex)
            {
                InstaStream.Core.Domain.AppLog.Warn("MainWindow", "Failed seeking program slider.", ex);
                vm.StatusText = $"Seek warning: {ex.Message}";
            }
        }
    }

    private void SeekSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.IsUserSeeking = false;
        }
    }

    private void PvwSeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.IsUserSeekingPvw = true;
        }
    }

    private async void PvwSeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && sender is Slider slider)
        {
            vm.IsUserSeekingPvw = false;
            try
            {
                await vm.SeekPvwToSecondsAsync(slider.Value);
            }
            catch (Exception ex)
            {
                InstaStream.Core.Domain.AppLog.Warn("MainWindow", "Failed seeking preview slider.", ex);
                vm.StatusText = $"Preview seek warning: {ex.Message}";
            }
        }
    }

    private void PvwSeekSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.IsUserSeekingPvw = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        (DataContext as MainWindowViewModel)?.Cleanup();
        base.OnClosed(e);
    }

    private void RundownGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChanged) return;
        if (DataContext is MainWindowViewModel vm)
        {
            vm.SetSelectedItems(RundownGrid.SelectedItems.OfType<PlaylistItemViewModel>());
        }
    }

    private const string RundownDragFormat = "InstaStream.RundownItems";
    private Point _dragStartPoint;
    private PlaylistItemViewModel? _dragCandidateItem;
    private PlaylistItemViewModel? _pendingCollapseToItem;
    private PlaylistItemViewModel? _selectionAnchorItem;
    private List<PlaylistItemViewModel>? _dragSelectionSnapshot;
    private DataGridRow? _dropHighlightRow;
    private bool _suppressSelectionChanged;

    private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T matched) return matched;
            current = current is System.Windows.Media.Visual || current is System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private static T? FindVisualDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root == null) return null;
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T matched) return matched;
            var nested = FindVisualDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    public static IReadOnlyList<PlaylistItemViewModel> ComputeShiftSelectionRange(
        IList<PlaylistItemViewModel> items,
        PlaylistItemViewModel? anchor,
        PlaylistItemViewModel clicked)
    {
        int endIdx = items.IndexOf(clicked);
        if (endIdx < 0) return Array.Empty<PlaylistItemViewModel>();
        int startIdx = anchor != null ? items.IndexOf(anchor) : -1;
        if (startIdx < 0) startIdx = endIdx;
        int lo = Math.Min(startIdx, endIdx);
        int hi = Math.Max(startIdx, endIdx);
        var range = new List<PlaylistItemViewModel>(hi - lo + 1);
        for (int i = lo; i <= hi; i++)
        {
            range.Add(items[i]);
        }
        return range;
    }

    private void ApplyGridMultiSelection(
        DataGrid grid,
        MainWindowViewModel vm,
        IReadOnlyList<PlaylistItemViewModel> itemsToAdd,
        PlaylistItemViewModel? activeItem,
        bool clearExisting)
    {
        _suppressSelectionChanged = true;
        try
        {
            if (clearExisting)
            {
                grid.SelectedItems.Clear();
            }
            if (activeItem != null && !grid.SelectedItems.Contains(activeItem))
            {
                grid.SelectedItems.Add(activeItem);
            }
            foreach (var item in itemsToAdd)
            {
                if (!grid.SelectedItems.Contains(item))
                {
                    grid.SelectedItems.Add(item);
                }
            }
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        var ordered = grid.SelectedItems.OfType<PlaylistItemViewModel>().OrderBy(i => i.Index).ToList();
        _dragSelectionSnapshot = ordered;
        vm.SetSelectedItems(ordered);
    }

    private void RundownGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragCandidateItem = null;
        _pendingCollapseToItem = null;
        _dragSelectionSnapshot = null;

        if (sender is not DataGrid grid || DataContext is not MainWindowViewModel vm || e.OriginalSource is not DependencyObject dep)
        {
            return;
        }

        // Ignore clicks on headers, scrollbars, buttons, or interactive inputs
        if (FindVisualAncestor<DataGridColumnHeader>(dep) != null ||
            FindVisualAncestor<ScrollBar>(dep) != null ||
            FindVisualAncestor<ButtonBase>(dep) != null)
        {
            return;
        }

        var row = FindVisualAncestor<DataGridRow>(dep);
        if (row?.Item is not PlaylistItemViewModel rowVm) return;

        var mods = Keyboard.Modifiers;
        bool ctrlHeld = (mods & ModifierKeys.Control) != 0;
        bool shiftHeld = (mods & ModifierKeys.Shift) != 0;

        if (shiftHeld)
        {
            var anchor = (_selectionAnchorItem != null && vm.PlaylistItems.Contains(_selectionAnchorItem))
                ? _selectionAnchorItem
                : (vm.SelectedItem != null && vm.PlaylistItems.Contains(vm.SelectedItem) ? vm.SelectedItem : rowVm);
            _selectionAnchorItem = anchor;
            var range = ComputeShiftSelectionRange(vm.PlaylistItems, anchor, rowVm);
            ApplyGridMultiSelection(grid, vm, range, activeItem: rowVm, clearExisting: !ctrlHeld);
        }
        else if (ctrlHeld)
        {
            _suppressSelectionChanged = true;
            try
            {
                if (grid.SelectedItems.Contains(rowVm))
                    grid.SelectedItems.Remove(rowVm);
                else
                    grid.SelectedItems.Add(rowVm);
            }
            finally
            {
                _suppressSelectionChanged = false;
            }
            _selectionAnchorItem = rowVm;
            var ordered = grid.SelectedItems.OfType<PlaylistItemViewModel>().OrderBy(i => i.Index).ToList();
            _dragSelectionSnapshot = ordered;
            vm.SetSelectedItems(ordered);
        }
        else if (row.IsSelected && grid.SelectedItems.Count > 1)
        {
            _selectionAnchorItem = rowVm;
            _pendingCollapseToItem = rowVm;
            _dragSelectionSnapshot = grid.SelectedItems.OfType<PlaylistItemViewModel>()
                .OrderBy(i => i.Index)
                .ToList();
        }
        else
        {
            _selectionAnchorItem = rowVm;
            ApplyGridMultiSelection(grid, vm, new[] { rowVm }, activeItem: rowVm, clearExisting: true);
        }

        _dragStartPoint = e.GetPosition(grid);
        _dragCandidateItem = rowVm;

        if (!grid.IsKeyboardFocusWithin)
        {
            grid.Focus();
        }
        row.Focus();
        e.Handled = true;
    }

    private void RundownGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingCollapseToItem != null && DataContext is MainWindowViewModel vm)
        {
            var clicked = _pendingCollapseToItem;
            _selectionAnchorItem = clicked;
            ApplyGridMultiSelection(RundownGrid, vm, new[] { clicked }, activeItem: clicked, clearExisting: true);
        }

        _pendingCollapseToItem = null;
        _dragCandidateItem = null;
        _dragSelectionSnapshot = null;
    }

    private void RundownGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidateItem == null)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _dragCandidateItem = null;
                _pendingCollapseToItem = null;
                _dragSelectionSnapshot = null;
            }
            return;
        }
        if (sender is not DataGrid grid || DataContext is not MainWindowViewModel vm) return;

        var pos = e.GetPosition(grid);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var dragItems = _dragSelectionSnapshot is { Count: > 0 }
            ? _dragSelectionSnapshot
            : new List<PlaylistItemViewModel> { _dragCandidateItem };

        _dragCandidateItem = null;
        _pendingCollapseToItem = null;
        _dragSelectionSnapshot = null;

        RestoreGridSelection(dragItems);
        vm.SetSelectedItems(dragItems);

        if (Mouse.Captured != null)
        {
            Mouse.Capture(null);
        }

        var data = new DataObject(RundownDragFormat, dragItems);
        try
        {
            DragDrop.DoDragDrop(grid, data, DragDropEffects.Move);
        }
        finally
        {
            ClearDropTargetHighlight();
        }
    }

    private void RundownGrid_DragOver(object sender, DragEventArgs e)
    {
        bool isRundownDrag = e.Data.GetDataPresent(RundownDragFormat);
        bool isFileDrop = e.Data.GetDataPresent(DataFormats.FileDrop);

        if (!isRundownDrag && !isFileDrop)
        {
            ClearDropTargetHighlight();
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = isRundownDrag ? DragDropEffects.Move : DragDropEffects.Copy;
        e.Handled = true;

        AutoScrollRundownDuringDrag(e.GetPosition(RundownGrid));
        UpdateDropTargetHighlight(e.OriginalSource as DependencyObject);
    }

    private void RundownGrid_DragLeave(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(RundownGrid);
        if (pos.X < 0 || pos.Y < 0 || pos.X >= RundownGrid.ActualWidth || pos.Y >= RundownGrid.ActualHeight)
        {
            ClearDropTargetHighlight();
        }
    }

    private void AutoScrollRundownDuringDrag(Point pos)
    {
        var sv = FindVisualDescendant<ScrollViewer>(RundownGrid);
        if (sv == null) return;

        const double edgeZone = 32.0;
        const double headerAllowance = 26.0;
        if (pos.Y > headerAllowance && pos.Y < headerAllowance + edgeZone)
        {
            sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset - 1));
        }
        else if (pos.Y > RundownGrid.ActualHeight - edgeZone)
        {
            sv.ScrollToVerticalOffset(sv.VerticalOffset + 1);
        }
    }

    private void UpdateDropTargetHighlight(DependencyObject? source)
    {
        var targetRow = source != null ? FindVisualAncestor<DataGridRow>(source) : null;
        if (ReferenceEquals(targetRow, _dropHighlightRow)) return;

        ClearDropTargetHighlight();
        if (targetRow != null)
        {
            _dropHighlightRow = targetRow;
            targetRow.BorderBrush = System.Windows.Media.Brushes.Gold;
            targetRow.BorderThickness = new Thickness(0, 2, 0, 2);
        }
    }

    private void ClearDropTargetHighlight()
    {
        if (_dropHighlightRow != null)
        {
            _dropHighlightRow.ClearValue(BorderBrushProperty);
            _dropHighlightRow.ClearValue(BorderThicknessProperty);
            _dropHighlightRow = null;
        }
    }

    private void RundownGrid_Drop(object sender, DragEventArgs e)
    {
        ClearDropTargetHighlight();
        if (DataContext is not MainWindowViewModel vm) return;

        var targetRow = e.OriginalSource is DependencyObject dep
            ? FindVisualAncestor<DataGridRow>(dep)
            : null;
        int? hoveredSlot = targetRow?.Item is PlaylistItemViewModel targetVm
            ? vm.PlaylistItems.IndexOf(targetVm) is int idx and >= 0 ? idx : null
            : null;

        if (e.Data.GetDataPresent(RundownDragFormat) &&
            e.Data.GetData(RundownDragFormat) is List<PlaylistItemViewModel> draggedItems &&
            draggedItems.Count > 0)
        {
            int targetIdx = hoveredSlot ?? Math.Max(0, vm.PlaylistItems.Count - 1);
            if (vm.MoveItemsToSlot(draggedItems, targetIdx))
            {
                RestoreGridSelection(draggedItems);
            }
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            _ = vm.ImportFilesAsync(files, hoveredSlot);
            e.Handled = true;
        }
    }

    private void RestoreGridSelection(IReadOnlyList<PlaylistItemViewModel> items)
    {
        if (items.Count == 0) return;
        _selectionAnchorItem = items[0];
        _suppressSelectionChanged = true;
        try
        {
            RundownGrid.SelectedItems.Clear();
            foreach (var item in items)
            {
                RundownGrid.SelectedItems.Add(item);
            }
        }
        finally
        {
            _suppressSelectionChanged = false;
        }
        if (DataContext is MainWindowViewModel vm)
        {
            vm.SetSelectedItems(RundownGrid.SelectedItems.OfType<PlaylistItemViewModel>());
        }
        RundownGrid.ScrollIntoView(items[0]);
    }

    private void OpenScheduleWindowMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var win = new ScheduleWindow
        {
            Owner = this,
            DataContext = vm
        };
        win.ShowDialog();
    }

    private void ExitMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void ToolsMenuItem_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && ReferenceEquals(e.OriginalSource, sender))
        {
            await vm.RefreshDeckLinkDevicesAsync();
        }
    }

    private async void DeckLinkPortMenuItem_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem parent || DataContext is not MainWindowViewModel vm) return;

        // Populate from the last snapshot immediately; rebuild once the background query has finished.
        PopulateDeckLinkPortMenu(parent, vm);
        await vm.RefreshDeckLinkDevicesAsync();
        if (parent.IsSubmenuOpen) PopulateDeckLinkPortMenu(parent, vm);
    }

    private void PopulateDeckLinkPortMenu(MenuItem parent, MainWindowViewModel vm)
    {
        parent.Items.Clear();

        var devices = vm.DetectedDeckLinkDevices;
        var busyStates = vm.DetectedDeckLinkBusyStates;
        if (devices.Count == 0)
        {
            parent.Items.Add(new MenuItem { Header = "(No DeckLink card detected)", IsEnabled = false });
            return;
        }

        for (int i = 0; i < devices.Count; i++)
        {
            int idx = i;
            bool isBusy = i < busyStates.Count && busyStates[i];
            var item = new MenuItem
            {
                Header = isBusy ? $"{devices[i]} (In Use)" : devices[i],
                IsCheckable = true,
                IsChecked = vm.SelectedDeckLinkDeviceIndex == idx
            };
            item.Click += (_, _) => vm.SelectDeckLinkDevice(idx);
            parent.Items.Add(item);
        }
    }

    private void HelpOpenLogsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppLog.LogDirectory);
            Process.Start(new ProcessStartInfo(AppLog.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("MainWindow", "Unable to open logs folder.", ex);
            MessageBox.Show(
                this,
                $"Could not open diagnostic logs folder:\n{AppLog.LogDirectory}\n\n{ex.Message}",
                "Diagnostic Logs",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void HelpShortcutsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Broadcast & Rundown Shortcuts:");
        sb.AppendLine();

        if (_hotkeyService != null)
        {
            foreach (var (action, gesture) in _hotkeyService.GetRegisteredHotkeys())
            {
                sb.AppendLine($"  {HotkeyService.FormatGesture(gesture),-16} : {action}");
            }
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine("  F5 / Space       : Play / Pause On-Air");
            sb.AppendLine("  F6               : Cue Selected Clip & Hold Frame");
            sb.AppendLine("  F7               : Stop Output (Keep Queue)");
            sb.AppendLine("  F8               : Next Clip");
            sb.AppendLine("  M                : Mute / Unmute Audio");
            sb.AppendLine("  [ / ]            : Mark In / Mark Out");
            sb.AppendLine();
        }

        sb.AppendLine("  Ctrl+F           : Find / Search in Playlist");
        sb.AppendLine("  Ctrl+O           : Add Video / Media");
        sb.AppendLine("  Ctrl+S           : Save Active Playlist");
        sb.AppendLine("  Ctrl+C / Ctrl+X  : Copy / Cut Selected Clip(s)");
        sb.AppendLine("  Ctrl+V / Ctrl+D  : Paste Below / Duplicate Clip(s)");
        sb.AppendLine("  Del              : Remove Selected Clip(s)");
        sb.AppendLine("  Right-Click Jump : Cue & Play Row Immediately");

        MessageBox.Show(
            this,
            sb.ToString(),
            "Keyboard Shortcuts - Insta Stream",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    public Window CreateAboutDialog()
    {
        var iconUri = new Uri("pack://application:,,,/InstaStream.UI;component/Assets/instastream.ico", UriKind.Absolute);
        var logoUri = new Uri("pack://application:,,,/InstaStream.UI;component/Assets/instastream-logo.png", UriKind.Absolute);

        var logoImg = new Image
        {
            Source = new System.Windows.Media.Imaging.BitmapImage(logoUri),
            Width = 72,
            Height = 72,
            Margin = new Thickness(0, 2, 16, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(logoImg, System.Windows.Media.BitmapScalingMode.HighQuality);

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        titleRow.Children.Add(new TextBlock
        {
            Text = "Insta Stream",
            FontSize = 19,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var versionBadge = new Border
        {
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        versionBadge.SetResourceReference(Border.BackgroundProperty, "StudioAccentBrush");
        versionBadge.SetResourceReference(Border.BorderBrushProperty, "StudioClockBorderBrush");
        versionBadge.Child = new TextBlock
        {
            Text = $"Version {AppUpdateService.GetInstalledDisplayVersion()}",
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Foreground = System.Windows.Media.Brushes.White
        };
        titleRow.Children.Add(versionBadge);

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(titleRow);

        var subText = new TextBlock
        {
            Text = "Broadcast Playout & Live NDI Automation Console",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 2, 0, 8)
        };
        subText.SetResourceReference(ForegroundProperty, "StudioAccentHoverBrush");
        infoStack.Children.Add(subText);

        var bodyText = new TextBlock
        {
            Text = "24/7 automated playlist playout, live NDI/Capture/RTMP switching, SkiaSharp CG overlays, dual PVW/PGM monitoring, scheduler automation, and LAN Web Remote control.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5
        };
        bodyText.SetResourceReference(ForegroundProperty, "StudioTextMutedBrush");
        infoStack.Children.Add(bodyText);

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(logoImg, 0);
        Grid.SetColumn(infoStack, 1);
        headerGrid.Children.Add(logoImg);
        headerGrid.Children.Add(infoStack);

        var creditsPanel = new StackPanel();
        var madeWithText = new TextBlock
        {
            Text = "Made with love by Rawaz",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        };
        madeWithText.SetResourceReference(ForegroundProperty, "StudioTextPrimaryBrush");
        creditsPanel.Children.Add(madeWithText);

        var licenseText = new TextBlock
        {
            Text = "License: Personal / Individual Non-Commercial Use Only (© 2026 Rawaz). Commercial or corporate use requires a separate license.",
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        licenseText.SetResourceReference(ForegroundProperty, "StudioTextMutedBrush");
        creditsPanel.Children.Add(licenseText);

        var emailLink = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("rawazaziz8@gmail.com"))
        {
            NavigateUri = new Uri("mailto:rawazaziz8@gmail.com"),
            ToolTip = "Click to open email client (rawazaziz8@gmail.com)"
        };
        emailLink.SetResourceReference(System.Windows.Documents.Hyperlink.ForegroundProperty, "StudioAccentHoverBrush");
        emailLink.RequestNavigate += (_, navArgs) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(navArgs.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch
            {
                try { Clipboard.SetText("rawazaziz8@gmail.com"); } catch { }
            }
            navArgs.Handled = true;
        };

        var contactText = new TextBlock { FontSize = 11.5 };
        contactText.SetResourceReference(ForegroundProperty, "StudioTextMutedBrush");
        contactText.Inlines.Add(new System.Windows.Documents.Run("Contact: "));
        contactText.Inlines.Add(emailLink);
        creditsPanel.Children.Add(contactText);

        var ndiLink = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("ndi.video"))
        {
            NavigateUri = new Uri("https://ndi.video"),
            ToolTip = "Learn more about Vizrt NDI"
        };
        ndiLink.SetResourceReference(System.Windows.Documents.Hyperlink.ForegroundProperty, "StudioAccentHoverBrush");
        ndiLink.RequestNavigate += (_, navArgs) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(navArgs.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch { }
            navArgs.Handled = true;
        };

        var ndiNotice = new TextBlock { FontSize = 10, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        ndiNotice.SetResourceReference(ForegroundProperty, "StudioTextMutedBrush");
        ndiNotice.Inlines.Add(new System.Windows.Documents.Run("NDI® is a registered trademark of Vizrt NDI AB — "));
        ndiNotice.Inlines.Add(ndiLink);
        creditsPanel.Children.Add(ndiNotice);

        var creditsCard = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 14, 0, 0),
            Child = creditsPanel
        };
        creditsCard.SetResourceReference(Border.BackgroundProperty, "StudioCardBrush");
        creditsCard.SetResourceReference(Border.BorderBrushProperty, "StudioBorderBrush");

        var okBtn = new Button
        {
            Content = "CLOSE",
            IsDefault = true,
            IsCancel = true,
            Width = 90,
            Padding = new Thickness(8, 5, 8, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        okBtn.Style = FindResource("StudioPrimaryButton") as Style;

        var layout = new StackPanel { Margin = new Thickness(18) };
        layout.Children.Add(headerGrid);
        layout.Children.Add(creditsCard);
        layout.Children.Add(okBtn);

        var aboutWin = new Window
        {
            Title = $"About Insta Stream - Version {AppUpdateService.GetInstalledDisplayVersion()}",
            Icon = System.Windows.Media.Imaging.BitmapFrame.Create(iconUri),
            Width = 500,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Content = layout
        };
        aboutWin.SetResourceReference(BackgroundProperty, "StudioCanvasBrush");
        aboutWin.SetResourceReference(ForegroundProperty, "StudioTextPrimaryBrush");
        okBtn.Click += (_, _) => aboutWin.Close();
        return aboutWin;
    }

    public void ScheduleBackgroundUpdateCheck()
    {
        _ = CheckForUpdatesOnStartupAsync();
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            await Task.Delay(2500).ConfigureAwait(false);
            var result = await _updateService.CheckForUpdateAsync().ConfigureAwait(false);
            if (!result.UpdateAvailable) return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsLoaded ||
                    string.Equals(_dismissedUpdateTag, result.TagName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (DataContext is MainWindowViewModel vm)
                {
                    vm.StatusText = $"Update available: Insta Stream v{AppUpdateService.GetInstalledDisplayVersion(result.LatestVersion)}";
                }
                ShowUpdatePrompt(result, modal: false);
            });
        }
        catch
        {
            // Background startup update check must stay silent when offline
        }
    }

    private async void HelpCheckUpdatesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isCheckingUpdates)
        {
            if (_activeUpdateWindow != null) _activeUpdateWindow.Activate();
            return;
        }

        _isCheckingUpdates = true;
        CheckUpdatesMenuItem.IsEnabled = false;
        CheckUpdatesMenuItem.Header = "Checking for Updates...";

        try
        {
            var result = await _updateService.CheckForUpdateAsync();
            if (result.UpdateAvailable)
            {
                ShowUpdatePrompt(result, modal: true);
            }
            else
            {
                string installed = AppUpdateService.GetInstalledDisplayVersion(result.CurrentVersion);
                string latest = AppUpdateService.GetInstalledDisplayVersion(result.LatestVersion);
                MessageBox.Show(
                    this,
                    $"Insta Stream is up to date.\n\nInstalled version: v{installed}\nLatest GitHub release: v{latest}",
                    "Check for Updates",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"Could not check for updates right now.\n\n{ex.Message}",
                "Check for Updates",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            CheckUpdatesMenuItem.Header = "Check for Updates...";
            CheckUpdatesMenuItem.IsEnabled = true;
            _isCheckingUpdates = false;
        }
    }

    private void ShowUpdatePrompt(AppUpdateInfo info, bool modal)
    {
        if (_activeUpdateWindow != null)
        {
            _activeUpdateWindow.Activate();
            return;
        }

        var win = new UpdatePromptWindow(_updateService, info, DataContext as MainWindowViewModel);
        if (IsVisible) win.Owner = this;
        win.Closed += (_, _) =>
        {
            _dismissedUpdateTag = info.TagName;
            _activeUpdateWindow = null;
        };
        _activeUpdateWindow = win;

        if (modal)
        {
            win.ShowDialog();
        }
        else
        {
            win.Show();
        }
    }

    private void HelpAboutMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var aboutWin = CreateAboutDialog();
        aboutWin.Owner = this;
        aboutWin.ShowDialog();
    }

    private void MoveToPositionMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || vm.PlaylistItems.Count < 2) return;
        var selected = RundownGrid.SelectedItems.OfType<PlaylistItemViewModel>().ToList();
        if (selected.Count == 0 && vm.SelectedItem != null)
        {
            selected.Add(vm.SelectedItem);
        }
        if (selected.Count == 0) return;

        int currentSlot = selected[0].DisplayNumber;
        int? targetSlot = ShowMoveToPositionPrompt(currentSlot, vm.PlaylistItems.Count);
        if (targetSlot.HasValue && vm.MoveItemsToSlot(selected, targetSlot.Value - 1))
        {
            RestoreGridSelection(selected);
        }
    }

    private void SetFixedStartMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var target = vm.SelectedItem ?? RundownGrid.SelectedItems.OfType<PlaylistItemViewModel>().FirstOrDefault();
        if (target == null)
        {
            vm.StatusText = "Select a clip in the playlist first.";
            return;
        }

        TimeSpan initial = target.FixedStartTime
            ?? (TimeSpan.TryParse(target.PredictedStartDisplay, out var displayed) ? displayed : DateTime.Now.TimeOfDay);
        var (accepted, parsedTime, clearPin) = ShowTimeOfDayPrompt(
            title: "Set Fixed Start Time",
            prompt: $"Lock Start Time (HH:mm or HH:mm:ss) for:\n{target.MediaItem.Name}",
            initialTime: initial,
            allowClear: target.FixedStartTime.HasValue,
            confirmText: "Pin Time");

        if (!accepted) return;
        vm.SetSelectedFixedStartTime(clearPin ? null : parsedTime);
    }

    private void SetPlaylistStartMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        TimeSpan initial = DateTime.Now.TimeOfDay;
        if (vm.PlaylistItems.Count > 0 && TimeSpan.TryParse(vm.PlaylistItems[0].PredictedStartDisplay, out var firstTime))
        {
            initial = firstTime;
        }

        var (accepted, parsedTime, _) = ShowTimeOfDayPrompt(
            title: "Set Playlist Start Time",
            prompt: "Anchor unpinned rundown Start Time (HH:mm or HH:mm:ss):",
            initialTime: initial,
            allowClear: false,
            confirmText: "Set Start");

        if (accepted && parsedTime.HasValue)
        {
            vm.SetPlaylistStartTime(parsedTime.Value);
        }
    }

    private (bool Accepted, TimeSpan? Time, bool ClearPin) ShowTimeOfDayPrompt(
        string title,
        string prompt,
        TimeSpan initialTime,
        bool allowClear,
        string confirmText)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = title,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 22, 29)),
            Foreground = System.Windows.Media.Brushes.White
        };

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock
        {
            Text = prompt,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(210, 218, 230))
        });

        var box = new TextBox
        {
            Text = MainWindowViewModel.NormalizeTimeOfDay(initialTime).ToString(@"hh\:mm\:ss"),
            Padding = new Thickness(6, 4, 6, 4),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 13.5
        };
        box.SelectAll();
        root.Children.Add(box);

        var errorText = new TextBlock
        {
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 130, 130)),
            FontSize = 11,
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed
        };
        root.Children.Add(errorText);

        bool accepted = false;
        bool clearPin = false;
        TimeSpan? resultTime = null;

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };

        if (allowClear)
        {
            var clearBtn = new Button { Content = "Unpin", Width = 72, Margin = new Thickness(0, 0, 8, 0) };
            clearBtn.Click += (_, _) =>
            {
                accepted = true;
                clearPin = true;
                dialog.DialogResult = true;
            };
            buttons.Children.Add(clearBtn);
        }

        var okBtn = new Button { Content = confirmText, Width = 80, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        okBtn.Click += (_, _) =>
        {
            if (TryParseTimeOfDayInput(box.Text, out var parsed))
            {
                accepted = true;
                resultTime = parsed;
                dialog.DialogResult = true;
            }
            else
            {
                errorText.Text = "Enter valid 24-hour time as HH:mm or HH:mm:ss (e.g. 18:00).";
                errorText.Visibility = Visibility.Visible;
            }
        };
        var cancelBtn = new Button { Content = "Cancel", Width = 72, IsCancel = true };
        buttons.Children.Add(okBtn);
        buttons.Children.Add(cancelBtn);
        root.Children.Add(buttons);

        dialog.Content = root;
        dialog.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };

        return dialog.ShowDialog() == true ? (accepted, resultTime, clearPin) : (false, null, false);
    }

    private static bool TryParseTimeOfDayInput(string? raw, out TimeSpan timeOfDay)
    {
        timeOfDay = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var parts = raw.Trim().Split(':');
        if (parts.Length is < 2 or > 3) return false;
        if (!int.TryParse(parts[0], out int h) || h < 0 || h > 23) return false;
        if (!int.TryParse(parts[1], out int m) || m < 0 || m > 59) return false;
        int s = 0;
        if (parts.Length == 3 && (!int.TryParse(parts[2], out s) || s < 0 || s > 59)) return false;

        timeOfDay = new TimeSpan(h, m, s);
        return true;
    }

    private int? ShowMoveToPositionPrompt(int currentSlot, int maxSlot)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = "Move Clip to Slot",
            Width = 280,
            Height = 148,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 22, 29)),
            Foreground = System.Windows.Media.Brushes.White
        };

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock
        {
            Text = $"Move from #{currentSlot} to position (1 - {maxSlot}):",
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(210, 218, 230))
        });

        var box = new TextBox
        {
            Text = currentSlot.ToString(),
            Padding = new Thickness(6, 4, 6, 4),
            FontSize = 13
        };
        box.SelectAll();
        root.Children.Add(box);

        int? resultSlot = null;
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var okBtn = new Button { Content = "Move", Width = 72, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        okBtn.Click += (_, _) =>
        {
            if (int.TryParse(box.Text.Trim(), out int parsed) && parsed >= 1)
            {
                resultSlot = Math.Clamp(parsed, 1, maxSlot);
                dialog.DialogResult = true;
            }
        };
        var cancelBtn = new Button { Content = "Cancel", Width = 72, IsCancel = true };
        buttons.Children.Add(okBtn);
        buttons.Children.Add(cancelBtn);
        root.Children.Add(buttons);

        dialog.Content = root;
        dialog.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };

        return dialog.ShowDialog() == true ? resultSlot : null;
    }

    private void RundownGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid grid && e.OriginalSource is DependencyObject dep)
        {
            var row = FindVisualAncestor<DataGridRow>(dep);
            if (row?.Item is PlaylistItemViewModel rowVm && !row.IsSelected)
            {
                // Preserve multi-selection when right-clicking inside selected range; select single row only if unselected
                _selectionAnchorItem = rowVm;
                grid.SelectedItems.Clear();
                row.IsSelected = true;
                grid.SelectedItem = rowVm;
                if (DataContext is MainWindowViewModel vm)
                {
                    vm.SelectedItem = rowVm;
                    vm.SetSelectedItems(new[] { rowVm });
                }
            }
        }
    }

    private void RundownGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        RundownContextMenu.DataContext = vm;

        var selectedItems = RundownGrid.SelectedItems.OfType<PlaylistItemViewModel>().ToList();
        vm.SetSelectedItems(selectedItems);

        if (selectedItems.Count == 0 && vm.SelectedItem != null)
        {
            selectedItems.Add(vm.SelectedItem);
        }

        if (selectedItems.Count == 0)
        {
            e.Handled = true;
            return;
        }

        int count = selectedItems.Count;
        bool single = count == 1;
        if (single && !ReferenceEquals(vm.SelectedItem, selectedItems[0]))
        {
            vm.SelectedItem = selectedItems[0];
        }

        JumpMenuItem.IsEnabled = single;
        SendToPvwMenuItem.IsEnabled = single;
        CopyMenuItem.Header = single ? "Copy" : $"Copy ({count} clips)";
        CutMenuItem.Header = single ? "Cut" : $"Cut ({count} clips)";
        PasteMenuItem.IsEnabled = vm.HasClipboardItems;
        PasteMenuItem.Header = vm.ClipboardCount > 1 ? $"Paste {vm.ClipboardCount} Clips Below" : "Paste Below";
        DuplicateMenuItem.Header = single ? "Duplicate" : $"Duplicate ({count} clips)";
        SetFixedStartMenuItem.IsEnabled = single;
        SetFixedStartMenuItem.Header = single && selectedItems[0].FixedStartTime is TimeSpan fixedTime
            ? $"Change Fixed Start Time ({fixedTime:hh\\:mm\\:ss})..."
            : "Set Fixed Start Time...";
        bool anyPinned = selectedItems.Any(i => i.FixedStartTime.HasValue);
        ClearFixedStartMenuItem.IsEnabled = anyPinned;
        ClearFixedStartMenuItem.Header = single ? "Clear Fixed Start Time" : $"Clear Fixed Start Time ({selectedItems.Count(i => i.FixedStartTime.HasValue)} clips)";
        TrimClipMenuItem.IsEnabled = single;
        MoveToPositionMenuItem.IsEnabled = vm.PlaylistItems.Count > 1;
        MoveToPositionMenuItem.Header = single ? "Move to Position #..." : $"Move {count} Clips to Position #...";

        ResetTrimMenuItem.Header = single ? "Reset / Clear Trim" : $"Reset / Clear Trim ({count} clips)";
        BrowseCgMenuItem.Header = single
            ? "Browse & Add CG File (MOV, MP4, PNG...)..."
            : $"Browse & Add CG File ({count} clips)...";
        OptionsCgMenuItem.Header = single
            ? "CG Options / Saved Presets..."
            : $"CG Options / Presets ({count} clips)...";
        ClearCgMenuItem.Header = single ? "Clear Clip CG" : $"Clear Clip CG ({count} clips)";
        ClearCgMenuItem.IsEnabled = selectedItems.Any(i => i.CgTemplateId.HasValue);
        RemoveClipsMenuItem.Header = single ? "Remove from Rundown" : $"Remove {count} Selected Clips";

        // Rebuild dynamic "Attach CG Preset" submenu
        AttachPresetMenuItem.Items.Clear();
        if (vm.CgPresets.Count == 0)
        {
            AttachPresetMenuItem.Items.Add(new MenuItem
            {
                Header = "(No saved presets - use 'Browse & Add CG...')",
                IsEnabled = false
            });
        }
        else
        {
            foreach (var preset in vm.CgPresets)
            {
                var p = preset;
                var mi = new MenuItem
                {
                    Header = p.Name,
                    IsCheckable = true,
                    IsChecked = selectedItems.All(i => i.CgTemplateId == p.Id)
                };
                mi.Click += (_, _) => vm.AssignPresetToSelectedClip(p);
                AttachPresetMenuItem.Items.Add(mi);
            }
        }
        AttachPresetMenuItem.Items.Add(new Separator());
        var clearCgItem = new MenuItem
        {
            Header = single ? "Clear Clip CG" : $"Clear Clip CG ({count} clips)",
            IsEnabled = selectedItems.Any(i => i.CgTemplateId.HasValue)
        };
        clearCgItem.Click += (_, _) => vm.AssignPresetToSelectedClip(null);
        AttachPresetMenuItem.Items.Add(clearCgItem);

        // Rebuild dynamic "Transition" submenu
        TransitionMenuItem.Items.Clear();
        foreach (var tr in vm.AvailableTransitions)
        {
            var t = tr;
            var mi = new MenuItem
            {
                Header = t.ToString(),
                IsCheckable = true,
                IsChecked = selectedItems.All(i => i.Transition == t)
            };
            mi.Click += (_, _) => vm.SetSelectedClipTransition(t);
            TransitionMenuItem.Items.Add(mi);
        }

        // Rebuild dynamic "Audio Track" submenu
        AudioTrackMenuItem.Items.Clear();
        foreach (var track in vm.AvailableAudioTracks)
        {
            var trk = track;
            var mi = new MenuItem
            {
                Header = trk.ToString(),
                IsCheckable = true,
                IsChecked = selectedItems.All(i => i.MediaItem.AudioTrack == trk)
            };
            mi.Click += (_, _) => vm.SetSelectedClipAudioTrack(trk);
            AudioTrackMenuItem.Items.Add(mi);
        }
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    protected override void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            DataContext is MainWindowViewModel vm)
        {
            _ = vm.ImportFilesAsync(files);
        }
        e.Handled = true;
    }
}
