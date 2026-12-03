using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using FileExplorer.Core.Addons;
using FileExplorer.Core.Models;
using FileExplorer.Gui.Services;
using FileExplorer.Gui.ViewModels;
using LoggerLib;
using static Avalonia.Interactivity.RoutingStrategies;

namespace FileExplorer.Gui.Dialogs;

public partial class AddonsDialog : Window
{
    private readonly Action<string>? _openFolder;
    private const double DragScrollEdge = 24;
    private const double DragScrollMaxStep = 14;

    private List<AddonItemViewModel> _items = new();
    private ObservableCollection<AddonItemViewModel> _visible = new();
    private AddonItemViewModel? _dragItem;
    private Border? _dragGrip;
    private int _dragStartIndex;
    private double _dragGrabOffset;
    private int _dragTargetIndex;
    private Point _dragPointer;
    private readonly DispatcherTimer _dragScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };

    public AddonsDialog()
    {
        InitializeComponent();
        _dragScrollTimer.Tick += OnDragScrollTick;
        LoadAddons(null);

        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape)
            {
                return;
            }

            Close();
            e.Handled = true;
        }, Tunnel);
    }

    public AddonsDialog(Action<string> openFolder) : this()
    {
        _openFolder = openFolder;
    }

    private AddonItemViewModel? SelectedAddon => AddonsList.SelectedItem as AddonItemViewModel;

    private string SearchQuery => SearchBox.Text?.Trim() ?? "";

    private void LoadAddons(string? selectId)
    {
        _items = AddonService.Instance.Addons
            .Select(a => new AddonItemViewModel(a))
            .ToList();

        ApplyFilter(selectId);
    }

    private void ApplyFilter(string? selectId)
    {
        string query = SearchQuery;
        _visible = new(_items.Where(i => i.Matches(query)));

        AddonsList.Classes.Set("searching", query.Length > 0);
        AddonsList.ItemsSource = _visible;
        AddonsList.SelectedItem = _visible.FirstOrDefault(i => i.Id == selectId) ?? _visible.FirstOrDefault();

        EmptyText.Text = LocalizationService.Get(_items.Count == 0 ? "NoAddonsInstalled" : "AddonStoreNoResults");
        EmptyText.IsVisible = _visible.Count == 0;
        UpdateButtons();
    }

    private void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        ApplyFilter(SelectedAddon?.Id);
    }

    private void UpdateButtons()
    {
        AddonItemViewModel? selected = SelectedAddon;

        UninstallButton.IsEnabled = selected != null;
        SettingsButton.IsEnabled = selected != null && AddonService.Instance.Find(selected.Id)?.Settings.Count > 0;
        DependenciesButton.IsEnabled = selected?.HasMissing == true;
    }

    private async void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        AddonItemViewModel? selected = SelectedAddon;
        Addon? addon = selected == null ? null : AddonService.Instance.Find(selected.Id);
        if (addon == null || addon.Settings.Count == 0)
        {
            return;
        }

        await AddonSettingsEditor.EditAsync(this, addon);
    }

    private async void OnDependenciesClick(object? sender, RoutedEventArgs e)
    {
        AddonItemViewModel? selected = SelectedAddon;
        Addon? addon = selected == null ? null : AddonService.Instance.Find(selected.Id);
        if (addon == null)
        {
            return;
        }

        await AddonDependencyDialog.ResolveAsync(this, addon);
        LoadAddons(addon.Id);
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateButtons();
    }

    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: AddonItemViewModel item } grip || SearchQuery.Length > 0 || _dragItem != null)
        {
            return;
        }

        if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
        {
            return;
        }

        AddonsList.SelectedItem = item;
        _dragItem = item;
        _dragGrip = grip;
        _dragStartIndex = _visible.IndexOf(item);
        _dragTargetIndex = _dragStartIndex;
        _dragPointer = e.GetPosition(AddonsList);
        item.IsDragging = true;
        ShowDragPreview(item, e);

        grip.Cursor = GrabCursors.ClosedHand;
        Cursor = GrabCursors.ClosedHand;
        e.Pointer.Capture(grip);
        _dragScrollTimer.Start();
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (_dragItem == null)
        {
            return;
        }

        _dragPointer = e.GetPosition(AddonsList);
        UpdateDrag();
        e.Handled = true;
    }

    private void OnGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragItem == null)
        {
            return;
        }

        EndDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnGripCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        EndDrag();
    }

    private void OnDragScrollTick(object? sender, EventArgs e)
    {
        if (_dragItem == null || AddonsList.Scroll is not ScrollViewer viewer)
        {
            return;
        }

        double height = AddonsList.Bounds.Height;
        double depth = _dragPointer.Y < DragScrollEdge
            ? _dragPointer.Y - DragScrollEdge
            : Math.Max(0, _dragPointer.Y - (height - DragScrollEdge));
        if (depth == 0)
        {
            return;
        }

        double step = Math.Clamp(depth / DragScrollEdge, -1, 1) * DragScrollMaxStep;
        double maxOffset = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
        double offset = Math.Clamp(viewer.Offset.Y + step, 0, maxOffset);
        if (offset == viewer.Offset.Y)
        {
            return;
        }

        viewer.Offset = viewer.Offset.WithY(offset);
        UpdateDrag();
    }

    private void UpdateDrag()
    {
        MoveDragPreview(_dragPointer.Y);

        List<Control>? containers = GetItemContainers();
        Point? pointer = AddonsList.ItemsPanelRoot == null ? null : AddonsList.TranslatePoint(_dragPointer, AddonsList.ItemsPanelRoot);
        if (containers == null || pointer == null)
        {
            return;
        }

        double dragTop = pointer.Value.Y - _dragGrabOffset;
        double dragBottom = dragTop + containers[_dragStartIndex].Bounds.Height;
        int target = _dragTargetIndex;
        while (true)
        {
            int below = target >= _dragStartIndex ? target + 1 : target;
            if (below < containers.Count && dragBottom > GetVisualCenter(containers, below, target))
            {
                target++;
                continue;
            }

            int above = target <= _dragStartIndex ? target - 1 : target;
            if (above >= 0 && dragTop < GetVisualCenter(containers, above, target))
            {
                target--;
                continue;
            }

            break;
        }

        if (target == _dragTargetIndex)
        {
            return;
        }

        _dragTargetIndex = target;
        ApplyDragShifts(containers);
    }

    private double GetVisualCenter(List<Control> containers, int index, int target)
    {
        return containers[index].Bounds.Center.Y + GetShift(containers, index, target);
    }

    private double GetShift(List<Control> containers, int index, int target)
    {
        double draggedHeight = containers[_dragStartIndex].Bounds.Height;
        if (index > _dragStartIndex && index <= target)
        {
            return -draggedHeight;
        }

        if (index < _dragStartIndex && index >= target)
        {
            return draggedHeight;
        }

        return 0;
    }

    private void ApplyDragShifts(List<Control> containers)
    {
        double ghostShift = 0;
        for (int i = 0; i < containers.Count; i++)
        {
            if (i == _dragStartIndex)
            {
                continue;
            }

            double shift = GetShift(containers, i, _dragTargetIndex);
            ghostShift -= Math.Sign(shift) * containers[i].Bounds.Height;
            SetShift(containers[i], shift);
        }

        SetShift(containers[_dragStartIndex], ghostShift);
    }

    private static void SetShift(Control container, double shift)
    {
        TransformOperations.Builder builder = TransformOperations.CreateBuilder(1);
        builder.AppendTranslate(0, shift);
        container.RenderTransform = builder.Build();
    }

    private List<Control>? GetItemContainers()
    {
        List<Control> containers = new();
        for (int i = 0; i < _visible.Count; i++)
        {
            if (AddonsList.ContainerFromIndex(i) is not Control container)
            {
                return null;
            }

            containers.Add(container);
        }

        return containers;
    }

    private void EndDrag()
    {
        if (_dragItem == null || _dragGrip == null)
        {
            return;
        }

        AddonItemViewModel item = _dragItem;
        int offset = _dragTargetIndex - _dragStartIndex;

        _dragScrollTimer.Stop();
        item.IsDragging = false;
        HideDragPreview();
        _dragGrip.Cursor = GrabCursors.OpenHand;
        Cursor = null;
        _dragItem = null;
        _dragGrip = null;

        if (offset == 0)
        {
            GetItemContainers()?.ForEach(c => SetShift(c, 0));
            return;
        }

        AddonService.Instance.Move(item.Id, offset);
        Dispatcher.UIThread.Post(() => LoadAddons(item.Id));
    }

    private void ShowDragPreview(AddonItemViewModel item, PointerEventArgs e)
    {
        if (AddonsList.ContainerFromItem(item) is not ListBoxItem container)
        {
            return;
        }

        Point? origin = container.TranslatePoint(new(0, 0), DragLayer);
        _dragGrabOffset = e.GetPosition(container).Y;

        DragPreviewContent.ContentTemplate = AddonsList.ItemTemplate;
        DragPreviewContent.Content = item;
        DragPreview.Padding = container.Padding;
        DragPreview.Width = container.Bounds.Width;
        DragPreview.Height = container.Bounds.Height;
        Canvas.SetLeft(DragPreview, origin?.X ?? 0);
        DragPreview.IsVisible = true;
        MoveDragPreview(_dragPointer.Y);
    }

    private void MoveDragPreview(double pointerY)
    {
        if (!DragPreview.IsVisible)
        {
            return;
        }

        double maxTop = Math.Max(0, DragLayer.Bounds.Height - DragPreview.Height);
        Canvas.SetTop(DragPreview, Math.Clamp(pointerY - _dragGrabOffset, 0, maxTop));
    }

    private void HideDragPreview()
    {
        DragPreview.IsVisible = false;
        DragPreviewContent.Content = null;
    }

    private async void OnUninstallClick(object? sender, RoutedEventArgs e)
    {
        AddonItemViewModel? selected = SelectedAddon;
        if (selected == null)
        {
            return;
        }

        ConfirmDialog confirm = new(
            LocalizationService.Get("UninstallAddonTitle"),
            LocalizationService.Format("ConfirmUninstallAddon", selected.Name),
            LocalizationService.Get("Uninstall"),
            true,
            true);
        if (await confirm.ShowDialog<bool?>(this) != true)
        {
            return;
        }

        Addon? addon = AddonService.Instance.Find(selected.Id);
        if (addon != null)
        {
            await AddonHooks.RunAsync(addon, AddonHook.PreUninstall);
        }

        try
        {
            AddonService.Instance.Uninstall(selected.Id);
            Logger.LogI($"Uninstalled addon {selected.Id}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await AddonInstaller.ShowErrorAsync(this, LocalizationService.Format("AddonUninstallFailed", ex.Message));
        }

        LoadAddons(null);
    }

    private async void OnAddonStoreClick(object? sender, RoutedEventArgs e)
    {
        AddonStoreDialog dialog = new();
        await dialog.ShowDialog(this);
        LoadAddons(SelectedAddon?.Id);
    }

    private async void OnInstallFolderClick(object? sender, RoutedEventArgs e)
    {
        await InstallAsync(PickerMode.Folder);
    }

    private async void OnInstallZipClick(object? sender, RoutedEventArgs e)
    {
        await InstallAsync(PickerMode.File);
    }

    private async Task InstallAsync(PickerMode mode)
    {
        Addon? addon = await AddonInstaller.InstallAsync(this, mode);
        LoadAddons(addon?.Id ?? SelectedAddon?.Id);
    }

    private async void OnDonateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url } || !AddonDonation.TryParse(url, out _))
        {
            return;
        }

        await Launcher.LaunchUriAsync(new Uri(url));
    }

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        Close();
        _openFolder?.Invoke(AddonService.AddonsDirectory);
    }

    private void OnReloadClick(object? sender, RoutedEventArgs e)
    {
        string? selectedId = SelectedAddon?.Id;
        AddonService.Instance.Reload();
        AddonHooks.RequestServiceRestart();
        LoadAddons(selectedId);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
