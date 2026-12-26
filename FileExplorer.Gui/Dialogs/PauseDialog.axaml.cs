using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FileExplorer.Gui.Services;
using FileExplorer.Gui.ViewModels;

namespace FileExplorer.Gui.Dialogs;

public enum PauseChoice
{
    KeepCopying,
    PauseNow,
    AfterFile,
}

public partial class PauseDialog : Window
{
    public PauseDialog()
    {
        InitializeComponent();
        DialogButtonNavigation.Attach(this);

        Opened += (_, _) => AfterFileButton.Focus();
    }

    public PauseDialog(OperationProgressViewModel operation) : this()
    {
        void OnOperationChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(OperationProgressViewModel.CanPause) && !operation.CanPause)
            {
                Close(PauseChoice.KeepCopying);
            }
        }

        operation.PropertyChanged += OnOperationChanged;
        Closed += (_, _) => operation.PropertyChanged -= OnOperationChanged;
    }

    private void OnKeepCopyingClick(object? sender, RoutedEventArgs e)
    {
        Close(PauseChoice.KeepCopying);
    }

    private void OnPauseNowClick(object? sender, RoutedEventArgs e)
    {
        Close(PauseChoice.PauseNow);
    }

    private void OnAfterFileClick(object? sender, RoutedEventArgs e)
    {
        Close(PauseChoice.AfterFile);
    }
}
