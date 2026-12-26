using System;
using Avalonia.Media;
using FileExplorer.Core.Models;
using FileExplorer.Gui.Services;

namespace FileExplorer.Gui.ViewModels;

public class OperationProgressViewModel : ViewModelBase
{
    private string _title = "";
    private string _status = "";
    private string _text = "";
    private string _item = "";
    private double _value;
    private double _maximum = 100;
    private bool _isIndeterminate;
    private bool _isSelected;
    private bool _isCancelling;
    private bool _isPaused;
    private string _statusAfterPause = "";
    private TransferPause? _pause;
    private IImage? _icon;

    public Action? CancelAction { get; set; }

    public TransferPause? Pause
    {
        get => _pause;
        set
        {
            if (value == null)
            {
                Resume();
            }

            _pause = value;
            OnPropertyChanged(nameof(CanPause));
        }
    }

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string Status
    {
        get => _status;
        set
        {
            if (_isCancelling)
            {
                return;
            }

            if (_isPaused)
            {
                _statusAfterPause = value;
                SetProperty(ref _status, GetPauseStatus());
                return;
            }

            SetProperty(ref _status, value);
        }
    }

    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value);
    }

    public string Item
    {
        get => _item;
        set => SetProperty(ref _item, value);
    }

    public double Value
    {
        get => _value;
        set
        {
            if (SetProperty(ref _value, value))
            {
                OnPropertyChanged(nameof(PercentText));
            }
        }
    }

    public double Maximum
    {
        get => _maximum;
        set
        {
            if (SetProperty(ref _maximum, Math.Max(value, 0)))
            {
                OnPropertyChanged(nameof(PercentText));
            }
        }
    }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        set
        {
            if (SetProperty(ref _isIndeterminate, value))
            {
                OnPropertyChanged(nameof(PercentText));
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public IImage? Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    public bool IsPaused => _isPaused;

    public bool CanPause => _pause != null && !_isCancelling;

    public bool LosesFileOnPause => CanPause && !_isPaused && _pause!.CurrentFileEffect == PauseEffect.RestartFile;

    public bool CanCancel => CancelAction != null && !_isCancelling;

    public string PercentText => IsIndeterminate || Maximum <= 0 ? "" : $"{Math.Clamp(Value / Maximum * 100, 0, 100):0}%";

    public void Cancel()
    {
        if (CancelAction == null || _isCancelling)
        {
            return;
        }

        SetPaused(false);
        Status = LocalizationService.Get("Cancelling");
        _isCancelling = true;
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanPause));

        CancelAction.Invoke();
    }

    public void TogglePause(bool finishCurrentFile = false)
    {
        if (!CanPause)
        {
            return;
        }

        if (_isPaused)
        {
            Resume();
            return;
        }

        _pause!.Pause(finishCurrentFile);
        SetPaused(true);
        Status = _status;
    }

    private string GetPauseStatus()
    {
        return LocalizationService.Get(_pause?.CurrentFileEffect switch
        {
            PauseEffect.RestartFile when !_pause.FinishesCurrentFile => "PausedRestartsFile",
            PauseEffect.RestartFile => "PausesAfterFile",
            PauseEffect.FinishFile => "PausesAfterFile",
            _ => "Paused",
        });
    }

    private void Resume()
    {
        if (!_isPaused)
        {
            return;
        }

        SetPaused(false);
        Status = _statusAfterPause;
        _pause?.Resume();
    }

    private void SetPaused(bool isPaused)
    {
        SetProperty(ref _isPaused, isPaused, nameof(IsPaused));
    }
}
