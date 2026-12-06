using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ZoomHost;

/// <summary>
/// Compact, draggable, sharply scalable control panel positioned directly below the
/// magnifier overlay so the panel itself zooms cleanly with the screen while remaining above app windows.
/// </summary>
public partial class ControlPanelWindow : Window
{
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int WM_TIMER = 0x0113;
    private const int WM_MOVING = 0x0216;
    private const int WM_ENTERSIZEMOVE = 0x0231;
    private const int WM_EXITSIZEMOVE = 0x0232;
    private const nuint MODAL_RENDER_TIMER_ID = 1;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly nint HWND_TOPMOST = new(-1);

    private readonly nint _ownerHwnd;
    private readonly Action _onZoomIn;
    private readonly Action _onZoomOut;
    private readonly Action _onResetZoom;
    private readonly Action<bool> _onVectorTextToggled;
    private readonly Action<float> _onGammaChanged;
    private readonly Action<float>? _onEdgeSmoothingChanged;
    private readonly Action<float>? _onMouseSizeChanged;
    private readonly Action<int>? _onColorModeChanged;
    private readonly Action<int>? _onMediaModeChanged;
    private readonly Action<bool>? _onInvertCursorChanged;
    private readonly Action<bool>? _onCursorFocusChanged;
    private readonly Action<float[]>? _onEnabledZoomStepsChanged;
    private readonly Action _onExitRequested;
    private readonly Action? _onModalRenderFrame;

    private readonly List<(float Step, CheckBox Box)> _zoomStepCheckBoxes = [];
    private float[] _confirmedZoomSteps = [.. CameraController.DefaultZoomSteps];
    private HwndSource? _hwndSource;
    private float _lastDisplayedZoom = -1.0f;
    private string _lastStatusText = string.Empty;
    private bool _closingFromHost;
    private bool _inSizeMoveModalLoop;

    private readonly AppSettings _settings;
    private readonly NvdaManager? _nvdaManager;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _nvdaStatusTimer;
    private bool _applyingSettings;
    private bool _nvdaBusy;

    public nint WindowHandle { get; private set; }

    public ControlPanelWindow(
        nint ownerHwnd,
        Action onZoomIn,
        Action onZoomOut,
        Action onResetZoom,
        Action<bool> onVectorTextToggled,
        Action<float> onGammaChanged,
        Action onExitRequested,
        Action? onModalRenderFrame = null,
        Action<float>? onEdgeSmoothingChanged = null,
        Action<float>? onMouseSizeChanged = null,
        Action<int>? onColorModeChanged = null,
        Action<int>? onMediaModeChanged = null,
        Action<bool>? onInvertCursorChanged = null,
        Action<bool>? onCursorFocusChanged = null,
        Action<float[]>? onEnabledZoomStepsChanged = null,
        NvdaManager? nvdaManager = null,
        AppSettings? settings = null)
    {
        _settings = settings ?? new AppSettings();
        _nvdaManager = nvdaManager;
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _settings.Save();
        };
        _nvdaStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _nvdaStatusTimer.Tick += (_, _) => RefreshNvdaStatus();

        _ownerHwnd = ownerHwnd;
        _onZoomIn = onZoomIn;
        _onZoomOut = onZoomOut;
        _onResetZoom = onResetZoom;
        _onVectorTextToggled = onVectorTextToggled;
        _onGammaChanged = onGammaChanged;
        _onEdgeSmoothingChanged = onEdgeSmoothingChanged;
        _onMouseSizeChanged = onMouseSizeChanged;
        _onColorModeChanged = onColorModeChanged;
        _onMediaModeChanged = onMediaModeChanged;
        _onInvertCursorChanged = onInvertCursorChanged;
        _onCursorFocusChanged = onCursorFocusChanged;
        _onEnabledZoomStepsChanged = onEnabledZoomStepsChanged;
        _onExitRequested = onExitRequested;
        _onModalRenderFrame = onModalRenderFrame;

        _applyingSettings = true; // XAML default values must not overwrite the loaded settings
        InitializeComponent();
        BuildZoomStepCheckBoxes();
        ApplySettings();
        _nvdaStatusTimer.Start();
        LocationChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal && double.IsFinite(Left) && double.IsFinite(Top))
            {
                _settings.PanelLeft = Left;
                _settings.PanelTop = Top;
                ScheduleSave();
            }
        };
        Closing += (_, _) =>
        {
            SaveSettingsNow();
            if (!_closingFromHost)
            {
                _onExitRequested();
            }
        };
    }

    /// <summary>Applies the loaded settings to the controls and forwards them to the host.</summary>
    private void ApplySettings()
    {
        _applyingSettings = true;
        try
        {
            UiScaleSlider.Value = _settings.UiScale;
            EdgeSmoothingSlider.Value = _settings.EdgeSmoothing;
            GammaSlider.Value = _settings.Gamma;
            MouseSizeSlider.Value = _settings.MouseSize;
            VectorTextEnabledCheckBox.IsChecked = _settings.VectorText;
            ColorModeComboBox.SelectedIndex = Math.Clamp(_settings.ColorMode, 0, 5);
            MediaModeComboBox.SelectedIndex = Math.Clamp(_settings.MediaMode, 0, 2);
            InvertCursorCheckBox.IsChecked = _settings.InvertCursor;
            CursorFocusCheckBox.IsChecked = _settings.CursorFocus;
            NvdaAutoStartCheckBox.IsChecked = _settings.NvdaAutoStart;
            NvdaCloseOnExitCheckBox.IsChecked = _settings.NvdaCloseOnExit;
            RefreshNvdaStatus();

            _confirmedZoomSteps = _settings.GetEffectiveZoomSteps();
            SetZoomStepCheckBoxes(_confirmedZoomSteps);
            UpdateZoomStepsSummary();
            UpdateZoomStepsPendingUi();

            // Forward explicitly: no change event fires when a value equals the XAML default.
            _onEdgeSmoothingChanged?.Invoke((float)(_settings.EdgeSmoothing / 100.0));
            _onGammaChanged?.Invoke((float)(_settings.Gamma / 100.0));
            _onMouseSizeChanged?.Invoke((float)(_settings.MouseSize / 100.0));
            _onVectorTextToggled?.Invoke(_settings.VectorText);
            _onColorModeChanged?.Invoke(_settings.ColorMode);
            _onMediaModeChanged?.Invoke(_settings.MediaMode);
            _onInvertCursorChanged?.Invoke(_settings.InvertCursor);
            _onCursorFocusChanged?.Invoke(_settings.CursorFocus);
            _onEnabledZoomStepsChanged?.Invoke([.. _confirmedZoomSteps]);

            if (_settings.PanelCollapsed)
            {
                MainContentPanel.Visibility = Visibility.Collapsed;
                CollapseButton.Content = "▴";
            }

            if (_settings.PanelLeft is double left && _settings.PanelTop is double top &&
                left >= SystemParameters.VirtualScreenLeft - 50 &&
                top >= SystemParameters.VirtualScreenTop - 10 &&
                left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80 &&
                top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }
        finally
        {
            _applyingSettings = false;
        }
    }

    private void Remember(Action update)
    {
        if (_applyingSettings)
        {
            return;
        }

        update();
        ScheduleSave();
    }

    private void ScheduleSave()
    {
        if (_applyingSettings)
        {
            return;
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Called by the host whenever the target zoom changes.</summary>
    public void NotifyTargetZoom(float targetZoom)
    {
        if (Math.Abs(_settings.Zoom - targetZoom) < 0.001)
        {
            return;
        }

        Remember(() => _settings.Zoom = targetZoom);
    }

    public void SaveSettingsNow()
    {
        _saveTimer.Stop();
        _settings.Save();
    }

    public void CloseFromHost()
    {
        SaveSettingsNow();
        _closingFromHost = true;
        Close();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        WindowInteropHelper helper = new(this);
        WindowHandle = helper.Handle;
        if (WindowHandle != nint.Zero)
        {
            _hwndSource = HwndSource.FromHwnd(WindowHandle);
            _hwndSource?.AddHook(WndProcHook);
            EnsureTopmost();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _nvdaStatusTimer.Stop();
        if (_inSizeMoveModalLoop && WindowHandle != nint.Zero)
        {
            KillTimer(WindowHandle, MODAL_RENDER_TIMER_ID);
            _inSizeMoveModalLoop = false;
        }
        _hwndSource?.RemoveHook(WndProcHook);
        _hwndSource = null;
        base.OnClosed(e);
    }

    private nint WndProcHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_ENTERSIZEMOVE)
        {
            _inSizeMoveModalLoop = true;
            SetTimer(hwnd, MODAL_RENDER_TIMER_ID, 16, nint.Zero);
        }
        else if (msg == WM_EXITSIZEMOVE)
        {
            if (_inSizeMoveModalLoop)
            {
                KillTimer(hwnd, MODAL_RENDER_TIMER_ID);
                _inSizeMoveModalLoop = false;
            }
        }
        else if (msg == WM_TIMER && (nuint)wParam == MODAL_RENDER_TIMER_ID)
        {
            _onModalRenderFrame?.Invoke();
        }
        else if (msg == WM_MOVING)
        {
            _onModalRenderFrame?.Invoke();
        }
        else if (msg == WM_WINDOWPOSCHANGING && lParam != nint.Zero &&
                 _ownerHwnd != nint.Zero && WindowState != WindowState.Minimized && IsWindowVisible(_ownerHwnd))
        {
            WINDOWPOS pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((pos.flags & SWP_NOZORDER) == 0 && pos.hwndInsertAfter != _ownerHwnd)
            {
                pos.hwndInsertAfter = _ownerHwnd;
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }
        return nint.Zero;
    }

    public void EnsureTopmost()
    {
        if (WindowHandle != nint.Zero && WindowState != WindowState.Minimized)
        {
            nint insertAfter = (_ownerHwnd != nint.Zero && IsWindowVisible(_ownerHwnd)) ? _ownerHwnd : HWND_TOPMOST;
            SetWindowPos(WindowHandle, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    public bool IsScreenPointInside(int screenX, int screenY)
    {
        if (WindowHandle == nint.Zero || WindowState == WindowState.Minimized || !GetWindowRect(WindowHandle, out RECT rect))
        {
            return false;
        }

        return screenX >= rect.Left && screenX <= rect.Right &&
               screenY >= rect.Top && screenY <= rect.Bottom;
    }

    public void UpdateZoomDisplay(float zoom)
    {
        if (MathF.Abs(zoom - _lastDisplayedZoom) < 0.01f)
        {
            return;
        }

        _lastDisplayedZoom = zoom;
        string formatted = MathF.Abs(zoom * 10.0f - MathF.Round(zoom * 10.0f)) > 0.05f
            ? zoom.ToString("F2", CultureInfo.InvariantCulture)
            : zoom.ToString("F1", CultureInfo.InvariantCulture);
        ZoomValueText.Text = $"Zoom: {formatted}x";
        CompactZoomText.Text = $"{formatted}x";
    }

    public void UpdateHookStatus(string statusLine)
    {
        if (statusLine == _lastStatusText)
        {
            return;
        }

        _lastStatusText = statusLine;
        HookStatusText.Text = statusLine;
    }

    private void UiScaleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (UiScaleTransform is null || UiScaleText is null)
        {
            return;
        }

        double scale = e.NewValue;
        UiScaleTransform.ScaleX = scale;
        UiScaleTransform.ScaleY = scale;
        UiScaleText.Text = $"{Math.Round(scale * 100.0):0}%";
        Remember(() => _settings.UiScale = scale);
    }

    private void GammaSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (GammaValueText is null)
        {
            return;
        }

        double val = e.NewValue;
        GammaValueText.Text = Math.Abs(val) < 0.5
            ? "0 (Normal)"
            : (val > 0 ? $"+{val:0}" : $"{val:0}");
        _onGammaChanged?.Invoke((float)(val / 100.0));
        Remember(() => _settings.Gamma = val);
    }

    private void EdgeSmoothingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (EdgeSmoothingValueText is null)
        {
            return;
        }

        double val = e.NewValue;
        EdgeSmoothingValueText.Text = val < 0.5 ? "0" : val >= 99.5 ? "100 (Max)" : $"{val:0}";
        _onEdgeSmoothingChanged?.Invoke((float)(val / 100.0));
        Remember(() => _settings.EdgeSmoothing = val);
    }

    private void MouseSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MouseSizeValueText is null)
        {
            return;
        }

        double val = e.NewValue;
        MouseSizeValueText.Text = $"{val:0} %";
        _onMouseSizeChanged?.Invoke((float)(val / 100.0));
        Remember(() => _settings.MouseSize = val);
    }

    public void SetColorMode(int mode)
    {
        int clamped = Math.Clamp(mode, 0, 5);
        if (ColorModeComboBox.SelectedIndex == clamped)
        {
            return;
        }

        _applyingSettings = true;
        try
        {
            ColorModeComboBox.SelectedIndex = clamped;
        }
        finally
        {
            _applyingSettings = false;
        }

        Remember(() =>
        {
            _settings.ColorMode = clamped;
            _settings.InvertColors = clamped == 1;
        });
    }

    private void ColorModeComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ColorModeComboBox is null || ColorModeComboBox.SelectedIndex < 0)
        {
            return;
        }

        int mode = Math.Clamp(ColorModeComboBox.SelectedIndex, 0, 5);
        _onColorModeChanged?.Invoke(mode);
        Remember(() =>
        {
            _settings.ColorMode = mode;
            _settings.InvertColors = mode == 1;
        });
    }

    private void MediaModeComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (MediaModeComboBox is null || MediaModeComboBox.SelectedIndex < 0)
        {
            return;
        }

        int mode = Math.Clamp(MediaModeComboBox.SelectedIndex, 0, 2);
        _onMediaModeChanged?.Invoke(mode);
        Remember(() => _settings.MediaMode = mode);
    }

    private void InvertCursor_Changed(object sender, RoutedEventArgs e)
    {
        bool on = InvertCursorCheckBox.IsChecked == true;
        _onInvertCursorChanged?.Invoke(on);
        Remember(() => _settings.InvertCursor = on);
    }

    private void CursorFocus_Changed(object sender, RoutedEventArgs e)
    {
        bool on = CursorFocusCheckBox.IsChecked == true;
        _onCursorFocusChanged?.Invoke(on);
        Remember(() => _settings.CursorFocus = on);
    }

    public void RefreshNvdaStatus()
    {
        if (_nvdaBusy || _nvdaManager is null || NvdaEnabledCheckBox is null || NvdaStatusText is null)
        {
            return;
        }

        bool isRunning = _nvdaManager.IsRunning();
        if (NvdaEnabledCheckBox.IsChecked != isRunning)
        {
            bool prevApplying = _applyingSettings;
            _applyingSettings = true;
            try
            {
                NvdaEnabledCheckBox.IsChecked = isRunning;
            }
            finally
            {
                _applyingSettings = prevApplying;
            }
        }

        NvdaStatusText.Text = _nvdaManager.GetStatusText(isRunning, isBusy: false);
    }

    public async void ToggleNvdaFromHotkey()
    {
        if (_nvdaManager is null || _nvdaBusy)
        {
            return;
        }

        await SetNvdaEnabledAsync(!_nvdaManager.IsRunning());
    }

    private async void NvdaEnabledCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_applyingSettings || _nvdaManager is null || _nvdaBusy)
        {
            return;
        }

        await SetNvdaEnabledAsync(NvdaEnabledCheckBox.IsChecked == true);
    }

    private async Task SetNvdaEnabledAsync(bool enable)
    {
        if (_nvdaManager is null || _nvdaBusy)
        {
            return;
        }

        _nvdaBusy = true;
        NvdaEnabledCheckBox.IsEnabled = false;
        NvdaStatusText.Text = _nvdaManager.GetStatusText(isRunning: !enable, isBusy: true);
        try
        {
            await _nvdaManager.SetEnabledAsync(enable);
        }
        finally
        {
            _nvdaBusy = false;
            NvdaEnabledCheckBox.IsEnabled = true;
            RefreshNvdaStatus();
        }
    }

    private void NvdaAutoStart_Changed(object sender, RoutedEventArgs e)
    {
        bool on = NvdaAutoStartCheckBox.IsChecked == true;
        Remember(() => _settings.NvdaAutoStart = on);
    }

    private void NvdaCloseOnExit_Changed(object sender, RoutedEventArgs e)
    {
        bool on = NvdaCloseOnExitCheckBox.IsChecked == true;
        Remember(() => _settings.NvdaCloseOnExit = on);
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => _onZoomIn();
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => _onZoomOut();
    private void ResetZoom_Click(object sender, RoutedEventArgs e) => _onResetZoom();

    private void BuildZoomStepCheckBoxes()
    {
        _zoomStepCheckBoxes.Clear();
        ZoomStepsGrid.Children.Clear();
        SolidColorBrush fgBrush = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
        fgBrush.Freeze();

        foreach (float step in CameraController.AllZoomSteps)
        {
            CheckBox cb = new()
            {
                Content = FormatZoomStepLabel(step),
                Foreground = fgBrush,
                FontSize = 12,
                FontWeight = FontWeights.Normal,
                Margin = new Thickness(0, 2, 4, 2)
            };
            cb.Checked += ZoomStepCheckBox_Changed;
            cb.Unchecked += ZoomStepCheckBox_Changed;
            _zoomStepCheckBoxes.Add((step, cb));
            ZoomStepsGrid.Children.Add(cb);
        }
    }

    private static string FormatZoomStepLabel(float step)
    {
        if (MathF.Abs(step * 10.0f - MathF.Round(step * 10.0f)) > 0.05f)
        {
            return $"{step.ToString("0.##", CultureInfo.InvariantCulture)}x";
        }
        return step < 10.0f
            ? $"{step.ToString("F1", CultureInfo.InvariantCulture)}x"
            : $"{step.ToString("0", CultureInfo.InvariantCulture)}x";
    }

    private void SetZoomStepCheckBoxes(float[] activeSteps)
    {
        foreach ((float step, CheckBox cb) in _zoomStepCheckBoxes)
        {
            cb.IsChecked = activeSteps.Any(s => MathF.Abs(s - step) <= 0.01f);
        }
    }

    private void UpdateZoomStepsSummary()
    {
        if (_confirmedZoomSteps.Length <= 4)
        {
            string labels = string.Join(", ", _confirmedZoomSteps.Select(FormatZoomStepLabel));
            ZoomStepsSummaryText.Text = string.IsNullOrEmpty(labels) ? "Keine Zoomstufe" : labels;
        }
        else
        {
            ZoomStepsSummaryText.Text = $"{_confirmedZoomSteps.Length} Zoomstufen aktiv";
        }
        ZoomStepsArrowText.Text = ZoomStepsMenuPanel.Visibility == Visibility.Visible ? "▴" : "▾";
    }

    private float[] GetCheckedZoomSteps() =>
        _zoomStepCheckBoxes
            .Where(item => item.Box.IsChecked == true)
            .Select(item => item.Step)
            .ToArray();

    private void UpdateZoomStepsPendingUi()
    {
        int selectedCount = _zoomStepCheckBoxes.Count(item => item.Box.IsChecked == true);
        ZoomStepsConfirmButton.IsEnabled = selectedCount > 0;
        ZoomStepsHintText.Visibility = selectedCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ZoomStepCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_applyingSettings)
        {
            return;
        }

        UpdateZoomStepsPendingUi();
    }

    private void ToggleZoomStepsMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ZoomStepsMenuPanel.Visibility == Visibility.Visible)
        {
            ZoomStepsCancel_Click(sender, e);
            return;
        }

        _applyingSettings = true;
        try
        {
            SetZoomStepCheckBoxes(_confirmedZoomSteps);
        }
        finally
        {
            _applyingSettings = false;
        }

        ZoomStepsMenuPanel.Visibility = Visibility.Visible;
        UpdateZoomStepsPendingUi();
        UpdateZoomStepsSummary();
    }

    private void ZoomStepsDefault_Click(object sender, RoutedEventArgs e) =>
        SetPendingZoomStepsPreset(CameraController.DefaultZoomSteps);

    private void ZoomStepsAll_Click(object sender, RoutedEventArgs e) =>
        SetPendingZoomStepsPreset(CameraController.AllZoomSteps);

    private void ZoomStepsClear_Click(object sender, RoutedEventArgs e) =>
        SetPendingZoomStepsPreset([]);

    private void SetPendingZoomStepsPreset(float[] preset)
    {
        _applyingSettings = true;
        try
        {
            SetZoomStepCheckBoxes(preset);
        }
        finally
        {
            _applyingSettings = false;
        }

        UpdateZoomStepsPendingUi();
    }

    private void ZoomStepsConfirm_Click(object sender, RoutedEventArgs e)
    {
        float[] selected = GetCheckedZoomSteps();
        if (selected.Length == 0)
        {
            UpdateZoomStepsPendingUi();
            return;
        }

        _confirmedZoomSteps = selected;
        _onEnabledZoomStepsChanged?.Invoke([.. _confirmedZoomSteps]);
        Remember(() => _settings.EnabledZoomSteps = _confirmedZoomSteps.Select(s => (double)s).ToList());
        ZoomStepsMenuPanel.Visibility = Visibility.Collapsed;
        UpdateZoomStepsPendingUi();
        UpdateZoomStepsSummary();
    }

    private void ZoomStepsCancel_Click(object sender, RoutedEventArgs e)
    {
        _applyingSettings = true;
        try
        {
            SetZoomStepCheckBoxes(_confirmedZoomSteps);
        }
        finally
        {
            _applyingSettings = false;
        }

        ZoomStepsMenuPanel.Visibility = Visibility.Collapsed;
        UpdateZoomStepsPendingUi();
        UpdateZoomStepsSummary();
    }

    private void VectorTextEnabled_Changed(object sender, RoutedEventArgs e)
    {
        bool on = VectorTextEnabledCheckBox.IsChecked == true;
        _onVectorTextToggled?.Invoke(on);
        Remember(() => _settings.VectorText = on);
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => _onExitRequested();

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void ToggleCollapse_Click(object sender, RoutedEventArgs e)
    {
        bool collapsed = MainContentPanel.Visibility == Visibility.Visible;
        MainContentPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapseButton.Content = collapsed ? "▴" : "▾";
        Remember(() => _settings.PanelCollapsed = collapsed);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public nint hwnd;
        public nint hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nuint SetTimer(nint hWnd, nuint nIDEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool KillTimer(nint hWnd, nuint uIDEvent);
}
